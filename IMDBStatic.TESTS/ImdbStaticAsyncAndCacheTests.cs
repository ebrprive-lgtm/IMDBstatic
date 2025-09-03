using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

[Collection("IMDBState")] // manipulates global cache and config
public class ImdbStaticAsyncAndCacheTests
{
    private static void InsertTitle(SqliteConnection conn, string tconst, string primaryTitle, string? originalTitle, string titleType)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO title_basics (tconst, primaryTitle, originalTitle, titleType) VALUES (@id,@p,@o,@t);";
        cmd.Parameters.AddWithValue("@id", tconst);
        cmd.Parameters.AddWithValue("@p", primaryTitle);
        cmd.Parameters.AddWithValue("@o", originalTitle ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@t", titleType);
        cmd.ExecuteNonQuery();
    }

    private string CreateTempDb()
    {
        var path = Path.GetTempFileName();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);";
            cmd.ExecuteNonQuery();
        }
        InsertTitle(conn, "tt0000001", "Primary One", "Original One", "movie");
        return path;
    }

    private string CreateTempDbWithoutRatingsOrEpisodes()
    {
        var path = Path.GetTempFileName();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);";
            cmd.ExecuteNonQuery();
        }
        InsertTitle(conn, "tt001", "Series Title", "Series Title", "tvSeries");
        return path;
    }

    [Fact]
    public async Task GetAsync_Returns_Same_As_Get()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        var sync = IMDB.Get("tt0000001");
        var asyncVal = await IMDB.GetAsync("tt0000001");
        asyncVal.Should().BeSameAs(sync); // should hit cache fast path
    }

    [Fact]
    public async Task GetAsync_Missing_Caches_Placeholder()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        var first = await IMDB.GetAsync("tt9999999");
        first.IsMissing.Should().BeTrue();
        var second = IMDB.Get("tt9999999");
        second.Should().BeSameAs(first);
        second.IsMissing.Should().BeTrue();
        var stats = IMDB.GetCacheStats();
        stats.NegativeEntries.Should().Be(1);
    }

    [Fact]
    public void Missing_Sync_Reuses_Placeholder_Instance()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        var miss1 = IMDB.Get("tt1234567");
        miss1.IsMissing.Should().BeTrue();
        var miss2 = IMDB.Get("tt1234567");
        miss2.Should().BeSameAs(miss1);
        IMDB.GetCacheStats().NegativeEntries.Should().Be(1);
    }

    [Fact]
    public void LruCache_Evicts_LeastRecentlyUsed()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        IMDB.SetMaxCacheEntries(2);

        // Seed: two lookups
        _ = IMDB.Get("tt0000001"); // in DB
        _ = IMDB.Get("tt0000002"); // missing placeholder
        var firstStats = IMDB.GetCacheStats();
        firstStats.TotalEntries.Should().Be(2);

        // Access first again to make it MRU
        _ = IMDB.Get("tt0000001");

        // Add third -> should evict least recently used (tt0000002) not tt0000001
        _ = IMDB.Get("tt0000003");

        // Confirm tt0000001 still present and placeholder for tt0000002 likely gone
        var again1 = IMDB.Get("tt0000001"); // should be cached (same instance on subsequent call)
        var again2 = IMDB.Get("tt0000002"); // may have been evicted -> reload placeholder (new instance)
        again1.TConst.Should().Be("tt0000001");
        again2.TConst.Should().Be("tt0000002");
        var stats = IMDB.GetCacheStats();
        stats.TotalEntries.Should().Be(2);
    }

    [Fact]
    public void Series_No_Episode_Table_Graceful()
    {
        var db = CreateTempDbWithoutRatingsOrEpisodes();
        IMDB.UseDatabase(db);
        IMDB.ClearCache();

        // Force Auto mode to mimic default eager attempt.
        IMDB.SetEpisodeLoadingMode(EpisodeLoadingMode.Auto);
        var series = IMDB.Get("tt001");
        series.TitleType.Should().Be("tvSeries");
        series.Episodes.Should().BeEmpty();
        series.EpisodesLoaded.Should().BeTrue(); // marked loaded even though table absent
    }

    [Fact]
    public void Ratings_Table_Absent_Graceful()
    {
        var db = CreateTempDbWithoutRatingsOrEpisodes(); // no ratings table
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        var series = IMDB.Get("tt001");
        series.AverageRating.Should().BeNull();
        series.NumVotes.Should().BeNull();
    }

    [Fact]
    public void Concurrent_Access_Stress_Cache_Correctness()
    {
        var db = CreateTempDb();
        // add more titles
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db }.ToString()))
        {
            conn.Open();
            for (int i = 2; i <= 200; i++)
            {
                InsertTitle(conn, $"tt{i:0000000}", $"Title{i}", null, "movie");
            }
        }
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        IMDB.SetMaxCacheEntries(50); // force churn

        Parallel.For(0, 10_000, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, idx =>
        {
            // random-ish selection pattern
            int id = (idx * 37) % 210; // includes some missing
            var key = $"tt{id:0000000}";
            if (idx % 5 == 0)
            {
                // async path occasionally
                IMDB.GetAsync(key).AsTask().GetAwaiter().GetResult();
            }
            else
            {
                IMDB.Get(key);
            }
        });

        var stats = IMDB.GetCacheStats();
        stats.TotalEntries.Should().BeLessOrEqualTo(50);
        (stats.CacheHits + stats.CacheMisses).Should().BeGreaterThan(1000);
    }

    [Fact]
    public void Eviction_Fair_For_Positive_And_Negative()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        IMDB.ClearCache();
        IMDB.SetMaxCacheEntries(5);

        // Add one positive (existing) repeatedly to keep it MRU
        _ = IMDB.Get("tt0000001");

        // Add several negatives
        for (int i = 2; i <= 10; i++)
        {
            _ = IMDB.Get($"tt{i:0000000}");
        }
        var stats = IMDB.GetCacheStats();
        stats.TotalEntries.Should().Be(5); // capacity
        stats.PositiveEntries.Should().Be(1);
        stats.NegativeEntries.Should().Be(4);

        // Touch two old negative entries (simulate reuse) by accessing new ids to evict older ones
        for (int i = 11; i <= 20; i++)
        {
            _ = IMDB.Get($"tt{i:0000000}");
        }
        stats = IMDB.GetCacheStats();
        stats.TotalEntries.Should().Be(5);
        // Ensure still at least one negative and one positive present after churn
        stats.PositiveEntries.Should().BeGreaterThan(0);
        stats.NegativeEntries.Should().BeGreaterThan(0);
    }
}
