using System.Diagnostics;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>`restore`, the way the user calls it; every rename and every bad copy one by one are in RestoreTests.</summary>
[TestClass]
[DoNotParallelize] // many processes and returns one after another: next to them the tests of silent programs run out of time in CI
public sealed class RestoreCommandTests : IDisposable
{
    private static readonly string[] Points =
    [
        "before clipforge.db", "after clipforge.db", "before clipforge.db-wal", "after clipforge.db-wal",
        "before clipforge.db-shm", "after clipforge.db-shm", "before clipforge.db.restore", "after clipforge.db.restore",
    ];

    private readonly Bench bench = new();

    public void Dispose() => bench.Dispose();

    public static IEnumerable<object[]> AllPoints => Points.Select(p => new object[] { p });

    /// <summary>A copy with one unfinished recording; the second one is only in the -wal of a killed process.</summary>
    private async Task<string> CopyThenKillAsync()
    {
        await bench.FillAsync();
        var copy = Copy();
        bench.Folder.KillWhile(d => Channel.AddRecording(d, "channel_one", Bench.Second));
        return copy;
    }

    private string Copy()
    {
        using var database = bench.Folder.Open();
        return Backup.Make(database, Backup.Daily);
    }

    /// <summary>The program itself, as in the terminal.</summary>
    private async Task<(int Code, string Output)> CliAsync(params string[] arguments)
    {
        using var program = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ClipForge.Cli.exe"), arguments)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Console.OutputEncoding,
            Environment = { ["CLIPFORGE_DATA"] = bench.Folder.Data.Root },
        })!;
        var output = await program.StandardOutput.ReadToEndAsync();
        await program.WaitForExitAsync();
        return (program.ExitCode, output);
    }

    [TestMethod]
    [DynamicData(nameof(AllPoints))]
    public async Task Db8_KilledAtAnyRenameThenRepeated(string point)
    {
        var copy = await CopyThenKillAsync();
        var marker = Path.Combine(bench.Folder.Data.Root, "marker");
        using (var application = Process.Start(new ProcessStartInfo(
            Path.ChangeExtension(typeof(JobHost).Assembly.Location, ".exe"), ["restore", bench.Folder.Data.Root, copy, point, marker])
        { CreateNoWindow = true })!)
        {
            try
            {
                await FakeStep.Until(() => File.Exists(marker) || application.HasExited, "the return has not begun");
                Assert.IsFalse(application.HasExited);
                Assert.AreEqual(1, (await CliAsync("restore", copy)).Code, "CMD-4: the folder is taken");
            }
            finally
            {
                application.Kill(); // also when the test fails: it would wait for ever
                await application.WaitForExitAsync();
            }
        }

        await FakeStep.Until(() => LoopTests.IsFree(Path.Combine(bench.Folder.Data.Root, "clipforge.lock")), "the lock outlives the process");
        if (point != Points[0] && point != Points[^1])
            foreach (var command in new[] { "run", "status" })
            {
                Assert.AreEqual(1, (await CliAsync(command)).Code, command);
                Assert.Contains("повторите restore", (await bench.DoAsync(command)).Output);
                Assert.IsFalse(File.Exists(bench.Folder.Data.Database));
            }

        if (point != Points[^1]) // after the last rename nothing is left to repeat
            Assert.AreEqual(0, (await CliAsync("restore", copy)).Code);

        var replaced = Directory.GetDirectories(bench.Folder.Data.Backups, "replaced-*").Single();
        using (var old = Database.Connect(Path.Combine(replaced, "clipforge.db")))
            Assert.AreEqual(2L, old.Scalar<long>("SELECT count(*) FROM recordings")); // the last change is there
        Assert.AreEqual(1, bench.Look(d => Queue.Read(d)).Count);
        Assert.IsTrue(bench.Row().Steps.All(s => s.State == StepState.WaitsAfterRestore));
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "CameraChanged", "RecordingAdded", "Restored" }, bench.Look(TestFolder.Events));
        Assert.AreEqual(3, (await CliAsync("run")).Code); // waits for the user
    }

    /// <summary>The other side of <see cref="Db8_KilledAtAnyRenameThenRepeated"/>, inside the process to be killed.</summary>
    internal static Task<int> RunToBeKilledAsync(string folder, string copy, string point, string marker) =>
        Commands.RunAsync(["restore", copy], folder, Console.Out, CancellationToken.None, new Surroundings
        {
            OnRestoreRename = reached =>
            {
                if (reached != point)
                    return;
                File.WriteAllText(marker, "");
                Thread.Sleep(Timeout.Infinite);
            },
        });

    [TestMethod]
    [DataRow("no copies")]
    [DataRow("missing")]
    [DataRow("not a copy")]
    [DataRow("damaged")]
    [DataRow("busy")]
    public async Task Db8_RefusedReturnChangesNothing(string why)
    {
        await bench.FillAsync();
        var copy = why == "no copies" ? Path.Combine(bench.Folder.Data.Backups, "clipforge-20261226-120000-daily.db") : Copy();
        if (why == "missing")
            copy += "x";
        if (why == "not a copy")
            File.WriteAllText(copy, "text");
        if (why == "damaged")
            using (var file = File.OpenWrite(copy))
            {
                file.Position = 4096;
                file.Write(new byte[(int)file.Length - 4096]);
            }

        var before = bench.Result();
        var files = Files();
        using (why == "busy" ? new FileStream(bench.Folder.Data.Database, FileMode.Open, FileAccess.Read, FileShare.ReadWrite) : null)
        {
            var (code, output) = await CliAsync("restore", copy);
            Assert.AreEqual(1, code);
            Assert.IsNotEmpty(output);
            output = (await bench.DoAsync($"restore {copy}")).Output;
            Assert.Contains(why switch
            {
                "no copies" or "missing" => $"такой копии нет; нужен путь к файлу из {bench.Folder.Data.Backups}",
                "not a copy" => "это не копия базы ClipForge",
                "damaged" => "копия повреждена",
                _ => "база занята другой программой",
            }, output);
        }

        Assert.AreEqual(before, bench.Result());
        CollectionAssert.AreEqual(files, Files());

        string[] Files() => [.. Directory.GetFileSystemEntries(bench.Folder.Data.Root, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("clipforge.db-") && !f.EndsWith(".lock", StringComparison.Ordinal)).Order()]; // `status` of Result opens the base
    }

    /// <summary>What the message about a base that cannot be opened advises does help.</summary>
    [TestMethod]
    [DataRow("damaged", "база повреждена")]
    [DataRow("copy", "на месте базы лежит копия")]
    [DataRow("lost", "возврат не закончен")]
    public async Task Db8_TheAdvisedCommandHelps(string trouble, string message)
    {
        await bench.FillAsync();
        var copy = Copy();
        if (trouble == "copy")
            File.Copy(copy, bench.Folder.Data.Database, overwrite: true);
        else if (trouble == "lost")
            File.Delete(bench.Folder.Data.Database);
        else
            File.WriteAllText(bench.Folder.Data.Database, new string('x', 5000));

        foreach (var command in new[] { "run", "status" })
        {
            var (code, output) = await bench.DoAsync(command);
            Assert.AreEqual(1, code);
            Assert.Contains(message, output);
            Assert.Contains("restore <файл из папки backup>", output);
        }

        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.AreEqual(RecordingState.WaitsForUser, bench.Row().State);
    }

    /// <summary>The copy does not know that the video was deleted after it.</summary>
    [TestMethod]
    public async Task Db8_VideoDeletedAfterTheCopyComesBackOnlyByRetry()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Layout] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        await bench.DoAsync("run");
        var copy = Copy();
        Assert.AreEqual(0, (await bench.DoAsync($"delete video {Bench.First} --yes")).Code);
        bench.Behaviors.Clear();
        bench.Started.Clear();

        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.AreEqual(3, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
        var status = (await bench.DoAsync("status")).Output;
        Assert.Contains("video.mp4: retry сделает или скачает его заново", status);
        Assert.DoesNotContain("было скачано", status); // said once
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(1, bench.Count(StepName.Video));
    }

    /// <summary>No step needs the video any more, so `retry` has nothing to say about it.</summary>
    [TestMethod]
    public async Task Db8_VideoOfAFinishedRecordingDeletedAfterTheCopyIsNamed()
    {
        await bench.FillAsync();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        var copy = Copy();
        Assert.DoesNotContain("файла нет", (await bench.DoAsync("status")).Output);
        Assert.AreEqual(0, (await bench.DoAsync($"delete video {Bench.First} --yes")).Code);
        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.Contains("видео было скачано, но файла нет", (await bench.DoAsync("status")).Output);
    }

    /// <summary>Another program takes a file after the check that the base is free.</summary>
    [TestMethod]
    [DataRow("clipforge.db")]
    [DataRow("clipforge.db-wal")]
    public async Task Db8_FileTakenBeforeItsRenameThenRepeated(string name)
    {
        var copy = await CopyThenKillAsync();
        FileStream? held = null;
        using var output = new StringWriter();
        var code = await Commands.RunAsync(["restore", copy], bench.Folder.Data.Root, output, CancellationToken.None, bench.Around with
        {
            OnRestoreRename = point =>
            {
                if (point == $"before {name}")
                    held = new FileStream(Path.Combine(bench.Folder.Data.Root, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            },
        });
        held!.Dispose();
        Assert.AreEqual(1, code);
        Assert.Contains("база занята другой программой; закройте её и повторите restore", output.ToString());
        if (name == "clipforge.db")
            Assert.AreEqual(2, bench.Look(d => Queue.Read(d)).Count); // the former base is in its place, whole

        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        using var old = Database.Connect(Path.Combine(Directory.GetDirectories(bench.Folder.Data.Backups, "replaced-*").Single(), "clipforge.db"));
        Assert.AreEqual(2L, old.Scalar<long>("SELECT count(*) FROM recordings"));
        Assert.AreEqual(RecordingState.WaitsForUser, bench.Row().State);
    }

    /// <summary>For a moment `restore` holds each file of the base alone (DB-8, step 3); the -wal is SQLite's to open: SQLITE_CANTOPEN.</summary>
    [TestMethod]
    [DataRow("")]
    [DataRow("-wal")]
    public async Task Cmd4_StatusWhileTheBaseIsHeld(string suffix)
    {
        await CopyThenKillAsync();
        using var held = new FileStream(bench.Folder.Data.Database + suffix, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (code, output) = await bench.DoAsync("status");
        Assert.AreEqual(1, code);
        Assert.Contains("базу сейчас не открыть", output);
    }

    /// <summary>CMD-4: `status` takes no lock. It may be told to come later, but it never breaks the return or fails itself.</summary>
    [TestMethod]
    public async Task Cmd4_StatusNextToRestore()
    {
        await bench.FillAsync();
        var copy = Copy();
        var ended = false;
        var looking = Task.Run(async () =>
        {
            var answers = new HashSet<string>();
            while (!Volatile.Read(ref ended))
            {
                if (await bench.DoAsync("status") is { Code: not 0 } refused)
                    answers.Add(refused.Output.Trim());
                await Task.Delay(1); // without a pause a slow machine never finds the base free
            }

            return answers;
        });
        for (var i = 0; i < 40; i++)
        {
            var (code, output) = await Task.Run(() => bench.DoAsync($"restore {copy}"));
            if (code != 0)
                Assert.Contains("база занята другой программой", output);
        }

        Volatile.Write(ref ended, true);
        foreach (var answer in await looking)
            Assert.IsTrue(answer.StartsWith("возврат не закончен", StringComparison.Ordinal)
                || answer.StartsWith("базу сейчас не открыть", StringComparison.Ordinal), answer);
        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.AreEqual(RecordingState.WaitsForUser, bench.Row().State);
    }
}
