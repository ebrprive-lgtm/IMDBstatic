using Microsoft.Data.Sqlite;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace IMDBStatic
{
    /// <summary>
    /// Static, thread-safe entry point for read-only IMDB title lookups against a prepared Sqlite database.
    /// </summary>
    public static class IMDB
    {
        // ---------------------------------------------------------------------
        // Configuration fields
        // ---------------------------------------------------------------------
        private static string? _dbPath;
        private static string? _connectionString;

        // Cache (tconst -> info) + LRU bookkeeping
        private static readonly Dictionary<string, ImdbTitleInfo> _cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object _cacheLock = new();
        private sealed class LruNode { public readonly string Key; public LruNode? Prev, Next; public LruNode(string key) => Key = key; }
        private static readonly Dictionary<string, LruNode> _lruNodes = new(StringComparer.OrdinalIgnoreCase);
        private static LruNode? _lruHead, _lruTail;
        private static int _maxCacheEntries;

        private static readonly object _configLock = new();
        private static bool? _hasEpisodeTable;
        private static bool? _hasRatingsTable;
        private static bool? _hasPrincipalsTable;
        private static bool? _hasNameBasicsTable;
        private static EpisodeLoadingMode _episodeLoadingMode = EpisodeLoadingMode.Auto;

        // Stats
        private static long _cacheHits, _cacheMisses;

        // ---------------------------------------------------------------------
        // Configuration
        // ---------------------------------------------------------------------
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
                    _hasPrincipalsTable = null;
                    _hasNameBasicsTable = null;
                    Interlocked.Exchange(ref _cacheHits, 0);
                    Interlocked.Exchange(ref _cacheMisses, 0);
                }
                _dbPath = sqlitePath;
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Shared
                };
                _connectionString = builder.ToString();
            }
        }

        public static void SetEpisodeLoadingMode(EpisodeLoadingMode mode) => _episodeLoadingMode = mode;
        public static EpisodeLoadingMode GetEpisodeLoadingMode() => _episodeLoadingMode;
        public static void SetMaxCacheEntries(int max)
        {
            _maxCacheEntries = max <= 0 ? 0 : max;
            if (_maxCacheEntries > 0) TrimCache();
        }

        // ---------------------------------------------------------------------
        // Public lookup APIs
        // ---------------------------------------------------------------------
        public static ImdbTitleInfo Get(string tconst)
        {
            tconst = NormalizeAndValidateTConst(tconst);
            if (TryGetFromCache(tconst, out var info)) return info;
            return LoadCore(tconst);
        }

        public static ImdbTitleInfo? GetOrNull(string tconst)
        {
            var info = Get(tconst);
            return info.IsMissing ? null : info;
        }

        public static ImdbTitleInfo Title(string tconst) => Get(tconst);

        public static bool TryGet(string tconst, out ImdbTitleInfo info)
        {
            info = default!;
            if (!TryNormalizeTConst(tconst, out var normalized)) return false;
            EnsureConfigured();
            if (TryGetFromCache(normalized, out info))
            {
                if (info.IsMissing)
                {
                    info = default!;
                    return false;
                }
                return true;
            }
            var loaded = LoadCore(normalized);
            if (loaded.IsMissing) return false;
            info = loaded;
            return true;
        }

        public static ValueTask<ImdbTitleInfo> GetAsync(string tconst, CancellationToken cancellationToken = default)
        {
            tconst = NormalizeAndValidateTConst(tconst);
            if (TryGetFromCache(tconst, out var cached)) return ValueTask.FromResult(cached);
            return new ValueTask<ImdbTitleInfo>(LoadCoreAsync(tconst, includeEpisodes: true, cancellationToken));
        }

        public static async ValueTask<(bool found, ImdbTitleInfo info)> TryGetAsync(string tconst, CancellationToken cancellationToken = default)
        {
            if (!TryNormalizeTConst(tconst, out var normalized)) return (false, default!);
            EnsureConfigured();
            if (TryGetFromCache(normalized, out var cached)) return cached.IsMissing ? (false, default!) : (true, cached);
            var loaded = await LoadCoreAsync(normalized, includeEpisodes: true, cancellationToken).ConfigureAwait(false);
            return loaded.IsMissing ? (false, default!) : (true, loaded);
        }

        // Episodes -----------------------------------------------------------------
        public static ImdbTitleInfo EnsureEpisodes(string tconst)
        {
            var info = Get(tconst);
            if (info.IsMissing || info.EpisodesLoaded || !ShouldLoadEpisodes(info)) return info;
            using var conn = Open();
            if (!HasEpisodeTable(conn)) return StoreInCache(info with { EpisodesLoaded = true }, false);
            var updated = LoadEpisodes(conn, info) with { EpisodesLoaded = true };
            return StoreInCache(updated, false);
        }

        public static async ValueTask<ImdbTitleInfo> EnsureEpisodesAsync(string tconst, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = await GetAsync(tconst, cancellationToken).ConfigureAwait(false);
            if (info.IsMissing || info.EpisodesLoaded || !ShouldLoadEpisodes(info)) return info;
            await using var conn = Open();
            if (!HasEpisodeTable(conn)) return StoreInCache(info with { EpisodesLoaded = true }, false);
            var updated = await LoadEpisodesAsync(conn, info, cancellationToken).ConfigureAwait(false);
            updated = updated with { EpisodesLoaded = true };
            return StoreInCache(updated, false);
        }

        // Principals ---------------------------------------------------------------
        public static ImdbTitleInfo EnsurePrincipals(string tconst)
        {
            var info = Get(tconst);
            if (info.IsMissing || info.PrincipalsLoaded) return info;
            using var conn = Open();
            if (!HasPrincipalsTable(conn) || !HasNameBasicsTable(conn)) return StoreInCache(info with { PrincipalsLoaded = true }, false);
            var updated = LoadPrincipals(conn, info) with { PrincipalsLoaded = true };
            return StoreInCache(updated, false);
        }

        public static async ValueTask<ImdbTitleInfo> EnsurePrincipalsAsync(string tconst, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = await GetAsync(tconst, cancellationToken).ConfigureAwait(false);
            if (info.IsMissing || info.PrincipalsLoaded) return info;
            await using var conn = Open();
            if (!HasPrincipalsTable(conn) || !HasNameBasicsTable(conn)) return StoreInCache(info with { PrincipalsLoaded = true }, false);
            var updated = await LoadPrincipalsAsync(conn, info, cancellationToken).ConfigureAwait(false);
            updated = updated with { PrincipalsLoaded = true };
            return StoreInCache(updated, false);
        }

        // Searching ----------------------------------------------------------------
        public static IReadOnlyList<string> SearchTitles(string contains)
        {
            if (string.IsNullOrWhiteSpace(contains)) throw new ArgumentException("Search text required", nameof(contains));
            EnsureConfigured();
            try
            {
                return ExecuteTitleSubstringSearch(BuildLikePattern(contains.Trim()));
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Query("SearchTitles", null, ex);
            }
        }

        public static IReadOnlyList<string> SearchTitlesPaged(string contains, int skip, int take)
        {
            if (string.IsNullOrWhiteSpace(contains)) throw new ArgumentException("Search text required", nameof(contains));
            if (skip < 0) throw new ArgumentOutOfRangeException(nameof(skip));
            if (take <= 0) throw new ArgumentOutOfRangeException(nameof(take));
            EnsureConfigured();
            var pattern = BuildLikePattern(contains.Trim());
            try
            {
                var list = new List<string>();
                using var conn = Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT tconst FROM title_basics
                              WHERE (primaryTitle LIKE @p ESCAPE '\' COLLATE NOCASE
                                     OR originalTitle LIKE @p ESCAPE '\' COLLATE NOCASE)
                              ORDER BY tconst LIMIT @take OFFSET @skip";
                cmd.Parameters.AddWithValue("@p", pattern);
                cmd.Parameters.AddWithValue("@take", take);
                cmd.Parameters.AddWithValue("@skip", skip);
                using var r = cmd.ExecuteReader();
                while (r.Read()) list.Add(r.GetString(0));
                return list;
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Query("SearchTitlesPaged", null, ex);
            }
        }

        public static async Task<IReadOnlyList<string>> SearchTitlesAsync(string contains, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(contains)) throw new ArgumentException("Search text required", nameof(contains));
            EnsureConfigured();
            var pattern = BuildLikePattern(contains.Trim());
            var list = new List<string>();
            try
            {
                await using var conn = Open();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT tconst FROM title_basics
                              WHERE (primaryTitle LIKE @p ESCAPE '\\' COLLATE NOCASE
                                     OR originalTitle LIKE @p ESCAPE '\\' COLLATE NOCASE)
                              ORDER BY tconst";
                cmd.Parameters.AddWithValue("@p", pattern);
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false)) list.Add(r.GetString(0));
                return list;
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Query("SearchTitlesAsync", null, ex);
            }
        }

        // Preload ------------------------------------------------------------------
        public static void Preload(IEnumerable<string> tconsts)
        {
            EnsureConfigured();
            var initial = tconsts.Where(t => t is not null && LooksLikeTConst(t))
                                 .Distinct(StringComparer.OrdinalIgnoreCase)
                                 .ToArray();
            if (initial.Length == 0) return;

            string[] load;
            lock (_cacheLock)
                load = initial.Where(t => !_cache.ContainsKey(t)).ToArray();
            if (load.Length == 0) return;

            using var conn = Open();
            bool hasRatings = HasRatingsTable(conn);
            const int chunk = 500;
            try
            {
                for (int i = 0; i < load.Length; i += chunk)
                {
                    var count = Math.Min(chunk, load.Length - i);
                    using var cmd = conn.CreateCommand();
                    var pNames = new string[count];
                    for (int j = 0; j < count; j++)
                    {
                        var pn = "@p" + j;
                        pNames[j] = pn;
                        cmd.Parameters.AddWithValue(pn, load[i + j]);
                    }
                    cmd.CommandText = BuildSelectBasics(hasRatings, $"WHERE b.tconst IN ({string.Join(',', pNames)})");
                    using var r = cmd.ExecuteReader();
                    var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    while (r.Read())
                    {
                        var info = ReadTitleInfo(r);
                        if (_episodeLoadingMode == EpisodeLoadingMode.Lazy && ShouldLoadEpisodes(info))
                            info = info with { EpisodesLoaded = false, PrincipalsLoaded = false };
                        else
                            info = info with { PrincipalsLoaded = false };
                        StoreInCache(info, true);
                        found.Add(info.TConst);
                    }
                    for (int j = 0; j < count; j++)
                        if (!found.Contains(load[i + j]))
                            StoreMissing(load[i + j]);
                }
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Query("Preload", null, ex);
            }
        }

        // Cache helpers -------------------------------------------------------------
        public static bool Remove(string tconst)
        {
            lock (_cacheLock)
            {
                if (!_cache.Remove(tconst)) return false;
                if (_lruNodes.TryGetValue(tconst, out var node))
                {
                    var prev = node.Prev; var next = node.Next;
                    if (prev != null) prev.Next = next;
                    if (next != null) next.Prev = prev;
                    if (_lruHead == node) _lruHead = next;
                    if (_lruTail == node) _lruTail = prev;
                    _lruNodes.Remove(tconst);
                }
                return true;
            }
        }

        public static void ClearNegatives()
        {
            lock (_cacheLock)
            {
                var negatives = _cache.Where(kvp => kvp.Value.IsMissing).Select(kvp => kvp.Key).ToList();
                foreach (var key in negatives) Remove(key);
            }
        }

        public static void ClearCache()
        {
            lock (_cacheLock)
            {
                _cache.Clear();
                _lruNodes.Clear();
                _lruHead = _lruTail = null;
            }
        }

        public static ImdbCacheStats GetCacheStats()
        {
            lock (_cacheLock)
            {
                int total = _cache.Count;
                int negatives = 0;
                foreach (var kvp in _cache) if (kvp.Value.IsMissing) negatives++;
                return new ImdbCacheStats(total, total - negatives, negatives, _maxCacheEntries > 0 ? _maxCacheEntries : null,
                                          Interlocked.Read(ref _cacheHits), Interlocked.Read(ref _cacheMisses));
            }
        }

        // Internal core -------------------------------------------------------
        private static bool TryGetFromCache(string key, out ImdbTitleInfo info)
        {
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(key, out info!))
                {
                    TouchLruNode_NoLock(key);
                    Interlocked.Increment(ref _cacheHits);
                    return true;
                }
            }
            info = default!;
            return false;
        }

        private static void TouchLruNode_NoLock(string key)
        {
            if (!_lruNodes.TryGetValue(key, out var node) || node == _lruHead) return;
            var prev = node.Prev; var next = node.Next;
            if (prev != null) prev.Next = next;
            if (next != null) next.Prev = prev;
            if (_lruTail == node) _lruTail = prev;
            node.Prev = null;
            node.Next = _lruHead;
            if (_lruHead != null) _lruHead.Prev = node;
            _lruHead = node;
            if (_lruTail == null) _lruTail = node;
        }

        private static void AddOrMoveToHead_NoLock(string key)
        {
            if (_lruNodes.ContainsKey(key))
            {
                TouchLruNode_NoLock(key);
                return;
            }
            var node = new LruNode(key) { Prev = null, Next = _lruHead };
            if (_lruHead != null) _lruHead.Prev = node;
            _lruHead = node;
            if (_lruTail == null) _lruTail = node;
            _lruNodes[key] = node;
        }

        private static void EvictTail_NoLock()
        {
            while (_maxCacheEntries > 0 && _cache.Count > _maxCacheEntries && _lruTail is not null)
            {
                LruNode target = _lruTail;
                // Prefer evicting a negative (missing) entry to preserve useful positives
                if (!_cache[target.Key].IsMissing)
                {
                    var scan = target.Prev;
                    while (scan != null && !_cache[scan.Key].IsMissing) scan = scan.Prev;
                    if (scan != null) target = scan;
                }
                var prev = target.Prev; var next = target.Next;
                if (prev != null) prev.Next = next;
                if (next != null) next.Prev = prev;
                if (_lruHead == target) _lruHead = next;
                if (_lruTail == target) _lruTail = prev;
                _cache.Remove(target.Key);
                _lruNodes.Remove(target.Key);
            }
        }

        private static ImdbTitleInfo StoreInCache(ImdbTitleInfo info, bool isCacheMiss)
        {
            lock (_cacheLock)
            {
                _cache[info.TConst] = info;
                AddOrMoveToHead_NoLock(info.TConst);
                EvictTail_NoLock();
            }
            if (isCacheMiss) Interlocked.Increment(ref _cacheMisses);
            return info;
        }

        private static ImdbTitleInfo StoreMissing(string tconst) => StoreInCache(new ImdbTitleInfo(tconst, null, null, null, null, null, true, true, true), true);
        private static void TrimCache() { lock (_cacheLock) EvictTail_NoLock(); }

        private static string BuildLikePattern(string contains) => "%" + EscapeLike(contains) + "%";
        private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        private static bool LooksLikeTConst(string value)
        {
            if (value.Length <= 2 || value.Length > 20) return false;
            if ((value[0] | 0x20) != 't' || (value[1] | 0x20) != 't') return false;
            for (int i = 2; i < value.Length; i++) if ((uint)(value[i] - '0') > 9) return false;
            return true;
        }

        private static string NormalizeAndValidateTConst(string tconst)
        {
            if (string.IsNullOrWhiteSpace(tconst)) throw new ArgumentException("tconst required", nameof(tconst));
            EnsureConfigured();
            tconst = tconst.Trim();
            if (!LooksLikeTConst(tconst)) throw new ArgumentException("tconst format required (starts with 'tt' followed by digits)", nameof(tconst));
            return tconst;
        }

        private static bool TryNormalizeTConst(string? value, out string normalized)
        {
            normalized = default!;
            if (string.IsNullOrWhiteSpace(value)) return false;
            value = value.Trim();
            if (!LooksLikeTConst(value)) return false;
            normalized = value;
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
                throw new ImdbNotConfiguredException("IMDB.UseDatabase(path) must be called before querying.");
        }

        private static bool ShouldLoadEpisodes(ImdbTitleInfo info) => info.TitleType is string tt && (tt.Equals("tvSeries", StringComparison.OrdinalIgnoreCase) || tt.Equals("tvMiniSeries", StringComparison.OrdinalIgnoreCase));

        // Core load (sync/async) ----------------------------------------------------
        private static ImdbTitleInfo LoadCore(string tconst) => LoadCore(tconst, includeEpisodes: true);

        private static ImdbTitleInfo LoadCore(string tconst, bool includeEpisodes)
        {
            var mode = _episodeLoadingMode;
            using var conn = Open();
            var info = LoadTitle(conn, tconst);
            if (info is null) return StoreMissing(tconst);

            if (includeEpisodes && mode == EpisodeLoadingMode.Auto && ShouldLoadEpisodes(info) && HasEpisodeTable(conn))
            {
                info = LoadEpisodes(conn, info) with { EpisodesLoaded = true };
            }
            else
            {
                info = info with { EpisodesLoaded = ShouldLoadEpisodes(info) && mode == EpisodeLoadingMode.Lazy ? false : true };
            }
            // Principals always lazy (if available)
            info = info with { PrincipalsLoaded = false };
            return StoreInCache(info, true);
        }

        private static async Task<ImdbTitleInfo> LoadCoreAsync(string tconst, bool includeEpisodes, CancellationToken cancellationToken)
        {
            var mode = _episodeLoadingMode;
            await using var conn = Open();
            var info = await LoadTitleAsync(conn, tconst, cancellationToken).ConfigureAwait(false);
            if (info is null) return StoreMissing(tconst);

            if (includeEpisodes && mode == EpisodeLoadingMode.Auto && ShouldLoadEpisodes(info) && HasEpisodeTable(conn))
            {
                info = await LoadEpisodesAsync(conn, info, cancellationToken).ConfigureAwait(false);
                info = info with { EpisodesLoaded = true };
            }
            else
            {
                info = info with { EpisodesLoaded = ShouldLoadEpisodes(info) && mode == EpisodeLoadingMode.Lazy ? false : true };
            }
            info = info with { PrincipalsLoaded = false };
            return StoreInCache(info, true);
        }

        // Title Loading -------------------------------------------------------------
        private static ImdbTitleInfo? LoadTitle(SqliteConnection conn, string tconst)
        {
            bool hasRatings = HasRatingsTable(conn);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = BuildSelectBasics(hasRatings, "WHERE b.tconst=@id LIMIT 1");
            cmd.Parameters.AddWithValue("@id", tconst);
            try
            {
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return null;
                return ReadTitleInfo(r);
            }
            catch (SqliteException ex) when (hasRatings && IsMissingRatingsTableError(ex))
            {
                lock (_configLock) _hasRatingsTable = false; // ratings table actually missing
                cmd.Parameters.Clear();
                cmd.CommandText = BuildSelectBasics(includeRatings: false, "WHERE b.tconst=@id LIMIT 1");
                cmd.Parameters.AddWithValue("@id", tconst);
                using var r2 = cmd.ExecuteReader();
                if (!r2.Read()) return null;
                return new ImdbTitleInfo(r2.GetString(0), r2.IsDBNull(1) ? null : r2.GetString(1), r2.IsDBNull(2) ? null : r2.GetString(2), r2.IsDBNull(3) ? null : r2.GetString(3), null, null);
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Lookup("LoadTitle", tconst, ex);
            }
        }

        private static async Task<ImdbTitleInfo?> LoadTitleAsync(SqliteConnection conn, string tconst, CancellationToken cancellationToken)
        {
            bool hasRatings = HasRatingsTable(conn);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = BuildSelectBasics(hasRatings, "WHERE b.tconst=@id LIMIT 1");
            cmd.Parameters.AddWithValue("@id", tconst);
            try
            {
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
                return ReadTitleInfo(r);
            }
            catch (SqliteException ex) when (hasRatings && IsMissingRatingsTableError(ex))
            {
                lock (_configLock) _hasRatingsTable = false;
                cmd.Parameters.Clear();
                cmd.CommandText = BuildSelectBasics(includeRatings: false, "WHERE b.tconst=@id LIMIT 1");
                cmd.Parameters.AddWithValue("@id", tconst);
                await using var r2 = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await r2.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
                return new ImdbTitleInfo(r2.GetString(0), r2.IsDBNull(1) ? null : r2.GetString(1), r2.IsDBNull(2) ? null : r2.GetString(2), r2.IsDBNull(3) ? null : r2.GetString(3), null, null);
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Lookup("LoadTitleAsync", tconst, ex);
            }
        }

        private static bool IsMissingRatingsTableError(SqliteException ex) => ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table: title_ratings", StringComparison.OrdinalIgnoreCase);

        private static ImdbTitleInfo ReadTitleInfo(SqliteDataReader r) => new(
            r.GetString(0),
            r.IsDBNull(1) ? null : r.GetString(1),
            r.IsDBNull(2) ? null : r.GetString(2),
            r.IsDBNull(3) ? null : r.GetString(3),
            r.IsDBNull(4) ? null : r.GetString(4),
            r.IsDBNull(5) ? null : r.GetString(5));

        private static string BuildSelectBasics(bool includeRatings, string whereClause) => includeRatings
            ? $"SELECT b.tconst,b.primaryTitle,b.originalTitle,b.titleType,r.averageRating,r.numVotes FROM title_basics b LEFT JOIN title_ratings r ON r.tconst=b.tconst {whereClause}"
            : $"SELECT b.tconst,b.primaryTitle,b.originalTitle,b.titleType,NULL as averageRating,NULL as numVotes FROM title_basics b {whereClause}";

        // Episode loading ----------------------------------------------------------
        private static ImdbTitleInfo LoadEpisodes(SqliteConnection conn, ImdbTitleInfo parent)
        {
            try
            {
                using var epCmd = conn.CreateCommand();
                epCmd.CommandText = @"SELECT e.tconst,e.seasonNumber,e.episodeNumber FROM title_episode e WHERE e.parentTconst=@p ORDER BY CAST(e.seasonNumber AS INT), CAST(e.episodeNumber AS INT)";
                epCmd.Parameters.AddWithValue("@p", parent.TConst);
                using var er = epCmd.ExecuteReader();
                var rows = new List<(string child, string? season, string? episode)>();
                while (er.Read())
                {
                    var child = er.GetString(0);
                    if (child.Equals(parent.TConst, StringComparison.OrdinalIgnoreCase)) continue; // guard
                    rows.Add((child, er.IsDBNull(1) ? null : er.GetString(1), er.IsDBNull(2) ? null : er.GetString(2)));
                }
                if (rows.Count == 0) return parent;

                var toLoad = new List<string>();
                lock (_cacheLock)
                    foreach (var row in rows)
                        if (!_cache.ContainsKey(row.child)) toLoad.Add(row.child);

                if (toLoad.Count > 0)
                {
                    bool hasRatings = HasRatingsTable(conn);
                    const int chunk = 500;
                    for (int i = 0; i < toLoad.Count; i += chunk)
                    {
                        var count = Math.Min(chunk, toLoad.Count - i);
                        using var cmd = conn.CreateCommand();
                        var pNames = new string[count];
                        for (int j = 0; j < count; j++)
                        {
                            var pn = "@c" + j;
                            pNames[j] = pn;
                            cmd.Parameters.AddWithValue(pn, toLoad[i + j]);
                        }
                        cmd.CommandText = BuildSelectBasics(hasRatings, $"WHERE b.tconst IN ({string.Join(',', pNames)})");
                        using var r = cmd.ExecuteReader();
                        while (r.Read())
                        {
                            var info = ReadTitleInfo(r);
                            StoreInCache(info, true);
                        }
                    }
                }

                var episodes = new List<ImdbEpisode>(rows.Count);
                foreach (var row in rows)
                {
                    var childInfo = Get(row.child); // will now be cached
                    episodes.Add(new ImdbEpisode(childInfo, row.season, row.episode));
                }
                return parent with { Episodes = episodes };
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Lookup("LoadEpisodes", parent.TConst, ex);
            }
        }

        private static async Task<ImdbTitleInfo> LoadEpisodesAsync(SqliteConnection conn, ImdbTitleInfo parent, CancellationToken cancellationToken)
        {
            try
            {
                await using var epCmd = conn.CreateCommand();
                epCmd.CommandText = @"SELECT e.tconst,e.seasonNumber,e.episodeNumber FROM title_episode e WHERE e.parentTconst=@p ORDER BY CAST(e.seasonNumber AS INT), CAST(e.episodeNumber AS INT)";
                epCmd.Parameters.AddWithValue("@p", parent.TConst);
                await using var er = await epCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var rows = new List<(string child, string? season, string? episode)>();
                while (await er.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var child = er.GetString(0);
                    if (child.Equals(parent.TConst, StringComparison.OrdinalIgnoreCase)) continue;
                    rows.Add((child, er.IsDBNull(1) ? null : er.GetString(1), er.IsDBNull(2) ? null : er.GetString(2)));
                }
                if (rows.Count == 0) return parent;

                var toLoad = new List<string>();
                lock (_cacheLock)
                    foreach (var row in rows)
                        if (!_cache.ContainsKey(row.child)) toLoad.Add(row.child);

                if (toLoad.Count > 0)
                {
                    bool hasRatings = HasRatingsTable(conn);
                    const int chunk = 500;
                    for (int i = 0; i < toLoad.Count; i += chunk)
                    {
                        var count = Math.Min(chunk, toLoad.Count - i);
                        await using var cmd = conn.CreateCommand();
                        var pNames = new string[count];
                        for (int j = 0; j < count; j++)
                        {
                            var pn = "@c" + j;
                            pNames[j] = pn;
                            cmd.Parameters.AddWithValue(pn, toLoad[i + j]);
                        }
                        cmd.CommandText = BuildSelectBasics(hasRatings, $"WHERE b.tconst IN ({string.Join(',', pNames)})");
                        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            var info = ReadTitleInfo(r);
                            StoreInCache(info, true);
                        }
                    }
                }

                var episodes = new List<ImdbEpisode>(rows.Count);
                foreach (var row in rows)
                {
                    var childInfo = await GetAsync(row.child, cancellationToken).ConfigureAwait(false);
                    episodes.Add(new ImdbEpisode(childInfo, row.season, row.episode));
                }
                return parent with { Episodes = episodes };
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Lookup("LoadEpisodesAsync", parent.TConst, ex);
            }
        }

        // Principals loading -------------------------------------------------------
        private static ImdbTitleInfo LoadPrincipals(SqliteConnection conn, ImdbTitleInfo parent)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT p.nconst,p.ordering,p.category,p.job,p.characters, n.primaryName,n.birthYear,n.deathYear,n.primaryProfession,n.knownForTitles
                                    FROM title_principals p LEFT JOIN name_basics n ON n.nconst=p.nconst
                                    WHERE p.tconst=@id ORDER BY CAST(p.ordering AS INT)";
                cmd.Parameters.AddWithValue("@id", parent.TConst);
                using var r = cmd.ExecuteReader();
                var list = new List<ImdbPrincipal>();
                while (r.Read())
                {
                    var name = new ImdbNameInfo(
                        r.IsDBNull(0) ? "" : r.GetString(0),
                        r.IsDBNull(5) ? null : r.GetString(5),
                        r.IsDBNull(6) ? null : r.GetString(6),
                        r.IsDBNull(7) ? null : r.GetString(7),
                        r.IsDBNull(8) ? null : r.GetString(8),
                        r.IsDBNull(9) ? null : r.GetString(9));
                    var principal = new ImdbPrincipal(name,
                        r.IsDBNull(2) ? null : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4),
                        r.IsDBNull(1) ? null : r.GetString(1));
                    list.Add(principal);
                }
                if (list.Count == 0) return parent;
                return parent with { Principals = list };
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Lookup("LoadPrincipals", parent.TConst, ex);
            }
        }

        private static async Task<ImdbTitleInfo> LoadPrincipalsAsync(SqliteConnection conn, ImdbTitleInfo parent, CancellationToken cancellationToken)
        {
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT p.nconst,p.ordering,p.category,p.job,p.characters, n.primaryName,n.birthYear,n.deathYear,n.primaryProfession,n.knownForTitles
                                    FROM title_principals p LEFT JOIN name_basics n ON n.nconst=p.nconst
                                    WHERE p.tconst=@id ORDER BY CAST(p.ordering AS INT)";
                cmd.Parameters.AddWithValue("@id", parent.TConst);
                await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var list = new List<ImdbPrincipal>();
                while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var name = new ImdbNameInfo(
                        r.IsDBNull(0) ? "" : r.GetString(0),
                        r.IsDBNull(5) ? null : r.GetString(5),
                        r.IsDBNull(6) ? null : r.GetString(6),
                        r.IsDBNull(7) ? null : r.GetString(7),
                        r.IsDBNull(8) ? null : r.GetString(8),
                        r.IsDBNull(9) ? null : r.GetString(9));
                    var principal = new ImdbPrincipal(name,
                        r.IsDBNull(2) ? null : r.GetString(2),
                        r.IsDBNull(3) ? null : r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4),
                        r.IsDBNull(1) ? null : r.GetString(1));
                    list.Add(principal);
                }
                if (list.Count == 0) return parent;
                return parent with { Principals = list };
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Lookup("LoadPrincipalsAsync", parent.TConst, ex);
            }
        }

        private static bool HasEpisodeTable(SqliteConnection conn)
        {
            var val = _hasEpisodeTable; if (val.HasValue) return val.Value;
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
            var val = _hasRatingsTable; if (val.HasValue) return val.Value;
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

        private static bool HasPrincipalsTable(SqliteConnection conn)
        {
            var val = _hasPrincipalsTable; if (val.HasValue) return val.Value;
            lock (_configLock)
            {
                if (_hasPrincipalsTable.HasValue) return _hasPrincipalsTable.Value;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='title_principals' LIMIT 1";
                var found = cmd.ExecuteScalar() != null;
                _hasPrincipalsTable = found;
                return found;
            }
        }

        private static bool HasNameBasicsTable(SqliteConnection conn)
        {
            var val = _hasNameBasicsTable; if (val.HasValue) return val.Value;
            lock (_configLock)
            {
                if (_hasNameBasicsTable.HasValue) return _hasNameBasicsTable.Value;
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='name_basics' LIMIT 1";
                var found = cmd.ExecuteScalar() != null;
                _hasNameBasicsTable = found;
                return found;
            }
        }

        private static IReadOnlyList<string> ExecuteTitleSubstringSearch(string pattern)
        {
            var list = new List<string>();
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT tconst FROM title_basics
                              WHERE (primaryTitle LIKE @p ESCAPE '\' COLLATE NOCASE
                                     OR originalTitle LIKE @p ESCAPE '\' COLLATE NOCASE)
                              ORDER BY tconst";
            cmd.Parameters.AddWithValue("@p", pattern);
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }

        // Test support --------------------------------------------------------------
        public static void ResetForTests()
        {
            lock (_configLock)
            {
                _dbPath = null;
                _connectionString = null;
                _hasEpisodeTable = null;
                _hasRatingsTable = null;
                _hasPrincipalsTable = null;
                _hasNameBasicsTable = null;
                _episodeLoadingMode = EpisodeLoadingMode.Auto;
            }
            ClearCache();
            Interlocked.Exchange(ref _cacheHits, 0);
            Interlocked.Exchange(ref _cacheMisses, 0);
        }

        public static void CreateIndexes()
        {
            EnsureConfigured();
            if (_dbPath == null) throw new ImdbNotConfiguredException("Database path not configured");
            try
            {
                var builder = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadWrite, // need write access to create indexes
                    Cache = SqliteCacheMode.Shared
                };
                using var conn = new SqliteConnection(builder.ToString());
                conn.Open();
                using var tx = conn.BeginTransaction();
                var commands = new[]
                {
                    // Existing indexes
                    "CREATE INDEX IF NOT EXISTS idx_title_basics_tconst_primaryTitle_titleType ON title_basics (tconst, primaryTitle, titleType)",
                    "CREATE INDEX IF NOT EXISTS idx_title_basics_tconst_primaryTitle ON title_basics (tconst, primaryTitle)",
                    "CREATE INDEX IF NOT EXISTS idx_title_episode_tconst_parentTconst ON title_episode (tconst, parentTconst)",
                    // Additional indexes to speed principals/name lookups
                    "CREATE INDEX IF NOT EXISTS idx_title_principals_tconst_nconst ON title_principals (tconst, nconst)",
                    "CREATE INDEX IF NOT EXISTS idx_name_basics_primaryName ON name_basics (primaryName)"
                };
                foreach (var sql in commands)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            catch (SqliteException ex)
            {
                throw ImdbDataException.Query("CreateIndexes", null, ex);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Exceptions & data contracts
    // -------------------------------------------------------------------------
    public class ImdbException : Exception { public ImdbException(string message, Exception? inner = null) : base(message, inner) { } }
    public sealed class ImdbNotConfiguredException : InvalidOperationException { public ImdbNotConfiguredException(string message) : base(message) { } }
    public sealed class ImdbDataException : ImdbException
    {
        public string Operation { get; }
        public string? TConst { get; }
        public int SqliteErrorCode { get; }
        private ImdbDataException(string op, string? tconst, SqliteException inner)
            : base($"IMDB data error during {op}{(tconst is null ? string.Empty : $" for '{tconst}'")}: {inner.Message}", inner)
        { Operation = op; TConst = tconst; SqliteErrorCode = inner.SqliteErrorCode; }
        public static ImdbDataException Lookup(string op, string? tconst, SqliteException ex) => new(op, tconst, ex);
        public static ImdbDataException Query(string op, string? tconst, SqliteException ex) => new(op, tconst, ex);
    }

    public enum EpisodeLoadingMode { Auto, Lazy }

    public sealed record ImdbTitleInfo(
        string TConst,
        string? PrimaryTitle,
        string? OriginalTitle,
        string? TitleType,
        string? AverageRating,
        string? NumVotes,
        bool IsMissing = false,
        bool EpisodesLoaded = true,
        bool PrincipalsLoaded = true)
    {
        // legacy aliases (kept for backward compatibility)
        public string? averageRating => AverageRating;
        public string? numVotes => NumVotes;
        public IReadOnlyList<ImdbEpisode> Episodes { get; init; } = Array.Empty<ImdbEpisode>();
        public IReadOnlyList<ImdbPrincipal> Principals { get; init; } = Array.Empty<ImdbPrincipal>();
    }

    public sealed record ImdbEpisode(ImdbTitleInfo Data, string? SeasonNumber, string? EpisodeNumber);

    public sealed record ImdbNameInfo(string NConst, string? PrimaryName, string? BirthYear, string? DeathYear, string? PrimaryProfession, string? KnownForTitles);

    public sealed record ImdbPrincipal(ImdbNameInfo Person, string? Category, string? Job, string? Characters, string? Ordering);

    public readonly record struct ImdbCacheStats(int TotalEntries, int PositiveEntries, int NegativeEntries, int? MaxEntries, long CacheHits, long CacheMisses);
}
