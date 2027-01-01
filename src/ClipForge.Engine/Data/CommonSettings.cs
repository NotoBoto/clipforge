using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Data;

/// <summary>WIN-7: the settings of the window, one row for the whole program.</summary>
/// <param name="Paused">WIN-2.</param>
/// <param name="MaxLength">SET-5: the longest clip, seconds.</param>
/// <param name="RecordingsLimitGb">DISK-1; null: the user has not changed the default, <see cref="LimitGb"/> has it.</param>
/// <param name="Sound">SET-4.</param>
/// <param name="ClipSpeed">INB-5.</param>
public sealed record CommonSettings(bool Paused, int MaxLength, int? RecordingsLimitGb, bool Sound, double ClipSpeed = 1)
{
    public int LimitGb => RecordingsLimitGb ?? 200;

    public static CommonSettings Read(SqliteConnection connection) => connection.Query(
        "SELECT paused, max_length_s, recordings_limit_gb, sound, clip_speed FROM settings",
        r => new CommonSettings(r.GetBoolean(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.GetBoolean(3), r.GetDouble(4))).Single();

    /// <summary>Reads and writes in one transaction: the window and the loop change different fields. A new longest clip goes to the journal (DB-6).</summary>
    public static void Change(SqliteTransaction transaction, TimeProvider clock, Func<CommonSettings, CommonSettings> change)
    {
        var connection = transaction.Connection!;
        var before = Read(connection);
        var after = change(before);
        connection.Execute(
            """
            UPDATE settings SET paused = $paused, max_length_s = $max, recordings_limit_gb = $limit, sound = $sound, clip_speed = $speed
            """,
            ("$paused", after.Paused), ("$max", after.MaxLength), ("$limit", after.RecordingsLimitGb), ("$sound", after.Sound), ("$speed", after.ClipSpeed));
        if (before.MaxLength != after.MaxLength)
            Journal.Write(transaction, clock, new JournalEntry(Actor.User, JournalEvent.MaxLengthChanged, "изменён общий максимум длины клипа")
            {
                Details = JsonSerializer.Serialize(new { before = before.MaxLength, after = after.MaxLength }, Journal.Json),
            });
    }
}
