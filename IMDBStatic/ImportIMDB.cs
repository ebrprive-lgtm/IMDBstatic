using System.Data;
using System.Text;
using Microsoft.Data.Sqlite;

namespace IMDBStatic
{
    // Existing importer
    public sealed class TsvToSqliteImporter
    {
        public record ImportOptions(
            bool FirstRowHasHeader = true,
            char Separator = '\t',
            bool InferTypes = false,
            int BatchSize = 10_000,
            bool CreateIndices = false,
            bool VacuumOnFinish = false,
            Encoding? FileEncoding = null
        );

        public async Task<long> ImportAsync(string tsvPath, string sqliteDbPath, string tableName, ImportOptions? options = null, CancellationToken ct = default)
        {
            options ??= new();
            var encoding = options.FileEncoding ?? Encoding.UTF8;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(sqliteDbPath))!);
            var connectionString = new SqliteConnectionStringBuilder { DataSource = sqliteDbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
            await using var conn = new SqliteConnection(connectionString);
            await conn.OpenAsync(ct);
            await ExecuteNonQueryAsync(conn, "PRAGMA journal_mode = WAL;", ct);
            await ExecuteNonQueryAsync(conn, "PRAGMA synchronous = NORMAL;", ct);
            await ExecuteNonQueryAsync(conn, "PRAGMA temp_store = MEMORY;", ct);
            await ExecuteNonQueryAsync(conn, "PRAGMA mmap_size = 134217728;", ct);
            await using var stream = OpenPossiblyCompressed(tsvPath);
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 20);
            string? headerLine = null;
            string[] columns;
            if (options.FirstRowHasHeader && !reader.EndOfStream)
            {
                headerLine = await reader.ReadLineAsync(ct) ?? throw new InvalidDataException("Empty TSV file");
                columns = SplitLine(headerLine, options.Separator).Select(NormalizeIdentifier).ToArray();
            }
            else
            {
                headerLine = await reader.ReadLineAsync(ct) ?? throw new InvalidDataException("Empty TSV file");
                var firstCols = SplitLine(headerLine, options.Separator).ToArray();
                columns = Enumerable.Range(0, firstCols.Length).Select(i => $"c{i + 1}").ToArray();
                _pendingFirstDataLine = firstCols;
            }
            await CreateTableIfNotExists(conn, tableName, columns, ct);
            var insertSql = $"INSERT INTO \"{tableName}\" (" + string.Join(",", columns.Select(c => $"\"{c}\"")) + ") VALUES (" + string.Join(",", columns.Select((_, i) => $"@p{i}")) + ")";
            await using var insertCmd = conn.CreateCommand();
            insertCmd.CommandText = insertSql;
            for (int i = 0; i < columns.Length; i++) insertCmd.Parameters.Add(new SqliteParameter($"@p{i}", DbType.String));
            long rowCount = 0; var batchSize = Math.Max(1, options.BatchSize); var tx = conn.BeginTransaction();
            try
            {
                insertCmd.Transaction = tx;
                if (_pendingFirstDataLine is not null) { await InsertRow(insertCmd, _pendingFirstDataLine, columns.Length, ct); rowCount++; }
                while (!reader.EndOfStream)
                {
                    ct.ThrowIfCancellationRequested();
                    var line = await reader.ReadLineAsync(ct); if (line == null) break; if (line.Length == 0) continue;
                    var parts = SplitLine(line, options.Separator).ToArray();
                    await InsertRow(insertCmd, parts, columns.Length, ct); rowCount++;
                    if (rowCount % batchSize == 0) { await tx.CommitAsync(ct); await tx.DisposeAsync(); tx = conn.BeginTransaction(); insertCmd.Transaction = tx; }
                }
                await tx.CommitAsync(ct);
            }
            finally { await tx.DisposeAsync(); }
            if (options.CreateIndices) foreach (var col in columns) await ExecuteNonQueryAsync(conn, $"CREATE INDEX IF NOT EXISTS \"IX_{tableName}_{col}\" ON \"{tableName}\"(\"{col}\");", ct);
            if (options.VacuumOnFinish) await ExecuteNonQueryAsync(conn, "VACUUM;", ct);
            return rowCount;
        }
        private string[]? _pendingFirstDataLine;
        private static async Task ExecuteNonQueryAsync(SqliteConnection conn, string sql, CancellationToken ct) { await using var cmd = conn.CreateCommand(); cmd.CommandText = sql; await cmd.ExecuteNonQueryAsync(ct); }
        private static Task InsertRow(SqliteCommand cmd, IReadOnlyList<string> parts, int colCount, CancellationToken ct) { for (int i = 0; i < colCount; i++) { var val = i < parts.Count ? parts[i] : null; cmd.Parameters[i].Value = string.IsNullOrEmpty(val) ? DBNull.Value : val; } return cmd.ExecuteNonQueryAsync(ct); }
        private static async Task CreateTableIfNotExists(SqliteConnection conn, string tableName, string[] columns, CancellationToken ct) { var colsSql = string.Join(",", columns.Select(c => $"\"{c}\" TEXT")); await ExecuteNonQueryAsync(conn, $"CREATE TABLE IF NOT EXISTS \"{tableName}\" ( {colsSql} );", ct); }
        private static string NormalizeIdentifier(string raw) { if (string.IsNullOrWhiteSpace(raw)) return "col" + Guid.NewGuid().ToString("N"); var sb = new StringBuilder(raw.Length); foreach (var ch in raw) { if (char.IsLetterOrDigit(ch) || ch == '_') sb.Append(ch); else if (char.IsWhiteSpace(ch)) sb.Append('_'); } var result = sb.ToString(); if (string.IsNullOrEmpty(result) || char.IsDigit(result[0])) result = "c_" + result; return result; }
        private static IEnumerable<string> SplitLine(string line, char sep) { int start = 0; for (int i = 0; i < line.Length; i++) { if (line[i] == sep) { yield return line.AsSpan(start, i - start).ToString(); start = i + 1; } } yield return line.AsSpan(start).ToString(); }
        private static Stream OpenPossiblyCompressed(string path) { var fs = File.OpenRead(path); if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) return new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionMode.Decompress); return fs; }
    }

    // ORM POCO models mapping IMDB tables (all columns as string because import stored TEXT)
    public sealed class NameBasics { public string? NConst { get; set; } public string? PrimaryName { get; set; } public string? BirthYear { get; set; } public string? DeathYear { get; set; } public string? PrimaryProfession { get; set; } public string? KnownForTitles { get; set; } }
    public sealed class TitleAkas { public string? TitleId { get; set; } public string? Ordering { get; set; } public string? Title { get; set; } public string? Region { get; set; } public string? Language { get; set; } public string? Types { get; set; } public string? Attributes { get; set; } public string? IsOriginalTitle { get; set; } }
    public sealed class TitleBasics { public string? TConst { get; set; } public string? TitleType { get; set; } public string? PrimaryTitle { get; set; } public string? OriginalTitle { get; set; } public string? IsAdult { get; set; } public string? StartYear { get; set; } public string? EndYear { get; set; } public string? RuntimeMinutes { get; set; } public string? Genres { get; set; } }
    public sealed class TitleCrew { public string? TConst { get; set; } public string? Directors { get; set; } public string? Writers { get; set; } }
    public sealed class TitleEpisode { public string? TConst { get; set; } public string? ParentTConst { get; set; } public string? SeasonNumber { get; set; } public string? EpisodeNumber { get; set; } }
    public sealed class TitlePrincipals { public string? TConst { get; set; } public string? Ordering { get; set; } public string? NConst { get; set; } public string? Category { get; set; } public string? Job { get; set; } public string? Characters { get; set; } }
    public sealed class TitleRatings { public string? TConst { get; set; } public string? AverageRating { get; set; } public string? NumVotes { get; set; } }

    // Lightweight mapper utilities
    public static class ImdbOrm
    {
        public static IEnumerable<T> Query<T>(SqliteConnection conn, string sql, Func<SqliteDataReader, T> projector, params (string name, object? value)[] parameters)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var p in parameters) cmd.Parameters.AddWithValue(p.name, p.value ?? DBNull.Value);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) yield return projector(reader);
        }

        public static NameBasics MapNameBasics(SqliteDataReader r) => new() { NConst = r[0]?.ToString(), PrimaryName = r[1]?.ToString(), BirthYear = r[2]?.ToString(), DeathYear = r[3]?.ToString(), PrimaryProfession = r[4]?.ToString(), KnownForTitles = r[5]?.ToString() };
        public static TitleAkas MapTitleAkas(SqliteDataReader r) => new() { TitleId = r[0]?.ToString(), Ordering = r[1]?.ToString(), Title = r[2]?.ToString(), Region = r[3]?.ToString(), Language = r[4]?.ToString(), Types = r[5]?.ToString(), Attributes = r[6]?.ToString(), IsOriginalTitle = r[7]?.ToString() };
        public static TitleBasics MapTitleBasics(SqliteDataReader r) => new() { TConst = r[0]?.ToString(), TitleType = r[1]?.ToString(), PrimaryTitle = r[2]?.ToString(), OriginalTitle = r[3]?.ToString(), IsAdult = r[4]?.ToString(), StartYear = r[5]?.ToString(), EndYear = r[6]?.ToString(), RuntimeMinutes = r[7]?.ToString(), Genres = r[8]?.ToString() };
        public static TitleCrew MapTitleCrew(SqliteDataReader r) => new() { TConst = r[0]?.ToString(), Directors = r[1]?.ToString(), Writers = r[2]?.ToString() };
        public static TitleEpisode MapTitleEpisode(SqliteDataReader r) => new() { TConst = r[0]?.ToString(), ParentTConst = r[1]?.ToString(), SeasonNumber = r[2]?.ToString(), EpisodeNumber = r[3]?.ToString() };
        public static TitlePrincipals MapTitlePrincipals(SqliteDataReader r) => new() { TConst = r[0]?.ToString(), Ordering = r[1]?.ToString(), NConst = r[2]?.ToString(), Category = r[3]?.ToString(), Job = r[4]?.ToString(), Characters = r[5]?.ToString() };
        public static TitleRatings MapTitleRatings(SqliteDataReader r) => new() { TConst = r[0]?.ToString(), AverageRating = r[1]?.ToString(), NumVotes = r[2]?.ToString() };
    }
}
