using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;

namespace ClipForge.Engine.Screens.State;

/// <param name="StartedAt">When the stream began; null: not asked yet.</param>
/// <param name="LengthS">The length of the stream; null: not asked yet.</param>
public sealed record RecordingItem(RecordingRow Row, string Channel, DateTimeOffset AddedAt, DateTimeOffset? StartedAt, double? LengthS);

/// <summary>The recordings, in the order they were added.</summary>
public sealed record RecordingsState(IReadOnlyList<RecordingItem> Items)
{
    /// <summary>One moment of the base, whatever the loop writes meanwhile.</summary>
    public static RecordingsState Read(Database database)
    {
        using var snapshot = database.Connection.BeginTransaction(deferred: true);
        var rows = Queue.Read(database).ToDictionary(r => r.Id);
        return new(database.Connection.Query(
            """
            SELECT r.id, c.name, r.added_at, r.stream_started_at, r.length_s FROM recordings r JOIN channels c ON c.id = r.channel_id
            ORDER BY r.added_at, r.rowid
            """,
            r => new RecordingItem(rows[r.GetString(0)], r.GetString(1), r.GetDateTimeOffset(2), r.IsDBNull(3) ? null : r.GetDateTimeOffset(3),
                r.IsDBNull(4) ? null : r.GetDouble(4))));
    }
}
