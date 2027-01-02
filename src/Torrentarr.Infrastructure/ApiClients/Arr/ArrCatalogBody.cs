using System.Buffers;
using System.Text;
using RestSharp;
using RestSharp.Interceptors;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.ApiClients.Arr;

/// <summary>One fully received catalogue body, with bounded transport memory and a rewindable private spool.</summary>
internal sealed class ArrCatalogBody : IDisposable
{
    private const int SmallBodyBytes = 64 * 1024;
    private FileStream? _spool;
    private Encoding _encoding = Encoding.UTF8;
    private string? _content;
    private CancellationToken _ct;

    internal static async Task<ArrCatalogBody> FetchAsync(RestClient client, RestRequest request, string operation,
        CancellationToken ct, bool returnInternalServerError = false)
    {
        var body = new ArrCatalogBody { _ct = ct };
        var originalCompletion = request.CompletionOption;
        var originalInterceptors = request.Interceptors;
        try
        {
            request.CompletionOption = HttpCompletionOption.ResponseHeadersRead;
            var response = await WorkerHistory.ExecuteAsync(request,
                () => HttpRetryHelper.ExecuteArrReadAsync(client, request, Attempt, ct, returnInternalServerError), ct: ct);
            ArrClientResponse.EnsureSuccess(response, operation);
            body._content = response.Content;
            response.RawBytes = null;
            return body;
        }
        catch { body.Dispose(); throw; }
        finally
        {
            request.CompletionOption = originalCompletion;
            request.Interceptors = originalInterceptors;
        }

        async Task<RestResponse> Attempt(CancellationToken token)
        {
            body.Dispose(); // A partial body from a failed attempt is never reused.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(request.Timeout ?? client.Options.Timeout ?? TimeSpan.FromSeconds(100));
            var receiver = new Receiver(body, client.Options.Encoding, timeout.Token);
            request.Interceptors = originalInterceptors == null ? [receiver] : [.. originalInterceptors, receiver];
            try
            {
                return await client.ExecuteAsync(request, token);
            }
            catch (Exception) when (receiver.TransportError != null)
            {
                // RestSharp buffers ordinary GET bodies inside SendAsync and represents body I/O or
                // deadline failures as a status-zero response. Our interceptor runs after headers,
                // so reproduce that classification for the same retry/failure-reporting pipeline.
                body.Dispose();
                var failure = receiver.TransportError!;
                if (failure is IOException) failure = new HttpRequestException("Catalogue response body could not be read.", failure);
                return new RestResponse(request)
                {
                    ResponseStatus = token.IsCancellationRequested ? ResponseStatus.Aborted
                        : timeout.IsCancellationRequested ? ResponseStatus.TimedOut : ResponseStatus.Error,
                    ErrorException = failure,
                    ErrorMessage = failure.Message
                };
            }
        }
    }

    internal bool TryGetBufferedContent(out string? content)
    {
        _ct.ThrowIfCancellationRequested();
        content = _content;
        return _spool == null;
    }

    internal TextReader OpenReader()
    {
        _ct.ThrowIfCancellationRequested();
        if (_spool == null) return new StringReader(_content ?? "");
        _spool.Position = 0;
        return new CancellationReader(new StreamReader(_spool, _encoding, detectEncodingFromByteOrderMarks: true,
            bufferSize: 16 * 1024, leaveOpen: true), _ct);
    }

    public void Dispose()
    {
        _spool?.Dispose();
        _spool = null;
        _content = null;
    }

    private sealed class Receiver(ArrCatalogBody owner, Encoding defaultEncoding, CancellationToken deadline) : Interceptor
    {
        internal Exception? TransportError { get; private set; }
        public override async ValueTask AfterHttpRequest(HttpResponseMessage response, CancellationToken ct)
        {
            try { await ReceiveAsync(response); }
            catch { response.Dispose(); throw; }
        }

        private async Task ReceiveAsync(HttpResponseMessage response)
        {
            var content = response.Content;
            if (!response.IsSuccessStatusCode || content.Headers.ContentLength is >= 0 and <= SmallBodyBytes)
            {
                // Keep normal RestSharp metadata/decoding on small catalogues and error replies.
                try { await content.LoadIntoBufferAsync(deadline); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                { TransportError = ex; throw; }
                return;
            }
            owner._encoding = defaultEncoding;
            if (content.Headers.ContentType?.CharSet is { Length: > 0 } charset)
            {
                try { owner._encoding = Encoding.GetEncoding(charset); }
                catch (ArgumentException) { } // Same fallback as RestSharp, with BOM detection by StreamReader.
            }
            var buffer = ArrayPool<byte>.Shared.Rent(SmallBodyBytes + 1);
            try
            {
                Stream source;
                try { source = await content.ReadAsStreamAsync(deadline); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                { TransportError = ex; throw; }
                var buffered = 0;
                var small = false;
                await using (source)
                {
                    async ValueTask<int> ReadAsync(Memory<byte> destination)
                    {
                        try { return await source.ReadAsync(destination, deadline); }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                        { TransportError = ex; throw; }
                    }
                    if (content.Headers.ContentLength == null)
                    {
                        // Stock Arr can use chunked bodies even for tiny per-item lookups. Keep only a
                        // bounded prefix until the response proves it needs a disk spool.
                        while (buffered <= SmallBodyBytes)
                        {
                            var read = await ReadAsync(buffer.AsMemory(buffered, SmallBodyBytes + 1 - buffered));
                            if (read == 0)
                            {
                                small = true;
                                break;
                            }
                            buffered += read;
                        }
                    }
                    if (!small)
                    {
                        var spool = owner._spool = CreateSpool();
                        if (buffered != 0) await spool.WriteAsync(buffer.AsMemory(0, buffered), deadline);
                        while (true)
                        {
                            var read = await ReadAsync(buffer.AsMemory(0, SmallBodyBytes));
                            if (read == 0) break;
                            // Local disk failures are not transient HTTP errors and must not trigger repeated GETs.
                            await spool.WriteAsync(buffer.AsMemory(0, read), deadline);
                        }
                    }
                }
                if (owner._spool != null) await owner._spool.FlushAsync(deadline);
                deadline.ThrowIfCancellationRequested();
                ReplaceContent(new ByteArrayContent(small ? buffer.AsSpan(0, buffered).ToArray() : []));
            }
            catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
            { TransportError = ex; throw; }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

            void ReplaceContent(HttpContent replacement)
            {
                foreach (var header in content.Headers)
                    if (!header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                response.Content = replacement;
                content.Dispose();
            }
        }

        private static FileStream CreateSpool()
        {
            // File is private from creation. POSIX unlinks it immediately, Windows DeleteOnClose removes it
            // when the OS closes the handle, including on process termination. No startup sweep or backups needed.
            var path = Path.Combine(Path.GetTempPath(), $"torrentarr-catalog-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var spool = new FileStream(path, options);
            try
            {
                if (!OperatingSystem.IsWindows()) File.Delete(path);
                return spool;
            }
            catch { spool.Dispose(); throw; }
        }
    }

    private sealed class CancellationReader(StreamReader reader, CancellationToken ct) : TextReader
    {
        public override int Peek() { ct.ThrowIfCancellationRequested(); return reader.Peek(); }
        public override int Read() { ct.ThrowIfCancellationRequested(); return reader.Read(); }
        public override int Read(char[] buffer, int index, int count)
        { ct.ThrowIfCancellationRequested(); return reader.Read(buffer, index, count); }
        public override int Read(Span<char> buffer)
        { ct.ThrowIfCancellationRequested(); return reader.Read(buffer); }
        protected override void Dispose(bool disposing) { if (disposing) reader.Dispose(); base.Dispose(disposing); }
    }
}
