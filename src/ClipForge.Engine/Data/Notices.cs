using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>NOTE-1: the matters the user has already been told about; a restart does not repeat them.</summary>
public static class Notices
{
    private const string Seen = "seen chat ";

    public static HashSet<string> Read(SqliteConnection connection) =>
        [.. connection.Query($"SELECT matter FROM notices WHERE matter NOT LIKE '{Seen}%'", r => r.GetString(0))];

    /// <summary>NOTE-9: the recording at which the user said "Понятно" to the series without a chat; null: did not.</summary>
    public static string? SeenChat(SqliteConnection connection) =>
        connection.Scalar<string>($"SELECT substr(matter, {Seen.Length + 1}) FROM notices WHERE matter LIKE '{Seen}%'");

    /// <summary>The last one without a chat: whatever is added to its series is not told again.</summary>
    public static void SeeChat(SqliteTransaction transaction) => transaction.Connection!.Execute($"""
        DELETE FROM notices WHERE matter LIKE '{Seen}%';
        INSERT INTO notices (matter) SELECT '{Seen}' || id FROM recordings WHERE chat = 'none' ORDER BY added_at DESC, rowid DESC LIMIT 1;
        """);

    /// <summary>The whole set: a matter that is gone leaves it, so when it comes back it is a new one.</summary>
    public static void Write(SqliteTransaction transaction, IReadOnlySet<string> matters)
    {
        transaction.Connection!.Execute($"DELETE FROM notices WHERE matter NOT LIKE '{Seen}%'");
        foreach (var matter in matters)
            transaction.Connection!.Execute("INSERT INTO notices (matter) VALUES ($matter)", ("$matter", matter));
    }
}
