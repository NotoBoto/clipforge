using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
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

    private string Data => bench.Folder.Data.Root;

    [TestMethod]
    public async Task Win1_NextToTheWindowOnlyStatusWorks()
    {
        await bench.FillAsync();
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        await using var session = Session.Open(Data, Still);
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
        await using var session = Session.Open(Data, Still);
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
        var session = Session.Open(Data, Still);
        await going.Task;
        await session.DisposeAsync();
        Assert.IsTrue(bench.Step(StepName.Speech) is { State: StepState.Queued, Attempts: 0 });
        Assert.IsTrue(LoopTests.IsFree(Path.Combine(Data, "clipforge.lock")));
        await using var next = Session.Open(Data, Still);
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the recording is done");
    }

    [TestMethod]
    public async Task Ui5_TheSecondStartSaysThatTheFirstIsInTheTray()
    {
        await using var session = Session.Open(Data, Still);
        Assert.AreEqual("ClipForge уже запущен, значок в трее", Refusal(Data));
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
        Assert.AreEqual("Возврат к копии базы не закончен. Программа не работает, пока он не завершён. Повторите возврат.", Refusal(Data));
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
        Assert.AreEqual("Записи обрабатывает команда run в другом окне. Остановите её (Ctrl+C) и откройте ClipForge снова.", Refusal(Data));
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
        await using (Session.Open(Data, Hourly))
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
        await using var session = Session.Open(Data, minute);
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
        await using var session = Session.Open(Data, bench.Around with { Wait = (_, cancel) => again.WaitAsync(cancel) });
        await FakeStep.Until(() => session.Read().Broken, "the error is shown");
        Directory.Delete(block);
        again.Release();
        await FakeStep.Until(() => session.Read() is { Broken: false, Recordings.Items: [{ Row.State: RecordingState.Finished }] }, "the recording is done");
    }

    [TestMethod]
    public async Task Win1_ABaseThatCannotBeReadIsShownAsAnError()
    {
        await bench.FillAsync();
        await using var session = Session.Open(Data, Still);
        await FakeStep.Until(() => bench.Row().State == RecordingState.Finished, "the recording is done");
        Assert.IsFalse(session.Read().Broken);
        using (var other = Database.Connect(bench.Folder.Data.Database))
            other.Execute("PRAGMA user_version=99");
        Assert.IsTrue(session.Read() is { Broken: true, Recordings.Items.Count: 1 });
    }

    private static string Refusal(string? data) => Assert.ThrowsExactly<RefusedException>(() => { _ = Session.Open(data); }).Message;

    private static string ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(file).ReadToEnd();
    }
}
