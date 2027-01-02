namespace Torrentarr.Infrastructure.Tests;

internal sealed class IdleArrFixture : IAsyncDisposable
{
    private readonly System.Net.HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    public string Url { get; }

    public IdleArrFixture(bool unavailable = false)
    {
        _listener = LoopbackHttpListener.Start(out var port);
        Url = $"http://127.0.0.1:{port}";
        _loop = Task.Run(async () =>
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                    var route = context.Request.Url!.AbsolutePath;
                    var body = route.EndsWith("/command", StringComparison.Ordinal) ? "[]"
                        : route.EndsWith("/queue", StringComparison.Ordinal)
                            ? """{"page":1,"pageSize":1000,"totalRecords":0,"records":[]}""" : null;
                    if (unavailable) body = null;
                    context.Response.StatusCode = unavailable ? 401 : body == null ? 404 : 200;
                    if (body != null)
                    {
                        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes, _stop.Token);
                    }
                    context.Response.Close();
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
        });
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Close();
        await _loop;
        _stop.Dispose();
    }
}
