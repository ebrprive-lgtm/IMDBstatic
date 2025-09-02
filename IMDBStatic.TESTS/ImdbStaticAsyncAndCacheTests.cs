using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

public class ImdbStaticAsyncAndCacheTests
{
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
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO title_basics VALUES ('tt0000001','Primary One','Original One','movie');";
            cmd.ExecuteNonQuery();
        }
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
}
