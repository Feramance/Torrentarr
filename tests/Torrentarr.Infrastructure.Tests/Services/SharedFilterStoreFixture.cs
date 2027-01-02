using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Tests.Services;

internal sealed class SharedFilterStoreFixture : IDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly ServiceProvider _services;
    internal IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    internal SharedFilterStoreFixture()
    {
        var connectionString = $"Data Source=shared-filter-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connectionString); _keepAlive.Open();
        _services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connectionString)).BuildServiceProvider();
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
    }

    public void Dispose() { _services.Dispose(); _keepAlive.Dispose(); }
}
