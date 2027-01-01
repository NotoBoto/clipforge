using ClipForge.Engine.Checks;
using ClipForge.Engine.Data;
using ClipForge.Engine.Montage;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>CHK-1…CHK-6, KEEP-7: the check as steps of the recording. The parts are imitations; a process killed at every step is in <see cref="LoopTests.Step5_KilledAtAnyStepEndsAsWithoutIt"/>.</summary>
[TestClass]
public sealed class CheckStepsTests : IDisposable
{
    private static readonly CheckPart[] Parts = [CheckPart.File, CheckPart.Subtitles, CheckPart.Frames, CheckPart.Donations, CheckPart.Speech];

    private readonly Bench bench = new();

    public static IEnumerable<object[]> EveryPart => Parts.Select(p => new object[] { p });

    public void Dispose() => bench.Dispose();

    private List<Guid> Ids(string recording = Bench.First) =>
        bench.Look(d => d.Connection.Query("SELECT id FROM clips WHERE recording_id = $r ORDER BY rowid", r => r.GetGuid(0), ("$r", recording)));

    private StoredClip Clip(Guid id) => bench.Look(d => ClipStates.Find(d.Connection, id));
    private string States(string recording = Bench.First) => string.Join(' ', Ids(recording).Select(c => Clip(c).State));
    private string Errors() => string.Join(", ", bench.Row().CheckErrors.Select(e => $"{e.Name} {Ids().IndexOf(e.Clip!.Value) + 1} {e.Reason} {e.Attempts}"));

    private void Change(Action<Database> change)
    {
        using var database = bench.Folder.Open();
        change(database);
    }

    private async Task<string> RunAsync(int code = 0)
    {
        var (got, output) = await bench.DoAsync("run");
        Assert.AreEqual(code, got, output);
        return output;
    }

    private void Forget()
    {
        bench.Started.Clear();
        bench.Launched.Clear();
        bench.Asked.Clear();
    }

    [TestMethod]
    public async Task Chk1_EveryPartIsLaunchedOnceForAllClips()
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        Guid? broken = null;
        bench.Behaviors[StepName.Render] = (job, start, _) => Task.FromResult<StepResult?>(
            job.Recording == Bench.Second && (broken ??= job.Clip) == job.Clip ? new StepResult.Error("нарочно")
            : job.Recording == Bench.First && start == 2 ? new StepResult.Failed("нарочно") : null); // the pause before its second attempt is not for the check
        await RunAsync(1);
        CollectionAssert.AreEqual(Parts.Select(p => (Bench.First, p)).Concat(Parts.Select(p => (Bench.Second, p))).ToList(), bench.Launched);
        CollectionAssert.AreEqual(Parts.SelectMany(p => Ids().Concat(Ids(Bench.Second).Skip(1)).Select(c => (p, c))).Order().ToList(), bench.Asked.Order().ToList());
        Assert.AreEqual("Waiting Waiting", States());
        Assert.AreEqual("Making Waiting", States(Bench.Second)); // STEP-4
    }

    [TestMethod]
    public async Task Chk2_AllPartsGoOnAfterARefusal_AndChk3_ButNotWithoutTheFile()
    {
        await bench.FillAsync();
        bench.Finds = (part, clip) => part switch
        {
            CheckPart.File => [new(part, clip == Ids()[0] ? FindingCategory.NoSound : FindingCategory.FileMissing, FindingKind.Refusal, 1, 9)],
            CheckPart.Speech => [new(part, FindingCategory.Threat, FindingKind.Refusal, 2, Phrase: "…")],
            _ => [],
        };
        await RunAsync();
        Assert.AreEqual("Refused Refused", States());
        CollectionAssert.AreEqual(new[] { FindingCategory.Threat, FindingCategory.NoSound }, Clip(Ids()[0]).Verdict!.Reasons.Select(r => r.Category).ToList());
        CollectionAssert.AreEqual(new[] { CheckPart.File }, bench.Asked.Where(a => a.Clip == Ids()[1]).Select(a => a.Part).ToList());
        Assert.AreEqual(1L, bench.Look(d => TestFolder.Count(d, "journal WHERE event = 'ClipChecked' AND details LIKE '%FileMissing%'"))); // CLIP-5
    }

    [TestMethod]
    [DataRow(StepName.CheckFile, false)]
    [DataRow(StepName.CheckTranscript, true)]
    [DataRow(StepName.CheckFrames, true)]
    [DataRow(StepName.CheckWords, true)]
    public async Task Chk4_AStepOfTheModelsWaitsForTheCard(StepName name, bool waits)
    {
        await bench.FillAsync();
        bool isBusy = false, waited = false;
        bench.Card = () => new(isBusy ? 9000 : 900, 45);
        bench.OnWait = () => (waited, isBusy) = (bench.Step(name).State == StepState.WaitsForGpu, false);
        bench.Behaviors[name == StepName.CheckFile ? StepName.Render : name - 1] = (_, _, _) =>
        {
            isBusy = true;
            return Task.FromResult<StepResult?>(null);
        };
        await RunAsync();
        Assert.AreEqual(waits, waited);
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>The room is for the render, and the clips that are ready are checked meanwhile.</summary>
    [TestMethod]
    [DataRow(3, true)]
    [DataRow(1, false)]
    public async Task Chk4_TwoGigabytesAreEnoughForACheck(int free, bool isChecked)
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[StepName.Render] = (_, _, _) =>
        {
            bench.Free = () => free * Bench.GiB;
            return Task.FromResult<StepResult?>(null);
        };
        var waits = 0;
        bench.OnWait = () =>
        {
            if (++waits == 20)
                stop.Cancel();
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        Assert.AreEqual(isChecked ? "Waiting Making" : "Checking Making", States());
        Assert.AreEqual(isChecked ? StepState.Done : StepState.WaitsForSpace, bench.Step(StepName.CheckFile).State);

        bench.Free = () => 1000 * Bench.GiB;
        bench.Behaviors.Clear();
        bench.OnWait = null;
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
    }

    public static IEnumerable<object[]> OnTheWay => Parts.SelectMany(p => new[] { "return", "undo", "file" }.Select(w => new object[] { p, w }));

    /// <summary>The clip comes back to Checking while the step is going, after the step has taken its list.</summary>
    [TestMethod]
    [DynamicData(nameof(OnTheWay))]
    public async Task Chk5_AClipThatCameBackMeanwhileGetsItsResult(CheckPart at, string how)
    {
        await bench.FillAsync();
        var isDone = false;
        bench.OnClip = (_, part, clip) =>
        {
            if (part == at && clip.Id == Ids()[1] && !isDone)
            {
                isDone = true;
                Change(d =>
                {
                    var first = Ids()[0]; // the part has answered about it
                    if (how == "file")
                    {
                        File.WriteAllText(bench.Folder.Data.Clip(first), "другой");
                        Assert.IsFalse(ClipStates.CompareFile(d, first));
                        return;
                    }

                    ClipStates.Decline(d, ClipStates.Find(d.Connection, first));
                    if (how == "undo")
                        ClipStates.Undo(d, first, CheckStep.Versions(bench.Around.Steps, d.Folder));
                    else
                        ClipStates.Return(d, first);
                });
            }

            return null;
        };
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
        Assert.AreEqual(ClipStates.Sha256(bench.Folder.Data.Clip(Ids()[0])), Clip(Ids()[0]).Sha256);
        // "Undo" keeps the answers; otherwise what was answered is asked again, and once.
        foreach (var part in Parts)
            Assert.AreEqual(how != "undo" && Array.IndexOf(Parts, part) <= Array.IndexOf(Parts, at) ? 2 : 1, bench.Asked.Count(a => a == (part, Ids()[0])), $"{part}");
    }

    /// <summary>Declined between the last answer and the end of the step: "undo" finds all the answers, or has the rest asked.</summary>
    [TestMethod]
    [DataRow(CheckPart.Speech, "Waiting")]
    [DataRow(CheckPart.Frames, "Checking")]
    public async Task Chk5_UndoAfterTheStepHasEnded(CheckPart at, string state)
    {
        await bench.FillAsync();
        bench.OnClip = (_, part, clip) =>
        {
            if (part == at && clip.Id == Ids()[1])
                Change(d => ClipStates.Decline(d, ClipStates.Find(d.Connection, Ids()[0])));
            return null;
        };
        await RunAsync();
        Assert.AreEqual("Declined Waiting", States());
        bench.OnClip = null;
        Forget();
        await RunAsync();
        Assert.IsEmpty(bench.Launched); // CLIP-2: a declined clip asks for nothing

        Change(d => ClipStates.Undo(d, Ids()[0], CheckStep.Versions(bench.Around.Steps, d.Folder)));
        Assert.AreEqual(state, $"{Clip(Ids()[0]).State}");
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
        Assert.HasCount(at == CheckPart.Speech ? 0 : 2, bench.Asked);
    }

    /// <summary>The attempts of the step were nearly spent by the other clip.</summary>
    [TestMethod]
    public async Task Chk5_AClipThatCameBackGivesNewAttempts()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.CheckFrames] = (_, start, _) =>
        {
            if (start == 3)
                Change(d =>
                {
                    ClipStates.Decline(d, ClipStates.Find(d.Connection, Ids()[0]));
                    ClipStates.Return(d, Ids()[0]);
                });
            return Task.FromResult<StepResult?>(start <= 5 ? new StepResult.Failed("программа закончилась с кодом 1") : null);
        };
        await RunAsync();
        Assert.AreEqual(6, bench.Count(StepName.CheckFrames));
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>The same between the reading of the queue and the start: the look at the card is there.</summary>
    [TestMethod]
    public async Task Chk5_AClipThatCameBackBeforeTheStart()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.CheckFrames] = (_, start, _) => Task.FromResult<StepResult?>(start <= 4 ? new StepResult.Failed("программа закончилась с кодом 1") : null);
        var isBack = false;
        bench.Card = () =>
        {
            if (!isBack && bench.Row().Steps.Any(s => s is { Name: StepName.CheckFrames, State: StepState.Queued, Attempts: 2 }))
            {
                isBack = true;
                Change(d =>
                {
                    ClipStates.Decline(d, ClipStates.Find(d.Connection, Ids()[0]));
                    ClipStates.Return(d, Ids()[0]);
                });
            }

            return new(900, 45);
        };
        await RunAsync();
        Assert.AreEqual(5, bench.Count(StepName.CheckFrames));
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>GPU-4: the guard has closed the program of a part.</summary>
    [TestMethod]
    public async Task Gpu4_AStopOfTheCardIsNotAnAttempt()
    {
        await bench.FillAsync();
        var stops = 0;
        bench.Finds = (part, _) => part == CheckPart.Frames && stops++ < 2
            ? throw new ProgramFailedException("python", new(ProgramEnd.CardStopped, null, "видеокарта не отвечает")) : [];
        await RunAsync();
        Assert.AreEqual(1L, bench.Step(StepName.CheckFrames).Attempts);
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>CHK-6: our own process died on the first clip in the first part of the last step: the other part is asked before it goes there again.</summary>
    [TestMethod]
    public async Task Chk6_ThePartTheProcessDiedInGoesLast()
    {
        await bench.FillAsync();
        await RunAsync();
        Change(d =>
        {
            d.Connection.Execute("UPDATE clips SET state = 'Checking', safety = 'not_checked'");
            d.Connection.Execute("DELETE FROM checks WHERE part IN ('Donations', 'Speech')");
            d.Write(t => ClipChecks.Begin(t, Ids()[0], CheckPart.Donations, Clip(Ids()[0]).Sha256, "v1"));
            d.Connection.Execute("UPDATE steps SET state = 'Running', attempts = 1 WHERE name = 'CheckWords'");
        });
        Forget();
        await RunAsync();
        CollectionAssert.AreEqual(new[] { (CheckPart.Speech, Ids()[0]), (CheckPart.Speech, Ids()[1]), (CheckPart.Donations, Ids()[1]), (CheckPart.Donations, Ids()[0]) }, bench.Asked);
    }

    /// <summary>CHK-6, CMD-6: «Повторить» of a failed check leaves the cancelled montage of the other clip cancelled.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Chk6_ARepeatDoesNotBringTheCancelledBack(bool onlyStopped)
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[StepName.Render] = async (_, start, _) =>
        {
            if (start == 2)
                await stop.CancelAsync();
            stop.Token.ThrowIfCancellationRequested();
            return null;
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        bench.Behaviors.Clear();
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        bench.Finds = (_, _) => throw new InvalidOperationException();
        await RunAsync(1);
        bench.Finds = null;
        Change(d => Queue.Retry(d, bench.Around.Steps, Bench.First, onlyStopped));
        await RunAsync();
        Assert.AreEqual("Waiting Making", States());
        Assert.AreEqual(RecordingState.Cancelled, bench.Row().State);
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code); // now it is the cancelled one that is meant
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>The same when our own process is killed on the last attempt.</summary>
    [TestMethod]
    [DataRow(true, "Waiting Waiting")]
    [DataRow(false, "Checking Checking")]
    public async Task Chk5_KilledOnTheLastAttempt(bool cameBack, string states)
    {
        await bench.FillAsync();
        await RunAsync();
        Change(d =>
        {
            foreach (var clip in Ids())
                ClipStates.Decline(d, ClipStates.Find(d.Connection, clip));
            ClipStates.Return(d, Ids()[1]);
            if (!cameBack)
                ClipStates.Return(d, Ids()[0]);
            d.Connection.Execute("UPDATE steps SET state = 'Running', attempts = 3 WHERE name = 'CheckFrames'");
            if (cameBack)
                ClipStates.Return(d, Ids()[0]);
        });
        await RunAsync(cameBack ? 0 : 1);
        Assert.AreEqual(states, States());
        Assert.AreEqual(cameBack ? "" : "CheckFrames 1 прерван, попытки кончились 3, CheckFrames 2 прерван, попытки кончились 3", Errors());
    }

    /// <summary>A dictionary or a model is changed between the answer and the result.</summary>
    [TestMethod]
    public async Task Chk5_AnAnswerOfAnotherVersionIsAskedAgain()
    {
        await bench.FillAsync();
        bench.OnClip = (_, part, _) =>
        {
            if (part == CheckPart.Speech)
                bench.CheckVersions[CheckPart.File] = "v2";
            return null;
        };
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
        CollectionAssert.AreEqual(Parts.Append(CheckPart.File).ToList(), bench.Launched.ConvertAll(l => l.Part));
        Assert.AreEqual(2L, bench.Look(d => TestFolder.Count(d, "checks WHERE part = 'File' AND version = 'v2'")));
    }

    [TestMethod]
    [DynamicData(nameof(EveryPart))]
    public async Task Chk6_OneClipThatKillsTheProcessDoesNotHoldTheOther(CheckPart at)
    {
        await bench.FillAsync();
        var order = new List<int>();
        bench.OnClip = (_, part, clip) =>
        {
            if (part != at)
                return null;
            order.Add(Ids().IndexOf(clip.Id) + 1);
            return clip.Id == Ids()[0] ? new StepResult.Failed("программа закончилась с кодом 1") : null;
        };
        await RunAsync(1);
        Assert.AreEqual("Checking Waiting", States());
        CollectionAssert.AreEqual(new[] { 1, 2, 1, 1 }, order); // the second time it is the last
        Assert.AreEqual($"{at.Step()} 1 программа закончилась с кодом 1 3", Errors());
        Assert.AreEqual(RecordingState.Failed, bench.Row().State);
        Assert.ThrowsExactly<RefusedException>(() => Change(d => ClipStates.Accept(d, ClipStates.Find(d.Connection, Ids()[0])))); // rule 6

        Forget();
        await RunAsync(1);
        Assert.IsEmpty(bench.Launched); // not for ever

        bench.OnClip = null;
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        await RunAsync();
        CollectionAssert.AreEqual(new[] { (at, Ids()[0]) }, bench.Asked); // only it
        Assert.AreEqual("Waiting Waiting", States());
        Assert.AreEqual(1, (await bench.DoAsync($"retry {Bench.First}")).Code);
    }

    /// <summary>A failure that is only of this clip takes no attempts; and the phrase of the stream is in the base only (LOG-2, CLIP-5).</summary>
    [TestMethod]
    [DynamicData(nameof(EveryPart))]
    public async Task Chk6_AFailureWithOneClip_AndLog2_NoPhraseInTheLogs(CheckPart at)
    {
        await bench.FillAsync();
        bench.Finds = (part, clip) => part == at && clip == Ids()[0] ? throw new InvalidOperationException(Imitation.Bait)
            : part == CheckPart.Speech ? [new(part, FindingCategory.Threat, FindingKind.Refusal, 12, Phrase: Imitation.Bait)] : [];
        var said = await RunAsync(1) + (await bench.DoAsync("status")).Output;
        Assert.AreEqual("Checking Refused", States());
        Assert.AreEqual(1, bench.Launched.Count(l => l.Part == at));
        Assert.AreEqual($"{at.Step()} 1 ошибка программы: InvalidOperationException 1", Errors());
        Assert.Contains("готов, проверка не закончилась: ошибка программы: InvalidOperationException", said);
        Assert.Contains("готов, не прошёл проверку: Опасная фраза в речи, 0:12. Похоже на угрозу", said);
        Assert.DoesNotContain(Imitation.Bait, said + string.Concat(Directory.EnumerateFiles(bench.Folder.Data.Logs).Select(File.ReadAllText)));
        Assert.AreEqual(1L, bench.Look(d => TestFolder.Count(d, $"journal WHERE event = 'ClipChecked' AND details LIKE '%{Imitation.Bait}%'")));
    }

    /// <summary>The step itself has not begun or was stopped: every clip without an answer says why, the other steps go on, and the next recording does not wait.</summary>
    [TestMethod]
    [DataRow("settings", 1)]
    [DataRow("card", 3)]
    public async Task Chk6_AFailureOfTheStepIsSeenAtEveryClip(string how, int starts)
    {
        await bench.FillAsync(recordings: [Bench.First, Bench.Second]);
        bench.Behaviors[StepName.CheckFrames] = (job, _, _) => job.Recording == Bench.Second ? Task.FromResult<StepResult?>(null)
            : how == "settings" ? throw new SettingsException("путь whisper из settings.json не найден") : Task.FromResult<StepResult?>(new StepResult.CardStopped("видеокарта не отвечает"));
        await RunAsync(1);
        Assert.AreEqual(starts, bench.Count(StepName.CheckFrames));
        Assert.AreEqual("Checking Checking", States());
        Assert.AreEqual("Waiting Waiting", States(Bench.Second));
        Assert.AreEqual(1, bench.Count(StepName.CheckWords));
        Assert.HasCount(2, bench.Row().CheckErrors);
        var box = bench.Look(d => RecordingWords.Of(RecordingsState.Read(d), RecordingsState.Read(d).Items[0])).Boxes.Single();
        Assert.AreEqual(how == "settings" ? "В settings.json неверный путь" : "Видеокарта не отвечала", box.Title);

        bench.Behaviors.Clear();
        await bench.DoAsync($"retry {Bench.First}");
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>STEP-2: the wait for the dictionary. Unlike before the selection, the profile the clips were made with stays.</summary>
    [TestMethod]
    public async Task Step2_TheCheckWaitsForTheDictionary()
    {
        await bench.FillAsync();
        bench.Behaviors[StepName.CheckWords] = (_, start, _) => Task.FromResult<StepResult?>(start == 1 ? new StepResult.NoSwearWords("файла нет") : null);
        await RunAsync(3);
        Assert.AreEqual((StepState.WaitsForSwearWords, RecordingState.WaitsForUser), (bench.Step(StepName.CheckWords).State, bench.Row().State));
        Assert.AreEqual(0L, bench.Look(d => TestFolder.Count(d, "recordings WHERE profile_selection IS NULL")));
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>CLIP-3, UPD-1: a clip from before the update gets its hash; a file somebody holds is a failure of this clip.</summary>
    [TestMethod]
    public async Task Clip3_TheFileIsComparedAtTheBeginning()
    {
        await bench.FillAsync();
        await RunAsync();
        Change(d =>
        {
            d.Connection.Execute("UPDATE clips SET state = 'Unchecked', safety = 'not_checked', sha256 = NULL");
            d.Connection.Execute("DELETE FROM checks");
            ClipStates.AskCheck(d, Bench.First);
        });
        Forget();
        using (new FileStream(bench.Folder.Data.Clip(Ids()[0]), FileMode.Open, FileAccess.Read, FileShare.None))
            await RunAsync(1);
        Assert.AreEqual("Checking Waiting", States());
        Assert.StartsWith("CheckFile 1 файл клипа занят другой программой", Errors());
        Assert.IsNotNull(Clip(Ids()[1]).Sha256);
        await bench.DoAsync($"retry {Bench.First}");
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
        Assert.AreEqual(ClipStates.Sha256(bench.Folder.Data.Clip(Ids()[0])), Clip(Ids()[0]).Sha256);
    }

    /// <summary>CLIP-3: the steps are done with a failure at the clip, and its file is another one now.</summary>
    [TestMethod]
    public async Task Clip3_AnotherFileOfAClipWithAFailureIsCheckedAnew()
    {
        await bench.FillAsync();
        bench.Finds = (_, clip) => clip == Ids()[0] ? throw new InvalidOperationException() : [];
        await RunAsync(1);
        bench.Finds = null;
        File.WriteAllText(bench.Folder.Data.Clip(Ids()[0]), "другой");
        Change(d => ClipStates.CompareFile(d, Ids()[0]));
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
    }

    /// <summary>DB-8: an unfinished recording waits with its checks; cancelled, it has its ready clip checked.</summary>
    [TestMethod]
    public async Task Db8_ChecksOfAnUnfinishedRecordingAfterAReturnToACopy()
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[StepName.Render] = async (_, start, _) =>
        {
            if (start == 2)
                await stop.CancelAsync();
            stop.Token.ThrowIfCancellationRequested();
            return null;
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        bench.Behaviors.Clear();
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        await RunAsync(3);
        Assert.AreEqual("Checking Making", States());
        Assert.AreEqual(0, (await bench.DoAsync($"cancel {Bench.First}")).Code);
        await RunAsync();
        Assert.AreEqual("Waiting Making", States());
    }

    /// <summary>KEEP-7: without the video the check begins, goes on after a crash and after a failure, and after a return to a copy.</summary>
    [TestMethod]
    [DataRow("return")]
    [DataRow("killed")]
    [DataRow("retry")]
    [DataRow("restore")]
    public async Task Keep7_TheCheckGoesOnWithoutTheVideo(string how)
    {
        await bench.FillAsync();
        bench.Finds = (part, _) => how == "retry" && part == CheckPart.Frames ? throw new InvalidOperationException() : [];
        await RunAsync(how == "retry" ? 1 : 0);
        bench.Finds = null;
        Assert.AreEqual(0, (await bench.DoAsync($"delete video {Bench.First} --yes")).Code);
        if (how is "return" or "killed")
            Change(d =>
            {
                ClipStates.Decline(d, ClipStates.Find(d.Connection, Ids()[0]));
                ClipStates.Return(d, Ids()[0]);
                if (how == "killed")
                    d.Connection.Execute("UPDATE steps SET state = 'Running', attempts = 1 WHERE name = 'CheckFile'");
            });
        else if (how == "retry")
            Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        else
        {
            string copy;
            using (var database = bench.Folder.Open())
                copy = Backup.Make(database, Backup.Daily);
            Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        }

        Assert.AreEqual(1, (await bench.DoAsync($"cancel {Bench.First}")).Code); // only the checks are left
        await bench.DoAsync($"add channel_one {Bench.Second}");
        Forget();
        await RunAsync();
        Assert.AreEqual("Waiting Waiting", States());
        Assert.AreEqual("Waiting Waiting", States(Bench.Second));
        Assert.AreEqual(0, bench.Count(StepName.Video));
        Assert.AreEqual(1, (await bench.DoAsync($"retry {Bench.First}")).Code);
    }

    /// <summary>KEEP-7, DEL-5, CMD-6: on the render of the second clip and on every step of the check.</summary>
    [TestMethod]
    [DataRow(StepName.Render, "cancel")]
    [DataRow(StepName.Render, "delete")]
    [DataRow(StepName.CheckFile, "delete")]
    [DataRow(StepName.CheckTranscript, "delete")]
    [DataRow(StepName.CheckFrames, "delete")]
    [DataRow(StepName.CheckWords, "delete")]
    public async Task Keep7_ACancelAndADeletionOfTheVideoLeaveTheChecks(StepName at, string how)
    {
        await bench.FillAsync();
        using var stop = new CancellationTokenSource();
        bench.Behaviors[at] = async (_, start, _) =>
        {
            if (start == (at == StepName.Render ? 2 : 1))
                await stop.CancelAsync();
            stop.Token.ThrowIfCancellationRequested();
            return null;
        };
        Assert.AreEqual(4, (await bench.DoAsync("run", stop.Token)).Code);
        bench.Behaviors.Clear();
        var question = bench.Look(d => RecordingsState.Read(d) is var all ? DeletionQuestion.Of(all, all.Items[0])!.Text : "");
        Assert.AreEqual(at == StepName.Render, question.Contains("Обработка этой записи прекратится"));
        var (code, output) = await bench.DoAsync(how == "cancel" ? $"cancel {Bench.First}" : $"delete video {Bench.First} --yes");
        Assert.AreEqual(0, code);
        Assert.DoesNotContain("проверка", output);
        Assert.AreEqual(at == StepName.Render ? RecordingState.InQueue : bench.Row().State, bench.Row().State);
        await RunAsync();
        Assert.AreEqual(at == StepName.Render ? "Waiting Making" : "Waiting Waiting", States());
        Assert.AreEqual(at == StepName.Render ? RecordingState.Cancelled : RecordingState.Finished, bench.Row().State);
    }

    /// <summary>CHK-3: what this build does not have is one doubt, last among the reasons; the clip is for the user, and he may accept it.</summary>
    [TestMethod]
    public async Task Chk3_PartsThatAreNotMadeAreOneDoubt()
    {
        await bench.FillAsync();
        bench.Finds = (_, clip) => clip == Ids()[0] ? [new(CheckPart.File, FindingCategory.TooQuiet, FindingKind.Refusal)] : [];
        bench.Behaviors[StepName.CheckFile] = (_, _, _) =>
        {
            bench.Card = () => new(11000, 45);
            bench.OnWait = () => Assert.Fail("there is nothing to wait for");
            return Task.FromResult<StepResult?>(null);
        };
        IStep[] checks = [bench.Checks.First(), .. CheckStep.All(new SubtitlesCheck(), new FramesCheck(), new DonationsCheck(), new NotMadeSpeech())];
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. checks] };
        using var output = new StringWriter();
        foreach (var command in new[] { "run", "status" })
            Assert.AreEqual(0, await Commands.RunAsync(command.Split(' '), bench.Folder.Data.Root, output, CancellationToken.None, around));
        Assert.AreEqual("Refused Doubt", States());
        const string missing = "Не проверено: субтитры, личные данные в речи, донаты на экране, кадры. Посмотрите и послушайте сами\r\n";
        Assert.Contains($"не прошёл проверку: Почти не слышно; {missing}", output.ToString());
        Assert.Contains($"сомнение: {missing}", output.ToString());
        Change(d => ClipStates.Accept(d, ClipStates.Find(d.Connection, Ids()[1])));
        Assert.AreEqual("Refused Accepted", States());
    }

    /// <summary>A part that forgets a clip must not go round for ever.</summary>
    [TestMethod]
    public async Task Chk5_APartThatSaysNothingIsAFailure()
    {
        await bench.FillAsync();
        var around = bench.Around with { Steps = [.. bench.Around.Steps.Where(s => s is not CheckStep), .. CheckStep.All([.. Parts.Select(p => new Silent(p))])] };
        using var output = new StringWriter();
        Assert.AreEqual(1, await Commands.RunAsync(["run"], bench.Folder.Data.Root, output, CancellationToken.None, around));
        Assert.HasCount(2 * Parts.Length, bench.Row().CheckErrors);
        var words = bench.Look(d => RecordingWords.Of(RecordingsState.Read(d), RecordingsState.Read(d).Items[0]));
        Assert.AreEqual("Ошибка: клипы 1, 2: проверка не закончилась", words.Line);
        Assert.Contains("«Повторить» проверит только эти клипы.", words.Boxes.Single().Text);
    }

    private sealed class NotMadeSpeech : ICheck
    {
        public CheckPart Part => CheckPart.Speech;
        public bool IsMade => false;
        public string Version(DataFolder folder) => "";
        public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => run.NotMade();
    }

    private sealed class Silent(CheckPart part) : ICheck
    {
        public CheckPart Part => part;
        public string Version(DataFolder folder) => "";
        public Task<StepResult?> RunAsync(CheckRun run, CancellationToken cancel) => Task.FromResult<StepResult?>(null);
    }

    /// <summary>UPD-3: also of a clip that was declined before it had a result.</summary>
    [TestMethod]
    public async Task Upd3_StatusSaysTheStateOfEveryClip()
    {
        await bench.FillAsync();
        var said = "";
        bench.OnClip = (_, part, _) =>
        {
            if (part == CheckPart.Frames && said == "")
            {
                Change(d => ClipStates.Decline(d, ClipStates.Find(d.Connection, Ids()[0])));
                said = bench.DoAsync("status").GetAwaiter().GetResult().Output;
            }

            return null;
        };
        await RunAsync();
        Assert.Contains("готов, отклонён вами", said);
        Assert.Contains("готов, проверяется", said);
        Assert.Contains("проверка кадров: идёт", said);
        Assert.Contains("проверка слов: ждёт очереди", said);
    }

    /// <summary>OVR-5: the four steps are one line.</summary>
    [TestMethod]
    public async Task Ovr5_TheCheckIsTheEighthStep()
    {
        await bench.FillAsync();
        var seen = new List<string>();
        bench.OnClip = (_, _, _) =>
        {
            var state = new ScreenState(bench.Look(RecordingsState.Read));
            var page = RecordingPage.Of(state, Bench.First)!;
            Assert.IsFalse(page.OffersCancel || page.Boxes.Any(b => b.Can.HasFlag(ScreenAction.DoNotProcess)));
            seen.Add($"{Overview.From(state).Now!.Step}, {page.Steps[^1]}, {RecordingWords.Of(state.Recordings, state.Recordings.Items[0]).Line}");
            return null;
        };
        await RunAsync();
        Assert.AreEqual("шаг 8 из 8, Проверить клипы: идёт, Проверяются клипы", seen.Distinct().Single());
        Assert.AreEqual("Проверить клипы: готово", $"{RecordingPage.Of(new ScreenState(bench.Look(RecordingsState.Read)), Bench.First)!.Steps[^1]}");
    }
}
