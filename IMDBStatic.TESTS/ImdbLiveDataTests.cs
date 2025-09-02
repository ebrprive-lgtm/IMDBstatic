using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

/// <summary>
/// Live DB integration tests (auto-skipped when DB not present via LiveDbFactAttribute + LiveDbFixture).
/// </summary>
public class ImdbLiveDataTests : IClassFixture<LiveDbFixture>
{
    private readonly SqliteConnection _conn;
    private const string AliasTconst = "tt0285333";
    private const string ExpectedAliasTitle = "Alias";

    public ImdbLiveDataTests(LiveDbFixture fx) => _conn = fx.Connection!; // fixture guarantees open connection when test executes

    [LiveDbFact]
    public void Title_For_Alias_TConst_Matches()
    {
        var title = GetPrimaryTitle(AliasTconst);
        title.Should().Be(ExpectedAliasTitle, "IMDB record {0} should map to {1}", AliasTconst, ExpectedAliasTitle);
    }

    private string? GetPrimaryTitle(string tconst)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT primaryTitle FROM title_basics WHERE tconst=@id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", tconst);
        return (string?)cmd.ExecuteScalar();
    }
}
