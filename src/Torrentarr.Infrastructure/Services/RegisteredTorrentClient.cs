using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;

namespace Torrentarr.Infrastructure.Services;

// Request leases let dispatched work finish while retired references reject new calls.
internal sealed class RegisteredTorrentClient(ITorrentClient client, TorrentClientTagTarget? tagTarget = null,
    IServiceScopeFactory? scopes = null, Func<bool>? isCurrent = null) : ITorrentClient, IDisposable
{
    private readonly string _tagScope = TagAssignmentCommands.Scope(client is QBittorrentClient qbit ? qbit.TagLockEndpoint : client.Identity?.InstanceId ?? "");
    private readonly object _gate = new();
    private int _active;
    private bool _retired;
    private bool _disposed;
    internal TorrentClientTagTarget? TagTarget { get; } = tagTarget;
    internal string? EndpointBinding { get; } = client is QBittorrentClient qbit
        ? TagAssignmentCommands.Scope("qbittorrent|" + qbit.TagLockEndpoint) : null;
    public TorrentClientIdentity Identity => client.Identity;
    public TorrentClientCapabilities Capabilities => client.Capabilities;
    public string? LastConnectionFailure => client.LastConnectionFailure;
    public TorrentClientConnectionFailureKind LastConnectionFailureKind => client.LastConnectionFailureKind;

    private async Task<T> UseAsync<T>(Func<Task<T>> request)
    {
        lock (_gate)
        {
            RequireCurrent();
            _active++;
        }
        try { return await request(); }
        finally
        {
            lock (_gate)
            {
                _active--;
                DisposeIfIdle();
            }
        }
    }

    // Caller holds the request gate; retirement before admission has no remote outcome.
    private void RequireCurrent()
    {
        if (_retired || isCurrent != null && !isCurrent())
            throw new RetiredTorrentClientException();
    }

    internal void RequireCurrentInventory()
    {
        lock (_gate) RequireCurrent();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _retired = true;
            DisposeIfIdle();
        }
    }

    private void DisposeIfIdle()
    {
        if (!_retired || _active != 0 || _disposed) return;
        _disposed = true;
        (client as IDisposable)?.Dispose();
    }

    public Task<bool> LoginAsync(CancellationToken ct = default) => UseAsync(() => client.LoginAsync(ct));
    public Task<string> GetVersionAsync(CancellationToken ct = default) => UseAsync(() => client.GetVersionAsync(ct));
    public Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
        => UseAsync(async () =>
        {
            var torrents = await client.GetTorrentsAsync(category, sort, cancellationToken);
            foreach (var torrent in torrents) torrent.EndpointBinding = EndpointBinding;
            return torrents;
        });
    public Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
        => UseAsync(async () =>
        {
            var torrent = await client.GetTorrentAsync(hash, ct);
            if (torrent != null) torrent.EndpointBinding = EndpointBinding;
            return torrent;
        });
    public Task<bool> AddTorrentAsync(string url, string? category = null, string? savePath = null, CancellationToken ct = default) => UseAsync(() => client.AddTorrentAsync(url, category, savePath, ct));
    public Task<bool> DeleteTorrentsAsync(List<string> hashes, bool deleteFiles = false, CancellationToken ct = default) => UseAsync(() => client.DeleteTorrentsAsync(hashes, deleteFiles, ct));
    public async Task<bool> PauseTorrentsAsync(List<string> hashes, CancellationToken ct = default)
        => await (await PrepareRegisteredRunningAsync(hashes, false, ct))();
    public async Task<bool> ResumeTorrentsAsync(List<string> hashes, CancellationToken ct = default)
        => await (await PrepareRegisteredRunningAsync(hashes, true, ct))();
    public async Task<bool> PauseTorrentAsync(string hash, CancellationToken ct = default)
        => await (await PrepareRegisteredRunningAsync([hash], false, ct, single: true))();
    public async Task<bool> ResumeTorrentAsync(string hash, CancellationToken ct = default)
        => await (await PrepareRegisteredRunningAsync([hash], true, ct, single: true))();

    internal static Task<Func<Task<bool>>> PrepareRunningCommandAsync(ITorrentClient client, string hash, bool run,
        CancellationToken ct, bool single = false)
        => client is RegisteredTorrentClient registered ? registered.PrepareRegisteredRunningAsync([hash], run, ct, single)
            : PrepareTransportRunningAsync(client, [hash], run, ct, single);

    internal async Task<Func<List<string>, Task<bool>>> PrepareRunningSelectionAsync(bool run, CancellationToken ct)
    {
        if (client is QBittorrentClient qbit)
        {
            var send = await UseAsync(() => qbit.PrepareRunningSelectionAsync(run, ct));
            return hashes => UseAsync(() => send(string.Join("|", hashes)));
        }
        return hashes => UseAsync(() => run ? client.ResumeTorrentsAsync(hashes, ct) : client.PauseTorrentsAsync(hashes, ct));
    }

    private async Task<Func<Task<bool>>> PrepareRegisteredRunningAsync(List<string> hashes, bool run, CancellationToken ct, bool single = false)
    {
        var dispatch = await UseAsync(() => PrepareTransportRunningAsync(client, hashes, run, ct, single));
        // The route probe does not admit a mutation; a retired reference must refuse at actual dispatch.
        return () => UseAsync(dispatch);
    }

    private static Task<Func<Task<bool>>> PrepareTransportRunningAsync(ITorrentClient client, List<string> hashes, bool run,
        CancellationToken ct, bool single)
        => client is QBittorrentClient qbit ? qbit.PrepareRunningMutationAsync(hashes, run, ct)
            : Task.FromResult<Func<Task<bool>>>(() => run
                ? single ? client.ResumeTorrentAsync(hashes[0], ct) : client.ResumeTorrentsAsync(hashes, ct)
                : single ? client.PauseTorrentAsync(hashes[0], ct) : client.PauseTorrentsAsync(hashes, ct));

    public Task<bool> SetCategoryAsync(List<string> hashes, string category, CancellationToken ct = default) => UseAsync(() => client.SetCategoryAsync(hashes, category, ct));
    public Task<Dictionary<string, TorrentClientCategory>> GetCategoriesAsync(CancellationToken ct = default) => UseAsync(() => client.GetCategoriesAsync(ct));
    public Task<bool> AddTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct = default)
        => UpdateAssignmentsAsync(hashes, tags, true, ct);
    public Task<bool> RemoveTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct = default)
        => UpdateAssignmentsAsync(hashes, tags, false, ct);
    public Task<bool> CreateTagsAsync(List<string> tags, CancellationToken ct = default)
    {
        var allowed = Allowed(tags, canonicalize: true);
        return allowed.Count == 0 ? Task.FromResult(true) : UseAsync(() => client.CreateTagsAsync(allowed, ct));
    }

    private static List<string> Allowed(List<string> tags, bool canonicalize) => tags.SelectMany(TorrentTags.Split)
        .Where(tag => !TorrentInfo.IsReservedAutomationTag(tag))
        .Select(tag => canonicalize ? TorrentTags.Canonical(tag) : tag).Distinct(StringComparer.Ordinal).ToList();

    internal Task<bool> UpdateVerifiedTagAsync(string hash, string tag, bool adding, Func<Task<bool>> canDispatch,
        CancellationToken ct, bool exactRemoval = false)
        => UpdateVerifiedTagsAsync(hash, [tag], adding, canDispatch, ct, exactRemoval);

    internal Task<bool> UpdateVerifiedTagsAsync(string hash, List<string> tags, bool adding, Func<Task<bool>> canDispatch,
        CancellationToken ct, bool exactRemoval = false, Action? onAdmissionDeferred = null)
        => UpdateAssignmentsAsync([hash], tags, adding, ct, canDispatch, exactRemoval, onAdmissionDeferred);

    private Task<bool> UpdateAssignmentsAsync(List<string> hashes, List<string> tags, bool adding, CancellationToken ct,
        Func<Task<bool>>? canDispatch = null, bool exactRemoval = false, Action? onAdmissionDeferred = null)
    {
        var allowed = Allowed(tags, adding);
        if (allowed.Count == 0) return Task.FromResult(true);
        return UseAsync(async () =>
        {
            async Task<bool> CurrentAssignmentAsync()
            {
                if (canDispatch != null && !await canDispatch()) return false;
                lock (_gate) RequireCurrent();
                return true;
            }
            if (scopes == null)
                return await CurrentAssignmentAsync()
                    && (adding ? await client.AddTagsAsync(hashes, allowed, ct) : await client.RemoveTagsAsync(hashes, allowed, ct));
            await using var scope = scopes.CreateAsyncScope();
            return await TagAssignmentCommands.ApplyAsync(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(),
                _tagScope, client, hashes, allowed, adding, ct, CurrentAssignmentAsync, exactRemoval, onAdmissionDeferred);
        });
    }

    internal Task<TagMigrationResult> MigrateTagsAsync(string id, IReadOnlySet<string> confirmedTags,
        TorrentarrDbContext db, Action confirmTarget, CancellationToken ct)
        => UseAsync(() => TorrentTagMigration.ApplyAsync(id, client, confirmedTags, db, ct, confirmTarget, _tagScope, EndpointBinding));

    internal Task<TagMigrationResult> MigrateAutomaticTagsAsync(string id, TorrentarrDbContext db,
        Func<TorrentInfo, bool> eligible, Action confirmTarget, CancellationToken ct)
        => UseAsync(() => TorrentTagMigration.ApplyAsync(id, client, new HashSet<string>(), db, ct,
            confirmTarget, _tagScope, EndpointBinding, automaticScope: eligible));

    public Task<List<string>> GetTagsAsync(CancellationToken ct = default) => UseAsync(() => client.GetTagsAsync(ct));
    public Task<List<TorrentTracker>> GetTorrentTrackersAsync(string hash, CancellationToken ct = default) => UseAsync(() => client.GetTorrentTrackersAsync(hash, ct));
    public Task<TorrentPropertiesRecord?> GetTorrentPropertiesAsync(string hash, CancellationToken ct = default) => UseAsync(() => client.GetTorrentPropertiesAsync(hash, ct));
    public Task<List<TorrentFileRecord>> GetTorrentFilesAsync(string hash, CancellationToken ct = default) => UseAsync(() => client.GetTorrentFilesAsync(hash, ct));
    public Task<TorrentPieceEvidence?> GetTorrentPieceEvidenceAsync(string hash, CancellationToken ct = default) => UseAsync(() => client.GetTorrentPieceEvidenceAsync(hash, ct));
    public Task<bool> ReannounceTorrentsAsync(List<string> hashes, CancellationToken ct = default) => UseAsync(() => client.ReannounceTorrentsAsync(hashes, ct));
    public Task<bool> RecheckTorrentsAsync(List<string> hashes, CancellationToken ct = default) => UseAsync(() => client.RecheckTorrentsAsync(hashes, ct));
    public Task<bool> SetShareLimitsAsync(string hash, double ratioLimit, long seedingTimeLimit, CancellationToken ct = default) => UseAsync(() => client.SetShareLimitsAsync(hash, ratioLimit, seedingTimeLimit, ct));
    public Task<bool> SetShareLimitsAsync(string hash, double ratioLimit, long seedingTimeLimit, long inactiveSeedingTimeLimit, CancellationToken ct = default) => UseAsync(() => client.SetShareLimitsAsync(hash, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, ct));
    public Task<bool> SetShareLimitsAsync(TorrentInfo expected, double ratioLimit, long seedingTimeLimit, long? inactiveSeedingTimeLimit, CancellationToken ct = default)
        => expected.EndpointBinding != EndpointBinding ? Task.FromResult(false)
            : UseAsync(() => client is QBittorrentClient qbit
                ? qbit.SetShareLimitsVerifiedAsync(expected, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, isCurrent, ct)
                : client.SetShareLimitsAsync(expected, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, ct));
    internal static Task<bool> SetProtectedShareLimitsAsync(ITorrentClient client, TorrentInfo expected, double ratioLimit,
        long seedingTimeLimit, long? inactiveSeedingTimeLimit, Func<TorrentInfo, CancellationToken, Task<bool>> authorize,
        Func<TorrentInfo, bool> finalCheck, CancellationToken ct)
        => client is RegisteredTorrentClient registered
            ? registered.SetRegisteredProtectedShareLimitsAsync(expected, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, authorize, finalCheck, ct)
            : SetTransportProtectedShareLimitsAsync(client, expected, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, authorize, finalCheck, null, ct);

    private Task<bool> SetRegisteredProtectedShareLimitsAsync(TorrentInfo expected, double ratioLimit, long seedingTimeLimit,
        long? inactiveSeedingTimeLimit, Func<TorrentInfo, CancellationToken, Task<bool>> authorize, Func<TorrentInfo, bool> finalCheck, CancellationToken ct)
        => expected.EndpointBinding != EndpointBinding ? Task.FromResult(false)
            : UseAsync(() => SetTransportProtectedShareLimitsAsync(client, expected, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit,
                authorize, finalCheck, () => { lock (_gate) return !_retired && (isCurrent == null || isCurrent()); }, ct));

    private static async Task<bool> SetTransportProtectedShareLimitsAsync(ITorrentClient client, TorrentInfo expected,
        double ratioLimit, long seedingTimeLimit, long? inactiveSeedingTimeLimit,
        Func<TorrentInfo, CancellationToken, Task<bool>> authorize, Func<TorrentInfo, bool> finalCheck, Func<bool>? isCurrent, CancellationToken ct)
    {
        if (client is QBittorrentClient qbit)
            return await qbit.SetShareLimitsVerifiedAsync(expected, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, isCurrent, ct, authorize, finalCheck);
        var current = await client.GetTorrentAsync(expected.Hash, ct);
        if (current == null) return false;
        current.ClientInstanceId = expected.ClientInstanceId;
        if (!await authorize(current, ct)) return false;
        var latest = await client.GetTorrentAsync(expected.Hash, ct);
        if (latest == null) return false;
        latest.ClientInstanceId = expected.ClientInstanceId;
        if (!finalCheck(latest) || isCurrent != null && !isCurrent()) return false;
        if (!await client.SetShareLimitsAsync(latest, ratioLimit, seedingTimeLimit, inactiveSeedingTimeLimit, ct))
            throw new IOException("Torrent client did not confirm the protected native share limit update.");
        return true;
    }

    public Task<bool> SetDownloadLimitAsync(string hash, long limit, CancellationToken ct = default) => UseAsync(() => client.SetDownloadLimitAsync(hash, limit, ct));
    public Task<bool> SetUploadLimitAsync(string hash, long limit, CancellationToken ct = default) => UseAsync(() => client.SetUploadLimitAsync(hash, limit, ct));
    public Task<bool> SetSuperSeedingAsync(string hash, bool enabled, CancellationToken ct = default) => UseAsync(() => client.SetSuperSeedingAsync(hash, enabled, ct));
    public Task<bool> SetAutomaticManagementAsync(List<string> hashes, bool enabled, CancellationToken ct = default) => UseAsync(() => client.SetAutomaticManagementAsync(hashes, enabled, ct));
    public Task<bool> SetTopPriorityAsync(string hash, CancellationToken ct = default) => UseAsync(() => client.SetTopPriorityAsync(hash, ct));
    public Task<bool> AddTrackersAsync(string hash, List<string> urls, CancellationToken ct = default) => UseAsync(() => client.AddTrackersAsync(hash, urls, ct));
    public Task<bool> RemoveTrackersAsync(string hash, List<string> urls, CancellationToken ct = default) => UseAsync(() => client.RemoveTrackersAsync(hash, urls, ct));
    public Task<bool> SetFilePriorityAsync(string hash, int[] fileIds, int priority, CancellationToken ct = default) => UseAsync(() => client.SetFilePriorityAsync(hash, fileIds, priority, ct));
    public Task<bool> CreateCategoryAsync(string name, string? savePath = null, CancellationToken ct = default) => UseAsync(() => client.CreateCategoryAsync(name, savePath, ct));
    public Task<bool> EditCategoryAsync(string name, string savePath, CancellationToken ct = default) => UseAsync(() => client.EditCategoryAsync(name, savePath, ct));
    public Task<bool> DeleteCategoryAsync(string name, CancellationToken ct = default) => UseAsync(() => client.DeleteCategoryAsync(name, ct));
    public Task<TorrentTransferRecord?> GetTransferInfoAsync(CancellationToken ct = default) => UseAsync(() => client.GetTransferInfoAsync(ct));
    public Task<NativeFileStorageLayout?> GetNativeFileStorageLayoutAsync(CancellationToken ct = default) => UseAsync(() => client.GetNativeFileStorageLayoutAsync(ct));
    public Task<NativeShareLimits?> GetGlobalShareLimitsAsync(CancellationToken ct = default) => UseAsync(() => client.GetGlobalShareLimitsAsync(ct));
    public Task<bool?> GetAlternateSpeedLimitsStateAsync(CancellationToken ct = default) => UseAsync(() => client.GetAlternateSpeedLimitsStateAsync(ct));
    public Task<IReadOnlyDictionary<string, byte[]>> ExportResumeDataAsync(string hash, CancellationToken ct = default) => UseAsync(() => client.ExportResumeDataAsync(hash, ct));
}

internal sealed record TorrentClientTagTarget(string Type, string Host, int Port, string UserName, string Password,
    bool SkipTlsVerify, string AuthMode, string ApiKey)
{
    internal static TorrentClientTagTarget? From(TorrentClientInstanceConfig? config) =>
        config is { Disabled: false } && config.Host != "CHANGE_ME"
            ? new(config.Type, config.Host, config.Port, config.UserName, config.Password, config.SkipTLSVerify,
                config.AuthMode, config.APIKey)
            : null;
}
