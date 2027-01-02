using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Tests.Data;

/// <summary>WIN-7: what stage 3 adds to the base, and the update of a base of stage 2.</summary>
[TestClass]
public class WatchingBaseTests
{
    private const string OldChannel = "11111111-1111-4111-8111-111111111111";
    private static readonly string[] OldTables = ["channels", "recordings", "candidates", "clips", "steps", "transcripts", "journal"];

    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    /// <summary>A base as stage 2 left it: one finished recording with a clip, one still in the queue.</summary>
    private Dictionary<string, List<string>> FillStage2()
    {
        using var old = Database.Open(folder.Data, folder.Clock, [Database.Migrations[0]]);
        old.Connection.Execute($$"""
            INSERT INTO channels VALUES ('{{OldChannel}}', 'channel_one', '{{TestFolder.Profile}}');
            INSERT INTO recordings (id, channel_id, added_at, chat, profile_speech, profile_selection)
                VALUES ('1', '{{OldChannel}}', '2026-12-01T00:00:00.000Z', 'yes', '{{TestFolder.Profile}}', '{{TestFolder.Profile}}');
            INSERT INTO recordings (id, channel_id, added_at) VALUES ('2', '{{OldChannel}}', '2026-12-02T00:00:00.000Z');
            INSERT INTO candidates (id, recording_id, start_s, end_s, first_score, first_reason, score, reason, merged_from)
                VALUES (1, '1', 10, 40, 80, 'смешно', 90, 'очень', '[]');
            INSERT INTO clips (id, recording_id, candidate_id, start_s, end_s, first_score, first_reason, score, reason, chat_bursts, donations,
                model, requests_version, min_length_s, design, caption, video_path, sheet_path)
                VALUES ('{{Guid.Empty}}', '1', 1, 10, 40, 80, 'смешно', 90, 'очень', '[]', '[]', 'm', 'v1', 20, '{}', '', 'v', 's');
            INSERT INTO steps (recording_id, clip_id, name, state) VALUES ('1', NULL, 'Video', 'Done'), ('1', '{{Guid.Empty}}', 'Render', 'Done'), ('2', NULL, 'Video', 'Queued');
            INSERT INTO transcripts (recording_id, kind, model, settings, path) VALUES ('1', 'first', 'm', '{}', 'p');
            INSERT INTO journal (at, actor, event, channel_id, reason) VALUES ('2026-12-01T00:00:00.000Z', 'User', 'ProfileChanged', '{{OldChannel}}', 'канал добавлен');
            """);
        return Rows(old.Connection, Columns(old.Connection));
    }

    private static Dictionary<string, List<string>> Columns(SqliteConnection connection) => OldTables.ToDictionary(t => t,
        t => connection.Query($"SELECT name FROM pragma_table_info('{t}') ORDER BY cid", r => r.GetString(0)));

    private static Dictionary<string, List<string>> Rows(SqliteConnection connection, Dictionary<string, List<string>> columns) =>
        columns.ToDictionary(t => t.Key, t => connection.Query(
            $"SELECT {string.Join(" || '|' || ", t.Value.Select(c => $"quote({c})"))} FROM {t.Key} ORDER BY rowid", r => r.GetString(0)));

    private static void AssertSame(Dictionary<string, List<string>> before, Dictionary<string, List<string>> after)
    {
        foreach (var table in OldTables)
        {
            Assert.IsNotEmpty(before[table], table);
            CollectionAssert.AreEqual(before[table], after[table], table);
        }
    }

    [TestMethod]
    public void Win7_ABaseOfStage2IsUpdatedAndKeepsItsRows()
    {
        var before = FillStage2();
        Dictionary<string, List<string>> columns;
        using (var old = Database.Connect(folder.Data.Database))
            columns = Columns(old);

        using var database = folder.Open();
        AssertSame(before, Rows(database.Connection, columns));

        // DB-7: the copy made before the update holds the former version.
        var copy = Backup.Copies(folder.Data).Single();
        StringAssert.Contains(copy, "upgrade-v1");
        using (var kept = Database.Connect(copy, SqliteOpenMode.ReadOnly))
        {
            Assert.AreEqual(1L, Database.Version(kept));
            AssertSame(before, Rows(kept, columns));
        }

        // WATCH-3, decided by the user: not watched until the button, and no bound.
        var channel = WatchedChannel.Read(database.Connection).Single();
        Assert.AreEqual(new WatchedChannel(OldChannel, "channel_one", false, null, false, null, false, null, null), channel);
        Assert.AreEqual("1:180,2:", database.Connection.Scalar<string>(
            "SELECT group_concat(id || ':' || ifnull(max_length_s, ''), ',' ORDER BY id) FROM recordings WHERE title IS NULL")); // CH-5
        Assert.AreEqual(180L, database.Connection.Scalar<long>("SELECT max_length_s FROM clips"));
        Assert.AreEqual(new CommonSettings(false, 180, null, true), CommonSettings.Read(database.Connection));

        // `channel set` of a former channel does not begin the watching; a new channel is watched at once.
        Channel.Set(database, Profile.Parse("""{"name": "channel_one", "selection_card": "другая"}"""));
        Channel.Set(database, Profile.Parse("""{"name": "channel_two", "selection_card": "другая"}"""));
        CollectionAssert.AreEqual(new[] { false, true }, WatchedChannel.Read(database.Connection).Select(c => c.Watched).ToArray());
        Assert.IsTrue(WatchedChannel.Read(database.Connection).All(c => c.SearchFrom is null));
    }

    [TestMethod]
    public void Win7_AFailureInsideTheUpdateKeepsTheBaseOfStage2()
    {
        var before = FillStage2();
        Assert.ThrowsExactly<SqliteException>(() => Database.Open(folder.Data, folder.Clock,
            [Database.Migrations[0], Database.Migrations[1] + "INSERT INTO nowhere VALUES (1);"]));

        using (var old = Database.Connect(folder.Data.Database))
        {
            Assert.AreEqual(1L, Database.Version(old));
            Assert.AreEqual(0L, old.Scalar<long>("SELECT count(*) FROM sqlite_master WHERE name IN ('streams', 'notices', 'settings')"));
            AssertSame(before, Rows(old, Columns(old))); // the columns of the update are not there either
        }

        using var database = folder.Open(); // and the next start updates it
        Assert.AreEqual(Database.Migrations.Count, Database.Version(database.Connection));
    }

    /// <summary>The list of the specification: a table or a column added without it, or lost, is seen here.</summary>
    [TestMethod]
    public void Db3_TheBaseHoldsWhatTheSpecificationNames()
    {
        string[] expected =
        [
            "accounts: id user_id user_name publish per_day gap_min from_hour to_hour text_before text_after stopped send_after look_after",
            "candidates: id recording_id place start_s end_s first_score first_reason score reason merged_from not_clip_reason",
            "channels: id name profile watched twitch_id gone search_from after_restore scenes draft account",
            "checks: clip_id part sha256 version findings error",
            "clips: id recording_id candidate_id start_s end_s first_score first_reason score reason chat_bursts donations model requests_version "
                + "min_length_s design caption video_path sheet_path file_deleted_at safety max_length_s "
                + "state decided_from sha256 term_from marks edit",
            "deletions: recording_id clip_id",
            "journal: id at actor event channel_id recording_id candidate_id clip_id reason scores settings details",
            "notices: matter",
            "recordings: id channel_id added_at stream_started_at length_s downloaded_at download_age_s silent_chunks chat video_path chat_path "
                + "alerts_path video_deleted_at profile_speech profile_selection no_clips_reason title max_length_s",
            "releases: id clip_id recording_id channel_id start_s end_s sha256 text account state step asked_at sent_at changed_at post_id url reason",
            "settings: id paused max_length_s recordings_limit_gb sound without_chat swearing delete_videos delete_declined declined_days deletion_answer updated_at clip_speed "
                + "publish_shelf_days publish_agreed_at publish_stopped publish_send_after publish_look_after",
            "steps: id recording_id clip_id name state attempts gpu_stops space_stops round reason begun started_at finished_at",
            "streams: id channel_id stream_id title started_at ended_at last_length_s state rejected recording_id search_since wait_since "
                + "was_not_ready after_restore cancelled",
            "transcripts: id recording_id clip_id kind model settings path",
        ];
        using var database = folder.Open();
        CollectionAssert.AreEqual(expected, database.Connection.Query(
            """
            SELECT t.name || ': ' || group_concat(c.name, ' ' ORDER BY c.cid) FROM sqlite_master t JOIN pragma_table_info(t.name) c
            WHERE t.type = 'table' AND t.name NOT LIKE 'sqlite_%' GROUP BY t.name ORDER BY t.name
            """, r => r.GetString(0)));
    }

    private static WatchedStream Stream(Database database, string number, string? recording = null) =>
        new(WatchedChannel.Read(database.Connection)[0].Id, number, new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero), StreamState.Live) { RecordingId = recording };

    [TestMethod]
    public void Watch2_AStreamIsKeptWhole()
    {
        using var database = folder.OpenFilled();
        var time = folder.Clock.Time.ToOffset(TimeSpan.FromHours(3)); // the base holds UTC, whatever the offset was
        var full = Stream(database, "7", "70") with
        {
            StartedAt = time.AddHours(-2),
            State = StreamState.NotReady,
            Title = "Название",
            EndedAt = time,
            LastLength = 599.5,
            Rejected = 2,
            SearchSince = time.AddMinutes(1),
            WaitSince = time.AddMinutes(2),
            WasNotReady = true,
            AfterRestore = true,
            Cancelled = true,
        };
        var empty = database.Write(t => WatchedStream.Add(t, Stream(database, "8")));
        var added = database.Write(t => WatchedStream.Add(t, full));
        Assert.AreEqual(full, Find(added) with { Id = 0 });
        Assert.AreEqual(Stream(database, "8"), Find(empty) with { Id = 0 });

        // The same fields through a change, and every one of them back.
        database.Write(t => WatchedStream.Change(t, folder.Clock, added, _ => Stream(database, "7")));
        database.Write(t => WatchedStream.Change(t, folder.Clock, empty, _ => full));
        Assert.AreEqual(Stream(database, "7"), Find(added) with { Id = 0 });
        Assert.AreEqual(full with { StreamId = "8" }, Find(empty) with { Id = 0 });

        WatchedStream Find(long id) => WatchedStream.Read(database.Connection).Single(s => s.Id == id);
    }

    [TestMethod]
    public void Watch2_CancellingAStreamWithoutARecordingIsInTheJournal()
    {
        using var database = folder.OpenFilled();
        var id = database.Write(t => WatchedStream.Add(t, Stream(database, "7")));
        database.Write(t => WatchedStream.Change(t, folder.Clock, id, s => s with { State = StreamState.WaitsForRecording })); // not a decision
        database.Write(t => WatchedStream.Change(t, folder.Clock, id, s => s with { Cancelled = true }));
        database.Write(t => WatchedStream.Change(t, folder.Clock, id, s => s with { Cancelled = false }));
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "RecordingCancelled", "RecordingRequeued" }, TestFolder.Events(database));
        Assert.AreEqual(2L, TestFolder.Count(database, "journal WHERE actor = 'User' AND channel_id IS NOT NULL AND json_extract(details, '$.stream') = '7'"));
    }

    [TestMethod]
    public void Watch2_NoSecondRowOfARecordingOrOfAStreamWithoutOne()
    {
        using var database = folder.OpenFilled();
        Add("7");
        Assert.ThrowsExactly<SqliteException>(() => Add("7"));
        Add("7", "70"); // the first part has its recording, the rest waits for its own
        Add("7", "71"); // Twitch gave one stream two recordings
        Assert.ThrowsExactly<SqliteException>(() => Add("8", "70"));
        Add("8");
        Assert.HasCount(4, WatchedStream.Read(database.Connection));

        void Add(string stream, string? recording = null) => database.Write(t => WatchedStream.Add(t, Stream(database, stream, recording)));
    }

    [TestMethod]
    public void Watch7_AChannelIsKeptWholeAndItsNumberIsItsOwn()
    {
        using var database = folder.OpenFilled();
        Channel.Set(database, Profile.Parse("""{"name": "channel_two", "selection_card": "x"}"""));
        var (one, two) = (WatchedChannel.Read(database.Connection)[0], WatchedChannel.Read(database.Connection)[1]);
        var full = one with { Watched = false, TwitchId = "5", Gone = true, SearchFrom = folder.Clock.Time.ToOffset(TimeSpan.FromHours(3)), AfterRestore = true, Scenes = "[1]", Draft = "[2]" };
        Change(one.Id, _ => full);
        CollectionAssert.AreEqual(new[] { full, two }, WatchedChannel.Read(database.Connection));
        Assert.ThrowsExactly<SqliteException>(() => Change(two.Id, c => c with { TwitchId = "5" }));

        Change(one.Id, _ => one);
        CollectionAssert.AreEqual(new[] { one, two }, WatchedChannel.Read(database.Connection));
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "ChannelAdded", "ChannelUnwatched", "ChannelWatched" }, TestFolder.Events(database));
        Assert.AreEqual(2L, TestFolder.Count(database, $"journal WHERE actor = 'User' AND channel_id = '{one.Id}' AND event LIKE 'Channel%watched'"));

        void Change(string id, Func<WatchedChannel, WatchedChannel> change) =>
            database.Write(t => WatchedChannel.Change(t, folder.Clock, id, change));
    }

    [TestMethod]
    public void Ch6_ScenesLiveWhileTheCameraAndTheBannersAreTheSame()
    {
        using var database = folder.Open();
        Assert.IsNull(Scenes(""));
        Assert.AreEqual("[1]", Scenes("", mark: true));
        Assert.AreEqual("[1]", Scenes("""  , "min_length": 30"""));
        Assert.IsNull(Scenes(""", "camera": [[0, 0, 9, 9]]"""));
        Assert.AreEqual("[1]", Scenes(""", "camera": [[0, 0, 9, 9]]""", mark: true));
        Assert.IsNull(Scenes(""", "camera": [[0, 0, 9, 9]], "banners": {"face": [[1, 1, 5, 5]]}"""));

        string? Scenes(string fields, bool mark = false)
        {
            Channel.Set(database, Profile.Parse($$"""{"name": "channel_one", "selection_card": "x" {{fields}}}"""));
            if (mark)
                database.Write(t => WatchedChannel.Change(t, folder.Clock, WatchedChannel.Read(database.Connection)[0].Id, c => c with { Scenes = "[1]" }));
            return WatchedChannel.Read(database.Connection)[0].Scenes;
        }
    }

    [TestMethod]
    public void Set5_SettingsAreKeptAndANewMaximumIsInTheJournal()
    {
        var full = new CommonSettings(true, 60, 150, false);
        using (var database = folder.Open())
        {
            database.Write(t => CommonSettings.Change(t, folder.Clock, s => full with { MaxLength = s.MaxLength }));
            Assert.IsEmpty(TestFolder.Events(database));
            database.Write(t => CommonSettings.Change(t, folder.Clock, s => s with { MaxLength = 60 }));
        }

        using var again = folder.Open();
        Assert.AreEqual(full, CommonSettings.Read(again.Connection));
        Assert.AreEqual("180→60", again.Connection.Scalar<string>("""
            SELECT json_extract(details, '$.before') || '→' || json_extract(details, '$.after') FROM journal
            WHERE event = 'MaxLengthChanged' AND actor = 'User'
            """));
        Assert.ThrowsExactly<SqliteException>(() => again.Connection.Execute("INSERT INTO settings (id) VALUES (2)"));
    }

    [TestMethod]
    public void Ch5_TheMaximumIsCopiedWithTheSecondPartOfTheProfile()
    {
        using var database = folder.OpenFilled();
        Channel.Set(database, Profile.Parse("""{"name": "channel_one", "selection_card": "x", "camera": "no_camera"}"""));
        Channel.FixForSpeech(database, TestFolder.Recording);
        Assert.IsNull(Copied());
        Maximum(60);
        Channel.FixForSelection(database, TestFolder.Recording);
        Assert.AreEqual(60L, Copied());
        Maximum(90);
        Channel.FixForSelection(database, TestFolder.Recording);
        Assert.AreEqual(60L, Copied());

        void Maximum(int seconds) => database.Write(t => CommonSettings.Change(t, folder.Clock, s => s with { MaxLength = seconds }));
        object? Copied() => database.Connection.Scalar<object>("SELECT max_length_s FROM recordings");
    }

    [TestMethod]
    public void Note1_AMatterThatIsGoneIsForgotten()
    {
        using (var database = folder.Open())
        {
            database.Write(t => Notices.Write(t, new HashSet<string> { "a", "b" }));
            database.Write(t => Notices.Write(t, new HashSet<string> { "b", "c" }));
        }

        using var again = folder.Open();
        CollectionAssert.AreEquivalent(new[] { "b", "c" }, Notices.Read(again.Connection).ToArray());
    }

    [TestMethod]
    public void Db6_ARecordingPutByHandIsInTheJournalAndByTheProgramIsNot()
    {
        using var database = folder.OpenFilled(); // by the program
        Assert.IsTrue(Channel.AddRecording(database, "channel_one", "5", "по ссылке", "Название"));
        Assert.IsFalse(Channel.AddRecording(database, "channel_one", "5", "по ссылке", "Другое"));
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "RecordingAdded" }, TestFolder.Events(database));
        Assert.AreEqual(1L, TestFolder.Count(database, "journal WHERE recording_id = '5' AND actor = 'User' AND reason = 'по ссылке' AND channel_id IS NOT NULL"));
        Assert.AreEqual("Название", database.Connection.Scalar<string>("SELECT title FROM recordings WHERE id = '5'"));
    }

    [TestMethod]
    public void Win8_ARestoreMarksTheChannelsAndTheOpenStreams()
    {
        string copy;
        using (var database = folder.OpenFilled())
        {
            foreach (var state in Enum.GetValues<StreamState>())
                database.Write(t => WatchedStream.Add(t, Stream(database, $"{(int)state + 1}") with { State = state }));
            copy = Backup.Make(database, Backup.Daily);
        }

        Restore.Run(folder.Data, copy, folder.Clock);
        using var after = folder.Open();
        Assert.IsTrue(WatchedChannel.Read(after.Connection).Single().AfterRestore);
        CollectionAssert.AreEqual(new[] { StreamState.Live, StreamState.WaitsForRecording, StreamState.NoRecording, StreamState.Skipped },
            WatchedStream.Read(after.Connection).Where(s => s.AfterRestore).Select(s => s.State).ToArray());
    }

    /// <summary>"No recording" in the copy; then found by "Check again", downloaded and deleted; then the restore.</summary>
    [TestMethod]
    public void Win8_ARecordingFoundAfterTheCopyAndDeletedStillWaitsForTheUser()
    {
        string copy;
        using (var database = folder.OpenFilled())
        {
            var id = database.Write(t => WatchedStream.Add(t, Stream(database, "7") with { State = StreamState.NoRecording }));
            copy = Backup.Make(database, Backup.Daily);
            Found(database, id);
            Channel.AddRecording(database, "channel_one", "70");
            database.Connection.Execute("UPDATE recordings SET video_deleted_at = $at WHERE id = '70'", ("$at", database.Now()));
        }

        Restore.Run(folder.Data, copy, folder.Clock);
        using var after = folder.Open();
        Assert.AreEqual(0L, TestFolder.Count(after, "recordings WHERE id = '70'")); // the base does not remember the deletion
        // WATCH-3: the search fills the same row, and the bound moves before the recording is ready.
        Found(after, WatchedStream.Read(after.Connection).Single().Id);
        after.Write(t => WatchedChannel.Change(t, folder.Clock, WatchedChannel.Read(after.Connection).Single().Id, c => c with { AfterRestore = false }));
        Assert.IsTrue(WatchedStream.Read(after.Connection).Single().AfterRestore);

        void Found(Database database, long id) => database.Write(t => WatchedStream.Change(t, folder.Clock, id,
            s => s with { State = StreamState.WaitsForRecording, RecordingId = "70" }));
    }

    [TestMethod]
    public void Win8_ACopyOfStage2IsUpdatedByTheRestore()
    {
        FillStage2();
        folder.Open().Dispose();
        Restore.Run(folder.Data, Backup.Copies(folder.Data).Single(), folder.Clock);
        using var after = folder.Open();
        var channel = WatchedChannel.Read(after.Connection).Single();
        Assert.AreEqual((false, true), (channel.Watched, channel.AfterRestore));
    }
}
