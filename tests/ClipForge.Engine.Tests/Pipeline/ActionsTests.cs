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
            late = Task.Run(() => Assert.IsTrue(session.Helpers.Begin(Bench.First, CancellationToken.None) is null || around.IsCompleted));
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
        Break($"UPDATE steps SET state = '{state}', attempts = 2 WHERE name = 'Selection'; UPDATE steps SET state = 'Failed', attempts = 3 WHERE name = 'Video'");
        using var database = bench.Folder.Open();
        Queue.Retry(database, bench.Around.Steps, Bench.First, onlyStopped: true);
        Assert.AreEqual(isBroughtBack ? (StepState.Queued, 0L) : (Enum.Parse<StepState>(state), 2L), bench.Step(StepName.Selection) is var step ? (step.State, step.Attempts) : default);
        Assert.IsTrue(bench.Step(StepName.Video) is { State: StepState.Queued, Attempts: 0 });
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
        foreach (var again in new[] { ScreenAction.Requeue, ScreenAction.Retry, ScreenAction.DeleteAgain })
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

        // Not downloaded, deleted, left: there is nothing to ask.
        Assert.IsNull(Text(item(StepName.Video, StepState.Running, null, 0, 0, "yes", 9, true) with { VideoBytes = 5 }));
        Assert.IsNull(Text(Of(StepState.Queued) with { VideoBytes = null }));
        Assert.IsNull(Text(Screens.RecordingPageTests.With(Of(StepState.Cancelled), r => r with { VideoDeleted = true })));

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

        // REC-5: "delete the file again" is no way around the question.
        await session.Actions.DoAsync(ScreenAction.DeleteAgain, Bench.First);
        Assert.IsFalse(step.IsCancellationRequested);
        Assert.AreEqual((what != "download", 0), (File.Exists(Video), Events("VideoDeleted")));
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
    public async Task Rec5_ABusyFileIsLeftAndDeletedLater()
    {
        await bench.FillAsync();
        await using var session = Open();
        await Finished();
        using (File.Open(Video, FileMode.Open, FileAccess.Read, FileShare.Read)) // a player
        {
            Assert.IsNull(await session.Actions.DeleteVideoAsync(Question(session)!)); // the box of the screen says it
            Assert.IsTrue(session.Read().Recordings.Items[0].VideoLeft);
            Assert.AreEqual("Файл всё ещё занят. Закройте программу, в которой он открыт, и попробуйте ещё раз.", await session.Actions.DoAsync(ScreenAction.DeleteAgain, Bench.First));
        }

        Assert.IsNull(await session.Actions.DoAsync(ScreenAction.DeleteAgain, Bench.First));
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
                Assert.AreEqual("Видео не удалено: с файлом или папкой на пути к нему что-то не так. Подробности — в техническом журнале, папка logs.", await session.Actions.DeleteVideoAsync(question));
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
            var wanted = can & ~(ScreenAction.MarkCamera | ScreenAction.FreeSpace | (name == "not-ready" ? ScreenAction.CheckAgain : ScreenAction.None));
            CollectionAssert.AreEquivalent(wanted.Each().ToList(), shown, name);
        }

        foreach (var (name, state, _, _, _) in Screens.RecordingPageTests.Streams())
            Assert.IsTrue(RecordingPage.Of(new ScreenState(state), state.Streams[^1].Row.Id)!.Boxes.All(b => !b.Buttons.Any()), name);
    }
}
