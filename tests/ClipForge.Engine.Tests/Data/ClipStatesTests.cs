using ClipForge.Engine.Data;
using Microsoft.Data.Sqlite;

namespace ClipForge.Engine.Tests.Data;

/// <summary>CLIP-2, CLIP-3, CLIP-5 on one clip.</summary>
[TestClass]
public class ClipStatesTests
{
    private static readonly Dictionary<CheckPart, string> Versions = VerdictTests.Versions;
    private static readonly Finding Danger = new(CheckPart.Speech, FindingCategory.Threat, FindingKind.Refusal, 12, Phrase: "приманка");

    private readonly TestFolder folder = new();
    private Database database = null!;
    private Guid clip;

    [TestInitialize]
    public void Fill()
    {
        database = folder.OpenFilled();
        foreach (var step in Enum.GetValues<StepName>().Where(s => s <= StepName.AlertTexts))
            TestFolder.Complete(database, step);
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), [TestFolder.Clip(1)], TestFolder.Settings);
        clip = database.Connection.Query("SELECT id FROM clips", r => r.GetGuid(0)).Single();
        Directory.CreateDirectory(folder.Data.Clips);
    }

    [TestCleanup]
    public void Cleanup()
    {
        database.Dispose();
        folder.Dispose();
    }

    private StoredClip Row => ClipStates.Find(database.Connection, clip);
    private StoredClip Shown(ClipState state) => Row with { State = state };
    private string Last => database.Connection.Scalar<string>("SELECT event FROM journal ORDER BY id DESC LIMIT 1")!;
    private long Written => TestFolder.Count(database, "journal");

    private void Render()
    {
        File.WriteAllText(folder.Data.Clip(clip), "клип");
        database.Write(t =>
        {
            ClipStates.Rendered(t, folder.Clock, clip, ClipStates.Sha256(folder.Data.Clip(clip))!);
            Steps.Complete(t, folder.Clock, TestFolder.Step(database, StepName.Render));
        });
    }

    private bool Check(params Finding[] found) => database.Write(t =>
    {
        foreach (var answer in VerdictTests.Answers(Row.Sha256, found))
            Assert.IsTrue(ClipChecks.Save(t, clip, answer));
        return ClipStates.Conclude(t, folder.Clock, clip, Versions);
    });

    private void Put(ClipState state) => database.Connection.Execute("UPDATE clips SET state = $state", ("$state", state.ToString()));

    private void Act(string what)
    {
        switch (what)
        {
            case "Rendered": database.Write(t => ClipStates.Rendered(t, folder.Clock, clip, "AA")); break;
            case "Accept": ClipStates.Accept(database, Row); break;
            case "Decline": ClipStates.Decline(database, Row); break;
            case "Undo": ClipStates.Undo(database, clip, Versions); break;
            case "Return": ClipStates.Return(database, clip); break;
        }
    }

    /// <summary>Every state by every event; what is not named here is refused and changes nothing.</summary>
    [TestMethod]
    [DataRow("Rendered", "Making")]
    [DataRow("Accept", "Waiting Doubt Refused")]
    [DataRow("Decline", "Waiting Doubt Refused Checking Unchecked")] // Making: only after a failure, below
    [DataRow("Undo", "Accepted Declined")]
    [DataRow("Return", "Accepted Declined")]
    public void Clip2_OnlyTheMovesOfTheTable(string what, string allowed)
    {
        Render();
        foreach (var state in Enum.GetValues<ClipState>())
        {
            Put(state);
            database.Connection.Execute("UPDATE clips SET decided_from = 'Doubt'");
            var before = Written;
            if (allowed.Split(' ').Contains($"{state}"))
            {
                Act(what);
                Assert.AreEqual(before + 1, Written, $"{state}"); // CLIP-5
            }
            else
            {
                Assert.ThrowsExactly<RefusedException>(() => Act(what), $"{state}");
                Assert.AreEqual((state, before), (Row.State, Written));
            }

            database.Connection.Execute("UPDATE clips SET sha256 = $sha", ("$sha", ClipStates.Sha256(folder.Data.Clip(clip))));
        }
    }

    [TestMethod]
    [DataRow("edit = '{}'")] // CLIP-1: only EDT-6
    [DataRow("file_deleted_at = 'x'")]
    public void Clip2_ARebuiltOrDeletedClipIsNotDecided(string mark)
    {
        Render();
        foreach (var (state, what) in new[] { (ClipState.Waiting, "Accept"), (ClipState.Waiting, "Decline"), (ClipState.Accepted, "Return"), (ClipState.Accepted, "Undo") })
        {
            Put(state);
            database.Connection.Execute($"UPDATE clips SET decided_from = 'Waiting', {mark}");
            Assert.ThrowsExactly<RefusedException>(() => Act(what));
            Assert.AreEqual(state, Row.State);
        }

        Put(ClipState.Checking);
        Assert.IsFalse(database.Write(t => ClipStates.Conclude(t, folder.Clock, clip, Versions)));
        File.WriteAllText(folder.Data.Clip(clip), "другой");
        Assert.IsTrue(ClipStates.CompareFile(database, clip));
    }

    [TestMethod]
    public void Clip2_TheWholeWayAndBack()
    {
        Render();
        Assert.AreEqual((ClipState.Checking, ClipStates.Sha256(folder.Data.Clip(clip)), "ClipRendered"), (Row.State, Row.Sha256, Last));
        Assert.IsFalse(database.Write(t => ClipStates.Conclude(t, folder.Clock, clip, Versions)));
        Assert.IsTrue(Check(Danger));
        Assert.AreEqual((ClipState.Refused, Danger, "ClipChecked"), (Row.State, Row.Verdict!.Reasons.Single(), Last));

        ClipStates.Accept(database, Shown(ClipState.Refused), ClipMark.Framing, ClipMark.Music);
        Assert.AreEqual((ClipState.Accepted, ClipState.Refused, "ClipAccepted"), (Row.State, Row.DecidedFrom, Last));
        Assert.AreEqual(database.Now(), Term());
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, Shown(ClipState.Refused))); // a second press

        ClipStates.Undo(database, clip, Versions);
        Assert.AreEqual((ClipState.Refused, null, null, "ClipDecisionUndone"), (Row.State, Row.DecidedFrom, Term(), Last));
        Assert.AreEqual(Danger, Row.Verdict!.Reasons.Single());
        CollectionAssert.AreEqual(new[] { ClipMark.Framing, ClipMark.Music }, Row.Marks.ToList()); // INB-6

        ClipStates.Decline(database, Shown(ClipState.Refused));
        Assert.AreEqual((ClipState.Declined, "ClipDeclined"), (Row.State, Last));
        ClipStates.Return(database, clip);
        Assert.AreEqual((ClipState.Checking, null, null, null, "ClipReturned"), (Row.State, Row.Verdict, Row.DecidedFrom, Term(), Last));
        Assert.IsEmpty(ClipChecks.Read(database.Connection, clip));

        string? Term() => database.Connection.Scalar<string>("SELECT term_from FROM clips");
    }

    /// <summary>Declined while it was checked; the last answer came after that.</summary>
    [TestMethod]
    public void Clip2_UndoGivesTheResultWhenEveryAnswerIsThere()
    {
        Render();
        database.Write(t => VerdictTests.Answers(Row.Sha256).ForEach(a => ClipChecks.Save(t, clip, a)));
        ClipStates.Decline(database, Shown(ClipState.Checking));
        ClipStates.Undo(database, clip, Versions);
        Assert.AreEqual((ClipState.Waiting, "ClipChecked"), (Row.State, Last));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public void Clip2_AClipThatWasNeverMade(bool video, bool markedDeleted)
    {
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Decline(database, Shown(ClipState.Making))); // it is still being made
        database.Connection.Execute("UPDATE steps SET state = 'Failed' WHERE name = 'Layout'");
        ClipStates.Decline(database, Shown(ClipState.Making));
        Directory.CreateDirectory(folder.Data.Recording(TestFolder.Recording));
        if (video)
            File.WriteAllText(folder.Data.Video(TestFolder.Recording), "видео");
        if (markedDeleted)
            database.Connection.Execute("UPDATE recordings SET video_deleted_at = 'x'");
        if (video && !markedDeleted)
            ClipStates.Return(database, clip);
        else
            Assert.ThrowsExactly<RefusedException>(() => ClipStates.Return(database, clip));
        Assert.AreEqual(video && !markedDeleted ? ClipState.Making : ClipState.Declined, Row.State);
        Assert.IsTrue(Row.HasFailed); // made again only after "retry"
    }

    [TestMethod]
    public void Inb4_AClipWithoutAFileCannotBeAccepted()
    {
        Render();
        File.Delete(folder.Data.Clip(clip));
        Assert.IsFalse(ClipStates.CompareFile(database, clip));
        Assert.IsNull(Row.Sha256);
        database.Write(t =>
        {
            ClipChecks.Save(t, clip, new(CheckPart.File, null, "v1", [new(CheckPart.File, FindingCategory.FileMissing, FindingKind.Refusal)]));
            Assert.IsTrue(ClipStates.Conclude(t, folder.Clock, clip, Versions));
        });
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, Shown(ClipState.Refused)));
        ClipStates.Decline(database, Shown(ClipState.Refused));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Clip3_AnotherFileTakesTheResultAndTheDecisionAway(bool accepted)
    {
        Render();
        Check();
        if (accepted)
            ClipStates.Accept(database, Shown(ClipState.Waiting));
        Assert.IsTrue(ClipStates.CompareFile(database, clip));
        File.WriteAllText(folder.Data.Clip(clip), "другой");
        if (accepted)
            Assert.IsFalse(ClipStates.CompareFile(database, clip));
        else
            Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, Shown(ClipState.Waiting)));
        Assert.AreEqual((ClipState.Checking, null, null, ClipStates.Sha256(folder.Data.Clip(clip)), "ClipCheckedAnew"), (Row.State, Row.Verdict, Row.DecidedFrom, Row.Sha256, Last));
        Assert.IsEmpty(ClipChecks.Read(database.Connection, clip));
    }

    /// <summary>A clip from before the update has no hash: the file is the same, and the decision stays.</summary>
    [TestMethod]
    [DataRow(ClipState.Unchecked)]
    [DataRow(ClipState.Checking)]
    public void Clip3_ADecisionAboutAClipWithoutAHashStays(ClipState from)
    {
        Render();
        database.Connection.Execute("UPDATE clips SET sha256 = NULL");
        Put(from);
        ClipStates.Decline(database, Row, ClipMark.Framing);
        var written = Written;
        Assert.IsTrue(ClipStates.CompareFile(database, clip));
        Assert.AreEqual((ClipState.Declined, from, ClipMark.Framing, written), (Row.State, Row.DecidedFrom, Row.Marks.Single(), Written));
    }

    /// <summary>No hash, but a result: there was no file, and now there is one.</summary>
    [TestMethod]
    public void Clip3_AFileThatCameBackIsAnotherFile()
    {
        Inb4_AClipWithoutAFileCannotBeAccepted();
        Assert.IsTrue(ClipStates.CompareFile(database, clip));
        File.WriteAllText(folder.Data.Clip(clip), "клип");
        Assert.IsFalse(ClipStates.CompareFile(database, clip));
        Assert.AreEqual((ClipState.Checking, "ClipCheckedAnew"), (Row.State, Last));
    }

    /// <summary>The screen is old: the clip has the same state, but another file or another reason, or the same file and another state.</summary>
    [TestMethod]
    [DataRow("file")]
    [DataRow("reason")]
    [DataRow("state")]
    public void Clip3_OnlyWhatWasShownIsDecidedAbout(string what)
    {
        var doubt = Danger with { Kind = FindingKind.Doubt };
        Render();
        Check(doubt);
        var shown = Row;
        if (what == "file")
        {
            File.WriteAllText(folder.Data.Clip(clip), "другой");
            Assert.IsFalse(ClipStates.CompareFile(database, clip));
        }
        else
        {
            ClipStates.Decline(database, shown);
            ClipStates.Return(database, clip);
        }

        if (what == "state")
            database.Connection.Execute("UPDATE clips SET state = 'Refused', safety = $was", ("$was", System.Text.Json.JsonSerializer.Serialize(shown.Verdict, ClipChecks.Json)));
        else
            Check(what == "file" ? doubt : doubt with { Category = FindingCategory.Hate });
        var before = (Row.State, Written);
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, shown));
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Decline(database, shown));
        Assert.AreEqual(before, (Row.State, Written));
        ClipStates.Accept(database, Row);
    }

    /// <summary>The hash is counted while the clip is on the screen: nothing was shown about the file yet.</summary>
    [TestMethod]
    public void Clip3_AClipInCheckingIsDeclinedAfterItsHashIsCounted()
    {
        Render();
        ClipStates.Decline(database, Row with { Sha256 = null });
        Assert.AreEqual(ClipState.Declined, Row.State);
    }

    /// <summary>Another file is found, but before that is written the clip has been compared and decided about elsewhere.</summary>
    [TestMethod]
    public async Task Clip3_WhatWasReadBeforeAnotherChangeSaysNothing()
    {
        Render();
        Check();
        File.WriteAllText(folder.Data.Clip(clip), "другой");
        Task<bool> compare = null!;
        using (var other = folder.Open())
            other.Write(t =>
            {
                other.Connection.Execute("UPDATE clips SET state = 'Accepted', sha256 = $sha", ("$sha", ClipStates.Sha256(folder.Data.Clip(clip))));
                compare = Task.Run(() => ClipStates.CompareFile(database, clip));
                Thread.Sleep(500); // it has read the former row and waits for this transaction; if it has not, it sees the new row and is right too
            });
        await compare;
        Assert.AreEqual((ClipState.Accepted, "ClipChecked"), (Row.State, Last));
    }

    [TestMethod]
    public void Chk5_ADeletedClipTakesNoAnswer()
    {
        Render();
        database.Connection.Execute("UPDATE clips SET file_deleted_at = 'x'");
        Assert.IsFalse(database.Write(t => ClipChecks.Save(t, clip, new(CheckPart.Speech, Row.Sha256, "v1", []))));
    }

    /// <summary>Rule 8: "return" erases the answers, so the journal is the only place left.</summary>
    [TestMethod]
    public void Clip5_TheJournalHoldsTheAllowedSwearingToo()
    {
        Render();
        Check(new Finding(CheckPart.Speech, FindingCategory.Slur, FindingKind.Refusal, 12, Phrase: "приманка"));
        Assert.AreEqual(ClipState.Waiting, Row.State);
        Assert.AreEqual("Speech v1 Slur приманка", database.Connection.Scalar<string>("""
            SELECT concat_ws(' ', a.value ->> '$.Part', a.value ->> '$.Version', f.value ->> '$.Category', f.value ->> '$.Phrase')
            FROM journal, json_each(details, '$.answers') a, json_each(a.value, '$.Findings') f WHERE event = 'ClipChecked'
            """));
    }

    [TestMethod]
    public void Chk5_AnAnswerAboutAnotherFileOrTooLateIsDropped()
    {
        Render();
        Assert.IsFalse(Save("BB"));
        Assert.IsTrue(Save(Row.Sha256));
        var second = new PartAnswer(CheckPart.Speech, Row.Sha256, "v2", [Danger], "не вышло");
        Assert.IsTrue(database.Write(t => ClipChecks.Save(t, clip, second)));
        var kept = ClipChecks.Read(database.Connection, clip).Single();
        Assert.AreEqual(second with { Findings = kept.Findings }, kept);
        Assert.AreEqual(Danger, kept.Findings.Single());
        ClipStates.Decline(database, Shown(ClipState.Checking));
        Assert.IsFalse(Save(Row.Sha256));

        bool Save(string? sha) => database.Write(t => ClipChecks.Save(t, clip, new(CheckPart.Speech, sha, "v1", [])));
    }

    [TestMethod]
    public void Clip5_TheJournalHoldsWhatTheDecisionWasMadeOn()
    {
        Render();
        database.Connection.Execute("UPDATE settings SET swearing = 'NoSwearing'");
        Check(Danger);
        ClipStates.Decline(database, Shown(ClipState.Refused), ClipMark.Dangerous);
        Assert.AreEqual("80.0 90.0 приманка NoSwearing v1", Of("ClipChecked", "$.verdict.Reasons[0].Phrase", "$.verdict.Swearing", "$.versions.Speech"));
        Assert.AreEqual("80.0 90.0 Refused Dangerous приманка", Of("ClipDeclined", "$.shown", "$.marks[0]", "$.verdict.Reasons[0].Phrase"));
        Assert.AreEqual(1L, TestFolder.Count(database, "journal WHERE event = 'ClipChecked' AND actor = 'Program'"));
        Assert.AreEqual(1L, TestFolder.Count(database, "journal WHERE event = 'ClipDeclined' AND actor = 'User'"));

        string Of(string what, params string[] paths) => database.Connection.Scalar<string>(
            $"SELECT concat_ws(' ', json_extract(scores, '$.first'), json_extract(scores, '$.second'), {string.Join(", ", paths.Select(p => $"json_extract(details, '{p}')"))}) "
            + $"FROM journal WHERE event = '{what}' AND clip_id = '{clip}' AND recording_id = '{TestFolder.Recording}'")!;
    }

    [TestMethod]
    public void Clip5_WithoutTheRowOfTheJournalNothingMoves()
    {
        Render();
        Check();
        database.Connection.Execute("CREATE TRIGGER broken BEFORE INSERT ON journal BEGIN SELECT RAISE(ABORT, 'нарочно'); END");
        Assert.ThrowsExactly<SqliteException>(() => ClipStates.Accept(database, Shown(ClipState.Waiting)));
        Assert.AreEqual((ClipState.Waiting, null), (Row.State, Row.DecidedFrom));
    }
}
