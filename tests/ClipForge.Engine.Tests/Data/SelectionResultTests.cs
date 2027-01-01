using ClipForge.Engine.Data;

namespace ClipForge.Engine.Tests.Data;

[TestClass]
public class SelectionResultTests
{
    private static readonly Candidate[] Found =
    [
        TestFolder.Clip(1),
        TestFolder.Clip(2, 500) with { Caption = "", ErasedCaption = "плохое слово" },
        TestFolder.Clip(3, 900) with { NotClipReason = "не вошёл в число клипов" },
        TestFolder.Clip(4, 1300) with { Place = null, NotClipReason = "короче минимума" },
    ];

    private readonly TestFolder folder = new();

    [TestCleanup]
    public void Cleanup() => folder.Dispose();

    [TestMethod]
    public void Db4_ACrashAroundTheTransactionMakesNoExtraClips()
    {
        using var database = folder.OpenFilled();
        var step = TestFolder.Step(database, StepName.Selection);

        // Inside: the last candidate breaks a rule of the base, everything before it was already written.
        Assert.ThrowsExactly<Microsoft.Data.Sqlite.SqliteException>(() => SelectionResult.Save(database, step,
            [.. Found, TestFolder.Clip(5) with { End = 0 }], TestFolder.Settings));
        Assert.AreEqual(0L, TestFolder.Count(database, "clips"));
        Assert.AreEqual(0L, TestFolder.Count(database, "candidates"));
        Assert.AreEqual(nameof(StepState.Queued), TestFolder.State(database, StepName.Selection));

        SelectionResult.Save(database, step, Found, TestFolder.Settings);
        var events = TestFolder.Events(database);
        SelectionResult.Save(database, step, Found, TestFolder.Settings); // right after it: the repeat
        Assert.AreEqual(2L, TestFolder.Count(database, "clips"));
        Assert.AreEqual(4L, TestFolder.Count(database, "candidates"));
        Assert.AreEqual(4L, TestFolder.Count(database, "steps WHERE clip_id IS NOT NULL"));
        CollectionAssert.AreEqual(events, TestFolder.Events(database));
        Assert.AreEqual(nameof(StepState.Done), TestFolder.State(database, StepName.Selection));
    }

    [TestMethod]
    public void Db4_ClipsAndChannelsAreGuids()
    {
        using var database = folder.OpenFilled();
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), Found, TestFolder.Settings);
        foreach (var id in database.Connection.Query("SELECT id FROM clips UNION SELECT id FROM channels", r => r.GetString(0)))
            Assert.IsTrue(Guid.TryParse(id, out _));
    }

    [TestMethod]
    public void Db5_EverythingAClipWasChosenByIsKept()
    {
        using var database = folder.OpenFilled();
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), Found, TestFolder.Settings);
        var clip = database.Connection.Query("SELECT * FROM clips WHERE start_s = 100",
            r => Enumerable.Range(0, r.FieldCount).ToDictionary(r.GetName, r.GetValue)).Single();

        foreach (var (name, value) in clip)
            Assert.AreEqual(name is "file_deleted_at" or "decided_from" or "sha256" or "term_from" or "edit", value is DBNull, name);
        Assert.AreEqual(80.0, clip["first_score"]);
        Assert.AreEqual("смешно", clip["first_reason"]);
        Assert.AreEqual(90.0, clip["score"]);
        Assert.AreEqual("очень смешно", clip["reason"]);
        Assert.AreEqual("""[{"at": 110}]""", clip["chat_bursts"]);
        Assert.AreEqual("""[{"at": 105}]""", clip["donations"]);
        Assert.AreEqual("model.gguf", clip["model"]);
        Assert.AreEqual("v1", clip["requests_version"]);
        Assert.AreEqual(20L, clip["min_length_s"]);
        Assert.AreEqual(90L, clip["max_length_s"]);
        Assert.AreEqual("""{"font": "x"}""", clip["design"]);
        Assert.AreEqual("not_checked", clip["safety"]);
        Assert.AreEqual($@"clips\{clip["id"]}.mp4", clip["video_path"]);
    }

    [TestMethod]
    public void Db6_EveryDecisionOfTheSelectionHasItsRow()
    {
        using var database = folder.OpenFilled();
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), Found, TestFolder.Settings);
        var rows = database.Connection.Query(
            "SELECT event || ': ' || reason FROM journal WHERE recording_id IS NOT NULL ORDER BY id", r => r.GetString(0));
        string[] expected =
        [
            "ClipCreated: очень смешно", "ClipCreated: очень смешно", "CaptionErased: в подписи брань",
            "CandidateDropped: не вошёл в число клипов", "CandidateDropped: короче минимума",
        ];
        CollectionAssert.AreEqual(expected, rows);
        Assert.AreEqual(5L, TestFolder.Count(database,
            "journal WHERE json_extract(scores, '$.second') = 90 AND json_extract(settings, '$.min_length') = 20 AND json_extract(settings, '$.max_length') = 90"));
        Assert.AreEqual("плохое слово", database.Connection.Scalar<string>(
            "SELECT json_extract(details, '$.caption') FROM journal WHERE event = 'CaptionErased'"));
    }

    [TestMethod]
    public void Db6_AModelWithoutAReasonDoesNotStopTheSelection()
    {
        using var database = folder.OpenFilled();
        SelectionResult.Save(database, TestFolder.Step(database, StepName.Selection), [Found[0] with { Reason = "", FirstReason = "" }],
            TestFolder.Settings);
        Assert.AreEqual(1L, TestFolder.Count(database, "journal WHERE event = 'ClipCreated' AND reason = 'модель не назвала причину'"));
        Assert.AreEqual(nameof(StepState.Done), TestFolder.State(database, StepName.Selection));
    }

    [TestMethod]
    public void Db6_ARecordingWithoutClipsIsFinishedWithAReason()
    {
        using var database = folder.OpenFilled();
        var step = TestFolder.Step(database, StepName.Selection);
        Assert.ThrowsExactly<ArgumentNullException>(() => SelectionResult.Save(database, step, [Found[3]], TestFolder.Settings));
        SelectionResult.Save(database, step, [Found[3]], TestFolder.Settings, "все клипы короче минимума");
        Assert.AreEqual(1L, TestFolder.Count(database, "recordings WHERE no_clips_reason = 'все клипы короче минимума'"));
        Assert.AreEqual(0L, TestFolder.Count(database, "unfinished_recordings"));
        CollectionAssert.AreEqual(new[] { "ChannelAdded", "CandidateDropped", "FinishedWithoutClips" }, TestFolder.Events(database));
    }
}
