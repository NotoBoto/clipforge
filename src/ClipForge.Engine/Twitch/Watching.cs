using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens.State;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Twitch;

/// <summary>
/// WATCH-1, WATCH-2, WATCH-3, WATCH-7: once a minute asks Twitch about the watched channels, follows every stream to its recording and puts it
/// into the queue. A request that failed says nothing: the check is as if it had not been (WATCH-7, "we do not know").
/// </summary>
/// <param name="ask">A request of the API; <see cref="TwitchException"/>: no useful answer.</param>
/// <param name="queued">Something new is in the queue.</param>
internal sealed class Watching(DataFolder folder, Surroundings around, TechLog log, Func<string, CancellationToken, Task<JsonElement>> ask, Action queued)
{
    private const int PerRequest = 100, UntilGone = 60;
    internal const double Shortest = 600;
    internal static readonly TimeSpan Search = TimeSpan.FromHours(1);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1),
        Break = TimeSpan.FromMinutes(5); // a stream of ten minutes cannot pass unseen in a shorter one

    private readonly Dictionary<string, int> misses = []; // answers in a row without the channel (WATCH-7)
    private readonly Dictionary<long, int> late = []; // good checks after the day of waiting that did not find the recording ready
    private readonly Dictionary<string, Missed> searches = []; // of the streams that passed without the program; by the channel
    private readonly SemaphoreSlim retry = new(0);
    private string? trouble;
    private volatile LastLook? last;

    /// <param name="Live">The channels (our ids) that were live at the last good check.</param>
    internal sealed record LastLook(IReadOnlySet<string> Live, CheckResult Check);

    /// <summary>WATCH-3: a search goes on for an hour, then the bound of the channel moves to its beginning.</summary>
    /// <param name="From">The bound it looks from, as it is in the base.</param>
    /// <param name="SeenAt">The last good check of the channel.</param>
    private sealed record Missed(string? From, DateTimeOffset Began, DateTimeOffset SeenAt);

    /// <summary>Null: the first check has not ended yet.</summary>
    public LastLook? Last => last;

    /// <summary>OVR-1: Twitch has just accepted a key. After a failure the channels are checked at once and not in a minute.</summary>
    public void Retry()
    {
        if (last is null or { Check: CheckResult.Good })
            return;
        last = null;
        retry.Release();
    }

    /// <summary>Until the exit; does not wait for the queue and goes on during the pause.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            while (true)
            {
                await LookAsync(stop);
                await around.WaitAsync(Minute, retry, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    internal async Task LookAsync(CancellationToken stop)
    {
        try
        {
            using var database = Database.Open(folder, around.Clock);
            await CheckAsync(database, stop);
        }
        catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            last = new(last?.Live ?? new HashSet<string>(), (e as TwitchException)?.Check ?? CheckResult.Failed);
            Trouble(e);
        }
    }

    private async Task CheckAsync(Database database, CancellationToken stop)
    {
        // The clock was ahead and was set right: the bound, the hour and the day begin now, or they would last until that date.
        // WATCH-3: a channel without a bound is looked at for the first time, its old recordings are not taken.
        database.Write(_ => database.Connection.Execute("""
            UPDATE channels SET search_from = $now WHERE (search_from IS NULL OR search_from > $now) AND watched = 1;
            UPDATE streams SET ended_at = min(ended_at, $now), search_since = min(search_since, $now), wait_since = min(wait_since, $now)
            WHERE ended_at > $now OR search_since > $now OR wait_since > $now
            """, ("$now", database.Now())));
        var open = WatchedStream.Read(database.Connection).Where(s => s.IsOpen).Select(s => s.ChannelId).ToHashSet();
        var asked = WatchedChannel.Read(database.Connection).FindAll(c => c.Watched || open.Contains(c.Id));
        var users = new Dictionary<string, string>();
        Exception? failed = null;
        foreach (var some in asked.Chunk(PerRequest).ToList())
            await MeetAsync(some);
        var numbers = database.Write(t => Meet(t, [.. asked.Select(c => c.Id)], users));

        var live = new List<LiveStream>();
        foreach (var some in numbers.Values.Distinct().Chunk(PerRequest)) // without `first` only twenty are given
            live.AddRange(TwitchAnswer.Streams(await ask($"streams?first={PerRequest}&{string.Join('&', some.Select(n => $"user_id={n}"))}", stop)));
        database.Write(t => Follow(t, numbers, live));
        last = new(numbers.Where(n => live.Exists(s => s.UserId == n.Value)).Select(n => n.Key).ToHashSet(),
            failed is null || asked.Exists(c => c.Watched) ? CheckResult.Good : CheckResult.Failed); // refused were all the names

        var now = around.Clock.GetUtcNow();
        var followed = WatchedChannel.Read(database.Connection).FindAll(c => numbers.ContainsKey(c.Id));
        followed.ForEach(c => GoOn(c, now));
        foreach (var number in database.Write(t => WatchedStream.Read(t.Connection!).FindAll(s => IsWaiting(s) || MayHaveAnother(t, s, now))).Select(s => s.ChannelId)
            .Concat(followed.Where(c => SearchOf(c) is not null).Select(c => c.Id)).Select(c => numbers.GetValueOrDefault(c)).OfType<string>().Distinct().ToList())
            try
            {
                // shortcut: only the newest hundred, the log tells of a loss; read the further pages if a channel makes more recordings than that in one absence.
                var videos = TwitchAnswer.Videos(await ask($"videos?user_id={number}&type=archive&first={PerRequest}", stop));
                if (database.Write(t => Find(t, database, [.. numbers.Where(n => n.Value == number).Select(n => n.Key)], videos)))
                    queued();
            }
            catch (TwitchException e) // about one channel only: the others must not wait for it
            {
                failed = e;
            }

        Trouble(failed);

        // A name Twitch calls wrong spoils the whole request: the others are asked without it, and about it we do not know.
        async Task MeetAsync(WatchedChannel[] some)
        {
            try
            {
                foreach (var (id, login) in TwitchAnswer.Users(await ask("users?" + string.Join('&', some.Select(c => c.TwitchId is { } n ? $"id={n}" : $"login={c.Name}")), stop)))
                    users[id] = login;
            }
            catch (TwitchException e) when (e.Status == 400)
            {
                failed = e;
                if (some.Length == 1)
                    asked.Remove(some[0]);
                else
                    foreach (var half in some.Chunk((some.Length + 1) / 2))
                        await MeetAsync(half);
            }
        }
    }

    /// <summary>WATCH-3: the channel was looked at. The search begins anew after a start, a sleep, a lost connection and "Watch".</summary>
    private void GoOn(WatchedChannel channel, DateTimeOffset now)
    {
        if (misses.ContainsKey(channel.Id)) // WATCH-7: Twitch does not find it, the bound stays
            return;
        var from = Database.Stamp(channel.SearchFrom);
        var search = searches.GetValueOrDefault(channel.Id);
        if (search is null || (now - search.SeenAt).Duration() > Break || (from != search.From && from != Database.Stamp(search.Began)))
            search = new(from, now, now);
        searches[channel.Id] = search with { SeenAt = now };
    }

    /// <summary>Null: it has ended (the bound is where it began), or the bound was moved by a button and the next check begins another one.</summary>
    private Missed? SearchOf(WatchedChannel channel) =>
        channel is { Watched: true, Gone: false } && !misses.ContainsKey(channel.Id) && searches.GetValueOrDefault(channel.Id) is { } search
        && Database.Stamp(channel.SearchFrom) == search.From && search.From != Database.Stamp(search.Began) ? search : null;

    /// <summary>WATCH-2: for an hour after the end Twitch may still show a second recording of the same stream.</summary>
    private static bool MayHaveAnother(SqliteTransaction transaction, WatchedStream row, DateTimeOffset now) =>
        row is { State: StreamState.Queued or StreamState.Skipped, EndedAt: { } end } && now - end < Search && VideoOf(transaction, row) != Video.Cancelled;

    private static bool IsWaiting(WatchedStream row) => row is { State: StreamState.WaitsForRecording, Cancelled: false };

    /// <summary>WATCH-7: who the channels are now.</summary>
    /// <param name="users">The answer: the number and the name.</param>
    /// <returns>Our channel → its number at Twitch, of those whose streams are to be followed.</returns>
    private Dictionary<string, string> Meet(SqliteTransaction transaction, HashSet<string> asked, Dictionary<string, string> users)
    {
        // Again and again: a name may be let go by another rename of the same answer.
        List<WatchedChannel> all;
        while ((all = WatchedChannel.Read(transaction.Connection!)).Find(c => c.TwitchId is { } n && users.TryGetValue(n, out var name) && !all.Exists(o => o.Name == name)) is { } renamed)
            Channel.Rename(transaction, around.Clock, renamed.Id, users[renamed.TwitchId!]);

        var numbers = new Dictionary<string, string>();
        foreach (var channel in all)
        {
            var number = channel.TwitchId ?? users.FirstOrDefault(u => u.Value == channel.Name).Key;
            if (number is null || !users.TryGetValue(number, out var name))
            {
                if (!asked.Contains(channel.Id))
                    continue;
                if ((misses[channel.Id] = misses.GetValueOrDefault(channel.Id) + 1) >= UntilGone)
                    Save(channel with { Gone = true });
                if (number is not null)
                    numbers[channel.Id] = number;
                continue;
            }

            misses.Remove(channel.Id);
            var other = name == channel.Name ? null : all.Single(o => o.Name == name); // it holds the new name
            Save(channel with { Gone = other is not null, TwitchId = all.Exists(o => o != channel && o.TwitchId == number) ? channel.TwitchId : number });
            if (other is { TwitchId: null })
                WatchedStream.Move(transaction, channel.Id, other);
            // The other one has a number of its own: somebody else, whose new name is not known yet. The streams wait (plan/OPEN.md, "К 3.7").
            if (other?.TwitchId is null && asked.Contains(channel.Id))
                numbers[channel.Id] = number;

            void Save(WatchedChannel now) => this.Save(transaction, channel, now);
        }

        return numbers;
    }

    /// <summary>What began, what ended and what is live again.</summary>
    private void Follow(SqliteTransaction transaction, Dictionary<string, string> numbers, List<LiveStream> live)
    {
        var now = around.Clock.GetUtcNow();
        var rows = WatchedStream.Read(transaction.Connection!);
        foreach (var row in rows.Where(r => r is { State: StreamState.Live, Cancelled: false } && numbers.ContainsKey(r.ChannelId) && !live.Exists(s => s.Id == r.StreamId)))
            Save(transaction, row, row.Waiting(now) with { EndedAt = now });

        var channels = WatchedChannel.Read(transaction.Connection!).FindAll(c => numbers.ContainsKey(c.Id));
        foreach (var stream in live)
        {
            var isNew = true;
            foreach (var row in rows.Where(r => r.StreamId == stream.Id))
            {
                var video = VideoOf(transaction, row);
                isNew &= video is Video.Downloaded || row is { State: StreamState.NotReady, Cancelled: false } && video != Video.Cancelled;
                var isClosed = row.State is StreamState.Skipped or StreamState.NoRecording;
                if (video == Video.None && row.State is not (StreamState.Live or StreamState.NotReady)
                    && channels.Exists(c => c.Id == row.ChannelId && (c.Watched || !isClosed)))
                    Save(transaction, row, row with { State = StreamState.Live, EndedAt = null, LastLength = null });
            }

            if (isNew && channels.Find(c => c is { Watched: true, Gone: false } && numbers[c.Id] == stream.UserId) is { } channel)
                WatchedStream.Add(transaction, new(channel.Id, stream.Id, stream.StartedAt, StreamState.Live) { Title = stream.Title, AfterRestore = IsOlderThanRestore(transaction, stream.StartedAt) });
        }
    }

    /// <summary>WIN-8: the user may have cancelled the stream after the copy. A return in the future, by a clock that was ahead, does not count.</summary>
    private bool IsOlderThanRestore(SqliteTransaction transaction, DateTimeOffset began) => transaction.Connection!.Scalar<long>(
        "SELECT count(*) FROM journal WHERE event = 'Restored' AND at > $began AND at <= $now",
        ("$began", Database.Stamp(began)), ("$now", Database.Stamp(around.Clock))) > 0;

    private enum Video { None, Going, Downloaded, Cancelled }

    /// <summary>
    /// How far the recording of the row has gone; Cancelled: by the user, and then the rest of the stream is not taken either (WATCH-2), but not
    /// by a cancel from before the channel was deleted (DEL-6).
    /// </summary>
    private static Video VideoOf(SqliteTransaction transaction, WatchedStream row) => row.Cancelled ? Video.Cancelled : transaction.Connection!.Query(
        """
        SELECT s.state, r.video_deleted_at IS NOT NULL,
            ifnull((SELECT event FROM journal WHERE recording_id = r.id AND event IN ('RecordingCancelled', 'RecordingRequeued', 'RecordingDeleted') ORDER BY id DESC LIMIT 1), '')
        FROM recordings r JOIN steps s ON s.recording_id = r.id AND s.name = 'Video' WHERE r.id = $id
        """,
        r => r.GetString(2) == nameof(JournalEvent.RecordingCancelled) ? Video.Cancelled
            : r.GetBoolean(1) || r.GetString(0) == nameof(StepState.Done) ? Video.Downloaded
            : r.GetString(0) == nameof(StepState.Running) ? Video.Going : Video.None,
        ("$id", row.RecordingId)).SingleOrDefault();

    /// <summary>Whether the recordings of the ended streams are there and ready.</summary>
    /// <param name="channels">Usually one: two when a former channel shares the number with the one under the new name.</param>
    /// <returns>Something was put into the queue.</returns>
    private bool Find(SqliteTransaction transaction, Database database, HashSet<string> channels, List<Archive> videos)
    {
        var now = around.Clock.GetUtcNow();
        var isQueued = false;
        videos = [.. videos.OrderBy(v => v.CreatedAt)];
        foreach (var row in WatchedStream.Read(transaction.Connection!).Where(r => IsWaiting(r) && channels.Contains(r.ChannelId)))
        {
            var video = videos.Find(v => row.RecordingId is { } id ? v.Id == id : v.StreamId == row.StreamId && !IsTaken(v.Id));
            var next = Next(transaction, row, video, now);
            Save(transaction, row, next);
            isQueued |= next.State == StreamState.Queued;
        }

        // `add` does not ask Twitch whose stream it is: a cancelled row, or one without a recording, meets its recording here (WATCH-2).
        foreach (var row in WatchedStream.Read(transaction.Connection!).Where(r => r is { RecordingId: null, IsOpen: false } && channels.Contains(r.ChannelId)))
            if (videos.Find(v => v.StreamId == row.StreamId && !IsTaken(v.Id) && IsKnown(transaction, v.Id)) is { } known)
                WatchedStream.PutByHand(transaction, around.Clock, row.Id, known.Id, known.Title);

        if (WatchedChannel.Read(transaction.Connection!).Find(c => c is { Watched: true, Gone: false } && channels.Contains(c.Id)) is not { } channel)
            return isQueued;
        var search = SearchOf(channel);
        foreach (var video in videos.Where(v => v.StreamId is not null && !IsTaken(v.Id) && !IsKnown(transaction, v.Id)))
        {
            var same = WatchedStream.Read(transaction.Connection!).FindAll(r => r.StreamId == video.StreamId);
            var isMissed = search is not null && video.End > channel.SearchFrom;
            if (same.Exists(r => VideoOf(transaction, r) == Video.Cancelled))
                continue;
            if (same.Find(r => r.RecordingId is null) is { } empty)
            {
                if (isMissed && empty.State == StreamState.NoRecording)
                    Save(transaction, empty, empty.Waiting(now) with { RecordingId = video.Id, Title = video.Title ?? empty.Title, LastLength = video.Seconds });
            }
            else if (isMissed || same.Exists(r => IsWaiting(r) || now - r.EndedAt < Search)) // Twitch gave one stream two recordings: each has a row
                WatchedStream.Add(transaction, new WatchedStream(channel.Id, video.StreamId!, video.CreatedAt, StreamState.WaitsForRecording)
                {
                    Title = video.Title,
                    RecordingId = video.Id,
                    AfterRestore = channel.AfterRestore || IsOlderThanRestore(transaction, same.Select(r => r.StartedAt).Append(video.CreatedAt).Min()), // WIN-8
                }.Waiting(now) with
                { EndedAt = video.End < now ? video.End : now, LastLength = video.Seconds });
        }

        // Together with what was found, or a crash between the two would lose it.
        if (search is not null && now - search.Began >= Search)
        {
            if (videos.Count >= PerRequest && videos[0].End > channel.SearchFrom)
                log.Write($"watching: the last {PerRequest} recordings all ended after the bound, older ones may be lost");
            Save(transaction, channel, channel with { SearchFrom = search.Began, AfterRestore = false });
        }

        return isQueued;

        bool IsTaken(string video) => transaction.Connection!.Scalar<long>("SELECT count(*) FROM streams WHERE recording_id = $id", ("$id", video)) > 0;
    }

    private WatchedStream Next(SqliteTransaction transaction, WatchedStream row, Archive? video, DateTimeOffset now)
    {
        if (video is null)
            return row with
            {
                LastLength = null,
                // In the queue SRC-3 will say what is wrong with a recording that was there and has gone.
                State = now - (row.SearchSince ?? row.StartedAt) < Search ? row.State : IsKnown(transaction, row.RecordingId) ? StreamState.Queued : StreamState.NoRecording,
            };

        var isKnown = IsKnown(transaction, video.Id);
        var next = row with { RecordingId = video.Id, Title = video.Title ?? row.Title, LastLength = video.Seconds };
        // Put there by hand meanwhile. One that SRC-3 refused because of the stream waits here until it is ready.
        if (isKnown && row.RecordingId is null && !IsRefused())
            return next with { State = StreamState.Queued };
        if (video.Seconds > 0 && video.Seconds == row.LastLength)
        {
            if (isKnown)
            {
                if (IsRefused())
                    transaction.Connection!.Execute("UPDATE steps SET state = 'Queued', reason = NULL WHERE recording_id = $id AND name = 'Video'", ("$id", video.Id));
                return next with { State = StreamState.Queued };
            }

            if (video.Seconds < Shortest)
                return next with { State = StreamState.Skipped };
            Channel.AddRecording(transaction, around.Clock, row.ChannelId, video.Id, title: next.Title);
            if (row.AfterRestore) // WIN-8: the user may have deleted it after the copy
                transaction.Connection!.Execute("UPDATE steps SET state = 'WaitsAfterRestore', reason = 'возврат к копии базы' WHERE recording_id = $id", ("$id", video.Id));
            return next with { State = StreamState.Queued, AfterRestore = false };
        }

        late[row.Id] = now - (row.WaitSince ?? row.StartedAt) < WatchedStream.Patience ? 0 : late.GetValueOrDefault(row.Id) + 1;
        return late[row.Id] < 2 ? next : next with { State = StreamState.NotReady, WasNotReady = true };

        bool IsRefused() => transaction.Connection!.Scalar<long>(
            "SELECT count(*) FROM steps WHERE recording_id = $id AND name = 'Video' AND state = 'Unavailable'", ("$id", video.Id)) > 0;
    }

    internal static bool IsKnown(SqliteTransaction transaction, string? recording) =>
        transaction.Connection!.Scalar<long>("SELECT count(*) FROM recordings WHERE id = $id", ("$id", recording)) > 0;

    private void Save(SqliteTransaction transaction, WatchedChannel before, WatchedChannel after)
    {
        if (before != after)
            WatchedChannel.Change(transaction, around.Clock, before.Id, _ => after);
    }

    private void Save(SqliteTransaction transaction, WatchedStream before, WatchedStream after)
    {
        if (before == after)
            return;
        WatchedStream.Change(transaction, around.Clock, before.Id, _ => after);
        if (before.State != after.State)
            log.Write($"stream {before.Id}: {after.State}"); // the number of our row, not of Twitch
    }

    /// <summary>Once, not every minute.</summary>
    private void Trouble(Exception? e)
    {
        var now = e is null ? null : $"{e.GetType().Name} {(e as TwitchException)?.Status}";
        if (e is not null && now != trouble)
            log.Write("watching", e);
        trouble = now;
    }
}
