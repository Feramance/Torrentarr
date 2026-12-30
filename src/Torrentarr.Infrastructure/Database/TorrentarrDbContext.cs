using Torrentarr.Infrastructure.Database.Models;
using Microsoft.EntityFrameworkCore;

namespace Torrentarr.Infrastructure.Database;

/// <summary>
/// EF Core DbContext for Torrentarr
/// Preserves compatible qBitrr logical data through migrations; Torrentarr owns its SQLite schema
/// </summary>
public class TorrentarrDbContext : DbContext
{
    public TorrentarrDbContext(DbContextOptions<TorrentarrDbContext> options)
        : base(options)
    {
    }

    public DbSet<MoviesFilesModel> Movies { get; set; }
    public DbSet<EpisodeFilesModel> Episodes { get; set; }
    public DbSet<SeriesFilesModel> Series { get; set; }
    public DbSet<AlbumFilesModel> Albums { get; set; }
    public DbSet<TrackFilesModel> Tracks { get; set; }
    public DbSet<ArtistFilesModel> Artists { get; set; }
    public DbSet<BookFilesModel> Books { get; set; }
    public DbSet<AuthorFilesModel> Authors { get; set; }
    public DbSet<TorrentLibrary> TorrentLibrary { get; set; }
    public DbSet<MovieQueueModel> MovieQueue { get; set; }
    public DbSet<EpisodeQueueModel> EpisodeQueue { get; set; }
    public DbSet<AlbumQueueModel> AlbumQueue { get; set; }
    public DbSet<BookQueueModel> BookQueue { get; set; }
    public DbSet<FilesQueued> FilesQueued { get; set; }
    public DbSet<WorkerHistoryEvent> WorkerHistory { get; set; }
    public DbSet<SearchActivity> SearchActivity { get; set; }
    public DbSet<SonarrSearchRetry> SonarrSearchRetries { get; set; }
    public DbSet<MaintenanceState> MaintenanceState { get; set; }
    public DbSet<MaintenanceHistoryRecord> MaintenanceHistory { get; set; }

    public DbSet<ArrActivitySample> ArrActivitySamples { get; set; }
    public DbSet<ArrActivityOperation> ArrActivityOperations { get; set; }
    public DbSet<SearchDecision> SearchDecisions { get; set; }

    public DbSet<TransferSample> TransferSamples { get; set; }

    public DbSet<OperationalIssue> OperationalIssues { get; set; }
    public DbSet<OperationalRepairAttempt> OperationalRepairAttempts { get; set; }
    public DbSet<IssueAlertEvent> IssueAlertEvents { get; set; }
    public DbSet<TorrentTimer> TorrentTimers { get; set; }
    public DbSet<RetirementUploadObservation> RetirementUploads { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<AutomationInventoryRecord>().HasKey(p => new { p.Client, p.Hash });
        modelBuilder.Entity<AutomationInventoryRecord>().HasIndex(p => new { p.Client, p.Generation, p.HasProtection }).HasDatabaseName("IX_inventory_protection");
        modelBuilder.Entity<AutomationInventoryRecord>().Property(p => p.HasProtection).HasDefaultValue(false);
        modelBuilder.Entity<TorrentStatisticsRecord>().HasKey(p => p.Client);
        modelBuilder.Entity<TorrentStatisticsRow>().HasKey(p => new { p.Client, p.Generation, p.Ordinal });
        modelBuilder.Entity<ReleaseMetadataCacheRecord>().HasKey(p => new { p.ProviderBinding, p.MediaType, p.TmdbId });
        modelBuilder.Entity<ReleaseMetadataCacheRecord>().HasIndex(p => p.CachedAtUtcTicks).HasDatabaseName("IX_release_metadata_cached_at");
        modelBuilder.Entity<StandaloneIssueSubjectRecord>().HasKey(p => new { p.Client, p.Hash });
        modelBuilder.Entity<FreeSpaceObservationRecord>().HasKey(p => new { p.Client, p.Path });
        modelBuilder.HasDbFunction(typeof(CatalogTitleSearch).GetMethod(nameof(CatalogTitleSearch.Matches))!)
            .HasName(CatalogTitleSearch.FunctionName);
        modelBuilder.HasDbFunction(typeof(ClientIdentityQuery).GetMethod(nameof(ClientIdentityQuery.Matches))!)
            .HasName(ClientIdentityQuery.FunctionName);
        modelBuilder.Entity<WorkerHistoryEvent>().Property(e => e.Timestamp).HasConversion<long>();
        modelBuilder.Entity<WorkerHistoryEvent>().Property(e => e.CompletedAt).HasConversion<long>();
        modelBuilder.Entity<WorkerHistoryEvent>().HasIndex(e => new { e.Instance, e.Id }).HasDatabaseName("IX_history_instance");
        modelBuilder.Entity<WorkerHistoryEvent>().HasIndex(e => new { e.Instance, e.Loop, e.Id }).HasDatabaseName("IX_history_loop");
        modelBuilder.Entity<WorkerHistoryEvent>().HasIndex(e => new { e.Type, e.Id }).HasDatabaseName("IX_history_type");
        modelBuilder.Entity<WorkerHistoryEvent>().HasIndex(e => e.Timestamp).HasDatabaseName("IX_history_timestamp");
        modelBuilder.Entity<TorrentTimer>().HasKey(t => new { t.Client, t.Hash, t.AddedOn, t.Kind });
        modelBuilder.Entity<RetirementUploadObservation>().HasKey(o => new { o.Client, o.Hash });
        modelBuilder.Entity<IssueAlertEvent>().HasIndex(e => new { e.IssueId, e.OpenedAt, e.State }).IsUnique();
        modelBuilder.Entity<MaintenanceHistoryRecord>().HasKey(row => row.Sequence);
        modelBuilder.Entity<MaintenanceHistoryRecord>().HasIndex(row => row.RunId).IsUnique();
        modelBuilder.Entity<MaintenanceHistoryRecord>().HasIndex(row => row.StartedAtTicks);
        modelBuilder.Entity<ArrActivitySample>().HasKey(s => new { s.Instance, s.Server, s.Type, s.Minute });
        modelBuilder.Entity<SearchDecision>().HasKey(s => new { s.Instance, s.Key });
        modelBuilder.Entity<ArrActivitySample>().HasIndex(s => s.Minute);
        modelBuilder.Entity<ArrActivityOperation>().HasKey(s => new { s.Instance, s.Server, s.Type, s.CommandId, s.SubmissionId });
        modelBuilder.Entity<ArrActivityOperation>().Property(s => s.SubmissionId).HasDefaultValue("");
        modelBuilder.Entity<ArrActivityOperation>().Property(s => s.ReusedCommandId).HasDefaultValue(false).IsConcurrencyToken();
        modelBuilder.Entity<ArrActivityOperation>().Property(s => s.IdentityConflict).HasDefaultValue(false).IsConcurrencyToken();
        modelBuilder.Entity<ArrActivityOperation>().Property(s => s.NativeQueuedAt).IsConcurrencyToken();
        modelBuilder.Entity<ArrActivityOperation>().Property(s => s.CommandName).IsConcurrencyToken();
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => new { s.Instance, s.Server, s.Type, s.EvidenceId }).IsUnique();
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => new { s.Server, s.Type, s.EvidenceId });
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => s.SubmittedAt);
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => s.ConfirmedAt);
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => new { s.Instance, s.DownloadId });
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => new { s.Instance, s.Outcome });
        modelBuilder.Entity<ArrActivityOperation>().HasIndex(s => new { s.Server, s.Type, s.CommandId });
        modelBuilder.Entity<TransferSample>().HasKey(s => new { s.ClientInstance, s.EndpointBinding, s.Minute });
        modelBuilder.Entity<TransferSample>().HasIndex(s => s.Minute);
        modelBuilder.Entity<OperationalIssue>().Property(i => i.ArrInstance).UseCollation("NOCASE");
        modelBuilder.Entity<OperationalIssue>().Property(i => i.ClientInstance).UseCollation("NOCASE");
        modelBuilder.Entity<OperationalIssue>().HasIndex(i => new { i.Code, i.ArrInstance, i.ClientInstance, i.SubjectType, i.SubjectId }).IsUnique();
        modelBuilder.Entity<OperationalIssue>().HasIndex(i => new { i.ResolvedAt, i.Category, i.LastObserved });
        modelBuilder.Entity<OperationalRepairAttempt>().HasIndex(i => new { i.IssueId, i.StartedAt, i.Outcome }).IsUnique();
        modelBuilder.Entity<OperationalRepairAttempt>().HasIndex(i => i.FinishedAt);
        modelBuilder.Entity<OperationalRepairAttempt>().HasOne<OperationalIssue>().WithMany().HasForeignKey(i => i.IssueId);

        // Configure table names to match qBitrr (lowercase)
        modelBuilder.Entity<MoviesFilesModel>().ToTable("moviesfilesmodel");
        modelBuilder.Entity<EpisodeFilesModel>().ToTable("episodefilesmodel");
        modelBuilder.Entity<SeriesFilesModel>().ToTable("seriesfilesmodel");
        modelBuilder.Entity<AlbumFilesModel>().ToTable("albumfilesmodel");
        modelBuilder.Entity<TrackFilesModel>().ToTable("trackfilesmodel");
        modelBuilder.Entity<ArtistFilesModel>().ToTable("artistfilesmodel");
        modelBuilder.Entity<BookFilesModel>().ToTable("bookfilesmodel");
        modelBuilder.Entity<AuthorFilesModel>().ToTable("authorfilesmodel");
        modelBuilder.Entity<TorrentLibrary>().ToTable("torrentlibrary");
        modelBuilder.Entity<MovieQueueModel>().ToTable("moviequeuemodel");
        modelBuilder.Entity<EpisodeQueueModel>().ToTable("episodequeuemodel");
        modelBuilder.Entity<AlbumQueueModel>().ToTable("albumqueuemodel");
        modelBuilder.Entity<BookQueueModel>().ToTable("bookqueuemodel");
        modelBuilder.Entity<FilesQueued>().ToTable("filesqueued");
        modelBuilder.Entity<SearchActivity>().ToTable("searchactivity");

        // Configure unique index for TorrentLibrary (Hash, QbitInstance)
        modelBuilder.Entity<TorrentLibrary>()
            .HasIndex(t => new { t.Hash, t.QbitInstance })
            .IsUnique();

        // qBitrr parity: maintain ArrInstance indexes for high-frequency lookups.
        modelBuilder.Entity<MoviesFilesModel>().HasIndex(m => m.ArrInstance).HasDatabaseName("idx_arrinstance_movies");
        modelBuilder.Entity<EpisodeFilesModel>().HasIndex(e => e.ArrInstance).HasDatabaseName("idx_arrinstance_episodes");
        modelBuilder.Entity<SeriesFilesModel>().HasIndex(s => s.ArrInstance).HasDatabaseName("idx_arrinstance_series");
        modelBuilder.Entity<AlbumFilesModel>().HasIndex(a => a.ArrInstance).HasDatabaseName("idx_arrinstance_albums");
        modelBuilder.Entity<ArtistFilesModel>().HasIndex(a => a.ArrInstance).HasDatabaseName("idx_arrinstance_artists");
        modelBuilder.Entity<TrackFilesModel>().HasIndex(t => t.ArrInstance).HasDatabaseName("idx_arrinstance_tracks");
        modelBuilder.Entity<TrackFilesModel>().HasIndex(t => new { t.ArrInstance, t.AlbumId }).HasDatabaseName("idx_arrinstance_album_tracks");
        modelBuilder.Entity<MovieQueueModel>().HasIndex(q => q.ArrInstance).HasDatabaseName("idx_arrinstance_moviequeue");
        modelBuilder.Entity<EpisodeQueueModel>().HasIndex(q => q.ArrInstance).HasDatabaseName("idx_arrinstance_episodequeue");
        modelBuilder.Entity<AlbumQueueModel>().HasIndex(q => q.ArrInstance).HasDatabaseName("idx_arrinstance_albumqueue");
        modelBuilder.Entity<BookFilesModel>().HasIndex(b => b.ArrInstance).HasDatabaseName("idx_arrinstance_books");
        modelBuilder.Entity<AuthorFilesModel>().HasIndex(a => a.ArrInstance).HasDatabaseName("idx_arrinstance_authors");
        modelBuilder.Entity<BookQueueModel>().HasIndex(q => q.ArrInstance).HasDatabaseName("idx_arrinstance_bookqueue");
        modelBuilder.Entity<FilesQueued>().HasIndex(f => f.ArrInstance).HasDatabaseName("idx_arrinstance_filesqueued");
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
        {
            // Default connection string (will be overridden by DI)
            var homePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dbPath = Path.Combine(homePath, ".config", "torrentarr", "torrentarr.db");
            optionsBuilder.UseSqlite($"Data Source={dbPath}");

            // SQLite-specific options — only when we're setting up the default connection.
            // Skipped when a test or other caller overrides via DI (InMemory, named SQLite, etc.).
            optionsBuilder.UseSqlite(options =>
            {
                options.CommandTimeout(30);
            });
        }
    }
}

/// <summary>
/// Extension methods for configuring the database with WAL mode
/// </summary>
public static class DbContextExtensions
{
    public static void ConfigureWalMode(this TorrentarrDbContext context)
    {
        // WAL mode pragmas are SQLite-only. Skip for InMemory or other test providers.
        if (context.Database.ProviderName != "Microsoft.EntityFrameworkCore.Sqlite")
            return;

        // Enable WAL (Write-Ahead Logging) mode for better concurrency
        context.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        context.Database.ExecuteSqlRaw("PRAGMA synchronous=NORMAL;");
        context.Database.ExecuteSqlRaw("PRAGMA temp_store=MEMORY;");
        context.Database.ExecuteSqlRaw("PRAGMA mmap_size=30000000000;");
        context.Database.ExecuteSqlRaw("PRAGMA page_size=4096;");
        context.Database.ExecuteSqlRaw("PRAGMA cache_size=10000;");
    }
}
