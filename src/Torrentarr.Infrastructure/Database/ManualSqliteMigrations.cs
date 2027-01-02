using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Database;

/// <summary>
/// SQLite column/table patches that <c>EnsureCreated</c> will not apply on an existing database.
/// Called from Host and WebUI so Readarr tables exist after upgrading an existing <c>torrentarr.db</c>.
/// </summary>
public static class ManualSqliteMigrations
{
    public static void Apply(TorrentarrDbContext db)
    {
        CreateTableIfMissing(db, "torrentarr_worker_history", """
            CREATE TABLE IF NOT EXISTS torrentarr_worker_history (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Timestamp INTEGER NOT NULL, RunId TEXT NOT NULL DEFAULT '',
                Instance TEXT NOT NULL, Loop TEXT NOT NULL, Type TEXT NOT NULL, Source TEXT NOT NULL,
                SubjectType TEXT NOT NULL, SubjectId TEXT NOT NULL, Summary TEXT NOT NULL,
                Outcome TEXT NOT NULL, Details TEXT NOT NULL, ClientInstance TEXT NOT NULL,
                Server TEXT NOT NULL, CommandId INTEGER, SubmittedAt INTEGER, CompletedAt INTEGER, ReconciliationInstance TEXT, ArrType TEXT
            );
            """);
        AddColumnIfMissing(db, "torrentarr_worker_history", "RunId", "TEXT NOT NULL DEFAULT ''");
        AddColumnIfMissing(db, "torrentarr_worker_history", "ReconciliationInstance", "TEXT");
        AddColumnIfMissing(db, "torrentarr_worker_history", "ArrType", "TEXT");
        AddColumnIfMissing(db, "torrentarr_worker_history", "SubmissionId", "TEXT");
        AddColumnIfMissing(db, "torrentarr_worker_history", "CommandName", "TEXT");
        AddColumnIfMissing(db, "torrentarr_worker_history", "NativeQueuedAt", "INTEGER");
        AddColumnIfMissing(db, "torrentarr_worker_history", "TorrentAddedOn", "INTEGER");
        AddColumnIfMissing(db, "torrentarr_worker_history", "ClientEndpointBinding", "TEXT");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_instance ON torrentarr_worker_history (Instance, Id)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_loop ON torrentarr_worker_history (Instance, Loop, Id)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_type ON torrentarr_worker_history (Type, Id)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_timestamp ON torrentarr_worker_history (Timestamp)");
        // Keep the unresolved-history polling index selective even when the broader command ID index
        // exists. SQLite prefers the additional equality on Outcome to scanning terminal siblings.
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_index_info('IX_history_pending_reconciliation') WHERE name IN ('Outcome','CommandId')").Single() != 2)
            db.Database.ExecuteSqlRaw("DROP INDEX IF EXISTS IX_history_pending_reconciliation");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_pending_reconciliation ON torrentarr_worker_history (COALESCE(ReconciliationInstance, Instance), Outcome, CommandId) WHERE Outcome = 'submitted' AND CommandId IS NOT NULL");
        // Accepted command IDs (including historical/terminal siblings) fence reused native IDs without scanning retained history.
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_command_incarnations ON torrentarr_worker_history (COALESCE(ReconciliationInstance, Instance), CommandId) WHERE CommandId IS NOT NULL");
        // Native command IDs belong to the endpoint, not only to a configured logical name.
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_endpoint_incarnations ON torrentarr_worker_history (Server, ArrType, CommandId) WHERE CommandId IS NOT NULL");
        // An unbound historical server key remains a possible same-type native ID competitor.
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_history_type_command_incarnations ON torrentarr_worker_history (ArrType, CommandId) WHERE CommandId IS NOT NULL");
        CreateTableIfMissing(db, "torrentarr_operational_issues", """
            CREATE TABLE IF NOT EXISTS torrentarr_operational_issues (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, Code TEXT NOT NULL, Category TEXT NOT NULL,
                ArrInstance TEXT COLLATE NOCASE NOT NULL DEFAULT '', ClientInstance TEXT COLLATE NOCASE NOT NULL DEFAULT '',
                SubjectType TEXT NOT NULL, SubjectId TEXT NOT NULL DEFAULT '', Severity TEXT NOT NULL,
                Title TEXT NOT NULL, Impact TEXT NOT NULL, Remediation TEXT NOT NULL, Target TEXT NOT NULL,
                FirstObserved TEXT NOT NULL, LastObserved TEXT NOT NULL, ResolvedAt TEXT, Resolution TEXT,
                Occurrences INTEGER NOT NULL DEFAULT 1,
                UNIQUE(Code, ArrInstance, ClientInstance, SubjectType, SubjectId)
            );
            """);
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS idx_operational_issues_state ON torrentarr_operational_issues (ResolvedAt, Category, LastObserved)");
        AddColumnIfMissing(db, "torrentarr_operational_issues", "EvidenceJson", "TEXT");
        AddColumnIfMissing(db, "torrentarr_operational_issues", "DismissedAt", "TEXT");
        db.Database.ExecuteSqlRaw("UPDATE torrentarr_operational_issues SET Category = 'system' WHERE Code = 'shared-file-filter' AND Category = 'configuration'");
        CreateTableIfMissing(db, "torrentarr_operational_repair_attempts", """
            CREATE TABLE IF NOT EXISTS torrentarr_operational_repair_attempts (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, IssueId INTEGER NOT NULL,
                StartedAt TEXT NOT NULL, FinishedAt TEXT NOT NULL, Outcome TEXT NOT NULL, Detail TEXT,
                FOREIGN KEY(IssueId) REFERENCES torrentarr_operational_issues(Id) ON DELETE CASCADE
            );
            """);
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_torrentarr_operational_repair_attempts_IssueId_StartedAt_Outcome ON torrentarr_operational_repair_attempts(IssueId, StartedAt, Outcome)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_operational_repair_attempts_FinishedAt ON torrentarr_operational_repair_attempts(FinishedAt)");
        ApplyIssueAlertTriggers(db);
        // Artwork availability is no longer an operational issue; retain the old observations as history.
        db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_operational_issues SET ResolvedAt={DateTime.UtcNow}, Resolution='Artwork availability is not an operational issue' WHERE Code='thumbnail.fetch' AND ResolvedAt IS NULL");
        CreateTableIfMissing(db, "torrentarr_inventory_cache", """
            CREATE TABLE IF NOT EXISTS torrentarr_inventory_cache (
                Client TEXT NOT NULL, Hash TEXT NOT NULL, Generation TEXT NOT NULL, Data BLOB NOT NULL, Digest BLOB NOT NULL,
                HasProtection INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (Client, Hash)
            );
            """);
        AddColumnIfMissing(db, "torrentarr_inventory_cache", "HasProtection", "INTEGER NOT NULL DEFAULT 0");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_inventory_protection ON torrentarr_inventory_cache (Client, Generation, HasProtection)");
        // Native presentation data is now read directly; obsolete mirrored rows have no operational authority.
        db.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS torrentarr_statistics_cache_rows");
        db.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS torrentarr_statistics_cache");
        CreateTableIfMissing(db, "torrentarr_free_space_observations", """
            CREATE TABLE IF NOT EXISTS torrentarr_free_space_observations (
                Client TEXT NOT NULL, Path TEXT NOT NULL, Session TEXT NOT NULL, Revision INTEGER NOT NULL,
                CommittedBytes INTEGER, RemainingBytes INTEGER, CompletedAtUtcTicks INTEGER NOT NULL, StartedAtUtcTicks INTEGER,
                BlockedReason TEXT, EnforcementFailed INTEGER NOT NULL, PRIMARY KEY (Client, Path)
            );
            """);
        db.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS torrentarr_issue_subject_cache");
        CreateTableIfMissing(db, "torrentarr_release_metadata", """
            CREATE TABLE IF NOT EXISTS torrentarr_release_metadata (
                ProviderBinding TEXT NOT NULL, MediaType TEXT NOT NULL, TmdbId INTEGER NOT NULL,
                ReleaseDateUtcTicks INTEGER NOT NULL, TvdbId INTEGER, CachedAtUtcTicks INTEGER NOT NULL,
                PRIMARY KEY (ProviderBinding, MediaType, TmdbId)
            );
            """);
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_release_metadata_cached_at ON torrentarr_release_metadata (CachedAtUtcTicks)");
        CreateTableIfMissing(db, "torrentarr_timers", """
            CREATE TABLE IF NOT EXISTS torrentarr_timers (
                Client TEXT NOT NULL, Hash TEXT NOT NULL, AddedOn INTEGER NOT NULL,
                Kind TEXT NOT NULL, Category TEXT NOT NULL, Evidence TEXT NOT NULL,
                ObservedAtUtc INTEGER NOT NULL, StartedAtUtc INTEGER NOT NULL, ExpiresAtUtc INTEGER NOT NULL,
                PRIMARY KEY (Client, Hash, AddedOn, Kind)
            );
            """);
        CreateTableIfMissing(db, "torrentarr_retirement_upload", """
            CREATE TABLE IF NOT EXISTS torrentarr_retirement_upload (
                Client TEXT NOT NULL, Hash TEXT NOT NULL, Identity TEXT NOT NULL, Category TEXT NOT NULL,
                AddedOn INTEGER NOT NULL, UploadFingerprint TEXT NOT NULL, Seen INTEGER NOT NULL, Since INTEGER NOT NULL,
                PRIMARY KEY (Client, Hash)
            );
            """);
        MigrateRetirementUploadEvidence(db);
        AddColumnIfMissing(db, "moviesfilesmodel", "ProfileRecoveryBinding", "TEXT");
        AddColumnIfMissing(db, "seriesfilesmodel", "ProfileRecoveryBinding", "TEXT");
        AddColumnIfMissing(db, "artistfilesmodel", "ProfileRecoveryBinding", "TEXT");
        AddColumnIfMissing(db, "seriesfilesmodel", "tvdbid", "INTEGER NOT NULL DEFAULT 0");

        AddColumnIfMissing(db, "moviesfilesmodel", "InCinemas", "TEXT");
        AddColumnIfMissing(db, "moviesfilesmodel", "DigitalRelease", "TEXT");
        AddColumnIfMissing(db, "moviesfilesmodel", "PhysicalRelease", "TEXT");
        AddColumnIfMissing(db, "moviesfilesmodel", "MinimumAvailability", "TEXT");
        AddColumnIfMissing(db, "moviesfilesmodel", "customformatnames", "TEXT");

        AddColumnIfMissing(db, "episodefilesmodel", "InCinemas", "TEXT");
        AddColumnIfMissing(db, "episodefilesmodel", "DigitalRelease", "TEXT");
        AddColumnIfMissing(db, "episodefilesmodel", "PhysicalRelease", "TEXT");
        AddColumnIfMissing(db, "episodefilesmodel", "MinimumAvailability", "TEXT");
        AddColumnIfMissing(db, "episodefilesmodel", "customformatnames", "TEXT");

        AddColumnIfMissing(db, "albumfilesmodel", "InCinemas", "TEXT");
        AddColumnIfMissing(db, "albumfilesmodel", "DigitalRelease", "TEXT");
        AddColumnIfMissing(db, "albumfilesmodel", "PhysicalRelease", "TEXT");
        AddColumnIfMissing(db, "albumfilesmodel", "MinimumAvailability", "TEXT");
        AddColumnIfMissing(db, "albumfilesmodel", "customformatnames", "TEXT");

        MigrateArrActivitySamples(db);
        MigrateArrActivityOperations(db);
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS torrentarr_maintenance_history (Sequence INTEGER PRIMARY KEY AUTOINCREMENT, RunId TEXT NOT NULL, StartedAtTicks INTEGER NOT NULL, CompletedAtTicks INTEGER NOT NULL, Data TEXT NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_torrentarr_maintenance_history_RunId ON torrentarr_maintenance_history (RunId)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_maintenance_history_StartedAtTicks ON torrentarr_maintenance_history (StartedAtTicks)");
        CreateTableIfMissing(db, "torrentarr_search_decisions", """
            CREATE TABLE IF NOT EXISTS torrentarr_search_decisions (
                Instance TEXT NOT NULL, Key TEXT NOT NULL, ObservedAt INTEGER NOT NULL,
                Occurrences INTEGER NOT NULL, GrabbedAt INTEGER, Data TEXT NOT NULL, PRIMARY KEY (Instance, Key)
            );
            """);
        AddColumnIfMissing(db, "torrentarr_search_decisions", "GrabbedAt", "INTEGER");
        AddColumnIfMissing(db, "torrentarr_search_decisions", "NoGrabAt", "INTEGER");
        AddColumnIfMissing(db, "torrentlibrary", "autodeletependingaddedon", "INTEGER");
        AddColumnIfMissing(db, "torrentlibrary", "importsubmittedat", "INTEGER");
        AddColumnIfMissing(db, "torrentlibrary", "torrentaddedon", "INTEGER");
        AddColumnIfMissing(db, "torrentlibrary", "clientendpointbinding", "TEXT");
        AddColumnIfMissing(db, "torrentlibrary", "clientcategory", "TEXT");
        AddColumnIfMissing(db, "torrentlibrary", "arrserverbinding", "TEXT");
        AddColumnIfMissing(db, "torrentlibrary", "importscanpath", "TEXT");
        AddColumnIfMissing(db, "torrentlibrary", "importscanatticks", "INTEGER");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentlibrary_clientendpointbinding_importscanpath ON torrentlibrary (clientendpointbinding, importscanpath)");
        MigrateTransferSamples(db);
        CreateTableIfMissing(db, "torrentarr_maintenance_state", "CREATE TABLE IF NOT EXISTS torrentarr_maintenance_state (Key TEXT NOT NULL PRIMARY KEY, Data TEXT NOT NULL DEFAULT '{}');");
        MigrateNativeSeedingCounters(db);
        MigrateNativeInventoryProjection(db);
        // Current incident display names are hydrated from the verified native incarnation.
        db.Database.ExecuteSqlRaw("""
            UPDATE torrentarr_maintenance_state SET Data=json_set(Data, '$.TorrentName', '')
            WHERE (Key LIKE '%|tracker-issue' OR Key LIKE '%|recovery:ErrorRecovery' OR Key LIKE '%|recovery:RepairPaused')
                AND CASE WHEN json_valid(Data) THEN json_type(Data, '$.TorrentName')='text' AND json_extract(Data, '$.TorrentName')<>'' ELSE 0 END
            """);
        // File-vector hints were an optional mirror of native torrent metadata.
        db.Database.ExecuteSqlRaw("DELETE FROM torrentarr_maintenance_state WHERE Key='monitor:shared-storage-file-vectors:v1'");
        MigrateCompletedQueueReceiptKeys(db);
        ImportReceiptScope.MigrateHistoricalKeys(db);

        // Recovery lookups use SQLite's ASCII-insensitive LIKE; the binary primary key cannot seek that prefix.
        // Scope the non-unique index to recovery receipts so unrelated query ordering is unaffected.
        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_maintenance_recovery_prefix ON torrentarr_maintenance_state (Key COLLATE NOCASE)
            WHERE instr(lower(Key), '|recovery:') > 0
            """);

        // A shared-storage hold follows an exact endpoint and torrent incarnation across configured aliases.
        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_shared_storage_endpoint_incarnation ON torrentarr_maintenance_state
                (substr(Key, instr(Key, '|') + 1))
            WHERE substr(Key, -15) = '|shared-storage'
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_pending_import_rescue ON torrentarr_maintenance_state
                (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END, Key)
            WHERE substr(Key, -14) = '|import-rescue'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END = 'pending'
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_import_plans ON torrentarr_maintenance_state
                (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Instance') END,
                 CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END,
                 CASE WHEN json_valid(Data) THEN json_extract(Data, '$.State') END, Key)
            WHERE substr(Key, -12) = '|import-plan'
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_pending_failed_parking ON torrentarr_maintenance_state
                (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END, Key)
            WHERE substr(Key, -15) = '|failed-parking'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('moving', 'queue')
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_import_history_hash ON torrentarr_maintenance_state
                (substr(Key, instr(Key, '|') + 1))
            WHERE substr(Key, -12) = '|import-plan' OR substr(Key, -14) = '|import-rescue'
            """);

        db.Database.ExecuteSqlRaw("""
            CREATE INDEX IF NOT EXISTS idx_duplicate_pair_native_hash ON torrentarr_maintenance_state
                (substr(Key, instr(Key, '|') + 1))
            WHERE substr(Key, -14) = '|state-command' AND instr(Data, '"PairKey"') > 0
            """);

        db.Database.ExecuteSqlRaw("DROP INDEX IF EXISTS idx_import_payload_proof_due");
        db.Database.ExecuteSqlRaw("DROP INDEX IF EXISTS idx_import_payload_proof_history");

        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS idx_recycle_protection_candidates ON torrentarr_maintenance_state (Key) WHERE " + RecycleLedger.ProtectivePredicate);
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS idx_recycle_retired_shape ON torrentarr_maintenance_state (Key) WHERE instr(Key,'|recycle:')>0 AND NOT (" + RecycleLedger.ProtectivePredicate + ")");

        CreateTableIfMissing(db, "searchactivity", "CREATE TABLE IF NOT EXISTS searchactivity ( category TEXT NOT NULL PRIMARY KEY, summary TEXT, timestamp TEXT );");
        EnsureReplacementRetryIdentity(db);

        CreateTableIfMissing(db, "bookfilesmodel", """
            CREATE TABLE IF NOT EXISTS bookfilesmodel (
                entryid INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL DEFAULT '',
                monitored INTEGER NOT NULL DEFAULT 0,
                foreignbookid TEXT NOT NULL DEFAULT '',
                releasedate TEXT,
                arrinstance TEXT NOT NULL DEFAULT '',
                searched INTEGER NOT NULL DEFAULT 0,
                bookfileid INTEGER NOT NULL DEFAULT 0,
                isrequest INTEGER NOT NULL DEFAULT 0,
                qualitymet INTEGER NOT NULL DEFAULT 0,
                upgrade INTEGER NOT NULL DEFAULT 0,
                customformatscore INTEGER,
                mincustomformatscore INTEGER,
                customformatmet INTEGER NOT NULL DEFAULT 0,
                reason TEXT,
                authorid INTEGER NOT NULL DEFAULT 0,
                authortitle TEXT,
                qualityprofileid INTEGER,
                qualityprofilename TEXT,
                lastprofileswitchtime TEXT,
                currentprofileid INTEGER,
                originalprofileid INTEGER,
                arrid INTEGER NOT NULL DEFAULT 0,
                hasfile INTEGER NOT NULL DEFAULT 0,
                arrauthorid INTEGER NOT NULL DEFAULT 0,
                incinemas TEXT,
                digitalrelease TEXT,
                physicalrelease TEXT,
                minimumavailability TEXT
            );
            """);

        AddColumnIfMissing(db, "bookfilesmodel", "customformatnames", "TEXT");

        CreateTableIfMissing(db, "authorfilesmodel", """
            CREATE TABLE IF NOT EXISTS authorfilesmodel (
                entryid INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                title TEXT,
                monitored INTEGER,
                arrinstance TEXT NOT NULL DEFAULT '',
                searched INTEGER NOT NULL DEFAULT 0,
                upgrade INTEGER NOT NULL DEFAULT 0,
                bookcount INTEGER NOT NULL DEFAULT 0,
                mincustomformatscore INTEGER,
                qualityprofileid INTEGER,
                qualityprofilename TEXT,
                lastprofileswitchtime TEXT,
                currentprofileid INTEGER,
                originalprofileid INTEGER,
                arrid INTEGER NOT NULL DEFAULT 0
            );
            """);

        CreateTableIfMissing(db, "bookqueuemodel", """
            CREATE TABLE IF NOT EXISTS bookqueuemodel (
                entryid INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                completed INTEGER NOT NULL DEFAULT 0,
                arrinstance TEXT NOT NULL DEFAULT '',
                queueid INTEGER,
                bookid INTEGER,
                authorid INTEGER,
                downloadid TEXT,
                title TEXT,
                authortitle TEXT,
                status TEXT,
                trackeddownloadstatus TEXT,
                trackeddownloadstate TEXT,
                customformatscore INTEGER,
                quality TEXT,
                size INTEGER,
                timeleft TEXT,
                estimatedcompletiontime TEXT,
                added TEXT,
                torrentname TEXT,
                torrenthash TEXT,
                torrentcategory TEXT,
                torrentstate TEXT,
                torrentprogress REAL,
                torrentcontentpath TEXT,
                torrentdownloadpath TEXT
            );
            """);

        CreateTableIfMissing(
            db,
            "torrentarr_manual_migrations",
            "CREATE TABLE IF NOT EXISTS torrentarr_manual_migrations ( name TEXT NOT NULL PRIMARY KEY );");
        const string clearUnknownMovieScores = "clear_unverified_movie_format_zero_v1";
        if (!IsManualMigrationApplied(db, clearUnknownMovieScores)
            && db.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM pragma_table_info('moviesfilesmodel') WHERE name = 'customformatscore'").Single() != 0)
        {
            db.Database.ExecuteSqlRaw("UPDATE moviesfilesmodel SET customformatscore = NULL WHERE customformatscore = 0 AND customformatnames IS NULL");
            MarkManualMigrationApplied(db, clearUnknownMovieScores);
        }

        const string emptyArrInstanceCleanup = "empty_arrinstance_row_cleanup_v1";
        if (!IsManualMigrationApplied(db, emptyArrInstanceCleanup))
        {
            DeleteRowsWithEmptyArrInstance(db, "moviesfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "episodefilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "seriesfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "albumfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "artistfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "trackfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "bookfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "authorfilesmodel");
            DeleteRowsWithEmptyArrInstance(db, "moviequeuemodel");
            DeleteRowsWithEmptyArrInstance(db, "episodequeuemodel");
            DeleteRowsWithEmptyArrInstance(db, "albumqueuemodel");
            DeleteRowsWithEmptyArrInstance(db, "bookqueuemodel");
            DeleteRowsWithEmptyArrInstance(db, "filesqueued");
            MarkManualMigrationApplied(db, emptyArrInstanceCleanup);
        }

        // QueueDepth was sampled from queue tables that were never populated; clear the false zeros once.
        const string resetArrQueueDepth = "arr_activity_queue_depth_reset_v1";
        if (!IsManualMigrationApplied(db, resetArrQueueDepth))
        {
            db.Database.ExecuteSqlRaw("UPDATE torrentarr_arr_samples SET QueueDepth = NULL");
            MarkManualMigrationApplied(db, resetArrQueueDepth);
        }

        CreateIndexIfMissing(db, "idx_arrinstance_movies", "moviesfilesmodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_episodes", "episodefilesmodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_series", "seriesfilesmodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_albums", "albumfilesmodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_artists", "artistfilesmodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_tracks", "trackfilesmodel", "arrinstance");
        // Metadata rechecks and paged album details need the selected album tracks, not the entire Arr inventory.
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS idx_arrinstance_album_tracks ON trackfilesmodel (arrinstance, albumid)");
        CreateIndexIfMissing(db, "idx_arrinstance_books", "bookfilesmodel", "arrinstance");
        AddColumnIfMissing(db, "authorfilesmodel", "ProfileRecoveryBinding", "TEXT");
        CreateIndexIfMissing(db, "idx_arrinstance_authors", "authorfilesmodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_moviequeue", "moviequeuemodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_episodequeue", "episodequeuemodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_albumqueue", "albumqueuemodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_bookqueue", "bookqueuemodel", "arrinstance");
        CreateIndexIfMissing(db, "idx_arrinstance_filesqueued", "filesqueued", "arrinstance");
    }

    internal static void ApplyIssueAlertTriggers(TorrentarrDbContext db)
    {
        CreateTableIfMissing(db, "torrentarr_issue_alert_events", """
            CREATE TABLE IF NOT EXISTS torrentarr_issue_alert_events (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, IssueId INTEGER NOT NULL, OpeningId INTEGER, OpenedAt TEXT NOT NULL,
                ObservedAt TEXT NOT NULL, State TEXT NOT NULL, Code TEXT NOT NULL,
                Severity TEXT NOT NULL, Instance TEXT NOT NULL
            );
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_torrentarr_issue_alert_events_IssueId_OpenedAt_State
            ON torrentarr_issue_alert_events (IssueId, OpenedAt, State);
            """);
        // Replace older trigger definitions atomically when incident classification changes.
        using var transaction = db.Database.BeginTransaction();
        db.Database.ExecuteSqlRaw("""
            DROP TRIGGER IF EXISTS torrentarr_issue_alert_insert;
            DROP TRIGGER IF EXISTS torrentarr_issue_alert_reopen;
            DROP TRIGGER IF EXISTS torrentarr_issue_alert_resolve;
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER IF NOT EXISTS torrentarr_issue_alert_insert
            AFTER INSERT ON torrentarr_operational_issues
            WHEN NEW.Code IN ('worker.lifecycle', 'automation.protection', 'automation.tracker-accounting', 'automation.client-network',
                'automation.tracker-peer-limit', 'automation.tracker-registration', 'import.scan', 'import.ownership', 'import.history', 'import.preflight', 'import.confirmation')
                AND COALESCE(NEW.Resolution, '') NOT LIKE 'Consolidated%'
            BEGIN
                INSERT INTO torrentarr_issue_alert_events (IssueId, OpenedAt, ObservedAt, State, Code, Severity, Instance)
                VALUES (NEW.Id, NEW.FirstObserved, NEW.FirstObserved, 'opened', NEW.Code, NEW.Severity,
                    COALESCE(NULLIF(NEW.ArrInstance, ''), NEW.ClientInstance));
                INSERT INTO torrentarr_issue_alert_events (IssueId, OpeningId, OpenedAt, ObservedAt, State, Code, Severity, Instance)
                SELECT NEW.Id, last_insert_rowid(), NEW.FirstObserved, NEW.ResolvedAt, 'resolved', NEW.Code, NEW.Severity,
                    COALESCE(NULLIF(NEW.ArrInstance, ''), NEW.ClientInstance) WHERE NEW.ResolvedAt IS NOT NULL;
            END;
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER IF NOT EXISTS torrentarr_issue_alert_reopen
            AFTER UPDATE ON torrentarr_operational_issues
            WHEN OLD.ResolvedAt IS NOT NULL AND NEW.ResolvedAt IS NULL
                AND NEW.Code IN ('worker.lifecycle', 'automation.protection', 'automation.tracker-accounting', 'automation.client-network',
                    'automation.tracker-peer-limit', 'automation.tracker-registration', 'import.scan', 'import.ownership', 'import.history', 'import.preflight', 'import.confirmation')
            BEGIN
                INSERT OR IGNORE INTO torrentarr_issue_alert_events (IssueId, OpenedAt, ObservedAt, State, Code, Severity, Instance)
                VALUES (NEW.Id, NEW.FirstObserved, NEW.FirstObserved, 'opened', NEW.Code, NEW.Severity,
                    COALESCE(NULLIF(NEW.ArrInstance, ''), NEW.ClientInstance));
            END;
            """);
        db.Database.ExecuteSqlRaw("""
            CREATE TRIGGER IF NOT EXISTS torrentarr_issue_alert_resolve
            AFTER UPDATE ON torrentarr_operational_issues
            WHEN OLD.ResolvedAt IS NULL AND NEW.ResolvedAt IS NOT NULL
                AND COALESCE(NEW.Resolution, '') NOT LIKE 'Consolidated%'
                AND EXISTS (SELECT 1 FROM torrentarr_issue_alert_events
                    WHERE IssueId = NEW.Id AND OpenedAt = NEW.FirstObserved AND State = 'opened')
            BEGIN
                INSERT OR IGNORE INTO torrentarr_issue_alert_events (IssueId, OpeningId, OpenedAt, ObservedAt, State, Code, Severity, Instance)
                SELECT NEW.Id, Id, NEW.FirstObserved, NEW.ResolvedAt, 'resolved', NEW.Code, NEW.Severity,
                    COALESCE(NULLIF(NEW.ArrInstance, ''), NEW.ClientInstance) FROM torrentarr_issue_alert_events
                    WHERE IssueId = NEW.Id AND OpenedAt = NEW.FirstObserved AND State = 'opened';
            END;
            """);
        transaction.Commit();
    }

    private static void MigrateTransferSamples(TorrentarrDbContext db)
    {
        using var transaction = db.Database.BeginTransaction();
        const string createTable = """
            CREATE TABLE IF NOT EXISTS torrentarr_transfer_samples (
                ClientInstance TEXT NOT NULL, EndpointBinding TEXT NOT NULL DEFAULT '', Minute INTEGER NOT NULL,
                DownloadRate INTEGER NOT NULL, UploadRate INTEGER NOT NULL, PRIMARY KEY (ClientInstance, EndpointBinding, Minute)
            );
            """;
        db.Database.ExecuteSqlRaw(createTable);
        var hasBindingKey = db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_transfer_samples') WHERE name = 'EndpointBinding' AND pk > 0").Single() > 0;
        if (!hasBindingKey)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_transfer_samples RENAME TO torrentarr_transfer_samples_legacy");
            db.Database.ExecuteSqlRaw(createTable);
            // Preserve row ids for any pending rename recovery; old endpoint identity is unknown.
            db.Database.ExecuteSqlRaw("""
                INSERT INTO torrentarr_transfer_samples (rowid, ClientInstance, EndpointBinding, Minute, DownloadRate, UploadRate)
                    SELECT rowid, ClientInstance, '', Minute, DownloadRate, UploadRate FROM torrentarr_transfer_samples_legacy;
                DROP TABLE torrentarr_transfer_samples_legacy;
                """);
        }
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_transfer_samples_Minute ON torrentarr_transfer_samples (Minute)");
        transaction.Commit();
    }

    private static void MigrateArrActivitySamples(TorrentarrDbContext db)
    {
        using var transaction = db.Database.BeginTransaction();
        const string createTable = """
            CREATE TABLE IF NOT EXISTS torrentarr_arr_samples (
                Instance TEXT NOT NULL, Server TEXT NOT NULL DEFAULT '', Type TEXT NOT NULL, Minute INTEGER NOT NULL,
                QueueDepth INTEGER, CompletionObserved INTEGER NOT NULL, PRIMARY KEY (Instance, Server, Type, Minute)
            );
            """;
        db.Database.ExecuteSqlRaw(createTable);
        var hasServerKey = db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_arr_samples') WHERE name = 'Server' AND pk > 0").Single() > 0;
        if (!hasServerKey)
        {
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_arr_samples RENAME TO torrentarr_arr_samples_legacy");
            db.Database.ExecuteSqlRaw(createTable);
            db.Database.ExecuteSqlRaw("""
                INSERT INTO torrentarr_arr_samples (rowid, Instance, Server, Type, Minute, QueueDepth, CompletionObserved)
                    SELECT rowid, Instance, '', Type, Minute, QueueDepth, CompletionObserved FROM torrentarr_arr_samples_legacy;
                DROP TABLE torrentarr_arr_samples_legacy;
                """);
        }
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_samples_Minute ON torrentarr_arr_samples (Minute)");
        transaction.Commit();
    }

    private static void MigrateArrActivityOperations(TorrentarrDbContext db)
    {
        using var transaction = db.Database.BeginTransaction();
        const string createTable = """
            CREATE TABLE IF NOT EXISTS torrentarr_arr_operations (Instance TEXT NOT NULL, CommandId INTEGER NOT NULL, Type TEXT NOT NULL, Kind TEXT NOT NULL, Server TEXT NOT NULL, ClientInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, SubmittedAt INTEGER NOT NULL, ConfirmedAt INTEGER, Outcome TEXT NOT NULL DEFAULT 'pending', EvidenceId TEXT, EvidenceIds TEXT, SubmissionId TEXT NOT NULL DEFAULT '', CommandName TEXT, NativeQueuedAt INTEGER, ReusedCommandId INTEGER NOT NULL DEFAULT 0, IdentityConflict INTEGER NOT NULL DEFAULT 0, TorrentAddedOn INTEGER, ClientEndpointBinding TEXT, PRIMARY KEY (Instance, Server, Type, CommandId, SubmissionId));
            """;
        db.Database.ExecuteSqlRaw(createTable);
        var hasSubmissionKey = db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_arr_operations') WHERE name = 'SubmissionId' AND pk > 0").Single() > 0;
        if (!hasSubmissionKey)
        {
            db.Database.ExecuteSqlRaw("""
                ALTER TABLE torrentarr_arr_operations RENAME TO torrentarr_arr_operations_legacy;
                """);
            db.Database.ExecuteSqlRaw(createTable);
            db.Database.ExecuteSqlRaw("""
                INSERT INTO torrentarr_arr_operations (rowid, Instance, CommandId, Type, Kind, Server, ClientInstance, DownloadId, SubmittedAt, ConfirmedAt, Outcome, EvidenceId, SubmissionId)
                    SELECT rowid, Instance, CommandId, Type, Kind, Server, ClientInstance, DownloadId, SubmittedAt, ConfirmedAt, Outcome, EvidenceId, 'legacy:' || rowid
                    FROM torrentarr_arr_operations_legacy;
                DROP TABLE torrentarr_arr_operations_legacy;
                """);
        }
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_arr_operations') WHERE name = 'EvidenceIds'").Single() == 0)
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_arr_operations ADD COLUMN EvidenceIds TEXT");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_Instance_Server_Type_EvidenceId ON torrentarr_arr_operations (Instance, Server, Type, EvidenceId)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_Server_Type_EvidenceId ON torrentarr_arr_operations (Server, Type, EvidenceId)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_SubmittedAt ON torrentarr_arr_operations (SubmittedAt)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_ConfirmedAt ON torrentarr_arr_operations (ConfirmedAt)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_Instance_DownloadId ON torrentarr_arr_operations (Instance, DownloadId)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_Instance_Outcome ON torrentarr_arr_operations (Instance, Outcome)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_torrentarr_arr_operations_Server_Type_CommandId ON torrentarr_arr_operations (Server, Type, CommandId)");
        transaction.Commit();
    }

    private static void EnsureReplacementRetryIdentity(TorrentarrDbContext db)
    {
        using var transaction = db.Database.BeginTransaction();
        var columns = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('torrentarr_sonarr_search_retries')")
            .AsEnumerable().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!columns.Contains("ActionId"))
        {
            if (columns.Count > 0)
                db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries RENAME TO torrentarr_sonarr_search_retries_legacy");

            db.Database.ExecuteSqlRaw("""
                CREATE TABLE torrentarr_sonarr_search_retries (
                    ArrInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, ActionId TEXT NOT NULL DEFAULT '',
                    CandidatesJson TEXT NOT NULL DEFAULT '[]', BlocklistPending INTEGER NOT NULL DEFAULT 0,
                    ConsecutiveFailures INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (ArrInstance, DownloadId, ActionId)
                )
                """);

            if (columns.Count > 0)
            {
                if (!columns.Contains("BlocklistPending"))
                    db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries_legacy ADD COLUMN BlocklistPending INTEGER NOT NULL DEFAULT 0");
                if (!columns.Contains("ConsecutiveFailures"))
                    db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries_legacy ADD COLUMN ConsecutiveFailures INTEGER NOT NULL DEFAULT 0");
                db.Database.ExecuteSqlRaw("""
                    INSERT INTO torrentarr_sonarr_search_retries (ArrInstance, DownloadId, CandidatesJson, BlocklistPending, ConsecutiveFailures)
                    SELECT ArrInstance, DownloadId, CandidatesJson, BlocklistPending, ConsecutiveFailures
                    FROM torrentarr_sonarr_search_retries_legacy
                    """);
                db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_sonarr_search_retries_legacy");
            }
        }
        var addScope = !columns.Contains("Server") || !columns.Contains("OwnerCategory");
        if (!columns.Contains("Server"))
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries ADD COLUMN Server TEXT");
        if (!columns.Contains("OwnerCategory"))
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries ADD COLUMN OwnerCategory TEXT");
        if (!columns.Contains("RetryAfterUnixSeconds"))
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_sonarr_search_retries ADD COLUMN RetryAfterUnixSeconds INTEGER");
        if (addScope) RecoverReplacementRetryScope(db);
        transaction.Commit();
    }

    private static void MigrateNativeInventoryProjection(TorrentarrDbContext db)
    {
        const string marker = "monitor:native-inventory-projection:v2";
        if (MaintenancePersistence.ReadRaw(db, marker) != null) return;
        using var transaction = db.Database.CurrentTransaction == null ? db.Database.BeginTransaction() : null;
        if (db.Database.ExecuteSqlInterpolated($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({marker}, 'true')") == 1)
            db.Database.ExecuteSqlRaw("""
                DELETE FROM torrentarr_inventory_cache AS row
                WHERE NOT EXISTS (
                    SELECT 1 FROM torrentarr_inventory_cache AS header
                    WHERE header.Client=row.Client AND header.Generation=row.Generation AND header.Hash=''
                    AND CASE WHEN json_valid(CAST(header.Data AS TEXT))
                        THEN json_extract(CAST(header.Data AS TEXT),'$.ProjectionVersion')=2 ELSE 0 END)
                """);
        transaction?.Commit();
    }

    private sealed class LegacyUpload
    {
        public string Client { get; set; } = "";
        public string Hash { get; set; } = "";
        public long Uploaded { get; set; }
    }

    private static void MigrateRetirementUploadEvidence(TorrentarrDbContext db)
    {
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_retirement_upload') WHERE name='Uploaded'").Single() == 0)
            return;
        using var transaction = db.Database.CurrentTransaction == null ? db.Database.BeginTransaction() : null;
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_retirement_upload') WHERE name='Uploaded'").Single() == 0) return;
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info('torrentarr_retirement_upload') WHERE name='UploadFingerprint'").Single() == 0)
            db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_retirement_upload ADD COLUMN UploadFingerprint TEXT NOT NULL DEFAULT ''");
        foreach (var row in db.Database.SqlQueryRaw<LegacyUpload>("SELECT Client, Hash, Uploaded FROM torrentarr_retirement_upload").ToArray())
        {
            var fingerprint = RetirementGuard.UploadEvidence(row.Uploaded);
            db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_retirement_upload SET UploadFingerprint={fingerprint} WHERE Client={row.Client} AND Hash={row.Hash}");
        }
        db.Database.ExecuteSqlRaw("ALTER TABLE torrentarr_retirement_upload DROP COLUMN Uploaded");
        transaction?.Commit();
    }

    // Previous releases persisted policy-specific local time and ratio counters.
    // Keep only protective historical activity facts and native-limit receipts.
    private static void MigrateNativeSeedingCounters(TorrentarrDbContext db)
    {
        var rows = db.MaintenanceState.AsNoTracking().Where(row => (row.Key.Contains("|protection:")
            || row.Key.EndsWith("|protection-progress") || row.Key.Contains("|native-limits"))
            && (row.Data.Contains("\"SeedSeconds\"") || row.Data.Contains("\"ClientSeedSeconds\"") || row.Data.Contains("\"ClientRatio\"") || row.Data.Contains("\"HealthySeeding\"")))
            .Select(row => new { row.Key, row.Data }).ToArray();
        foreach (var row in rows)
        {
            JObject state;
            try { state = JObject.Parse(row.Data); }
            catch (Newtonsoft.Json.JsonException) { continue; } // Unreadable protection remains a hold.
            var changed = false;
            var seeded = state["EverSeeded"]?.Type == JTokenType.Boolean && state["EverSeeded"]!.Value<bool>();
            var active = state["EverSeededOrTransferred"]?.Type == JTokenType.Boolean && state["EverSeededOrTransferred"]!.Value<bool>();
            var invalid = state["InvalidHistoricalEvidence"]?.Type == JTokenType.Boolean && state["InvalidHistoricalEvidence"]!.Value<bool>();
            foreach (var field in new[] { "SeedSeconds", "ClientSeedSeconds", "ClientRatio" })
            {
                if (state.Property(field) is not { } property) continue;
                changed = true;
                var positive = false;
                if (property.Value.Type is JTokenType.Integer or JTokenType.Float
                    && double.TryParse(property.Value.ToString(Newtonsoft.Json.Formatting.None), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= 0)
                    positive = value > 0;
                else invalid = true;
                active |= positive;
                seeded |= positive && field != "ClientRatio";
                property.Remove();
            }
            var removedUnusedFlag = state.Remove("HealthySeeding");
            if (!changed && !removedUnusedFlag) continue;
            if (changed)
            {
                state["EverSeeded"] = seeded;
                state["EverSeededOrTransferred"] = active || seeded;
                state["InvalidHistoricalEvidence"] = invalid;
                if (row.Key.Contains("|protection:", StringComparison.Ordinal)) state["EligibleSince"] = JValue.CreateNull();
            }
            var updated = state.ToString(Newtonsoft.Json.Formatting.None);
            db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={updated} WHERE Key={row.Key} AND Data={row.Data}");
        }
    }

    private static void MigrateCompletedQueueReceiptKeys(TorrentarrDbContext db)
    {
        var rows = db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE length(Key) - length(replace(Key, '|', '')) = 2
                AND (Key LIKE '%|failed-parking' OR Key LIKE '%|stalled-queue' OR Key LIKE '%|stalled-queue:%')
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END = 'done'
            """).AsNoTracking().ToList();
        foreach (var row in rows)
        {
            if (ArrImportService.CompletedQueueReceiptKey(row.Key, row.Data) is { } target)
                db.Database.ExecuteSqlInterpolated($"UPDATE OR IGNORE torrentarr_maintenance_state SET Key={target} WHERE Key={row.Key} AND Data={row.Data}");
        }
    }

    private static void RecoverReplacementRetryScope(TorrentarrDbContext db)
    {
        var retries = db.SonarrSearchRetries.AsNoTracking()
            .Where(row => row.ActionId != "" && !row.BlocklistPending && row.Server == null && row.OwnerCategory == null)
            .ToList();
        if (retries.Count == 0) return;

        var receipts = db.MaintenanceState.FromSqlRaw("""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE (substr(Key, -15) = '|failed-parking' OR substr(Key, -14) = '|stalled-queue')
            AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END = 'done'
            AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Replace') END = 1
            AND CASE WHEN json_valid(Data) THEN json_type(Data, '$.QueueEvidence') END = 'object'
            """).AsNoTracking().ToList()
            .Select(row => (Parts: row.Key.Split('|'), Receipt: JObject.Parse(row.Data)))
            .Where(row => (row.Parts.Length == 3 || row.Parts.Length == 4
                && row.Receipt["NativeEndpointBinding"]?.Type == JTokenType.String
                && row.Receipt["NativeEndpointBinding"]!.Value<string>() is { Length: 64 } binding
                && binding.All(char.IsAsciiHexDigit) && row.Parts[2] == "endpoint:" + binding)
                && row.Receipt["ActionId"]?.Type == JTokenType.String)
            .ToLookup(row => (row.Parts[1].ToUpperInvariant(), row.Receipt["ActionId"]!.Value<string>()!));

        foreach (var retry in retries)
        {
            var matches = receipts[(retry.DownloadId.ToUpperInvariant(), retry.ActionId)].ToArray();
            if (matches.Length != 1) continue;
            var (parts, receipt) = matches[0];
            var server = ReadString(receipt, "Server");
            if (server is not { Length: 64 } || !server.All(Uri.IsHexDigit)) continue;
            string category;
            if (parts[^1] == "stalled-queue")
            {
                if (!string.Equals(ReadString(receipt, "Arr"), retry.ArrInstance, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(ReadString(receipt, "Hash"), retry.DownloadId, StringComparison.OrdinalIgnoreCase))
                    continue;
                category = CategoryPathHelper.NormalizeCategory(ReadString(receipt, "Category"));
            }
            else
            {
                // Parking receipts saved an uppercase owner category and the original source path.
                var source = CategoryPathHelper.NormalizeCategory(ReadString(receipt, "Source"));
                var owner = ReadString(receipt, "OwnerCategory");
                category = CategoryPathHelper.CategoryParents(source).Append(source)
                    .FirstOrDefault(candidate => candidate.ToUpperInvariant() == owner) ?? "";
            }
            if (category.Length == 0) continue;
            db.Database.ExecuteSqlInterpolated($"""
                UPDATE torrentarr_sonarr_search_retries SET Server={server}, OwnerCategory={category}
                WHERE ArrInstance={retry.ArrInstance} AND DownloadId={retry.DownloadId} AND ActionId={retry.ActionId}
                """);
        }

        static string? ReadString(JObject receipt, string field) =>
            receipt[field]?.Type == JTokenType.String ? receipt[field]!.Value<string>() : null;
    }

    internal static void CreateTableIfMissing(TorrentarrDbContext db, string tableName, string createSql)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name=@name;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@name";
            p.Value = tableName;
            cmd.Parameters.Add(p);
            var exists = cmd.ExecuteScalar() != null;
            if (!exists)
            {
                using var create = conn.CreateCommand();
                create.CommandText = createSql;
                create.ExecuteNonQuery();
            }
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    internal static void AddColumnIfMissing(TorrentarrDbContext db, string table, string column, string columnDef)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var reader = cmd.ExecuteReader();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
                columns.Add(reader.GetString(1));
            reader.Close();

            if (!columns.Contains(column))
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {columnDef};";
                alter.ExecuteNonQuery();
            }
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    internal static void DeleteRowsWithEmptyArrInstance(TorrentarrDbContext db, string table)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table} WHERE arrinstance IS NULL OR TRIM(arrinstance)='';";
            cmd.ExecuteNonQuery();
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    internal static bool IsManualMigrationApplied(TorrentarrDbContext db, string name)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM torrentarr_manual_migrations WHERE name = @name LIMIT 1;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@name";
            p.Value = name;
            cmd.Parameters.Add(p);
            return cmd.ExecuteScalar() != null;
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    internal static void MarkManualMigrationApplied(TorrentarrDbContext db, string name)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO torrentarr_manual_migrations (name) VALUES (@name);";
            var p = cmd.CreateParameter();
            p.ParameterName = "@name";
            p.Value = name;
            cmd.Parameters.Add(p);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }

    internal static void CreateIndexIfMissing(TorrentarrDbContext db, string indexName, string table, string column)
    {
        var conn = db.Database.GetDbConnection();
        var wasOpen = conn.State == System.Data.ConnectionState.Open;
        if (!wasOpen) conn.Open();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name=@name;";
            var p = cmd.CreateParameter();
            p.ParameterName = "@name";
            p.Value = indexName;
            cmd.Parameters.Add(p);
            var exists = cmd.ExecuteScalar() != null;
            if (!exists)
            {
                using var create = conn.CreateCommand();
                create.CommandText = $"CREATE INDEX {indexName} ON {table}({column});";
                create.ExecuteNonQuery();
            }
        }
        finally
        {
            if (!wasOpen) conn.Close();
        }
    }
}
