using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;
/// <summary>
/// Opens a shared SQLite connection to the live IMDB database for all tests in a class.
/// Requires LiveDbFactAttribute (or manual file existence check) to ensure the file exists.
/// </summary>
public sealed class LiveDbFixture : IAsyncLifetime
{
    public SqliteConnection? Connection { get; private set; }
    public string DatabasePath => LiveDbFactAttribute.Path;

    public async Task InitializeAsync()
    {
        // File existence already validated by LiveDbFact; still guard for safety.
        if (!File.Exists(DatabasePath)) return;
        Connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
        await Connection.OpenAsync();
    }

    public async Task DisposeAsync()
    {
        if (Connection != null)
        {
            await Connection.DisposeAsync();
            Connection = null;
        }
    }
}
