using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>WIN-1, UI-5, UI-11: the work of the open window, without the window.</summary>
[TestClass]
public class SessionTests
{
    private readonly Bench bench = new();

    [TestCleanup]
    public void Cleanup() => bench.Dispose();

    /// <summary>Waits for ever: only <see cref="Session.Wake"/> and the exit end the wait.</summary>
    private Surroundings Still => bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) };

    /// <summary>Every wait takes an hour of the clock of the test.</summary>
    private Surroundings Hourly => bench.Around with
    {
        Wait = async (_, cancel) =>
        {
            await Task.Delay(1, cancel);
            bench.Folder.Clock.Time += TimeSpan.FromHours(1);
        },
    };

    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private string Data => bench.Folder.Data.Root;

    [TestMethod]
    public async Task Win1_NextToTheWindowOnlyStatusWorks()
    {
        await bench.FillAsync();
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        await using var session = Session.Open(Data, Still)!;
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the recording is done");
        var before = bench.Result();
        foreach (var command in new[] { "add channel_one 1000000002", "retry 1000000001", "cancel 1000000001", "run", "delete video 1000000001 --yes",
            $"delete clip {Guid.Empty} --yes", $"restore {copy}", $"channel set {Path.Combine(Data, "profile.json")}" })
        {
            var (code, output) = await bench.DoAsync(command);
            Assert.AreEqual(1, code, command);
            Assert.AreEqual("ClipForge уже запущен; закройте его через значок в трее и повторите", output.Trim());
        }

        var status = await bench.DoAsync("status");
        Assert.AreEqual(0, status.Code);
        Assert.Contains("закончена", status.Output);
        Assert.AreEqual(before, bench.Result());
    }

    [TestMethod]
    public async Task Win1_WithoutWorkTheLoopWaitsAndTakesWhatCame()
    {
        await bench.SetProfileAsync(Bench.Profile);
        await using var session = Session.Open(Data, Still)!;
        await FakeStep.Until(() => Backup.Copies(bench.Folder.Data).Count == 1, "the loop has begun");
        using (var other = bench.Folder.Open()) // as a button of the window: a connection of its own
            Engine.Channels.Channel.AddRecording(other, "channel_one", Bench.First);
        session.Wake();
        await FakeStep.Until(() => session.Read().Recordings.Items is [{ Channel: "channel_one", Row.State: RecordingState.Finished }], "the recording is done");
        Assert.IsFalse(session.Read().Broken);
    }

    [TestMethod]
    public async Task Win1_TheExitIsNotAnAttemptAndTheWorkGoesOn()
    {
        await bench.FillAsync();
        var going = new TaskCompletionSource();
        bench.Behaviors[StepName.Speech] = async (_, start, cancel) =>
        {
            if (start > 1)
                return null;
            going.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        var session = Session.Open(Data, Still)!;
        await going.Task;
        await session.DisposeAsync();
        Assert.IsTrue(bench.Step(StepName.Speech) is { State: StepState.Queued, Attempts: 0 });
        Assert.IsTrue(LoopTests.IsFree(Path.Combine(Data, "clipforge.lock")));
        await using var next = Session.Open(Data, Still)!;
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the recording is done");
    }

    [TestMethod]
    public async Task Ui5_ASecondStartShowsTheOpenWindowOfThisFolderOnly()
    {
        using var other = new TestFolder();
        await using var session = Session.Open(Data, Still)!;
        await using var neighbour = Session.Open(other.Data.Root, Still); // a folder of its own is a window of its own
        Assert.IsNotNull(neighbour);
        var (shown, shownNextDoor) = (0, 0);
        neighbour.Listen(() => Interlocked.Increment(ref shownNextDoor)); // the first to hear, if the signal were common
        session.Listen(() =>
        {
            Interlocked.Increment(ref shown);
            session.Shown();
        });
        foreach (var spelled in new[] { Data, Data.ToUpperInvariant(), Data + Path.DirectorySeparatorChar })
        {
            shown = 0;
            Assert.IsNull(Session.Open(spelled, patience: Long), spelled);
            Assert.IsGreaterThan(0, shown);
        }

        Assert.AreEqual(0, shownNextDoor);
    }

    [TestMethod]
    public async Task Ui5_AWindowThatIsSilentIsNamedInWords()
    {
        await using var session = Session.Open(Data, Still)!;
        Assert.AreEqual("ClipForge уже запущен, значок в трее", Refusal(Data, TimeSpan.FromMilliseconds(300)));
        using var asked = new ManualResetEventSlim();
        session.Listen(asked.Set); // it was only starting: the request has not been lost
        Assert.IsTrue(asked.Wait(Long));
        session.Shown();
        Assert.AreEqual("ClipForge уже запущен, значок в трее", Refusal(Data, TimeSpan.FromMilliseconds(300)), "an old answer is not an answer");
    }

    [TestMethod]
    [DataRow(130)]
    [DataRow(150)]
    [DataRow(350)]
    public async Task Ui5_ASlowAnswerIsNotLost(int delay)
    {
        await using var session = Session.Open(Data, Still)!;
        var asked = 0;
        session.Listen(() =>
        {
            if (Interlocked.Increment(ref asked) > 1)
                return; // one answer, between two requests: a new request must not erase it
            Thread.Sleep(delay);
            session.Shown();
        });
        Assert.IsNull(Session.Open(Data, patience: TimeSpan.FromSeconds(10)));
    }

    [TestMethod]
    public async Task Ui5_AnAnswerAfterTheExitDoesNoHarm()
    {
        var session = Session.Open(Data, Still)!;
        await session.DisposeAsync();
        session.Shown(); // on a thread of the pool an exception would end the program
    }

    [TestMethod]
    public async Task Ui5_AWindowThatIsClosingGivesItsPlace()
    {
        var closing = Session.Open(Data, Still)!;
        var second = Task.Run(() => Session.Open(Data, Still, Long));
        await Task.Delay(300);
        Assert.IsFalse(second.IsCompleted);
        await closing.DisposeAsync();
        await using var session = await second;
        Assert.IsNotNull(session);
    }

    [TestMethod]
    public async Task Ui5_OfTwoStartsAtOnceOneWorksAndTheOtherShowsIt()
    {
        for (var i = 0; i < 10; i++)
        {
            using var together = new Barrier(2);
            var starts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                together.SignalAndWait();
                var session = Session.Open(Data, Still, Long);
                session?.Listen(session.Shown);
                return session;
            })));
            await using var one = starts.Single(s => s is not null);
        }
    }

    [TestMethod]
    public void Ui5_AWindowWithOtherRightsIsNamedInWords()
    {
        var id = Guid.NewGuid();
        var closed = new EventWaitHandleSecurity();
        closed.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, EventWaitHandleRights.FullControl, AccessControlType.Deny));
        using var asked = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, $@"Local\ClipForge-{id}-asked", out _, closed);
        using var only = FolderLock.Take(bench.Folder.Data, $"window 1 {id}");
        var began = Stopwatch.StartNew();
        Assert.AreEqual("ClipForge уже запущен, значок в трее", Refusal(Data, Long));
        Assert.IsLessThan(Long, began.Elapsed);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("data")]
    [DataRow(@"C:\no-such-folder-of-clipforge")]
    public void Ui11_WithoutTheFolder(string? data)
    {
        Assert.AreEqual("Не задана папка данных. Программа не знает, куда складывать записи. Нужна переменная Windows CLIPFORGE_DATA.", Refusal(data));
        Assert.IsFalse(Directory.Exists(data));
    }

    [TestMethod]
    public async Task Ui11_UnfinishedRestoreCreatesNoBase()
    {
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            Backup.Make(database, Backup.Daily);
        File.Delete(bench.Folder.Data.Database);
        Assert.AreEqual("Возврат к копии базы не закончен. Программа не работает, пока он не завершён. Закройте это окно и повторите возврат командой: ClipForge.Cli restore <файл из папки backup>", Refusal(Data));
        Assert.IsFalse(File.Exists(bench.Folder.Data.Database));
        Assert.IsTrue(LoopTests.IsFree(Path.Combine(Data, "clipforge.lock")));
    }

    [TestMethod]
    public async Task Ui11_NextToRunTheBaseIsNotTouched()
    {
        await bench.FillAsync();
        var going = new TaskCompletionSource();
        bench.Behaviors[StepName.Video] = async (_, _, cancel) =>
        {
            going.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        using var stop = new CancellationTokenSource();
        var run = bench.DoAsync("run", stop.Token);
        await going.Task;
        var before = bench.Result();
        var began = Stopwatch.StartNew();
        Assert.AreEqual("Записи обрабатывает команда run в другом окне. Остановите её (Ctrl+C) и откройте ClipForge снова.", Refusal(Data, Long));
        Assert.IsLessThan(Long, began.Elapsed); // there is no window to wait for
        Assert.AreEqual(before, bench.Result());
        await stop.CancelAsync();
        Assert.AreEqual(4, (await run).Code);
    }

    [TestMethod]
    public async Task Db7_Log1_OnceADayWithoutARestart()
    {
        var clock = bench.Folder.Clock;
        Directory.CreateDirectory(bench.Folder.Data.Logs);
        var (old, fresh) = (Path.Combine(bench.Folder.Data.Logs, "old.log"), Path.Combine(bench.Folder.Data.Logs, "fresh.log"));
        foreach (var (log, days) in new[] { (old, 13), (fresh, 5) })
        {
            File.WriteAllText(log, "x");
            File.SetLastWriteTimeUtc(log, clock.Time.UtcDateTime.AddDays(-days));
        }

        var start = clock.Time;
        await using (Session.Open(Data, Hourly)!)
            await FakeStep.Until(() => clock.Time >= start.AddHours(50), "two days"); // from noon: the third day has begun
        var days2 = Backup.Copies(bench.Folder.Data).Select(c => Path.GetFileName(c)[10..18]).ToList();
        CollectionAssert.AreEqual(days2.Distinct().ToList(), days2); // never two for a day
        CollectionAssert.IsSubsetOf(new[] { "20261226", "20261227", "20261228" }, days2);
        Assert.IsFalse(File.Exists(old));
        Assert.IsTrue(File.Exists(fresh));
    }

    [TestMethod]
    public async Task Db7_AFailedCopyIsRepeatedInAnHourAndStopsNothing()
    {
        await bench.SetProfileAsync(Bench.Profile);
        var clock = bench.Folder.Clock;
        var start = clock.Time;
        var minute = bench.Around with
        {
            Wait = async (_, cancel) =>
            {
                await Task.Delay(1, cancel);
                clock.Time += TimeSpan.FromMinutes(10);
            },
        };
        await using var session = Session.Open(Data, minute)!;
        await FakeStep.Until(() => Backup.Copies(bench.Folder.Data).Count == 1, "the first copy");
        var block = Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Backups, "clipforge.part.db")).FullName;
        await FakeStep.Until(() => clock.Time >= start.AddHours(15), "the next day");
        using (var other = bench.Folder.Open())
            Engine.Channels.Channel.AddRecording(other, "channel_one", Bench.First);
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the work goes on");
        Assert.IsFalse(session.Read().Broken);
        var failures = Directory.GetFiles(bench.Folder.Data.Logs, "????-??-??.log").Sum(f => ReadShared(f).Split("the daily copy").Length - 1);
        Assert.IsInRange(1, (int)(clock.Time - start.AddHours(12)).TotalHours + 1, failures);
        Directory.Delete(block);
        await FakeStep.Until(() => Backup.Copies(bench.Folder.Data).Count == 2, "the repeated copy");
    }

    [TestMethod]
    public async Task Win1_AnErrorOfTheProgramIsShownAndTheLoopBeginsAnew()
    {
        await bench.FillAsync();
        var block = Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Backups, "clipforge.part.db")).FullName;
        var again = new SemaphoreSlim(0);
        await using var session = Session.Open(Data, bench.Around with { Wait = (_, cancel) => again.WaitAsync(cancel) })!;
        await FakeStep.Until(() => session.Read().Broken, "the error is shown");
        Directory.Delete(block);
        again.Release();
        await FakeStep.Until(() => session.Read() is { Broken: false, Recordings.Items: [{ Row.State: RecordingState.Finished }] }, "the recording is done");
    }

    [TestMethod]
    public async Task Win1_ABaseThatCannotBeReadIsShownAsAnError()
    {
        await bench.FillAsync();
        await using var session = Session.Open(Data, Still)!;
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the recording is done");
        Assert.IsFalse(session.Read().Broken);
        using (var other = Database.Connect(bench.Folder.Data.Database))
            other.Execute("PRAGMA user_version=99");
        Assert.IsTrue(session.Read() is { Broken: true, Recordings.Items.Count: 1 });
    }

    private static string Refusal(string? data, TimeSpan? patience = null) => Assert.ThrowsExactly<RefusedException>(() => { _ = Session.Open(data, patience: patience); }).Message;

    internal static string ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(file).ReadToEnd();
    }
}
