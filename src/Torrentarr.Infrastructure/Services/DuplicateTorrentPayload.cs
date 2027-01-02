using System.Buffers;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Compares two native torrent payloads, never an Arr library destination.</summary>
internal static class DuplicateTorrentPayload
{
    internal static bool IsCompleteCandidate(TorrentInventoryItem item)
    {
        var torrent = item.Torrent;
        return TorrentLibraryIdentity.IsBound(torrent) && torrent.HasObservedCategory && torrent.HasObservedTags
            && !torrent.IsAutomationExcluded() && torrent.ReportedHasMetadata != false
            && torrent.Progress == 1 && torrent.ObservedAmountLeft == 0 && torrent.CompletionOn > 0
            && torrent.ObservedTotalSize is > 0 && torrent.State.ToLowerInvariant() is
                "uploading" or "stalledup" or "queuedup" or "pausedup" or "stoppedup" or "forcedup"
            && item.FilesComplete && item.LocalFilesComplete && item.Files.Count > 0;
    }

    internal sealed record PairWitness(FileWitness[] Candidate, FileWitness[] Survivor, string SurvivorDigest);

    internal sealed record PairInspection(PairWitness? Witness, bool Unavailable);

    internal static async Task<PairWitness?> VerifyPairAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInventoryItem candidate, TorrentInventoryItem survivor, CancellationToken ct)
        => (await InspectPairAsync(config, registry, candidate, survivor, ct)).Witness;

    internal static async Task<PairInspection> InspectPairAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInventoryItem candidate, TorrentInventoryItem survivor, CancellationToken ct)
    {
        var unavailable = new PairInspection(null, true);
        if (!IsCompleteCandidate(candidate) || !IsCompleteCandidate(survivor)
            || candidate.Torrent.EndpointBinding == survivor.Torrent.EndpointBinding
                && candidate.Torrent.Hash.Equals(survivor.Torrent.Hash, StringComparison.OrdinalIgnoreCase)
            || registry.GetClient(candidate.Torrent.ClientInstanceId) is not { } leftClient
            || registry.GetClient(survivor.Torrent.ClientInstanceId) is not { } rightClient) return unavailable;
        try
        {
            if (!await NativeSnapshotStillMatchesAsync(config, registry, leftClient, candidate, ct)
                || !await NativeSnapshotStillMatchesAsync(config, registry, rightClient, survivor, ct)) return unavailable;
            var leftPieces = await leftClient.GetTorrentPieceEvidenceAsync(candidate.Torrent.Hash, ct);
            var rightPieces = await rightClient.GetTorrentPieceEvidenceAsync(survivor.Torrent.Hash, ct);
            if (leftPieces == null || rightPieces == null || !CompletePieceCoverage(candidate, leftPieces)
                || !CompletePieceCoverage(survivor, rightPieces) || leftPieces.PieceSize != rightPieces.PieceSize) return unavailable;
            if (!SamePieces(candidate, leftPieces, survivor, rightPieces)) return new(null, false);
            if (Capture(candidate) is not { } left || Capture(survivor) is not { } right
                || !await VerifyNativePiecesAsync(right, rightPieces, ct, left)) return unavailable;
            // File version and native selection checks surround the byte comparison. The
            // caller must retain both witnesses only through the final dispatch admission.
            if (!await NativeSnapshotStillMatchesAsync(config, registry, leftClient, candidate, ct)
                || !await NativeSnapshotStillMatchesAsync(config, registry, rightClient, survivor, ct)
                || !IsCurrent(left) || !IsCurrent(right)) return unavailable;
            return new(new(left, right, PayloadDigest(survivor, rightPieces, right, includeVersions: false) + ":"
                + PayloadDigest(survivor, rightPieces, right, includeVersions: true)), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or HttpRequestException or ArgumentException)
        { return unavailable; }
    }

    // Persist only the digest of the original positively verified native selection,
    // pieces and local file versions. Restarts do not retain entire inventories.
    private static string PayloadDigest(TorrentInventoryItem item, TorrentPieceEvidence pieces, FileWitness[] files, bool includeVersions)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var stream = new System.Security.Cryptography.CryptoStream(Stream.Null, sha, System.Security.Cryptography.CryptoStreamMode.Write);
        using var output = new StreamWriter(stream, new System.Text.UTF8Encoding(false), leaveOpen: true);
        using var json = new Newtonsoft.Json.JsonTextWriter(output) { CloseOutput = false };
        var torrent = item.Torrent;
        Newtonsoft.Json.JsonSerializer.Create().Serialize(json, new
        {
            torrent.EndpointBinding,
            Hash = torrent.Hash.ToUpperInvariant(),
            torrent.AddedOn,
            torrent.Category,
            torrent.SavePath,
            torrent.ContentPath,
            torrent.CompletionOn,
            torrent.ReportedDownloadPath,
            pieces.PieceSize,
            pieces.TotalSize,
            Hashes = pieces.Hashes.Select(hash => hash.ToUpperInvariant()),
            pieces.States,
            Native = item.Files.OrderBy(file => file.File.Index).Select(file => new
            {
                file.File.Index,
                file.File.Name,
                file.File.Size,
                file.File.Priority,
                file.File.Progress,
                file.File.PieceRange,
                file.ClientPath
            }),
            Local = files.Select(file => new { file.Path, file.Length, Version = includeVersions ? file.Version : null })
        });
        json.Flush();
        output.Flush();
        stream.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!);
    }

    private const string NativeRecordProofPrefix = "native-record-v1:";
    internal static bool IsNativeRecordProof(string? proof) => proof != null && proof.StartsWith(NativeRecordProofPrefix, StringComparison.Ordinal)
        && QueueReceiptEndpointScope.Known(proof[NativeRecordProofPrefix.Length..]);
    private static bool IsPhysicalProof(string? proof) => proof?.Split(':') is [var scope, var version]
        && QueueReceiptEndpointScope.Known(scope) && QueueReceiptEndpointScope.Known(version);

    // This witness proves the exact native expected payload and its complete retained record,
    // not the physical bytes or independence of the mapped filesystem. It authorizes no file action.
    internal static bool ExpectedSelectedPieces(TorrentInfo torrent, IReadOnlyList<TorrentFileRecord> files, TorrentPieceEvidence? evidence, bool requireComplete)
    {
        if (evidence == null || !TorrentLibraryIdentity.IsBound(torrent) || evidence.AddedOn != torrent.AddedOn
            || evidence.TotalSize != torrent.ObservedTotalSize || torrent.Size != evidence.TotalSize || evidence.PieceSize <= 0 || evidence.TotalSize <= 0
            || !MatchesNativeHash(torrent.Hash, evidence) || evidence.Hashes.Count != 1 + (evidence.TotalSize - 1) / evidence.PieceSize
            || evidence.States.Count != evidence.Hashes.Count || evidence.Hashes.Any(hash => hash.Length != 40 || !hash.All(Uri.IsHexDigit))
            || (requireComplete ? !TorrentStateCommands.StorageDownloadCompleted(torrent) || evidence.States.Any(state => state != 2)
                : evidence.States.Any(state => state is < 0 or > 2) || torrent.Progress == 0 && evidence.States.Any(state => state != 0))) return false;
        if (!TorrentInventoryService.HasUsableFiles(torrent, files) || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out _)) return false;
        if (!requireComplete)
        {
            if (torrent.ObservedAmountLeft is not { } left || left < 0 || left > evidence.TotalSize) return false;
            long completed = 0;
            for (var piece = 0; piece < evidence.States.Count; piece++)
                if (evidence.States[piece] == 2)
                    completed += Math.Min(evidence.PieceSize, evidence.TotalSize - (long)piece * evidence.PieceSize);
            // Completed pieces independently prove a minimum acquired byte count.
            // Contradictory aggregate progress cannot authorize early HnR retirement.
            if (completed > evidence.TotalSize - left) return false;
        }
        long offset = 0; var index = 0; double reportedFileBytes = 0;
        foreach (var file in files.OrderBy(file => file.Index))
        {
            if (file.Index != index++ || file.Priority <= 0 || !double.IsFinite(file.Progress) || file.Progress is < 0 or > 1
                || requireComplete && file.Progress != 1 || torrent.Progress == 0 && file.Progress != 0
                || file.Size <= 0 || file.Size > evidence.TotalSize - offset || file.PieceRange.Count != 2
                || file.PieceRange[0] != offset / evidence.PieceSize || file.PieceRange[1] != (offset + file.Size - 1) / evidence.PieceSize) return false;
            offset += file.Size;
            reportedFileBytes += file.Size * file.Progress;
        }
        return offset == evidence.TotalSize && (requireComplete || torrent.ObservedAmountLeft is { } remaining
            && Math.Floor(reportedFileBytes) <= evidence.TotalSize - remaining);
    }

    internal static bool SameExpectedNativePayload(TorrentInfo candidate, IReadOnlyList<TorrentFileRecord> left, TorrentPieceEvidence? a,
        TorrentInfo survivor, IReadOnlyList<TorrentFileRecord> right, TorrentPieceEvidence? b)
        => a != null && b != null && candidate.EndpointBinding == survivor.EndpointBinding
            && !candidate.Hash.Equals(survivor.Hash, StringComparison.OrdinalIgnoreCase)
            && a.PieceSize == b.PieceSize && a.TotalSize == b.TotalSize && ExpectedSelectedPieces(candidate, left, a, candidate.Progress == 1)
            && ExpectedSelectedPieces(survivor, right, b, true) && a.Hashes.SequenceEqual(b.Hashes, StringComparer.OrdinalIgnoreCase)
            && left.Count == right.Count && left.OrderBy(file => file.Index).Zip(right.OrderBy(file => file.Index)).All(pair =>
                pair.First.Size == pair.Second.Size && NativeClientPath.TryJoin(candidate.SavePath, pair.First.Name, out var l)
                && NativeClientPath.TryJoin(survivor.SavePath, pair.Second.Name, out var r) && TorrentInventoryService.SameNativePath(l, r));

    internal static string NativeRecordProof(TorrentInfo torrent, IReadOnlyList<TorrentFileRecord> files, TorrentPieceEvidence pieces)
        => NativeRecordProofPrefix + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                torrent.EndpointBinding,
                Hash = torrent.Hash.ToUpperInvariant(),
                torrent.AddedOn,
                torrent.Category,
                torrent.SavePath,
                torrent.ContentPath,
                torrent.ReportedDownloadPath,
                torrent.CompletionOn,
                pieces.PieceSize,
                pieces.TotalSize,
                Hashes = pieces.Hashes.Select(hash => hash.ToUpperInvariant()),
                Files = files.OrderBy(file => file.Index).Select(file => new { file.Index, file.Name, file.Size, file.Priority, file.PieceRange })
            }))));

    internal static bool IsValidProof(string? proof)
        => IsPhysicalProof(proof) || IsNativeRecordProof(proof);

    internal static async Task<bool> VerifySurvivorAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInfo expected, string digest, CancellationToken ct)
    {
        if (!IsValidProof(digest) || registry.GetClient(expected.ClientInstanceId) is not { } client) return false;
        try
        {
            if (IsNativeRecordProof(digest))
            {
                var target = await SeedingService.ReadMutationTargetAsync(config, registry, client, expected, ct);
                if (target == null) return false;
                var native = await client.GetTorrentFilesAsync(target.Hash, ct);
                var pieces = await client.GetTorrentPieceEvidenceAsync(target.Hash, ct);
                return pieces != null && ExpectedSelectedPieces(target, native, pieces, true) && NativeRecordProof(target, native, pieces) == digest
                    && await client.GetTorrentFilesAsync(target.Hash, ct) is { } repeated
                    && NativeRecordProof(target, repeated, pieces) == digest
                    && await SeedingService.ReadMutationTargetAsync(config, registry, client, target, ct, exactRemovalCandidate: true) is { } latest
                    && TorrentStateCommands.StorageDownloadCompleted(latest);
            }
            var inventory = new TorrentInventoryService(registry, config, new PathMappingService(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TorrentInventoryService>.Instance);
            var view = await inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
            {
                [expected.ClientInstanceId] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
                    | InventoryRequirements.Properties
            }, ct, candidateHash: expected.Hash);
            var matching = view.Torrents.Where(item => item.Torrent.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matching.Length != 1 || !IsCompleteCandidate(matching[0])) return false;
            var item = matching[0];
            if (item.Torrent.AddedOn != expected.AddedOn || item.Torrent.EndpointBinding != expected.EndpointBinding
                || item.Torrent.Category != expected.Category || item.Torrent.SavePath != expected.SavePath
                || item.Torrent.ContentPath != expected.ContentPath) return false;
            return await VerifySurvivorItemAsync(config, registry, client, item, digest, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or HttpRequestException or ArgumentException)
        { return false; }
    }

    internal static async Task<bool> VerifySurvivorItemAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInventoryItem item, string digest, CancellationToken ct)
    {
        if (!IsPhysicalProof(digest) || !IsCompleteCandidate(item) || !await NativeSnapshotStillMatchesAsync(config, registry, client, item, ct)) return false;
        var proofs = digest.Split(':');
        var pieces = await client.GetTorrentPieceEvidenceAsync(item.Torrent.Hash, ct);
        if (pieces == null || !CompletePieceCoverage(item, pieces) || Capture(item) is not { } files
            || PayloadDigest(item, pieces, files, includeVersions: false) != proofs[0]) return false;
        // A benign hardlink/metadata change may alter ctime without changing the
        // original torrent payload. Revalidate native bytes against its exact
        // immutable piece vector instead of trapping an otherwise valid pair.
        if (PayloadDigest(item, pieces, files, includeVersions: true) != proofs[1]
            && !await VerifyNativePiecesAsync(files, pieces, ct)) return false;
        return await NativeSnapshotStillMatchesAsync(config, registry, client, item, ct) && IsCurrent(files);
    }

    // Validate the actual survivor bytes against its native piece vector. When
    // proving a pair, compare the other native copy during the same streaming pass.
    internal static async Task<bool> VerifyNativePiecesAsync(IReadOnlyList<FileWitness> files, TorrentPieceEvidence pieces, CancellationToken ct,
        IReadOnlyList<FileWitness>? equalityWitness = null)
    {
        if (files.Count == 0 || pieces.PieceSize <= 0 || pieces.TotalSize <= 0 || !IsCurrent(files) || equalityWitness != null
            && (equalityWitness.Count != files.Count || !IsCurrent(equalityWitness))) return false;
        const int bufferSize = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var comparison = equalityWitness == null ? null : ArrayPool<byte>.Shared.Rent(bufferSize);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
        var piece = 0;
        var remaining = pieces.PieceSize;
        long bytes = 0;
        bool FinishPiece() => piece < pieces.Hashes.Count
            && Convert.ToHexString(hash.GetHashAndReset()).Equals(pieces.Hashes[piece++], StringComparison.OrdinalIgnoreCase);
        try
        {
            for (var index = 0; index < files.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var file = files[index];
                var other = equalityWitness?[index];
                if (other != null && other.Length != file.Length) return false;
                await using var opened = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var peer = other == null || other.Version == file.Version ? null : new FileStream(other.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (opened.Length != file.Length || RecycleFileIdentity.ReadVersionedIndependentFile(file.Path, opened.SafeFileHandle) != file.Version
                    || peer != null && (peer.Length != other!.Length || RecycleFileIdentity.ReadVersionedIndependentFile(other.Path, peer.SafeFileHandle) != other.Version))
                    return false;
                for (long left = file.Length; left > 0;)
                {
                    var count = (int)Math.Min(Math.Min(left, remaining), bufferSize);
                    await opened.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
                    if (peer != null)
                    {
                        await peer.ReadExactlyAsync(comparison!.AsMemory(0, count), ct);
                        if (!buffer.AsSpan(0, count).SequenceEqual(comparison.AsSpan(0, count))) return false;
                    }
                    hash.AppendData(buffer.AsSpan(0, count));
                    left -= count; remaining -= count; bytes += count;
                    if (remaining == 0)
                    {
                        if (!FinishPiece()) return false;
                        remaining = pieces.PieceSize;
                    }
                }
                if (RecycleFileIdentity.ReadVersionedIndependentFile(file.Path, opened.SafeFileHandle) != file.Version
                    || peer != null && RecycleFileIdentity.ReadVersionedIndependentFile(other!.Path, peer.SafeFileHandle) != other.Version) return false;
            }
            return bytes == pieces.TotalSize && (remaining == pieces.PieceSize || FinishPiece())
                && piece == pieces.Hashes.Count && IsCurrent(files) && (equalityWitness == null || IsCurrent(equalityWitness));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (comparison != null) ArrayPool<byte>.Shared.Return(comparison, clearArray: true);
        }
    }

    internal static async Task<bool> NativeSnapshotStillMatchesAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInventoryItem item, CancellationToken ct)
    {
        var expected = item.Torrent;
        bool IsComplete(TorrentInfo? current) => current != null && current.ReportedHasMetadata != false
            && current.Progress == 1 && current.ObservedAmountLeft == 0 && current.CompletionOn == expected.CompletionOn
            && current.ObservedTotalSize == expected.ObservedTotalSize && current.ReportedDownloadPath == expected.ReportedDownloadPath
            && current.State.ToLowerInvariant() is "uploading" or "stalledup" or "queuedup" or "pausedup" or "stoppedup" or "forcedup";
        if (!IsComplete(await SeedingService.ReadMutationTargetAsync(config, registry, client, expected, ct))) return false;
        var files = await client.GetTorrentFilesAsync(expected.Hash, ct);
        if (!TorrentInventoryService.HasUsableFiles(expected, files) || files.Count != item.Files.Count) return false;
        var prior = item.Files.OrderBy(file => file.File.Index).Select(file => file.File).ToArray();
        var fresh = files.OrderBy(file => file.Index).ToArray();
        for (var i = 0; i < fresh.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (prior[i].Index != fresh[i].Index || prior[i].Name != fresh[i].Name || prior[i].Size != fresh[i].Size
                || prior[i].Progress != fresh[i].Progress || prior[i].Priority != fresh[i].Priority
                || !prior[i].PieceRange.SequenceEqual(fresh[i].PieceRange)) return false;
        }
        return IsComplete(await SeedingService.ReadMutationTargetAsync(config, registry, client, expected, ct));
    }

    internal static bool SamePieces(TorrentInventoryItem left, TorrentPieceEvidence? a,
        TorrentInventoryItem right, TorrentPieceEvidence? b)
        => a != null && b != null && a.PieceSize == b.PieceSize && a.TotalSize == b.TotalSize
            && CompletePieceCoverage(left, a) && CompletePieceCoverage(right, b)
            && a.Hashes.SequenceEqual(b.Hashes, StringComparer.OrdinalIgnoreCase)
            && left.Files.OrderBy(f => f.File.Index).Select(f => f.File.Size)
                .SequenceEqual(right.Files.OrderBy(f => f.File.Index).Select(f => f.File.Size));

    private static bool CompletePieceCoverage(TorrentInventoryItem item, TorrentPieceEvidence evidence)
    {
        if (!IsCompleteCandidate(item) || evidence.AddedOn != item.Torrent.AddedOn
            || evidence.TotalSize != item.Torrent.ObservedTotalSize || evidence.PieceSize <= 0
            || evidence.TotalSize <= 0 || !MatchesNativeHash(item.Torrent.Hash, evidence)
            || evidence.Hashes.Count != 1 + (evidence.TotalSize - 1) / evidence.PieceSize
            || evidence.States.Count != evidence.Hashes.Count || evidence.States.Any(s => s != 2)
            || evidence.Hashes.Any(h => h.Length != 40 || !h.All(Uri.IsHexDigit))) return false;

        // The entire ordered byte stream must be represented by selected regular files.
        // Missing rows, padding represented only in metadata and partial selection are not proof.
        long offset = 0;
        var index = 0;
        foreach (var file in item.Files.OrderBy(f => f.File.Index))
        {
            var record = file.File;
            if (record.Index != index++ || record.Priority <= 0 || record.Progress != 1
                || record.Size <= 0 || record.Size > evidence.TotalSize - offset
                || file.ExpectedMissing || file.NativePathAmbiguous || string.IsNullOrEmpty(file.LocalPath)
                || record.PieceRange.Count != 2 || record.PieceRange[0] != offset / evidence.PieceSize
                || record.PieceRange[1] != (offset + record.Size - 1) / evidence.PieceSize) return false;
            offset += record.Size;
        }
        return offset == evidence.TotalSize;
    }

    private static bool MatchesNativeHash(string hash, TorrentPieceEvidence evidence)
        => evidence.V1InfoHash.Length == 40 && evidence.V1InfoHash.All(Uri.IsHexDigit)
            && (hash.Equals(evidence.V1InfoHash, StringComparison.OrdinalIgnoreCase)
                || evidence.V2InfoHash is { Length: 64 } v2 && v2.All(Uri.IsHexDigit)
                && hash.Equals(v2, StringComparison.OrdinalIgnoreCase));

    internal sealed record FileWitness(string Path, long Length, string Version);

    internal static FileWitness[]? Capture(TorrentInventoryItem item)
    {
        if (!IsCompleteCandidate(item)) return null;
        var files = new List<FileWitness>(item.Files.Count);
        var versions = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var file in item.Files.OrderBy(f => f.File.Index))
            {
                if (file.File.Priority <= 0 || file.File.Progress != 1 || file.File.Size <= 0
                    || file.LocalPath is not { Length: > 0 } path || file.ExpectedMissing || file.NativePathAmbiguous
                    || ReadVersion(path, file.File.Size) is not { } version || !versions.Add(version)) return null;
                files.Add(new(Path.GetFullPath(path), file.File.Size, version));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
        return files.ToArray();
    }

    internal static bool IsCurrent(IReadOnlyList<FileWitness> files)
    {
        try { return files.Count > 0 && files.All(file => ReadVersion(file.Path, file.Length) == file.Version); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
    }

    private static string? ReadVersion(string path, long length)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == length && (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0
            ? RecycleFileIdentity.ReadVersionedIndependentFile(path) : null;
    }
}
