using System.Text.Json;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>WATCH-1, WATCH-2, WATCH-6, WATCH-7: the clock is moved by hand, Twitch is a model that answers in the form of its documentation, without the network.</summary>
[TestClass]
public sealed partial class WatchingTests : IDisposable
{
    private const int Hour = 3600, Video = 9000001, Second = 9000002;

    private readonly Bench bench = new();
    private readonly List<string> asked = [];
    private readonly Dictionary<int, string> users = []; // the number → the name, as Twitch has them now
    private readonly Dictionary<int, int> live = []; // the channel → the stream
    private readonly List<(int Id, int User, int Stream, int Seconds)> videos = [];
    private readonly Dictionary<int, DateTimeOffset> began = []; // the recordings that did not begin at the usual time
    private readonly HashSet<int> uploads = [];
    private readonly TechLog log;
    private Func<string, JsonElement?> twitch = _ => null; // null: the ordinary answer
    private Watching watching;
    private int queued;
    private DateTimeOffset liveSince = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);

    public WatchingTests()
    {
        Directory.CreateDirectory(bench.Folder.Data.Logs);
        log = TechLog.Daily(bench.Folder.Data.Logs, bench.Folder.Clock);
        watching = Start();
    }

    public void Dispose()
    {
        log.Dispose();
        var written = string.Concat(Directory.GetFiles(bench.Folder.Data.Logs).Select(File.ReadAllText));
        foreach (var secret in new[] { "channel_", "Название", "70000" }) // LOG-2
            Assert.DoesNotContain(secret, written);
        bench.Dispose();
    }

    private Watching Start() => new(bench.Folder.Data, bench.Around, log, Ask, () => queued++);

    private Task<JsonElement> Ask(string path, CancellationToken cancel)
    {
        asked.Add(path);
        if (twitch(path) is { } other)
            return Task.FromResult(other);
        var values = path[(path.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=')).ToLookup(p => p[0], p => p[1]);
        Assert.IsLessThanOrEqualTo(100, values["id"].Count() + values["login"].Count() + values["user_id"].Count());
        return Task.FromResult(Json(path.Split('?')[0] switch
        {
            "users" => users.Where(u => values["id"].Contains($"{u.Key}") || values["login"].Contains(u.Value))
                .Select(u => (object)new { id = $"{u.Key}", login = u.Value, display_name = u.Value.ToUpperInvariant(), type = "", broadcaster_type = "partner" }),
            "streams" => live.Where(s => values["user_id"].Contains($"{s.Key}")).Take(int.Parse(values["first"].SingleOrDefault() ?? "20"))
                .Select(s => (object)new { id = $"{s.Value}", user_id = $"{s.Key}", user_login = "x", type = "live", title = "Название", viewer_count = 5, started_at = $"{liveSince:yyyy-MM-dd'T'HH:mm:ss'Z'}" }),
            "videos" => videos.Where(v => values["id"].Contains($"{v.Id}") || values["user_id"].Contains($"{v.User}") && values["type"].Single() == "archive" && !uploads.Contains(v.Id))
                .Select(v => (object)new
                {
                    id = $"{v.Id}",
                    stream_id = $"{v.Stream}",
                    user_id = $"{v.User}",
                    user_login = users.GetValueOrDefault(v.User),
                    title = "Название",
                    created_at = began.TryGetValue(v.Id, out var at) ? $"{at:yyyy-MM-dd'T'HH:mm:ss'Z'}" : $"2026-12-26T10:00:{v.Id % 10:00}Z",
                    viewable = "public",
                    type = uploads.Contains(v.Id) ? "upload" : "archive",
                    duration = $"{v.Seconds / Hour}h{v.Seconds / 60 % 60}m{v.Seconds % 60}s",
                }).Reverse(), // the newest first
            _ => throw new InvalidOperationException(path),
        }));
    }

    private static JsonElement Json(IEnumerable<object> rows) => JsonSerializer.SerializeToElement(new { data = rows, pagination = new { } });

    /// <summary>A channel watched since it was added, as `channel set` makes it; its number at Twitch is 1.</summary>
    private void Watch(string name = "channel_one", int number = 1)
    {
        Change(d => Channel.Set(d, Profile.Parse($$"""{"name": "{{name}}", "selection_card": "x", "camera": [[0, 0, 400, 300]]}""")));
        if (number > 0)
            users[number] = name;
    }

    private T Change<T>(Func<Database, T> change)
    {
        using var database = bench.Folder.Open();
        return change(database);
    }

    private void Switch(string name, bool on) => Assert.IsTrue(Change(d => StreamCommands.Watch(d, Channel_(name).Id, on)));

    private async Task Check(int minutes = 1)
    {
        for (var i = 0; i < minutes; i++)
        {
            bench.Folder.Clock.Time += TimeSpan.FromMinutes(1);
            await watching.LookAsync(default);
        }
    }

    /// <summary>WATCH-3: the hour of the search after a start, in steps shorter than a break.</summary>
    private async Task SearchIsOver()
    {
        for (var i = 0; i < 16; i++)
        {
            bench.Folder.Clock.Time += TimeSpan.FromMinutes(3);
            await Check();
        }

        asked.Clear();
    }

    /// <summary>The length is another one at every check: once an hour, and every minute of the last hour (a whole day by minutes takes too long on CI).</summary>
    private async Task Grows(int minutes)
    {
        for (var i = 1; i <= minutes; i++)
        {
            if (i > 1 && minutes - i >= 60)
            {
                bench.Folder.Clock.Time += TimeSpan.FromMinutes(59);
                i += 59;
            }

            Length(Hour + i);
            await Check();
            Assert.AreEqual(StreamState.WaitsForRecording, Row().State, $"{i}");
        }
    }

    private void Length(int seconds, int video = Video) => videos[videos.FindIndex(v => v.Id == video)] = videos.Single(v => v.Id == video) with { Seconds = seconds };

    private List<WatchedStream> Rows() => bench.Look(d => WatchedStream.Read(d.Connection));
    private WatchedStream Row() => Rows().Single();
    private List<string> InQueue() => bench.Look(d => Queue.Read(d).ConvertAll(r => r.Id));
    private WatchedChannel Channel_(string name) => bench.Look(d => WatchedChannel.Read(d.Connection).Single(c => c.Name == name));
    private bool Do(ScreenAction what, long? row = null) => Change(d => StreamCommands.Do(d, row ?? Row().Id, what));
    private Task Run() => bench.DoAsync("run");

    private void States(params StreamState[] states) => CollectionAssert.AreEqual(states, Rows().ConvertAll(r => r.State), string.Join(' ', Rows().Select(r => r.State)));

    /// <summary>The recording is in the queue: live, the end, two equal lengths.</summary>
    private async Task Stream(int seconds = Hour)
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, seconds));
        await Check();
        States(StreamState.Live);
        live.Clear();
        await Check(2);
    }

    /// <summary>SRC-3 says "not ready" to the first downloads, before or after them; then the ordinary work.</summary>
    private void NotReady(int times, bool downloaded)
    {
        var left = times;
        bench.Behaviors[StepName.Video] = (_, _, _) => Task.FromResult<StepResult?>(left-- > 0 ? new StepResult.NotReady("стрим ещё идёт, или запись не готова", downloaded) : null);
    }

    [TestMethod]
    public async Task Watch1_ManyChannelsAreOneRequest()
    {
        for (var i = 1; i <= 20; i++)
            Watch($"channel_{i}", i);
        for (var i = 1; i <= 20; i++)
            live[i] = 70000 + i;
        await Check();
        Assert.HasCount(2, asked);
        Assert.StartsWith("users?login=channel_1&login=channel_2&", asked[0]);
        Assert.AreEqual($"streams?first=100&{string.Join('&', Enumerable.Range(1, 20).Select(i => $"user_id={i}"))}", asked[1]);
        Assert.HasCount(20, Rows()); // more than Twitch gives without `first`
        asked.Clear();
        await Check();
        Assert.StartsWith("users?id=1&id=2&", asked[0]); // WATCH-7: by the number from now on

        for (var i = 21; i <= 101; i++)
            Watch($"channel_{i}", i);
        asked.Clear();
        await Check();
        CollectionAssert.AreEqual(new[] { "users", "users", "streams", "streams" }, asked.ConvertAll(a => a.Split('?')[0]));
    }

    [TestMethod]
    public async Task Watch3_AFormerChannelIsNotAskedAboutUntilTheButton()
    {
        using (var old = Database.Open(bench.Folder.Data, bench.Folder.Clock, [Database.Migrations[0]]))
            old.Connection.Execute($"INSERT INTO channels VALUES ('{Guid.Empty}', 'channel_one', '{TestFolder.Profile}')");
        (users[1], live[1]) = ("channel_one", 70000);
        await Check(3);
        Watch(); // `channel set` again does not begin it either
        await Check(3);
        Assert.IsEmpty(asked);
        Assert.IsEmpty(Rows());
        Assert.IsFalse(Shown().Polls);

        Switch("channel_one", true);
        await Check();
        States(StreamState.Live);
        Assert.IsTrue(Shown().Polls);
    }

    private ChannelsState Shown() => bench.Look(d => ChannelsState.Read(d.Connection, watching.Last))!;

    [TestMethod]
    public async Task Watch2_TheWholeWayOfAStream()
    {
        Watch();
        Assert.IsNull(bench.Look(d => ChannelsState.Read(d.Connection, watching.Last))); // SET-6: nothing is said before the first check
        await Check();
        Assert.IsEmpty(Rows());
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check(5); // the length does not change while it is live
        States(StreamState.Live);
        Assert.AreEqual((new ChannelItem("channel_one", true, true, false), true), (Shown().Items.Single(), Shown().Polls));
        Assert.AreEqual(("Название", new DateTimeOffset(2026, 12, 26, 10, 0, 0, TimeSpan.Zero), null), (Row().Title, Row().StartedAt, Row().EndedAt));

        live.Clear();
        await Check();
        Assert.AreEqual((StreamState.WaitsForRecording, $"{Video}", bench.Folder.Clock.Time), (Row().State, Row().RecordingId, Row().EndedAt));
        Assert.IsFalse(Shown().Items.Single().Live);
        Length(Hour + 60);
        await Check();
        States(StreamState.WaitsForRecording);
        Assert.IsEmpty(InQueue());
        Assert.AreEqual(0, queued);
        await Check();
        States(StreamState.Queued);
        Assert.AreEqual(1, queued); // the loop is told
        asked.Clear();
        watching = Start();
        await Check(58);
        Assert.IsTrue(asked.Exists(a => a.StartsWith("videos"))); // for an hour after the end: perhaps there is another one
        await SearchIsOver();
        await Check(3);
        Assert.IsFalse(asked.Exists(a => a.StartsWith("videos")));
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
        Assert.AreEqual("Название", bench.Look(d => d.Connection.Scalar<string>("SELECT title FROM recordings")));
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    [TestMethod]
    [DataRow(599, 599, StreamState.Skipped)]
    [DataRow(600, 600, StreamState.Queued)]
    [DataRow(590, 620, StreamState.Queued)]
    public async Task Watch2_TenMinutes(int first, int then, StreamState state)
    {
        await Stream(first);
        if (first != then)
        {
            Watch("channel_two", 2);
            live[2] = 70001;
            videos.Add((Second, 2, 70001, first));
            await Check();
            live.Clear();
            await Check();
            Length(then, Second);
            await Check();
            Assert.AreEqual(StreamState.WaitsForRecording, Rows()[1].State); // the short length was seen once: not decided by it
            await Check();
            Assert.AreEqual(state, Rows()[1].State);
            return;
        }

        States(state);
        Assert.HasCount(state == StreamState.Queued ? 1 : 0, InQueue());
        if (state == StreamState.Queued)
            return;
        await Check(60);
        asked.Clear();
        await Check(3);
        Assert.IsFalse(asked.Exists(a => a.StartsWith("videos")));
        States(StreamState.Skipped);
        Assert.IsTrue(Do(ScreenAction.ProcessAnyway));
        Assert.IsFalse(Do(ScreenAction.ProcessAnyway)); // the second click
        NotReady(1, downloaded: false);
        await Run();
        States(StreamState.WaitsForRecording);
        await Check(2);
        States(StreamState.Queued); // the ten minutes are not looked at again
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    [TestMethod]
    [DataRow(59, true)]
    [DataRow(61, false)]
    public async Task Watch2_TheHourOfLookingForTheRecording(int minute, bool found)
    {
        Watch();
        live[1] = 70000;
        await Check();
        live.Clear();
        await Check(); // the end
        await Check(minute - 1);
        if (minute > 60)
            States(StreamState.NoRecording);
        videos.Add((Video, 1, 70000, Hour));
        await Check(3);
        States(found ? StreamState.Queued : StreamState.NoRecording);
        if (found)
            return;
        Assert.IsTrue(Do(ScreenAction.CheckAgain)); // WIN-5: to the waiting, not to the queue
        States(StreamState.WaitsForRecording);
        await Check(2);
        States(StreamState.Queued);
        Assert.IsFalse(Do(ScreenAction.CheckAgain));
    }

    [TestMethod]
    public async Task Watch2_NoRecordingIsSaidOnlyAfterAGoodCheck()
    {
        Watch();
        live[1] = 70000;
        await Check();
        live.Clear();
        await Check();
        twitch = path => path.StartsWith("videos") ? throw new TwitchException(503) : null;
        await Check(200);
        States(StreamState.WaitsForRecording);
        twitch = _ => null;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        twitch = path => path.StartsWith("videos") ? throw new TwitchException(503) : null;
        await Check();
        twitch = _ => null;
        await Check(); // the bad check between two equal lengths does not count
        States(StreamState.Queued);
    }

    [TestMethod]
    [DataRow("users")]
    [DataRow("streams")]
    [DataRow("videos")]
    public async Task Watch7_WeDoNotKnowChangesNothing(string request)
    {
        Watch();
        Watch("channel_two", 2);
        (live[1], live[2]) = (70000, 70001);
        await Check();
        if (request == "videos")
        {
            live.Remove(2);
            await Check();
        }

        var (rows, channels) = (Rows(), bench.Look(d => WatchedChannel.Read(d.Connection)));
        foreach (var bad in new Func<JsonElement>[] { () => throw new TwitchException(null), () => throw new TwitchException(500), () => throw new TwitchException(429),
            () => JsonSerializer.SerializeToElement(new { }), () => Json([new { id = "x" }]), () => Json([new { id = "5", login = 5, user_id = (string?)null }]) })
        {
            twitch = path => path.StartsWith(request) ? bad() : null;
            await Check(70);
            CollectionAssert.AreEqual(rows, Rows());
            CollectionAssert.AreEqual(channels, bench.Look(d => WatchedChannel.Read(d.Connection)));
            Assert.AreEqual(request == "videos", Shown().Polls); // SET-6
            Assert.IsTrue(Shown().Items[0].Live);
        }

        Assert.IsLessThan(20, string.Concat(File.ReadLines(ReadLog())).Split("watching").Length); // once for every trouble, not every minute
    }

    private string ReadLog()
    {
        var copy = Path.Combine(bench.Folder.Data.Root, "copy.txt");
        using var file = new FileStream(Directory.GetFiles(bench.Folder.Data.Logs).First(), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        File.WriteAllText(copy, new StreamReader(file).ReadToEnd());
        return copy;
    }

    [TestMethod]
    public async Task Watch1_AFailureOfOneChannelDoesNotHoldTheOthers()
    {
        Watch();
        Watch("channel_two", 2);
        (live[1], live[2]) = (70000, 70001);
        videos.AddRange([(Video, 1, 70000, Hour), (Second, 2, 70001, Hour)]);
        await Check();
        live.Clear();
        twitch = path => path.StartsWith("videos?user_id=1&") ? throw new TwitchException(404) : null;
        await Check(2);
        States(StreamState.WaitsForRecording, StreamState.Queued);
    }

    [TestMethod]
    public async Task Watch2_AStreamLostInOneAnswerIsTheSameStream()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        live.Clear();
        await Check();
        States(StreamState.WaitsForRecording);
        live[1] = 70000;
        await Check();
        Assert.AreEqual((StreamState.Live, null, null), (Row().State, Row().EndedAt, Row().LastLength));
        live.Clear();
        await Check();
        States(StreamState.WaitsForRecording); // the length seen before does not count
        await Check();
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
        live[1] = 70000; // and once more, already in the queue
        await Check();
        States(StreamState.Live);
        await Run();
        Assert.IsEmpty(bench.Started); // nothing of it begins
        live.Clear();
        await Check(2);
        States(StreamState.Queued);
        await Run();
        Assert.AreEqual(1, bench.Count(StepName.Video, $"{Video}"));
    }

    [TestMethod]
    public async Task Watch2_EveryPartOfABrokenStreamIsOnItsOwn()
    {
        Watch();
        live[1] = 70000;
        await Check();
        watching = Start();
        live[1] = 70001; // the former one ends by its number
        videos.Add((Video, 1, 70000, 40 * 60));
        await Check(2);
        States(StreamState.Queued, StreamState.Live);
        videos.Add((Second, 1, 70001, 40 * 60));
        live[1] = 70002;
        videos.Add((9000003, 1, 70002, 599));
        await Check(2);
        live.Clear();
        await Check(2);
        States(StreamState.Queued, StreamState.Queued, StreamState.Skipped);
        CollectionAssert.AreEqual(new[] { $"{Video}", $"{Second}" }, InQueue());
    }

    [TestMethod]
    public async Task Watch2_TwoRecordingsOfOneStream()
    {
        Watch();
        live[1] = 70000;
        videos.AddRange([(Video, 1, 70000, Hour), (Second, 1, 70000, 2 * Hour), (9000003, 1, 69999, Hour)]); // the last one is of a stream nobody saw
        await Check();
        live.Clear();
        await Check(3);
        States(StreamState.Queued, StreamState.Queued);
        CollectionAssert.AreEqual(new[] { $"{Video}", $"{Second}" }, InQueue());
        CollectionAssert.AreEqual(new[] { "70000", "70000" }, Rows().ConvertAll(r => r.StreamId));
    }

    [TestMethod]
    [DataRow(59, true)]
    [DataRow(61, false)]
    public async Task Watch2_TheSecondRecordingComesLater(int minute, bool found)
    {
        await Stream();
        await Check(minute - 3);
        videos.Add((Second, 1, 70000, Hour));
        await Check(3);
        CollectionAssert.AreEqual(found ? [$"{Video}", $"{Second}"] : new[] { $"{Video}" }, InQueue());
    }

    [TestMethod]
    [DataRow("no recording")]
    [DataRow("never ready")]
    [DataRow("another one")]
    public async Task Watch2_TheClockWasAhead(string what)
    {
        Watch();
        live[1] = 70000;
        await Check();
        bench.Folder.Clock.Time += TimeSpan.FromDays(30);
        live.Clear();
        if (what != "no recording")
            videos.Add((Video, 1, 70000, Hour));
        await Check(what == "another one" ? 2 : 1);
        bench.Folder.Clock.Time -= TimeSpan.FromDays(30);
        if (what == "never ready")
            await Grows((24 * 60) - 1);
        else
            await Check(59);

        States(what == "another one" ? StreamState.Queued : StreamState.WaitsForRecording);
        for (var i = 1; i <= 3; i++)
        {
            if (what == "never ready")
                Length(i);
            await Check();
        }

        asked.Clear();
        await Check();
        States(what switch { "no recording" => StreamState.NoRecording, "never ready" => StreamState.NotReady, _ => StreamState.Queued });
        Assert.IsFalse(asked.Exists(a => a.StartsWith("videos")));
    }

    [TestMethod]
    public async Task Watch2_TheLengthIsForgottenWhenTheRecordingIsNotInTheAnswer()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        live.Clear();
        await Check();
        videos.Clear();
        await Check();
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        States(StreamState.WaitsForRecording);
        await Check();
        States(StreamState.Queued);
    }

    /// <summary>What the user cancelled during the step stays cancelled.</summary>
    [TestMethod]
    public async Task Src3_NotReadyDoesNotReturnACancelledRecording()
    {
        await Stream();
        bench.Behaviors[StepName.Video] = (job, _, _) =>
        {
            Queue.Cancel(job.Database, job.Recording);
            return Task.FromResult<StepResult?>(new StepResult.NotReady("", Downloaded: true));
        };
        await Run();
        Assert.AreEqual((StreamState.Queued, 0), (Row().State, Row().Rejected));
        Assert.AreEqual(RecordingState.Cancelled, bench.Row($"{Video}").State);
        await Check(3);
        await Run();
        Assert.AreEqual(1, bench.Count(StepName.Video, $"{Video}"));
    }

    /// <summary>SRC-6: the video is there already, so the chat does not hold the recording.</summary>
    [TestMethod]
    public async Task Src3_NotReadyAtTheChatIsNoChat()
    {
        await Stream();
        bench.Behaviors[StepName.Chat] = (_, _, _) => throw new RecordingGoneException("стрим ещё идёт, или запись не готова", notReady: true);
        await Run();
        States(StreamState.Queued);
        Assert.AreEqual((RecordingState.Finished, "none"), (bench.Row($"{Video}").State, bench.Row($"{Video}").Chat));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Src3_NotReadyGoesBackToWaiting(bool downloaded)
    {
        await Stream();
        var since = Row().WaitSince;
        NotReady(1, downloaded);
        await Run();
        Assert.AreEqual((StreamState.WaitsForRecording, null, downloaded ? 1 : 0), (Row().State, Row().LastLength, Row().Rejected));
        Assert.AreEqual(since, Row().WaitSince); // the day goes on
        Assert.AreEqual((StepState.Queued, 0L, null), (bench.Step(StepName.Video, $"{Video}").State, bench.Step(StepName.Video, $"{Video}").Attempts, bench.Step(StepName.Video, $"{Video}").Reason));
        await Run();
        Assert.AreEqual(1, bench.Count(StepName.Video, $"{Video}")); // it waits
        await Check();
        States(StreamState.WaitsForRecording); // two new checks
        await Check();
        States(StreamState.Queued);
        await Run();
        Assert.AreEqual(2, bench.Count(StepName.Video, $"{Video}"));
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    [TestMethod]
    public async Task Src3_WithoutAStreamItIsUnavailable()
    {
        await bench.FillAsync();
        NotReady(1, downloaded: false);
        await Run();
        Assert.AreEqual((StepState.Unavailable, "стрим ещё идёт, или запись не готова"), (bench.Step(StepName.Video).State, bench.Step(StepName.Video).Reason));
    }

    /// <summary>The recording is downloaded again once, however the waiting went between; then the user decides.</summary>
    [TestMethod]
    [DataRow("nothing")]
    [DataRow("restart")]
    [DataRow("live again")]
    public async Task Watch2_TheSecondFileNotTakenIsTheEnd(string between)
    {
        await Stream();
        NotReady(3, downloaded: true);
        await Run();
        if (between == "restart")
            watching = Start();
        if (between == "live again")
        {
            live[1] = 70000;
            await Check(2);
            States(StreamState.Live);
            live.Clear();
        }

        await Check(2);
        States(StreamState.Queued);
        await Run();
        Assert.AreEqual((StreamState.NotReady, 2, true), (Row().State, Row().Rejected, Row().WasNotReady));
        await NobodyAsks();
        Assert.AreEqual(2, bench.Count(StepName.Video, $"{Video}"));
        Assert.AreEqual("Запись не готова: скачали дважды, оба раза она ещё менялась", Words());

        Assert.IsTrue(Do(ScreenAction.CheckAgain)); // the count anew
        Assert.AreEqual((0, true), (Row().Rejected, Row().WasNotReady));
        await Check(2);
        await Run();
        States(StreamState.WaitsForRecording);
        await Check(2);
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    private string Words() => bench.Look(d => RecordingsState.Read(d) is var all ? all.Items.Count > 0 ? RecordingWords.Of(all, all.Items[0]).Line : RecordingWords.Of(all, all.Streams[0]).Line : "");

    /// <summary>Not a request about the recording, not a start of its step, for more than a day and after a restart.</summary>
    private async Task NobodyAsks()
    {
        var (rows, started) = (Rows(), bench.Started.Count);
        await SearchIsOver();
        await Check(3);
        Assert.IsFalse(asked.Exists(a => a.StartsWith("videos")));
        watching = Start();
        bench.Folder.Clock.Time += TimeSpan.FromDays(2);
        await SearchIsOver();
        await Check(3);
        await Run();
        Assert.IsFalse(asked.Exists(a => a.StartsWith("videos")));
        Assert.HasCount(started, bench.Started);
        CollectionAssert.AreEqual(rows, Rows());
    }

    [TestMethod]
    public async Task Watch2_ADayOfWaiting()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        live.Clear();
        await Check();
        await Grows((24 * 60) - 1);

        Length(1);
        await Check();
        States(StreamState.WaitsForRecording); // one check after the day is not enough
        Length(2);
        await Check();
        Assert.AreEqual((StreamState.NotReady, true), (Row().State, Row().WasNotReady));
        Assert.AreEqual("Запись не готова: Twitch не закончил её за сутки", Words());
        await NobodyAsks();
        Assert.IsEmpty(InQueue());

        // "Check again": the day anew.
        Assert.IsTrue(Do(ScreenAction.CheckAgain));
        for (var i = 1; i < 23 * 60; i += 60)
        {
            bench.Folder.Clock.Time += TimeSpan.FromHours(1);
            Length(Hour + i);
            await Check();
            States(StreamState.WaitsForRecording);
        }

        await Check();
        States(StreamState.Queued);
    }

    [TestMethod]
    public async Task Watch2_AfterTheDayNotReadyFromSrc3IsTheEnd()
    {
        await Stream();
        bench.Folder.Clock.Time += TimeSpan.FromHours(24);
        NotReady(1, downloaded: false);
        await Run();
        Assert.AreEqual((StreamState.NotReady, 0), (Row().State, Row().Rejected));
        Assert.IsTrue(bench.Row($"{Video}").Held);
    }

    [TestMethod]
    public async Task Watch2_ThePcWasOffForTwoDays()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        live.Clear();
        await Check();
        Length(2 * Hour);
        watching = Start();
        bench.Folder.Clock.Time += TimeSpan.FromDays(2);
        await Check();
        States(StreamState.WaitsForRecording);
        await Check();
        States(StreamState.Queued);
        Assert.IsFalse(Row().WasNotReady);
    }

    /// <summary>The same number is live again after three minutes; when the video is on the disk the rest has a row of its own.</summary>
    [TestMethod]
    [DataRow("before")]
    [DataRow("during")]
    [DataRow("after")]
    [DataRow("deleted")]
    public async Task Watch2_LiveAgainWithTheSameNumber(string when)
    {
        await Stream();
        if (when == "before")
        {
            live[1] = 70000;
            await Check(3);
            Assert.AreEqual((StreamState.Live, null), (Row().State, Row().LastLength));
        }
        else if (when == "during")
        {
            var (first, during) = (true, new List<WatchedStream>());
            bench.Behaviors[StepName.Video] = async (_, _, _) =>
            {
                if (!first)
                    return null;
                first = false;
                live[1] = 70000;
                await Check(3);
                during = Rows(); // looked at below: the loop would catch a failure here
                return new StepResult.NotReady("", Downloaded: true);
            };
            await Run();
            Assert.AreEqual(StreamState.Queued, during.Single().State); // the download is not touched, and there is no second row
            await Check();
            States(StreamState.Live);
        }
        else
        {
            await Run();
            if (when == "deleted")
            {
                await bench.DoAsync($"delete video {Video} --yes");
                Change(d => d.Connection.Execute("UPDATE steps SET state = 'Failed' WHERE name = 'Video'")); // deleted counts by itself
            }

            live[1] = 70000;
            await Check(3);
            States(StreamState.Queued, StreamState.Live);
        }

        live.Clear();
        await Check(2);
        if (when is "before" or "during")
        {
            await Run();
            Assert.AreEqual(when == "during" ? 2 : 1, bench.Count(StepName.Video, $"{Video}"));
            CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
            return;
        }

        States(StreamState.Queued, StreamState.WaitsForRecording); // the former recording is not its own
        if (when == "deleted")
            videos.Add((Second, 1, 70000, Hour));
        await Check(when == "deleted" ? 2 : 60);
        States(StreamState.Queued, when == "deleted" ? StreamState.Queued : StreamState.NoRecording);
        if (when == "after")
            Assert.AreEqual("Эфир продолжился, но отдельной записи нет: остаток не обработан", bench.Look(d => RecordingsState.Read(d) is var all ? RecordingWords.Of(all, all.Streams[1]).Line : ""));
        await Run();
        Assert.AreEqual(1, bench.Count(StepName.Video, $"{Video}"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Watch2_ANotReadyStreamLiveAgain(bool second)
    {
        await Stream();
        NotReady(2, downloaded: true);
        await Run();
        await Check(2);
        await Run();
        States(StreamState.NotReady);
        var before = Row();
        live[1] = 70000;
        await Check(2);
        States(StreamState.NotReady, StreamState.Live);
        live.Clear();
        if (second)
            videos.Add((Second, 1, 70000, Hour));
        await Check(61);
        Assert.AreEqual(before, Rows()[0]);
        Assert.AreEqual((second ? StreamState.Queued : StreamState.NoRecording, second ? $"{Second}" : null), (Rows()[1].State, Rows()[1].RecordingId));
        if (second)
            return;
        Assert.IsTrue(Do(ScreenAction.CheckAgain, before.Id)); // takes the whole stream
        await Check(2);
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
        Assert.AreEqual("Эфир продолжился, отдельной записи нет", bench.Look(d => RecordingsState.Read(d) is var all ? RecordingWords.Of(all, all.Streams[1]).Line : ""));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Watch2_ANotReadyRecordingIsCancelledAndReturned(bool wasInQueue)
    {
        if (wasInQueue)
        {
            await Stream();
            NotReady(2, downloaded: true);
            await Run();
            await Check(2);
            await Run();
        }
        else
        {
            Watch();
            live[1] = 70000;
            videos.Add((Video, 1, 70000, Hour));
            await Check();
            live.Clear();
            await Check();
            bench.Folder.Clock.Time += TimeSpan.FromDays(1);
            Length(Hour + 1);
            await Check();
            Length(Hour + 2);
            await Check();
        }

        States(StreamState.NotReady);
        Assert.IsTrue(Do(ScreenAction.DoNotProcess));
        Assert.IsFalse(Do(ScreenAction.DoNotProcess));
        States(StreamState.Queued);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row($"{Video}").State);
        Assert.AreEqual("Вы отменили обработку", Words());
        live[1] = 70000;
        await NobodyAsks();
        live.Clear();

        Assert.AreEqual(0, (await bench.DoAsync($"retry {Video}")).Code);
        Assert.AreEqual((0, bench.Folder.Clock.Time), (Row().Rejected, Row().WaitSince));
        NotReady(1, downloaded: true);
        await Run();
        States(StreamState.WaitsForRecording); // neither the former count nor the former day
        await Check(2);
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    /// <summary>The user cancelled the recording: the rest of the stream is not taken either.</summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Watch2_TheRestOfACancelledStream(bool downloaded, bool hasRow)
    {
        await Stream();
        if (downloaded)
        {
            bench.Behaviors[StepName.Speech] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("ошибка"));
            await Run();
            Assert.AreEqual(StepState.Done, bench.Step(StepName.Video, $"{Video}").State);
        }

        if (hasRow)
        {
            live[1] = 70000;
            await Check();
            States(StreamState.Queued, StreamState.Live);
        }

        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Video}")).Code);
        live[1] = 70000;
        await Check(3);
        videos.Add((Second, 1, 70000, Hour));
        live.Clear();
        await Check(3);
        watching = Start();
        await Check(3);
        if (hasRow)
        {
            States(StreamState.Queued, StreamState.Queued);
            CollectionAssert.AreEqual(new[] { $"{Video}", $"{Second}" }, InQueue());
            return;
        }

        States(StreamState.Queued);
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
        await bench.DoAsync($"retry {Video}"); // the rules are the usual ones again
        live[1] = 70000;
        await Check();
        Assert.AreEqual(StreamState.Live, Rows()[^1].State);
        Assert.HasCount(downloaded ? 2 : 1, Rows());
    }

    /// <summary>DEL-6, WATCH-3: nothing that passed before is taken, also after a start; a cancel from the former life holds nothing now.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Del6_TheChannelAddedAgainBeginsAnew(bool isStillLive)
    {
        await Stream();
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Video}")).Code);
        Change(d => ChannelDeletion.Delete(d, ChannelDeletion.Ask(d, Channel_("channel_one").Id)!, [$"{Video}"]));
        if (isStillLive)
            live[1] = 70000;
        await Check(3);
        Assert.IsEmpty(Rows());
        Assert.IsEmpty(InQueue());

        Watch();
        watching = Start();
        await SearchIsOver();
        if (isStillLive)
        {
            live.Clear();
            await Check(3);
        }

        CollectionAssert.AreEqual(isStillLive ? new[] { $"{Video}" } : [], InQueue()); // it goes on after the channel was added: an ordinary stream
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Watch2_CancelledBeforeTheRecordingIsKnown(bool whileLive)
    {
        Watch();
        live[1] = 70000;
        await Check();
        if (!whileLive)
        {
            live.Clear();
            await Check();
        }

        Assert.IsTrue(Do(ScreenAction.DoNotProcess));
        var before = Row();
        Assert.IsTrue(before.Cancelled);
        videos.Add((Video, 1, 70000, Hour));
        await NobodyAsks();
        live[1] = 70000; // and live again
        await Check(2);
        live.Clear();
        await Check(2);
        Assert.AreEqual(before, Row());
        Assert.IsEmpty(InQueue());

        Assert.IsTrue(Do(ScreenAction.Requeue));
        Assert.IsFalse(Do(ScreenAction.Requeue));
        await Check(); // the poll itself notices the end
        States(StreamState.WaitsForRecording);
        await Check();
        States(StreamState.Queued);
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
    }

    /// <summary>"Вернуть в очередь" while the stream still goes on: one recording, whole, and nothing is downloaded before its end.</summary>
    [TestMethod]
    [DataRow(false)] // cancelled before its recording was known
    [DataRow(true)] // it was in the queue, and the stream is live again
    public async Task Watch2_ReturnedDuringTheStream(bool inQueue)
    {
        if (inQueue)
        {
            await Stream();
            Assert.AreEqual(0, (await bench.DoAsync($"cancel {Video}")).Code);
            live[1] = 70000;
            await Check();
            Assert.AreEqual(0, (await bench.DoAsync($"retry {Video}")).Code);
        }
        else
        {
            Watch();
            live[1] = 70000;
            await Check();
            Assert.IsTrue(Do(ScreenAction.DoNotProcess));
            videos.Add((Video, 1, 70000, Hour));
            await Check();
            Assert.IsTrue(Do(ScreenAction.Requeue));
        }

        for (var i = 1; i <= 3; i++)
        {
            Length(Hour + (i * 60));
            await Check();
            States(StreamState.Live);
            await Run();
        }

        live.Clear();
        Length(2 * Hour);
        await Check();
        Length((2 * Hour) + 30);
        await Check();
        await Run();
        States(StreamState.WaitsForRecording); // it still grows
        Assert.AreEqual(0, bench.Count(StepName.Video, $"{Video}"));
        await Check();
        States(StreamState.Queued);
        await Run();
        await Check(3);
        await Run();
        States(StreamState.Queued);
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
        Assert.AreEqual((1, RecordingState.Finished), (bench.Count(StepName.Video, $"{Video}"), bench.Row($"{Video}").State));
    }

    /// <summary>The rest of a cancelled stream has a recording of its own: the program does not take it, its link does.</summary>
    [TestMethod]
    public async Task Watch2_TheSecondRecordingOfACancelledStreamByItsLink()
    {
        await Stream();
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Video}")).Code);
        videos.Add((Second, 1, 70000, Hour));
        Closed(1);
        await Check(3);
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
        Assert.AreEqual(PutResult.Queued, (await Put($"{Second}")).Result);
        await Check(3);
        await Run();
        CollectionAssert.AreEqual(new[] { $"{Video}", $"{Second}" }, InQueue());
        Assert.AreEqual((RecordingState.Cancelled, RecordingState.Finished), (bench.Row($"{Video}").State, bench.Row($"{Second}").State));
        Assert.AreEqual((0, 1), (bench.Count(StepName.Video, $"{Video}"), bench.Count(StepName.Video, $"{Second}")));
    }

    [TestMethod]
    public async Task Watch2_ARecordingPutByHandIsNotPutTwice()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        Change(d => Channel.AddRecording(d, "channel_one", $"{Video}", "по ссылке"));
        live.Clear();
        await Check();
        Assert.AreEqual((StreamState.Queued, $"{Video}"), (Row().State, Row().RecordingId));
        Assert.HasCount(1, InQueue());
    }

    /// <summary>Put by hand during the stream, it was refused because of the stream: when it is ready it goes on by itself.</summary>
    [TestMethod]
    public async Task Watch2_ARecordingPutByHandTooEarlyGoesOn()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        Change(d => Channel.AddRecording(d, "channel_one", $"{Video}", "по ссылке"));
        NotReady(1, downloaded: false);
        await Run();
        Assert.AreEqual(StepState.Unavailable, bench.Step(StepName.Video, $"{Video}").State);
        live.Clear();
        await Check();
        States(StreamState.WaitsForRecording);
        await Check();
        States(StreamState.Queued);
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    /// <summary>Not seen at Twitch, only possible: one name spoils the request for all.</summary>
    [TestMethod]
    public async Task Watch1_AWrongNameDoesNotHoldTheOthers()
    {
        for (var i = 1; i <= 101; i++)
            Watch($"channel_{i}", i);
        twitch = path => path.StartsWith("users") && path.Contains("login=channel_7&") | path.EndsWith("login=channel_7") ? throw new TwitchException(400) : null;
        for (var i = 1; i <= 101; i++)
            live[i] = 70000 + i;
        await Check();
        Assert.HasCount(100, Rows());
        Assert.IsLessThan(20, asked.Count);
        await Check(70);
        Assert.IsFalse(Channel_("channel_7").Gone); // we do not know
        Assert.IsTrue(Shown().Polls);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public async Task Watch1_AllTheNamesRefusedIsAFailedCheck(int channels)
    {
        for (var i = 1; i <= channels; i++)
            Watch($"channel_{i}", i);
        twitch = path => path.StartsWith("users") ? throw new TwitchException(400) : null;
        await Check();
        Assert.AreEqual((CheckResult.Failed, false), (watching.Last!.Check, Shown().Polls));
        twitch = _ => null;
        await Check();
        Assert.IsTrue(Shown().Polls);
    }

    [TestMethod]
    public async Task Src3_ARecordingThatHasGoneIsAskedAboutBySrc3()
    {
        await Stream();
        NotReady(1, downloaded: false);
        await Run();
        videos.Clear();
        await Check(60);
        States(StreamState.Queued); // not "no recording": it was there
        bench.Behaviors[StepName.Video] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Unavailable("Twitch не отдал запись: удалена, закрыта или сбой; можно повторить"));
        await Run();
        Assert.AreEqual(StepState.Unavailable, bench.Step(StepName.Video, $"{Video}").State);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Win8_AStreamFromTheCopyWaitsForTheUser(bool fromCopy)
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        if (fromCopy)
            Change(d => d.Write(t => { WatchedStream.Change(t, d.Clock, WatchedStream.Read(d.Connection)[0].Id, s => s with { AfterRestore = true }); return true; }));
        live.Clear();
        await Check(2);
        Assert.AreEqual((StreamState.Queued, false), (Row().State, Row().AfterRestore));
        Assert.AreEqual(fromCopy ? RecordingState.WaitsForUser : RecordingState.InQueue, bench.Row($"{Video}").State);
        await Run();
        Assert.AreEqual(fromCopy ? 0 : 1, bench.Count(StepName.Video, $"{Video}"));
        if (!fromCopy)
            return;
        await bench.DoAsync($"retry {Video}");
        await Run();
        Assert.AreEqual(RecordingState.Finished, bench.Row($"{Video}").State);
    }

    /// <summary>WATCH-6: what has not been in the queue goes, the rest stays; a returned recording goes on although nobody watches.</summary>
    [TestMethod]
    [DataRow("live")]
    [DataRow("waits")]
    [DataRow("not ready")]
    [DataRow("cancelled")]
    [DataRow("queued")]
    [DataRow("returned")]
    [DataRow("returned, not ready")]
    public async Task Watch6_TheChannelIsNotWatchedAnyMore(string what)
    {
        var inQueue = what is "queued" or "returned" or "returned, not ready";
        if (inQueue)
        {
            await Stream();
            NotReady(what == "queued" ? 0 : what == "returned" ? 1 : 2, downloaded: true);
            await Run();
            if (what == "returned, not ready")
            {
                await Check(2);
                await Run();
            }
        }
        else
        {
            Watch();
            live[1] = 70000;
            await Check();
            if (what == "cancelled")
                Do(ScreenAction.DoNotProcess);
            if (what == "waits")
            {
                live.Clear();
                await Check();
            }

            if (what == "not ready")
                Change(d => d.Write(t => { WatchedStream.Change(t, d.Clock, WatchedStream.Read(d.Connection)[0].Id, s => s with { State = StreamState.NotReady, RecordingId = $"{Video}" }); return true; }));
        }

        Switch("channel_one", false);
        Assert.HasCount(what is "live" or "waits" or "not ready" ? 0 : 1, Rows());
        asked.Clear();
        live[1] = 70005; // a new stream is not noticed
        await Check(2);
        Assert.IsFalse(Rows().Exists(r => r.StreamId == "70005"));
        Assert.AreEqual(what == "returned", asked.Count > 0);
        await Run();
        if (inQueue)
            Assert.AreEqual(what == "returned, not ready" ? RecordingState.InQueue : RecordingState.Finished, bench.Row($"{Video}").State);
        if (what != "cancelled")
            return;
        live[1] = 70000;
        Switch("channel_one", true);
        await Check();
        Assert.IsTrue(Row().Cancelled); // the same stream is not taken again
    }

    [TestMethod]
    public async Task Watch7_GoneAfterSixtyAnswersInARow()
    {
        Watch();
        await Check(101); // not live, but known: not gone
        var bound = Channel_("channel_one").SearchFrom!.Value;
        Assert.AreEqual((false, "1"), (Channel_("channel_one").Gone, Channel_("channel_one").TwitchId));
        users.Clear();
        await Check(30);
        twitch = _ => throw new TwitchException(500);
        await Check(50); // neither counted nor a new beginning
        twitch = _ => null;
        await Check(29);
        Assert.IsFalse(Channel_("channel_one").Gone);
        await Check();
        Assert.IsTrue(Channel_("channel_one").Gone);
        watching = Start();
        live[1] = 70000;
        await Check(2);
        Assert.AreEqual((true, bound), (Channel_("channel_one").Gone, Channel_("channel_one").SearchFrom));
        Assert.IsTrue(Shown().Items.Single().Lost);
        Assert.IsEmpty(Rows()); // new streams of it are not looked for

        users[1] = "channel_one";
        await Check();
        Assert.AreEqual((false, bound), (Channel_("channel_one").Gone, Channel_("channel_one").SearchFrom));
        States(StreamState.Live);
        users.Clear();
        await Check(59);
        watching = Start(); // the count is in the memory
        await Check(59);
        Assert.IsFalse(Channel_("channel_one").Gone);
        users[1] = "channel_one";
        await Check();
        users.Clear();
        await Check(59);
        Assert.IsFalse(Channel_("channel_one").Gone);
    }

    [TestMethod]
    public async Task Watch7_ARenamedChannelKeepsEverythingButTheName()
    {
        await Stream();
        Change(d => { Channel.FixForSpeech(d, $"{Video}"); return true; });
        var before = Channel_("channel_one");
        users[1] = "channel_new";
        users[9] = "channel_one"; // somebody took the former name
        live[9] = 70009;
        await Check(2);
        Assert.AreEqual(before with { Name = "channel_new" }, Channel_("channel_new"));
        Assert.HasCount(1, Rows());
        bench.Look(d =>
        {
            Assert.AreEqual("channel_new|400|channel_one", d.Connection.Scalar<string>(
                "SELECT json_extract(c.profile, '$.name') || '|' || json_extract(c.profile, '$.camera[0][2]') || '|' || json_extract(r.profile_speech, '$.name') FROM channels c JOIN recordings r"));
            Assert.AreEqual("Program|профиль изменён|channel_one|channel_new", d.Connection.Scalar<string>("""
                SELECT actor || '|' || reason || '|' || json_extract(details, '$.before.name') || '|' || json_extract(details, '$.after.name')
                FROM journal WHERE event = 'ProfileChanged' AND channel_id IS NOT NULL
                """));
            return Profile.Parse(d.Connection.Scalar<string>("SELECT profile FROM channels")!);
        });
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Watch7_TheNewNameIsAlreadyAdded(bool secondIsWatched)
    {
        await Stream(); // one recording is in the queue
        live[1] = 70001;
        await Check();
        Watch("channel_new", 0);
        if (!secondIsWatched)
            Switch("channel_new", false);
        users[1] = "channel_new";
        await Check(); // at once, without an hour of answers
        Assert.IsTrue(Channel_("channel_one").Gone);
        Assert.AreEqual((false, null), (Channel_("channel_new").Gone, Channel_("channel_new").TwitchId));
        watching = Start();
        await Check(3);
        Assert.IsTrue(Channel_("channel_one").Gone);
        if (!secondIsWatched)
        {
            Assert.AreEqual($"{Video}", Row().RecordingId); // WATCH-6
            return;
        }

        CollectionAssert.AreEqual(new[] { Channel_("channel_one").Id, Channel_("channel_new").Id }, Rows().ConvertAll(r => r.ChannelId));
        videos.Add((Second, 1, 70001, Hour));
        live.Clear();
        await Check(2);
        CollectionAssert.AreEqual(new[] { $"{Video}", $"{Second}" }, InQueue());
        Assert.AreEqual("channel_new", bench.Look(d => d.Connection.Scalar<string>($"SELECT name FROM channels c JOIN recordings r ON r.channel_id = c.id WHERE r.id = '{Second}'")));

        users[1] = "channel_free"; // renamed once more, to a free name
        await Check();
        Assert.IsFalse(Channel_("channel_free").Gone);
    }

    /// <summary>The new name of the first is held by somebody whose own new name comes in the same answer or later.</summary>
    [TestMethod]
    [DataRow(true, true)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(false, false)]
    public async Task Watch7_TheNameIsHeldByAChannelWithItsOwnNumber(bool atOnce, bool heldByTheFirst)
    {
        var (mine, other) = heldByTheFirst ? (2, 1) : (1, 2);
        Watch("channel_1", 1);
        Watch("channel_2", 2);
        live[mine] = 70000;
        await Check();
        var id = Channel_($"channel_{mine}").Id;
        users[mine] = $"channel_{other}";
        if (!atOnce)
        {
            users.Remove(other);
            await Check(3);
            Assert.IsTrue(Channel_($"channel_{mine}").Gone);
            Assert.AreEqual((StreamState.Live, id), (Row().State, Row().ChannelId)); // it stays and waits
        }

        users[other] = "channel_free";
        videos.Add((Video, mine, 70000, Hour));
        await Check();
        Assert.AreEqual((id, false), (Channel_($"channel_{other}").Id, Channel_($"channel_{other}").Gone));
        live.Clear();
        await Check(2);
        States(StreamState.Queued);
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
    }

    /// <summary>
    /// An open question (plan/OPEN.md, "К 3.7"), not a decision: until it is answered nothing is mixed up, taken twice or thrown away.
    /// </summary>
    [TestMethod]
    [DataRow("swap")]
    [DataRow("not watched")]
    [DataRow("deleted")]
    public async Task Watch7_TheNameIsNeverLetGo(string why)
    {
        Watch("channel_1", 1);
        Watch("channel_2", 2);
        live[1] = 70000;
        await Check();
        if (why == "not watched")
            Switch("channel_2", false);
        users[1] = "channel_2";
        users.Remove(2);
        if (why != "deleted")
            users[2] = why == "swap" ? "channel_1" : "channel_free";
        var before = Row();
        videos.Add((Video, 1, 70000, Hour));
        live.Clear();
        live[2] = 70002;
        await Check(100);
        Assert.AreEqual((true, "1"), (Channel_("channel_1").Gone, Channel_("channel_1").TwitchId));
        Assert.AreEqual((why != "not watched", "2"), (Channel_("channel_2").Gone, Channel_("channel_2").TwitchId));
        Assert.AreEqual(before, Rows()[0]);
        Assert.IsEmpty(InQueue());

        (users[1], users[2]) = ("channel_1", "channel_2"); // the names are back
        await Check(2);
        Assert.IsFalse(Channel_("channel_1").Gone);
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
    }

    [TestMethod]
    public async Task Watch2_AFailureInTheMiddleOfTheWritingLosesNothing()
    {
        Watch();
        live[1] = 70000;
        videos.Add((Video, 1, 70000, Hour));
        await Check();
        live.Clear();
        await Check();
        var before = Row();
        Change(d => d.Connection.Execute("CREATE TRIGGER broken BEFORE UPDATE ON streams WHEN NEW.state = 'Queued' BEGIN SELECT RAISE(ABORT, 'x'); END"));
        await Check(3);
        Assert.AreEqual(before, Row());
        Assert.IsEmpty(InQueue()); // the recording and the mark of the stream are saved together
        Change(d => d.Connection.Execute("DROP TRIGGER broken"));
        await Check();
        CollectionAssert.AreEqual(new[] { $"{Video}" }, InQueue());
    }

    [TestMethod]
    [DataRow("3h8m33s", 11313)]
    [DataRow("15s", 15)]
    [DataRow("26h0m1s", 93601)]
    [DataRow("10m", 600)]
    public void Watch2_TheLengthInTheAnswer(string duration, int seconds) => Assert.AreEqual(seconds, TwitchAnswer.Videos(Of(duration)).Single().Seconds);

    [TestMethod]
    [DataRow("")]
    [DataRow("5")]
    [DataRow("1:00:00")]
    [DataRow("99999999999s")]
    public void Watch2_AnUnclearLength(string duration) => Assert.ThrowsExactly<TwitchException>(() => TwitchAnswer.Videos(Of(duration)));

    private static JsonElement Of(string duration) => Json([new { id = "1", stream_id = (string?)null, title = "", created_at = "2026-12-26T10:00:00Z", duration, user_id = "1", user_login = "x", type = "archive" }]);
}
