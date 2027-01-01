using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Tests.Pipeline;

/// <summary>The states of clips next to the queue: the update of a base of stage 3 (UPD-1, UPD-2), the return to a copy (DB-8), a declined clip (STEP-11).</summary>
[TestClass]
public sealed class ClipStatesInQueueTests : IDisposable
{
    private const string Ready = "1", NoClips = "2", Half = "3", Cancelled = "4", Broken = "5";

    private readonly Bench bench = new();

    public void Dispose() => bench.Dispose();

    private DataFolder Data => bench.Folder.Data;

    private Dictionary<Guid, StoredClip> Clips(string? recording = null) => bench.Look(d => d.Connection
        .Query("SELECT id FROM clips WHERE $r IS NULL OR recording_id = $r ORDER BY rowid", r => r.GetGuid(0), ("$r", recording)).ToDictionary(c => c, c => ClipStates.Find(d.Connection, c)));

    private string States(string recording) => string.Join(' ', Clips(recording).Values.Select(c => c.State));

    private void Change(Action<Database> change)
    {
        using var database = bench.Folder.Open();
        change(database);
    }

    /// <summary>A base as stage 3 left it, one recording of every kind, each with its files.</summary>
    private void FillStage3()
    {
        using var old = Database.Open(Data, bench.Folder.Clock, [.. Database.Migrations.Take(2)]);
        old.Connection.Execute("INSERT INTO channels (id, name, profile) VALUES ($id, 'channel_one', $profile)", // not by Channel.Set: it reads the settings of today
            ("$id", Guid.NewGuid().ToString()), ("$profile", Profile.Parse(Bench.Profile).ToJson()));
        foreach (var recording in new[] { Ready, NoClips, Half, Cancelled, Broken })
        {
            Channel.AddRecording(old, "channel_one", recording);
            var selection = TestFolder.Step(old, StepName.Selection, recording);
            old.Connection.Execute("UPDATE steps SET state = 'Done', attempts = 1, begun = 1 WHERE recording_id = $r AND id <> $s", ("$r", recording), ("$s", selection));
            old.Connection.Execute("UPDATE recordings SET chat = 'yes' WHERE id = $r", ("$r", recording));
            SelectionResult.Save(old, selection, recording == NoClips ? [] : [TestFolder.Clip(1), TestFolder.Clip(2, 500)], TestFolder.Settings, "ничего не нашлось");
            Write(Data.Video(recording), "видео");
            Write(Data.Chat(recording), "чат");
            Write(Data.Transcript(recording), "{}");
            Write(Data.Alerts(recording), "{}");
            Write(Path.Combine(Data.AlertFrames(recording), "1.jpg"), "кадр");
            var clips = old.Connection.Query("SELECT id FROM clips WHERE recording_id = $r ORDER BY rowid", r => r.GetGuid(0), ("$r", recording));
            foreach (var clip in clips)
            {
                Write(Data.Sheet(recording, clip), "{}");
                var isMade = recording == Ready || clip == clips[0];
                old.Connection.Execute("UPDATE steps SET state = iif(name = 'Layout' OR $made, 'Done', $state), attempts = 1, begun = 1 WHERE clip_id = $c",
                    ("$made", isMade), ("$c", clip.ToString()), ("$state", recording switch { Cancelled => "Cancelled", Broken => "Failed", _ => "Queued" }));
                if (isMade)
                    Write(Data.Clip(clip), $"клип {clip}");
            }
        }

        static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
    }

    private Dictionary<string, string> Files() => new[] { Data.Recordings, Data.Clips }
        .SelectMany(f => Directory.EnumerateFiles(f, "*", SearchOption.AllDirectories)).ToDictionary(f => f, f => File.ReadAllText(f));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Upd1_TheUpdateLosesNothingAndChecksNothing(bool restored)
    {
        FillStage3();
        var files = Files();
        var ids = Ids();
        if (restored) // a copy older than the update goes the same way
        {
            bench.Folder.Open().Dispose();
            bench.Folder.Clock.Time += TimeSpan.FromDays(3);
            Assert.AreEqual(0, (await bench.DoAsync($"restore {Backup.Copies(Data).Single()}")).Code);
        }

        var updated = bench.Folder.Clock.Time;
        await bench.DoAsync("run");
        bench.Folder.Clock.Time += TimeSpan.FromDays(365);
        await bench.DoAsync("run");

        CollectionAssert.AreEqual(ids, Ids());
        var now = Files();
        foreach (var (file, text) in files)
            Assert.AreEqual(text, now.GetValueOrDefault(file), file);
        Assert.AreEqual("Unchecked Unchecked", States(Ready));
        Assert.AreEqual(restored ? "Unchecked Making" : "Unchecked Checking", States(Half)); // the one still to be made goes the new way by itself
        Assert.AreEqual("Unchecked Making", States(Cancelled));
        Assert.AreEqual("Unchecked Making", States(Broken));
        CollectionAssert.AreEquivalent(restored ? Array.Empty<(string, StepName)>() : [(Half, StepName.Render)], bench.Started);
        Assert.AreEqual(0L, bench.Look(d => TestFolder.Count(d, "checks")));
        Assert.AreEqual(restored ? 0L : 1L, bench.Look(d => TestFolder.Count(d, "clips WHERE sha256 IS NOT NULL")));
        Assert.IsTrue(bench.Look(d => d.Connection.Query("SELECT updated_at FROM settings", r => r.GetDateTimeOffset(0))).Single() is var at
            && at <= updated && updated - at < TimeSpan.FromHours(1));
        Assert.AreEqual("Allowed 1 1 7 1.0 ", bench.Look(d => d.Connection.Scalar<string>(
            "SELECT concat_ws(' ', swearing, delete_videos, delete_declined, declined_days, clip_speed, ifnull(deletion_answer, '')) FROM settings")));
        Assert.AreEqual(RecordingState.Cancelled, bench.Row(Cancelled).State);

        List<string> Ids()
        {
            using var connection = Database.Connect(Data.Database, SqliteOpenMode.ReadOnly);
            return connection.Query("SELECT id || reason || score || video_path FROM clips ORDER BY rowid", r => r.GetString(0));
        }
    }

    /// <summary>INB-5.</summary>
    [TestMethod]
    public void Upd2_TheSpeedOfAClipIsOneOfItsSteps() => Change(d =>
    {
        foreach (var speed in new[] { 1.25, 1.5, 1.75, 2, 2.5, 3, 1 })
            d.Connection.Execute("UPDATE settings SET clip_speed = $speed", ("$speed", speed));
        foreach (var speed in new object?[] { 0, 0.5, 1.1, 4, null })
            Assert.ThrowsExactly<SqliteException>(() => d.Connection.Execute("UPDATE settings SET clip_speed = $speed", ("$speed", speed)), $"{speed}");
    });

    [TestMethod]
    public void Upd2_AFailureInsideTheUpdateKeepsTheBaseOfStage3()
    {
        FillStage3();
        var files = Files();
        Assert.ThrowsExactly<SqliteException>(() => Database.Open(Data, bench.Folder.Clock,
            [.. Database.Migrations.Take(2), Database.Migrations[2] + "INSERT INTO nowhere VALUES (1);"]));
        CollectionAssert.AreEqual(files, Files());
        using (var old = Database.Open(Data, bench.Folder.Clock, [.. Database.Migrations.Take(2)])) // the former program still works with it
        {
            Assert.AreEqual(8L, TestFolder.Count(old, "clips"));
            Assert.AreEqual(0L, TestFolder.Count(old, "pragma_table_info('clips') WHERE name = 'state'"));
            Assert.AreEqual(2L, TestFolder.Count(old, "unfinished_recordings"));
        }

        Assert.Contains("upgrade-v2", Backup.Copies(Data).Single());
        bench.Folder.Open().Dispose(); // and the next start updates it
        Assert.AreEqual("Unchecked Unchecked", States(Ready));
    }

    [TestMethod]
    public async Task Upd1_CheckTheClipsTakesTheWholeRecordingButNotTheDeleted()
    {
        FillStage3();
        var deleted = "";
        Change(d =>
        {
            deleted = d.Connection.Scalar<string>("SELECT id FROM clips WHERE recording_id = '1' ORDER BY rowid LIMIT 1")!;
            ClipStates.AskCheck(d, Half);
        });
        Assert.AreEqual("Checking Making", States(Half));
        Assert.AreEqual(0, (await bench.DoAsync($"delete clip {deleted} --yes")).Code);
        Change(d => ClipStates.AskCheck(d, Ready));
        Assert.AreEqual("Unchecked Checking", States(Ready));
        Assert.AreEqual(2L, bench.Look(d => TestFolder.Count(d, "journal WHERE event = 'ClipCheckAsked' AND actor = 'User'")));
    }

    /// <summary>A finished recording goes on to be checked without the user, and every decision is asked for again.</summary>
    [TestMethod]
    public async Task Db8_TheReturnTakesDecisionsResultsAndEditsAway()
    {
        await bench.FillAsync(Bench.Profile, Bench.First, Bench.Second);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        var (accepted, edited) = (Clips(Bench.First).Keys.First(), Clips(Bench.First).Keys.Last());
        var deleted = Clips(Bench.Second).Keys.First();
        Change(d =>
        {
            foreach (var clip in new[] { accepted, edited, deleted })
                d.Write(t =>
                {
                    VerdictTests.Answers(ClipStates.Find(d.Connection, clip).Sha256).ForEach(a => ClipChecks.Save(t, clip, a));
                    ClipStates.Conclude(t, d.Clock, clip, VerdictTests.Versions);
                });
            ClipStates.Accept(d, ClipStates.Find(d.Connection, accepted));
            ClipStates.Accept(d, ClipStates.Find(d.Connection, deleted));
            d.Connection.Execute("UPDATE settings SET deletion_answer = 'yes'");
            d.Connection.Execute("UPDATE clips SET edit = '{}' WHERE id = $id", ("$id", edited.ToString()));
            d.Connection.Execute("UPDATE steps SET state = 'Queued' WHERE clip_id = $id", ("$id", edited.ToString()));
        });
        await bench.DoAsync($"delete clip {deleted} --yes");
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        var files = Files();

        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        CollectionAssert.AreEqual(files, Files());
        foreach (var clip in Clips(Bench.First).Values)
        {
            Assert.AreEqual((ClipState.Checking, null, null, false), (clip.State, clip.Verdict, clip.DecidedFrom, clip.HasEdit));
            Assert.IsNotNull(clip.Sha256);
        }

        Assert.AreEqual(ClipState.Accepted, Clips()[deleted].State); // there is nothing to check
        Assert.AreEqual(RecordingState.Finished, bench.Row().State);
        Assert.AreEqual(0L, bench.Look(d => TestFolder.Count(d, $"checks WHERE clip_id <> '{deleted}'")));
        Assert.AreEqual(1L, bench.Look(d => TestFolder.Count(d, "settings WHERE deletion_answer IS NULL")));
        Assert.AreEqual(3L, bench.Look(d => TestFolder.Count(d, "journal WHERE event = 'ClipCheckedAnew'")));
        bench.Started.Clear();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
    }

    /// <summary>CLIP-2: its failure is not a failure of the recording, and is back after "undo".</summary>
    [TestMethod]
    public async Task Step11_ADeclinedClipWithAFailureHoldsNothing()
    {
        await bench.FillAsync();
        Guid? failed = null;
        bench.Behaviors[StepName.Layout] = (job, _, _) => Task.FromResult<StepResult?>((failed ??= job.Clip) == job.Clip ? new StepResult.Error("нарочно") : null);
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        Assert.AreEqual(1L, Unfinished());

        Change(d => ClipStates.Decline(d, ClipStates.Find(d.Connection, failed!.Value)));
        Assert.AreEqual((RecordingState.Finished, 0L), (bench.Row().State, Unfinished()));
        Assert.IsEmpty(bench.Row().Next());
        Assert.IsEmpty(bench.Look(d => RecordingWords.Failed(RecordingsState.Read(d).Items.Single()))); // nor on the screens
        Assert.AreEqual(Mark.Done, bench.Look(d => RecordingPage.Of(new ScreenState(RecordingsState.Read(d)), Bench.First)!.Steps[^1].Mark));
        bench.Started.Clear();
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.IsEmpty(bench.Started);
        Assert.AreEqual(1, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(1, (await bench.DoAsync($"cancel {Bench.First}")).Code);

        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        Change(d => d.Connection.Execute("UPDATE clips SET edit = '{}' WHERE id = $id", ("$id", failed.ToString())));
        Assert.AreEqual((RecordingState.Failed, 1L), (bench.Row().State, Unfinished())); // a clip being rebuilt counts as any other
        Change(d => d.Connection.Execute("UPDATE clips SET edit = NULL"));

        Change(d => ClipStates.Undo(d, failed!.Value, VerdictTests.Versions));
        Assert.AreEqual((RecordingState.Failed, "нарочно"), (bench.Row().State, bench.Row().Steps.Single(s => s.State == StepState.Failed).Reason));

        // DB-8: this decision is asked for again too; the finished recording does not wait for "retry" as a whole.
        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.AreEqual((RecordingState.Failed, ClipState.Making), (bench.Row().State, Clips()[failed!.Value].State));
        bench.Behaviors.Clear();
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual("Checking Checking", States(Bench.First));

        long Unfinished() => bench.Look(d => TestFolder.Count(d, "unfinished_recordings"));
    }

    /// <summary>One clip could not be laid out and is declined, the other could not be rendered.</summary>
    private async Task<Guid> DeclineNextToAnUnfinishedAsync()
    {
        await bench.FillAsync();
        Guid? failed = null;
        bench.Behaviors[StepName.Layout] = (job, _, _) => Task.FromResult<StepResult?>((failed ??= job.Clip) == job.Clip ? new StepResult.Error("нарочно") : null);
        bench.Behaviors[StepName.Render] = (_, _, _) => Task.FromResult<StepResult?>(new StepResult.Error("другая"));
        Assert.AreEqual(1, (await bench.DoAsync("run")).Code);
        bench.Behaviors.Clear();
        Change(d => ClipStates.Decline(d, ClipStates.Find(d.Connection, failed!.Value)));
        return failed!.Value;
    }

    private string StepsOf(Guid clip) => string.Join(' ', bench.Row().Steps.Where(s => s.Clip == clip).Select(s => $"{s.State} {s.Reason}".Trim()));

    /// <summary>CLIP-2: commands about the recording leave the failure for "undo".</summary>
    [TestMethod]
    [DataRow("retry")]
    [DataRow("cancel")]
    public async Task Clip2_ACommandAboutTheRecordingLeavesADeclinedClipAlone(string command)
    {
        var declined = await DeclineNextToAnUnfinishedAsync();
        Assert.AreEqual(0, (await bench.DoAsync($"{command} {Bench.First}")).Code);
        Assert.AreEqual("Failed нарочно Queued", StepsOf(declined));
        Assert.AreEqual(command == "retry" ? RecordingState.InQueue : RecordingState.Cancelled, bench.Row().State);
    }

    /// <summary>CLIP-2: its undone render reads the video, but will never begin.</summary>
    [TestMethod]
    public async Task Clip2_ADeclinedClipMissesNoFile()
    {
        await DeclineNextToAnUnfinishedAsync();
        await bench.DoAsync($"retry {Bench.First}");
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        File.Delete(Data.Video(Bench.First));
        Assert.DoesNotContain("не хватает файла", (await bench.DoAsync("status")).Output);
    }

    /// <summary>DB-8 next to unfinished steps of the recording: the failure is not turned into "waits after the return".</summary>
    [TestMethod]
    [DataRow("video")]
    [DataRow("no file")]
    [DataRow("deleted")]
    public async Task Db8_ADeclinedClipWithAFailureKeepsIt(string video)
    {
        var declined = await DeclineNextToAnUnfinishedAsync();
        if (video == "deleted")
            Change(d => d.Connection.Execute("UPDATE recordings SET video_deleted_at = 'x'"));
        string copy;
        using (var database = bench.Folder.Open())
            copy = Backup.Make(database, Backup.Daily);
        if (video == "no file")
            File.Delete(Data.Video(Bench.First));

        Assert.AreEqual(0, (await bench.DoAsync($"restore {copy}")).Code);
        Assert.AreEqual("Failed нарочно Queued", StepsOf(declined));
        Assert.AreEqual(video == "video" ? (ClipState.Making, null) : (ClipState.Declined, (ClipState?)ClipState.Making), (Clips()[declined].State, Clips()[declined].DecidedFrom));
        bench.Started.Clear();
        await bench.DoAsync("run");
        Assert.IsEmpty(bench.Started); // the recording still waits for the user
        if (video != "video")
            return;
        Assert.AreEqual(0, (await bench.DoAsync($"retry {Bench.First}")).Code);
        Assert.AreEqual(0, (await bench.DoAsync("run")).Code);
        Assert.AreEqual("Checking Checking", States(Bench.First));
    }

    /// <summary>UPD-3: a clip with a result is not just "ready".</summary>
    [TestMethod]
    public async Task Upd3_StatusSaysTheResult()
    {
        await bench.FillAsync();
        await bench.DoAsync("run");
        Change(d => d.Write(t =>
        {
            var clip = Clips().First();
            VerdictTests.Answers(clip.Value.Sha256, new Finding(CheckPart.Speech, FindingCategory.Threat, FindingKind.Refusal, 1, Phrase: "секрет")).ForEach(a => ClipChecks.Save(t, clip.Key, a));
            Assert.IsTrue(ClipStates.Conclude(t, d.Clock, clip.Key, VerdictTests.Versions));
        }));
        var said = (await bench.DoAsync("status")).Output;
        Assert.Contains(" готов, не прошёл проверку", said);
        Assert.DoesNotContain("секрет", said);
    }
}
