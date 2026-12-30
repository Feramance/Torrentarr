using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Tests.Services;

internal sealed class StatisticsSnapshotFixture : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"torrentarr-statistics-{Guid.NewGuid():N}.db");
    private readonly ServiceProvider _services;

    public StatisticsSnapshotFixture()
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ToString();
        _services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        using var scope = CreateScope();
        scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
        Snapshots = new(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TorrentStatisticsSnapshots>.Instance);
    }

    internal TorrentStatisticsSnapshots Snapshots { get; }
    internal IServiceScope CreateScope() => _services.CreateScope();

    public void Dispose()
    {
        _services.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_path + suffix);
    }
}
