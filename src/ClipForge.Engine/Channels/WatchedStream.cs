using System.Text.Json;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Channels;

/// <summary>WATCH-2. The names are stored in the base: a used one is never renamed.</summary>
public enum StreamState { Live, WaitsForRecording, Queued, NoRecording, Skipped, NotReady }

/// <summary>A row of the table of streams (WATCH-2): one for every recording, and at most one of a stream without a recording yet.</summary>
/// <param name="StreamId">The number Twitch gave the stream.</param>
public sealed record WatchedStream(string ChannelId, string StreamId, DateTimeOffset StartedAt, StreamState State)
{
    /// <summary>Of the row; given by the base.</summary>
    public long Id { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    /// <summary>Seconds, as the former check saw it.</summary>
    public double? LastLength { get; init; }
    /// <summary>How many downloaded files were not taken (SRC-3).</summary>
    public int Rejected { get; init; }
    public string? RecordingId { get; init; }
    /// <summary>When the hour of looking for the recording began.</summary>
    public DateTimeOffset? SearchSince { get; init; }
    /// <summary>When the day of waiting until the recording is ready began.</summary>
    public DateTimeOffset? WaitSince { get; init; }
    public bool WasNotReady { get; init; }
    /// <summary>WIN-8: its recording will wait for the user.</summary>
    public bool AfterRestore { get; init; }
    /// <summary>Cancelled by the user before the number of its recording was known.</summary>
    public bool Cancelled { get; init; }

    /// <summary>How long a recording is waited for until it is ready.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromDays(1);

    /// <summary>The program still asks Twitch about it.</summary>
    internal bool IsOpen => State is StreamState.Live or StreamState.WaitsForRecording && !Cancelled;

    /// <summary>Waits for its recording from the beginning: the hour and the day anew.</summary>
    internal WatchedStream Waiting(DateTimeOffset now) => this with { State = StreamState.WaitsForRecording, LastLength = null, SearchSince = now, WaitSince = now };

    public static List<WatchedStream> Read(SqliteConnection connection) => connection.Query(
        """
        SELECT id, channel_id, stream_id, started_at, state, title, ended_at, last_length_s, rejected, recording_id, search_since, wait_since,
            was_not_ready, after_restore, cancelled
        FROM streams ORDER BY id
        """,
        r => new WatchedStream(r.GetString(1), r.GetString(2), r.GetDateTimeOffset(3), Enum.Parse<StreamState>(r.GetString(4)))
        {
            Id = r.GetInt64(0),
            Title = r.Text(5),
            EndedAt = r.Time(6),
            LastLength = r.IsDBNull(7) ? null : r.GetDouble(7),
            Rejected = r.GetInt32(8),
            RecordingId = r.Text(9),
            SearchSince = r.Time(10),
            WaitSince = r.Time(11),
            WasNotReady = r.GetBoolean(12),
            AfterRestore = r.GetBoolean(13),
            Cancelled = r.GetBoolean(14),
        });

    /// <summary>The recordings that wait for a button of the window (STEP-11), in the queue or not yet.</summary>
    internal static HashSet<string?> NotReady(SqliteConnection connection) =>
        [.. Read(connection).Where(s => s is { State: StreamState.NotReady, Cancelled: false }).Select(s => s.RecordingId)];

    /// <returns>The number of the new row.</returns>
    public static long Add(SqliteTransaction transaction, WatchedStream stream) => transaction.Connection!.Scalar<long>(
        """
        INSERT INTO streams (channel_id, stream_id, started_at, state, title, ended_at, last_length_s, rejected, recording_id, search_since,
            wait_since, was_not_ready, after_restore, cancelled)
        VALUES ($channel, $stream, $started, $state, $title, $ended, $length, $rejected, $recording, $search, $wait, $not_ready, $restore, $cancelled)
        RETURNING id
        """, [("$channel", stream.ChannelId), ("$stream", stream.StreamId), .. Values(stream)]);

    /// <summary>
    /// Reads and writes in one transaction: the poll and the window change different fields. Not the channel and the number of the stream.
    /// The mark "cancelled", set or taken off, goes to the journal (DB-6).
    /// </summary>
    public static void Change(SqliteTransaction transaction, TimeProvider clock, long id, Func<WatchedStream, WatchedStream> change)
    {
        var connection = transaction.Connection!;
        var before = Read(connection).Single(s => s.Id == id);
        var after = change(before);
        connection.Execute(
            """
            UPDATE streams SET started_at = $started, state = $state, title = $title, ended_at = $ended, last_length_s = $length,
                rejected = $rejected, recording_id = $recording, search_since = $search, wait_since = $wait, was_not_ready = $not_ready,
                after_restore = $restore, cancelled = $cancelled WHERE id = $id
            """, [("$id", id), .. Values(after)]);
        if (before.Cancelled != after.Cancelled)
            Journal.Write(transaction, clock, new JournalEntry(Actor.User,
                after.Cancelled ? JournalEvent.RecordingCancelled : JournalEvent.RecordingRequeued,
                after.Cancelled ? "стрим отменён пользователем до появления записи" : "отмена стрима снята пользователем")
            {
                ChannelId = before.ChannelId,
                Details = JsonSerializer.Serialize(new { stream = before.StreamId }, Journal.Json),
            });
    }

    /// <summary>
    /// The user has put the recording of this row into the queue (`add`, WATCH-4, WATCH-5): from now on they are one, and the row is no
    /// longer cancelled (WATCH-2).
    /// </summary>
    internal static void PutByHand(SqliteTransaction transaction, TimeProvider clock, long id, string recording, string? title,
        StreamState state = StreamState.Queued, bool isLive = false)
    {
        var now = clock.GetUtcNow();
        Change(transaction, clock, id, r => r.Waiting(now) with
        {
            State = state,
            RecordingId = recording,
            Title = title ?? r.Title,
            EndedAt = r.EndedAt ?? (isLive ? null : now),
            Rejected = 0,
            Cancelled = false,
            AfterRestore = false,
        });
    }

    /// <summary>SRC-3 said "not ready": the recording goes back to waiting, or the waiting is over.</summary>
    /// <param name="downloaded">The file was downloaded and is not taken.</param>
    /// <returns>False: the recording has no stream in the table.</returns>
    internal static bool Return(SqliteTransaction transaction, TimeProvider clock, string recording, bool downloaded)
    {
        if (Read(transaction.Connection!).Find(s => s.RecordingId == recording) is not { } stream)
            return false;
        var now = clock.GetUtcNow();
        Change(transaction, clock, stream.Id, s =>
        {
            var rejected = s.Rejected + (downloaded ? 1 : 0);
            var isOver = rejected > 1 || now - (s.WaitSince ?? now) >= Patience;
            return s.Waiting(now) with
            {
                State = isOver ? StreamState.NotReady : StreamState.WaitsForRecording,
                WaitSince = s.WaitSince ?? now,
                Rejected = rejected,
                WasNotReady = s.WasNotReady || isOver,
            };
        });
        return true;
    }

    private const string NeverQueued = "(recording_id IS NULL OR recording_id NOT IN (SELECT id FROM recordings))";

    /// <summary>WATCH-7: the streams go to the channel that already has the new name.</summary>
    internal static void Move(SqliteTransaction transaction, string from, WatchedChannel to)
    {
        transaction.Connection!.Execute($"UPDATE streams SET channel_id = $to WHERE channel_id = $from AND {NeverQueued}", ("$to", to.Id), ("$from", from));
        if (!to.Watched)
            Drop(transaction, to.Id);
    }

    /// <summary>WATCH-6: the channel is not watched any more. A cancelled row stays: without it the same stream would be taken after "Watch".</summary>
    internal static void Drop(SqliteTransaction transaction, string channel) => transaction.Connection!.Execute(
        $"DELETE FROM streams WHERE channel_id = $id AND state IN ('Live', 'WaitsForRecording', 'NotReady') AND cancelled = 0 AND {NeverQueued}", ("$id", channel));

    private static (string, object?)[] Values(WatchedStream stream) =>
    [
        ("$started", Database.Stamp(stream.StartedAt)), ("$state", stream.State.ToString()), ("$title", stream.Title),
        ("$ended", Database.Stamp(stream.EndedAt)), ("$length", stream.LastLength), ("$rejected", stream.Rejected),
        ("$recording", stream.RecordingId), ("$search", Database.Stamp(stream.SearchSince)), ("$wait", Database.Stamp(stream.WaitSince)),
        ("$not_ready", stream.WasNotReady), ("$restore", stream.AfterRestore), ("$cancelled", stream.Cancelled),
    ];
}
