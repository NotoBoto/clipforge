using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Pipeline;

[TestClass]
public sealed class CommandsTests : IDisposable
{
    private readonly Bench bench = new();

    public void Dispose() => bench.Dispose();

    [TestMethod]
    [DataRow("")]
    [DataRow("start")]
    [DataRow("status now")]
    [DataRow("add channel_one")]
    [DataRow("channel get x")]
    public async Task Cmd1_UnknownCommandIsCode2AndChangesNothing(string command)
    {
        var (code, output) = await bench.DoAsync(command);
        Assert.AreEqual(2, code);
        Assert.Contains("channel set", output);
        Assert.IsEmpty(Directory.GetFileSystemEntries(bench.Folder.Data.Root));
    }

    [TestMethod]
    [DataRow("1000000001")]
    [DataRow("https://www.twitch.tv/videos/1000000001?t=1h2m")]
    [DataRow("twitch.tv/videos/1000000001/")]
    [DataRow("0001000000001")]
    [DataRow("twitch.tv/videos/01000000001")]
    public async Task Cmd2_SecondAddOfTheSameRecordingAddsNothing(string address)
    {
        await bench.FillAsync();
        Assert.AreEqual(0, (await bench.DoAsync($"add channel_one {address}")).Code);
        Assert.HasCount(6, bench.Look(d => Queue.Read(d).Single().Steps));
    }

    [TestMethod]
    [DataRow("add channel_one https://example.com/videos/1000000002")]
    [DataRow("add channel_one ../1000000002")]
    [DataRow("add channel_two 1000000002")]
    [DataRow("add channel_one 000")]
    [DataRow("retry 1000000002")]
    [DataRow("cancel 1000000002")]
    [DataRow("retry 1000000001")]
    [DataRow("channel set no-such-file.json")]
    public async Task Cmd2_RefusedCommandIsCode1AndChangesNothing(string command)
    {
        await bench.FillAsync();
        var before = bench.Result();
        Assert.AreEqual(1, (await bench.DoAsync(command)).Code);
        Assert.AreEqual(before, bench.Result());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("data")]
    [DataRow(@"C:\no-such-folder-of-clipforge")]
    public async Task Cmd3_WithoutTheFolderNothingIsWritten(string? data)
    {
        using var output = new StringWriter();
        Assert.AreEqual(1, await Commands.RunAsync(["add", "channel_one", Bench.First], data, output, CancellationToken.None, bench.Around));
        Assert.Contains("CLIPFORGE_DATA", output.ToString());
        Assert.IsFalse(Directory.Exists(data));
    }

    [TestMethod]
    public async Task Cmd4_NextToAnotherCommandOnlyStatusWorks()
    {
        await bench.FillAsync();
        var before = bench.Result();
        using (new FileStream(Path.Combine(bench.Folder.Data.Root, "clipforge.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            foreach (var command in new[] { "add channel_one 1000000002", "retry 1000000001", "cancel 1000000001",
                $"channel set {Path.Combine(bench.Folder.Data.Root, "profile.json")}" })
            {
                var (code, output) = await bench.DoAsync(command);
                Assert.AreEqual(1, code, command);
                Assert.Contains("уже запущено; остановите run (Ctrl+C) и повторите", output);
            }

            Assert.AreEqual(0, (await bench.DoAsync("status")).Code);
        }

        Assert.AreEqual(before, bench.Result());
    }

    [TestMethod]
    public async Task Cmd4_StatusCreatesAndChangesNothing()
    {
        Assert.AreEqual(0, (await bench.DoAsync("status")).Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(bench.Folder.Data.Root));

        await bench.FillAsync();
        var before = File.ReadAllBytes(bench.Folder.Data.Database);
        Assert.Contains(Bench.First, (await bench.DoAsync("status")).Output);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(bench.Folder.Data.Database));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => bench.Look(d => d.Connection.Execute("DELETE FROM steps")));
    }

    [TestMethod]
    public async Task Cmd6_CancelledAndBackByRetry()
    {
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute("UPDATE steps SET state = 'Failed', attempts = 3, space_stops = 2, round = 4 WHERE name = 'Speech'"); });
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        Assert.AreEqual(1, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(RecordingState.InQueue, bench.Row().State);
        Assert.AreEqual((0L, 0L, 0L), (bench.Step(StepName.Speech).Attempts, bench.Step(StepName.Speech).SpaceStops, bench.Step(StepName.Speech).Round));
        CollectionAssert.AreEqual(new[] { "ProfileChanged", "CameraChanged", "RecordingCancelled", "RecordingRequeued" }, bench.Look(TestFolder.Events));
    }

    /// <summary>The selection needs the windows of donations, and these, once they have to be made again, need the video.</summary>
    [TestMethod]
    public async Task Cmd2_RetryFindsLostFilesOneBehindTheOther()
    {
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute("UPDATE steps SET state = iif(name = 'Selection', 'Failed', 'Done')"); });
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        CollectionAssert.AreEqual(new[] { StepName.Video, StepName.Chat, StepName.Speech, StepName.AlertWindows, StepName.Selection },
            bench.Row().Steps.Where(s => s.State == StepState.Queued).Select(s => s.Name).ToArray());
    }

    /// <summary>`run` saves the clips while `status` is between its reads.</summary>
    [TestMethod]
    public async Task Cmd4_StatusShowsOneMoment()
    {
        await bench.FillAsync();
        using var other = bench.Folder.Open();
        TestFolder.Complete(other, StepName.Video);
        bench.OnFiles = () =>
        {
            bench.OnFiles = null;
            SelectionResult.Save(other, TestFolder.Step(other, StepName.Selection), [TestFolder.Clip(1)], TestFolder.Settings);
        };
        Assert.DoesNotContain("балл", (await bench.DoAsync("status")).Output);
        Assert.IsNull(bench.OnFiles);
        Assert.Contains("балл", (await bench.DoAsync("status")).Output);
    }

    [TestMethod]
    public async Task Cmd4_StatusWhileTheBaseIsBeingCreated()
    {
        using var creating = Database.Connect(bench.Folder.Data.Database);
        creating.Execute("PRAGMA journal_mode=WAL");
        using var transaction = creating.BeginTransaction();
        creating.Execute("CREATE TABLE channels (id)");
        var (code, output) = await bench.DoAsync("status");
        Assert.AreEqual((0, "записей нет"), (code, output.Trim()));
    }

    /// <summary>DB-6: no row in the journal, no change.</summary>
    [TestMethod]
    [DataRow("cancel 1000000001", StepState.Queued)]
    [DataRow("retry 1000000001", StepState.Failed)]
    public async Task Db6_CommandAndItsJournalRowAreOneTransaction(string command, StepState state)
    {
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(_ =>
            {
                database.Connection.Execute("UPDATE steps SET state = $s WHERE name = 'Video'", ("$s", state.ToString()));
                database.Connection.Execute("CREATE TRIGGER broken BEFORE INSERT ON journal BEGIN SELECT RAISE(ABORT, 'broken'); END");
            });
        var before = bench.Result();
        Assert.AreEqual(1, (await bench.DoAsync(command)).Code);
        Assert.AreEqual(before, bench.Result());
    }

    [TestMethod]
    public void Settings_PathOrRefusal()
    {
        var folder = bench.Folder.Data;
        Assert.Throws<RefusedException>(() => folder.Setting("ffmpeg"));
        File.WriteAllText(Path.Combine(folder.Root, "settings.json"), """{"ffmpeg": "C:\\x\\ffmpeg.exe"}""");
        Assert.AreEqual(@"C:\x\ffmpeg.exe", folder.Setting("ffmpeg"));
        Assert.Throws<RefusedException>(() => folder.Setting("python"));
    }
}
