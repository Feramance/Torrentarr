using System.Buffers;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static partial class TorrentContentScan
{
    // Preliminary recognition never authorizes import, blocklist or removal. A prefix cannot prove
    // that missing media streams are invalid; the definitive lifetime scan still verifies complete data.
    internal sealed record PreliminaryProbe(int Index, string Name, long Size, double Progress, long VerifiedBytes, bool Recognized, long AttemptedAt, bool Unsupported = false,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] bool PrefixExamined = false);
    internal const int MaximumPrefixBytes = 16 * 1024 * 1024;

    internal static IEnumerable<TorrentInfo> PrioritizeEarlyObservations(IEnumerable<TorrentInfo> inventory)
        => inventory.Where(torrent => !torrent.IsAutomationExcluded() && torrent.Progress is > 0 and < 1
            && torrent.ObservedAmountLeft is > 0 && torrent.State.ToLowerInvariant() is "downloading" or "stalleddl" or "forceddl")
            .OrderBy(torrent => torrent.Progress);

    internal static async Task InspectEarlyAsync(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent, ITorrentClient client,
        IMediaValidationService media, TimeProvider clock, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent) || !media.IsFFprobeAvailable
            || torrent.Progress is not (> 0 and < 1) || torrent.ObservedAmountLeft is not > 0
            || torrent.State.ToLowerInvariant() is not ("downloading" or "stalleddl" or "forceddl")
            || !string.Equals(client.Identity?.Type, "qbittorrent", StringComparison.OrdinalIgnoreCase)) return;
        var key = Key(torrent);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        var previous = Parse(raw);
        var same = previous != null && SameIncarnation(previous, torrent);
        var now = clock.GetUtcNow().UtcTicks;
        if (same && (previous!.CheckedAt.HasValue || previous.Files.Length != 0 || previous.LeaseUntil > now
            || previous.Early is { } held && (held.Recognized || held.Unsupported && previous.Layout == Layout(torrent)
                || held.AttemptedAt > now - TimeSpan.FromSeconds(45).Ticks || held.PrefixExamined && held.VerifiedBytes > 0 && held.Progress >= torrent.Progress))) return;

        // The existing exact-incarnation scan row also owns this preliminary claim. It is not a native mutation lock.
        var lease = Guid.NewGuid().ToString("N");
        var state = new Scan(torrent.EndpointBinding!, torrent.AddedOn, Layout(torrent), "", lease, now + TimeSpan.FromMinutes(1).Ticks,
            null, [], UpdatedAt: now, Early: same ? previous!.Early : null);
        var claimed = JsonConvert.SerializeObject(state);
        if (!await SqliteWriteRetry.RunAsync(db, "claim preliminary media scan", async token =>
            (raw == null ? await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {claimed}) ON CONFLICT(Key) DO NOTHING", token)
                : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={claimed} WHERE Key={key} AND Data={raw}", token)) == 1, ct)) return;

        // Attempt time and actually observed prefix progress are separate. A failed read must
        // not freeze a stalled download forever merely because aggregate progress did not change.
        var result = state.Early is { } old ? old with { AttemptedAt = now, Unsupported = false }
            : new PreliminaryProbe(-1, "", 0, -1, 0, false, now);
        DirectoryInfo? temporary = null;
        string? probeSummary = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var token = budget.Token;
        try
        {
            var files = await client.GetTorrentFilesAsync(torrent.Hash, token);
            if (!TorrentInventoryService.HasUsableFiles(torrent, files)) return;
            if (files.Count > 1 || files is [var candidate] && !MediaValidationService.RequiresProbe(candidate.Name))
            { result = result with { Unsupported = true }; return; }
            if (files is not [var file] || file.Priority <= 0
                || file.Progress is not (> 0 and < 1) || !MediaValidationService.RequiresProbe(file.Name)
                || file.Name.EndsWith(".!qB", StringComparison.OrdinalIgnoreCase) || file.Size <= 0
                || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out var root)) return;
            if (!await Current(file)) return;
            var pieces = await client.GetTorrentPieceEvidenceAsync(torrent.Hash, token);
            if (pieces == null || !TryVerifiedPrefixLength(torrent, file, pieces, out var bytes)
                || bytes == 0) return;
            if (result.PrefixExamined && result.Index == file.Index && result.Name == file.Name && result.Size == file.Size && result.VerifiedBytes >= bytes)
            { result = result with { Progress = torrent.Progress }; return; }
            var layout = await client.GetNativeFileStorageLayoutAsync(token);
            var source = ResolveEarlySource(config, torrent, root, file, layout);
            if (source == null) return;
            temporary = Directory.CreateTempSubdirectory("torrentarr-verified-prefix-");
            var prefix = Path.Combine(temporary.FullName, "prefix" + Path.GetExtension(file.Name));
            if (!await CopyVerifiedPrefixAsync(source, prefix, pieces, bytes, token) || !await Current(file)) return;
            var recognized = await media.RecognizePartialMediaAsync(prefix, token);
            // Recheck identity after probing; never persist results for a removed/replaced native incarnation.
            if (!await Current(file) || !config.IsOperationCurrent()) return;
            if (recognized.HasValue)
            {
                result = new(file.Index, file.Name, file.Size, torrent.Progress, bytes, recognized.Value, now, PrefixExamined: true);
                probeSummary = recognized.Value
                    ? "Verified partial media prefix recognized; full validation remains pending"
                    : "Verified partial media prefix not yet recognized; full validation remains pending";
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or HttpRequestException) { }
        finally
        {
            if (temporary != null)
            {
                try { temporary.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var settled = state with { Lease = null, LeaseUntil = 0, UpdatedAt = clock.GetUtcNow().UtcTicks, Early = result };
            try
            {
                if (await MaintenancePersistence.FinishClaimAsync(db, key, claimed, JsonConvert.SerializeObject(settled)) && probeSummary != null)
                    await WorkerHistory.RecordAsync(new()
                    {
                        Type = "media-validation",
                        SubjectType = "torrent",
                        SubjectId = torrent.Hash,
                        ClientInstance = torrent.ClientInstanceId,
                        TorrentAddedOn = torrent.AddedOn,
                        ClientEndpointBinding = torrent.EndpointBinding,
                        Summary = probeSummary,
                        Outcome = "observed"
                    });
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or OperationCanceledException) { }
        }

        async Task<bool> Current(TorrentFileRecord file)
        {
            var current = await client.GetTorrentAsync(torrent.Hash, token);
            if (current == null || !TorrentInventoryService.MatchesPayloadObservation(torrent, current) || current.IsAutomationExcluded()
                || current.Category != torrent.Category || current.Progress >= 1 || current.State.ToLowerInvariant() is not ("downloading" or "stalleddl" or "forceddl")) return false;
            var currentFiles = await client.GetTorrentFilesAsync(torrent.Hash, token);
            return currentFiles is [var observed] && observed.Index == file.Index && observed.Name == file.Name
                && observed.Size == file.Size && observed.Priority == file.Priority && observed.PieceRange.SequenceEqual(file.PieceRange)
                && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();
        }
    }

    internal static bool TryVerifiedPrefixLength(TorrentInfo torrent, TorrentFileRecord file, TorrentPieceEvidence pieces, out long bytes)
    {
        bytes = 0;
        if (torrent.Hash.Length != 40 || !torrent.Hash.All(Uri.IsHexDigit) || file.Size <= 0 || !torrent.Hash.Equals(pieces.V1InfoHash, StringComparison.OrdinalIgnoreCase)
            || pieces.AddedOn != torrent.AddedOn || pieces.TotalSize != file.Size || pieces.PieceSize is <= 0 or > MaximumPrefixBytes
            || pieces.Hashes.Count == 0 || pieces.Hashes.Count != pieces.States.Count || pieces.Hashes.Count != 1 + (file.Size - 1) / pieces.PieceSize
            || file.PieceRange.Count != 2 || file.PieceRange[0] != 0 || file.PieceRange[1] != pieces.Hashes.Count - 1) return false;
        for (var index = 0; index < pieces.States.Count && pieces.States[index] == 2; index++)
        {
            var length = Math.Min(pieces.PieceSize, file.Size - bytes);
            if (bytes + length > MaximumPrefixBytes) break;
            if (pieces.Hashes[index].Length != 40 || !pieces.Hashes[index].All(Uri.IsHexDigit)) return false;
            bytes += length;
        }
        return true;
    }

    internal static async Task<bool> CopyVerifiedPrefixAsync(string source, string destination, TorrentPieceEvidence pieces, long bytes, CancellationToken ct)
    {
        if (bytes <= 0 || bytes > MaximumPrefixBytes || pieces.PieceSize <= 0) return false;
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            for (var index = 0; bytes > 0; index++)
            {
                var length = Math.Min(pieces.PieceSize, pieces.TotalSize - (long)index * pieces.PieceSize);
                if (length <= 0 || length > bytes || index >= pieces.Hashes.Count || index >= pieces.States.Count || pieces.States[index] != 2) return false;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                var remaining = length;
                while (remaining > 0)
                {
                    var count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
                    if (count == 0) return false;
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    remaining -= count;
                }
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(pieces.Hashes[index], StringComparison.OrdinalIgnoreCase)) return false;
                bytes -= length;
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static string? ResolveEarlySource(TorrentarrConfig config, TorrentInfo torrent, string root, TorrentFileRecord file, NativeFileStorageLayout? layout)
    {
        if (NativeFileStoragePaths.Resolve(root, file, layout) is not { Expected: { } expected } aliases) return null;
        var settings = config.GetTorrentClient(torrent.ClientInstanceId);
        if (settings == null) return null;
        var paths = new PathMappingService();
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string? Local(string native)
        {
            var mapped = settings.Maintenance.PathMappings.Count > 0 ? paths.Resolve(native, settings.Maintenance.PathMappings)
                : new PathMappingResult(native, LocalRoot: root);
            return mapped.LocalPath != null && mapped.LocalRoot != null && paths.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) == null
                ? mapped.LocalPath : null;
        }
        var expectedLocal = Local(expected);
        if (expectedLocal == null) return null;
        var possible = aliases.Possible.Select(Local).ToArray();
        if (possible.Any(path => path == null)) return null;
        var existing = NativeFileStoragePaths.InspectExisting(possible.OfType<string>(), expectedLocal, comparer);
        return existing is [var one] && comparer.Equals(one, expectedLocal) ? one : null;
    }
}
