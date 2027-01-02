using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Ensures Arr/qBit categories exist on all instances (qBitrr <c>_ensure_category_on_all_instances</c>).
/// </summary>
public class QBitCategoryEnsureService
{
    private readonly ILogger<QBitCategoryEnsureService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly ITorrentClientRegistry _qbitManager;

    public QBitCategoryEnsureService(
        ILogger<QBitCategoryEnsureService> logger,
        TorrentarrConfig config,
        ITorrentClientRegistry qbitManager)
    {
        _logger = logger;
        _config = config;
        _qbitManager = qbitManager;
    }

    public async Task<bool> EnsureCategoryOnAllInstancesAsync(string category, CancellationToken ct = default)
    {
        var leaf = CategoryPathHelper.NormalizeCategory(category);
        if (string.IsNullOrEmpty(leaf))
            return true;

        var prefixPaths = CategoryPathHelper.CategoryParents(leaf);
        if (prefixPaths.Count == 0)
            prefixPaths = new[] { leaf }.ToList();
        else if (!prefixPaths.Contains(leaf, StringComparer.Ordinal))
            prefixPaths = prefixPaths.Append(leaf).ToList();


        var succeeded = true;

        foreach (var (instanceName, client) in _qbitManager.GetAllClients())
        {
            if (!client.Capabilities.Categories) continue;
            try
            {
                var categories = await client.GetCategoriesAsync(ct);
                foreach (var parent in prefixPaths)
                {
                    if (categories.ContainsKey(parent))
                        continue;

                    var parentsOfParent = CategoryPathHelper.CategoryParents(parent);
                    string root;
                    string relative;
                    if (parentsOfParent.Count > 0
                        && categories.TryGetValue(parentsOfParent[^1], out var parentInfo)
                        && !string.IsNullOrEmpty(parentInfo.SavePath))
                    {
                        root = parentInfo.SavePath;
                        relative = parent.Split('/').Last();
                    }
                    else
                    {
                        root = ResolveCompletedRoot(instanceName);
                        relative = parent;
                    }
                    var windows = NativeClientPath.IsWindows(root);
                    // Validate the full hierarchy before creating the first missing parent.
                    if (leaf.Split('/').Any(part => !NativeClientPath.TryNormalizeRelative(part, windows, out _))
                        || windows && !NativeClientPath.WindowsRepresentableRelative(leaf)
                        || !NativeClientPath.TryJoin(root, relative, out var savePath))
                        throw new InvalidDataException("Category hierarchy cannot be safely joined to the client's native download root.");

                    var created = await client.CreateCategoryAsync(parent, savePath, ct);
                    if (created)
                    {
                        _logger.LogInformation(
                            "Created category '{Category}' on instance '{Instance}' (save_path={Path})",
                            parent, instanceName, savePath);
                        categories[parent] = new TorrentClientCategory { Name = parent, SavePath = savePath };
                    }
                    else
                        succeeded = false;
                }
            }
            catch (Exception ex)
            {
                succeeded = false;
                _logger.LogWarning(ex, "Failed ensuring category '{Category}' on instance '{Instance}'", leaf, instanceName);
            }
        }
        return succeeded;
    }

    private string ResolveCompletedRoot(string instanceName)
    {
        var path = _config.GetTorrentClient(instanceName)?.DownloadPath;
        if (!string.IsNullOrWhiteSpace(path) && path != "CHANGE_ME") return path;
        throw new InvalidOperationException($"Client '{instanceName}' has no DownloadPath; cannot create category without a client download root.");
    }
}
