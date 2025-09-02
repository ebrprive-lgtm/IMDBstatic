using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

// Separate test class focused on season/episode metadata population
public class ImdbStaticSeasonEpisodeTests
{
    [Fact]
    public void Get_Series_Includes_Episodes_With_SeasonEpisodeNumbers()
    {
        // Arrange DB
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
                cmd.CommandText = @"INSERT INTO title_basics VALUES ('tt0001','Series Title','Series Title','tvSeries');
INSERT INTO title_basics VALUES ('tt0010','Ep1','Ep1','tvEpisode');
INSERT INTO title_basics VALUES ('tt0011','Ep2','Ep2','tvEpisode');
INSERT INTO title_episode VALUES ('tt0010','tt0001','1','1');
INSERT INTO title_episode VALUES ('tt0011','tt0001','2','5');"; // purposely different season/episode to verify capture
                cmd.ExecuteNonQuery();
            }
        }

        try
        {
            IMDB.UseDatabase(path);
            var series = IMDB.Get("tt0001");

            series.Episodes.Should().HaveCount(2);
            series.Episodes[0].Data.TConst.Should().Be("tt0010");
            series.Episodes[0].SeasonNumber.Should().Be("1");
            series.Episodes[0].EpisodeNumber.Should().Be("1");
            series.Episodes[1].Data.TConst.Should().Be("tt0011");
            series.Episodes[1].SeasonNumber.Should().Be("2");
            series.Episodes[1].EpisodeNumber.Should().Be("5");
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
