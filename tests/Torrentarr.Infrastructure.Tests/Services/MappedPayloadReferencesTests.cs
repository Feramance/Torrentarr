using Torrentarr.Infrastructure.Services;
using Torrentarr.Core.Models;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class MappedPayloadReferencesTests : IDisposable
{
    private readonly string _root = Path.Combine(TestPaths.TempPath, "torrentarr-ownership-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StaleSmbPositiveReferenceAcceptsOnlyAnIndependentlyVerifiedMissingName(bool confirmedAbsent)
    {
        if (confirmedAbsent)
        {
            Assert.False(OrphanReferenceIndex.TryReadSmbReference(0, _ => throw new IOException("stale name"), _ => true, out var identity));
            Assert.Null(identity);
        }
        else Assert.Throws<IOException>(() => OrphanReferenceIndex.TryReadSmbReference(0, _ => throw new IOException("unknown identity"), _ => false, out _));
        Assert.True(OrphanReferenceIndex.TryReadSmbReference(0, _ => "current", _ => throw new InvalidOperationException("must not recheck a valid name"), out var present));
        Assert.Equal("current", present);
        Assert.Throws<UnauthorizedAccessException>(() => OrphanReferenceIndex.TryReadSmbReference(0, _ => throw new IOException("unverified"),
            _ => throw new UnauthorizedAccessException(), out _));
    }

    [Theory]
    [InlineData(1, 0, 180)]
    [InlineData(1, 11999, 180)]
    [InlineData(1, 12000, 181)]
    [InlineData(100, 29900, 360)]
    [InlineData(1, 62344, 600)]
    [InlineData(int.MaxValue, int.MaxValue, 600)]
    public void NativeSmbBudgetAllowsSlowReferenceScansButRemainsBounded(int targets, int references, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), MappedPayloadReferences.NativeSmbInspectionBudget(targets, references));

    [Fact]
    public void UnverifiedReservationReportsCountsWithoutExposingPaths()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Combine(_root, "first");
        var second = Path.Combine(_root, "second");
        File.WriteAllText(first, "fixture");
        File.WriteAllText(second, "fixture");
        string? reason = null;
        Assert.Null(MappedPayloadReferences.ReservationsOverlap([first], [second], default,
            read: (_, _) => throw new IOException("unverified"), reportUnknown: value => reason = value));
        Assert.NotNull(reason);
        Assert.Contains("2 of 2 reservations inspected, 2 unverified", reason);
        Assert.DoesNotContain(_root, reason);
    }

    [Fact]
    public void MissingAliasedEntryStillProtectsStagedSource()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var source = Path.Combine(first, "payload");
        var alias = Path.Combine(second, "payload");
        File.WriteAllText(source, "fixture");

        // Distinct mapped names, same physical directory identity. Unlike a symlink,
        // a real bind alias can pass path validation; this seam supplies native IDs.
        var ownership = new MappedPayloadReferences([source], default,
            (_, directory) => directory ? "parent-object" : "file-object");
        Assert.True(ownership.SourceIsUnchanged(source));
        File.Move(source, Path.Combine(_root, "stage"));
        Assert.True(ownership.HasOtherFileReference([alias]));
        Assert.False(ownership.HasOtherFileReference([Path.Combine(second, "different")]));
    }

    [Fact]
    public void UnverifiedFilesystemCannotProveOtherMappedOwnershipIndependent()
    {
        var first = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var source = Path.Combine(first, "payload");
        var alias = Path.Combine(second, "different");
        File.WriteAllText(source, "fixture");
        File.WriteAllText(alias, "fixture");
        var ownership = new MappedPayloadReferences([source], default,
            (path, directory) => path.StartsWith(second, StringComparison.Ordinal) ? null : directory ? "parent" : "object");

        Assert.Null(ownership.HasOtherFileReference([alias]));
        Assert.True(ownership.HasOtherFileReference([source]));
        Assert.False(ownership.HasOtherFileReference([]));
    }

    [Fact]
    public void UnverifiedIndependenceStillRequiresEachOriginalSourceIdentity()
    {
        Directory.CreateDirectory(_root);
        var first = Path.Combine(_root, "first");
        var second = Path.Combine(_root, "second");
        File.WriteAllText(first, "data");
        File.WriteAllText(second, "data");
        var originalTime = File.GetLastWriteTimeUtc(second);
        var ownership = new MappedPayloadReferences([first, second], default, (_, _) => null);

        Assert.True(ownership.AllSourcesCaptured);
        Assert.False(ownership.HasOtherFileReference([]));
        Assert.True(ownership.SourceIsUnchanged(first));
        Assert.True(ownership.SourceIsUnchanged(second));
        File.Move(second, Path.Combine(_root, "original"));
        File.WriteAllText(second, "swap");
        File.SetLastWriteTimeUtc(second, originalTime);
        Assert.True(ownership.SourceIsUnchanged(first));
        Assert.False(ownership.SourceIsUnchanged(second));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-unverified")]
    [InlineData("length")]
    [InlineData("mtime")]
    public void SourceMetadataChangeOrInitiallyMissingFileCannotAuthorizeMove(string scenario)
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "payload");
        var missing = scenario.StartsWith("missing", StringComparison.Ordinal);
        if (!missing) File.WriteAllText(source, "data");
        var ownership = new MappedPayloadReferences([source], default, scenario == "missing-unverified" ? (_, _) => null : null);
        Assert.Equal(!missing, ownership.AllSourcesCaptured);
        if (!missing) Assert.True(ownership.SourceIsUnchanged(source));
        if (scenario == "mtime") File.SetLastWriteTimeUtc(source, File.GetLastWriteTimeUtc(source).AddMinutes(-1));
        else File.WriteAllText(source, "more data");
        Assert.False(ownership.SourceIsUnchanged(source));
    }

    [Fact]
    public void DirectoryManifestCountsEntriesNotRepeatedIdentityChecksAndRejectsChangedRoot()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "reserved")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(directory, directory: true) == null) return;
        for (var index = 0; index < 3000; index++)
            File.WriteAllText(Path.Combine(directory, $"file{index}"), "");
        var manifest = MappedPayloadReferences.ReadDirectoryPayload(directory, default, TimeSpan.FromMinutes(3), allowSmb: false);
        Assert.NotNull(manifest);
        Assert.Equal(3000, manifest.Objects.Count);
        Assert.Equal(3001, manifest.EntryCount);
        Assert.True(manifest.IsCurrent());
        Directory.Move(directory, directory + "-old");
        Directory.CreateDirectory(directory);
        Assert.False(manifest.IsCurrent());
    }

    [Fact]
    public void ManifestRejectsNewNestedHardlinkEvenWhenRootIsUnchanged()
    {
        if (!OperatingSystem.IsLinux()) return;
        var reserved = Directory.CreateDirectory(Path.Combine(_root, "reserved")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(reserved, "nested")).FullName;
        var candidate = Directory.CreateDirectory(Path.Combine(_root, "candidate")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(reserved, directory: true) == null) return;
        var file = Path.Combine(candidate, "payload");
        File.WriteAllText(file, "data");
        File.WriteAllText(Path.Combine(nested, "unrelated"), "other");
        var manifest = MappedPayloadReferences.ReadDirectoryPayload(reserved, default, TimeSpan.FromSeconds(30), false)!;
        var candidateManifest = MappedPayloadReferences.ReadDirectoryPayload(candidate, default, TimeSpan.FromSeconds(30), false)!;
        Assert.False(manifest.OverlapsFile(file));
        Assert.False(manifest.OverlapsDirectory(candidateManifest));
        var rootStamp = Directory.GetLastWriteTimeUtc(reserved);
        using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
        { ArgumentList = { file, Path.Combine(nested, "alias") } })!;
        link.WaitForExit(); Assert.Equal(0, link.ExitCode);
        Assert.Equal(rootStamp, Directory.GetLastWriteTimeUtc(reserved));
        Assert.Null(manifest.OverlapsFile(file));
        Assert.Null(manifest.OverlapsDirectory(candidateManifest));
    }

    [Fact]
    public void VersionlessDirectoryReobservesReplacedFileEvenWhenNamesAndMtimeAreUnchanged()
    {
        if (!OperatingSystem.IsLinux()) return;
        var reserved = Directory.CreateDirectory(Path.Combine(_root, "reserved")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(reserved, "nested")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(reserved, directory: true) == null) return;
        var file = Path.Combine(_root, "external");
        var target = Path.Combine(nested, "same-name");
        File.WriteAllText(file, "data"); File.WriteAllText(target, "other");
        var manifest = MappedPayloadReferences.ReadDirectoryPayload(reserved, default, TimeSpan.FromSeconds(30), false,
            directoryVersion: _ => null)!;
        Assert.False(manifest.OverlapsFile(file));
        var timestamp = Directory.GetLastWriteTimeUtc(nested);
        File.Delete(target);
        using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln") { ArgumentList = { file, target } })!;
        link.WaitForExit(); Assert.Equal(0, link.ExitCode);
        Directory.SetLastWriteTimeUtc(nested, timestamp);
        Assert.Null(manifest.OverlapsFile(file));
    }

    [Fact]
    public void VersionlessManifestRechecksNamesAfterFileIdentityPassEvenForEmptyDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        var reserved = Directory.CreateDirectory(Path.Combine(_root, "reserved")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(reserved, "nested")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(reserved, directory: true) == null) return;
        var external = Path.Combine(_root, "external"); File.WriteAllText(external, "alias");
        var armed = false;
        var visits = 0;
        var manifest = MappedPayloadReferences.ReadDirectoryPayload(reserved, default, TimeSpan.FromSeconds(30), false,
            directoryVersion: path =>
            {
                if (armed && path == nested && ++visits == 2)
                {
                    var timestamp = Directory.GetLastWriteTimeUtc(nested);
                    using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
                    { ArgumentList = { external, Path.Combine(nested, "late-alias") } })!;
                    link.WaitForExit(); Assert.Equal(0, link.ExitCode);
                    Directory.SetLastWriteTimeUtc(nested, timestamp);
                }
                return null;
            })!;
        Assert.True(manifest.IsCurrent());
        armed = true;
        Assert.False(manifest.IsCurrent());
        Assert.Equal(2, visits);
    }

    [Fact]
    public void FailedManifestDiscoveryConsumesAggregateBudget()
    {
        var roots = Enumerable.Range(0, 3).Select(index => Directory.CreateDirectory(Path.Combine(_root, $"reserved{index}")).FullName).ToArray();
        if (RecycleFileIdentity.ReadIndependentPath(roots[0], directory: true) == null) return;
        for (var index = 0; index < 5; index++) File.WriteAllText(Path.Combine(roots[0], $"file{index}"), "");
        File.WriteAllText(Path.Combine(roots[1], "small"), "");
        File.WriteAllText(Path.Combine(roots[2], "small"), "");
        var snapshot = new OrphanReferenceIndex.ReservationSnapshot(payloadEntryLimit: 4);
        _ = new OrphanReferenceIndex(new TorrentInventory(), default, roots, snapshot: snapshot, payloadReservations: roots);
        Assert.Equal(4, snapshot.PayloadEntryCount);
        Assert.All(snapshot.Payloads.Values, Assert.Null);
    }

    [Fact]
    public void PreviewBatchMustRevalidateAllCachedManifestsBeforePublishingActions()
    {
        if (!OperatingSystem.IsLinux()) return;
        var reserved = Directory.CreateDirectory(Path.Combine(_root, "reserved")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(reserved, "nested")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(reserved, true) == null) return;
        var candidate = Path.Combine(_root, "candidate"); File.WriteAllText(candidate, "keep");
        var snapshot = new OrphanReferenceIndex.ReservationSnapshot(previewBatch: true);
        var ownership = new OrphanReferenceIndex(new TorrentInventory(), default, [reserved], snapshot: snapshot, payloadReservations: [reserved]);
        Assert.True(ownership.CanRemove(candidate, false));
        Assert.True(snapshot.CompletePreviewBatch(default));
        using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
        { ArgumentList = { candidate, Path.Combine(nested, "late-alias") } })!;
        link.WaitForExit(); Assert.Equal(0, link.ExitCode);
        Assert.False(snapshot.CompletePreviewBatch(default));
        Assert.Equal("keep", File.ReadAllText(candidate));
    }

    [Fact]
    public void SharedPreviewRetainsEachDirectoryManifestOnceAcrossOwnerExclusions()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "reservation")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(directory, directory: true) == null) return;
        for (var index = 0; index < 1000; index++)
            File.WriteAllText(Path.Combine(directory, $"file{index}"), "reserved");
        var candidates = Enumerable.Range(0, 100).Select(index => Path.Combine(_root, $"candidate{index}")).ToArray();
        foreach (var candidate in candidates) File.WriteAllText(candidate, "independent");
        var snapshot = new OrphanReferenceIndex.ReservationSnapshot();
        MappedPayloadReferences.DirectoryPayloadManifest? first = null;
        foreach (var candidate in candidates)
        {
            var reserved = candidates.Where(path => path != candidate).Append(directory);
            var ownership = new OrphanReferenceIndex(new TorrentInventory(), default, reserved, snapshot: snapshot, payloadReservations: [directory]);
            Assert.True(ownership.CanRemove(candidate, directory: false));
            var manifest = Assert.Single(snapshot.Payloads).Value;
            Assert.NotNull(manifest);
            first ??= manifest;
            Assert.Same(first, manifest);
            Assert.Equal(1001, snapshot.PayloadEntryCount);
        }
        if (OperatingSystem.IsLinux())
        {
            var external = Path.Combine(_root, "alias");
            using var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln")
            { ArgumentList = { Path.Combine(directory, "file0"), external } })!;
            link.WaitForExit(); Assert.Equal(0, link.ExitCode);
            var ownership = new OrphanReferenceIndex(new TorrentInventory(), default, [directory], snapshot: snapshot, payloadReservations: [directory]);
            Assert.False(ownership.CanRemove(external, directory: false));
        }
    }

    [Fact]
    public void NestedSiblingDiscoveryAndAggregateManifestBudgetsAreBounded()
    {
        var tree = Directory.CreateDirectory(Path.Combine(_root, "tree")).FullName;
        if (RecycleFileIdentity.ReadIndependentPath(tree, directory: true) == null) return;
        var nested = Directory.CreateDirectory(Path.Combine(tree, "z-nested")).FullName;
        for (var index = 0; index < 4; index++)
        {
            File.WriteAllText(Path.Combine(tree, $"file{index}"), "");
            File.WriteAllText(Path.Combine(nested, $"file{index}"), "");
        }
        Assert.Null(MappedPayloadReferences.ReadDirectoryPayload(tree, default, TimeSpan.FromSeconds(30), false, entryLimit: 8));
        Assert.Equal(10, MappedPayloadReferences.ReadDirectoryPayload(tree, default, TimeSpan.FromSeconds(30), false, entryLimit: 10)?.EntryCount);

        var reservations = Enumerable.Range(0, 3).Select(index => Directory.CreateDirectory(Path.Combine(_root, $"reservation{index}")).FullName).ToArray();
        foreach (var reservation in reservations) File.WriteAllText(Path.Combine(reservation, "file"), "");
        var snapshot = new OrphanReferenceIndex.ReservationSnapshot(payloadEntryLimit: 4);
        var candidate = Path.Combine(_root, "candidate"); File.WriteAllText(candidate, "");
        var indexProof = new OrphanReferenceIndex(new TorrentInventory(), default, reservations, snapshot: snapshot, payloadReservations: reservations);
        Assert.Equal(4, snapshot.PayloadEntryCount);
        Assert.NotNull(snapshot.Payloads[reservations[0]]);
        Assert.NotNull(snapshot.Payloads[reservations[1]]);
        Assert.Null(snapshot.Payloads[reservations[2]]);
        Assert.Null(indexProof.CanRemove(candidate, directory: false));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
