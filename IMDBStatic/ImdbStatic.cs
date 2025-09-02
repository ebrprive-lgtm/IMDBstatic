using Microsoft.Data.Sqlite;

namespace IMDBStatic
{
    public static class IMDB
    {
        private static string? _dbPath;
        private static string? _connectionString;

        // Core cache now managed  with explicit LRU metadata (Dictionary + linked list)
        private static readonly Dictionary<string, ImdbTitleInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object _cacheLock = new(); // protects _cache + LRU structures

        // LRU doubly linked list nodes (head = most recent, tail = least recent)
        private sealed class LruNode
        {
            public readonly string Key;
            public LruNode? Prev, Next;
            public LruNode(string key) => Key = key;
        }
        private static readonly Dictionary<string, LruNode> _lruNodes = new(StringComparer.OrdinalIgnoreCase);
        private static LruNode? _lruHead, _lruTail;

        private static readonly object _configLock = new();
        private static bool? _hasEpisodeTable; // null = unknown
        private static bool? _hasRatingsTable; // null = unknown

        private static int _maxCacheEntries; // 0 = unbounded

        // Public API ------------------------------------------------------------

        /// <summary>Configure the sqlite database path (must exist). Clears cache if path changes.</summary>
        public static void UseDatabase(string sqlitePath)
        {
            if (string.IsNullOrWhiteSpace(sqlitePath)) throw new ArgumentException("Path required", nameof(sqlitePath));
            if (!File.Exists(sqlitePath)) throw new FileNotFoundException("IMDB sqlite not found", sqlitePath);

            lock (_configLock)
            {
                if (_dbPath != null && !string.Equals(_dbPath, sqlitePath, StringComparison.OrdinalIgnoreCase))
                {
                    ClearCache();
                    _hasEpisodeTable = null;
                    _hasRatingsTable = null;
                }
                _dbPath = sqlitePath;
                // open read-only, shared page cache (dataset assumed immutable after configuration)
                var builder = new SqliteConnectionStringBuilder { DataSource = _dbPath, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Shared };
                _connectionString = builder.ToString();
            }
        }

        /// <summary>Optionally set a max number of cached title entries (0 or negative = unbounded). Uses LRU eviction when exceeded.</summary>
        public static void SetMaxCacheEntries(int max)
        {
            _maxCacheEntries = max <= 0 ? 0 : max;
            if (_maxCacheEntries > 0)
                TrimCache();
        }

        /// <summary>Gets current cache statistics.</summary>
        public static ImdbCacheStats GetCacheStats()
        {
            lock (_cacheLock)
            {
                int total = _cache.Count;
                int negatives = 0;
                foreach (var kvp in _cache)
                    if (kvp.Value.IsMissing) negatives++;
                return new ImdbCacheStats(total, total - negatives, negatives, _maxCacheEntries > 0 ? _maxCacheEntries : null);
            }
        }

        /// <summary>
        /// Lookup by tconst only. Value must start with 'tt' followed by digits. Returns cached instance.
        /// Unknown tconst -> shell with only TConst set (others null) per legacy behavior.
        /// </summary>
        public static ImdbTitleInfo Get(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("tconst required", nameof(value));
            EnsureConfigured();
            var trimmed = value.Trim();
            if (!LooksLikeTConst(trimmed)) throw new ArgumentException("tconst format required (starts with 'tt' followed by digits)", nameof(value));

            if (TryGetFromCache(trimmed, out var cached))
                return cached;

            var loaded = LoadCore(trimmed);
            return loaded;
        }

        // Alias kept for compatibility
        public static ImdbTitleInfo Title(string tconst) => Get(tconst);

        /// <summary>Try variant (no throws except misconfiguration). Returns false if not found (no shell allocation).</summary>
        public static bool TryGet(string tconst, out ImdbTitleInfo info)
        {
            info = default!;
            if (string.IsNullOrWhiteSpace(tconst) || !LooksLikeTConst(tconst))
                return false;
            EnsureConfigured();
            if (TryGetFromCache(tconst, out info))
            {
                if (info.IsMissing) { info = default!; return false; }
                return true;
            }
            var loaded = LoadCore(tconst);
            if (loaded.IsMissing)
                return false;
            info = loaded;
            return true;
        }

        /// <summary>
        /// Performs a case-insensitive substring search against primaryTitle and originalTitle.
        /// Returns matching tconst values ordered lexicographically. (No caching)
        /// </summary>
        public static IReadOnlyList<string> SearchTitles(string contains)
        {
            if (string.IsNullOrWhiteSpace(contains)) throw new ArgumentException("Search text required", nameof(contains));
            EnsureConfigured();
            var pattern = BuildLikePattern(contains.Trim());
            return ExecuteTitleSubstringSearch(pattern);
        }

        /// <summary>Async variant of Get with true async I/O on cache miss.</summary>
        public static ValueTask<ImdbTitleInfo> GetAsync(string tconst, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(tconst)) throw new ArgumentException("tconst required", nameof(tconst));
            EnsureConfigured();
            if (!LooksLikeTConst(tconst)) throw new ArgumentException("tconst format required (starts with 'tt' followed by digits)", nameof(tconst));
            if (TryGetFromCache(tconst, out var cached))
                return ValueTask.FromResult(cached);
            return new ValueTask<ImdbTitleInfo>(LoadCoreAsync(tconst, includeEpisodes: true, cancellationToken));
        }

        /// <summary>Async variant of SearchTitles (fully async ADO where possible).</summary>
        public static async Task<IReadOnlyList<string>> SearchTitlesAsync(string contains, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(contains)) throw new ArgumentException("Search text required", nameof(contains));
            EnsureConfigured();
            var pattern = BuildLikePattern(contains.Trim());
            var list = new List<string>();
            await using var conn = Open();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT tconst FROM title_basics
                              WHERE (primaryTitle LIKE @p ESCAPE '\' COLLATE NOCASE
                                     OR originalTitle LIKE @p ESCAPE '\' COLLATE NOCASE)
                              ORDER BY tconst"; // ESCAPE '\\' -> single backslash escape char
            cmd.Parameters.AddWithValue("@p", pattern);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                list.Add(r.GetString(0));
            return list;
        }

        /// <summary>Preload a batch of tconsts efficiently (ignores invalid / already cached).</summary>
        public static void Preload(IEnumerable<string> tconsts)
        {
            EnsureConfigured();
            var initial = tconsts
                .Where(t => t is not null && LooksLikeTConst(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (initial.Length == 0) return;

            string[] batch;
            lock (_cacheLock)
            {
                batch = initial.Where(t => !_cache.ContainsKey(t)).ToArray();
            }
            if (batch.Length == 0) return;

            using var conn = Open();
            bool hasRatings = HasRatingsTable(conn);
            const int chunkSize = 500; // avoid huge IN clauses
            for (int i = 0; i < batch.Length; i += chunkSize)
            {
                var slice = batch.AsSpan(i, Math.Min(chunkSize, batch.Length - i));
                using var cmd = conn.CreateCommand();
                var parms = new List<string>(slice.Length);
                int pIndex = 0;
                foreach (var id in slice)
                {
                    var pn = "@p" + pIndex++;
                    cmd.Parameters.AddWithValue(pn, id);
                    parms.Add(pn);
                }
                if (hasRatings)
                {
                    cmd.CommandText = $@"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, r.averageRating, r.numVotes
                                 FROM title_basics b
                                 LEFT JOIN title_ratings r ON r.tconst = b.tconst
                                 WHERE b.tconst IN ({string.Join(",", parms)})
                                 ORDER BY b.tconst";
                }
                else
                {
                    cmd.CommandText = $@"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, NULL as averageRating, NULL as numVotes
                                 FROM title_basics b
                                 WHERE b.tconst IN ({string.Join(",", parms)})
                                 ORDER BY b.tconst";
                }
                using var r = cmd.ExecuteReader();
                var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (r.Read())
                {
                    var info = new ImdbTitleInfo(
                        r.GetString(0),
                        r.IsDBNull(1) ? null : r.GetString(1),
                        r.IsDBNull(2) ? null : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4),
                        r.IsDBNull(5) ? null : r.GetString(5));
                    StoreInCache(info);
                    found.Add(info.TConst);
                }
                // record negatives (placeholder entries)
                foreach (var id in slice)
                    if (!found.Contains(id))
                        StoreMissing(id);
            }
        }

        /// <summary>Clears cache (does not forget database path).</summary>
        public static void ClearCache()
        {
            lock (_cacheLock)
            {
                _cache.Clear();
                _lruNodes.Clear();
                _lruHead = _lruTail = null;
            }
        }

        // Internal helpers ------------------------------------------------------

        private static bool TryGetFromCache(string key, out ImdbTitleInfo info)
        {
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(key, out info!))
                {
                    TouchLruNode_NoLock(key); // move to head
                    return true;
                }
            }
            info = default!;
            return false;
        }

        private static void TouchLruNode_NoLock(string key)
        {
            if (!_lruNodes.TryGetValue(key, out var node) || node == _lruHead) return;
            // detach
            var prev = node.Prev; var next = node.Next;
            if (prev != null) prev.Next = next;
            if (next != null) next.Prev = prev;
            if (_lruTail == node) _lruTail = prev;
            // insert at head
            node.Prev = null;
            node.Next = _lruHead;
            if (_lruHead != null) _lruHead.Prev = node;
            _lruHead = node;
            if (_lruTail == null) _lruTail = node; // list was length 1
        }

        private static void AddOrMoveToHead_NoLock(string key)
        {
            if (_lruNodes.TryGetValue(key, out var existing))
            {
                TouchLruNode_NoLock(key);
                return;
            }
            var node = new LruNode(key)
            {
                Prev = null,
                Next = _lruHead
            };
            if (_lruHead != null) _lruHead.Prev = node;
            _lruHead = node;
            if (_lruTail == null) _lruTail = node;
            _lruNodes[key] = node;
        }

        private static void EvictTail_NoLock()
        {
            while (_maxCacheEntries > 0 && _cache.Count > _maxCacheEntries && _lruTail is not null)
            {
                var removeKey = _lruTail.Key;
                var prev = _lruTail.Prev;
                _cache.Remove(removeKey);
                _lruNodes.Remove(removeKey);
                if (prev != null) prev.Next = null;
                _lruTail = prev;
                if (_lruTail == null) _lruHead = null; // list empty
            }
        }

        private static IReadOnlyList<string> ExecuteTitleSubstringSearch(string likePattern)
        {
            var list = new List<string>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT tconst FROM title_basics
                              WHERE (primaryTitle LIKE @p ESCAPE '\' COLLATE NOCASE
                                     OR originalTitle LIKE @p ESCAPE '\' COLLATE NOCASE)
                              ORDER BY tconst"; // ESCAPE '\\' -> single backslash escape char
            cmd.Parameters.AddWithValue("@p", likePattern);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(r.GetString(0));
            return list;
        }

        private static string BuildLikePattern(string contains) => "%" + EscapeLike(contains) + "%";

        private static string EscapeLike(string value) => value
            .Replace("\\", "\\\\") // escape the escape char itself
            .Replace("%", "\\%")
            .Replace("_", "\\_");

        private static ImdbTitleInfo LoadCore(string tconst) => LoadCore(tconst, includeEpisodes: true);

        private static ImdbTitleInfo LoadCore(string tconst, bool includeEpisodes)
        {
            using var conn = Open();
            var info = LoadTitle(conn, tconst);
            if (info is null)
            {
                return StoreMissing(tconst);
            }
            if (includeEpisodes && ShouldLoadEpisodes(info) && HasEpisodeTable(conn))
            {
                info = LoadEpisodes(conn, info);
            }
            return StoreInCache(info);
        }

        private static async Task<ImdbTitleInfo> LoadCoreAsync(string tconst, bool includeEpisodes, CancellationToken cancellationToken)
        {
            await using var conn = Open();
            var info = await LoadTitleAsync(conn, tconst, cancellationToken).ConfigureAwait(false);
            if (info is null)
                return StoreMissing(tconst);
            if (includeEpisodes && ShouldLoadEpisodes(info) && HasEpisodeTable(conn))
            {
                info = await LoadEpisodesAsync(conn, info, cancellationToken).ConfigureAwait(false);
            }
            return StoreInCache(info);
        }

        private static ImdbTitleInfo? LoadTitle(SqliteConnection conn, string tconst)
        {
            bool hasRatings = HasRatingsTable(conn);
            using var cmd = conn.CreateCommand();
            if (hasRatings)
            {
                cmd.CommandText = @"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, r.averageRating, r.numVotes
                                FROM title_basics b
                                LEFT JOIN title_ratings r ON r.tconst = b.tconst
                                WHERE b.tconst=@id LIMIT 1";
            }
            else
            {
                cmd.CommandText = @"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, NULL as averageRating, NULL as numVotes
                                FROM title_basics b
                                WHERE b.tconst=@id LIMIT 1";
            }
            cmd.Parameters.AddWithValue("@id", tconst);
            try
            {
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return null;
                return new ImdbTitleInfo(
                    TConst: r.GetString(0),
                    PrimaryTitle: r.IsDBNull(1) ? null : r.GetString(1),
                    OriginalTitle: r.IsDBNull(2) ? null : r.GetString(2),
                    TitleType: r.IsDBNull(3) ? null : r.GetString(3),
                    AverageRating: r.IsDBNull(4) ? null : r.GetString(4),
                    NumVotes: r.IsDBNull(5) ? null : r.GetString(5));
            }
            catch (SqliteException ex) when (hasRatings && IsMissingRatingsTableError(ex))
            {
                // Ratings table was assumed present (possible race or DB switch) -> mark absent and retry without join once.
                lock (_configLock) { _hasRatingsTable = false; }
                cmd.Parameters.Clear();
                cmd.CommandText = @"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, NULL as averageRating, NULL as numVotes
                                FROM title_basics b
                                WHERE b.tconst=@id LIMIT 1";
                cmd.Parameters.AddWithValue("@id", tconst);
                using var r2 = cmd.ExecuteReader();
                if (!r2.Read()) return null;
                return new ImdbTitleInfo(
                    TConst: r2.GetString(0),
                    PrimaryTitle: r2.IsDBNull(1) ? null : r2.GetString(1),
                    OriginalTitle: r2.IsDBNull(2) ? null : r2.GetString(2),
                    TitleType: r2.IsDBNull(3) ? null : r2.GetString(3),
                    AverageRating: null,
                    NumVotes: null);
            }
        }

        private static async Task<ImdbTitleInfo?> LoadTitleAsync(SqliteConnection conn, string tconst, CancellationToken cancellationToken)
        {
            bool hasRatings = HasRatingsTable(conn);
            await using var cmd = conn.CreateCommand();
            if (hasRatings)
            {
                cmd.CommandText = @"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, r.averageRating, r.numVotes
                                FROM title_basics b
                                LEFT JOIN title_ratings r ON r.tconst = b.tconst
                                WHERE b.tconst=@id LIMIT 1";
            }
            else
            {
                cmd.CommandText = @"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, NULL as averageRating, NULL as numVotes
                                FROM title_basics b
                                WHERE b.tconst=@id LIMIT 1";
            }
            cmd.Parameters.AddWithValue("@id", tconst);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
                return new ImdbTitleInfo(
                    TConst: r.GetString(0),
                    PrimaryTitle: r.IsDBNull(1) ? null : r.GetString(1),
                    OriginalTitle: r.IsDBNull(2) ? null : r.GetString(2),
                    TitleType: r.IsDBNull(3) ? null : r.GetString(3),
                    AverageRating: r.IsDBNull(4) ? null : r.GetString(4),
                    NumVotes: r.IsDBNull(5) ? null : r.GetString(5));
            }
            catch (SqliteException ex) when (hasRatings && IsMissingRatingsTableError(ex))
            {
                lock (_configLock) { _hasRatingsTable = false; }
                cmd.Parameters.Clear();
                cmd.CommandText = @"SELECT b.tconst, b.primaryTitle, b.originalTitle, b.titleType, NULL as averageRating, NULL as numVotes
                                FROM title_basics b
                                WHERE b.tconst=@id LIMIT 1";
                cmd.Parameters.AddWithValue("@id", tconst);
                await using var r2 = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await r2.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
                return new ImdbTitleInfo(
                    TConst: r2.GetString(0),
                    PrimaryTitle: r2.IsDBNull(1) ? null : r2.GetString(1),
                    OriginalTitle: r2.IsDBNull(2) ? null : r2.GetString(2),
                    TitleType: r2.IsDBNull(3) ? null : r2.GetString(3),
                    AverageRating: null,
                    NumVotes: null);
            }
        }

        private static bool IsMissingRatingsTableError(SqliteException ex)
            => ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table: title_ratings", StringComparison.OrdinalIgnoreCase);

        private static bool ShouldLoadEpisodes(ImdbTitleInfo info)
            => info.TitleType is string tt && (tt.Equals("tvSeries", StringComparison.OrdinalIgnoreCase) || tt.Equals("tvMiniSeries", StringComparison.OrdinalIgnoreCase));

        private static ImdbTitleInfo LoadEpisodes(SqliteConnection conn, ImdbTitleInfo parent)
        {
            using var epCmd = conn.CreateCommand();
            epCmd.CommandText = @"SELECT e.tconst, e.seasonNumber, e.episodeNumber
                                   FROM title_episode e
                                   WHERE e.parentTconst=@p
                                   ORDER BY CAST(e.seasonNumber AS INT), CAST(e.episodeNumber AS INT)";
            epCmd.Parameters.AddWithValue("@p", parent.TConst);
            using var er = epCmd.ExecuteReader();
            List<ImdbEpisode>? episodes = null;
            while (er.Read())
            {
                episodes ??= [];
                var childTconst = er.GetString(0);
                var seasonNumber = er.IsDBNull(1) ? null : er.GetString(1);
                var episodeNumber = er.IsDBNull(2) ? null : er.GetString(2);
                var childInfo = Get(childTconst); // ensures LRU update
                episodes.Add(new ImdbEpisode(childInfo, seasonNumber, episodeNumber));
            }
            return episodes is null ? parent : parent with { Episodes = episodes };
        }

        private static async Task<ImdbTitleInfo> LoadEpisodesAsync(SqliteConnection conn, ImdbTitleInfo parent, CancellationToken cancellationToken)
        {
            await using var epCmd = conn.CreateCommand();
            epCmd.CommandText = @"SELECT e.tconst, e.seasonNumber, e.episodeNumber
                                   FROM title_episode e
                                   WHERE e.parentTconst=@p
                                   ORDER BY CAST(e.seasonNumber AS INT), CAST(e.episodeNumber AS INT)";
            epCmd.Parameters.AddWithValue("@p", parent.TConst);
            await using var er = await epCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            List<ImdbEpisode>? episodes = null;
            while (await er.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                episodes ??= [];
                var childTconst = er.GetString(0);
                var seasonNumber = er.IsDBNull(1) ? null : er.GetString(1);
                var episodeNumber = er.IsDBNull(2) ? null : er.GetString(2);
                var childInfo = await GetAsync(childTconst, cancellationToken).ConfigureAwait(false); // LRU update
                episodes.Add(new ImdbEpisode(childInfo, seasonNumber, episodeNumber));
            }
            return episodes is null ? parent : parent with { Episodes = episodes };
        }

        private static bool HasEpisodeTable(SqliteConnection conn)
        {
            var local = _hasEpisodeTable;
            if (local.HasValue) return local.Value;
            lock (_configLock)
            {
                if (_hasEpisodeTable.HasValue) return _hasEpisodeTable.Value;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='title_episode' LIMIT 1";
                var found = cmd.ExecuteScalar() != null;
                _hasEpisodeTable = found;
                return found;
            }
        }

        private static bool HasRatingsTable(SqliteConnection conn)
        {
            var local = _hasRatingsTable;
            if (local.HasValue) return local.Value;
            lock (_configLock)
            {
                if (_hasRatingsTable.HasValue) return _hasRatingsTable.Value;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='title_ratings' LIMIT 1";
                var found = cmd.ExecuteScalar() != null;
                _hasRatingsTable = found;
                return found;
            }
        }

        private static bool LooksLikeTConst(string value)
        {
            if (value.Length <= 2) return false;
            char c0 = value[0]; char c1 = value[1];
            if ((c0 != 't' && c0 != 'T') || (c1 != 't' && c1 != 'T')) return false;
            for (int i = 2; i < value.Length; i++)
                if ((uint)(value[i] - '0') > 9) return false;
            return true;
        }

        private static SqliteConnection Open()
        {
            EnsureConfigured();
            var conn = new SqliteConnection(_connectionString!);
            conn.Open();
            return conn;
        }

        private static void EnsureConfigured()
        {
            if (_connectionString == null)
                throw new InvalidOperationException("IMDB.UseDatabase(path) must be called before querying.");
        }

        private static ImdbTitleInfo StoreInCache(ImdbTitleInfo info)
        {
            lock (_cacheLock)
            {
                _cache[info.TConst] = info;
                AddOrMoveToHead_NoLock(info.TConst);
                EvictTail_NoLock();
            }
            return info;
        }

        private static ImdbTitleInfo StoreMissing(string tconst)
        {
            var missing = new ImdbTitleInfo(tconst, null, null, null, null, null, true);
            return StoreInCache(missing);
        }

        private static void TrimCache()
        {
            lock (_cacheLock)
            {
                EvictTail_NoLock();
            }
        }
    }

    /// <summary>Lightweight title info DTO. Includes both PascalCase and lowercase aliases for convenience.</summary>
    public sealed record ImdbTitleInfo(
        string TConst,
        string? PrimaryTitle,
        string? OriginalTitle,
        string? TitleType,
        string? AverageRating,
        string? NumVotes,
        bool IsMissing = false)
    {
        public string? averageRating => AverageRating; // legacy alias
        public string? numVotes => NumVotes;           // legacy alias
        public IReadOnlyList<ImdbEpisode> Episodes { get; init; } = Array.Empty<ImdbEpisode>();
    }

    public sealed record ImdbEpisode(ImdbTitleInfo Data, string? SeasonNumber, string? EpisodeNumber);

    public readonly record struct ImdbCacheStats(int TotalEntries, int PositiveEntries, int NegativeEntries, int? MaxEntries);
}
