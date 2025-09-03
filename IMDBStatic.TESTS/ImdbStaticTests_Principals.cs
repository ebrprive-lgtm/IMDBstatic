using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

[Collection("IMDBState")] // serialized due to global static state in IMDB
public class ImdbStaticPrincipalsTests
{
    public ImdbStaticPrincipalsTests()
    {
        IMDB.ResetForTests();
    }

    private string CreateDbWithPrincipals()
    {
        var path = Path.GetTempFileName();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE title_basics (tconst TEXT PRIMARY KEY, primaryTitle TEXT, originalTitle TEXT, titleType TEXT);
CREATE TABLE name_basics (nconst TEXT PRIMARY KEY, primaryName TEXT, birthYear TEXT, deathYear TEXT, primaryProfession TEXT, knownForTitles TEXT);
CREATE TABLE title_principals (tconst TEXT, ordering TEXT, nconst TEXT, category TEXT, job TEXT, characters TEXT);";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            // characters stored as raw text (example JSON array style) - quotes doubled for SQL literal
            cmd.CommandText = @"INSERT INTO title_basics VALUES ('tt9000001','Some Movie','Some Movie','movie');
INSERT INTO name_basics VALUES ('nm0001','Actor One','1970',NULL,'actor','tt9000001');
INSERT INTO name_basics VALUES ('nm0002','Director Two','1960',NULL,'director','tt9000001');
INSERT INTO title_principals VALUES ('tt9000001','1','nm0002','director',NULL,NULL);
INSERT INTO title_principals VALUES ('tt9000001','2','nm0001','actor',NULL,'[""Hero""]');";
            cmd.ExecuteNonQuery();
        }
        return path;
    }

    private string CreateDbWithoutPrincipals()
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
            cmd.CommandText = "INSERT INTO title_basics VALUES ('tt9100001','Lonely Movie','Lonely Movie','movie');";
            cmd.ExecuteNonQuery();
        }
        return path;
    }

    [Fact]
    public void Principals_Lazy_Loading_Works()
    {
        var db = CreateDbWithPrincipals();
        try
        {
            IMDB.UseDatabase(db);
            var initial = IMDB.Get("tt9000001");
            initial.PrincipalsLoaded.Should().BeFalse();
            initial.Principals.Should().BeEmpty();

            var ensured = IMDB.EnsurePrincipals("tt9000001");
            ensured.PrincipalsLoaded.Should().BeTrue();
            ensured.Principals.Should().HaveCount(2);
            // ordering preserved (1 director, 2 actor)
            ensured.Principals[0].Person.PrimaryName.Should().Be("Director Two");
            ensured.Principals[0].Category.Should().Be("director");
            ensured.Principals[1].Person.PrimaryName.Should().Be("Actor One");
            ensured.Principals[1].Category.Should().Be("actor");
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }

    [Fact]
    public void EnsurePrincipals_Idempotent_Returns_Same_Instance()
    {
        var db = CreateDbWithPrincipals();
        try
        {
            IMDB.UseDatabase(db);
            var ensured1 = IMDB.EnsurePrincipals("tt9000001");
            var ensured2 = IMDB.EnsurePrincipals("tt9000001");
            ensured2.Should().BeSameAs(ensured1);
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }

    [Fact]
    public void EnsurePrincipals_NoTables_Graceful()
    {
        var db = CreateDbWithoutPrincipals();
        try
        {
            IMDB.UseDatabase(db);
            var info = IMDB.Get("tt9100001");
            info.PrincipalsLoaded.Should().BeFalse();
            var ensured = IMDB.EnsurePrincipals("tt9100001");
            ensured.PrincipalsLoaded.Should().BeTrue();
            ensured.Principals.Should().BeEmpty();
        }
        finally
        {
            try { File.Delete(db); } catch { }
        }
    }
}
