using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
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
    [DataRow("run now")]
    [DataRow("add channel_one")]
    [DataRow("channel get x")]
    [DataRow("delete 1000000001")]
    [DataRow("delete video")]
    [DataRow("delete video 1000000001 yes")]
    [DataRow("delete clip 1000000001 --yes --yes")]
    public async Task Cmd1_UnknownCommandIsCode2AndChangesNothing(string command)
    {
        var (code, output) = await bench.DoAsync(command);
        Assert.AreEqual(2, code);
        Assert.Contains("channel set", output);
        Assert.IsEmpty(Directory.GetFileSystemEntries(bench.Folder.Data.Root));
    }

    [TestMethod]
    [DataRow("карточка", null, true)]
    [DataRow("карточка", "", true)]
    [DataRow("карточка", "---\nзаметки", true)]
    [DataRow("карточка", "другая", false)]
    [DataRow("---\nзаметки", null, false)]
    [DataRow(null, null, false)] // a new channel
    public async Task Ch2_TheAnswerSaysThatTheSelectionCardIsRemoved(string? before, string? after, bool said)
    {
        if (before is not null)
            await bench.SetProfileAsync(With(before));
        var file = Path.Combine(bench.Folder.Data.Root, "new.json");
        File.WriteAllText(file, With(after));

        var (code, output) = await bench.DoAsync($"channel set {file}");

        Assert.AreEqual((0, "профиль записан" + (said ? "; карточка отбора убрана" : "")), (code, output.Trim()));
        Assert.AreEqual((0, "профиль не изменился"), await bench.DoAsync($"channel set {file}") is var (again, text) ? (again, text.Trim()) : default);

        static string With(string? card) => new Engine.Channels.Profile { Name = "channel_one", SelectionCard = card }.ToJson();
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
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "CameraChanged", "RecordingAdded" }, bench.Look(TestFolder.Events)); // WIN-7: once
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
        Assert.AreEqual(1, await Commands.RunAsync(["run"], data, output, CancellationToken.None, bench.Around));
        Assert.Contains("CLIPFORGE_DATA", output.ToString());
        Assert.IsFalse(Directory.Exists(data));
    }

    [TestMethod]
    public async Task Cmd7_TheFileNextToTheProgram()
    {
        var (data, program) = (bench.Folder.Data.Root, Directory.CreateTempSubdirectory("clipforge test ").FullName);
        var pointer = Path.Combine(program, DataPointer.FileName);
        try
        {
            Assert.IsNull(DataPointer.Find(null, program));
            File.WriteAllText(pointer, "no folder"); // the variable comes first, whatever it is
            Assert.AreEqual(@"C:\no-such-folder-of-clipforge", DataPointer.Find(@"C:\no-such-folder-of-clipforge", program));

            Refused("", "нет полного пути");
            Refused("data", "нет полного пути");
            Refused(@"C:\no-such-folder-of-clipforge", "Папки данных нет");
            Refused(data, "нет базы ClipForge");
            File.WriteAllText(bench.Folder.Data.Database, ""); // an empty file is no base either
            Refused(data, "нет базы ClipForge");
            File.Delete(bench.Folder.Data.Database);

            await bench.FillAsync();
            File.WriteAllText(pointer, $"{data}\r\n");
            foreach (var variable in new[] { null, "", " " })
                Assert.AreEqual(data, DataPointer.Find(variable, program));
            File.Move(bench.Folder.Data.Database, bench.Folder.Data.Database + ".restore"); // DB-8 has words of its own
            Assert.AreEqual(data, DataPointer.Find(null, program));
        }
        finally
        {
            Directory.Delete(program, recursive: true);
        }

        void Refused(string path, string words)
        {
            File.WriteAllText(pointer, path);
            Assert.Contains(words, Assert.ThrowsExactly<RefusedException>(() => DataPointer.Find(null, program)).Message);
        }
    }

    [TestMethod]
    public async Task Inst1_ACopyOfTheBaseAsItIs()
    {
        var copy = Path.Combine(bench.Folder.Data.Root, "copy.db");
        Assert.AreEqual(1, (await bench.DoAsync($"copy {copy}")).Code);
        Assert.IsFalse(File.Exists(bench.Folder.Data.Database)); // no empty base appears
        await bench.FillAsync();
        bench.Folder.KillWhile(d => d.Connection.Execute("PRAGMA user_version=2")); // of an earlier program, and the change is still in -wal
        Assert.AreEqual(0, (await bench.DoAsync($"copy {copy}")).Code);
        foreach (var (file, mark) in new[] { (copy, Database.CopyMark), (bench.Folder.Data.Database, Database.BaseMark) })
        {
            using var connection = Database.Connect(file);
            Assert.AreEqual((2L, mark), (Database.Version(connection), (int)connection.Scalar<long>("PRAGMA application_id")));
        }

        var before = File.ReadAllBytes(copy);
        Assert.AreEqual(1, (await bench.DoAsync($"copy {copy}")).Code); // never over another file
        Assert.AreEqual(1, (await bench.DoAsync("copy copy.db")).Code);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(copy));
    }

    /// <summary>The folder went together with the file: nothing to say. A file that is held is still named.</summary>
    [TestMethod]
    public void Log1_CleaningWhatIsGoneIsSilent()
    {
        var logs = bench.Folder.Data.Logs;
        using var log = TechLog.Daily(logs, bench.Folder.Clock);
        Engine.Pipeline.Work.Worker.Delete(Path.Combine(bench.Folder.Data.Frames, "no", "1.json"), log);
        Assert.IsFalse(Directory.Exists(logs) && Directory.GetFiles(logs).Any(f => new FileInfo(f).Length > 0));
        var held = Path.Combine(bench.Folder.Data.Root, "held");
        using (File.Create(held))
            Engine.Pipeline.Work.Worker.Delete(held, log);
        Assert.Contains("cleaning", SessionTests.ReadShared(Directory.GetFiles(logs).Single()));
    }

    [TestMethod]
    public async Task Cmd4_NextToRunOnlyStatusWorks()
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        var going = new TaskCompletionSource();
        bench.Behaviors[StepName.Chat] = async (_, _, cancel) =>
        {
            going.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        var run = bench.DoAsync("run", stop.Token);
        await going.Task;
        var copy = Backup.Copies(bench.Folder.Data).Single(); // a whole one: only the lock can refuse
        var before = bench.Result();
        foreach (var command in new[] { "add channel_one 1000000002", "retry 1000000001", "cancel 1000000001", "run", "delete video 1000000001 --yes",
            $"delete clip {Guid.Empty} --yes", $"restore {copy}", $"copy {copy}2",
            $"channel set {Path.Combine(bench.Folder.Data.Root, "profile.json")}" })
        {
            var (code, output) = await bench.DoAsync(command);
            Assert.AreEqual(1, code, command);
            Assert.Contains("уже запущено; остановите run (Ctrl+C) и повторите", output);
        }

        var status = await bench.DoAsync("status");
        Assert.AreEqual(0, status.Code);
        Assert.Contains("чат: идёт", status.Output);
        Assert.AreEqual(before, bench.Result());
        await stop.CancelAsync();
        Assert.AreEqual(4, (await run).Code);
    }

    [TestMethod]
    public async Task Cmd4_NextToAnotherCommandOnlyStatusWorks()
    {
        await bench.FillAsync();
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        var before = bench.Result();
        using (new FileStream(Path.Combine(bench.Folder.Data.Root, "clipforge.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            foreach (var command in new[] { "add channel_one 1000000002", "retry 1000000001", "cancel 1000000001", "delete video 1000000001 --yes",
                $"delete clip {Guid.Empty} --yes", $"restore {copy}", $"copy {copy}2",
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
    public async Task Cmd5_StopIsNotAnAttemptAndTheWorkGoesOn()
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[StepName.Speech] = async (job, start, cancel) =>
        {
            if (start > 1)
                return null;
            File.WriteAllText(ReadyFile.Part(job.Folder.Transcript(job.Recording)), "поло");
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancel);
            return null;
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        Assert.AreEqual((StepState.Queued, 0L), (bench.Step(StepName.Speech).State, bench.Step(StepName.Speech).Attempts));
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(1, bench.Count(StepName.Video));
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
    }

    [TestMethod]
    [DataRow(StepState.Queued)]
    [DataRow(StepState.Running)]
    [DataRow(StepState.WaitsForGpu)]
    [DataRow(StepState.WaitsForSpace)]
    [DataRow(StepState.WaitsForCamera)]
    [DataRow(StepState.WaitsForSwearWords)]
    [DataRow(StepState.WaitsAfterRestore)]
    [DataRow(StepState.Failed)]
    [DataRow(StepState.Unavailable)]
    public async Task Cmd6_CancelledInAnyStateAndBackByRetry(StepState state)
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Render] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        await bench.DoAsync("run");
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute("UPDATE steps SET state = $s WHERE name = 'Render'", ("$s", state.ToString())); });
        var files = Files();
        bench.Started.Clear();
        bench.Behaviors.Clear();

        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        Assert.IsEmpty(bench.Started);
        CollectionAssert.AreEqual(files, Files());
        Assert.AreEqual(1, (await bench.DoAsync($"cancel {Bench.First}")).Code);

        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
        CollectionAssert.AreEqual(new[] { StepName.Render, StepName.Render }.Concat(Bench.CheckSteps).ToList(), bench.Started.ConvertAll(s => s.Step));
        CollectionAssert.IsSubsetOf(new[] { "RecordingCancelled", "RecordingRequeued" }, bench.Look(TestFolder.Events));

        List<string> Files() => [.. Directory.EnumerateFiles(bench.Folder.Data.Recordings, "*", SearchOption.AllDirectories)];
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
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "CameraChanged", "RecordingAdded", "RecordingCancelled", "RecordingRequeued" }, bench.Look(TestFolder.Events));
    }

    /// <summary>The selection needs the windows of donations, and these, once they have to be made again, need the video.</summary>
    [TestMethod]
    public async Task Cmd2_RetryFindsLostFilesOneBehindTheOther()
    {
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(_ => { database.Connection.Execute("UPDATE steps SET state = iif(name = 'Selection', 'Failed', 'Done')"); });
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        CollectionAssert.AreEqual(new[] { StepName.Video, StepName.Chat, StepName.Speech, StepName.AlertWindows, StepName.AlertTexts, StepName.Selection },
            bench.Row().Steps.Where(s => s.State == StepState.Queued).Select(s => s.Name).ToArray());
    }

    [TestMethod]
    public async Task Del5_CancelledClipIsNotACancelledRecording()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Layout] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
        await bench.DoAsync("run");
        bench.Behaviors.Clear();
        bench.Started.Clear();

        var clip = bench.Look(d => d.Connection.Query("SELECT id FROM clips ORDER BY rowid", r => r.GetString(0)))[0];
        Assert.AreEqual(0, (await bench.DoAsync($"delete clip {clip} --yes")).Code);
        Assert.AreEqual(RecordingState.Failed, bench.Row().State); // the other clip still has its error
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State); // now the user has cancelled the recording itself
        Assert.AreEqual(2, bench.Row().Steps.Count(s => s.Reason == "клип удалён"));

        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(new[] { StepName.Layout, StepName.Render }.Concat(Bench.CheckSteps).ToList(), bench.Started.ConvertAll(s => s.Step)); // one clip, not two
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
        Assert.Contains($"запись {Bench.First}: закончена", (await bench.DoAsync("status")).Output);
        Assert.AreEqual(1, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(1, (await bench.DoAsync($"cancel {Bench.First}")).Code);
    }

    [TestMethod]
    [DataRow("add channel_one 1000000001", true)]
    [DataRow("retry 1000000001", true)]
    [DataRow("add channel_one 1000000001", false)]
    [DataRow("retry 1000000001", false)]
    public async Task Del5_DeletedVideoIsNotDownloadedAgain(string command, bool finished)
    {
        await bench.FillAsync();
        if (finished)
            await bench.DoAsync("run");
        else
        {
            bench.Behaviors[StepName.Speech] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("нарочно"));
            await bench.DoAsync("run");
            bench.Behaviors.Clear();
        }

        Assert.AreEqual(0, (await bench.DoAsync($"delete video {Bench.First} --yes")).Code);
        bench.Started.Clear();
        var before = bench.Result();
        var (code, output) = await bench.DoAsync(command);
        Assert.AreEqual(1, code);
        Assert.Contains("видео этой записи удалено и заново не скачивается", output);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual(before, bench.Result());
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
