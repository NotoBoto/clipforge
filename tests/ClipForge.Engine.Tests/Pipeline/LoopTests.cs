using System.Diagnostics;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Processes;

namespace ClipForge.Engine.Tests.Pipeline;

[TestClass]
public sealed class LoopTests : IDisposable
{
    private readonly Bench bench = new();

    public void Dispose() => bench.Dispose();

    [TestMethod]
    public async Task Step1_OrderOfSteps()
    {
        await bench.FillAsync();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(new[]
        {
            StepName.Video, StepName.Chat, StepName.Speech, StepName.AlertWindows, StepName.AlertTexts, StepName.Selection,
            StepName.Layout, StepName.Render, StepName.Layout, StepName.Render,
            StepName.CheckFile, StepName.CheckTranscript, StepName.CheckFrames, StepName.CheckWords,
        }, bench.Started.ConvertAll(s => s.Step));
        Assert.AreEqual(1, (await bench.DoAsync($"retry {Bench.First}")).Code, "nothing to repeat");
        Assert.HasCount(1, Backup.Copies(bench.Folder.Data));
    }

    [TestMethod]
    public void Step1_EveryStepIsInTheLoopOnce() =>
        CollectionAssert.AreEqual(Enum.GetValues<StepName>(), new Surroundings().Steps.Select(s => s.Name).ToArray());

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Step3_ThreeAttemptsThenTheNextRecording(bool throws)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        Fail(StepName.Speech, throws, job => job.Recording == Bench.First);
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(1, code);
        Assert.AreEqual(3, bench.Count(StepName.Speech));
        Assert.AreEqual(StepState.Failed, bench.Step(StepName.Speech).State);
        Assert.AreEqual(RecordingState.Finished, bench.Row(Bench.Second).State);
        Assert.Contains($"retry {Bench.First}", output);

        bench.Behaviors.Clear();
        bench.Started.Clear();
        await bench.DoAsync($"retry {Bench.First}");
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(0, bench.Count(StepName.Video), "what is done is not repeated");
        Assert.AreEqual(1, bench.Count(StepName.Speech));
    }

    [TestMethod]
    public async Task Step3_UselessAttemptsAreNotMade()
    {
        await bench.FillAsync();
        Return(StepName.Video, new StepResult.Error("нет такого качества"));
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(1, bench.Count(StepName.Video));
    }

    [TestMethod]
    [DataRow(StepName.Layout)]
    [DataRow(StepName.Render)]
    public async Task Step4_ErrorOfOneClipDoesNotHoldTheOther(StepName name)
    {
        await bench.FillAsync();
        Guid? broken = null;
        Fail(name, throws: false, job => (broken ??= job.Clip) == job.Clip);
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        var other = bench.Row().Steps.Where(s => s.Clip is not null && s.Clip != broken);
        Assert.IsTrue(other.All(s => s.State == StepState.Done));
        Assert.AreEqual(name == StepName.Layout ? 1 : 4, bench.Count(StepName.Render));
    }

    public static IEnumerable<object[]> EveryStep => Enum.GetValues<StepName>().SelectMany(name => new object[][] { [name, "work"], [name, "save"] })
        .Append([StepName.AlertWindows, "between"]) // its two ready files
        .Concat(Bench.CheckSteps.Select(name => new object[] { name, "clip" })); // CHK-5: one clip is answered about, the other is begun

    /// <summary>The real process is killed while the step works and after its files are renamed, before the mark in the base.</summary>
    [TestMethod]
    [DynamicData(nameof(EveryStep))]
    public async Task Step5_KilledAtAnyStepEndsAsWithoutIt(StepName name, string where)
    {
        await bench.FillAsync();
        var marker = Path.Combine(bench.Folder.Data.Root, "marker");
        using (var application = Process.Start(new ProcessStartInfo(
            Path.ChangeExtension(typeof(JobHost).Assembly.Location, ".exe"), ["loop", bench.Folder.Data.Root, name.ToString(), where, marker])
        { CreateNoWindow = true })!)
        {
            await FakeStep.Until(() => File.Exists(marker) || application.HasExited, "the step has not begun");
            Assert.IsFalse(application.HasExited);
            Assert.AreEqual(1, (await bench.DoAsync($"cancel {Bench.First}")).Code, "CMD-4: the folder is taken");
            application.Kill();
            await application.WaitForExitAsync();
        }

        // CMD-4: Windows lets go of the lock, but a moment after the process is reported as ended.
        await FakeStep.Until(() => IsFree(Path.Combine(bench.Folder.Data.Root, "clipforge.lock")), "the lock outlives the process");
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code, output);
        using var whole = new Bench();
        await whole.FillAsync();
        await whole.DoAsync("run");
        Assert.AreEqual(whole.Result(), bench.Result());
    }

    /// <summary>The other side of <see cref="Step5_KilledAtAnyStepEndsAsWithoutIt"/>, inside the process to be killed.</summary>
    internal static async Task<int> RunToBeKilledAsync(string folder, StepName name, string where, string marker)
    {
        using var bench = new Bench(folder);
        bench.Behaviors[name] = async (job, _, _) =>
        {
            void Hang()
            {
                File.WriteAllText(marker, "");
                Thread.Sleep(Timeout.Infinite);
            }

            if (where == "clip")
            {
                var clips = 0;
                bench.OnClip = (_, part, _) =>
                {
                    if (part.Step() == name && clips++ == 1)
                        Hang();
                    return null;
                };
                return null;
            }

            if (where == "between")
            {
                bench.OnCheck = _ =>
                {
                    Assert.IsTrue(File.Exists(job.Folder.Alerts(job.Recording)));
                    Hang();
                    return Task.CompletedTask;
                };
                return null;
            }

            var step = new Imitation(name, new Bench(folder));
            if (where == "save")
            {
                if (name == StepName.Selection)
                {
                    await step.RunAsync(job, CancellationToken.None);
                    Hang();
                }

                await step.RunAsync(job, CancellationToken.None);
                return new StepResult.Done(_ => Hang());
            }

            foreach (var file in step.Files(job).Where(f => Path.HasExtension(f.Path)))
                File.WriteAllText(ReadyFile.Part(file.Path), "поло");
            Directory.CreateDirectory(job.Folder.Temp);
            File.WriteAllText(Path.Combine(job.Folder.Temp, "кусок"), "поло");
            Hang();
            return null;
        };
        return (await bench.DoAsync("run")).Code;
    }

    [TestMethod]
    public async Task Step5_StepThatKillsTheProcessIsNotStartedForEver()
    {
        await bench.FillAsync();
        SetSteps("state = 'Running', attempts = 3, begun = 1", "name = 'Video'");
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
    }

    [TestMethod]
    public async Task Step8_NoRoomBeforeTheStep()
    {
        await bench.FillAsync();
        bench.Free = () => bench.Waited < TimeSpan.FromMinutes(3) ? 19 * Bench.GiB : 1000 * Bench.GiB;
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        Assert.Contains("ждёт места: свободно 19 ГиБ, нужно 20 ГиБ", output);
        Assert.AreEqual(TimeSpan.FromMinutes(3), bench.Waited, "asked once a minute");
        Assert.AreEqual(1, bench.Step(StepName.Video).Attempts);
    }

    [TestMethod]
    public async Task Step8_SizeOfTheRecordingAsksForMore()
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        bench.Free = () => bench.Waited < TimeSpan.FromMinutes(3) ? 60 * Bench.GiB : 70 * Bench.GiB;
        bench.Behaviors[StepName.Video] = (job, _, _) =>
        {
            job.RequireSpaceFor((job.Recording == Bench.First ? 25 : 1) * Bench.GiB);
            return Task.FromResult<StepResult?>(null);
        };
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        Assert.Contains("свободно 60 ГиБ, нужно 70 ГиБ", output);
        Assert.AreEqual(2, bench.Count(StepName.Video), "the size is not asked for every minute");
        Assert.AreEqual(1, bench.Step(StepName.Video).Attempts, "waiting is not an attempt");
        Assert.IsLessThan(bench.Started.LastIndexOf((Bench.First, StepName.Video)), bench.Started.IndexOf((Bench.Second, StepName.Render)),
            "a recording that has room does not wait for the first one");
    }

    [TestMethod]
    [DataRow("poll")]
    [DataRow("exception")]
    [DataRow("program")]
    public async Task Step8_RoomEndsInTheMiddle(string how)
    {
        await bench.FillAsync();
        RunOutOfRoom(how, times: 1);
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        Assert.Contains("место кончилось посреди шага", output);
        Assert.AreEqual(TimeSpan.FromMinutes(10), bench.Waited);
        Assert.AreEqual(1, bench.Step(StepName.Video).Attempts);
        Assert.AreEqual(0, bench.Step(StepName.Video).SpaceStops);
    }

    [TestMethod]
    public async Task Step8_ThreeStopsAreAnErrorAlsoAcrossRuns()
    {
        await bench.FillAsync();
        RunOutOfRoom("poll", times: 9);
        for (var stops = 1; stops <= 2; stops++)
        {
            using var stop = new CancellationTokenSource();
            var wanted = stops;
            var around = bench.Around with
            {
                Wait = (time, _) =>
            {
                if (bench.Count(StepName.Video) == wanted)
                    stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
                bench.Folder.Clock.Time += time;
                return Task.CompletedTask;
            }
            };
            Assert.AreEqual(4, await Commands.RunAsync(["run"], bench.Folder.Data.Root, TextWriter.Null, stop.Token, around));
            Assert.AreEqual((StepState.WaitsForSpace, (long)stops), (bench.Step(StepName.Video).State, bench.Step(StepName.Video).SpaceStops));
            Assert.IsFalse(File.Exists(ReadyFile.Part(bench.Folder.Data.Video(Bench.First))));
        }

        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(3, bench.Count(StepName.Video), "there is no fourth download");
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMinutes(20), bench.Waited);
    }

    /// <summary>What a failed attempt left must not take the room from the next one and from the other recordings.</summary>
    [TestMethod]
    [DataRow("part", 2)]
    [DataRow("tmp", 2)]
    [DataRow("part", 9)]
    [DataRow("tmp", 9)]
    public async Task Step8_OwnLeftoversDoNotTakeTheRoom(string where, int succeedsAt)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        var data = bench.Folder.Data;
        bench.Free = () => File.Exists(ReadyFile.Part(data.Video(Bench.First))) || Directory.Exists(data.Temp) && Directory.GetFiles(data.Temp).Length > 0
            ? 4 * Bench.GiB : 1000 * Bench.GiB;
        bench.Behaviors[StepName.Video] = (job, start, _) =>
        {
            if (job.Recording == Bench.Second || start >= succeedsAt)
                return Task.FromResult<StepResult?>(null);
            Directory.CreateDirectory(data.Temp);
            File.WriteAllText(where == "part" ? ReadyFile.Part(data.Video(job.Recording)) : Path.Combine(data.Temp, "кусок"), "поло");
            return Task.FromResult<StepResult?>(new StepResult.Failed("обрыв"));
        };
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(succeedsAt == 2 ? 0 : 1, code);
        Assert.AreEqual(succeedsAt == 2 ? 2 : 3, bench.Count(StepName.Video));
        Assert.AreEqual(RecordingState.Finished, bench.Row(Bench.Second).State);
        Assert.DoesNotContain("ждёт места", output);
    }

    /// <summary>Another program held the file when the attempt ended, and later let it go.</summary>
    [TestMethod]
    public async Task Step8_LeftoversThatWereHeldAreRemovedLater()
    {
        await bench.FillAsync();
        var part = ReadyFile.Part(bench.Folder.Data.Video(Bench.First));
        FileStream? held = null;
        bench.Free = () => File.Exists(part) ? 4 * Bench.GiB : 1000 * Bench.GiB;
        bench.OnWait = () => held?.Dispose();
        bench.Behaviors[StepName.Video] = (_, start, _) =>
        {
            if (start > 1)
                return Task.FromResult<StepResult?>(null);
            held = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None);
            return Task.FromResult<StepResult?>(new StepResult.Failed("обрыв"));
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
    }

    [TestMethod]
    public async Task Step10_LeftoversAreRemovedAtTheStart()
    {
        await bench.FillAsync();
        var part = ReadyFile.Part(bench.Folder.Data.Video(Bench.First));
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllText(part, "поло");
        Directory.CreateDirectory(Path.Combine(bench.Folder.Data.Temp, "куски"));
        File.WriteAllText(Path.Combine(bench.Folder.Data.Temp, "куски", "1.ts"), "поло");
        await bench.DoAsync($"cancel {Bench.First}");
        Assert.IsTrue(File.Exists(part));
        await bench.DoAsync("run");
        Assert.IsFalse(File.Exists(part));
        Assert.IsEmpty(Directory.GetFileSystemEntries(bench.Folder.Data.Temp));
    }

    [TestMethod]
    [DataRow("Selection", StepState.WaitsForCamera, 3)]
    [DataRow("Selection", StepState.WaitsForSwearWords, 3)]
    [DataRow("Video", StepState.WaitsAfterRestore, 3)]
    [DataRow("Video", StepState.Unavailable, 3)]
    [DataRow("Video", StepState.Failed, 1)]
    [DataRow("Video", StepState.Cancelled, 0)]
    public async Task Step11_RunEndsWhenOnlyTheUserCanHelp(string name, StepState state, int expected)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        bench.Behaviors[Enum.Parse<StepName>(name)] = (job, _, _) => Task.FromResult(job.Recording == Bench.Second ? null : state switch
        {
            StepState.WaitsForSwearWords => new StepResult.NoSwearWords("файла словаря нет"),
            StepState.Unavailable => new StepResult.Unavailable("запись закрыта"),
            _ => (StepResult?)null,
        });
        if (state is StepState.WaitsAfterRestore or StepState.Failed or StepState.Cancelled)
            SetSteps($"state = '{state}'", $"recording_id = '{Bench.First}'");
        if (state == StepState.WaitsForCamera) // the second recording fixes its profile before the change
        {
            SetSteps("state = 'Cancelled'", $"recording_id = '{Bench.First}'");
            await bench.DoAsync("run");
            await bench.DoAsync($"retry {Bench.First}");
            await bench.SetProfileAsync(TestFolder.Profile);
        }

        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(expected, code, output);
        Assert.AreEqual(state, bench.Step(Enum.Parse<StepName>(name)).State);
        Assert.AreEqual(RecordingState.Finished, bench.Row(Bench.Second).State);
        Assert.Contains("итог: ", output);
        Assert.Contains(Words.Of(state), (await bench.DoAsync("status")).Output);
    }

    [TestMethod]
    public async Task Ch4_AfterTheAnswerTheWorkGoesOn()
    {
        await bench.FillAsync(TestFolder.Profile);
        Assert.AreEqual(3, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(0, bench.Look(d => TestFolder.Count(d, "clips")));
        Assert.AreEqual(3, (await bench.DoAsync("run")).Code, "still not answered");
        await bench.SetProfileAsync(Bench.Profile);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(1, bench.Count(StepName.Speech));
        Assert.AreEqual(2, bench.Look(d => TestFolder.Count(d, "clips")));
    }

    [TestMethod]
    [DataRow("no_window")]
    [DataRow("no_camera")]
    public async Task Lay7_ARecordingThatWaitedBeforeTheUpdateGoesOn(string camera)
    {
        await bench.FillAsync(TestFolder.Profile);
        Assert.AreEqual(3, (await bench.DoAsync("run")).Code);
        await bench.SetProfileAsync(Bench.Profile.Replace("[[0, 0, 400, 300]]", $"\"{camera}\""));
        SetSteps("state = 'WaitsForClipLook'", "name = 'Selection'"); // as the older program left it
        Assert.Contains(Words.Of(RecordingState.InQueue), (await bench.DoAsync("status")).Output);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((1, 2L), (bench.Count(StepName.Speech), bench.Look(d => TestFolder.Count(d, "clips"))));
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
    }

    [TestMethod]
    public async Task Ch5_EveryStepGetsTheProfileOfItsTime()
    {
        await bench.FillAsync();
        var seen = new Dictionary<StepName, string>();
        foreach (var name in Enum.GetValues<StepName>())
            bench.Behaviors[name] = (job, _, _) =>
            {
                seen[name] = $"{job.Profile.Language} {job.Profile.SelectionCard}";
                if (name is StepName.Speech or StepName.Selection) // `channel set` between two starts of `run`
                    Channel.Set(job.Database, Engine.Channels.Profile.Parse(
                        Bench.Profile.Replace("Выдуманная карточка", $"после {name}").Replace("\"name\"", "\"language\": \"en\", \"name\"")));
                return Task.FromResult<StepResult?>(null);
            };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual("ru Выдуманная карточка", seen[StepName.Speech]);
        Assert.AreEqual("ru после Speech", seen[StepName.AlertWindows]);
        Assert.AreEqual("ru после Speech", seen[StepName.Layout]);
    }

    [TestMethod]
    public async Task Asr4_NoSpeechIsTheEndAndNotAnError()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.WriteAllText(ReadyFile.Part(job.Folder.Transcript(job.Recording)), "");
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(0, bench.Count(StepName.AlertWindows));
        Assert.Contains("закончена без клипов (в записи нет речи)", (await bench.DoAsync("status")).Output);
    }

    [TestMethod]
    public async Task Src5_DownloadIsRepeatedAfter1And10Minutes()
    {
        await bench.FillAsync();
        Fail(StepName.Video, throws: false, _ => true);
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((3, TimeSpan.FromMinutes(11)), (bench.Count(StepName.Video), bench.Waited));
    }

    /// <summary>Ctrl+C in the second attempt; a crash in it, which counts it; the clock moved an hour back in the pause or in a wait for the card.</summary>
    [TestMethod]
    [DataRow("stop", 2)]
    [DataRow("crash", 10)]
    [DataRow("clock", 2)]
    [DataRow("card", 0)]
    public async Task Src5_PauseIsNotLost(string how, int minutes)
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        var starts = new List<DateTimeOffset>();
        var begin = bench.Folder.Clock.Time;
        bench.Behaviors[StepName.Video] = (_, start, _) =>
        {
            starts.Add(bench.Folder.Clock.Time);
            if (start == 2 && how == "stop")
                stop.Cancel();
            return Task.FromResult<StepResult?>(how is "stop" or "clock" && start == 1 || how == "stop" && start == 2 ? new StepResult.Failed("обрыв") : null);
        };
        if (how == "clock")
            bench.OnWait = () =>
            {
                bench.OnWait = null;
                bench.Folder.Clock.Time -= TimeSpan.FromHours(1);
            };
        if (how == "crash")
            SetSteps("state = 'Running', attempts = 2, begun = 1", "name = 'Video'");

        if (how == "card")
            SetSteps("state = 'WaitsForGpu', gpu_stops = 1, finished_at = '2026-12-26T13:00:00.000Z'", "name = 'Video'");

        var code = (await bench.DoAsync("run", stop.Token)).Code;
        if (how == "stop")
        {
            Assert.AreEqual(4, code);
            code = (await bench.DoAsync("run")).Code;
        }

        Assert.AreEqual(0, code);
        Assert.AreEqual(TimeSpan.FromMinutes(minutes) - (how == "clock" ? TimeSpan.FromHours(1) : TimeSpan.Zero), starts[^1] - begin);
    }

    /// <summary>The clock goes on while the loop thinks: a wait is never negative (the bench checks it).</summary>
    [TestMethod]
    public async Task Src5_PauseThatEndsMeanwhile()
    {
        for (var tick = 1; tick <= 60; tick++)
        {
            using var other = new Bench();
            await other.FillAsync();
            other.Behaviors[StepName.Video] = (_, start, _) => Task.FromResult<StepResult?>(start < 3 ? new StepResult.Failed("обрыв") : null);
            other.Folder.Clock.Tick = TimeSpan.FromSeconds(tick);
            var (code, output) = await other.DoAsync("run");
            Assert.AreEqual(0, code, $"{tick}: {output}");
        }
    }

    [TestMethod]
    [DataRow(3, "yes")]
    [DataRow(9, "none")]
    public async Task Src6_ThirdAttemptAtTheChatIsBeforeTheSelection(int succeedsAt, string expected)
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Chat] = (_, start, _) => Task.FromResult<StepResult?>(start < succeedsAt ? new StepResult.Failed("обрыв") : null);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(expected, bench.Row().Chat);
        Assert.AreEqual(TimeSpan.FromMinutes(11), bench.Waited);
        CollectionAssert.AreEqual(new[]
        {
            StepName.Video, StepName.Chat, StepName.Chat, StepName.Speech, StepName.AlertWindows, StepName.AlertTexts, StepName.Chat, StepName.Selection,
        }, bench.Started.ConvertAll(s => s.Step)[..8]);
        Assert.AreEqual(expected == "none", (await bench.DoAsync("status")).Output.Contains("БЕЗ ЧАТА"));
    }

    /// <summary>The attempt is counted at its start: the second one was shown as put off while it was going.</summary>
    [TestMethod]
    public async Task Src6_TheSecondAttemptIsShownAsGoing()
    {
        await bench.FillAsync();
        var seen = new List<string>();
        bench.Behaviors[StepName.Chat] = (_, start, _) =>
        {
            var state = bench.Look(d => RecordingsState.Read(d));
            var page = RecordingPage.Of(new ScreenState(state), Bench.First)!;
            var chat = page.Steps.Single(s => s.Name == "Скачать чат");
            seen.Add($"{chat.Mark} {chat.Note}, {RecordingWords.Of(state, state.Items[0]).Mark}, {bench.Row().Next().Single().Name}");
            return Task.FromResult<StepResult?>(start < 3 ? new StepResult.Failed("обрыв") : null);
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(Enumerable.Repeat("Works Идёт, Works, Chat", 3).ToList(), seen);
    }

    [TestMethod]
    public async Task Src6_LostChatOfTheThirdAttemptDoesNotHoldTheRecording()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Chat] = (_, start, _) => Task.FromResult<StepResult?>(start < 3 ? new StepResult.Failed("обрыв") : null);
        bench.Behaviors[StepName.Selection] = (job, start, _) =>
        {
            if (start > 1)
                return Task.FromResult<StepResult?>(null);
            File.Delete(job.Folder.Chat(job.Recording));
            return Task.FromResult<StepResult?>(new StepResult.Failed("нарочно"));
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(("none", 3), (bench.Row().Chat, bench.Count(StepName.Chat)));
    }

    [TestMethod]
    public async Task Src6_RecordingGoneAfterTheVideoGoesOnWithoutChat()
    {
        await bench.FillAsync();
        Return(StepName.Chat, new StepResult.Unavailable("запись закрыта"));
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(("none", 1), (bench.Row().Chat, bench.Count(StepName.Chat)));
    }

    [TestMethod]
    [DataRow(5000, 45)]
    [DataRow(900, 79)]
    [DataRow(0, 0)] // no answer
    public async Task Gpu1_BusyCardHoldsOnlyItsStep(int mib, int c)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        bench.Card = () => bench.Waited > TimeSpan.FromMinutes(1) ? new(900, 45) : mib == 0 ? null : new(mib, c);
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        Assert.Contains(mib == 0 ? "ждёт видеопамяти: видеокарта не отвечает" : $"занято {mib} МиБ, нужно не больше 4000", output);
        CollectionAssert.AreEqual(new[] { (Bench.First, StepName.Video), (Bench.First, StepName.Chat), (Bench.Second, StepName.Video) },
            bench.Started[..3]); // GPU-5
        Assert.AreEqual(1, bench.Step(StepName.Speech).Attempts);
    }

    [TestMethod]
    public async Task Gpu5_WaitIsSaidOnceAndTheBaseHasTheLastNumber()
    {
        await bench.FillAsync();
        var used = 5000;
        bench.Card = () => bench.Waited < TimeSpan.FromMinutes(3) ? new(++used, 45) : new(900, 45);
        string? status = null;
        bench.OnWait = () => status = bench.Step(StepName.Speech).Reason;
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        Assert.HasCount(2, output.Split("ждёт видеопамяти"));
        Assert.IsGreaterThan(5005, used);
        Assert.Contains($"занято {used} МиБ", status!);
    }

    [TestMethod]
    [DataRow(false, 3)]
    [DataRow(true, 5)]
    public async Task Gpu4_ThreeStopsWithoutAdvanceAreAnError(bool advances, int starts)
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Selection] = (job, start, _) =>
        {
            if (advances && start == 3)
                job.Advanced();
            return Task.FromResult<StepResult?>(new StepResult.CardStopped("занято 11950 МиБ"));
        };
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(starts, bench.Count(StepName.Selection));
        Assert.AreEqual(0, bench.Step(StepName.Selection).Attempts);
    }

    /// <summary>REC-3: three stops for different reasons are one error, and the screen names the last of them.</summary>
    [TestMethod]
    [DataRow(0, "Не хватило видеопамяти")]
    [DataRow(1, "Видеокарта не отвечала")]
    [DataRow(2, "Видеокарта перегревалась")]
    public async Task Rec3_Gpu4_TheLastOfThreeStopsIsShown(int last, string title)
    {
        string[] reasons = ["занято 11950 МиБ, нужно меньше 11900; 70 °C, нужно меньше 83", "видеокарта не отвечает", "занято 9000 МиБ, нужно меньше 11900; 84 °C, нужно меньше 83"];
        await bench.FillAsync();
        bench.Behaviors[StepName.Selection] = (_, start, _) => Task.FromResult<StepResult?>(new StepResult.CardStopped(reasons[(last + start) % 3]));
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(3, bench.Count(StepName.Selection));
        var page = RecordingPage.Of(new ScreenState(bench.Look(RecordingsState.Read)), Bench.First)!;
        Assert.AreEqual(title, page.Boxes.Single().Title);
    }

    [TestMethod]
    public async Task Gpu4_RetryCountsTheStopsAnew()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Selection] = (_, start, _) => Task.FromResult<StepResult?>(start <= 5 ? new StepResult.CardStopped("занято 11950 МиБ") : null);
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(3, bench.Count(StepName.Selection));
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code); // two stops more, not the fourth and the fifth
        Assert.AreEqual(6, bench.Count(StepName.Selection));
    }

    [TestMethod]
    public async Task Log1_RunDeletesTheOldLogs()
    {
        await bench.FillAsync();
        var logs = Directory.CreateDirectory(bench.Folder.Data.Logs).FullName;
        var (old, recent) = (Path.Combine(logs, "old.log"), Path.Combine(logs, "recent.log"));
        foreach (var (file, days) in new[] { (old, 15), (recent, 13) })
        {
            File.WriteAllText(file, "");
            File.SetLastWriteTimeUtc(file, bench.Folder.Clock.Time.UtcDateTime.AddDays(-days));
        }

        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((false, true), (File.Exists(old), File.Exists(recent)));
    }

    /// <summary>The clips are saved, and only then the step is stopped or fails, for example while it closes the model.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Db4_SelectionStoppedAfterSavingMakesNoSecondClips(bool stopped)
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[StepName.Selection] = (job, _, _) =>
        {
            SelectionResult.Save(job.Database, job.StepId, [TestFolder.Clip(1)], TestFolder.Settings);
            if (stopped)
                stop.Cancel();
            throw new InvalidOperationException();
        };
        Assert.AreEqual(stopped ? 4 : 0, (await bench.DoAsync("run", stop.Token)).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((1, 1L), (bench.Count(StepName.Selection), bench.Look(d => TestFolder.Count(d, "clips"))));
    }

    [TestMethod]
    public async Task Sel14_SelectionThatSavedNothingIsAnErrorAndNotZeroClips()
    {
        await bench.FillAsync();
        Return(StepName.Selection, new StepResult.Done());
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((StepState.Failed, 1), (bench.Step(StepName.Selection).State, bench.Count(StepName.Selection)));
    }

    [TestMethod]
    public async Task Step7_RoundIsKeptByAStopAndEndedByAFailure()
    {
        await bench.FillAsync();
        var rounds = new List<long>();
        bench.Behaviors[StepName.Selection] = (job, start, _) =>
        {
            rounds.Add(job.Round);
            if (job.Round == 0)
                job.BeginRound(start);
            return Task.FromResult<StepResult?>(start switch
            {
                1 => new StepResult.CardStopped("жарко"),
                2 => new StepResult.Failed("не разобрано", NewRound: true),
                3 => new StepResult.Failed("другое"),
                4 => null,
                _ => throw new InvalidOperationException(),
            });
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(new long[] { 0, 1, 0, 3 }, rounds);
    }

    [TestMethod]
    public async Task File2_StrangersVideoIsTakenAndOtherFilesArePutAside()
    {
        await bench.FillAsync();
        var data = bench.Folder.Data;
        Directory.CreateDirectory(data.Recording(Bench.First));
        File.WriteAllText(data.Video(Bench.First), "видео");
        File.WriteAllText(data.Transcript(Bench.First), "чужое");
        Assert.Contains("transcript.jsonl", (await bench.DoAsync("status")).Output); // FILE-4
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(0, bench.Count(StepName.Video));
        var aside = Directory.GetFiles(data.Recording(Bench.First), "transcript.jsonl.unknown-*").Single();
        Assert.AreEqual("чужое", File.ReadAllText(aside));
        var status = (await bench.DoAsync("status")).Output;
        Assert.Contains("файлов, которых база не знает: 1", status);
        Assert.Contains(Path.GetFileName(aside), status);
        Assert.Contains("готов, ждёт вас", status); // UPD-3
    }

    /// <summary>The recording is gone, so there is nothing to compare the file with: it stays, and no attempt is spent.</summary>
    [TestMethod]
    public async Task File2_StrangersVideoOfAGoneRecordingStays()
    {
        await bench.FillAsync();
        var video = StrangersVideo();
        bench.OnCheck = _ => throw new RecordingGoneException("запись удалена");
        Assert.AreEqual(3, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((StepState.Unavailable, 0L, "запись удалена"),
            (bench.Step(StepName.Video).State, bench.Step(StepName.Video).Attempts, bench.Step(StepName.Video).Reason));
        CollectionAssert.AreEqual(new[] { video }, Directory.GetFiles(Path.GetDirectoryName(video)!));

        bench.OnCheck = null;
        await bench.DoAsync($"retry {Bench.First}");
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(0, bench.Count(StepName.Video));
    }

    /// <summary>There is no way for a video past the comparing, even if its check says that the recording is gone.</summary>
    [TestMethod]
    public async Task File3_DownloadedVideoIsNeverTakenWithoutComparing()
    {
        await bench.FillAsync();
        bench.OnCheck = _ => throw new RecordingGoneException("запись удалена");
        Assert.AreEqual(3, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((StepState.Unavailable, 0L), (bench.Step(StepName.Video).State, bench.Step(StepName.Video).Attempts));
        Assert.IsEmpty(Directory.GetFiles(bench.Folder.Data.Recording(Bench.First)));
    }

    /// <summary>The recording disappears during the download: the chat that has been got is not thrown away.</summary>
    [TestMethod]
    public async Task File3_DownloadedChatOfAGoneRecordingIsTaken()
    {
        await bench.FillAsync();
        GoneInTheCheckOfTheChat();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((true, "yes", 1), (File.Exists(bench.Folder.Data.Chat(Bench.First)), bench.Row().Chat, bench.Count(StepName.Chat)));
    }

    [TestMethod]
    public async Task File2_StrangersChatOfAGoneRecordingIsTaken()
    {
        await bench.FillAsync();
        var chat = bench.Folder.Data.Chat(Bench.First);
        Directory.CreateDirectory(Path.GetDirectoryName(chat)!);
        File.WriteAllText(chat, "чужой чат");
        GoneInTheCheckOfTheChat();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual("чужой чат", File.ReadAllText(chat));
        Assert.AreEqual(0, bench.Count(StepName.Chat));
        Assert.AreNotEqual("none", bench.Row().Chat);
    }

    [TestMethod]
    public async Task Cmd5_StopInTheMiddleOfACheck()
    {
        await bench.FillAsync();
        var video = StrangersVideo();
        using var stop = new CancellationTokenSource();
        bench.OnCheck = async cancel =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, cancel);
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        Assert.AreEqual((StepState.Queued, 0L), (bench.Step(StepName.Video).State, bench.Step(StepName.Video).Attempts));
        CollectionAssert.AreEqual(new[] { video }, Directory.GetFiles(Path.GetDirectoryName(video)!));
    }

    /// <summary>The step cannot even begin: without a count of its own this would go on for ever.</summary>
    [TestMethod]
    public async Task File2_BusyStrangersFileIsAFailedAttempt()
    {
        await bench.FillAsync();
        var data = bench.Folder.Data;
        Directory.CreateDirectory(data.Recording(Bench.First));
        using (new FileStream(data.Transcript(Bench.First), FileMode.Create, FileAccess.Write, FileShare.None))
            Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((StepState.Failed, 3L), (bench.Step(StepName.Speech).State, bench.Step(StepName.Speech).Attempts));
    }

    [TestMethod]
    public async Task File3_BadFileIsAFailedAttempt()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Layout] = (job, start, _) =>
        {
            if (start > 1)
                return Task.FromResult<StepResult?>(null);
            File.WriteAllText(ReadyFile.Part(job.Folder.Sheet(job.Recording, job.Clip)), "{");
            return Task.FromResult<StepResult?>(new StepResult.Done());
        };
        var (code, output) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        Assert.Contains("не читается как JSON", output);
        Assert.AreEqual(2, bench.Step(StepName.Layout).Attempts);
    }

    /// <summary>docs/ARCHITECTURE.md, section 6: a lost file is made again only for a step not yet done; DB-8: after a restore — only by `retry`.</summary>
    [TestMethod]
    public async Task Db8_AfterRestoreNothingIsDoneBeforeRetry()
    {
        await bench.FillAsync();
        Return(StepName.Layout, new StepResult.Error("нарочно"));
        await bench.DoAsync("run");
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, "daily");
        File.Delete(bench.Folder.Data.Video(Bench.First));
        Restore.Run(bench.Folder.Data, copy, bench.Folder.Clock);
        bench.Started.Clear();
        bench.Behaviors.Clear();

        Assert.AreEqual(3, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
        var status = (await bench.DoAsync("status")).Output;
        Assert.Contains("video.mp4: retry сделает или скачает его заново", status);
        Assert.Contains($"retry {Bench.First} или cancel {Bench.First}", status);
        await bench.DoAsync($"retry {Bench.First}");
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((1, 0, 2), (bench.Count(StepName.Video), bench.Count(StepName.Speech), bench.Count(StepName.Render)));
    }

    [TestMethod]
    public async Task Arch6_LostFilesOneBehindTheOtherAreMadeInOrder()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Selection] = (job, start, _) =>
        {
            if (start > 1)
                return Task.FromResult<StepResult?>(null);
            File.Delete(job.Folder.Video(job.Recording));
            File.Delete(job.Folder.Alerts(job.Recording));
            return Task.FromResult<StepResult?>(new StepResult.Failed("нарочно"));
        };
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        CollectionAssert.AreEqual(new[] { StepName.Selection, StepName.Video, StepName.AlertWindows, StepName.Selection },
            bench.Started.ConvertAll(s => s.Step)[5..9]);
    }

    [TestMethod]
    public async Task Arch6_FileThatKeepsGettingLostIsNotMadeForEver()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Speech] = (job, _, _) =>
        {
            File.Delete(job.Folder.Video(job.Recording));
            return Task.FromResult<StepResult?>(new StepResult.Failed("нет видео"));
        };
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual((3, 3), (bench.Count(StepName.Video), bench.Count(StepName.Speech)));
    }

    [TestMethod]
    public async Task Log2_NoBaitInTheLogsAndInTheOutput()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.Render] = (_, start, _) => start switch
        {
            1 => throw new InvalidOperationException(Imitation.Bait),
            _ => Task.FromResult<StepResult?>(null),
        };
        bench.Behaviors[StepName.Video] = (job, _, _) =>
        {
            job.Log!.Write("GET https://example.com/x.m3u8?token=приманка&sig=приманка"); // as a program prints it
            return Task.FromResult<StepResult?>(null);
        };
        var (code, run) = await bench.DoAsync("run");
        Assert.AreEqual(0, code);
        var logs = Directory.GetFiles(bench.Folder.Data.Logs).Select(File.ReadAllText).ToList();
        Assert.IsGreaterThan(8, logs.Count);
        Assert.Contains("InvalidOperationException", string.Concat(logs));
        Assert.DoesNotContain(Imitation.Bait, string.Concat(logs) + run + (await bench.DoAsync("status")).Output);
    }

    /// <summary>The check of the video is the first one.</summary>
    private void GoneInTheCheckOfTheChat()
    {
        var checks = 0;
        bench.OnCheck = _ => ++checks == 2 ? throw new RecordingGoneException("запись удалена") : Task.CompletedTask;
    }

    private string StrangersVideo()
    {
        var video = bench.Folder.Data.Video(Bench.First);
        Directory.CreateDirectory(Path.GetDirectoryName(video)!);
        File.WriteAllText(video, "видео");
        return video;
    }

    internal static bool IsFree(string file)
    {
        try
        {
            using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void Fail(StepName name, bool throws, Func<StepJob, bool> which) => bench.Behaviors[name] = (job, _, _) =>
        !which(job) ? Task.FromResult<StepResult?>(null)
        : throws ? throw new InvalidOperationException()
        : Task.FromResult<StepResult?>(new StepResult.Failed("нарочно"));

    private void Return(StepName name, StepResult result) => bench.Behaviors[name] = (_, _, _) => Task.FromResult<StepResult?>(result);

    /// <summary>The room ends during the download and comes back when the download is closed.</summary>
    private void RunOutOfRoom(string how, int times)
    {
        var full = false;
        bench.Free = () => full ? Bench.GiB : 1000 * Bench.GiB;
        bench.Behaviors[StepName.Video] = async (job, start, cancel) =>
        {
            if (start > times)
                return null;
            File.WriteAllText(ReadyFile.Part(job.Folder.Video(job.Recording)), "поло");
            if (how == "exception")
                throw new IOException("диск полон", unchecked((int)0x80070070));
            if (how == "program")
                return new StepResult.DiskFull();
            full = true;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancel);
            }
            finally
            {
                full = false;
            }

            return null;
        };
    }

    private void SetSteps(string set, string where)
    {
        using var database = bench.Folder.Open();
        database.Write(_ => { database.Connection.Execute($"UPDATE steps SET {set} WHERE {where}"); });
    }
}
