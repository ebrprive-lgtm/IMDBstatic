using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

[Collection("IMDBState")] // serialize due to IMDB.ResetForTests + global static mutations
public class ImdbStaticTests
{
    public ImdbStaticTests()
    {
        // Ensure clean static state before each test instance
        IMDB.ResetForTests();
    }

    private string CreateTempDb()
    {
        var path = Path.GetTempFileName();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);
                                CREATE TABLE title_ratings (tconst TEXT PRIMARY KEY, averageRating TEXT, numVotes TEXT);";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO title_basics VALUES ('tt0000001','Primary One','Original One','movie');";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO title_ratings VALUES ('tt0000001','7.1','1234');";
            cmd.ExecuteNonQuery();
        }
        return path;
    }

    [Fact]
    public void UseDatabase_InvalidPath_Throws()
    {
        Action act = () => IMDB.UseDatabase("Z:/does/not/exist/imdb.sqlite");
        act.Should().Throw<FileNotFoundException>();
    }

    [Fact]
    public void Get_Without_Config_Throws()
    {
        // isolate by not configuring; use reflection to reset private static fields changed by UseDatabase
        var type = typeof(IMDB);
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        type.GetField("_dbPath", flags)!.SetValue(null, null);
        type.GetField("_connectionString", flags)!.SetValue(null, null); // was left populated when running full suite
        // also clear caches to avoid incidental state (not strictly required but keeps isolation)
        type.GetMethod("ClearCache")!.Invoke(null, null);
        Action act = () => IMDB.Get("tt0000001");
        act.Should().Throw<InvalidOperationException>().WithMessage("*UseDatabase*");
    }

    [Fact]
    public void Get_Returns_Cached_Instance_On_Second_Call()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        var first = IMDB.Get("tt0000001");
        var second = IMDB.Get("tt0000001");
        first.Should().BeSameAs(second, "results should be cached");
    }

    [Fact]
    public void Get_Returns_Data_Including_Rating()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        var info = IMDB.Get("tt0000001");
        using (new FluentAssertions.Execution.AssertionScope())
        {
            info.TConst.Should().Be("tt0000001");
            info.PrimaryTitle.Should().Be("Primary One");
            info.averageRating.Should().Be("7.1");
            info.numVotes.Should().Be("1234");
        }
    }

    [Fact]
    public void Get_Returns_Empty_Object_When_Missing()
    {
        var db = CreateTempDb();
        IMDB.UseDatabase(db);
        var info = IMDB.Get("tt9999999");
        info.TConst.Should().Be("tt9999999");
        info.PrimaryTitle.Should().BeNull();
        info.averageRating.Should().BeNull();
    }


    [Fact]
    public void Get_Series_Includes_Episodes()
    {
        // Arrange: create DB with series + two episodes
        var path = Path.GetTempFileName();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);
CREATE TABLE title_ratings (tconst TEXT PRIMARY KEY, averageRating TEXT, numVotes TEXT);
CREATE TABLE title_episode (tconst TEXT, parentTconst TEXT, seasonNumber TEXT, episodeNumber TEXT);";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO title_basics VALUES ('tt00001','Series Title','Series Title','tvSeries');
INSERT INTO title_basics VALUES ('tt0010','Ep1','Ep1','tvEpisode');
INSERT INTO title_basics VALUES ('tt0011','Ep2','Ep2','tvEpisode');
INSERT INTO title_episode VALUES ('tt0010','tt00001','1','1');
INSERT INTO title_episode VALUES ('tt0011','tt00001','1','2');";
                cmd.ExecuteNonQuery();
            }
        }

        try
        {
            IMDB.UseDatabase(path);

            // Act
            var series = IMDB.Get("tt00001");

            // Assert
            series.TConst.Should().Be("tt00001");
            series.Episodes.Should().HaveCount(2);
            series.Episodes[0].Data.TConst.Should().Be("tt0010");
            series.Episodes[1].Data.TConst.Should().Be("tt0011");
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void LazyLoading_Series_Has_No_Episodes_Until_Ensured()
    {
        // Arrange
        var path = Path.GetTempFileName();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);
CREATE TABLE title_episode (tconst TEXT, parentTconst TEXT, seasonNumber TEXT, episodeNumber TEXT);";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                // Use numeric-only tconst values to satisfy validation (tt + digits)
                cmd.CommandText = @"INSERT INTO title_basics VALUES ('tt1000001','Series Title','Series Title','tvSeries');
INSERT INTO title_basics VALUES ('tt1000010','Ep1','Ep1','tvEpisode');
INSERT INTO title_basics VALUES ('tt1000011','Ep2','Ep2','tvEpisode');
INSERT INTO title_episode VALUES ('tt1000010','tt1000001','1','1');
INSERT INTO title_episode VALUES ('tt1000011','tt1000001','1','2');";
                cmd.ExecuteNonQuery();
            }
        }

        var originalMode = typeof(IMDB).GetField("_episodeLoadingMode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null);
        try
        {
            IMDB.SetEpisodeLoadingMode(EpisodeLoadingMode.Lazy);
            IMDB.UseDatabase(path);

            // Initial get should not include episodes
            var series = IMDB.Get("tt1000001");
            series.Episodes.Should().BeEmpty("lazy mode defers episode loading");
            series.EpisodesLoaded.Should().BeFalse();

            // EnsureEpisodes should populate
            var updated = IMDB.EnsureEpisodes("tt1000001");
            updated.Episodes.Should().HaveCount(2);
            updated.EpisodesLoaded.Should().BeTrue();
            updated.Episodes[0].Data.TConst.Should().Be("tt1000010");
            updated.Episodes[1].Data.TConst.Should().Be("tt1000011");
        }
        finally
        {
            // restore previous mode to avoid affecting other tests
            IMDB.SetEpisodeLoadingMode((EpisodeLoadingMode)originalMode!);
            try { System.IO.File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void SearchTitles_Returns_Substring_Matches()
    {
        var path = Path.GetTempFileName();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"INSERT INTO title_basics VALUES ('ttA1','The Great Escape','The Great Escape','movie');
INSERT INTO title_basics VALUES ('ttB2','Great Expectations','Great Expectations','movie');
INSERT INTO title_basics VALUES ('ttC3','Small Things','Small Things','movie');";
                cmd.ExecuteNonQuery();
            }
        }
        IMDB.UseDatabase(path);
        var matches = IMDB.SearchTitles("great");
        matches.Should().BeEquivalentTo(new[] { "ttA1", "ttB2" });
        try { System.IO.File.Delete(path); } catch { }
    }
}
