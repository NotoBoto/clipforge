using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>NOTE-1: the matters the user has already been told about; a restart does not repeat them.</summary>
public static class Notices
{
    public static HashSet<string> Read(SqliteConnection connection) =>
        [.. connection.Query("SELECT matter FROM notices", r => r.GetString(0))];

    /// <summary>The whole set: a matter that is gone leaves it, so when it comes back it is a new one.</summary>
    public static void Write(SqliteTransaction transaction, IReadOnlySet<string> matters)
    {
        transaction.Connection!.Execute("DELETE FROM notices");
        foreach (var matter in matters)
            transaction.Connection!.Execute("INSERT INTO notices (matter) VALUES ($matter)", ("$matter", matter));
    }
}
