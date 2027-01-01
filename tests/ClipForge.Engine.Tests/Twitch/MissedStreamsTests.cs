using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Sources;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>WATCH-3…WATCH-6, WIN-8: the streams that passed without the program, and the recordings the user asks for.</summary>
public sealed partial class WatchingTests
{
    private readonly Dictionary<int, Exception> closed = []; // what SRC-3 says about a recording that is not open
    private readonly List<string> looked = [];

    private DateTimeOffset Now => bench.Folder.Clock.Time;
    private DateTimeOffset? Bound => Channel_("channel_one").SearchFrom;

    private ByHand Hand => new(bench.Folder.Data, bench.Around, Ask, (id, _) =>
    {
        looked.Add(id);
        return closed.TryGetValue(int.Parse(id), out var why) ? Task.FromException<RecordingInfo>(why) : Task.FromResult(new RecordingInfo(Now, Hour, null));
    });

    private Task<(PutResult Result, string? Owner)> Put(string link) => Hand.PutAsync(Channel_("channel_one").Id, link, default);

    /// <summary>A stream with its recording, as Twitch shows it.</summary>
    private void Passed(int video, DateTimeOffset end, int seconds = Hour, int stream = 0)
    {
        videos.Add((video, 1, stream == 0 ? 80000 + (video % 1000) : stream, seconds));
        began[video] = end.AddSeconds(-seconds);
    }

    /// <summary>The program worked long enough for its first search to be over, and was closed.</summary>
    private async Task Worked()
    {
        Watch();
        await Check();
        bench.Folder.Clock.Time += TimeSpan.FromHours(2);
        watching = Start();
        await SearchIsOver();
        Assert.AreEqual(Now.AddHours(-1), Bound);
    }

    private void Closed(double minutes)
    {
        bench.Folder.Clock.Time += TimeSpan.FromMinutes(minutes);
        watching = Start();
    }

    private void Queue_(params int[] ids) => CollectionAssert.AreEqual(ids.Select(i => $"{i}").ToList(), InQueue(), string.Join(' ', InQueue()));

    /// <summary>CHN-1: what ended before the button is not taken, what ended before the first check of the new channel is.</summary>
    [TestMethod]
    public async Task Chn1_ANewChannelIsWatchedFromTheButton()
    {
        users[1] = "channel_one";
        Passed(101, Now.AddSeconds(-1));
        Assert.AreEqual("channel_one", (await NewChannel.AddAsync("channel_one", bench.Folder.Data, bench.Folder.Clock, Ask, () => null, default)).Name);
        Assert.AreEqual(Now, Bound);
        Passed(102, Now.AddSeconds(30));
        await Check(2);
        Queue_(102);
        await SearchIsOver();
        Queue_(102);
    }

    [TestMethod]
    public async Task Watch3_AWeekWithoutTheProgram()
    {
        await Worked();
        var bound = Bound!.Value;
        Passed(101, bound.AddSeconds(-1)); // ended before the bound
        Passed(102, bound.AddDays(1));
        Passed(103, bound.AddDays(2), 599);
        Passed(104, bound.AddDays(3)); // in the program already, its video is deleted
        Passed(105, bound.AddDays(4));
        Passed(106, bound.AddDays(5));
        Passed(107, bound.AddDays(6));
        Change(d => Channel.AddRecording(d, "channel_one", "104"));
        Change(d => d.Connection.Execute("UPDATE recordings SET video_deleted_at = added_at"));
        Closed(7 * 24 * 60);
        await Check();
        Queue_(104); // one length proves nothing
        await Check();
        Queue_(104, 102, 105, 106, 107); // the oldest first
        Assert.AreEqual("103", Rows().Single(r => r.State == StreamState.Skipped).RecordingId);
        Assert.AreEqual(bound, Bound);
        await Check(59);
        Assert.AreEqual(Now.AddHours(-1), Bound);
        asked.Clear();
        await Check(3);
        Assert.IsFalse(asked.Exists(a => a.StartsWith("videos"))); // the search is over
        Closed(10);
        await Check(3);
        Queue_(104, 102, 105, 106, 107);
        Assert.HasCount(5, Rows());
    }

    /// <summary>The bound and what was found are saved together or not at all.</summary>
    [TestMethod]
    [DataRow("INSERT ON streams")]
    [DataRow("UPDATE ON channels WHEN NEW.search_from <> OLD.search_from")]
    public async Task Watch3_ACrashBetweenTheAnswerAndTheBase(string at)
    {
        await Worked();
        var bound = Bound;
        Closed(120);
        await Check(60);
        Passed(101, Now.AddHours(-2)); // seen at the very check that moves the bound
        Change(d => d.Connection.Execute($"CREATE TRIGGER broken AFTER {at} BEGIN SELECT RAISE(ABORT, 'x'); END"));
        await Check();
        Assert.IsEmpty(Rows());
        Assert.AreEqual(bound, Bound);
        Change(d => d.Connection.Execute("DROP TRIGGER broken"));
        Closed(300);
        await Check(2);
        Queue_(101);
        await SearchIsOver();
        Queue_(101);
        Assert.HasCount(1, Rows());
    }

    [TestMethod]
    [DataRow(true, 10)]
    [DataRow(true, 24 * 60)]
    [DataRow(false, 10)]
    [DataRow(false, 24 * 60)]
    public async Task Watch3_ClosedDuringTheStreamOrBeforeItsRecording(bool live, int minutes)
    {
        await Worked();
        this.live[1] = 70000;
        await Check();
        if (!live)
        {
            this.live.Clear();
            await Check();
        }

        this.live.Clear();
        Passed(Video, Now.AddMinutes(5), stream: 70000);
        Closed(minutes);
        await Check(2);
        States(StreamState.Queued);
        Queue_(Video);
        await SearchIsOver();
        Closed(5);
        await Check(2);
        States(StreamState.Queued);
        Queue_(Video);
    }

    /// <summary>The stream began and ended while nobody looked; its recording appears later than the program is back.</summary>
    [TestMethod]
    [DataRow("start", 20, true)]
    [DataRow("sleep", 20, true)]
    [DataRow("connection", 20, true)]
    [DataRow("key", 20, true)]
    [DataRow("start", 59, true)]
    [DataRow("start", 61, false)]
    [DataRow("sleep", 61, false)]
    public async Task Watch3_TheRecordingAppearsAfterTheReturn(string how, int minute, bool found)
    {
        await Worked();
        var bound = Bound;
        if (how is "start" or "sleep")
            bench.Folder.Clock.Time += TimeSpan.FromMinutes(120);
        if (how == "start")
            watching = Start();
        if (how is "connection" or "key")
        {
            twitch = _ => throw new TwitchException(how == "key" ? 401 : null);
            await Check(120);
            twitch = _ => null;
        }

        var end = Now.AddMinutes(-5);
        await Check(minute);
        if (minute < 60)
            Assert.AreEqual(bound, Bound); // neither the poll nor an empty answer moves it
        await Check(minute > 60 ? 1 : 0);
        Passed(101, end);
        await Check(3);
        Queue_(found ? [101] : []);
        await SearchIsOver();
        Queue_(found ? [101] : []);
    }

    [TestMethod]
    public async Task Watch3_ClosedWithinTheHourOfTheSearch()
    {
        await Worked();
        var bound = Bound;
        Closed(120);
        var end = Now.AddMinutes(-5);
        await Check(10);
        Closed(10);
        Passed(101, end);
        Assert.AreEqual(bound, Bound);
        await Check(2);
        Queue_(101);
    }

    /// <summary>A failed check in the middle is no new hour, and the bound waits for a good answer.</summary>
    [TestMethod]
    public async Task Watch3_TheBoundMovesOnlyAfterAGoodAnswer()
    {
        await Worked();
        var bound = Bound;
        Closed(120);
        await Check();
        var start = Now;
        await Check(30);
        twitch = _ => throw new TwitchException(500);
        await Check(2);
        twitch = path => path.StartsWith("videos") ? throw new TwitchException(500) : null;
        await Check(40);
        Assert.AreEqual(bound, Bound);
        twitch = _ => null;
        Passed(101, start.AddMinutes(-5));
        await Check();
        Assert.AreEqual(start, Bound);
        await Check();
        Queue_(101);
    }

    /// <summary>The clock was a day ahead until the bound moved to tomorrow, then it was set right and the program was closed within the hour.</summary>
    [TestMethod]
    [DataRow("close")]
    [DataRow("sleep")]
    public async Task Watch3_ABoundInTheFutureIsPutRight(string how)
    {
        await Worked();
        bench.Folder.Clock.Time += TimeSpan.FromDays(1);
        await SearchIsOver();
        bench.Folder.Clock.Time -= TimeSpan.FromDays(1);
        Assert.IsGreaterThan(Now, Bound!.Value);
        await Check();
        var right = Now;
        Assert.AreEqual(right, Bound);
        await Check(10);
        if (how == "close")
            Closed(120);
        else
            bench.Folder.Clock.Time += TimeSpan.FromMinutes(120);
        Passed(101, right.AddSeconds(-1));
        Passed(102, Now.AddMinutes(-20));
        await Check(2);
        Queue_(102);
        await SearchIsOver();
        Queue_(102);
        Assert.IsLessThan(Now, Bound!.Value);
    }

    /// <summary>Twitch is asked for a hundred recordings: what is older than all of them is lost, but not silently.</summary>
    [TestMethod]
    [DataRow(100, 1, 1)]
    [DataRow(99, 1, 0)]
    [DataRow(100, -1, 0)] // the oldest of them ended before the bound: nothing is lost
    public async Task Watch3_MoreThanAHundredRecordingsAreToldOfInTheLog(int count, int oldest, int lines)
    {
        await Worked();
        var bound = Bound!.Value;
        for (var i = 0; i < count; i++)
            Passed(101 + i, bound.AddMinutes(i == 0 ? oldest : i + 1), 300);
        Closed(7 * 24 * 60);
        await SearchIsOver();
        await Check(3);
        Assert.IsGreaterThan(bound, Bound!.Value);
        log.Dispose();
        var written = string.Concat(Directory.GetFiles(bench.Folder.Data.Logs).Select(File.ReadAllText));
        Assert.HasCount(lines + 1, written.Split("the last 100 recordings"));
    }

    [TestMethod]
    public async Task Watch3_WithoutABoundTheOldRecordingsAreNotTaken()
    {
        Passed(101, Now.AddMinutes(-1));
        Watch();
        twitch = _ => throw new TwitchException(null);
        await Check(); // the first start with this channel, although Twitch did not answer
        var first = Now;
        Assert.AreEqual(first, Bound);
        await Check(120);
        Passed(102, first.AddMinutes(60));
        twitch = _ => null;
        await SearchIsOver();
        Closed(60);
        await Check(2);
        Queue_(102);
    }

    [TestMethod]
    public async Task Watch3_AFormerChannelIsSearchedFromTheButton()
    {
        using (var old = Database.Open(bench.Folder.Data, bench.Folder.Clock, [Database.Migrations[0]]))
            old.Connection.Execute($"INSERT INTO channels VALUES ('{Guid.Empty}', 'channel_one', '{TestFolder.Profile}')");
        users[1] = "channel_one";
        Passed(101, Now);
        await Check(3);
        Assert.IsNull(Bound);
        Assert.IsEmpty(asked);

        Switch("channel_one", true);
        var pressed = Now;
        Assert.AreEqual(pressed, Bound);
        Passed(102, pressed.AddSeconds(-1));
        Passed(103, pressed.AddSeconds(20)); // over before the first check
        await Check(2);
        Queue_(103);
        Assert.IsFalse(Change(d => StreamCommands.Watch(d, Channel_("channel_one").Id, true))); // the second click
        Assert.AreEqual(pressed, Bound);
    }

    [TestMethod]
    public async Task Watch6_WhatPassedWhileNobodyWatchedIsNotTaken()
    {
        await Stream(); // one recording is known
        Passed(Second, Now.AddMinutes(-30), stream: 70000); // the second of the same stream, never seen
        Switch("channel_one", false);
        Passed(101, Now.AddMinutes(2));
        Closed(90);
        await Check(2);
        Switch("channel_one", true);
        await Check(2);
        Switch("channel_one", false);
        Switch("channel_one", true); // at once: a new bound, a new search
        Passed(102, Now.AddSeconds(20));
        await Check(2);
        Queue_(Video, 102);
        await SearchIsOver();
        Closed(90);
        await Check(2);
        Queue_(Video, 102);
        Assert.AreEqual("ChannelUnwatched ChannelWatched ChannelUnwatched ChannelWatched",
            string.Join(' ', bench.Look(TestFolder.Events).Where(e => e.EndsWith("watched", StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>The user presses a button while Twitch is answering.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Watch3_AButtonDuringTheRequest(bool again)
    {
        await Worked();
        Closed(120);
        await Check(60);
        Passed(101, Now.AddMinutes(-90));
        twitch = path =>
        {
            if (!path.StartsWith("videos"))
                return null;
            twitch = _ => null;
            Switch("channel_one", false);
            if (again)
                Switch("channel_one", true);
            return null;
        };
        await Check(3);
        Assert.IsEmpty(Rows());
        if (again)
            Assert.AreEqual(Now.AddMinutes(-2), Bound); // not moved back to the beginning of the former search
    }

    [TestMethod]
    public async Task Watch7_AFoundChannelIsSearchedFromTheFormerBound()
    {
        await Worked();
        var bound = Bound;
        users.Clear();
        await Check(70);
        Assert.IsTrue(Channel_("channel_one").Gone);
        Passed(101, Now.AddMinutes(-60));
        Closed(60);
        await SearchIsOver();
        Assert.AreEqual(bound, Bound);
        Assert.IsEmpty(Rows());
        users[1] = "channel_one";
        await Check(2);
        Queue_(101);
        Assert.AreEqual(bound, Bound);
    }

    /// <summary>The program gave the recording up after an hour, and Twitch showed it later: the next search fills the same row.</summary>
    [TestMethod]
    public async Task Watch3_TheRowWithoutARecordingIsFilled()
    {
        await Worked();
        live[1] = 70000;
        await Check();
        live.Clear();
        await Check(62);
        States(StreamState.NoRecording);
        var ended = Row().EndedAt!.Value;
        Closed(120);
        Passed(101, ended, stream: 70000);
        Passed(102, ended.AddMinutes(1), stream: 70000);
        await Check();
        States(StreamState.WaitsForRecording, StreamState.WaitsForRecording); // the second one has a row of its own
        Assert.AreEqual(("101", ended), (Rows()[0].RecordingId, Rows()[0].EndedAt));
        await Check();
        Queue_(101, 102);
    }

    /// <summary>What the user deleted after the copy does not come back by itself.</summary>
    [TestMethod]
    [DataRow("passed")]
    [DataRow("ready after the bound has moved")]
    [DataRow("no recording")]
    [DataRow("began after")]
    public async Task Win8_TheSearchAfterACopy(string what)
    {
        await Worked();
        if (what == "no recording")
        {
            live[1] = 70000;
            await Check();
            live.Clear();
            await Check(62);
            States(StreamState.NoRecording);
        }

        var copy = Change(d => Backup.Make(d, "test"));
        if (what != "began after")
            Passed(Video, Now.AddMinutes(-1), stream: what == "no recording" ? 70000 : 0);
        Closed(30);
        await Check(2);
        if (what != "began after")
        {
            Queue_(Video);
            await Run();
            Assert.AreEqual(0, (await bench.DoAsync($"delete video {Video} --yes")).Code);
        }

        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.IsTrue(Channel_("channel_one").AfterRestore);
        bench.Started.Clear();
        Closed(30);
        if (what == "began after")
        {
            await Check();
            (live[1], liveSince) = (70000, Now);
            await Check();
            live.Clear();
            Passed(Video, Now, stream: 70000);
            await Check(2);
            Assert.AreEqual(RecordingState.InQueue, bench.Row($"{Video}").State);
            return;
        }

        if (what == "ready after the bound has moved")
            for (var i = 1; i <= 62; i++)
            {
                Length(Hour + i);
                await Check();
            }

        Assert.AreEqual(what != "ready after the bound has moved", Channel_("channel_one").AfterRestore);
        await Check(2);
        Assert.AreEqual(RecordingState.WaitsForUser, bench.Row($"{Video}").State);
        await Run();
        Assert.IsEmpty(bench.Started);
        await SearchIsOver();
        Assert.IsFalse(Channel_("channel_one").AfterRestore);
    }

    /// <summary>The copy does not know what was done with the stream after it; the bound has long moved when the stream ends.</summary>
    [TestMethod]
    [DataRow("cancelled")]
    [DataRow("cancelled, two recordings")]
    [DataRow("skipped in the copy")]
    [DataRow("the clock was ahead")]
    public async Task Win8_AStreamThatGoesOnDuringTheReturn(string what)
    {
        await Worked();
        liveSince = Now;
        if (what == "skipped in the copy")
        {
            live[1] = 70000;
            Passed(Video, Now, 300, 70000);
            await Check();
            live.Clear();
            await Check(2);
            States(StreamState.Skipped);
        }

        var copy = Change(d => Backup.Make(d, "test"));
        live[1] = 70000;
        await Check();
        States(StreamState.Live);
        if (what.StartsWith("cancelled"))
            Assert.IsTrue(Do(ScreenAction.DoNotProcess));
        var isAhead = what == "the clock was ahead";
        bench.Folder.Clock.Time += TimeSpan.FromDays(isAhead ? 365 : 0);
        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        bench.Folder.Clock.Time -= TimeSpan.FromDays(isAhead ? 365 : 0);
        watching = Start();
        await Check();
        await SearchIsOver();
        await SearchIsOver();
        Assert.IsFalse(Channel_("channel_one").AfterRestore);
        live.Clear();
        videos.Clear();
        Passed(Video, Now.AddMinutes(-1), stream: 70000);
        if (what == "cancelled, two recordings")
            Passed(Second, Now, stream: 70000);
        await Check(3);
        Queue_(what == "cancelled, two recordings" ? [Video, Second] : [Video]);
        foreach (var id in InQueue())
            Assert.AreEqual(isAhead ? RecordingState.InQueue : RecordingState.WaitsForUser, bench.Row(id).State);
    }

    /// <summary>The command does not ask Twitch: the row that has the number goes with the recording at once, the others at the first look.</summary>
    [TestMethod]
    [DataRow("skipped")]
    [DataRow("not ready")]
    [DataRow("cancelled")]
    [DataRow("no recording")]
    public async Task Watch2_TheCommandAddTakesTheRowOfItsStream(string what)
    {
        var hasNumber = what is "skipped" or "not ready";
        if (what == "skipped")
            await Stream(300);
        else
        {
            Watch();
            live[1] = 70000;
            await Check();
            if (what == "cancelled")
                Assert.IsTrue(Do(ScreenAction.DoNotProcess));
            live.Clear();
            if (what == "not ready")
                Change(d => d.Write(t => { WatchedStream.Change(t, d.Clock, Row().Id, s => s with { State = StreamState.NotReady, RecordingId = $"{Video}" }); return true; }));
            else
                await Check(62);
            videos.Add((Video, 1, 70000, Hour));
        }

        States(what switch { "skipped" => StreamState.Skipped, "not ready" => StreamState.NotReady, "cancelled" => StreamState.Live, _ => StreamState.NoRecording });
        if (what == "not ready")
        {
            var (code, output) = await bench.DoAsync("run");
            Assert.AreEqual(3, code, output); // STEP-11: also when it has never been in the queue
            Assert.Contains($"{Video}, не готова: откройте ClipForge", output);
        }

        Assert.AreEqual(0, (await bench.DoAsync($"add channel_one {Video}")).Code);
        if (!hasNumber)
        {
            Closed(1);
            await Check();
        }

        Assert.AreEqual((StreamState.Queued, $"{Video}", false), (Row().State, Row().RecordingId, Row().Cancelled));
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        var state = new ScreenState(bench.Look(RecordingsState.Read));
        Assert.IsNotEmpty(RecordingPage.Of(state, $"{Video}")!.Steps);
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
        if (hasNumber)
            Assert.AreEqual("Название", state.Recordings.Items.Single().Title);
        await Check(3);
        States(StreamState.Queued);
    }

    /// <summary>STEP-11: it stands in the queue, and only the button of the window helps.</summary>
    [TestMethod]
    public async Task Step11_RunTellsOfARecordingThatIsNotReady()
    {
        await Stream();
        NotReady(2, downloaded: true);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code); // waits by itself
        await Check(2);
        var (code, output) = await bench.DoAsync("run");
        States(StreamState.NotReady);
        Assert.AreEqual(3, code, output);
        Assert.Contains("итог: ждёт вас — 1", output);
        Assert.Contains($"{Video}, не готова: откройте ClipForge и нажмите «Проверить ещё раз»", output);
        Assert.Contains($"запись {Video}: ждёт вас, не готова; что сделать: откройте ClipForge и нажмите «Проверить ещё раз»", (await bench.DoAsync("status")).Output);
        Do(ScreenAction.DoNotProcess);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
    }

    [TestMethod]
    public async Task Watch4_TheLastRecording()
    {
        Watch();
        Assert.IsNull(await Last());
        Passed(101, Now.AddDays(-3));
        Passed(102, Now.AddDays(-2));
        Assert.AreEqual("102", await Last());
        Passed(103, Now.AddDays(-1));
        closed[103] = new RecordingGoneException("только для подписчиков");
        Passed(104, Now.AddHours(-2), 599);
        Passed(105, Now, stream: 70000);
        live[1] = 70000; // it is still going
        looked.Clear();
        Assert.AreEqual("102", await Last());
        CollectionAssert.AreEqual(new[] { "103", "102" }, looked);
        Assert.IsEmpty(InQueue()); // only the button puts it there
        Assert.AreEqual(PutResult.Queued, (await Put("102")).Result);
        Assert.IsNull(await Last());
        closed[106] = new RefusedException("нет связи");
        Passed(106, Now.AddHours(-1));
        await Assert.ThrowsExactlyAsync<RefusedException>(Last); // we do not know, and an older one is not the last
        users.Clear();
        Assert.IsNull(await Last());
    }

    private async Task<string?> Last() => (await Hand.LastAsync(Channel_("channel_one").Id, default))?.Recording.Id;

    [TestMethod]
    public async Task Watch4_AClosedRecordingInTheProgramDoesNotHideTheOpenOneBeforeIt()
    {
        Watch();
        Passed(101, Now.AddDays(-2));
        Passed(102, Now.AddDays(-1));
        await Put("102");
        Assert.IsNull(await Last()); // open and known
        closed[102] = new RecordingGoneException("только для подписчиков");
        Assert.AreEqual("101", await Last());
        await Put("101");
        Assert.IsNull(await Last());
    }

    /// <summary>A program is started for every question.</summary>
    [TestMethod]
    public async Task Watch4_NoMoreThanTenAreAskedAbout()
    {
        Watch();
        for (var id = 101; id <= 111; id++)
        {
            Passed(id, Now.AddDays(id - 120));
            if (id > 101)
                closed[id] = new RecordingGoneException("только для подписчиков");
        }

        Assert.IsNull(await Last()); // the eleventh is open
        CollectionAssert.AreEqual(Enumerable.Range(0, 10).Select(i => $"{111 - i}").ToList(), looked);
        closed.Remove(102);
        Assert.AreEqual("102", await Last()); // the tenth is still asked about
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task Watch4_AnUnclearAnswerIsNotAClosedRecording(bool sure, bool notReady)
    {
        Watch();
        Passed(101, Now.AddDays(-2));
        Passed(102, Now);
        closed[102] = new RecordingGoneException("x", sure, notReady);
        await Assert.ThrowsExactlyAsync<RecordingGoneException>(Last);
        closed.Clear();
        Assert.AreEqual("102", await Last());
    }

    [TestMethod]
    [DataRow("101")]
    [DataRow("https://www.twitch.tv/videos/101?t=1h")]
    [DataRow("m.twitch.tv/videos/101")]
    public async Task Watch5_ALinkOrANumber(string link)
    {
        Watch();
        Switch("channel_one", false); // the user may ask even so
        Passed(101, Now.AddDays(-30));
        Assert.AreEqual((PutResult.Queued, "channel_one"), await Put(link));
        Assert.AreEqual((PutResult.AlreadyThere, null), await Put(link));
        Queue_(101);
        Assert.IsEmpty(Rows());
        Assert.AreEqual("User|Название", bench.Look(d => d.Connection.Scalar<string>(
            "SELECT actor || '|' || title FROM journal j JOIN recordings r ON r.id = j.recording_id WHERE event = 'RecordingAdded'")));
    }

    [TestMethod]
    [DataRow("https://example.com/videos/101")]
    [DataRow("https://www.twitch.tv/channel_one/clip/Abc")]
    [DataRow("https://www.twitch.tv.example.com/videos/101")]
    [DataRow("channel_one")]
    [DataRow("")]
    public async Task Watch5_NotALink(string link)
    {
        Watch();
        await Assert.ThrowsExactlyAsync<RefusedException>(() => Put(link));
        Assert.IsEmpty(asked);
        Assert.IsEmpty(InQueue());
    }

    [TestMethod]
    [DataRow("other channel")]
    [DataRow("upload")]
    [DataRow("not found")]
    [DataRow("empty answer")]
    [DataRow("no answer about the recording")]
    [DataRow("no answer about the stream")]
    public async Task Watch5_WhatIsNotTaken(string what)
    {
        Watch();
        Watch("channel_two", 2);
        Passed(101, Now.AddDays(-1));
        if (what == "other channel")
            videos[0] = videos[0] with { User = 2 };
        if (what == "upload")
            uploads.Add(101);
        if (what == "empty answer")
            videos.Clear();
        twitch = path => what switch
        {
            "not found" when path.StartsWith("videos") => throw new TwitchException(404),
            "no answer about the recording" when path.StartsWith("videos") => throw new TwitchException(null),
            "no answer about the stream" when path.StartsWith("streams") => throw new TwitchException(500),
            _ => null,
        };
        if (what.StartsWith("no answer"))
            await Assert.ThrowsExactlyAsync<TwitchException>(() => Put("101"));
        else
            Assert.AreEqual(what switch
            {
                "other channel" => (PutResult.OtherChannel, "channel_two"),
                "upload" => (PutResult.NotAStream, "channel_one"),
                _ => (PutResult.NotFound, null),
            }, await Put("101"));
        Assert.IsEmpty(InQueue());
        Assert.IsEmpty(Rows());
    }

    /// <summary>Rule 2 of docs/INVARIANTS.md: a link opens nothing that is closed to a viewer.</summary>
    [TestMethod]
    public async Task Watch5_AClosedRecordingIsNotDownloaded()
    {
        Watch();
        Passed(101, Now.AddDays(-1));
        await Put("101");
        bench.Behaviors[StepName.Video] = (_, _, _) => throw new RecordingGoneException("только для подписчиков");
        await Run();
        Assert.AreEqual(StepState.Unavailable, bench.Step(StepName.Video, "101").State);
        Assert.IsFalse(File.Exists(bench.Folder.Data.Video("101")));
        await Run();
        await Check(3);
        Assert.AreEqual(1, bench.Count(StepName.Video, "101")); // and not asked again
    }

    [TestMethod]
    public async Task Watch5_AShortRecordingWaitsForItsButton()
    {
        Watch();
        Passed(101, Now.AddDays(-1), 599);
        Assert.AreEqual(PutResult.Skipped, (await Put("101")).Result);
        Assert.AreEqual(PutResult.Skipped, (await Put("101")).Result);
        States(StreamState.Skipped);
        Assert.IsEmpty(InQueue());
        Assert.IsTrue(Do(ScreenAction.ProcessAnyway));
        Queue_(101);

        live[1] = 70000; // short only because it goes on
        Passed(102, Now, 300, 70000);
        Assert.AreEqual(PutResult.Queued, (await Put("102")).Result);
    }

    /// <summary>WATCH-2: just after the end the length still grows, and only a ready one is too short.</summary>
    [TestMethod]
    [DataRow("waits", 620)]
    [DataRow("waits", 590)]
    [DataRow("live", 620)]
    [DataRow("not ready", 620)]
    [DataRow("cancelled", 620)]
    [DataRow("never seen", 620)]
    [DataRow("never seen", 590)]
    [DataRow("not watched", 620)]
    public async Task Watch5_ALinkJustAfterTheEnd(string row, int ready)
    {
        await Worked();
        if (row == "not watched")
            Switch("channel_one", false);
        if (row is not ("never seen" or "not watched"))
        {
            live[1] = 70000;
            await Check();
            if (row == "cancelled")
                Do(ScreenAction.DoNotProcess);
            live.Clear();
            if (row != "live")
                await Check();
            if (row == "not ready")
                Change(d => d.Write(t => { WatchedStream.Change(t, d.Clock, Row().Id, s => s with { State = StreamState.NotReady }); return true; }));
        }

        Passed(Video, row is "never seen" or "not watched" ? Now : Now.AddHours(-2), 590, 70000);
        Assert.AreEqual(PutResult.Waits, (await Put($"{Video}")).Result);
        States(StreamState.WaitsForRecording);
        Assert.IsFalse(Row().Cancelled);
        Length(ready - 5);
        await Check();
        Length(ready);
        await Check();
        States(StreamState.WaitsForRecording);
        await Check();
        States(ready < 600 ? StreamState.Skipped : StreamState.Queued);
        Queue_(ready < 600 ? [] : [Video]);
    }

    /// <summary>The user gives the link of a recording the program has given up: the day and the count anew.</summary>
    [TestMethod]
    public async Task Watch5_ANotReadyRecordingBeginsAnew()
    {
        await Worked();
        live[1] = 70000;
        await Check();
        live.Clear();
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        Change(d => d.Write(t => { WatchedStream.Change(t, d.Clock, Row().Id, s => s with { State = StreamState.NotReady, Rejected = 1 }); return true; }));
        Closed(3 * 24 * 60);
        Assert.AreEqual(PutResult.Queued, (await Put($"{Video}")).Result);
        NotReady(1, downloaded: true);
        await Run();
        States(StreamState.WaitsForRecording);
        await Check(2);
        await Run();
        Queue_(Video);
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    /// <summary>WATCH-2: by hand is a return of a cancelled stream too.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Watch5_ACancelledStreamIsReturnedByItsLink(bool isLive)
    {
        Watch();
        live[1] = 70000;
        await Check();
        Do(ScreenAction.DoNotProcess);
        videos.Add((Video, 1, 70000, Hour));
        if (!isLive)
            live.Clear();
        Closed(1);
        await Check(3);
        Assert.IsEmpty(InQueue());
        Assert.AreEqual(PutResult.Queued, (await Put($"{Video}")).Result);
        Assert.AreEqual((StreamState.Queued, $"{Video}", false), (Row().State, Row().RecordingId, Row().Cancelled));
        await Check();
        States(isLive ? StreamState.Live : StreamState.Queued);
        await Run();
        Assert.AreEqual(isLive ? 0 : 1, bench.Count(StepName.Video, $"{Video}")); // a stream that goes on is waited for
        live.Clear();
        await Check(3);
        await Run();
        Queue_(Video);
        Assert.AreEqual((1, RecordingState.Finished), (bench.Count(StepName.Video, $"{Video}"), bench.Row($"{Video}").State));
        States(StreamState.Queued);
    }
}
