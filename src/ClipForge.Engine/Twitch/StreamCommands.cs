using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;

namespace ClipForge.Engine.Twitch;

/// <summary>What the buttons of a stream do (WATCH-2, WIN-5). Its recording may be in the queue already or not.</summary>
public static class StreamCommands
{
    /// <param name="stream">The number of its row in the table of streams.</param>
    /// <returns>False: the stream is not in the state of this button any more, nothing changed.</returns>
    public static bool Do(Database database, long stream, ScreenAction what) => database.Write(transaction =>
    {
        var now = database.Clock.GetUtcNow();
        if (WatchedStream.Read(database.Connection).Find(s => s.Id == stream) is not { } row)
            return false;
        switch (what)
        {
            case ScreenAction.CheckAgain when row is { State: StreamState.NoRecording or StreamState.NotReady, Cancelled: false }:
                Save(row.Waiting(now) with { Rejected = 0 });
                return true;
            case ScreenAction.ProcessAnyway when row is { State: StreamState.Skipped, RecordingId: { } id }:
                Channel.AddRecording(transaction, database.Clock, row.ChannelId, id, "короткая запись поставлена пользователем", row.Title);
                Save(row with { State = StreamState.Queued, AfterRestore = false });
                return true;
            case ScreenAction.DoNotProcess when row is { State: StreamState.Live or StreamState.WaitsForRecording or StreamState.NotReady, Cancelled: false }:
                if (row.RecordingId is not { } known)
                {
                    Save(row with { Cancelled = true });
                    return true;
                }

                Channel.AddRecording(transaction, database.Clock, row.ChannelId, known, title: row.Title);
                Queue.Cancel(transaction, database, known);
                return true;
            case ScreenAction.Requeue when row.Cancelled:
                Save(row.Waiting(now) with { EndedAt = row.EndedAt ?? now, Rejected = 0, Cancelled = false, AfterRestore = false });
                return true;
            default:
                return false;
        }

        void Save(WatchedStream after) => WatchedStream.Change(transaction, database.Clock, stream, _ => after);
    });
}
