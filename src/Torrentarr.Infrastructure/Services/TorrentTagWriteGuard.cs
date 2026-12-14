using System.Security.Cryptography;
using System.Text;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

internal sealed class TorrentTagWriteGuard(string endpoint, string? directory = null)
{
    private readonly string _path = Path.Combine(
        directory ?? ConfigurationLoader.GetDataDirectoryPath(),
        ".torrent-tags-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))) + ".lock");

    internal async Task<T> RunAsync<T>(bool migration, Func<Task<T>> action, T deferred, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (!migration)
        {
            using var lease = TryEnterWrite();
            return lease == null ? deferred : await action();
        }

        using var intent = await WaitAsync(_path + ".intent", ct);
        using var exclusive = await WaitAsync(_path, ct);
        ct.ThrowIfCancellationRequested();
        return await action();
    }

    private FileStream? TryEnterWrite()
    {
        using var intent = TryOpen(_path + ".intent", FileShare.ReadWrite);
        return intent == null ? null : TryOpen(_path, FileShare.ReadWrite);
    }

    private static async Task<FileStream> WaitAsync(string path, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var lease = TryOpen(path, FileShare.None);
            if (lease != null) return lease;
            await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
        }
    }

    private static FileStream? TryOpen(string path, FileShare share)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, share); }
        catch (IOException ex) when (ConfigMutationGuard.IsSharingConflict(ex)) { return null; }
    }
}
