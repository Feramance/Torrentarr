using System.Text.Json;
using Microsoft.Data.Sqlite;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>One Readarr synchronization's verified book/catalogue and compact file evidence.</summary>
internal sealed class ReadarrCatalogStage : IDisposable
{
    private readonly SqliteConnection _connection = CatalogStageConnection.Open("""
        CREATE TEMP TABLE Books (Sequence INTEGER PRIMARY KEY, NativeId INTEGER NOT NULL UNIQUE,
            ForeignId TEXT NOT NULL UNIQUE, AuthorId INTEGER NOT NULL, Data TEXT NOT NULL);
        CREATE INDEX temp.BooksAuthor ON Books(AuthorId);
        CREATE TEMP TABLE Existing (Sequence INTEGER PRIMARY KEY, EntryId INTEGER NOT NULL UNIQUE,
            ForeignId TEXT NOT NULL UNIQUE, Data TEXT NOT NULL);
        CREATE TEMP TABLE FileOwners (Id INTEGER PRIMARY KEY, AuthorId INTEGER NOT NULL);
        CREATE TEMP TABLE FileEvidence (AuthorId INTEGER NOT NULL, BookId INTEGER NOT NULL, Count INTEGER NOT NULL,
            FirstId INTEGER NOT NULL, Score INTEGER, Names TEXT, AnyCutoff INTEGER NOT NULL, AllClear INTEGER NOT NULL,
            PRIMARY KEY(AuthorId, BookId));
        """);
    internal int Count { get; private set; }
    internal int ExistingCount { get; private set; }
    internal readonly record struct FileSummary(int Count, int FirstId, int? Score, List<string>? Names, bool AnyCutoff, bool AllClear);

    internal async Task LoadBooksAsync(ReadarrClient client, IReadOnlySet<int> authors, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Books(NativeId,ForeignId,AuthorId,Data) VALUES($id,$foreign,$author,$data)";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var foreign = command.Parameters.Add("$foreign", SqliteType.Text);
        var author = command.Parameters.Add("$author", SqliteType.Integer);
        var data = command.Parameters.Add("$data", SqliteType.Text);
        command.Prepare(); var count = 0;
        void Add(ReadarrBook book)
        {
            ct.ThrowIfCancellationRequested();
            if (book.Id <= 0 || string.IsNullOrWhiteSpace(book.ForeignBookId) || !authors.Contains(book.AuthorId))
                throw new IOException("Arr books reference an unverified identity or parent; preserving stored catalog.");
            id.Value = book.Id; foreign.Value = book.ForeignBookId; author.Value = book.AuthorId; data.Value = JsonSerializer.Serialize(book);
            command.ExecuteNonQuery(); count = checked(count + 1);
        }
        void Reset()
        {
            using var clear = _connection.CreateCommand(); clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM Books"; clear.ExecuteNonQuery(); count = 0;
        }
        await client.VisitBookCatalogAsync(Add, Reset, ct);
        ct.ThrowIfCancellationRequested(); transaction.Commit(); Count = count;
    }

    internal int[] AuthorIds(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT AuthorId FROM Books GROUP BY AuthorId ORDER BY min(Sequence)";
        var authors = new List<int>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) { ct.ThrowIfCancellationRequested(); authors.Add(rows.GetInt32(0)); }
        return authors.ToArray();
    }

    internal async Task<IReadOnlySet<int>> LoadAuthorFilesAsync(ReadarrClient client, int authorId, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        // Metadata fallback can restart the streaming pass without discarding earlier authors.
        transaction.Save("author_input");
        using var parent = _connection.CreateCommand(); parent.Transaction = transaction;
        parent.CommandText = "SELECT AuthorId FROM Books WHERE NativeId=$book";
        var parentBook = parent.Parameters.Add("$book", SqliteType.Integer); parent.Prepare();
        using var owner = _connection.CreateCommand(); owner.Transaction = transaction;
        owner.CommandText = "INSERT OR IGNORE INTO FileOwners(Id,AuthorId) VALUES($id,$author)";
        var ownerId = owner.Parameters.Add("$id", SqliteType.Integer); owner.Parameters.AddWithValue("$author", authorId); owner.Prepare();
        using var readOwner = _connection.CreateCommand(); readOwner.Transaction = transaction;
        readOwner.CommandText = "SELECT AuthorId FROM FileOwners WHERE Id=$id";
        var readId = readOwner.Parameters.Add("$id", SqliteType.Integer); readOwner.Prepare();
        using var evidence = _connection.CreateCommand(); evidence.Transaction = transaction;
        evidence.CommandText = """
            INSERT INTO FileEvidence(AuthorId,BookId,Count,FirstId,Score,Names,AnyCutoff,AllClear)
            VALUES($author,$book,1,$first,$score,$names,$cutoff,$clear)
            ON CONFLICT(AuthorId,BookId) DO UPDATE SET Count=Count+1,
                AnyCutoff=max(AnyCutoff,excluded.AnyCutoff), AllClear=min(AllClear,excluded.AllClear)
            """;
        evidence.Parameters.AddWithValue("$author", authorId);
        var book = evidence.Parameters.Add("$book", SqliteType.Integer);
        var first = evidence.Parameters.Add("$first", SqliteType.Integer);
        var score = evidence.Parameters.Add("$score", SqliteType.Integer);
        var names = evidence.Parameters.Add("$names", SqliteType.Text);
        var cutoff = evidence.Parameters.Add("$cutoff", SqliteType.Integer);
        var clear = evidence.Parameters.Add("$clear", SqliteType.Integer); evidence.Prepare();
        var invalidAuthors = new HashSet<int>();
        var typedIds = new HashSet<int>();
        void Add(ReadarrBookFile file)
        {
            ct.ThrowIfCancellationRequested();
            parentBook.Value = file.BookId;
            if (file.Id <= 0 || !typedIds.Add(file.Id) || file.BookId <= 0 || file.AuthorId != authorId
                || parent.ExecuteScalar() is long knownAuthor && knownAuthor != authorId)
                throw new IOException("Readarr returned book files without verified author and book identities.");
            ownerId.Value = file.Id;
            if (owner.ExecuteNonQuery() == 0)
            {
                readId.Value = file.Id;
                var previous = Convert.ToInt32(readOwner.ExecuteScalar());
                invalidAuthors.Add(previous); invalidAuthors.Add(authorId);
            }
            book.Value = file.BookId; first.Value = file.Id; score.Value = (object?)file.CustomFormatScore ?? DBNull.Value;
            var formats = ArrSyncService.GetCustomFormatNames([file.CustomFormats]);
            names.Value = formats == null ? DBNull.Value : JsonSerializer.Serialize(formats);
            cutoff.Value = file.QualityCutoffNotMet == true; clear.Value = file.QualityCutoffNotMet == false;
            evidence.ExecuteNonQuery();
        }
        void Reset() { transaction.Rollback("author_input"); invalidAuthors.Clear(); typedIds.Clear(); }
        await client.VisitBookFilesAsync(authorId, Add, Reset, ct);
        ct.ThrowIfCancellationRequested(); transaction.Release("author_input"); transaction.Commit();
        return invalidAuthors;
    }

    internal async Task SnapshotExistingAsync(IAsyncEnumerable<BookFilesModel> existing,
        IReadOnlyDictionary<int, BookFilesModel> tracked, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Existing(EntryId,ForeignId,Data) VALUES($key,$foreign,$data)";
        var key = command.Parameters.Add("$key", SqliteType.Integer);
        var foreign = command.Parameters.Add("$foreign", SqliteType.Text);
        var data = command.Parameters.Add("$data", SqliteType.Text);
        command.Prepare(); var count = 0;
        await foreach (var snapshot in existing.WithCancellation(ct))
        {
            var book = tracked.GetValueOrDefault(snapshot.EntryId) ?? snapshot;
            key.Value = book.EntryId; foreign.Value = book.ForeignBookId; data.Value = JsonSerializer.Serialize(book);
            command.ExecuteNonQuery(); count = checked(count + 1);
        }
        ct.ThrowIfCancellationRequested(); transaction.Commit(); ExistingCount = count;
    }

    internal IEnumerable<(ReadarrBook Book, FileSummary Files, BookFilesModel? Existing)> Incoming(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT Books.Data, Existing.Data, FileEvidence.Count, FileEvidence.FirstId, FileEvidence.Score,
                FileEvidence.Names, FileEvidence.AnyCutoff, FileEvidence.AllClear FROM Books
            LEFT JOIN Existing ON Existing.ForeignId=Books.ForeignId
            LEFT JOIN FileEvidence ON FileEvidence.AuthorId=Books.AuthorId AND FileEvidence.BookId=Books.NativeId
            ORDER BY Books.Sequence
            """;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            var files = rows.IsDBNull(2) ? default : new FileSummary(rows.GetInt32(2), rows.GetInt32(3),
                rows.IsDBNull(4) ? null : rows.GetInt32(4), rows.IsDBNull(5) ? null : Read<List<string>>(rows, 5), rows.GetBoolean(6), rows.GetBoolean(7));
            yield return (Read<ReadarrBook>(rows, 0), files, rows.IsDBNull(1) ? null : Read<BookFilesModel>(rows, 1));
        }
    }

    internal IEnumerable<int> ExistingEntryIds(CancellationToken ct)
    {
        using var command = _connection.CreateCommand(); command.CommandText = "SELECT EntryId FROM Existing ORDER BY Sequence";
        using var rows = command.ExecuteReader();
        while (rows.Read()) { ct.ThrowIfCancellationRequested(); yield return rows.GetInt32(0); }
    }

    internal IEnumerable<BookFilesModel> Removed(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT Data FROM Existing WHERE NOT EXISTS (SELECT 1 FROM Books WHERE Books.ForeignId=Existing.ForeignId) ORDER BY Sequence";
        using var rows = command.ExecuteReader();
        while (rows.Read()) { ct.ThrowIfCancellationRequested(); yield return Read<BookFilesModel>(rows, 0); }
    }

    private static T Read<T>(SqliteDataReader row, int ordinal) where T : class =>
        JsonSerializer.Deserialize<T>(row.GetString(ordinal)) ?? throw new IOException("Invalid staged catalogue record.");

    public void Dispose() => _connection.Dispose();
}
