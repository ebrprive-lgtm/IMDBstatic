using Xunit;

namespace IMDBStatic.TESTS;
/// <summary>
/// Fact that auto-skips when the live IMDB SQLite database file is not present.
/// </summary>
public sealed class LiveDbFactAttribute : FactAttribute
{
    private const string LiveDbPath = @"F:\\Coding Projects\\IMDBStatic\\DataSet\\imdb.sqlite"; // keep in sync with tests

    public static string Path => LiveDbPath;

    public LiveDbFactAttribute()
    {
        if (!File.Exists(LiveDbPath))
        {
            Skip = $"Live IMDB database not found at '{LiveDbPath}'.";
        }
    }
}
