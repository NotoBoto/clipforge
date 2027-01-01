using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Channels;

public static class Channel
{
    /// <summary>DEL-5: the answer of `add` and `retry`.</summary>
    internal const string VideoDeleted = "видео этой записи удалено и заново не скачивается";

    /// <summary>`channel set`: creates or changes a channel; the former and the new value go to the journal (CH-1, DB-6).</summary>
    /// <param name="newAtTwitch">CHN-1: its number; only a new channel is made, and it is watched from this moment (WATCH-3).</param>
    /// <returns>False: nothing changed.</returns>
    public static bool Set(Database database, Profile profile, string? newAtTwitch = null) => database.Write(transaction =>
    {
        var connection = database.Connection;
        var (id, before) = connection.Query("SELECT id, profile FROM channels WHERE name = $name",
            r => (r.GetString(0), (string?)r.GetString(1)), ("$name", profile.Name)).SingleOrDefault();
        var after = profile.Within(CommonSettings.Read(connection).MaxLength).ToJson();
        if (before == after || (newAtTwitch is not null && WatchedChannel.Read(connection).Exists(c => c.Name == profile.Name || c.TwitchId == newAtTwitch)))
            return false;

        if (id is null)
            connection.Execute("INSERT INTO channels (id, name, profile, twitch_id, search_from) VALUES ($id, $name, $profile, $twitch, $from)",
                ("$id", id = Guid.NewGuid().ToString()), ("$name", profile.Name), ("$profile", after), ("$twitch", newAtTwitch), ("$from", newAtTwitch is null ? null : database.Now()));
        Store(transaction, database.Clock, id, before, after);
        return true;
    });

    /// <summary>CHN-5: changes some fields of a profile; the others stay as they are.</summary>
    /// <returns>False: nothing changed.</returns>
    internal static bool Change(SqliteTransaction transaction, TimeProvider clock, string id, Func<Profile, Profile> change)
    {
        var profile = Read(transaction.Connection!, id);
        var (before, after) = (profile.ToJson(), Profile.Parse(change(profile).ToJson()).ToJson());
        if (before == after)
            return false;
        Store(transaction, clock, id, before, after);
        return true;
    }

    /// <summary>
    /// WIN-6: the camera, the banners and the marking of the scenes in one transaction, and the recordings of this channel that waited for
    /// the camera are in the queue. Two of them would let a recording take its copy with the camera and without the banners (CH-5).
    /// </summary>
    internal static void Mark(Database database, string id, CameraDraft draft) => database.Write(transaction =>
    {
        var connection = database.Connection;
        var profile = Read(connection, id);
        var former = profile.Camera is null ? null : CameraDraft.Saved(profile, connection.Scalar<string>("SELECT scenes FROM channels WHERE id = $id", ("$id", id)));
        if (draft.OnlyBanners && !(profile.Camera is { } camera && camera.Kind == draft.Camera.Kind && camera.Places.SequenceEqual(draft.Camera.Places)))
            throw new InvalidOperationException("the camera has changed since the banners were begun");
        var (before, after) = (profile.ToJson(), Profile.Parse((profile with { Camera = draft.OnlyBanners ? profile.Camera : draft.Camera, Banners = draft.Blurred }).ToJson()).ToJson());
        if (before != after)
            Store(transaction, database.Clock, id, before, after);
        connection.Execute("UPDATE channels SET scenes = $scenes, draft = NULL WHERE id = $id", ("$scenes", draft.ToSave(former).ToJson()), ("$id", id));
        Queue.CameraMarked(transaction, id);
    });

    internal static Profile Read(SqliteConnection connection, string id) =>
        Profile.Parse(connection.Scalar<string>("SELECT profile FROM channels WHERE id = $id", ("$id", id))!);

    /// <param name="before">Null: the channel is new.</param>
    private static void Store(SqliteTransaction transaction, TimeProvider clock, string id, string? before, string after)
    {
        var connection = transaction.Connection!;
        connection.Execute("UPDATE channels SET profile = $profile WHERE id = $id", ("$profile", after), ("$id", id));
        var (old, now) = (before is null ? null : JsonNode.Parse(before), JsonNode.Parse(after)!);
        var sameCamera = JsonNode.DeepEquals(old?["camera"], now["camera"]);
        if (!sameCamera || !JsonNode.DeepEquals(old?["banners"], now["banners"]))
            connection.Execute("UPDATE channels SET scenes = NULL WHERE id = $id", ("$id", id)); // CH-6: they are of the former places
        Log(before is null ? JournalEvent.ChannelAdded : JournalEvent.ProfileChanged, before is null ? "канал добавлен" : "профиль изменён", old, now);
        if (!sameCamera)
            Log(JournalEvent.CameraChanged, "отметка камеры изменена", old?["camera"], now["camera"]);

        void Log(JournalEvent what, string reason, JsonNode? from, JsonNode? to) =>
            Journal.Write(transaction, clock, new JournalEntry(Actor.User, what, reason)
            {
                ChannelId = id,
                Details = JsonSerializer.Serialize(new { before = from, after = to }, Journal.Json),
            });
    }

    /// <summary>CH-2: whether the channel, if there is one, has a card for the selection.</summary>
    internal static bool HasSelectionCard(Database database, string name) => database.Connection.Scalar<string>(
        "SELECT profile FROM channels WHERE name = $name", ("$name", name)) is { } profile && Profile.Parse(profile).SelectionCardForModel != "";

    /// <summary>Puts a recording into the queue with all its steps.</summary>
    /// <param name="byHand">The reason for the journal when the user put it there (DB-6); null: the program did.</param>
    /// <param name="title">Of the stream; null: Twitch was not asked.</param>
    /// <returns>False: it is already there, nothing changed.</returns>
    public static bool AddRecording(Database database, string channel, string recording, string? byHand = null, string? title = null)
    {
        _ = database.Folder.Recording(recording); // refuses a number that is not one
        return database.Write(transaction =>
        {
            var connection = database.Connection;
            var id = connection.Scalar<string>("SELECT id FROM channels WHERE name = $name", ("$name", channel.ToLowerInvariant()))
                ?? throw new RefusedException("такого канала нет; сначала channel set");
            var row = WatchedStream.Read(connection).Find(s => s.RecordingId == recording);
            var isAdded = AddRecording(transaction, database.Clock, id, recording, byHand, title ?? row?.Title);
            if (isAdded && row is not null) // skipped or not ready: it begins now
                WatchedStream.PutByHand(transaction, database.Clock, row.Id, recording, title);
            return isAdded
                || (connection.Scalar<string>("SELECT video_deleted_at FROM recordings WHERE id = $id", ("$id", recording)) is null
                    ? false
                    : throw new RefusedException(VideoDeleted));
        });
    }

    /// <summary>The same inside a transaction, by the id of the channel.</summary>
    internal static bool AddRecording(SqliteTransaction transaction, TimeProvider clock, string channel, string recording, string? byHand = null, string? title = null)
    {
        if (transaction.Connection!.Execute(
                "INSERT INTO recordings (id, channel_id, added_at, title) VALUES ($id, $channel, $at, $title) ON CONFLICT (id) DO NOTHING",
                ("$id", recording), ("$channel", channel), ("$at", Database.Stamp(clock)), ("$title", title)) == 0)
            return false;
        Steps.Add(transaction, recording, null, StepName.Video, StepName.Chat, StepName.Speech, StepName.AlertWindows,
            StepName.AlertTexts, StepName.Selection);
        if (byHand is not null)
            Journal.Write(transaction, clock, new JournalEntry(Actor.User, JournalEvent.RecordingAdded, byHand)
            {
                ChannelId = channel,
                RecordingId = recording,
            });
        return true;
    }

    /// <summary>WATCH-7: the channel has a new name at Twitch; it is in the profile too. The copies of the profile in the recordings stay.</summary>
    internal static void Rename(SqliteTransaction transaction, TimeProvider clock, string id, string name)
    {
        var before = JsonNode.Parse(transaction.Connection!.Scalar<string>("SELECT profile FROM channels WHERE id = $id", ("$id", id))!)!;
        var after = before.DeepClone();
        after["name"] = name;
        transaction.Connection!.Execute("UPDATE channels SET name = $name, profile = $profile WHERE id = $id",
            ("$name", name), ("$profile", after.ToJsonString(Journal.Json)), ("$id", id));
        Journal.Write(transaction, clock, new JournalEntry(Actor.Program, JournalEvent.ProfileChanged, "профиль изменён")
        {
            ChannelId = id,
            Details = JsonSerializer.Serialize(new { before, after }, Journal.Json),
        });
    }

    /// <summary>CH-5, before the first launch of speech: language and donations of this recording no longer change.</summary>
    public static void FixForSpeech(Database database, string recording) => Fix(database, recording, "profile_speech = c.profile", "profile_speech");

    /// <summary>CH-5, before the selection: nor does the rest, the common longest clip included. The camera must be answered by then (CH-4).</summary>
    public static void FixForSelection(Database database, string recording)
    {
        if (Current(database, recording).Camera is null)
            throw new InvalidOperationException("the camera is not answered (CH-4)");
        Fix(database, recording, "profile_selection = c.profile, max_length_s = (SELECT max_length_s FROM settings)", "profile_selection");
    }

    /// <summary>The profile a step of this recording works by: the fixed parts as they were, the rest as it is now.</summary>
    public static Profile Current(Database database, string recording) => database.Connection.Query(
        """
        SELECT coalesce(r.profile_selection, c.profile), coalesce(r.profile_speech, c.profile)
        FROM recordings r JOIN channels c ON c.id = r.channel_id WHERE r.id = $id
        """,
        row =>
        {
            var speech = Profile.Parse(row.GetString(1));
            return Profile.Parse(row.GetString(0)) with
            {
                Language = speech.Language,
                DonationArea = speech.DonationArea,
                DonationTemplate = speech.DonationTemplate,
            };
        }, ("$id", recording)).Single();

    // The whole profile is copied both times; Current takes from each copy only its part.
    private static void Fix(Database database, string recording, string set, string unlessFixed) => database.Write(_ =>
    {
        database.Connection.Execute(
            $"""
            UPDATE recordings SET {set} FROM channels c
            WHERE c.id = channel_id AND recordings.id = $id AND {unlessFixed} IS NULL
            """, ("$id", recording));
    });
}
