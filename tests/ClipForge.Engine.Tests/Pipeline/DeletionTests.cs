using System.Diagnostics;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>`delete video`, `delete clip` (DEL-2…DEL-5), only on temporary folders with invented files.</summary>
[TestClass]
public sealed class DeletionTests : IDisposable
{
    private readonly Bench bench = new();
    private readonly string outside = Directory.CreateTempSubdirectory("clipforge-test-").FullName;

    public void Dispose()
    {
        bench.Dispose();
        Directory.Delete(outside, recursive: true);
    }

    private List<string> Clips() => bench.Look(d => d.Connection.Query("SELECT id FROM clips ORDER BY rowid", r => r.GetString(0)));

    private List<string> Files() => [.. new[] { bench.Folder.Data.Recordings, bench.Folder.Data.Clips }.Where(Directory.Exists)
        .SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories)).Order()];

    private int Events(string name) => bench.Look(TestFolder.Events).Count(e => e == name);

    /// <summary>The recording is finished; the command, without --yes, and its file.</summary>
    private async Task<(string Command, string File)> FinishedAsync(string kind)
    {
        await bench.FillAsync();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        return Named(kind);
    }

    private (string Command, string File) Named(string kind) => kind == "video"
        ? ($"delete video {Bench.First}", bench.Folder.Data.Video(Bench.First))
        : ($"delete clip {Clips()[0]}", bench.Folder.Data.Clip(Guid.Parse(Clips()[0])));

    [TestMethod]
    [DataRow("video", "нельзя будет перемонтировать")]
    [DataRow("clip", "заново не монтируется")]
    public async Task Del2_WithoutYesOnlyShows(string kind, string consequence)
    {
        var (command, file) = await FinishedAsync(kind);
        using (var big = File.OpenWrite(file))
            big.SetLength(3 << 19);
        var before = (bench.Result(), string.Join('\n', Files()));
        var (code, output) = await bench.DoAsync(command);
        Assert.AreEqual(1, code);
        Assert.Contains($"{bench.Folder.Data.Relative(file)}, 1.5 МиБ", output);
        Assert.Contains(consequence, output);
        Assert.Contains("вернуть его нельзя", output);
        Assert.Contains($"ничего не удалено; чтобы удалить: {command} --yes", output);
        Assert.DoesNotContain("не будет доделано", output);
        Assert.DoesNotContain(Imitation.Bait, output);
        Assert.AreEqual(before, (bench.Result(), string.Join('\n', Files())));
    }

    [TestMethod]
    [DataRow("video", "VideoDeleted")]
    [DataRow("clip", "ClipDeleted")]
    public async Task Del3_OnlyTheNamedFileGoes(string kind, string what)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        var (command, file) = Named(kind);
        var (files, rows) = (Files(), Rows());

        var (code, output) = await bench.DoAsync($"{command} --yes");
        Assert.AreEqual(0, code);
        Assert.Contains("вернуть его нельзя", output); // what goes is said before it goes
        Assert.IsTrue(output.TrimEnd().EndsWith("удалено", StringComparison.Ordinal));
        CollectionAssert.AreEqual(files.Where(f => f != file).ToList(), Files());
        Assert.AreEqual(rows, Rows());
        Assert.AreEqual((1, 1), (Events(what), Events("VideoDeleted") + Events("ClipDeleted")));
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);

        // Again: a clear answer, and nothing changes.
        var before = bench.Result();
        foreach (var again in new[] { command, $"{command} --yes" })
        {
            (code, output) = await bench.DoAsync(again);
            Assert.AreEqual(0, code);
            Assert.Contains("уже удалено", output);
        }

        bench.Started.Clear();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual(before, bench.Result());

        string Rows() => bench.Look(d => string.Join(' ', new[] { "recordings", "candidates", "clips", "steps", "transcripts" }.Select(t => TestFolder.Count(d, t))));
    }

    public static IEnumerable<object[]> Breaks => from kind in new[] { "video", "clip" }
                                                  from point in new[] { "before mark", "before file", "after file" }
                                                  select new object[] { kind, point };

    [TestMethod]
    [DynamicData(nameof(Breaks))]
    public async Task Del4_KilledAtAnyPointThenRepeated(string kind, string point)
    {
        var (command, file) = await FinishedAsync(kind);
        var before = bench.Result();
        var marker = Path.Combine(outside, "marker");
        using (var application = Process.Start(new ProcessStartInfo(Path.ChangeExtension(typeof(JobHost).Assembly.Location, ".exe"),
            ["delete", bench.Folder.Data.Root, kind, command.Split(' ')[2], point, marker])
        { CreateNoWindow = true })!)
        {
            try
            {
                await FakeStep.Until(() => File.Exists(marker) || application.HasExited, "the deletion has not begun");
                Assert.IsFalse(application.HasExited);
            }
            finally
            {
                application.Kill(); // also when the test fails: it would wait for ever
                await application.WaitForExitAsync();
            }
        }

        await FakeStep.Until(() => LoopTests.IsFree(Path.Combine(bench.Folder.Data.Root, "clipforge.lock")), "the lock outlives the process");
        Assert.AreEqual(point != "after file", File.Exists(file));
        if (point == "before mark")
            Assert.AreEqual(before, bench.Result());
        var status = (await bench.DoAsync("status")).Output;
        Assert.AreEqual(point == "before file", status.Contains($"остался на диске; повторите {command} --yes"));
        Assert.AreEqual(point != "before mark", status.Contains(kind == "video" ? "видео удалено" : "удалён"));

        bench.Started.Clear();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code); // neither makes it again nor deletes the leftover
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual(point != "after file", File.Exists(file));

        Assert.AreEqual(0, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.IsFalse(File.Exists(file));
        Assert.AreEqual(1, Events("VideoDeleted") + Events("ClipDeleted"));
        Assert.DoesNotContain("остался на диске", (await bench.DoAsync("status")).Output);
    }

    /// <summary>The other side of <see cref="Del4_KilledAtAnyPointThenRepeated"/>, inside the process to be killed.</summary>
    internal static Task<int> RunToBeKilledAsync(string folder, string kind, string id, string point, string marker) =>
        Commands.RunAsync(["delete", kind, id, "--yes"], folder, Console.Out, CancellationToken.None, new Surroundings
        {
            OnDelete = reached =>
            {
                if (reached != point)
                    return;
                File.WriteAllText(marker, "");
                Thread.Sleep(Timeout.Infinite);
            },
        });

    [TestMethod]
    [DataRow("video", true)]
    [DataRow("clip", true)]
    [DataRow("video", false)]
    [DataRow("clip", false)]
    public async Task Del4_BusyOrReadOnlyFileIsALeftover(string kind, bool busy)
    {
        var (command, file) = await FinishedAsync(kind);
        if (!busy)
            File.SetAttributes(file, FileAttributes.ReadOnly);
        using (busy ? new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
        {
            var (code, output) = await bench.DoAsync($"{command} --yes");
            Assert.AreEqual(1, code);
            Assert.Contains($"исправьте и повторите {command} --yes", output);
            Assert.IsTrue(File.Exists(file));
            Assert.Contains($"остался на диске; повторите {command} --yes", (await bench.DoAsync("status")).Output);
        }

        File.SetAttributes(file, FileAttributes.Normal);
        var shown = await bench.DoAsync(command);
        Assert.AreEqual(1, shown.Code); // the leftover is shown first too
        Assert.DoesNotContain("отменено раньше", shown.Output); // the first command did it, not `cancel`
        Assert.IsTrue(File.Exists(file));
        Assert.AreEqual(0, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.IsFalse(File.Exists(file));
        Assert.AreEqual(1, Events("VideoDeleted") + Events("ClipDeleted"));
    }

    [TestMethod]
    [DataRow("video")]
    [DataRow("clip")]
    public async Task Del4_FileThatIsAlreadyGoneIsOnlyMarked(string kind)
    {
        var (command, file) = await FinishedAsync(kind);
        File.Delete(file);
        Assert.Contains(kind == "video" ? "видео было скачано, но файла нет" : "был готов, но файла нет", (await bench.DoAsync("status")).Output);
        var (code, output) = await bench.DoAsync($"{command} --yes");
        Assert.AreEqual(0, code);
        Assert.Contains("файла уже нет", output);
        Assert.Contains(kind == "video" ? "  видео удалено" : "балл 90, удалён", (await bench.DoAsync("status")).Output);
        Assert.AreEqual(1, Events("VideoDeleted") + Events("ClipDeleted"));
    }

    [TestMethod]
    [DataRow(StepName.Selection, 1, "отбор")]
    [DataRow(StepName.Layout, 1, "раскладка клипа")]
    [DataRow(StepName.Render, 2, "монтаж клипа")]
    public async Task Del5_NothingGoesOnWithoutTheVideo(StepName at, int start, string unfinished)
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[at] = async (_, number, _) =>
        {
            if (number == start)
                await stop.CancelAsync();
            stop.Token.ThrowIfCancellationRequested();
            return null;
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        bench.Behaviors.Clear();
        bench.Started.Clear();
        var files = Files();
        var done = bench.Row().Steps.Where(s => s.State == StepState.Done).Select(s => s.Id).ToList();

        var (command, file) = Named("video");
        var shown = (await bench.DoAsync(command)).Output;
        Assert.Contains($"не будет доделано: {unfinished}", shown);
        Assert.AreEqual(0, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(at == StepName.Render ? Bench.CheckSteps : [], bench.Started.ConvertAll(s => s.Step)); // KEEP-7: the ready clip is checked
        CollectionAssert.AreEqual(files.Where(f => f != file).ToList(), Files()); // the ready clip too
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        CollectionAssert.AreEqual(done, bench.Row().Steps.Where(s => s.State == StepState.Done && !s.Name.IsCheck()).Select(s => s.Id).ToList());
        Assert.IsTrue(bench.Row().Steps.Where(s => s.State != StepState.Done).All(s => s is { State: StepState.Cancelled, Reason: "видео удалено" }));
    }

    [TestMethod]
    public async Task Del5_ClipThatIsNotReadyIsNotMadeAnyMore()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Render] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        await bench.DoAsync("run");
        bench.Behaviors.Clear();
        bench.Started.Clear();
        var (command, _) = Named("clip");
        Assert.Contains($"не будет доделано: монтаж клипа {Clips()[0]}", (await bench.DoAsync(command)).Output);
        Assert.AreEqual(0, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(new[] { StepName.Render }.Concat(Bench.CheckSteps).ToList(), bench.Started.ConvertAll(s => s.Step));
        Assert.AreEqual(Clips()[1], Path.GetFileNameWithoutExtension(Directory.GetFiles(bench.Folder.Data.Clips).Single()));
    }

    [TestMethod]
    [DataRow("video", "")]
    [DataRow("video", "..")]
    [DataRow("video", @"..\..\1000000001")]
    [DataRow("video", "1000000001/../1000000001")]
    [DataRow("video", @"C:\1000000001")]
    [DataRow("video", "*")]
    [DataRow("video", "1000000002")]
    [DataRow("clip", "")]
    [DataRow("clip", "..")]
    [DataRow("clip", "*")]
    [DataRow("clip", @"..\clips\{0}")]
    [DataRow("clip", @"{0}\..\{0}")]
    [DataRow("clip", "{0}.mp4")]
    [DataRow("clip", "{1}")]
    [DataRow("clip", "00000000-0000-0000-0000-000000000000")]
    public async Task Del3_OnlyANumberTheBaseKnows(string kind, string id)
    {
        await FinishedAsync(kind);
        id = id.Replace("{0}", Clips()[0]).Replace("{1}", bench.Folder.Data.Clip(Guid.Parse(Clips()[0])));
        var before = bench.Result();
        using var output = new StringWriter();
        Assert.AreEqual(1, await Commands.RunAsync(["delete", kind, id, "--yes"], bench.Folder.Data.Root, output, CancellationToken.None, bench.Around));
        Assert.DoesNotContain("ошибка программы", output.ToString());
        Assert.AreEqual(before, bench.Result());
    }

    /// <summary>The paths in the base are not believed either.</summary>
    [TestMethod]
    [DataRow("video")]
    [DataRow("clip")]
    public async Task Del3_PathInTheBaseLeadsNowhere(string kind)
    {
        var (command, file) = await FinishedAsync(kind);
        var other = Path.Combine(outside, "other.mp4");
        File.WriteAllText(other, "чужое");
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute($"UPDATE {(kind == "video" ? "recordings" : "clips")} SET video_path = $path", ("$path", other)); });
        Assert.AreEqual(0, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.IsTrue(File.Exists(other));
        Assert.IsFalse(File.Exists(file));
    }

    [TestMethod]
    [DataRow("video", 0)]
    [DataRow("video", 1)]
    [DataRow("video", 2)]
    [DataRow("clip", 0)]
    [DataRow("clip", 1)]
    public async Task Del3_NothingIsDeletedThroughALink(string kind, int above)
    {
        var (command, link) = await FinishedAsync(kind);
        for (var i = 0; i < above; i++)
            link = Path.GetDirectoryName(link)!;
        var target = Path.Combine(outside, "target");
        Directory.Move(link, target); // a file too
        if (above > 0)
        {
            // A junction needs no rights, unlike a symbolic link.
            using var make = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true })!;
            await make.WaitForExitAsync();
            Assert.AreEqual(0, make.ExitCode);
        }
        else
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (IOException)
            {
                Assert.Inconclusive("Windows does not let this user make symbolic links");
            }

        var before = bench.Look(TestFolder.Events).Count;
        foreach (var ask in new[] { command, $"{command} --yes" })
        {
            var (code, output) = await bench.DoAsync(ask);
            Assert.AreEqual(1, code);
            Assert.Contains("может вести за пределы папки данных; ничего не удалено", output);
        }

        Assert.AreEqual(before, bench.Look(TestFolder.Events).Count);
        Assert.IsTrue(Path.Exists(link));
        Assert.IsTrue(above == 0 ? File.Exists(target) : Directory.EnumerateFiles(target, "*.mp4", SearchOption.AllDirectories).Any());
        if (above > 0)
            Directory.Delete(link); // the junction itself: the recursive cleaning of the test folder cannot
    }

    [TestMethod]
    [DataRow("video")]
    [DataRow("clip")]
    public async Task Del3_FolderInThePlaceOfTheFileIsRefused(string kind)
    {
        var (command, file) = await FinishedAsync(kind);
        File.Delete(file);
        Directory.CreateDirectory(file);
        var before = bench.Result();
        var (code, output) = await bench.DoAsync($"{command} --yes");
        Assert.AreEqual(1, code);
        Assert.Contains("папка; ничего не удалено", output);
        Assert.IsTrue(Directory.Exists(file));
        Assert.AreEqual(before, bench.Result());
        Assert.DoesNotContain("удал", (await bench.DoAsync("status")).Output); // no mark either
    }

    /// <summary>FILE-4: a file somebody put there, and a clip rendered after the copy that was restored.</summary>
    [TestMethod]
    [DataRow("video")]
    [DataRow("clip")]
    public async Task Del3_FileTheBaseDoesNotKnowStays(string kind)
    {
        await bench.FillAsync();
        if (kind == "clip")
        {
            bench.Behaviors[StepName.Render] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
            await bench.DoAsync("run");
            bench.Behaviors.Clear();
            string copy;
            using (var database = bench.Folder.Open())
                copy = Backup.Make(database, Backup.Daily);
            Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
            Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
            Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        }

        var (command, file) = Named(kind);
        if (kind == "video")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "чужое");
        }

        var before = bench.Result();
        foreach (var ask in new[] { command, $"{command} --yes" })
        {
            var (code, output) = await bench.DoAsync(ask);
            Assert.AreEqual(1, code);
            Assert.Contains($"{file}: база не знает этого файла", output);
            Assert.Contains("удалите его сами и повторите команду", output);
        }

        Assert.AreEqual(before, bench.Result());

        // The advice helps: the video leads to `cancel`, the clip is not rendered any more.
        File.Delete(file);
        var again = await bench.DoAsync($"{command} --yes");
        Assert.AreEqual(kind == "video" ? 1 : 0, again.Code);
        Assert.Contains(kind == "video" ? $"cancel {Bench.First}" : "отмечено удалённым", again.Output);

        // A stranger in the place of a clip that was marked without a file is not a leftover.
        if (kind == "clip")
        {
            File.WriteAllText(file, "чужое");
            Assert.DoesNotContain("остался на диске", (await bench.DoAsync("status")).Output);
            Assert.AreEqual(1, (await bench.DoAsync($"{command} --yes")).Code);
            Assert.IsTrue(File.Exists(file));
        }
    }

    /// <summary>FILE-2: broken off between the rename and the mark, the file is the step's own.</summary>
    [TestMethod]
    [DataRow("video", StepName.Video)]
    [DataRow("clip", StepName.Render)]
    public async Task Del3_FileOfABegunStepIsKnown(string kind, StepName step)
    {
        await bench.FillAsync();
        bench.Behaviors[step] = (job, _, _) =>
        {
            var made = kind == "video" ? job.Folder.Video(job.Recording) : job.Folder.Clip(job.Clip);
            Directory.CreateDirectory(Path.GetDirectoryName(made)!);
            File.WriteAllText(made, "видео");
            return Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        };
        await bench.DoAsync("run");
        Assert.IsTrue(bench.Step(step) is { Begun: true, State: StepState.Failed });
        var (command, file) = Named(kind);
        Assert.IsTrue(File.Exists(file));
        Assert.AreEqual(0, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.IsFalse(File.Exists(file));
    }

    [TestMethod]
    [DataRow("deleted")]
    [DataRow("lost")]
    public async Task Del2_ClipWithoutItsVideoIsTheLastCopy(string video)
    {
        var (command, file) = await FinishedAsync("clip");
        var shown = (await bench.DoAsync(command)).Output;
        Assert.Contains("видео записи, остальные клипы и лист монтажа остаются", shown);
        Assert.DoesNotContain("последняя копия", shown);
        if (video == "deleted")
            Assert.AreEqual(0, (await bench.DoAsync($"delete video {Bench.First} --yes")).Code);
        else
            File.Delete(bench.Folder.Data.Video(Bench.First));
        shown = (await bench.DoAsync(command)).Output;
        Assert.Contains("видео записи уже удалено или пропало, этот MP4 — последняя копия клипа; остальные клипы", shown);
        File.Delete(file);
        Assert.DoesNotContain("последняя копия", (await bench.DoAsync(command)).Output);
    }

    [TestMethod]
    [DataRow("video")]
    [DataRow("clip")]
    public async Task Del2_WhatWasCancelledBeforeIsShown(string kind)
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Render] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        await bench.DoAsync("run");
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        var (command, _) = Named(kind);
        var shown = (await bench.DoAsync(command)).Output;
        Assert.Contains($"отменено раньше, вернуть через retry будет нельзя: монтаж клипа {Clips()[0]}", shown);
        Assert.AreEqual(kind == "video", shown.Contains(Clips()[1]));
        Assert.DoesNotContain("не будет доделано", shown);
    }

    [TestMethod]
    public async Task Del2_VideoThatIsNotDownloadedIsRefused()
    {
        await bench.FillAsync();
        var before = bench.Result();
        var (code, output) = await bench.DoAsync($"delete video {Bench.First} --yes");
        Assert.AreEqual(1, code);
        Assert.Contains($"cancel {Bench.First}", output);
        Assert.AreEqual(before, bench.Result());
    }

    [TestMethod]
    [DataRow("video")]
    [DataRow("clip")]
    public async Task Del4_NoRowInTheJournalNothingDeleted(string kind)
    {
        var (command, file) = await FinishedAsync(kind);
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute("CREATE TRIGGER broken BEFORE INSERT ON journal BEGIN SELECT RAISE(ABORT, 'broken'); END"); });
        var before = bench.Result();
        Assert.AreEqual(1, (await bench.DoAsync($"{command} --yes")).Code);
        Assert.IsTrue(File.Exists(file));
        Assert.AreEqual(before, bench.Result());
        Assert.DoesNotContain("удал", (await bench.DoAsync("status")).Output);
    }
}
