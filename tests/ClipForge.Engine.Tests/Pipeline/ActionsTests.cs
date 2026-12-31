using System.Diagnostics;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>WIN-2…WIN-5, REC-4, REC-5, UI-9: the buttons while the loop works. Only temporary folders with invented files.</summary>
[TestClass]
public class ActionsTests
{
    private static readonly TimeSpan AtOnce = TimeSpan.FromSeconds(2);

    private readonly Bench bench = new();
    private readonly TaskCompletionSource going = new();
    private int waits;
    private bool closed;

    [TestCleanup]
    public void Cleanup() => bench.Dispose();

    /// <summary>Waits for ever: only a button and the exit end the wait.</summary>
    private Surroundings Still => bench.Around with
    {
        Wait = (_, cancel) =>
        {
            waits++;
            return Task.Delay(Timeout.Infinite, cancel);
        },
    };

    private Session Open(Surroundings? around = null) => Session.Open(bench.Folder.Data.Root, around ?? Still)!;

    /// <summary>The first start of this step goes on until it is stopped.</summary>
    private void Hang(StepName name, int start = 1) => bench.Behaviors[name] = async (job, number, cancel) =>
    {
        if (number != start || job.Recording != Bench.First)
            return null;
        going.TrySetResult();
        try
        {
            await Task.Delay(Timeout.Infinite, cancel);
        }
        finally
        {
            await Task.Delay(50, CancellationToken.None); // a program needs a moment to go
            closed = true;
        }

        return null;
    };

    private Task Finished(string recording = Bench.First) => FakeStep.Until(() => bench.Row(recording).State == RecordingState.Finished, "the recording is done");

    private DeletionQuestion? Question(Session session) => session.Read().Recordings is var state ? DeletionQuestion.Of(state, state.Items[0]) : null;

    private string Video => bench.Folder.Data.Video(Bench.First);

    private int Events(string name) => bench.Look(TestFolder.Events).Count(e => e == name);

    private void Break(string sql)
    {
        using var database = bench.Folder.Open();
        database.Write(_ => { database.Connection.Execute(sql); });
    }

    [TestMethod]
    [DataRow(StepName.Video)]
    [DataRow(StepName.Chat)]
    [DataRow(StepName.Speech)]
    [DataRow(StepName.AlertWindows)]
    [DataRow(StepName.AlertTexts)]
    [DataRow(StepName.Selection)]
    [DataRow(StepName.Layout)]
    [DataRow(StepName.Render)]
    public async Task Win2_APauseOnEveryStep(StepName name)
    {
        await bench.FillAsync();
        Hang(name);
        await using (var session = Open())
        {
            await going.Task;
            var clock = Stopwatch.StartNew();
            Assert.IsNull(await session.Actions.DoAsync(ScreenAction.Pause));
            Assert.IsLessThan(AtOnce, clock.Elapsed);
            Assert.IsTrue(closed && session.Read().Paused);
            Assert.IsTrue(bench.Step(name) is { State: StepState.Queued, Attempts: 0, SpaceStops: 0 });
        }

        var started = bench.Started.Count;
        waits = 0;
        await using var next = Open(); // it outlives a restart
        await FakeStep.Until(() => waits > 0, "the loop waits");
        next.Wake();
        await FakeStep.Until(() => waits > 1, "the loop waits again");
        Assert.HasCount(started, bench.Started);
        Assert.IsTrue(next.Read().Paused);

        Assert.IsNull(await next.Actions.DoAsync(ScreenAction.Resume));
        await Finished();
        Assert.IsFalse(next.Read().Paused);
        Assert.AreEqual(2, bench.Started.Count(s => s == (Bench.First, name)) - (name >= StepName.Layout ? 1 : 0));
        Assert.IsTrue(bench.Row().Steps.All(s => s.Attempts == 1));
    }

    /// <summary>The pause comes between the choice of a step and its start.</summary>
    [TestMethod]
    public async Task Win2_APauseInTheGapStartsNothing()
    {
        await bench.FillAsync();
        Session? session = null;
        var opened = new ManualResetEventSlim();
        var takes = 0;
        await using (session = Open(Still with
        {
            OnTake = () =>
            {
                opened.Wait();
                if (++takes == 1)
                    Assert.IsNull(session!.Actions.DoAsync(ScreenAction.Pause).GetAwaiter().GetResult());
            },
        }))
        {
            opened.Set();
            await FakeStep.Until(() => waits > 0, "the loop waits");
            Assert.IsEmpty(bench.Started);
            Assert.AreEqual(1, takes);
        }
    }

    /// <summary>SRC-5: the pause between attempts is not for a step the user has stopped. And `run` is asked for by hand.</summary>
    [TestMethod]
    public async Task Win2_TheSecondAttemptGoesOnAtOnceAndRunWorks()
    {
        await bench.FillAsync();
        Hang(StepName.Video, 2);
        var hang = bench.Behaviors[StepName.Video];
        bench.Behaviors[StepName.Video] = async (job, start, cancel) => start == 1 ? new StepResult.Failed("нет сети") : await hang(job, start, cancel);
        await using (var session = Open(bench.Around with { Wait = (time, cancel) => bench.Started.Count < 2 ? bench.Around.Wait(time, cancel) : Still.Wait(time, cancel) }))
        {
            await going.Task;
            await session.Actions.DoAsync(ScreenAction.Pause);
            Assert.IsTrue(bench.Step(StepName.Video) is { State: StepState.Queued, Attempts: 1, FinishedAt: null });
        }

        var before = bench.Folder.Clock.Time;
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(before, bench.Folder.Clock.Time); // not a minute of waiting
        await using var next = Open();
        Assert.IsTrue(next.Paused);
    }

    [TestMethod]
    [DataRow(StepName.Video)]
    [DataRow(StepName.Chat)]
    [DataRow(StepName.Speech)]
    [DataRow(StepName.AlertWindows)]
    [DataRow(StepName.AlertTexts)]
    [DataRow(StepName.Selection)]
    [DataRow(StepName.Layout)]
    [DataRow(StepName.Render)]
    public async Task Win3_ACancelOnEveryStepAndTheWayBack(StepName name)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        Hang(name);
        await using var session = Open();
        await going.Task;
        var files = Directory.GetFiles(bench.Folder.Data.Recordings, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".part")).ToList();
        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First));
        Assert.IsTrue(closed);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        Assert.IsTrue(bench.Row().Steps.All(s => s.State is StepState.Done or StepState.Cancelled));
        Assert.IsTrue(files.TrueForAll(File.Exists));
        await Finished(Bench.Second); // the loop goes on
        Assert.AreEqual(1, bench.Count(name));

        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First)); // pressed twice
        Assert.AreEqual(1, Events("RecordingCancelled"));
        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.Requeue, Bench.First));
        await Finished();
        Assert.AreEqual(1, Events("RecordingRequeued"));
    }

    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    [DataRow(ScreenAction.DoNotProcess)]
    [DataRow(ScreenAction.Retry)]
    public async Task Win3_TheStepOfAnotherRecordingGoesOn(ScreenAction action)
    {
        await bench.FillAsync(recordings: [Bench.Second, Bench.First]);
        var end = new TaskCompletionSource();
        CancellationToken other = default;
        bench.Behaviors[StepName.Speech] = async (job, _, cancel) =>
        {
            if (job.Recording != Bench.First)
                return new StepResult.Error("нарочно");
            other = cancel;
            going.SetResult();
            await end.Task;
            return null;
        };
        await using var session = Open();
        await going.Task;
        if (action == ScreenAction.DoNotProcess)
            await session.Actions.DoAsync(ScreenAction.Requeue, Bench.Second); // nothing of it is going then
        Assert.IsNull(await session.Actions.DoAsync(action, Bench.Second));
        Assert.AreEqual(action == ScreenAction.Retry ? StepState.Queued : StepState.Cancelled, bench.Step(StepName.Speech, Bench.Second).State);
        Assert.IsTrue(!other.IsCancellationRequested && bench.Step(StepName.Speech) is { State: StepState.Running, Attempts: 1 });
        end.SetResult();
        await Finished();
        Assert.AreEqual(1, bench.Count(StepName.Speech));
    }

    /// <summary>A button is pressed between the choice of a step and its start, or a writer does not wait for the turn: the loop leaves it all.</summary>
    [TestMethod]
    [DataRow("gap", "cancel")]
    [DataRow("gap", "cancel and requeue")]
    [DataRow("no room", "cancel")]
    [DataRow("no room", "retry")]
    public async Task Win3_TheLoopDoesNotWriteOverAButton(string where, string what)
    {
        await bench.FillAsync();
        Break("UPDATE steps SET attempts = 1 WHERE name = 'Video'");
        var pressed = false;
        void Press()
        {
            if (pressed)
                return;
            pressed = true;
            Break(what == "retry" ? "UPDATE steps SET attempts = 0 WHERE name = 'Video'" : "UPDATE steps SET state = 'Cancelled', reason = 'отменён пользователем'");
            if (what == "cancel and requeue")
                Break("UPDATE steps SET state = 'Queued', attempts = 0, reason = NULL");
        }

        if (where == "no room")
            bench.Free = () =>
            {
                Press();
                return 0;
            };
        bench.OnWait = () => bench.Free = () => 1000 * Bench.GiB;
        StepRow? after = null;
        bench.Behaviors[StepName.Video] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Failed("нет сети"));
        var takes = 0;
        using (var database = bench.Folder.Open())
        using (var log = ClipForge.Engine.Logs.TechLog.Daily(bench.Folder.Data.Logs))
            await new Loop(database, bench.Around with
            {
                OnTake = () =>
                {
                    if (++takes == 2)
                        after = bench.Step(StepName.Video);
                    if (where == "gap")
                        Press();
                },
            }, log, _ => { }).RunAsync(CancellationToken.None);
        if (what == "cancel")
        {
            Assert.IsTrue(bench.Row().Steps.All(s => s is { State: StepState.Cancelled, Reason: "отменён пользователем" }));
            Assert.IsEmpty(bench.Started);
        }
        else
        {
            Assert.IsTrue(after is { State: StepState.Queued, Attempts: 0, Reason: null }, $"{after}");
            Assert.AreEqual(3, bench.Count(StepName.Video)); // all three attempts are his
        }
    }

    /// <summary>The video is deleted while the loop looks for lost files: it must not be downloaded again.</summary>
    [TestMethod]
    public async Task Win4_ADeletedVideoIsNotTakenForALostOne()
    {
        await bench.FillAsync();
        Hang(StepName.Speech);
        await using (Open())
            await going.Task;
        bench.Started.Clear();
        bench.Behaviors.Clear();
        var hot = false;
        bench.OnFiles = () =>
        {
            if (hot || !Environment.StackTrace.Contains("RequeueMissing"))
                return;
            hot = true;
            Break($"UPDATE recordings SET video_deleted_at = '2026-12-26T12:00:00.000Z'; UPDATE steps SET state = 'Cancelled', reason = 'видео удалено' WHERE state <> 'Done'");
            File.Delete(Video);
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsTrue(hot);
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual(StepState.Done, bench.Step(StepName.Video).State);
    }

    /// <summary>The file is lost, and the recording is cancelled while the loop looks for it: nothing is made for a cancelled recording.</summary>
    [TestMethod]
    [DataRow(StepName.Video, 1)]
    [DataRow(StepName.Chat, 3)] // no more attempts: it would become "without the chat"
    public async Task Win3_ACancelledRecordingDoesNotGetItsLostFileBack(StepName lost, int attempts)
    {
        await bench.FillAsync();
        Hang(StepName.Speech);
        await using (Open())
            await going.Task;
        bench.Started.Clear();
        Break($"UPDATE steps SET attempts = {attempts} WHERE name = '{lost}'" + (lost == StepName.Chat ? "; UPDATE steps SET state = 'Done' WHERE name IN ('Speech', 'AlertWindows', 'AlertTexts')" : ""));
        foreach (var file in new[] { bench.Folder.Data.Transcript(Bench.First), bench.Folder.Data.Alerts(Bench.First) })
            File.WriteAllText(file, "{}");
        Directory.CreateDirectory(bench.Folder.Data.AlertFrames(Bench.First));
        File.Delete(lost == StepName.Video ? Video : bench.Folder.Data.Chat(Bench.First));
        var pressed = false;
        bench.OnFiles = () =>
        {
            if (pressed || !Environment.StackTrace.Contains("RequeueMissing"))
                return;
            pressed = true;
            Break("UPDATE steps SET state = 'Cancelled', reason = 'отменён пользователем' WHERE state <> 'Done'");
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsTrue(pressed);
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual((StepState.Done, "yes"), (bench.Step(lost).State, bench.Row().Chat));
    }

    /// <returns>The <see cref="OverviewRow.Id"/> of a new stream of the first channel.</returns>
    private string Stream(StreamState state, string? recording = null, string? channel = null)
    {
        using var database = bench.Folder.Open();
        var now = database.Clock.GetUtcNow();
        channel ??= WatchedChannel.Read(database.Connection)[0].Id;
        return $"stream {database.Write(t => WatchedStream.Add(t, new WatchedStream(channel, "7", now, state) { RecordingId = recording, SearchSince = now, WaitSince = now, Rejected = 1 }))}";
    }

    private WatchedStream Row(string stream) => bench.Look(d => WatchedStream.Read(d.Connection)).Single(s => $"stream {s.Id}" == stream);

    /// <summary>WATCH-2, WIN-5: the buttons of a stream whose recording has not been in the queue; the second press changes nothing.</summary>
    [TestMethod]
    [DataRow(StreamState.Live, null, ScreenAction.DoNotProcess, StreamState.Live, RecordingState.NoClips)]
    [DataRow(StreamState.WaitsForRecording, null, ScreenAction.DoNotProcess, StreamState.WaitsForRecording, RecordingState.NoClips)]
    [DataRow(StreamState.NoRecording, null, ScreenAction.CheckAgain, StreamState.WaitsForRecording, RecordingState.NoClips)]
    [DataRow(StreamState.NotReady, Bench.Second, ScreenAction.CheckAgain, StreamState.WaitsForRecording, RecordingState.NoClips)]
    [DataRow(StreamState.NotReady, Bench.Second, ScreenAction.DoNotProcess, StreamState.Queued, RecordingState.Cancelled)]
    [DataRow(StreamState.WaitsForRecording, Bench.Second, ScreenAction.DoNotProcess, StreamState.Queued, RecordingState.Cancelled)]
    [DataRow(StreamState.Skipped, Bench.Second, ScreenAction.ProcessAnyway, StreamState.Queued, RecordingState.Finished)]
    public async Task Watch2_TheButtonsOfAStream(StreamState state, string? recording, ScreenAction action, StreamState then, RecordingState then2)
    {
        await bench.FillAsync();
        var stream = Stream(state, recording);
        await using var session = Open();
        for (var press = 0; press < 2; press++)
        {
            Assert.IsNull(await session.Actions.DoAsync(action, stream));
            Assert.AreEqual((then, action == ScreenAction.DoNotProcess && recording is null), (Row(stream).State, Row(stream).Cancelled));
        }

        if (then2 == RecordingState.Finished)
            await Finished(recording!);
        else if (then2 == RecordingState.Cancelled)
            Assert.AreEqual((then2, 0), (bench.Row(recording!).State, bench.Count(StepName.Video, recording!)));
        else
            Assert.HasCount(1, session.Read().Recordings.Items);
        if (action != ScreenAction.DoNotProcess)
            return;
        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.Requeue, stream));
        if (recording is not null)
            await Finished(recording); // `retry` of the recording
        else
            Assert.AreEqual((StreamState.WaitsForRecording, false, 0), (Row(stream).State, Row(stream).Cancelled, Row(stream).Rejected));
    }

    /// <summary>WIN-3: the screen was opened when it was only a stream, and now a step of its recording goes.</summary>
    [TestMethod]
    public async Task Win3_AStreamWhoseRecordingIsGoingIsStopped()
    {
        await bench.FillAsync();
        var stream = Stream(StreamState.Queued, Bench.First);
        Hang(StepName.Speech);
        await using var session = Open();
        await going.Task;
        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.DoNotProcess, stream));
        Assert.IsTrue(closed);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
    }

    /// <summary>WATCH-2: "not ready" after the recording was in the queue is answered about the stream, not by `retry`.</summary>
    [TestMethod]
    public async Task Win5_CheckAgainOfARecordingThatIsNotReady()
    {
        await bench.FillAsync();
        var stream = Stream(StreamState.NotReady, Bench.First);
        await using var session = Open();
        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.CheckAgain, Bench.First));
        Assert.AreEqual((StreamState.WaitsForRecording, 0), (Row(stream).State, Row(stream).Rejected));
        Assert.AreEqual(0, Events("RecordingRequeued"));
        session.Wake();
        await Task.Delay(100);
        Assert.IsEmpty(bench.Started); // it is held until the recording is ready
    }

    /// <summary>WATCH-2: the stream is live again between the choice of a step and its start.</summary>
    [TestMethod]
    public async Task Watch2_ALiveStreamInTheGapStartsNothing()
    {
        await bench.FillAsync();
        var channel = bench.Look(d => WatchedChannel.Read(d.Connection))[0].Id;
        string? stream = null;
        await using var session = Open(Still with { OnTake = () => stream ??= Stream(StreamState.Live, Bench.First, channel) });
        await FakeStep.Until(() => waits > 0, "the loop waits");
        Assert.IsNotNull(stream);
        Assert.IsEmpty(bench.Started);
    }

    /// <summary>One button at a time, and the exit waits for the one that is at work.</summary>
    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    public async Task Win1_ButtonsAndTheExitWaitForEachOther()
    {
        await bench.FillAsync();
        using var hold = new ManualResetEventSlim();
        var session = Open(Still with
        {
            OnDelete = at =>
            {
                if (at != "before file")
                    return;
                going.SetResult();
                hold.Wait();
            },
        });
        await Finished();
        var deletion = session.Actions.DeleteVideoAsync(Question(session)!);
        await going.Task;
        var pause = session.Actions.DoAsync(ScreenAction.Pause);
        await Task.Delay(200);
        Assert.IsFalse(session.Paused);
        var exit = session.DisposeAsync().AsTask();
        await Task.Delay(200);
        Assert.IsFalse(exit.IsCompleted || deletion.IsCompleted);
        hold.Set();
        Assert.IsNull(await deletion);
        Assert.IsNull(await pause);
        await exit;
        Assert.IsFalse(File.Exists(Video));
    }

    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    public async Task Win2_APauseThatCannotStopTheStepSaysSo()
    {
        await bench.FillAsync();
        var end = new TaskCompletionSource();
        bench.Behaviors[StepName.Speech] = async (_, _, _) =>
        {
            going.TrySetResult();
            await end.Task;
            return null;
        };
        await using var session = Open(Still with { CloseLimit = TimeSpan.FromMilliseconds(100) });
        await going.Task;
        Assert.AreEqual("Пауза включена, но идущий шаг не закрылся и ещё работает. Новые шаги не начнутся.", await session.Actions.DoAsync(ScreenAction.Pause));
        Assert.AreEqual(("Останавливаем: идущий шаг ещё не закрылся", "Останавливаем", "Останавливается, шаг «Распознать речь»"), Said());
        end.SetResult();
        await FakeStep.Until(() => bench.Step(StepName.Speech).State == StepState.Done, "the speech");
        Assert.AreEqual(("Пауза: записи не обрабатываются", "Пауза", "В очереди, начнётся после паузы"), Said());

        (string, string, string) Said() => session.Read() is var state && RecordingPage.Of(state, Bench.First)! is var page
            ? (Overview.From(state).Heading, page.Boxes[0].Title, page.Steps.Single(s => s.IsNow).Note) : default;
    }

    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    [DataRow("cancel")]
    [DataRow("delete")]
    public async Task Win3_AProgramThatDoesNotCloseChangesNothing(string what)
    {
        await bench.FillAsync();
        var end = new TaskCompletionSource();
        bench.Behaviors[StepName.Speech] = async (_, _, _) =>
        {
            going.TrySetResult();
            await end.Task;
            return null;
        };
        await using var session = Open(Still with { CloseLimit = TimeSpan.FromMilliseconds(100) });
        await going.Task;
        for (var i = 0; i < 2; i++) // the second time it is still not taken for closed
            Assert.AreEqual("Не получилось остановить обработку этой записи. Ничего не изменилось, попробуйте ещё раз.", await (what == "cancel"
                ? session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First) : session.Actions.DeleteVideoAsync(Question(session)!)));
        Assert.IsTrue(File.Exists(Video));
        Assert.AreEqual(StepState.Running, bench.Step(StepName.Speech).State);
        Assert.IsEmpty(bench.Look(TestFolder.Events).Where(e => e is "RecordingCancelled" or "VideoDeleted"));
        end.SetResult();
        await Finished();
    }

    /// <summary>The other helpers of the recording: the kind of a frame (CHN-4), ffmpeg for the frames (CAM-13); here imitations.</summary>
    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    [DataRow("cancel")]
    [DataRow("delete")]
    public async Task Win3_AllHelpersOfTheRecordingAreClosed(string what)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        Hang(StepName.Speech);
        await using var session = Open();
        await going.Task;
        var ended = new List<string>();
        Task Help(string recording) => Task.Run(async () =>
        {
            using var turn = session.Helpers.Begin(recording, CancellationToken.None)!;
            using var frame = recording == Bench.First ? File.Open(Video, FileMode.Open, FileAccess.Read, FileShare.Read) : null; // it holds the file
            going.TrySetResult();
            await Task.Delay(Timeout.Infinite, turn.Stop).ContinueWith(_ => { }, TaskScheduler.Default);
            await Task.Delay(50);
            lock (ended)
                ended.Add(recording);
        });
        var helpers = new[] { Help(Bench.First), Help(Bench.First), Help(Bench.Second) };
        await Task.Delay(100);
        await session.Actions.DoAsync(ScreenAction.Pause);
        Assert.IsEmpty(ended); // CAM-13: also during a pause

        Task? late = null;
        var around = what == "cancel" ? session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First) : session.Actions.DeleteVideoAsync(Question(session)!);
        await FakeStep.Until(() => session.Helpers.IsHeld(Bench.First) || around.IsCompleted, "the button is at work");
        if (session.Helpers.IsHeld(Bench.First))
            late = Task.Run(() => Assert.IsTrue(session.Helpers.Begin(Bench.First, CancellationToken.None) is null || !session.Helpers.IsHeld(Bench.First))); // let go a little before the button answers
        Assert.IsNull(await around);
        if (late is not null)
            await late;
        await Task.WhenAll(helpers[..2]);
        CollectionAssert.AreEqual(new[] { Bench.First, Bench.First }, ended);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        Assert.AreEqual(what == "cancel", File.Exists(Video));
        using (var again = session.Helpers.Begin(Bench.First, CancellationToken.None))
            Assert.IsNotNull(again); // held only while the button works
        using var stop = session.Helpers.WithoutAsync(Bench.Second, () => { });
        await stop;
        await helpers[2];
    }

    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    public async Task Win3_AFailureBeforeTheEndChangesNothingAndAfterItIsKept()
    {
        await bench.FillAsync();
        Hang(StepName.Speech);
        var (hang, mended) = (bench.Behaviors[StepName.Speech], new TaskCompletionSource());
        bench.Behaviors[StepName.Speech] = async (job, start, cancel) =>
        {
            if (start == 2) // the end of the recording writes to the journal too
                await mended.Task;
            return await hang(job, start, cancel);
        };
        await using (var session = Open())
        {
            await going.Task;
            Break("CREATE TRIGGER broken BEFORE INSERT ON journal BEGIN SELECT RAISE(ABORT, 'broken'); END");
            Assert.StartsWith("Не получилось: ошибка программы.", await session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.First));
            Assert.IsFalse(bench.Row().Steps.Any(s => s.State == StepState.Cancelled));
            Break("DROP TRIGGER broken");
            mended.SetResult();
            await Finished(); // simply goes on
        }

        await bench.DoAsync($"add channel_one {Bench.Second}");
        bench.Behaviors[StepName.Speech] = async (_, _, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        await using (var session = Open())
        {
            await FakeStep.Until(() => bench.Step(StepName.Speech, Bench.Second).State == StepState.Running, "the speech");
            await session.Actions.DoAsync(ScreenAction.DoNotProcess, Bench.Second);
        }

        bench.Started.Clear();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row(Bench.Second).State);
    }

    /// <summary>One clip failed, another is being rendered; the repeat brings back only the failed one.</summary>
    [TestMethod]
    [Timeout(60_000)] // when it fails, what it holds would never end
    public async Task Win5_ARepeatDoesNotStopTheOtherClip()
    {
        await bench.FillAsync();
        var end = new TaskCompletionSource();
        CancellationToken second = default;
        bench.Behaviors[StepName.Render] = async (_, start, cancel) =>
        {
            if (start == 1)
                return new StepResult.Error("нарочно");
            if (start == 2)
            {
                second = cancel;
                going.SetResult();
                await end.Task;
            }

            return null;
        };
        await using var session = Open();
        await going.Task;
        await Task.WhenAll(session.Actions.DoAsync(ScreenAction.Retry, Bench.First), session.Actions.DoAsync(ScreenAction.Retry, Bench.First));
        Assert.AreEqual(1, Events("RecordingRequeued")); // pressed twice
        var renders = bench.Row().Steps.Where(s => s.Name == StepName.Render).ToList();
        Assert.IsTrue(renders is [{ State: StepState.Queued, Attempts: 0 }, { State: StepState.Running, Attempts: 1 }] && !second.IsCancellationRequested);
        end.SetResult();
        await Finished();
        Assert.AreEqual(3, bench.Count(StepName.Render));
    }

    /// <summary>What just waits keeps its attempts; the command, next to which nothing goes, resets it all.</summary>
    [TestMethod]
    [DataRow("Failed", true)]
    [DataRow("Unavailable", true)]
    [DataRow("Cancelled", true)]
    [DataRow("WaitsAfterRestore", true)]
    [DataRow("WaitsForGpu", false)]
    [DataRow("WaitsForSpace", false)]
    [DataRow("WaitsForCamera", false)]
    [DataRow("WaitsForSwearWords", false)]
    [DataRow("Running", false)]
    public async Task Win5_OnlyWhatStoppedIsBroughtBack(string state, bool isBroughtBack)
    {
        await bench.FillAsync();
        Break($"UPDATE steps SET state = '{state}', attempts = 2 WHERE name = 'Selection'; UPDATE steps SET state = 'Failed', attempts = 3 WHERE name = 'Video'; UPDATE steps SET state = 'Running', attempts = 1 WHERE name = 'AlertTexts'");
        using var database = bench.Folder.Open();
        Queue.Retry(database, bench.Around.Steps, Bench.First, onlyStopped: true);
        Assert.AreEqual(isBroughtBack ? (StepState.Queued, 0L) : (Enum.Parse<StepState>(state), 2L), bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts) : default);
        Assert.IsTrue(bench.Step(StepName.Video) is { State: StepState.Queued, Attempts: 0 });
        Assert.IsTrue(bench.Step(StepName.AlertTexts) is { State: StepState.Running, Attempts: 1 });
    }

    [TestMethod]
    public async Task Win5_TheDictionaryIsLookedAtAtOnce()
    {
        await bench.FillAsync();
        var there = false;
        bench.Behaviors[StepName.Selection] = (_, _, _) => Task.FromResult<StepResult?>(there ? null : new StepResult.NoSwearWords("файла нет"));
        await using var session = Open();
        await FakeStep.Until(() => bench.Step(StepName.Selection).State == StepState.WaitsForSwearWords, "waits for the dictionary");
        var words = Path.Combine(bench.Folder.Data.Root, "words.tsv");
        File.WriteAllText(Path.Combine(bench.Folder.Data.Root, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { swear_words = words }));
        foreach (var text in new[] { null, "", "pii\tодно" })
        {
            if (text is not null)
                File.WriteAllText(words, text);
            Assert.AreEqual("Словаря брани всё ещё нет: файл words.tsv не найден, пуст или неполон.", await session.Actions.DoAsync(ScreenAction.CheckAgain, Bench.First));
            Assert.AreEqual(StepState.WaitsForSwearWords, bench.Step(StepName.Selection).State);
        }

        there = true;
        File.WriteAllText(words, "mat\tодно");
        Assert.AreEqual(1, bench.Count(StepName.Selection));
        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.CheckAgain, Bench.First));
        await Finished();
        Assert.AreEqual(1, bench.Count(StepName.Speech));
    }

    /// <summary>What is missing is still said after a start during the pause; the look at it is after the pause.</summary>
    [TestMethod]
    public async Task Win2_AStartDuringThePauseKeepsTheAffair()
    {
        await bench.FillAsync();
        var there = false;
        bench.Behaviors[StepName.Selection] = (_, _, _) => Task.FromResult<StepResult?>(there ? null : new StepResult.NoSwearWords("файла нет"));
        await using (var session = Open())
        {
            await FakeStep.Until(() => bench.Step(StepName.Selection).State == StepState.WaitsForSwearWords, "waits for the dictionary");
            await session.Actions.DoAsync(ScreenAction.Pause);
        }

        waits = 0;
        await using var next = Open();
        await FakeStep.Until(() => waits > 0, "the loop waits for the end of the pause");
        Assert.AreEqual(StepState.WaitsForSwearWords, bench.Step(StepName.Selection).State);
        Assert.IsTrue(Overview.From(next.Read()).Affairs.Any(a => a.Do.HasFlag(ScreenAction.CheckAgain)));
        there = true;
        await next.Actions.DoAsync(ScreenAction.Resume);
        await Finished();
    }

    [TestMethod]
    [DataRow(StepName.Speech, " Идущий шаг остановится, обработка этой записи прекратится.")]
    [DataRow(StepName.Render, " Идущий шаг остановится, обработка этой записи прекратится.")]
    [DataRow(null, "")]
    public async Task Win4_OnlyTheVideoOfTheQuestionGoes(StepName? at, string end)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        if (at is { } name)
            Hang(name, name == StepName.Render ? 2 : 1);
        await using var session = Open();
        await (at is null ? Finished(Bench.Second) : going.Task);
        var question = Question(session)!;
        Assert.AreEqual("Файл удалится мимо корзины, вернуть его нельзя. Заново он не скачается, а клипы этой записи нельзя будет перемонтировать."
            + end + " Готовые клипы, расшифровка и чат останутся.", question.Text);
        var files = Files();
        Assert.Contains(Video, files); // the question alone does nothing
        Assert.IsNull(await session.Actions.DeleteVideoAsync(question));
        CollectionAssert.IsSubsetOf(files.Where(f => f != Video && !f.EndsWith(".part")).ToList(), Files());
        Assert.IsFalse(File.Exists(Video));
        await Finished(Bench.Second);
        Assert.IsTrue(File.Exists(bench.Folder.Data.Video(Bench.Second)));
        Assert.AreEqual(at is null ? RecordingState.Finished : RecordingState.Cancelled, bench.Row().State);
        Assert.AreEqual(1, Events("VideoDeleted"));

        // DEL-5: nothing brings it back, and nothing is left to ask.
        Assert.IsNull(Question(session));
        var before = bench.Result();
        foreach (var again in new[] { ScreenAction.Requeue, ScreenAction.Retry })
            Assert.IsNull(await session.Actions.DoAsync(again, Bench.First));
        Assert.IsNull(await session.Actions.DeleteVideoAsync(question));
        Assert.AreEqual(before, bench.Result());

        List<string> Files() => [.. Directory.EnumerateFiles(bench.Folder.Data.Root, "*", SearchOption.AllDirectories).Where(f => f.Contains("recordings") || f.Contains("clips"))];
    }

    [TestMethod]
    public void Rec4_TheConsequencesOfEveryState()
    {
        var item = Screens.RecordingPageTests.Item;
        string? Text(RecordingItem of) => DeletionQuestion.Of(Screens.RecordingPageTests.State(of), of)?.Text.Replace("Файл удалится мимо корзины, вернуть его нельзя. Заново он не скачается, а клипы этой записи нельзя будет перемонтировать.", "")
            .Replace(" Готовые клипы, расшифровка и чат останутся.", "");
        Assert.AreEqual("", Text(item(StepName.Render, StepState.Done, null, 0, 0, "yes", 9, true)));
        Assert.AreEqual(" Вернуть её в очередь будет нельзя.", Text(Of(StepState.Cancelled)));
        Assert.AreEqual(" Идущий шаг остановится, обработка этой записи прекратится.", Text(Of(StepState.Running)));
        foreach (var state in new[] { StepState.Queued, StepState.Failed, StepState.WaitsForGpu, StepState.WaitsForCamera, StepState.WaitsAfterRestore })
            Assert.AreEqual(" Обработка этой записи прекратится.", Text(Of(state)), $"{state}");
        Assert.AreEqual("Удалить видео «Вечер разговоров и шахмат», 10,9 ГБ?", DeletionQuestion.Of(Screens.RecordingPageTests.State(null), Of(StepState.Running))!.Title);

        // Not downloaded, deleted: there is nothing to ask.
        Assert.IsNull(Text(item(StepName.Video, StepState.Running, null, 0, 0, "yes", 9, true) with { VideoBytes = 5 }));
        Assert.IsNull(Text(Of(StepState.Queued) with { VideoBytes = null }));
        Assert.IsNull(Text(Screens.RecordingPageTests.With(Of(StepState.Cancelled), r => r with { VideoDeleted = true }) with { VideoBytes = null }));

        RecordingItem Of(StepState state) => item(StepName.Speech, state, null, 0, 0, "yes", 9, true) is var one && state == StepState.Cancelled
            ? Screens.RecordingPageTests.With(one, r => r with { Steps = [.. r.Steps.Select(s => s.State == StepState.Queued ? s with { State = StepState.Cancelled } : s)] }) : one;
    }

    /// <summary>The user agreed to other words, or the video is still being downloaded: nothing is stopped and nothing is deleted.</summary>
    [TestMethod]
    [DataRow("consequences")]
    [DataRow("size")]
    [DataRow("download")]
    [DataRow("no such recording")]
    public async Task Win4_AnotherQuestionDeletesNothing(string what)
    {
        await bench.FillAsync();
        CancellationToken step = default;
        bench.Behaviors[what == "download" ? StepName.Video : StepName.Speech] = async (_, _, cancel) =>
        {
            step = cancel;
            going.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        await using var session = Open();
        await going.Task;
        var question = Question(session);
        Assert.AreEqual(what == "download", question is null);
        question ??= new(Bench.First, "0 ГБ", "", "");
        question = what switch
        {
            "consequences" => question with { Text = question.Text.Replace(" Идущий шаг остановится, обработка этой записи прекратится.", "") },
            "size" => question with { Size = "1 ГБ" },
            "no such recording" => question with { Recording = Bench.Second },
            _ => question,
        };
        Assert.IsNull(await session.Actions.DeleteVideoAsync(question));
        Assert.IsFalse(step.IsCancellationRequested);
        Assert.AreEqual(what != "download", File.Exists(Video));
        Assert.AreEqual(0, Events("VideoDeleted"));
    }

    [TestMethod]
    [DataRow("before mark")]
    [DataRow("before file")]
    [DataRow("after file")]
    public async Task Del4_BrokenOffAtAnyPoint(string point)
    {
        await bench.FillAsync();
        Hang(StepName.Speech);
        await using var session = Open(Still with { OnDelete = at => { if (at == point) throw new Crash(); } });
        await going.Task;
        Assert.StartsWith("Не получилось: ошибка программы.", await session.Actions.DeleteVideoAsync(Question(session)!));
        Assert.AreEqual(point != "after file", File.Exists(Video));
        Assert.AreEqual(point == "before mark" ? 0 : 1, Events("VideoDeleted"));
        if (point == "before mark")
            await Finished();
        else
            Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        Assert.AreEqual(point == "before file", session.Read().Recordings.Items[0].VideoLeft);
    }

    [TestMethod]
    [DataRow("busy", "Файл не удалился: он открыт в другой программе. Закройте её и попробуйте ещё раз.")]
    [DataRow("read only", "Файл не удалился: в его свойствах стоит «Только чтение» или к нему закрыт доступ. Исправьте это и попробуйте ещё раз.")]
    public async Task Rec5_AFileIsLeftWithTheReasonAndDeletedLater(string why, string words)
    {
        await bench.FillAsync();
        await using var session = Open();
        await Finished();
        var first = Question(session)!;
        using (why == "busy" ? File.Open(Video, FileMode.Open, FileAccess.Read, FileShare.Read) : null) // a player
        {
            File.SetAttributes(Video, why == "busy" ? FileAttributes.Normal : FileAttributes.ReadOnly);
            Assert.AreEqual(words, await session.Actions.DeleteVideoAsync(first));
            Assert.IsTrue(session.Read().Recordings.Items[0].VideoLeft);
            Assert.AreEqual(words, await session.Actions.DeleteVideoAsync(Question(session)!));
        }

        // The file of the user in its place: not without its own question.
        File.SetAttributes(Video, FileAttributes.Normal);
        File.WriteAllText(Video, "файл пользователя");
        await session.Actions.DoAsync(ScreenAction.DeleteAgain, Bench.First);
        Assert.IsNull(await session.Actions.DeleteVideoAsync(first));
        Assert.IsTrue(File.Exists(Video));
        var again = Question(session)!;
        Assert.StartsWith("Удалить оставшийся файл видео «", again.Title);
        Assert.Contains("Если вы положили его сюда сами, он тоже пропадёт.", again.Text);
        Assert.IsNull(await session.Actions.DeleteVideoAsync(again));
        Assert.IsFalse(File.Exists(Video));
        Assert.AreEqual(1, Events("VideoDeleted"));
    }

    /// <summary>DEL-3 through the window: refused before anything is stopped, without the words of the command.</summary>
    [TestMethod]
    [DataRow("link")]
    [DataRow("folder")]
    public async Task Del3_NothingThroughALink(string what)
    {
        await bench.FillAsync();
        CancellationToken step = default;
        bench.Behaviors[StepName.Speech] = async (_, _, cancel) =>
        {
            step = cancel;
            going.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        await using var session = Open();
        await going.Task;
        var question = Question(session)!;
        var (home, outside) = (Path.GetDirectoryName(Video)!, bench.Folder.Data.Root + "-outside");
        Directory.Move(home, outside);
        try
        {
            if (what == "link")
            {
                using var make = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{home}\" \"{outside}\"") { CreateNoWindow = true })!;
                await make.WaitForExitAsync();
                Assert.AreEqual("Видео не удалено: на пути к нему стоит ссылка на другое место, а через ссылки программа не удаляет. Уберите её и попробуйте ещё раз.", await session.Actions.DeleteVideoAsync(question));
            }
            else
            {
                Directory.CreateDirectory(Video);
                Assert.IsNull(await session.Actions.DeleteVideoAsync(question)); // there is no video any more: nothing to ask
            }

            Assert.IsFalse(step.IsCancellationRequested);
            Assert.IsTrue(File.Exists(Path.Combine(outside, "video.mp4")));
            Assert.AreEqual(0, Events("VideoDeleted"));
        }
        finally
        {
            Directory.Delete(home, recursive: what == "folder"); // the junction itself
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>REC-1: a button whose action does not work yet is in no box; the others are.</summary>
    [TestMethod]
    public void Rec1_OnlyWorkingButtonsAreShown()
    {
        foreach (var (name, item, paused, _, _, can) in Screens.RecordingPageTests.Rows())
        {
            var page = RecordingPage.Of(new ScreenState(Screens.RecordingPageTests.Going(item), Paused: paused), Screens.RecordingPageTests.Id)!;
            var shown = page.Boxes.SelectMany(b => b.Buttons).Select(b => b.Action).Concat(page.OffersCancel ? [ScreenAction.DoNotProcess] : []).ToList();
            var wanted = can & ~ScreenAction.MarkCamera;
            CollectionAssert.AreEquivalent(wanted.Each().ToList(), shown, name);
        }

        foreach (var (name, state, _, _, can) in Screens.RecordingPageTests.Streams())
            CollectionAssert.AreEquivalent(can.Each().ToList(), RecordingPage.Of(new ScreenState(state), $"stream {state.Streams[^1].Row.Id}")!.Boxes.SelectMany(b => b.Buttons).Select(b => b.Action).ToList(), name);

        // Its recording is in the queue: the opened screen becomes that of the recording.
        var known = Screens.RecordingPageTests.State(Screens.RecordingPageTests.Item(StepName.Speech, StepState.Queued), Screens.RecordingPageTests.Stream(StreamState.Queued, 7, Screens.RecordingPageTests.Id));
        Assert.IsTrue(RecordingPage.Of(new ScreenState(known), "stream 7") is { Steps.Count: 7, OffersCancel: true });
    }
}
