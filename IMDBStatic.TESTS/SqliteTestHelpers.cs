using Microsoft.Data.Sqlite;

namespace IMDBStatic.TESTS;

internal static class SqliteTestHelpers
{
    public static void ExecuteNonQuery(this SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static void BackupTo(this SqliteConnection source, string filePath)
    {
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = filePath }.ToString());
        dest.Open();
        source.BackupDatabase(dest);
    }
}
