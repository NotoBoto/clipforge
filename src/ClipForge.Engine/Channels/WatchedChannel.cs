using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Channels;

/// <summary>What the watching and the window keep about a channel (WIN-7); the profile is apart.</summary>
/// <param name="TwitchId">WATCH-7: the number Twitch never changes; null: not known yet.</param>
/// <param name="Gone">WATCH-7: Twitch does not find the channel.</param>
/// <param name="SearchFrom">WATCH-3: streams that ended later are looked for; null: no bound yet.</param>
/// <param name="AfterRestore">WIN-8: what the search finds waits for the user.</param>
/// <param name="Scenes">CH-6: what the user marked, JSON; only for the window.</param>
/// <param name="Draft">CAM-12: the marking that is not saved yet, JSON.</param>
public sealed record WatchedChannel(string Id, string Name, bool Watched, string? TwitchId, bool Gone, DateTimeOffset? SearchFrom,
    bool AfterRestore, string? Scenes, string? Draft)
{
    public static List<WatchedChannel> Read(SqliteConnection connection) => connection.Query(
        "SELECT id, name, watched, twitch_id, gone, search_from, after_restore, scenes, draft FROM channels ORDER BY rowid",
        r => new WatchedChannel(r.GetString(0), r.GetString(1), r.GetBoolean(2), r.Text(3), r.GetBoolean(4), r.Time(5), r.GetBoolean(6),
            r.Text(7), r.Text(8)));

    /// <summary>
    /// Reads and writes in one transaction: the poll and the window change different fields. Not the name: it is in the profile too.
    /// Watching switched on or off goes to the journal (DB-6).
    /// </summary>
    public static void Change(SqliteTransaction transaction, TimeProvider clock, string id, Func<WatchedChannel, WatchedChannel> change)
    {
        var connection = transaction.Connection!;
        var before = Read(connection).Single(c => c.Id == id);
        var after = change(before);
        connection.Execute(
            """
            UPDATE channels SET watched = $watched, twitch_id = $twitch, gone = $gone, search_from = $from, after_restore = $restore,
                scenes = $scenes, draft = $draft WHERE id = $id
            """,
            ("$watched", after.Watched), ("$twitch", after.TwitchId), ("$gone", after.Gone), ("$from", Database.Stamp(after.SearchFrom)),
            ("$restore", after.AfterRestore), ("$scenes", after.Scenes), ("$draft", after.Draft), ("$id", id));
        if (before.Watched != after.Watched)
            Journal.Write(transaction, clock, new JournalEntry(Actor.User,
                after.Watched ? JournalEvent.ChannelWatched : JournalEvent.ChannelUnwatched,
                after.Watched ? "за каналом начали следить" : "за каналом перестали следить")
            {
                ChannelId = id,
            });
    }
}
