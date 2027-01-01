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
            case "Accept": ClipStates.Accept(database, clip, Row.State); break;
            case "Decline": ClipStates.Decline(database, clip, Row.State); break;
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

        ClipStates.Accept(database, clip, ClipState.Refused, ClipMark.Framing, ClipMark.Music);
        Assert.AreEqual((ClipState.Accepted, ClipState.Refused, "ClipAccepted"), (Row.State, Row.DecidedFrom, Last));
        Assert.AreEqual(database.Now(), Term());
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, clip, ClipState.Refused)); // a second press

        ClipStates.Undo(database, clip, Versions);
        Assert.AreEqual((ClipState.Refused, null, null, "ClipDecisionUndone"), (Row.State, Row.DecidedFrom, Term(), Last));
        Assert.AreEqual(Danger, Row.Verdict!.Reasons.Single());
        CollectionAssert.AreEqual(new[] { ClipMark.Framing, ClipMark.Music }, Row.Marks.ToList()); // INB-6

        ClipStates.Decline(database, clip, ClipState.Refused);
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
        ClipStates.Decline(database, clip, ClipState.Checking);
        ClipStates.Undo(database, clip, Versions);
        Assert.AreEqual((ClipState.Waiting, "ClipChecked"), (Row.State, Last));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public void Clip2_AClipThatWasNeverMade(bool video, bool markedDeleted)
    {
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Decline(database, clip, ClipState.Making)); // it is still being made
        database.Connection.Execute("UPDATE steps SET state = 'Failed' WHERE name = 'Layout'");
        ClipStates.Decline(database, clip, ClipState.Making);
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
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, clip, ClipState.Refused));
        ClipStates.Decline(database, clip, ClipState.Refused);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Clip3_AnotherFileTakesTheResultAndTheDecisionAway(bool accepted)
    {
        Render();
        Check();
        if (accepted)
            ClipStates.Accept(database, clip, ClipState.Waiting);
        Assert.IsTrue(ClipStates.CompareFile(database, clip));
        File.WriteAllText(folder.Data.Clip(clip), "другой");
        if (accepted)
            Assert.IsFalse(ClipStates.CompareFile(database, clip));
        else
            Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(database, clip, ClipState.Waiting));
        Assert.AreEqual((ClipState.Checking, null, null, ClipStates.Sha256(folder.Data.Clip(clip)), "ClipCheckedAnew"), (Row.State, Row.Verdict, Row.DecidedFrom, Row.Sha256, Last));
        Assert.IsEmpty(ClipChecks.Read(database.Connection, clip));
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
        ClipStates.Decline(database, clip, ClipState.Checking);
        Assert.IsFalse(Save(Row.Sha256));

        bool Save(string? sha) => database.Write(t => ClipChecks.Save(t, clip, new(CheckPart.Speech, sha, "v1", [])));
    }

    [TestMethod]
    public void Clip5_TheJournalHoldsWhatTheDecisionWasMadeOn()
    {
        Render();
        database.Connection.Execute("UPDATE settings SET swearing = 'NoSwearing'");
        Check(Danger);
        ClipStates.Decline(database, clip, ClipState.Refused, ClipMark.Dangerous);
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
        Assert.ThrowsExactly<SqliteException>(() => ClipStates.Accept(database, clip, ClipState.Waiting));
        Assert.AreEqual((ClipState.Waiting, null), (Row.State, Row.DecidedFrom));
    }
}
