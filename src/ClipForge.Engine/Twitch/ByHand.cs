using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Sources;

namespace ClipForge.Engine.Twitch;

/// <summary>What came of a link. Only the first three changed something. Waits: too short, but it may still grow.</summary>
internal enum PutResult { Queued, Skipped, Waits, AlreadyThere, OtherChannel, NotAStream, NotFound }

/// <summary>
/// WATCH-4, WATCH-5: a recording the user asks for. It gets no special rights: whether it is open to everybody is asked by SRC-3 before
/// the download, as of any other. <see cref="TwitchException"/>: Twitch did not answer, nothing changed.
/// </summary>
/// <param name="ask">A request of the API.</param>
/// <param name="look">SRC-3, <see cref="IRecordingSource.AskAsync"/>.</param>
internal sealed class ByHand(DataFolder folder, Surroundings around, Func<string, CancellationToken, Task<JsonElement>> ask,
    Func<string, CancellationToken, Task<RecordingInfo>> look)
{
    /// <summary>WATCH-4: the newest ended recording open to everybody; the button gives its number to <see cref="PutAsync"/>.</summary>
    /// <returns>Null: there is none, or it is in the program already.</returns>
    /// <exception cref="RecordingGoneException">Not ready, or closed or a failure: we do not know which one is the last.</exception>
    public async Task<(Archive Recording, RecordingInfo Info)?> LastAsync(string channel, CancellationToken cancel)
    {
        using var database = Database.Open(folder, around.Clock);
        if (await NumberAsync(database, channel, cancel) is not { } number)
            return null;
        var live = await LiveAsync(number, cancel);
        var videos = TwitchAnswer.Videos(await ask($"videos?user_id={number}&type=archive&first=100", cancel));
        // shortcut: ten questions at most, a program is started for each; more if a channel hides ten in a row.
        foreach (var video in videos.Where(v => v.Seconds >= Watching.Shortest && !live.Exists(s => s.Id == v.StreamId)).OrderByDescending(v => v.CreatedAt).Take(10))
        {
            RecordingInfo info;
            try
            {
                info = await look(video.Id, cancel);
            }
            catch (RecordingGoneException e) when (e is { Sure: true, NotReady: false }) // only for subscribers
            {
                continue;
            }

            return database.Write(t => Watching.IsKnown(t, video.Id)) ? null : (video, info);
        }

        return null;
    }

    /// <summary>WATCH-5.</summary>
    /// <param name="channel">Our id.</param>
    /// <param name="link">A link or a number.</param>
    /// <returns>Owner: the name of the channel the recording belongs to.</returns>
    /// <exception cref="RefusedException">It is not a link to a recording.</exception>
    public async Task<(PutResult Result, string? Owner)> PutAsync(string channel, string link, CancellationToken cancel)
    {
        var id = Commands.Number(link);
        using var database = Database.Open(folder, around.Clock);
        if (database.Write(t => Watching.IsKnown(t, id)))
            return (PutResult.AlreadyThere, null);
        Archive? video;
        try
        {
            video = TwitchAnswer.Videos(await ask($"videos?id={id}", cancel)).Find(v => v.Id == id);
        }
        catch (TwitchException e) when (e.Status == 404)
        {
            video = null;
        }

        if (video is null)
            return (PutResult.NotFound, null);
        if (await NumberAsync(database, channel, cancel) is not { } number || number != video.UserId)
            return (PutResult.OtherChannel, video.Owner);
        if (!video.IsStream)
            return (PutResult.NotAStream, video.Owner);
        var isLive = (await LiveAsync(number, cancel)).Exists(s => s.Id == video.StreamId);
        return (database.Write(transaction =>
        {
            if (Watching.IsKnown(transaction, id))
                return PutResult.AlreadyThere;
            var now = around.Clock.GetUtcNow();
            var isShort = video is { Seconds: < Watching.Shortest, StreamId: not null } && !isLive;
            var rows = WatchedStream.Read(transaction.Connection!);
            var row = rows.Find(r => r.RecordingId == id) ?? rows.Find(r => r.RecordingId is null && r.StreamId == video.StreamId);
            // WATCH-2: only a length that is ready is too short; just after the end it still grows.
            var result = !isShort ? PutResult.Queued
                : now - video.End < Watching.Search || row is { State: StreamState.Live or StreamState.WaitsForRecording or StreamState.NotReady } ? PutResult.Waits
                : PutResult.Skipped;
            var state = result switch { PutResult.Queued => StreamState.Queued, PutResult.Waits => StreamState.WaitsForRecording, _ => StreamState.Skipped };
            // The row of its stream takes the number: from now on it is one with the recording, and no longer cancelled (WATCH-2).
            if (row is not null)
                WatchedStream.Change(transaction, around.Clock, row.Id, r => r.Waiting(now) with
                {
                    State = state,
                    RecordingId = id,
                    Title = video.Title ?? r.Title,
                    EndedAt = r.EndedAt ?? (isLive ? null : now),
                    Rejected = 0,
                    Cancelled = false,
                    AfterRestore = false,
                });
            else if (isShort)
                WatchedStream.Add(transaction, new WatchedStream(channel, video.StreamId!, video.CreatedAt, state) { RecordingId = id, Title = video.Title }.Waiting(now) with
                {
                    State = state,
                    EndedAt = video.End < now ? video.End : now,
                });
            if (!isShort)
                Channel.AddRecording(transaction, around.Clock, channel, id, "запись поставлена пользователем", video.Title);
            return result;
        }), video.Owner);
    }

    private async Task<List<LiveStream>> LiveAsync(string number, CancellationToken cancel) => TwitchAnswer.Streams(await ask($"streams?user_id={number}", cancel));

    /// <summary>By the name only until the first answer about the channel (WATCH-7). Null: Twitch does not find it.</summary>
    private async Task<string?> NumberAsync(Database database, string channel, CancellationToken cancel)
    {
        var known = WatchedChannel.Read(database.Connection).Single(c => c.Id == channel);
        return known.TwitchId ?? TwitchAnswer.Users(await ask($"users?login={known.Name}", cancel)).Find(u => u.Login == known.Name).Id;
    }
}
