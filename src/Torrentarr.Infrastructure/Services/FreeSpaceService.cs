using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

/// <summary>One coordinated allocation pass across every client's shared storage.</summary>
public class FreeSpaceService(
    ILogger<FreeSpaceService> logger, TorrentarrConfig config,
    ITorrentClientRegistry registry, TorrentarrDbContext db, FreeSpaceObservations? observations = null, ISeedingService? seeding = null,
    TorrentAutomationService? automation = null) : IFreeSpaceService
{
    private const string PausedTag = TorrentTags.FreeSpacePaused;
    private readonly PathMappingService _paths = new();
    public record StorageSpace(string Identity, long TotalBytes, long FreeBytes);
    private sealed record Monitor(string Client, FreeSpaceMonitorConfig Config, StorageSpace? Space, string? Error, bool RecoveryOnly = false);

    protected virtual string IdentifyStorage(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.Directory) == 0) throw new IOException("Monitor path is not a directory.");
        using (var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator()) entries.MoveNext();
        return StorageIdentity(path);
    }

    // Virtual so allocation tests can supply disk budgets without depending on the test machine.
    protected virtual StorageSpace ReadSpace(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceEx(path, out var available, out var total, out _))
                throw new IOException("Cannot measure monitor volume.", new System.ComponentModel.Win32Exception());
            return new(IdentifyStorage(path), checked((long)total), checked((long)available));
        }
        var drive = new DriveInfo(path);
        return new(IdentifyStorage(path), drive.TotalSize, drive.AvailableFreeSpace);
    }

    internal static string StorageIdentity(string path, bool distinguishMounts = false)
    {
        path = Path.GetFullPath(path);
        if (OperatingSystem.IsLinux())
        {
            var resolved = RealPath(path, IntPtr.Zero);
            if (resolved == IntPtr.Zero) throw new IOException("Cannot resolve monitor path.", new System.ComponentModel.Win32Exception());
            try { path = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(resolved)!; }
            finally { Free(resolved); }
            // Device numbers identify bind mounts of the same filesystem as one budget.
            var mount = ReadLinuxStorageMounts().Where(candidate => StorageConfigMigration.Contains(candidate.MountPoint, path))
                .OrderByDescending(candidate => candidate.MountPoint.Length).FirstOrDefault();
            if (mount == null) throw new IOException("Cannot identify monitor filesystem.");
            return distinguishMounts ? mount.Id : mount.Device;
        }
        if (OperatingSystem.IsWindows()) return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? Path.GetPathRoot(path)!.ToUpperInvariant() : WindowsVolume(path);
        var volume = DriveInfo.GetDrives().Where(d => StorageConfigMigration.Contains(d.Name, path))
            .OrderByDescending(d => d.Name.Length).FirstOrDefault();
        return volume?.Name ?? throw new IOException("Cannot identify monitor filesystem.");
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, IntPtr buffer);
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);

    internal sealed record LinuxStorageMount(string Id, string Device, string Root, string MountPoint, string Filesystem = "", string SuperOptions = "", string Source = "")
    {
        internal bool IsSmb => Filesystem is "cifs" or "smb3";
    }
    internal static IEnumerable<LinuxStorageMount> ReadLinuxStorageMounts()
    {
        foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            if (ParseLinuxStorageMount(line) is { } mount) yield return mount;
    }

    // Identity checks read mountinfo afresh. Do not allocate strings for the unused fields of each record.
    internal static LinuxStorageMount? ParseLinuxStorageMount(string line)
    {
        var text = line.AsSpan();
        ReadOnlySpan<char> id = default, device = default, root = default, mountPoint = default;
        ReadOnlySpan<char> filesystem = default, source = default;
        var index = 0;
        var separator = -1;
        foreach (var range in text.Split(' '))
        {
            var field = text[range];
            switch (index)
            {
                case 0: id = field; break;
                case 2: device = field; break;
                case 3: root = field; break;
                case 4: mountPoint = field; break;
            }
            if (separator < 0 && index >= 5 && field.SequenceEqual("-")) separator = index;
            else if (separator >= 0)
            {
                if (index == separator + 1) filesystem = field;
                else if (index == separator + 2) source = field;
                else if (index == separator + 3)
                    return new(id.ToString(), device.ToString(), UnescapeMount(root.ToString()), UnescapeMount(mountPoint.ToString()),
                        filesystem.ToString(), field.ToString(), UnescapeMount(source.ToString()));
            }
            index++;
        }
        return null;
    }

    private static string UnescapeMount(string value) => value.Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
    private static string WindowsVolume(string path)
    {
        var mount = new System.Text.StringBuilder(32768);
        var volume = new System.Text.StringBuilder(1024);
        if (!GetVolumePathName(path, mount, mount.Capacity) || !GetVolumeNameForVolumeMountPoint(mount.ToString(), volume, volume.Capacity))
            throw new IOException("Cannot identify monitor volume.", new System.ComponentModel.Win32Exception());
        return volume.ToString();
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string path, out ulong available, out ulong total, out ulong free);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, System.Text.StringBuilder volumePath, int length);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mount, System.Text.StringBuilder volume, int length);

    private List<Monitor> ReadMonitors()
    {
        var result = new List<Monitor>();
        var measured = new Dictionary<string, StorageSpace>(StringComparer.Ordinal);
        foreach (var (id, client) in config.GetAllTorrentClients().Where(c => !c.Value.Disabled))
            foreach (var monitor in client.FreeSpace.Where(m => m.Enabled))
            {
                try
                {
                    if (!measured.TryGetValue(monitor.Path, out var space)) measured[monitor.Path] = space = ReadSpace(monitor.Path);
                    result.Add(new(id, monitor, space, null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    logger.LogWarning(ex, "FreeSpace: [{Client}] Cannot read {Path}; affected downloads will be paused", id, monitor.Path);
                    result.Add(new(id, monitor, null, ex.Message));
                }
            }
        return result;
    }

    public Task<IReadOnlyList<FreeSpaceStats>> GetFreeSpaceStatsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = config.BeginOperation();
        var monitors = ReadMonitors();
        return Task.FromResult<IReadOnlyList<FreeSpaceStats>>(monitors.Select(m =>
        {
            var reserve = m.Space == null ? FreeSpaceThreshold.Parse(m.Config.Limit)
                : monitors.Where(other => other.Space?.Identity == m.Space.Identity).Max(other => FreeSpaceThreshold.Parse(other.Config.Limit));
            var allocation = observations?.Get(db, m.Client, m.Config.Path, config.Revision);
            return new FreeSpaceStats
            {
                ClientInstanceId = m.Client,
                Path = m.Config.Path,
                Error = m.Error,
                CommittedBytes = allocation?.CommittedBytes,
                RemainingAllocationBytes = allocation?.RemainingBytes,
                LastCompletedPass = allocation?.CompletedAt,
                BlockedReason = allocation?.BlockedReason,
                EnforcementFailed = allocation?.EnforcementFailed,
                AllocationVerificationStartedAt = allocation?.StartedAt,
                TotalBytes = m.Space?.TotalBytes ?? 0,
                FreeBytes = m.Space?.FreeBytes ?? 0,
                ThresholdBytes = reserve,
                BelowThreshold = m.Space == null || m.Space.FreeBytes < reserve
            };
        }).ToList());
    }

    private static string? VerifiedSavePath(TorrentInfo torrent, TorrentClientInstanceConfig settings, PathMappingService paths)
    {
        var mapping = paths.Resolve(torrent.SavePath, settings.Maintenance.PathMappings);
        return mapping is { LocalPath: { } path, LocalRoot: { } root } && paths.ValidateLocalPath(path, root) == null
            ? path : null;
    }

    private string? VerifiedSavePath(FreeSpaceTorrent item) =>
        config.GetTorrentClient(item.InstanceName) is { Disabled: false } settings
            ? VerifiedSavePath(item.Torrent, settings, _paths) : null;

    internal static bool AllowsUnallocatedResume(TorrentarrConfig config, TorrentInfo torrent,
        TorrentClientInstanceConfig settings, Func<string, string>? identify = null)
    {
        if (torrent.Progress >= 1) return true;
        if (settings.FreeSpace.Any(m => m.Enabled)) return false;
        var monitors = config.GetAllTorrentClients().Values.Where(c => !c.Disabled)
            .SelectMany(c => c.FreeSpace.Where(m => m.Enabled)).ToArray();
        if (monitors.Length == 0) return true;
        try
        {
            if (VerifiedSavePath(torrent, settings, new()) is not { } path) return false;
            identify ??= p => (File.GetAttributes(p) & FileAttributes.Directory) != 0
                ? StorageIdentity(p) : throw new IOException("Storage path is not a directory.");
            var disk = identify(path);
            return monitors.All(m => identify(m.Path) != disk);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private Monitor? Match(FreeSpaceTorrent item, List<Monitor> monitors, bool verifiedOnly, out bool identified)
    {
        identified = false;
        var client = config.GetTorrentClient(item.InstanceName);
        if (client == null || client.Disabled) return null;
        var local = verifiedOnly ? VerifiedSavePath(item) : client.Maintenance.PathMappings.Count > 0
            ? _paths.MapToLocal(item.Torrent.SavePath, client.Maintenance.PathMappings)
            : Path.IsPathFullyQualified(item.Torrent.SavePath) ? item.Torrent.SavePath : null;
        var own = monitors.Where(m => m.Client.Equals(item.InstanceName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (local != null)
        {
            var prefix = own.Where(m => StorageConfigMigration.Contains(m.Config.Path, local))
                .OrderByDescending(m => m.Config.Path.Length).FirstOrDefault();
            if (prefix is { Space: null }) return prefix;
            // Find the actual nearest directory for a not-yet-created save path.
            // Permission or other probe failures never prove a directory is absent.
            var probe = local;
            while (probe != null)
            {
                try
                {
                    var identity = IdentifyStorage(probe);
                    identified = true;
                    if (prefix?.Space?.Identity == identity) return prefix;
                    var sameDisk = own.FirstOrDefault(m => m.Space?.Identity == identity);
                    if (sameDisk != null) return sameDisk;
                    return monitors.FirstOrDefault(m => m.Space?.Identity == identity);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(probe));
                    probe = parent != null && StorageConfigMigration.Contains(prefix?.Config.Path ?? local, parent)
                        ? parent : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    break;
                }
            }
        }
        if (own.Count > 0) logger.LogWarning("FreeSpace: [{Client}] No monitor matches torrent {Hash} save path {Path}", item.InstanceName, item.Torrent.Hash, item.Torrent.SavePath);
        return null;
    }

    public Task<FreeSpacePassResult> ProcessAsync(IReadOnlySet<string> managedCategories, CancellationToken cancellationToken = default)
        => ProcessCoreAsync(managedCategories, null, cancellationToken);

    public Task<FreeSpacePassResult> ProcessScheduledAsync(IReadOnlySet<string> managedCategories, TorrentScanSchedule schedule, CancellationToken cancellationToken = default)
        => ProcessCoreAsync(managedCategories, schedule, cancellationToken);

    private async Task<FreeSpacePassResult> ProcessCoreAsync(IReadOnlySet<string> managedCategories, TorrentScanSchedule? schedule, CancellationToken cancellationToken)
    {
        using var configuration = config.BeginOperation();
        var revision = config.Revision;
        var verificationStartedAt = DateTimeOffset.UtcNow;
        if (observations != null) await observations.ReconcileAsync(db, config, cancellationToken);
        using var logScope = logger.BeginScope(new Dictionary<string, object> { ["Operation"] = "FreeSpaceCycle", ["CycleId"] = Guid.NewGuid().ToString("N") });
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        List<Monitor> monitors = managedCategories.Count == 0 ? [] : ReadMonitors();
        var allocationEnabled = monitors.Count > 0;
        var enabledClients = config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled).ToArray();
        var retiredClients = managedCategories.Count == 0 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : enabledClients.Where(pair => !pair.Value.FreeSpace.Any(m => m.Enabled)).Select(pair => pair.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ownedPauseKeys = ReadObservedStoragePauseKeys(enabledClients.Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var retiredPauseKeys = ownedPauseKeys.Where(key => retiredClients.Contains(key[..key.IndexOf('|')])).ToHashSet(StringComparer.Ordinal);
        if (!allocationEnabled && ownedPauseKeys.Count == 0 && !TorrentStateCommands.HasPendingStorageCommands(db))
        {
            logger.LogDebug("FreeSpace: skipped; no enabled allocation or pending storage commands");
            return new(0, 0, 0, false);
        }
        logger.LogInformation("FreeSpace: cycle started; managedCategories={Count}", managedCategories.Count);
        var inventory = await FreeSpaceInventory.ReadAsync(config, registry, logger, cancellationToken, db);
        // A confirmed resume is reconciled before its commitment is released. Preserve
        // the command evidence if updating its pause markers or timestamp fails.
        foreach (var item in inventory.Torrents)
        {
            var pendingCommand = TorrentStateCommands.PendingCommand(db, item.Torrent);
            if (pendingCommand != null && TorrentStateCommands.StorageRollbackOutcome(pendingCommand) != null
                && TorrentStateCommands.PendingStorageRollback(db, item.Torrent) is { } rollback)
            {
                try { await FinishPauseRollbackAsync(item, rollback, cancellationToken); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "FreeSpace: [{Client}] Known pause outcome; marker rollback pending for {Hash}", item.InstanceName, item.Torrent.Hash);
                }
                continue;
            }
            if (pendingCommand is { Kind: TorrentStateCommands.Pause or TorrentStateCommands.Resume }
                && TorrentStateCommands.CanObserveOutcome(pendingCommand, item.ObservationStartedAt)
                && (TorrentStateCommands.StorageDownloadCompleted(item.Torrent)
                    || pendingCommand.Kind == TorrentStateCommands.Pause && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State)
                    || pendingCommand.Kind == TorrentStateCommands.Resume && TorrentStateCommands.StorageResumeObserved(item.Torrent)))
            {
                try
                {
                    var current = await ReadCurrentAsync(item, cancellationToken);
                    if (current == null || !TorrentStateCommands.CanObserveOutcome(pendingCommand, current.ObservationStartedAt)) continue;
                    if (pendingCommand.Kind == TorrentStateCommands.Resume && TorrentStateCommands.StorageResumeObserved(current.Torrent))
                    {
                        await FinishResumeAsync(current, cancellationToken);
                        if (OwnsRoutinePause(current))
                            MaintenancePersistence.Write(db, MaintenancePersistence.Key(current.InstanceName, current.Torrent.Hash, "routine-pause"), new PauseAttribution());
                    }
                    else if (pendingCommand.Kind == TorrentStateCommands.Pause && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(current.Torrent.State))
                        ClaimPause(current, observedStopped: true);
                    else if (TorrentStateCommands.StorageDownloadCompleted(current.Torrent))
                        await ClearPauseAsync(current, cancellationToken);
                    else continue;
                    TorrentStateCommands.Reconcile(db, current.Torrent, current.ObservationStartedAt, pendingCommand.Kind);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "FreeSpace: [{Client}] Storage command outcome observed but pause evidence could not be reconciled for {Hash}",
                        item.InstanceName, item.Torrent.Hash);
                }
            }
            else
            {
                TorrentStateCommands.Reconcile(db, item.Torrent, item.ObservationStartedAt);
                if (pendingCommand == null && ownedPauseKeys.Contains(StoragePauseKey(item))
                    && (TorrentStateCommands.StorageResumeObserved(item.Torrent) || TorrentStateCommands.StorageDownloadCompleted(item.Torrent))
                    && IsOwnedObservedPause(item))
                {
                    try
                    {
                        if (config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                            && ReferenceEquals(registry.GetClient(item.InstanceName), item.Client)
                            && await ReadCurrentAsync(item, cancellationToken) is { } observed && IsOwnedObservedPause(observed)
                            && TorrentStateCommands.PendingCommand(db, observed.Torrent) == null)
                        {
                            if (TorrentStateCommands.StorageResumeObserved(observed.Torrent))
                                await FinishResumeAsync(observed, cancellationToken);
                            else if (TorrentStateCommands.StorageDownloadCompleted(observed.Torrent))
                                await ClearPauseAsync(observed, cancellationToken);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "FreeSpace: [{Client}] Unable to retire verified pause marker after an observed state change", item.InstanceName);
                    }
                }
            }
        }
        TorrentStateCommands.ReconcileAbsent(db, inventory);
        bool InManagedCategory(FreeSpaceTorrent item)
        {
            var owner = CategoryRoutingHelper.ResolveProcessingCategory(config, item.Torrent.Category, item.InstanceName);
            return !item.Torrent.IsAutomationExcluded() && (owner != null && managedCategories.Contains(owner, StringComparer.Ordinal)
                || string.IsNullOrEmpty(item.Torrent.Category) && managedCategories.Contains(""));
        }
        bool IsOwnedObservedPause(FreeSpaceTorrent item)
        {
            var claim = FreeSpacePauseGuard.Read(db, item.Torrent);
            return item.Torrent.AddedOn > 0 && claim.Owned && claim.PauseObserved;
        }
        bool UnverifiedPauseMarker(TorrentInfo torrent) => torrent.EndpointBinding != null
            && !FreeSpacePauseGuard.Read(db, torrent).Owned && FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent);
        bool RetiredOwnerNeedsReconciliation(FreeSpaceTorrent item) =>
            retiredPauseKeys.Contains(StoragePauseKey(item)) && IsOwnedObservedPause(item);
        if (retiredPauseKeys.Count > 0)
        {
            foreach (var heldClient in inventory.Torrents.Where(i => retiredPauseKeys.Contains(StoragePauseKey(i))
                         && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(i.Torrent.State) && !IsOwnedObservedPause(i))
                         .Select(i => i.InstanceName).Distinct(StringComparer.OrdinalIgnoreCase))
                logger.LogWarning("FreeSpace: [{Client}] Retired storage pause cannot be attributed to the current endpoint. Review the pause marker in the torrent client.", heldClient);
            foreach (var item in inventory.Torrents.Where(i => InManagedCategory(i) && RetiredOwnerNeedsReconciliation(i)))
            {
                if (config.GetTorrentClient(item.InstanceName)?.AutoResume != true
                    || !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State) || VerifiedSavePath(item) is not { } path
                    || monitors.Any(monitor => monitor.Client == item.InstanceName && monitor.Config.Path == path)) continue;
                try
                {
                    // The retired policy no longer reserves bytes, but capacity and the mount must still be verified.
                    monitors.Add(new(item.InstanceName, new() { Path = path, Limit = "0" }, ReadSpace(path), null, RecoveryOnly: true));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    logger.LogWarning(ex, "FreeSpace: storage-owned pause cannot be released until its mapped volume is accessible");
                }
            }
        }
        if (monitors.Count == 0) return new(0, 0, 0, false);
        var activeMonitors = monitors.Where(m => !m.RecoveryOnly).ToList();
        var assignments = inventory.Torrents.Select(item =>
        {
            var requireVerifiedPath = retiredClients.Contains(item.InstanceName);
            var eligibleMonitors = requireVerifiedPath && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State)
                && !RetiredOwnerNeedsReconciliation(item) ? activeMonitors : monitors;
            var monitor = Match(item, eligibleMonitors, requireVerifiedPath, out var identified);
            return (Item: item, Monitor: monitor, IndependentlyIdentified: requireVerifiedPath && identified);
        }).ToList();
        if (allocationEnabled && schedule != null && inventory.Complete)
            await RestoreLegacyClaimsAsync(assignments.Where(a => a.Monitor is { RecoveryOnly: false }
                && !retiredClients.Contains(a.Item.InstanceName)).Select(a => a.Item), cancellationToken);
        var pathsResolved = assignments.All(a => a.Monitor != null || a.IndependentlyIdentified
            || !TorrentPolicyHelper.IsFreeSpaceDownloadState(a.Item.Torrent.State)
            || TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(a.Item.Torrent.State)
                && TorrentStateCommands.PendingCommand(db, a.Item.Torrent) == null);
        if (!pathsResolved) logger.LogWarning("FreeSpace: unresolved download locations; automatic resumes withheld");
        static string Key(Monitor m) => m.Space?.Identity ?? $"unavailable:{m.Client}:{m.Config.Path}";
        int paused = 0, resumed = 0;
        var resumesWithheld = !pathsResolved || monitors.Any(m => m.Space == null);
        var groups = monitors.GroupBy(Key).ToList();
        var intervals = groups.ToDictionary(group => group.Key, group =>
            group.Select(m => m.Client).Concat(assignments.Where(a => a.Monitor != null && Key(a.Monitor) == group.Key)
                .Select(a => a.Item.InstanceName)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Min(id => config.GetTorrentClient(id)!.TorrentScanIntervalSeconds), StringComparer.Ordinal);
        var due = schedule?.TakeDue(intervals, config.Revision);
        foreach (var group in groups.Where(group => due == null || due.Contains(group.Key)))
        {
            var rows = group.ToList();
            var itemMonitors = assignments.Where(a => a.Monitor != null && Key(a.Monitor) == group.Key)
                .ToDictionary(a => a.Item, a => a.Monitor!);
            var items = itemMonitors.Keys;
            var available = rows.Min(m => m.Space?.FreeBytes ?? 0);
            var reserve = rows.Max(m => FreeSpaceThreshold.Parse(m.Config.Limit));
            logger.LogInformation("FreeSpace: storage {Storage}, available={Available}, reserve={Reserve}, inventoryComplete={Complete}", group.Key, available, reserve, inventory.Complete);
            // Saturate subtraction so very large torrent inventories cannot overflow into free space.
            long remaining = available >= reserve ? available - reserve : -1;
            long committed = 0;
            // Keep space for eligible old pauses without counting unsent resumes as committed.
            long planned = 0;
            void Reserve(long bytes)
            {
                bytes = Math.Max(0, bytes);
                committed += Math.Min(bytes, long.MaxValue - committed);
                remaining = bytes > remaining ? -1 : remaining - bytes;
            }
            bool Managed(FreeSpaceTorrent item)
            {
                if (!InManagedCategory(item)) return false;
                var stopped = TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State);
                if (rows.Any(m => m.Client.Equals(item.InstanceName, StringComparison.OrdinalIgnoreCase)
                    && (!m.RecoveryOnly || stopped && RetiredOwnerNeedsReconciliation(item)))) return true;
                // A verified paused download can borrow the peer's allocation, never its pause policy.
                return stopped && retiredClients.Contains(item.InstanceName) && !itemMonitors[item].RecoveryOnly
                    && monitors.All(m => m.Space != null);
            }
            var pending = items.ToDictionary(i => i, i => TorrentStateCommands.PendingCommand(db, i.Torrent));
            bool Committed(FreeSpaceTorrent item) => pending[item] != null
                || TorrentPolicyHelper.IsFreeSpaceDownloadState(item.Torrent.State)
                    && !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State);
            var unknownCommitment = items.Any(i => Committed(i) && i.Torrent.ObservedAmountLeft is not >= 0);
            var unknownPaused = false;
            if (unknownCommitment)
            {
                resumesWithheld = true;
                logger.LogWarning("FreeSpace: storage {Storage} has a download with unknown remaining bytes; resumes withheld", group.Key);
            }
            foreach (var item in items.Where(i => !Managed(i) && Committed(i)))
                if (item.Torrent.ObservedAmountLeft is >= 0 and { } bytes) Reserve(bytes);

            var safe = rows.All(m => m.Space != null) && pathsResolved && !unknownCommitment;
            var capacityBlocked = false;
            var actionFailed = false;
            var allocationUncertain = false;
            var resumes = new List<(FreeSpaceTorrent Item, Func<Task> Run)>();
            var mappedResumes = new List<(FreeSpaceTorrent Target, TorrentStateCommands.Dispatch Command, Func<Task<bool>> Verify, Func<TorrentInfo, Task<bool>> VerifyFinal, bool Reserved, long Needed, Action Complete)>();
            var managed = items.Where(Managed).ToArray();
            var urgent = new Dictionary<FreeSpaceTorrent, DateTimeOffset>();
            var now = DateTimeOffset.UtcNow;
            if (safe && remaining >= 0 && automation != null)
            {
                foreach (var client in managed.Where(i => TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(i.Torrent.State))
                    .GroupBy(i => i.InstanceName, StringComparer.OrdinalIgnoreCase))
                {
                    var starts = automation.UpcomingRecoveryStarts(db, client.Key, client.Select(i => i.Torrent), now, cancellationToken);
                    foreach (var item in client)
                        if (starts.TryGetValue(item.Torrent.Hash, out var deadline)
                            && config.GetTorrentClient(item.InstanceName) is { AutoResume: true } clientConfig
                            && TrackerRecovery.ExclusionReason(config, clientConfig, item.Torrent) == null)
                        {
                            try
                            {
                                if (await HasMarker(item, cancellationToken) || OwnsRoutinePause(item))
                                    urgent[item] = deadline;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                logger.LogWarning(ex, "FreeSpace: cannot verify pause attribution for HnR priority on {Hash}", item.Torrent.Hash);
                            }
                        }
                }
            }

            // Pending commands can still consume storage. Account for them before allocating new resumes.
            var ordered = managed.OrderBy(i => pending[i] != null ? 0 : 1)
                .ThenBy(i => urgent.Count == 0 ? 0 : !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(i.Torrent.State) ? 0
                    : urgent.ContainsKey(i) ? 1 : 2)
                .ThenBy(i => urgent.GetValueOrDefault(i)).ThenBy(i => i.Torrent.AddedOn);
            foreach (var item in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                    throw new ConfigurationBusyException("Free-space processing deferred for a configuration change.");
                var operation = "read pause marker";
                var commitmentAccounted = false;
                var latestRemaining = item.Torrent.ObservedAmountLeft;
                try
                {
                    var torrent = item.Torrent;
                    var download = TorrentPolicyHelper.IsFreeSpaceDownloadState(torrent.State);
                    var stopped = TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(torrent.State);
                    var recoveryOnly = itemMonitors[item].RecoveryOnly;
                    var borrowingStorage = retiredClients.Contains(item.InstanceName) && !recoveryOnly;
                    var knownNeeded = torrent.ObservedAmountLeft is >= 0;
                    if (!knownNeeded && (download || pending[item] != null))
                    {
                        if (stopped && pending[item] == null) unknownPaused = true;
                        resumesWithheld = true;
                        // Unknown bytes alone do not justify pausing. Still protect a demonstrably breached reserve.
                        if (!download || stopped || pending[item] != null || rows[0].Space != null && remaining > 0)
                        {
                            logger.LogInformation("FreeSpace: [{Client}] Skipping {Hash}: remaining bytes are unavailable", item.InstanceName, torrent.Hash);
                            continue;
                        }
                    }
                    var needed = Math.Max(0, torrent.ObservedAmountLeft.GetValueOrDefault());
                    var fits = knownNeeded && rows[0].Space != null && remaining > planned && remaining - planned > needed;

                    var retryInterval = config.GetTorrentClient(item.InstanceName)!.TorrentScanIntervalSeconds;
                    var retry = pending[item] is { } prior && download
                        && TorrentStateCommands.CanRetry(prior, stopped ? TorrentStateCommands.Resume : TorrentStateCommands.Pause,
                            item.ObservationStartedAt, retryInterval)
                        && (stopped ? fits && safe && config.GetTorrentClient(item.InstanceName)?.AutoResume == true : !fits);
                    if (pending[item] != null && !retry)
                    {
                        // Include outstanding downloads even during a transient recheck or a
                        // category change. No other torrent is affected if the budget covers it.
                        Reserve(needed);
                        if (!fits)
                        {
                            safe = false;
                            allocationUncertain = true;
                            resumesWithheld = true;
                        }
                        logger.LogDebug("FreeSpace: [{Client}] Awaiting reconciliation of {Action} for {Hash}",
                            item.InstanceName, pending[item]!.Kind, torrent.Hash);
                        continue;
                    }
                    await RetireOldClaimAsync(item, cancellationToken);
                    var marked = await HasMarker(item, cancellationToken);
                    var claim = marked ? FreeSpacePauseGuard.Read(db, torrent) : new PauseAttribution();
                    logger.LogDebug("FreeSpace: [{Client}] Evaluating [{Name}] ({Hash}): state={State}, marker={Marked}, remaining={Remaining}, needed={Needed}, resumesAllowed={Safe}",
                        item.InstanceName, torrent.Name, torrent.Hash, torrent.State, marked, remaining, torrent.AmountLeft, safe);
                    operation = "reconcile pause marker";
                    if (!download)
                    {
                        if (marked && torrent.State.Contains("checking", StringComparison.OrdinalIgnoreCase))
                            ClaimPause(item);
                        else if (torrent.Progress >= 1 && torrent.ObservedAmountLeft == 0
                            && TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State))
                            await ClearPauseAsync(item, cancellationToken);

                        logger.LogDebug("FreeSpace: [{Client}] Skipping {Hash}: not downloading", item.InstanceName, torrent.Hash);
                        continue;
                    }
                    var routineOwned = stopped && OwnsRoutinePause(item);
                    if (stopped && marked) ClaimPause(item, observedStopped: true);
                    // A client snapshot can still look stalled while a previously accepted pause takes effect.
                    // Keep the claim until the download actually runs again or a managed resume succeeds.
                    if (!stopped && marked && fits)
                    {
                        if (!claim.Owned)
                            await FinishResumeAsync(item, cancellationToken);
                        else if ((claim.PauseObserved || torrent.DownloadSpeed > 0)
                            && await ReadCurrentAsync(item, cancellationToken) is { } running
                            && (claim.PauseObserved || running.Torrent.DownloadSpeed > 0)
                            && TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(running.Torrent.State))
                            await FinishResumeAsync(running, cancellationToken);
                    }
                    var capacityBlockedBefore = capacityBlocked;
                    if (!fits) capacityBlocked = true;
                    if (!fits && !stopped)
                    {
                        operation = "mark and pause torrent";
                        FreeSpaceTorrent? current;
                        try { current = await ReadCurrentAsync(item, cancellationToken, includeExcluded: true); }
                        catch { latestRemaining = null; throw; }
                        latestRemaining = current?.Torrent.ObservedAmountLeft;
                        if (current == null || current.Torrent.IsAutomationExcluded() || !HasVerifiedMutationMetadata(current)
                            || !TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(current.Torrent.State))
                        {
                            // A fresh invalid target is not evidence that the earlier allocation disappeared.
                            if (current == null) unknownCommitment = true;
                            else if (TorrentPolicyHelper.IsFreeSpaceDownloadState(current.Torrent.State)
                                && !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(current.Torrent.State))
                            {
                                if (latestRemaining is >= 0)
                                {
                                    if (rows[0].Space != null && remaining > planned && remaining - planned > latestRemaining.Value)
                                        capacityBlocked = capacityBlockedBefore;
                                    Reserve(latestRemaining.Value);
                                }
                                else unknownCommitment = true;
                            }
                            else capacityBlocked = capacityBlockedBefore;
                            safe = false;
                            resumesWithheld = true;
                            continue;
                        }
                        // A retry can follow an earlier possibly accepted pause whose process exited before saving ownership.
                        // Preserve that earlier claim; a rejected retry is not evidence that the earlier request was refused.
                        if (pending[item] is { Kind: TorrentStateCommands.Pause } previous
                            && !FreeSpacePauseGuard.Read(db, current.Torrent).Owned
                            && TorrentStateCommands.CanRetry(previous, TorrentStateCommands.Pause, current.ObservationStartedAt, retryInterval))
                            ClaimPause(current, observedStopped: false);
                        var command = TorrentStateCommands.TryDispatch(db, current.Torrent, TorrentStateCommands.Pause,
                            observationStartedAt: current.ObservationStartedAt, retryIntervalSeconds: retryInterval, prepareStoragePause: true);
                        if (command == null)
                        {
                            if (latestRemaining is >= 0) Reserve(latestRemaining.Value);
                            else unknownCommitment = true;
                            safe = false;
                            allocationUncertain = true;
                            resumesWithheld = true;
                            continue;
                        }
                        using var failure = FailureObservation.Begin();
                        var sent = false;
                        var outcomeRecorded = false;
                        string? rollbackMarker = null;
                        try
                        {
                            if (!await HasClientMarker(current, cancellationToken))
                            {
                                // Journal only after the backing store was freshly observed absent, immediately before writing it.
                                void PrepareMarker(string store)
                                {
                                    var preparing = TorrentStateCommands.TryRecordOutcome(db, command, "preparing-pause", rollbackMarker: store);
                                    if (preparing == null && command.Persisted)
                                    {
                                        outcomeRecorded = true;
                                        unknownCommitment = true;
                                        throw new IOException("Free-space pause preparation was superseded.");
                                    }
                                    command = preparing ?? command;
                                    rollbackMarker = store == "tag" ? null : store;
                                }
                                if (Tagless(current))
                                {
                                    PrepareMarker("library");
                                    await TaglessTorrentLibraryHelper.SetFreeSpacePausedAsync(db, current.Torrent.Hash,
                                        current.Torrent.Category, current.InstanceName, true, cancellationToken, current.Torrent.AddedOn, current.Torrent.EndpointBinding);
                                }
                                else
                                {
                                    try
                                    {
                                        await SetClientTagAsync(current, true, cancellationToken, () => PrepareMarker("tag"), verified =>
                                        {
                                            if (command.Persisted && TorrentStateCommands.PendingCommand(db, verified) != command.Receipt)
                                                return false;
                                            rollbackMarker = "tag";
                                            return true;
                                        });
                                    }
                                    catch (MutationNotDispatchedException)
                                    {
                                        // The tag itself was never sent. Do not remove a marker another actor may have added.
                                        rollbackMarker = null;
                                        unknownCommitment = true;
                                        throw;
                                    }
                                    catch
                                    {
                                        if (rollbackMarker == null) unknownCommitment = true;
                                        throw;
                                    }
                                }
                            }
                            var dispatching = TorrentStateCommands.TryRecordOutcome(db, command, "dispatching");
                            if (dispatching == null && command.Persisted)
                            {
                                outcomeRecorded = true;
                                unknownCommitment = true;
                                throw new IOException("Free-space pause admission was superseded.");
                            }
                            command = dispatching ?? command;
                            var dispatchPause = await RegisteredTorrentClient.PrepareRunningCommandAsync(current.Client,
                                current.Torrent.Hash, false, cancellationToken, single: true);
                            // The journal and native version probe can wait. Observe the target after both.
                            FreeSpaceTorrent? ready;
                            try { ready = await ReadCurrentAsync(current, cancellationToken, includeExcluded: true); }
                            catch { unknownCommitment = true; latestRemaining = null; throw; }
                            var readyNeeded = ready?.Torrent.ObservedAmountLeft;
                            latestRemaining = readyNeeded;
                            var receiptCurrent = ready != null && (!command.Persisted || TorrentStateCommands.PendingCommand(db, ready.Torrent) == command.Receipt);
                            if (!receiptCurrent) unknownCommitment = true;
                            var stillNeedsPause = readyNeeded is >= 0
                                ? rows[0].Space == null || remaining <= planned || remaining - planned <= readyNeeded.Value
                                : rows[0].Space == null || remaining <= 0;
                            if (ready == null || !HasVerifiedMutationMetadata(ready) || ready.Torrent.IsAutomationExcluded()
                                || ready.Torrent.AddedOn != command.Receipt.AddedOn || ready.Torrent.EndpointBinding != command.Receipt.EndpointBinding
                                || ready.Torrent.Category != command.Receipt.Category || ready.Torrent.SavePath != command.Receipt.SavePath
                                || ready.Torrent.ContentPath != command.Receipt.ContentPath
                                || !receiptCurrent
                                || !config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                                || !ReferenceEquals(registry.GetClient(current.InstanceName), current.Client)
                                || !TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(ready.Torrent.State) || !stillNeedsPause)
                            {
                                outcomeRecorded = true;
                                if (ready == null) unknownCommitment = true;
                                else if (TorrentPolicyHelper.IsFreeSpaceDownloadState(ready.Torrent.State)
                                    && !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(ready.Torrent.State))
                                {
                                    if (readyNeeded is >= 0)
                                    {
                                        Reserve(readyNeeded.Value);
                                        if (!stillNeedsPause) capacityBlocked = capacityBlockedBefore;
                                    }
                                    else unknownCommitment = true;
                                }
                                commitmentAccounted = true;
                                safe = false;
                                resumesWithheld = true;
                                await RollbackKnownPauseAsync(current, command, "superseded", rollbackMarker);
                                continue;
                            }
                            current = ready;
                            if (readyNeeded is >= 0) needed = readyNeeded.Value;
                            else unknownCommitment = true;
                            sent = true;
                            var accepted = await dispatchPause();
                            if (!accepted && TorrentStateCommands.IsDefinitiveRejection(failure.Failure))
                            {
                                outcomeRecorded = true;
                                await RollbackKnownPauseAsync(current, command, "rejected", rollbackMarker);
                                throw new IOException("Torrent client did not confirm free-space pause.");
                            }

                            // Only an accepted or potentially dispatched pause can establish ownership.
                            // The dispatch receipt already prevents competing state changes during preparation.
                            ClaimPause(current, observedStopped: false);
                            outcomeRecorded = true;
                            TorrentStateCommands.RecordOutcome(db, command, accepted ? "awaiting-observation" : "uncertain");
                            if (!accepted) throw new IOException("Torrent client did not confirm free-space pause.");
                        }
                        catch (Exception ex)
                        {
                            // A known rejection remains known even when marker rollback itself fails.
                            if (!outcomeRecorded)
                            {
                                if (!sent || ex is MutationNotDispatchedException)
                                    await RollbackKnownPauseAsync(current, command, "not-dispatched", rollbackMarker);
                                else
                                {
                                    try { ClaimPause(current, observedStopped: false); }
                                    finally { TorrentStateCommands.RecordOutcome(db, command, "uncertain"); }
                                }
                            }
                            throw;
                        }
                        paused++;
                        logger.LogInformation("FreeSpace: [{Client}] Paused {Hash}: insufficient available storage", item.InstanceName, torrent.Hash);
                        // An acknowledgement is not proof of a stopped download. Keep its
                        // allocation until an observation after the request confirms it.
                        var observed = await ReadCurrentAsync(current, cancellationToken);
                        if (observed != null && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(observed.Torrent.State))
                        {
                            ClaimPause(observed, observedStopped: true);
                            TorrentStateCommands.Reconcile(db, observed.Torrent, observed.ObservationStartedAt, TorrentStateCommands.Pause);
                        }
                        else
                        {
                            if (observed?.Torrent.ObservedAmountLeft is >= 0 and { } outstanding) Reserve(outstanding);
                            else unknownCommitment = true;
                            safe = false;
                            allocationUncertain = true;
                            resumesWithheld = true;
                        }
                    }
                    else if (fits && (!stopped || safe))
                    {
                        // Keep pending commands and deadline-priority H&R allocations; other pauses are not yet committed.
                        var reserved = !stopped || pending[item] != null || urgent.ContainsKey(item);
                        if (reserved) Reserve(needed);
                        if (stopped && safe && config.GetTorrentClient(item.InstanceName)?.AutoResume == true)
                        {
                            TrackerObservation.ResumeProof? resumeProof = null;
                            async Task<FreeSpaceTorrent?> FindEligibleResumeAsync(TorrentStateCommands.Dispatch? admitted = null,
                                bool? expectedUnverifiedMarker = null, TorrentInfo? currentInventory = null)
                            {
                                if (config.GetTorrentClient(item.InstanceName)?.AutoResume != true) return null;
                                FreeSpaceTorrent? fresh;
                                try
                                {
                                    fresh = currentInventory == null ? await ReadCurrentAsync(item, cancellationToken, includeExcluded: true)
                                    : item with { Torrent = currentInventory, ObservationStartedAt = DateTime.UtcNow.Ticks };
                                }
                                catch { unknownCommitment = true; safe = false; throw; }
                                if (fresh == null)
                                {
                                    unknownCommitment = true;
                                    safe = false;
                                    throw new IOException("Unable to confirm the paused download still belongs to this storage allocation.");
                                }
                                var current = fresh.Torrent;
                                var currentStopped = TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(current.State);
                                if (current.ObservedAmountLeft is not >= 0)
                                {
                                    var pendingUnknown = TorrentStateCommands.PendingCommand(db, current);
                                    if (!currentStopped && TorrentPolicyHelper.IsFreeSpaceDownloadState(current.State)
                                        || pendingUnknown != null && pendingUnknown != admitted?.Receipt)
                                    {
                                        unknownCommitment = true;
                                        safe = false;
                                        resumesWithheld = true;
                                        throw new IOException("A download may now consume storage but its remaining bytes are unavailable.");
                                    }
                                    if (currentStopped) { unknownPaused = true; resumesWithheld = true; }
                                    return null;
                                }
                                if (!currentStopped)
                                {
                                    // A newly running torrent still consumes capacity even though we will not send a resume.
                                    Reserve(Math.Max(0, current.ObservedAmountLeft.Value - (reserved ? needed : 0)));
                                    return null;
                                }
                                if (current.IsAutomationExcluded() || SharedStorageGuard.BlocksResume(db, current)
                                    || current.ObservedAmountLeft != torrent.ObservedAmountLeft
                                    || admitted != null && !HasVerifiedMutationMetadata(fresh)
                                    || (borrowingStorage || recoveryOnly)
                                        && (monitors.Any(m => m.Space == null)
                                            || !ReferenceEquals(registry.GetClient(fresh.InstanceName), fresh.Client))
                                    || borrowingStorage && (current.AddedOn <= 0 || current.SuperSeeding
                                        || config.GetTorrentClient(item.InstanceName) is not { } settings
                                        || TrackerRecovery.ExclusionReason(config, settings, current, requireTrackerRecovery: false) != null)
                                    || recoveryOnly && !IsOwnedObservedPause(fresh)) return null;
                                var markerUnverified = UnverifiedPauseMarker(current);
                                var pendingCommand = TorrentStateCommands.PendingCommand(db, current);
                                if (admitted is { Persisted: true } && pendingCommand != admitted.Receipt)
                                {
                                    unknownCommitment = true;
                                    safe = false;
                                    return null;
                                }
                                if (expectedUnverifiedMarker.HasValue && expectedUnverifiedMarker.Value != markerUnverified) return null;
                                if (markerUnverified && (pendingCommand != null && pendingCommand != admitted?.Receipt
                                    || TorrentStateCommands.HasUnresolvedCommandInOtherBindings(db, current) || VerifiedSavePath(fresh) == null))
                                {
                                    logger.LogInformation("FreeSpace: [{Client}] Old pause marker requires independently verified storage and no pending command before resume.", item.InstanceName);
                                    return null;
                                }
                                if ((urgent.ContainsKey(item) || OwnsStoragePause(torrent, item.InstanceName, db))
                                    && config.GetTorrentClient(item.InstanceName) is { } clientConfig
                                    && TrackerRecovery.ExclusionReason(config, clientConfig, current,
                                        requireTrackerRecovery: routineOwned && !marked) != null) return null;
                                if (seeding != null)
                                {
                                    if (admitted == null)
                                    {
                                        try { resumeProof = await TrackerObservation.ReadResumeProofAsync(item.Client, current, cancellationToken); }
                                        catch (NativeTorrentAbsentException) { return null; }
                                    }
                                    if (resumeProof?.Allows(db, config, current, seeding, DateTimeOffset.UtcNow) != true)
                                    {
                                        logger.LogInformation("FreeSpace: [{Client}] Resume withheld for {Hash}: tracker cooldown or native stop limits require verification", item.InstanceName, torrent.Hash);
                                        return null;
                                    }
                                }
                                if (admitted is { Persisted: true } && TorrentStateCommands.PendingCommand(db, current) != admitted.Receipt)
                                {
                                    unknownCommitment = true;
                                    safe = false;
                                    return null;
                                }
                                if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                                    || !ReferenceEquals(registry.GetClient(fresh.InstanceName), fresh.Client)) return null;
                                return fresh;
                            }

                            if (!reserved)
                            {
                                if (await FindEligibleResumeAsync() == null) continue;
                                planned += needed;
                            }

                            async Task ResumeAsync()
                            {
                                if (await FindEligibleResumeAsync() is not { } fresh) return;
                                var current = fresh.Torrent;
                                var unverifiedMarker = UnverifiedPauseMarker(current);
                                var command = TorrentStateCommands.TryDispatch(db, current, TorrentStateCommands.Resume,
                                    observationStartedAt: unverifiedMarker ? 0 : fresh.ObservationStartedAt, retryIntervalSeconds: retryInterval);
                                if (command == null)
                                {
                                    if (!reserved) Reserve(needed);
                                    resumesWithheld = true;
                                    logger.LogDebug("FreeSpace: [{Client}] Resume superseded by another state action for {Hash}",
                                        item.InstanceName, torrent.Hash);
                                    return;
                                }
                                bool CanDispatch(FreeSpaceTorrent? latest)
                                {
                                    // Admission, route discovery and tracker/target reads may wait. Sample the physical capacity last.
                                    if (latest != null)
                                    {
                                        var monitor = itemMonitors[item];
                                        var sample = ReadSpace(monitor.Config.Path);
                                        if (sample.Identity != monitor.Space?.Identity
                                            || Match(latest, borrowingStorage ? activeMonitors : monitors,
                                                recoveryOnly || borrowingStorage || unverifiedMarker, out _)?.Space?.Identity != sample.Identity)
                                            throw new IOException("Storage identity changed while allocating free space.");
                                        if (sample.FreeBytes < available)
                                        {
                                            var decrease = available - sample.FreeBytes;
                                            remaining = decrease > remaining ? -1 : remaining - decrease;
                                            available = sample.FreeBytes;
                                        }
                                    }
                                    if (latest != null && command.Persisted && TorrentStateCommands.PendingCommand(db, latest.Torrent) != command.Receipt)
                                    {
                                        unknownCommitment = true;
                                        safe = false;
                                        latest = null;
                                    }
                                    if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                                        || !ReferenceEquals(registry.GetClient(fresh.InstanceName), fresh.Client)) latest = null;
                                    if (latest == null || remaining < 0 || !reserved && remaining <= needed)
                                    {
                                        if (latest != null) capacityBlocked = true;
                                        resumesWithheld = true;
                                        return false;
                                    }
                                    return true;
                                }
                                void CompleteResume()
                                {
                                    resumed++;
                                    if (unverifiedMarker)
                                        logger.LogWarning("FreeSpace: [{Client}] Resumed from fresh current allocation; the old pause marker was not authorized for removal. Review it in the torrent client.", item.InstanceName);
                                    logger.LogInformation("FreeSpace: [{Client}] Resumed {Hash}: storage allocation permits download", item.InstanceName, torrent.Hash);
                                }
                                if (db.Database.IsSqlite() && fresh.Client is RegisteredTorrentClient
                                    && SharedStorageGuard.HasDeclaredMappedEndpoint(config, registry, fresh.InstanceName))
                                {
                                    async Task<bool> VerifyAsync()
                                    {
                                        if (seeding != null)
                                        {
                                            var evidence = await ReadCurrentAsync(fresh, cancellationToken, includeExcluded: true);
                                            resumeProof = evidence == null ? null : await TrackerObservation.ReadResumeProofAsync(fresh.Client, evidence.Torrent, cancellationToken);
                                        }
                                        return CanDispatch(await FindEligibleResumeAsync(command, unverifiedMarker));
                                    }
                                    mappedResumes.Add((fresh, command, VerifyAsync, async latest => CanDispatch(await FindEligibleResumeAsync(command, unverifiedMarker, latest)), reserved, needed, CompleteResume));
                                    return;
                                }
                                using var failure = FailureObservation.Begin();
                                var sent = false;
                                var beforeSend = (Remaining: remaining, Committed: committed);
                                try
                                {
                                    var dispatchResume = await RegisteredTorrentClient.PrepareRunningCommandAsync(fresh.Client,
                                        current.Hash, true, cancellationToken, single: true);
                                    if (seeding != null)
                                    {
                                        var freshEvidence = await ReadCurrentAsync(fresh, cancellationToken, includeExcluded: true);
                                        resumeProof = freshEvidence == null ? null : await TrackerObservation.ReadResumeProofAsync(fresh.Client, freshEvidence.Torrent, cancellationToken);
                                    }
                                    var latest = await FindEligibleResumeAsync(command, unverifiedMarker);
                                    if (latest != null)
                                    {
                                        if (!await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry, latest.Client,
                                                latest.Torrent, cancellationToken)) latest = null;
                                        else
                                        {
                                            if (seeding != null) resumeProof = await TrackerObservation.ReadResumeProofAsync(latest.Client, latest.Torrent, cancellationToken);
                                            latest = await FindEligibleResumeAsync(command, unverifiedMarker);
                                        }
                                    }
                                    if (!CanDispatch(latest))
                                    {
                                        TorrentStateCommands.RecordOutcome(db, command, "not-dispatched");
                                        return;
                                    }
                                    // An unsent paused download is not committed; from actual dispatch onward count it.
                                    beforeSend = (Remaining: remaining, Committed: committed);
                                    if (!reserved) Reserve(needed);
                                    sent = true;
                                    if (!await dispatchResume())
                                    {
                                        TorrentStateCommands.RecordOutcome(db, command,
                                            TorrentStateCommands.IsDefinitiveRejection(failure.Failure) ? "rejected" : "uncertain");
                                        throw new IOException("Torrent client did not confirm free-space resume.");
                                    }
                                    TorrentStateCommands.RecordOutcome(db, command, "awaiting-observation");
                                    // Preserve all pause reasons until a later inventory confirms the download is active.
                                }
                                catch (NativeTorrentAbsentException) when (!sent)
                                {
                                    TorrentStateCommands.RecordOutcome(db, command, "not-dispatched");
                                    return;
                                }
                                catch (Exception ex)
                                {
                                    if (!sent || ex is MutationNotDispatchedException)
                                    {
                                        unknownCommitment = true;
                                        safe = false;
                                        if (sent && !reserved) (remaining, committed) = beforeSend;
                                    }
                                    TorrentStateCommands.RecordOutcome(db, command, !sent || ex is MutationNotDispatchedException ? "not-dispatched" : "uncertain");
                                    throw;
                                }
                                CompleteResume();
                            }
                            resumes.Add((item, ResumeAsync));
                        }
                    }
                    else
                        logger.LogDebug("FreeSpace: [{Client}] Keeping {Hash} paused: fits={Fits}, resumesAllowed={Safe}", item.InstanceName, torrent.Hash, fits, safe);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    safe = false;
                    actionFailed = true;
                    resumesWithheld = true;
                    if (!commitmentAccounted && TorrentPolicyHelper.IsFreeSpaceDownloadState(item.Torrent.State)
                        && !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State))
                    {
                        if (latestRemaining is >= 0) Reserve(latestRemaining.Value);
                        else unknownCommitment = true;
                    }
                    logger.LogWarning(ex, "FreeSpace: [{Client}] {Operation} failed for torrent {Hash}; shared-storage resumes withheld", item.InstanceName, operation, item.Torrent.Hash);
                }
            }
            var settledMapped = new HashSet<string>(StringComparer.Ordinal);
            var sentMapped = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                if (safe)
                {
                    var resumePassStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    foreach (var resume in resumes)
                    {
                        if (!safe) break;
                        // A mapped proof may take minutes. Let the current proof finish safely,
                        // but do not chain more long proofs before observing storage again.
                        if (System.Diagnostics.Stopwatch.GetElapsedTime(resumePassStarted) >= TimeSpan.FromSeconds(intervals[group.Key]))
                        {
                            resumesWithheld = true;
                            break;
                        }
                        try { await resume.Run(); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            resumesWithheld = true;
                            actionFailed = true;
                            logger.LogWarning(ex, "FreeSpace: [{Client}] Resume failed for torrent {Hash}; remaining shared-storage resumes withheld", resume.Item.InstanceName, resume.Item.Torrent.Hash);
                            break;
                        }
                    }
                }
                // Each mapped client gets a single full checked scope and a single native
                // resume request, rather than one expensive physical proof per download.
                foreach (var mapped in mappedResumes.GroupBy(entry => entry.Target.InstanceName, StringComparer.OrdinalIgnoreCase))
                {
                    var entries = mapped.ToArray();
                    var selected = Array.Empty<(FreeSpaceTorrent Target, TorrentStateCommands.Dispatch Command, Func<Task<bool>> Verify, Func<TorrentInfo, Task<bool>> VerifyFinal, bool Reserved, long Needed, Action Complete)>();
                    long newlyReserved = 0;
                    var sent = false;
                    try
                    {
                        if (!safe || cancellationToken.IsCancellationRequested) continue;
                        var first = entries[0].Target;
                        var plan = new SharedStorageGuard.MappedResumePlan(entries.Select(entry => entry.Target.Torrent).ToArray());
                        await SharedStorageGuard.VerifyNativeWriteAsync(db, config, registry, first.Client, first.Torrent, cancellationToken, resumePlan: plan);
                        if (!plan.IsCurrent()) { resumesWithheld = true; continue; }
                        selected = entries.Where(entry => plan.Allows(entry.Target.Torrent)).ToArray();
                        if (selected.Length != entries.Length) resumesWithheld = true;
                        if (selected.Length == 0) continue;
                        foreach (var entry in selected)
                        {
                            if (!await entry.Verify()) { plan.Exclude(entry.Target.Torrent); resumesWithheld = true; }
                            if (!safe) break;
                        }
                        if (!safe || !selected.Any(entry => plan.Allows(entry.Target.Torrent)) || !plan.IsCurrent())
                        { resumesWithheld = true; continue; }
                        var dispatch = await ((RegisteredTorrentClient)first.Client).PrepareRunningSelectionAsync(true, cancellationToken);
                        if (!await plan.VerifyPhysicalAsync(cancellationToken))
                        { resumesWithheld = true; continue; }
                        // Both physical and membership/vector proof can span minutes. Keep
                        // tracker evidence after both, and match the fresh target to the
                        // complete membership observation before using its reservation.
                        if (!safe || !selected.Any(entry => plan.Allows(entry.Target.Torrent)) || !await plan.VerifyMembershipAsync(cancellationToken))
                        { resumesWithheld = true; continue; }
                        var eligible = selected.ToList();
                        foreach (var entry in selected)
                        {
                            if (plan.Allows(entry.Target.Torrent) && await entry.Verify()) continue;
                            eligible.Remove(entry);
                            plan.Exclude(entry.Target.Torrent);
                            resumesWithheld = true;
                            if (!safe) break;
                        }
                        // Tracker and native-target awaits can outlive the earlier cohort check.
                        // Recheck the whole cohort once, then use only local checks and fresh targets.
                        if (!safe || eligible.Count == 0 || !await plan.VerifyMembershipAsync(cancellationToken)
                            || eligible.Any(entry => !plan.Allows(entry.Target.Torrent)))
                        { resumesWithheld = true; continue; }
                        foreach (var entry in eligible.ToArray())
                        {
                            if (plan.Current(entry.Target.Torrent) is not { } latest || !await entry.VerifyFinal(latest))
                            {
                                eligible.Remove(entry);
                                plan.Exclude(entry.Target.Torrent);
                                resumesWithheld = true;
                                if (!safe) break;
                                continue;
                            }
                            if (!entry.Reserved)
                            {
                                var previouslyCommitted = committed;
                                Reserve(entry.Needed);
                                newlyReserved += committed - previouslyCommitted;
                            }
                        }
                        selected = eligible.ToArray();
                        if (selected.Length == 0 || !safe || remaining < 0 || !plan.IsCurrent()) continue;
                        if (!plan.IsCurrent() || selected.Any(entry => SharedStorageGuard.BlocksResume(db, entry.Target.Torrent)
                                || entry.Command.Persisted && TorrentStateCommands.PendingCommand(db, entry.Target.Torrent) != entry.Command.Receipt))
                        {
                            resumesWithheld = true;
                            continue;
                        }
                        var finalMonitor = rows[0];
                        var finalSample = ReadSpace(finalMonitor.Config.Path);
                        if (finalSample.Identity != finalMonitor.Space?.Identity || !plan.IsCurrent())
                        { resumesWithheld = true; continue; }
                        if (finalSample.FreeBytes < available)
                        {
                            available = finalSample.FreeBytes;
                            remaining = available >= reserve && committed <= available - reserve ? available - reserve - committed : -1;
                        }
                        if (remaining < 0 || remaining == 0 && newlyReserved > 0) { capacityBlocked = true; resumesWithheld = true; continue; }
                        using var failure = FailureObservation.Begin();
                        sent = true;
                        foreach (var entry in selected) sentMapped.Add(entry.Command.Key);
                        var accepted = await dispatch(selected.Select(entry => entry.Target.Torrent.Hash).ToList());
                        foreach (var entry in selected)
                        {
                            TorrentStateCommands.RecordOutcome(db, entry.Command, accepted ? "awaiting-observation"
                                : TorrentStateCommands.IsDefinitiveRejection(failure.Failure) ? "rejected" : "uncertain");
                            settledMapped.Add(entry.Command.Key);
                            if (accepted) entry.Complete();
                        }
                        if (!accepted) throw new IOException("Torrent client did not confirm the grouped free-space resume.");
                    }
                    catch (NativeTorrentAbsentException) when (!sent)
                    {
                        // The checked membership changed. Defer this group for a fresh
                        // scope without inventing a failed resume or replaying a command.
                        resumesWithheld = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (ex is MutationNotDispatchedException)
                        {
                            sent = false;
                            foreach (var entry in selected) sentMapped.Remove(entry.Command.Key);
                        }
                        resumesWithheld = true;
                        actionFailed = true;
                        safe = false;
                        logger.LogWarning(ex, "FreeSpace: [{Client}] Grouped mapped resume did not complete", mapped.Key);
                    }
                    finally
                    {
                        if (!sent && newlyReserved > 0)
                        {
                            committed -= newlyReserved;
                            remaining = available >= reserve && committed <= available - reserve ? available - reserve - committed : -1;
                        }
                        foreach (var entry in entries.Where(entry => !settledMapped.Contains(entry.Command.Key)))
                        {
                            TorrentStateCommands.RecordOutcome(db, entry.Command, sentMapped.Contains(entry.Command.Key) ? "uncertain" : "not-dispatched");
                            settledMapped.Add(entry.Command.Key);
                        }
                    }
                }
            }
            finally
            {
                foreach (var entry in mappedResumes.Where(entry => !settledMapped.Contains(entry.Command.Key)))
                    TorrentStateCommands.RecordOutcome(db, entry.Command, sentMapped.Contains(entry.Command.Key) ? "uncertain" : "not-dispatched");
            }
            var reason = rows.Any(m => m.Space == null) ? "Storage is unavailable."
                : !pathsResolved ? "An active download's storage path could not be matched; resumes withheld."
                : unknownCommitment ? "An active or pending download has unknown remaining bytes; storage resumes withheld."
                : actionFailed ? "A client action or marker update failed; resumes withheld."
                : allocationUncertain ? "A pending pause-state reconciliation prevents a safe allocation."
                : capacityBlocked || remaining < 0 ? "Remaining downloads exceed the space available above the reserve."
                : unknownPaused ? "A paused download has unknown remaining bytes; its resume is withheld."
                : null;
            if (observations != null)
                foreach (var row in rows.Where(row => !row.RecoveryOnly))
                    await observations.SetAsync(db, row.Client, row.Config.Path, revision, new(unknownCommitment ? null : committed,
                        unknownCommitment ? null : Math.Max(0, remaining), DateTimeOffset.UtcNow,
                        reason ?? (inventory.FailedClients.Contains(row.Client) ? "Client inventory unavailable; only reachable clients are counted." : null),
                        !pathsResolved || actionFailed || unknownCommitment,
                        safe && !actionFailed && !allocationUncertain && !unknownPaused && inventory.ObservedClients.ContainsKey(row.Client)
                            ? verificationStartedAt : null), cancellationToken, logger, config: config);
        }
        if (due != null) schedule!.Complete(due, intervals);
        var markedCount = 0;
        foreach (var item in inventory.Torrents)
        {
            try { if (await HasMarker(item, cancellationToken)) markedCount++; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "FreeSpace: [{Client}] Cannot count pause marker for torrent {Hash}; cycle incomplete", item.InstanceName, item.Torrent.Hash);
                throw;
            }
        }
        logger.LogInformation("FreeSpace: cycle completed; paused={Paused}, resumed={Resumed}, marked={Marked}, resumesWithheld={ResumesWithheld}; elapsed={ElapsedMs:F1}ms", paused, resumed, markedCount, resumesWithheld, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return new(paused, resumed, markedCount, inventory.ObservedClients.Count > 0 && monitors.Any(m => !m.RecoveryOnly && m.Space != null));
    }

    private HashSet<string> ReadObservedStoragePauseKeys(HashSet<string> clients)
    {
        if (!db.Database.IsSqlite()) return new(StringComparer.Ordinal);
        return db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '%|free-space-pause'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Owned') END = 1
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.PauseObserved') END = 1
            """).Select(row => row.Key).AsEnumerable()
            .Where(key => key.IndexOf('|') is var separator && separator > 0 && clients.Contains(key[..separator]))
            .ToHashSet(StringComparer.Ordinal);
    }

    private bool Tagless(FreeSpaceTorrent item) => config.Settings.Tagless || !item.Client.Capabilities.Tags;

    private static async Task<FreeSpaceTorrent?> ReadCurrentAsync(FreeSpaceTorrent item, CancellationToken ct, bool includeExcluded = false)
    {
        var inspected = item.Torrent;
        var observedAt = DateTime.UtcNow.Ticks;
        var current = await item.Client.GetTorrentAsync(inspected.Hash, ct);
        if (current == null || current.AddedOn != inspected.AddedOn || current.Category != inspected.Category
            || !string.Equals(current.EndpointBinding, inspected.EndpointBinding, StringComparison.Ordinal)
            || !current.Hash.Equals(inspected.Hash, StringComparison.OrdinalIgnoreCase)
            || current.SavePath != inspected.SavePath || current.ContentPath != inspected.ContentPath
            || (!includeExcluded && current.IsAutomationExcluded())) return null;
        current.ClientInstanceId = item.InstanceName;
        return item with { Torrent = current, ObservationStartedAt = observedAt };
    }

    private static bool HasVerifiedMutationMetadata(FreeSpaceTorrent item) =>
        item.Torrent.EndpointBinding == null || item.Torrent.AddedOn > 0 && item.Torrent.HasObservedCategory
            && (!item.Client.Capabilities.Tags || item.Torrent.HasObservedTags);

    private bool OwnsRoutinePause(FreeSpaceTorrent item)
    {
        var claim = MaintenancePersistence.Read<PauseAttribution>(db,
            MaintenancePersistence.Key(item.InstanceName, item.Torrent.Hash, "routine-pause"));
        return claim.Owned && claim.Matches(item.Torrent);
    }


    private static string StoragePauseKey(FreeSpaceTorrent item) =>
        MaintenancePersistence.Key(item.InstanceName, item.Torrent.Hash, "free-space-pause");

    internal static bool OwnsStoragePause(TorrentInfo torrent, string client, TorrentarrDbContext db)
    {
        var claim = MaintenancePersistence.Read<PauseAttribution>(db, MaintenancePersistence.Key(client, torrent.Hash, "free-space-pause"));
        return claim.Owned && claim.Matches(torrent);
    }

    private void ClaimPause(FreeSpaceTorrent item, bool? observedStopped = null)
    {
        if (item.Torrent.AddedOn <= 0) return;
        var claim = FreeSpacePauseGuard.Read(db, item.Torrent);
        var confirmed = observedStopped ?? claim.PauseObserved;
        if (claim.Owned && claim.PauseObserved == confirmed) return;
        claim.Owned = true;
        claim.AddedOn = item.Torrent.AddedOn;
        claim.EndpointBinding = item.Torrent.EndpointBinding;
        claim.PauseObserved = confirmed;
        MaintenancePersistence.Write(db, StoragePauseKey(item), claim);
    }

    private async Task ClearPauseAsync(FreeSpaceTorrent item, CancellationToken ct)
    {
        await ClearClientMarkerAsync(item, ct);
        var claim = FreeSpacePauseGuard.Read(db, item.Torrent);
        if (!claim.Owned) return;
        if (claim.ResumedAt == 0)
            await MaintenancePersistence.DeleteAsync(db, StoragePauseKey(item), ct);
        else
        {
            claim.Owned = false;
            MaintenancePersistence.Write(db, StoragePauseKey(item), claim);
        }
    }

    private async Task FinishResumeAsync(FreeSpaceTorrent item, CancellationToken ct)
    {
        await ClearClientMarkerAsync(item, ct);
        if (item.Torrent.AddedOn > 0)
            MaintenancePersistence.Write(db, StoragePauseKey(item), new PauseAttribution
            {
                AddedOn = item.Torrent.AddedOn,
                EndpointBinding = item.Torrent.EndpointBinding,
                ResumedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
    }

    private async Task RollbackKnownPauseAsync(FreeSpaceTorrent item, TorrentStateCommands.Dispatch command,
        string outcome, string? markerStore)
    {
        if (markerStore == null)
        {
            TorrentStateCommands.RecordOutcome(db, command, outcome);
            return;
        }
        var pending = TorrentStateCommands.TryRecordOutcome(db, command, outcome + "-marker-rollback", rollbackMarker: markerStore);
        if (pending == null)
        {
            if (command.Persisted) return;
            pending = command with
            {
                Receipt = command.Receipt with
                {
                    Stage = outcome + "-marker-rollback",
                    RollbackMarker = markerStore
                }
            };
        }
        await FinishPauseRollbackAsync(item, pending, CancellationToken.None);
    }

    private async Task<FreeSpaceTorrent?> ReadRollbackTargetAsync(FreeSpaceTorrent item, TorrentStateCommands.Dispatch command, CancellationToken ct)
    {
        var receipt = command.Receipt;
        if (receipt.EndpointBinding != null && receipt.AddedOn <= 0
            || !ReferenceEquals(registry.GetClient(item.InstanceName), item.Client)
            || await ReadCurrentAsync(item, ct, includeExcluded: true) is not { } current
            || current.ObservationStartedAt <= receipt.RecordedAt || !HasVerifiedMutationMetadata(current)
            || current.Torrent.AddedOn != receipt.AddedOn || current.Torrent.EndpointBinding != receipt.EndpointBinding
            || !ReferenceEquals(registry.GetClient(item.InstanceName), item.Client)
            || command.Persisted && TorrentStateCommands.PendingStorageRollback(db, current.Torrent) != command) return null;
        return current;
    }

    private async Task FinishPauseRollbackAsync(FreeSpaceTorrent item, TorrentStateCommands.Dispatch command, CancellationToken ct)
    {
        var receipt = command.Receipt;
        var outcome = TorrentStateCommands.StorageRollbackOutcome(receipt);
        if (outcome == null || await ReadRollbackTargetAsync(item, command, ct) is not { } current) return;

        if (receipt.RollbackMarker == "tag")
        {
            if (!current.Client.Capabilities.Tags) return;
            // Logical managed-tag removal expands aliases. A rollback owns only the exact canonical assignment.
            if (TorrentTags.Split(current.Torrent.Tags).Contains(PausedTag, StringComparer.Ordinal))
            {
                FreeSpaceTorrent? verified = null;
                async Task<bool> CanRemoveAsync()
                {
                    if (await ReadRollbackTargetAsync(current, command, ct) is not { } latest) return false;
                    verified = latest;
                    return TorrentTags.Split(latest.Torrent.Tags).Contains(PausedTag, StringComparer.Ordinal);
                }
                var accepted = current.Client is RegisteredTorrentClient registered
                    ? await registered.UpdateVerifiedTagAsync(current.Torrent.Hash, PausedTag, false, CanRemoveAsync, ct, exactRemoval: true)
                    : await CanRemoveAsync() && await current.Client.RemoveTagsAsync([current.Torrent.Hash], [PausedTag], ct);
                if (verified == null) return; // Endpoint/addition changed; keep the rollback pending.
                if (!accepted && TorrentTags.Split(verified.Torrent.Tags).Contains(PausedTag, StringComparer.Ordinal))
                    throw new IOException("Torrent client rejected free-space marker rollback.");
                if (accepted && current.Client is RegisteredTorrentClient)
                {
                    var observed = await ReadRollbackTargetAsync(verified, command, ct);
                    if (observed == null || TorrentTags.Split(observed.Torrent.Tags).Contains(PausedTag, StringComparer.Ordinal))
                        throw new IOException("Free-space marker removal has not been observed.");
                    verified = observed;
                }
                current.Torrent.Tags = string.Join(",", TorrentTags.Split(verified.Torrent.Tags).Where(tag => tag != PausedTag));
            }
            item.Torrent.Tags = current.Torrent.Tags;
        }
        else if (receipt.RollbackMarker == "library")
        {
            if (db.Database.IsSqlite())
                TaglessTorrentLibraryHelper.ClearRollbackMarker(db, current.InstanceName, current.Torrent.Hash, receipt.AddedOn, allowUnbound: true, receipt.EndpointBinding);
            else await TaglessTorrentLibraryHelper.SetFreeSpacePausedAsync(db, current.Torrent.Hash,
                current.Torrent.Category, current.InstanceName, false, ct, current.Torrent.AddedOn, current.Torrent.EndpointBinding);
        }
        else return;

        TorrentStateCommands.RecordOutcome(db, command, outcome);
    }

    private async Task ClearClientMarkerAsync(FreeSpaceTorrent item, CancellationToken ct)
    {
        var claim = FreeSpacePauseGuard.Read(db, item.Torrent);
        if (item.Torrent.AddedOn > 0 && claim.Owned && claim.PauseObserved
            && ReferenceEquals(registry.GetClient(item.InstanceName), item.Client))
        {
            // A mode change can leave the old marker in either backing store.
            if (item.Client.Capabilities.Tags && TorrentTags.Has(item.Torrent.Tags, PausedTag))
                await SetClientTagAsync(item, false, ct);
            if (FreeSpacePauseGuard.IsTaglessMarked(db, item.Torrent))
                await TaglessTorrentLibraryHelper.SetFreeSpacePausedAsync(db, item.Torrent.Hash, item.Torrent.Category, item.InstanceName, false, ct, item.Torrent.AddedOn, item.Torrent.EndpointBinding);
        }
        else if (item.Torrent.EndpointBinding == null && await HasClientMarker(item, ct)) await SetMarker(item, false, ct);
    }

    private async Task RetireOldClaimAsync(FreeSpaceTorrent item, CancellationToken ct)
    {
        var claim = MaintenancePersistence.Read<PauseAttribution>(db, StoragePauseKey(item));
        if (claim.AddedOn == 0 || !string.Equals(claim.EndpointBinding, item.Torrent.EndpointBinding, StringComparison.Ordinal)
            || claim.Matches(item.Torrent)) return;
        if (!await HasClientMarker(item, ct))
            await MaintenancePersistence.DeleteAsync(db, StoragePauseKey(item), ct);
        else if (claim.Owned)
            MaintenancePersistence.Write(db, StoragePauseKey(item), new PauseAttribution { AddedOn = claim.AddedOn, EndpointBinding = claim.EndpointBinding });
    }

    private async Task RestoreLegacyClaimsAsync(IEnumerable<FreeSpaceTorrent> items, CancellationToken ct)
    {
        // Old log lines identify a client name, not the registered endpoint.
        var groups = items.Where(item => item.Torrent.EndpointBinding == null && !item.Torrent.IsAutomationExcluded()
                && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(item.Torrent.State))
            .GroupBy(item => item.InstanceName, StringComparer.OrdinalIgnoreCase)
            .Where(group => !MaintenancePersistence.Read<PauseAttribution>(db,
                MaintenancePersistence.Key(group.Key, "", "legacy-storage-pause-reviewed")).Owned).ToList();
        if (groups.Count == 0) return;
        var candidates = new List<FreeSpaceTorrent>();
        foreach (var item in groups.SelectMany(group => group))
            if (!await HasMarker(item, ct) && !OwnsRoutinePause(item)) candidates.Add(item);
        var directory = Path.Combine(ConfigurationLoader.GetDataDirectoryPath(), "logs");
        try
        {
            if (candidates.Count > 0 && Directory.Exists(directory))
                foreach (var item in LegacyFreeSpacePauses.Find(LegacyFreeSpacePauses.ReadLogs(directory), candidates, ct))
                {
                    var current = await ReadCurrentAsync(item, ct);
                    if (current == null || !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(current.Torrent.State)) continue;
                    ClaimPause(current, observedStopped: true);
                    logger.LogInformation("FreeSpace: [{Client}] Restored verified legacy pause attribution for {Hash}", item.InstanceName, item.Torrent.Hash);
                }
            foreach (var group in groups)
                MaintenancePersistence.Write(db, MaintenancePersistence.Key(group.Key, "", "legacy-storage-pause-reviewed"), new PauseAttribution { Owned = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "FreeSpace: unable to recover legacy storage pause evidence");
        }
    }

    private async Task<bool> HasMarker(FreeSpaceTorrent item, CancellationToken ct)
    {
        var claim = MaintenancePersistence.Read<PauseAttribution>(db, StoragePauseKey(item));
        // A marker from an earlier incarnation cannot authorize a resume.
        return claim.AddedOn != 0
            ? claim.Owned && claim.Matches(item.Torrent)
            : item.Torrent.EndpointBinding == null
                && (Tagless(item) ? FreeSpacePauseGuard.IsTaglessMarked(db, item.Torrent) : await HasClientMarker(item, ct));
    }

    private Task<bool> HasClientMarker(FreeSpaceTorrent item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Tagless(item) ? FreeSpacePauseGuard.IsTaglessMarked(db, item.Torrent)
            : TorrentTags.Has(item.Torrent.Tags, PausedTag));
    }

    private async Task SetMarker(FreeSpaceTorrent item, bool paused, CancellationToken ct)
    {
        if (Tagless(item))
            await TaglessTorrentLibraryHelper.SetFreeSpacePausedAsync(db, item.Torrent.Hash, item.Torrent.Category, item.InstanceName, paused, ct, item.Torrent.AddedOn, item.Torrent.EndpointBinding);
        else await SetClientTagAsync(item, paused, ct);
    }

    private async Task SetClientTagAsync(FreeSpaceTorrent item, bool paused, CancellationToken ct, Action? prepare = null,
        Func<TorrentInfo, bool>? admitPrepared = null)
    {
        var torrent = item.Torrent;
        // Capture identity before tag discovery/creation and any managed assignment receipt admission.
        var expected = item with
        {
            Torrent = new TorrentInfo
            {
                Hash = torrent.Hash,
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                Category = torrent.Category,
                SavePath = torrent.SavePath,
                ContentPath = torrent.ContentPath
            }
        };
        if (paused)
        {
            var existingTags = await item.Client.GetTagsAsync(ct);
            if (!existingTags.Contains(PausedTag, StringComparer.OrdinalIgnoreCase) && !await item.Client.CreateTagsAsync([PausedTag], ct))
                throw new IOException("Torrent client rejected free-space tag creation.");
        }
        FreeSpaceTorrent? verified = null;
        async Task<FreeSpaceTorrent?> ReadVerifiedTargetAsync()
        {
            if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                || !ReferenceEquals(registry.GetClient(item.InstanceName), item.Client)
                || await ReadCurrentAsync(expected, ct) is not { } current
                || !config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                || !ReferenceEquals(registry.GetClient(item.InstanceName), item.Client)) return null;
            if (paused && (!TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(current.Torrent.State)
                || TorrentTags.Has(current.Torrent.Tags, PausedTag))) return null;
            return current;
        }
        async Task<bool> CanDispatchAsync()
        {
            var current = await ReadVerifiedTargetAsync();
            if (current == null) return false;
            if (prepare != null)
            {
                if (!HasVerifiedMutationMetadata(current)) return false;
                prepare();
                current = await ReadVerifiedTargetAsync();
                if (current == null || !HasVerifiedMutationMetadata(current) || admitPrepared?.Invoke(current.Torrent) != true)
                    throw new MutationNotDispatchedException("Free-space marker target or prepared claim changed before dispatch.");
            }
            verified = current;
            return true;
        }

        var accepted = item.Client is RegisteredTorrentClient registered
            ? await registered.UpdateVerifiedTagAsync(torrent.Hash, PausedTag, paused, CanDispatchAsync, ct)
            : await CanDispatchAsync() && (paused ? await item.Client.AddTagsAsync([torrent.Hash], [PausedTag], ct)
                : await item.Client.RemoveTagsAsync([torrent.Hash], TorrentTags.ForRemoval(verified!.Torrent.Tags, PausedTag), ct));
        if (!accepted) throw new IOException("Torrent client rejected or superseded free-space marker update.");
        var tags = TorrentTags.Split(verified!.Torrent.Tags).Where(t => !TorrentTags.Equivalent(t, PausedTag)).ToList();
        if (paused) tags.Add(PausedTag);
        torrent.Tags = string.Join(",", tags);
    }
}
