using Microsoft.Data.Sqlite;
using FluentAssertions.Execution;

namespace IMDBStatic.TESTS;

public class ImdbInMemoryTests
{
    private static SqliteConnection CreateInMemoryDb()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        return conn;
    }

    [Fact]
    public void MapNameBasics_Works()
    {
        using var conn = CreateInMemoryDb();
        conn.ExecuteNonQuery("CREATE TABLE name_basics (nconst TEXT, primaryName TEXT, birthYear TEXT, deathYear TEXT, primaryProfession TEXT, knownForTitles TEXT);");
        conn.ExecuteNonQuery("INSERT INTO name_basics VALUES ('nm0000001','Primary','1970','\\N','dir,writer','tt0000001,tt0000002');");
        var item = ImdbOrm.Query(conn, "SELECT * FROM name_basics", ImdbOrm.MapNameBasics).Single();
        item.NConst.Should().Be("nm0000001");
        item.PrimaryName.Should().Be("Primary");
    }

    [Fact]
    public void MapTitleRatings_Works()
    {
        using var conn = CreateInMemoryDb();
        conn.ExecuteNonQuery("CREATE TABLE title_ratings (tconst TEXT, averageRating TEXT, numVotes TEXT);");
        conn.ExecuteNonQuery("INSERT INTO title_ratings VALUES ('tt123','8.5','1000');");
        var r = ImdbOrm.Query(conn, "SELECT * FROM title_ratings", ImdbOrm.MapTitleRatings).Single();
        using (new AssertionScope())
        {
            r.TConst.Should().Be("tt123");
            r.AverageRating.Should().Be("8.5");
            r.NumVotes.Should().Be("1000");
        }
    }

    [Fact]
    public void Query_GenericParameterBinding_Works()
    {
        using var conn = CreateInMemoryDb();
        conn.ExecuteNonQuery("CREATE TABLE title_basics (tconst TEXT, titleType TEXT, primaryTitle TEXT, originalTitle TEXT, isAdult TEXT, startYear TEXT, endYear TEXT, runtimeMinutes TEXT, genres TEXT);");
        conn.ExecuteNonQuery("INSERT INTO title_basics VALUES ('tt1','tvSeries','Hello Show','Hello Show','0','2020','\\N','95','Drama');");
        var list = ImdbOrm.Query(conn, "SELECT * FROM title_basics WHERE tconst=@id", ImdbOrm.MapTitleBasics, ("@id", "tt1")).ToList();
        list.Should().ContainSingle();
        list[0].PrimaryTitle.Should().Be("Hello Show");
    }

    [Fact]
    public async Task Repository_GetTitle_WithPeople_Works()
    {
        using var conn = CreateInMemoryDb();
        conn.ExecuteNonQuery("CREATE TABLE title_basics (tconst TEXT, titleType TEXT, primaryTitle TEXT, originalTitle TEXT, isAdult TEXT, startYear TEXT, endYear TEXT, runtimeMinutes TEXT, genres TEXT);");
        conn.ExecuteNonQuery("CREATE TABLE title_ratings (tconst TEXT, averageRating TEXT, numVotes TEXT);");
        conn.ExecuteNonQuery("CREATE TABLE title_crew (tconst TEXT, directors TEXT, writers TEXT);");
        conn.ExecuteNonQuery("CREATE TABLE title_principals (tconst TEXT, ordering TEXT, nconst TEXT, category TEXT, job TEXT, characters TEXT);");
        conn.ExecuteNonQuery("CREATE TABLE name_basics (nconst TEXT, primaryName TEXT, birthYear TEXT, deathYear TEXT, primaryProfession TEXT, knownForTitles TEXT);");
        conn.ExecuteNonQuery("INSERT INTO title_basics VALUES ('tt1','movie','Hello','Hello','0','2020','\\N','95','Drama');");
        conn.ExecuteNonQuery("INSERT INTO title_ratings VALUES ('tt1','8.0','10');");
        conn.ExecuteNonQuery("INSERT INTO title_principals VALUES ('tt1','1','nm1','actor','','');");
        conn.ExecuteNonQuery("INSERT INTO name_basics VALUES ('nm1','Actor One','1980','','actor','tt1');");
        var tempPath = Path.GetTempFileName();
        conn.BackupTo(tempPath);
        await using var repo = await ImdbRepository.OpenAsync(tempPath);
        var aggregate = await repo.GetTitleAsync("tt1", includePeopleNames: true, includeCrew:false, includeAkas:false, includePrincipals:true, includeRatings:true, includeEpisodes:false);
        aggregate.Should().NotBeNull();
        using (new AssertionScope())
        {
            aggregate!.Basics.PrimaryTitle.Should().Be("Hello");
            aggregate.Ratings!.AverageRating.Should().Be("8.0");
            aggregate.PeoplePrimaryNames.Should().ContainKey("nm1");
        }
    }

    [Fact]
    public async Task Repository_GetEpisodes_Stream_Works()
    {
        using var conn = CreateInMemoryDb();
        conn.ExecuteNonQuery("CREATE TABLE title_basics (tconst TEXT, titleType TEXT, primaryTitle TEXT, originalTitle TEXT, isAdult TEXT, startYear TEXT, endYear TEXT, runtimeMinutes TEXT, genres TEXT);");
        conn.ExecuteNonQuery("CREATE TABLE title_episode (tconst TEXT, parentTconst TEXT, seasonNumber TEXT, episodeNumber TEXT);");
        conn.ExecuteNonQuery("INSERT INTO title_basics VALUES ('ttSeries','tvSeries','Series Title','Series Title','0','2020','\\N','','Drama');");
        conn.ExecuteNonQuery("INSERT INTO title_basics VALUES ('ttE1','tvEpisode','Ep1','Ep1','0','2020','\\N','','Drama');");
        conn.ExecuteNonQuery("INSERT INTO title_basics VALUES ('ttE2','tvEpisode','Ep2','Ep2','0','2020','\\N','','Drama');");
        conn.ExecuteNonQuery("INSERT INTO title_episode VALUES ('ttE1','ttSeries','1','1');");
        conn.ExecuteNonQuery("INSERT INTO title_episode VALUES ('ttE2','ttSeries','1','2');");
        var tempPath = Path.GetTempFileName();
        conn.BackupTo(tempPath);
        await using var repo = await ImdbRepository.OpenAsync(tempPath);
        var list = new List<(int season,int ep,string tconst,string? title)>();
        await foreach (var row in repo.GetEpisodesAsync("ttSeries")) list.Add(row);
        list.Should().HaveCount(2);
        list[0].season.Should().Be(1);
        list[0].title.Should().Be("Ep1");
        list[1].ep.Should().Be(2);
    }
}
