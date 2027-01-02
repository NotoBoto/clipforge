using System.Text;
using System.Text.Json;
using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Tests.Data;

namespace ClipForge.Engine.Tests.Publishing;

/// <summary>docs/PUBLISH_SPEC.md on the whole path, with the service on 127.0.0.1.</summary>
[TestClass]
public class PublisherTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromMinutes(2), Gap = TimeSpan.FromHours(2);

    private PublishBench bench = null!;

    [TestInitialize]
    public void Fill() => bench = new();

    [TestCleanup]
    public void Cleanup() => bench.Dispose();

    [TestMethod]
    public async Task Send1_TheAcceptedClipGoesToEveryoneOnceAndItsAddressIsKept()
    {
        bench.Set(s => s with { Before = "Смотри", After = "#игры\n@кто-то" });
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual((ReleaseState.Out, FakeZernio.Address), (bench.Of(0)!.State, bench.Of(0)!.Url));
        await bench.StepAsync(Gap, publisher);

        var (_, body, once, _) = bench.Service.Posts.Single();
        Assert.AreEqual(bench.Of(0)!.Id.ToString(), once);
        using var sent = JsonDocument.Parse(body);
        Assert.AreEqual("Смотри\nподпись\n#игры\n@кто-то", sent.RootElement.GetProperty("content").GetString());
        var one = sent.RootElement.GetProperty("platforms")[0];
        Assert.AreEqual("a1", one.GetProperty("accountId").GetString());
        Assert.AreEqual("""{"draft":false,"privacyLevel":"PUBLIC_TO_EVERYONE","allowComment":true,"allowDuet":true,"allowStitch":true,"contentPreviewConfirmed":true,"expressConsentGiven":true}""",
            one.GetProperty("platformOptions").GetRawText());
        // The same body was checked first; the storage got the file and no key.
        Assert.AreEqual(body, bench.Service.Calls.Single(c => c.Call == "POST posts/validations").Body);
        var put = bench.Service.Calls.Single(c => c.Call == "PUT storage");
        Assert.AreEqual(($"клип {bench.Clips[0]}", null), (put.Body, put.Key));
    }

    /// <summary>Rule 8: every decision is in the journal with the scores; rule 10: no key, no name and no text in the log and in releases.jsonl.</summary>
    [TestMethod]
    public async Task Log1_EveryDecisionIsWrittenAndNoSecretIs()
    {
        bench.Service.Instead["POST media/uploads"] = (500, FakeZernio.Error("имя @invented"));
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Instead.Clear();
        await bench.StepAsync(Gap, publisher);
        await bench.StepAsync(Soon, publisher);
        var rows = bench.Base.Connection.Query("SELECT event || ': ' || reason || ' ' || (scores IS NOT NULL) FROM journal WHERE event LIKE 'Rel%' OR event LIKE 'Pub%' ORDER BY id", r => r.GetString(0));
        CollectionAssert.AreEqual(new[]
        {
            "PublishingChanged: стримеру выбран аккаунт TikTok 0", "PublishingChanged: публикация включена, согласие с правилами TikTok дано 0",
            "ReleaseAsked: поставлен в очередь на публикацию 1", "ReleaseChanged: отправляется в TikTok 1", "ReleaseChanged: сервис принял клип 1", "ReleaseChanged: опубликован 1",
        }, rows);
        Assert.HasCount(3, bench.Lines);
        var log = bench.LogText();
        Assert.Contains("Zernio: 500", log);
        foreach (var secret in new[] { FakeZernio.Key, "invented", "подпись" })
            Assert.DoesNotContain(secret, string.Concat(bench.Lines) + log);
    }

    // Rule 4: never twice.

    /// <summary>ONCE-3: a crash at every place, then new starts, hours of work and every button. Never a second post.</summary>
    [TestMethod]
    [DataRow("prepared", ReleaseState.Out, 1)]
    [DataRow("in the base", ReleaseState.Unknown, 0)]
    [DataRow("in the file", ReleaseState.Unknown, 0)]
    [DataRow("sent", ReleaseState.Unknown, 1)]
    [DataRow("outcome in the file", ReleaseState.Out, 1)]
    public async Task Once3_ACrashAnywhereNeverSendsTwice(string at, ReleaseState then, int posts)
    {
        bench.Accept(0);
        await Assert.ThrowsExactlyAsync<Crash>(() => bench.StepAsync(Soon, bench.Start(point =>
        {
            if (point == at)
                throw new Crash();
        })));
        for (var i = 0; i < 3; i++)
            await bench.StepAsync(Gap);
        Assert.AreEqual(then, bench.Of(0)!.State);
        Assert.HasCount(posts, bench.Service.Posts);
        Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(0)));
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Undo(bench.Base, bench.Clips[0], VerdictTests.Versions));
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Return(bench.Base, bench.Clips[0]));
    }

    /// <summary>ONCE-5: an unclear answer is shown and not repeated. A clear refusal is not repeated either, but may be asked for again.</summary>
    [TestMethod]
    [DataRow(0, "", ReleaseState.Unknown)]
    [DataRow(500, "{}", ReleaseState.Unknown)]
    [DataRow(202, "{}", ReleaseState.Unknown)]
    [DataRow(202, "не JSON", ReleaseState.Unknown)]
    [DataRow(302, "", ReleaseState.Unknown)]
    [DataRow(408, "{}", ReleaseState.Unknown)]
    [DataRow(400, "<html>", ReleaseState.Unknown)]
    [DataRow(409, """{"error": {"code": "duplicate_content"}}""", ReleaseState.Unknown)]
    [DataRow(400, """{"error": {"code": "invalid"}}""", ReleaseState.NotOut)]
    [DataRow(429, """{"error": {"code": "rate_limited"}}""", ReleaseState.NotOut)]
    public async Task Once5_TheAnswerToTheSending(int status, string body, ReleaseState then)
    {
        bench.Service.Instead["POST posts"] = (status, body);
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap, publisher);
        Assert.AreEqual(then, bench.Of(0)!.State);
        Assert.IsNotNull(bench.Of(0)!.Reason);
        Assert.HasCount(1, bench.Service.Posts);

        bench.Service.Instead.Clear();
        if (status == 429)
            await publisher.AllowAsync("a1");
        if (then == ReleaseState.Unknown)
            await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: false);
        Releases.Ask(bench.Base, bench.Shown(0));
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(2, bench.Service.Posts.Select(p => p.Once).Distinct());
    }

    /// <summary>Rule 3: a refusal about the account would meet every clip, so the queue waits for the user whole.</summary>
    [TestMethod]
    [DataRow(401, ReleaseState.NotOut)]
    [DataRow(402, ReleaseState.NotOut)]
    [DataRow(403, ReleaseState.NotOut)]
    [DataRow(404, ReleaseState.NotOut)]
    [DataRow(429, ReleaseState.NotOut)]
    [DataRow(403, ReleaseState.Unknown, "<html>")]
    public async Task Once5_ARefusalAboutTheAccountStopsTheQueue(int status, ReleaseState then, string body = "{}")
    {
        bench.Service.Instead["POST posts"] = (status, body);
        bench.Service.RetryAfter = "36000";
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap, publisher);
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), Said(await bench.StepAsync(Gap))!); // after a new start too
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual((then, ReleaseState.Queued), (bench.Of(0)!.State, bench.Of(1)!.State));

        bench.Service.Instead.Clear();
        await publisher.AllowAsync(status is 401 or 402 ? null : "a1");
        await bench.StepAsync(Soon, publisher);
        Assert.HasCount(1, bench.Service.Posts); // the service asked to wait for longer
        await publisher.SaveKeyAsync(FakeZernio.Key);
        publisher = await bench.StepAsync(Soon); // neither a key nor a new start forgets it
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual("Zernio просит подождать", publisher.ProblemOf("a1"));
        bench.Set(s => s with { ToHour = 24 });
        await bench.StepAsync(TimeSpan.FromHours(6), publisher);
        Assert.HasCount(2, bench.Service.Posts);
    }

    /// <summary>Stopped by the service, the program still sees that the file is lost: then the queue is emptied as ever.</summary>
    [TestMethod]
    public async Task Once6_ALostFileIsNotHiddenByAnotherStop()
    {
        bench.Service.Instead["POST posts"] = (402, "{}");
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        File.Delete(bench.FilePath);
        await bench.StepAsync(Soon, publisher);
        Assert.Contains("пропал", publisher.Problem!);
        Assert.IsNull(bench.Of(1));
    }

    [TestMethod]
    public async Task Once5_AWarningInTheAnswerIsShown()
    {
        bench.Service.Instead["POST posts"] = (202, """{"id": "post1", "warnings": [{"code": "daily_cap"}], "platforms": [{"status": "pending"}]}""");
        bench.Accept(0);
        await bench.StepAsync(Soon);
        Assert.AreEqual((ReleaseState.Sent, "Сервис принял клип с предупреждением (daily_cap)"), (bench.Of(0)!.State, bench.Of(0)!.Reason));
    }

    [TestMethod]
    public async Task Once5_TheUserSaysItWentAndItNeverGoesAgain()
    {
        bench.Service.Instead["POST posts"] = (500, "{}");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: true);
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
        Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(0)));
        await Assert.ThrowsExactlyAsync<RefusedException>(() => publisher.ResolveAsync(bench.Of(0)!.Id, isOut: false));
    }

    /// <summary>"failed" does not prove that there is no video.</summary>
    [TestMethod]
    [DataRow("""{"status": "failed"}""")]
    [DataRow("""{"status": "cancelled"}""")]
    public async Task Once5_FailedIsUnclear(string leg)
    {
        bench.Service.Leg = leg;
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Unknown, bench.Of(0)!.State);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>TIME-4: the service must not publish later by itself.</summary>
    [TestMethod]
    [DataRow("""{"status": "pending", "deferral": {"reason": "tiktok_daily_cap"}}""", 2)]
    [DataRow("""{"status": "pending", "hold": {"reason": "account_parked"}}""", 2)]
    [DataRow("""{"status": "uploading"}""", 62)]
    public async Task Time4_APostponedOneIsCancelledAndUnclear(string leg, int minutes)
    {
        bench.Service.Leg = leg;
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(TimeSpan.FromMinutes(minutes), publisher);
        Assert.AreEqual(ReleaseState.Unknown, bench.Of(0)!.State);
        Assert.HasCount(1, bench.Service.Calls.Where(c => c.Call == "DELETE posts/post1"));
    }

    /// <summary>TIME-4, rule 7: what has not come out by the end of the hours must not come out after it, whatever fails meanwhile.</summary>
    [TestMethod]
    [DataRow("")]
    [DataRow("the upload of another clip")]
    [DataRow("the looks")]
    [DataRow("the file is held by another program")]
    public async Task Time4_NothingStaysWithTheServiceAfterTheHours(string failure)
    {
        bench.Service.Leg = """{"status": "uploading"}""";
        bench.Set(s => s with { GapMinutes = 1 });
        bench.Accept(0);
        var publisher = await bench.StepAsync(TimeSpan.FromHours(9) + TimeSpan.FromMinutes(42)); // 21:42
        var sent = bench.Folder.Clock.Time;
        if (failure == "the looks")
            bench.Service.Instead["GET posts/post1"] = (500, "{}");
        if (failure == "the upload of another clip")
        {
            bench.Service.Instead["POST media/uploads"] = (429, "{}");
            bench.Service.RetryAfter = "36000";
            bench.Accept(1);
            await bench.StepAsync(TimeSpan.FromMinutes(2), publisher);
            Assert.IsNotNull(Said(publisher));
        }

        bench.Folder.Clock.Time = sent + TimeSpan.FromMinutes(15);
        await bench.StepAsync(TimeSpan.Zero, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
        using (failure.StartsWith("the file", StringComparison.Ordinal) ? File.Open(bench.FilePath, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            await bench.StepAsync(TimeSpan.FromMinutes(1), publisher);
        Assert.AreEqual(ReleaseState.Unknown, bench.Of(0)!.State);
        Assert.HasCount(1, bench.Service.Calls.Where(c => c.Call == "DELETE posts/post1"));
    }

    /// <summary>It came out long ago, only the look failed: the service refuses to cancel it, and the next look tells.</summary>
    [TestMethod]
    public async Task Time4_ALateOneThatCannotBeCancelledIsLookedAtAgain()
    {
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Instead["GET posts/post1"] = (500, "{}");
        bench.Service.Instead["DELETE posts/post1"] = (400, FakeZernio.Error("invalid_resource_state"));
        await bench.StepAsync(Gap, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
        bench.Service.Instead.Clear();
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
    }

    [TestMethod]
    public async Task Once6_AfterAReturnToACopyNothingGoesTillTheUserSaysAndTheSentOneNever()
    {
        bench.Accept(1);
        var copy = Backup.Make(bench.Base, Backup.Daily); // it has the second in the queue and knows nothing of the first
        Releases.Withdraw(bench.Base, bench.Clips[1]);
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Soon, publisher);
        bench.Restore(copy);

        Assert.IsNull(bench.Of(1));
        publisher = await bench.StepAsync(Gap);
        Assert.IsNotNull(publisher.Problem);
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State); // from the file
        bench.Base.Connection.Execute("UPDATE clips SET state = 'Waiting'");
        bench.Accept(0);
        bench.Accept(1);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);

        await publisher.AllowAsync();
        await bench.StepAsync(Soon, publisher);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(2, bench.Service.Posts);
        Assert.AreEqual(ReleaseState.Out, bench.Of(1)!.State);
        Assert.Contains("PublishingAllowed", TestFolder.Events(bench.Base));
    }

    /// <summary>After a return to a copy the same moment of a stream gets a new clip.</summary>
    [TestMethod]
    public async Task Once7_TheSameMomentInAnotherClipStays()
    {
        Move(1, 129);
        bench.Accept(0);
        bench.Accept(1);
        Assert.AreEqual((ReleaseState.NotOut, Releases.SameMoment), (bench.Of(1)!.State, bench.Of(1)!.Reason));
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual(Releases.SameMoment, Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(1))).Message);
        Move(1, 130); // only touches it
        Releases.Ask(bench.Base, bench.Shown(1));
    }

    /// <summary>ONCE-7: the base learns of what went only from the file, after the same moment was accepted in another clip.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Once7_TheSameMomentAcceptedAfterAReturnToACopyStays(bool isAllowedFirst)
    {
        Move(1, 120);
        var copy = Backup.Make(bench.Base, Backup.Daily);
        bench.Accept(0);
        await bench.StepAsync(Soon, await bench.StepAsync(Soon));
        bench.Restore(copy);
        bench.Base.Connection.Execute("UPDATE clips SET state = 'Waiting'");
        bench.Accept(1);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(1)!.State); // nothing is known yet
        var publisher = bench.Start();
        if (!isAllowedFirst)
            await bench.StepAsync(Soon, publisher);
        await publisher.AllowAsync();
        for (var i = 0; i < 3; i++)
            await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual((ReleaseState.NotOut, Releases.SameMoment), (bench.Of(1)!.State, bench.Of(1)!.Reason));
    }

    /// <summary>ARCHITECTURE, "a clip does not go twice", 6: compared at the start even while publishing is off.</summary>
    [TestMethod]
    public async Task Once4_TheFileIsComparedWhilePublishingIsOff()
    {
        var copy = Backup.Make(bench.Base, Backup.Daily);
        bench.Accept(0);
        await bench.StepAsync(Soon, await bench.StepAsync(Soon));
        bench.Restore(copy);
        bench.Set(s => s with { On = false });
        await bench.StepAsync(Soon);
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
    }

    /// <summary>The line "it did not go" of the first sending is damaged, the second one went, the base is from before both or between them.</summary>
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task Once4_ALostRefusalBeforeASecondSendingDoesNotBlockTheWayOut(bool isBetween, bool isClockSetBack)
    {
        var copy = Backup.Make(bench.Base, Backup.Daily);
        bench.Service.Instead["POST posts"] = (500, "{}");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        if (isBetween)
            copy = Backup.Make(bench.Base, Backup.Upgrade);
        await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: false);
        bench.Service.Instead.Clear();
        if (isClockSetBack)
            bench.Folder.Clock.Time -= TimeSpan.FromDays(1);
        Releases.Ask(bench.Base, bench.Shown(0));
        await bench.StepAsync(Gap, publisher);
        await bench.StepAsync(Soon, publisher);
        var second = bench.Of(0)!.Id;
        File.WriteAllLines(bench.FilePath, bench.Lines.Select(l => l.Contains("NotOut", StringComparison.Ordinal) ? "x" + l : l));
        bench.Restore(copy);
        await publisher.AllowAsync();
        await bench.StepAsync(Gap, publisher);
        Assert.AreEqual((second, ReleaseState.Out), (bench.Of(0)!.Id, bench.Of(0)!.State));
        Assert.IsNull(publisher.Problem);
        Assert.HasCount(2, bench.Service.Posts);
    }

    /// <summary>The clock of the PC was set back between two sendings of one clip: the order is that of the file.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)] // the first one was lost from the file and written again, after the second
    public async Task Once4_TheOrderOfTwoSendingsIsNotThatOfTheClock(bool isWrittenAgain)
    {
        bench.Service.Instead["POST posts"] = (500, "{}");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        var copy = Backup.Make(bench.Base, Backup.Daily);
        await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: false);
        bench.Service.Instead.Clear();
        bench.Folder.Clock.Time -= TimeSpan.FromDays(1);
        Releases.Ask(bench.Base, bench.Shown(0));
        await bench.StepAsync(Gap, publisher);
        await bench.StepAsync(Soon, publisher);
        var second = bench.Of(0)!.Id;
        if (isWrittenAgain)
        {
            File.WriteAllLines(bench.FilePath, bench.Lines.Where(l => l.Contains(second.ToString(), StringComparison.Ordinal)));
            await bench.StepAsync(Soon, publisher);
            Assert.DoesNotContain(second.ToString(), bench.Lines[^1]);
        }

        bench.Restore(copy);
        await publisher.AllowAsync();
        Assert.AreEqual((second, ReleaseState.Out), (bench.Of(0)!.Id, bench.Of(0)!.State));
        Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(0)));
        await bench.StepAsync(TimeSpan.FromDays(2), publisher);
        Assert.HasCount(2, bench.Service.Posts);
    }

    /// <summary>The outcome is only in the file, and another program holds it at the start: the clip is not called unclear until the file is read.</summary>
    [TestMethod]
    public async Task Once4_AFileHeldAtTheStartLosesNoOutcome()
    {
        bench.Accept(0);
        await Assert.ThrowsExactlyAsync<Crash>(() => bench.StepAsync(Soon, bench.Start(point =>
        {
            if (point == "outcome in the file")
                throw new Crash();
        })));
        Publisher publisher;
        using (File.Open(bench.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            publisher = await bench.StepAsync(Soon);
        Assert.IsNotNull(publisher.Problem);
        Assert.AreEqual(ReleaseState.Sending, bench.Of(0)!.State);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
        Assert.HasCount(1, bench.Service.Posts);
    }

    private static string? Said(Publisher publisher) => publisher.Problem ?? publisher.ProblemOf("a1");

    private void Move(int clip, int start) => bench.Base.Connection.Execute("UPDATE clips SET start_s = $start WHERE id = $id", ("$start", start), ("$id", bench.Clips[clip].ToString()));

    /// <summary>ONCE-4.</summary>
    [TestMethod]
    [DataRow("torn", true)]
    [DataRow("without the end of the line", true)]
    [DataRow("one release lost", true)]
    [DataRow("gone", false)]
    [DataRow("broken inside", false)]
    public async Task Once4_TheFileAndTheBaseAreComparedBeforeEverySending(string what, bool goesOn)
    {
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Soon, publisher);
        var text = File.ReadAllText(bench.FilePath);
        switch (what)
        {
            case "torn": File.AppendAllText(bench.FilePath, text[..40]); break;
            case "without the end of the line": File.WriteAllText(bench.FilePath, text.TrimEnd('\n')); break;
            case "one release lost": File.WriteAllText(bench.FilePath, ""); break;
            case "gone": File.Delete(bench.FilePath); break;
            case "broken inside": File.WriteAllText(bench.FilePath, "x" + text); break;
        }

        bench.Accept(1);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(goesOn ? 2 : 1, bench.Service.Posts);
        Assert.AreEqual(goesOn, publisher.Problem is null);
        if (!goesOn)
        {
            Assert.IsNull(bench.Of(1)); // the queue is empty: the user asks anew
            await publisher.AllowAsync();
            Releases.Ask(bench.Base, bench.Shown(1));
            await bench.StepAsync(Gap, publisher);
            Assert.HasCount(2, bench.Service.Posts);
        }

        var ids = bench.Lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("Id").GetGuid()).Distinct();
        CollectionAssert.AreEqual(new[] { bench.Of(0)!.Id, bench.Of(1)!.Id }, ids.ToArray());
    }

    [TestMethod]
    public async Task Once4_TwoLostReleasesStop()
    {
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(2, bench.Service.Posts);
        File.WriteAllText(bench.FilePath, "");
        await bench.StepAsync(Soon, publisher);
        Assert.IsNotNull(publisher.Problem);
        await publisher.AllowAsync();
        Assert.HasCount(2, bench.Lines);
    }

    [TestMethod]
    public async Task Once3_NothingGoesWhenTheFileIsNotWritten()
    {
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon, bench.Start(point => File.SetAttributes(bench.FilePath, point == "in the base" ? FileAttributes.ReadOnly : FileAttributes.Normal)));
        File.SetAttributes(bench.FilePath, FileAttributes.Normal);
        Assert.IsEmpty(bench.Service.Posts);
        Assert.IsNotNull(publisher.Problem);
        Assert.AreEqual((ReleaseState.Queued, 0), (bench.Of(0)!.State, bench.Of(0)!.Step));
        await bench.StepAsync(Gap);
        Assert.HasCount(1, bench.Service.Posts);
    }

    // Rules 5 and 6: only what the user accepted, and that very file.

    [TestMethod]
    public async Task Que1_OnlyAcceptedClipsInTheirOrder()
    {
        var publisher = await bench.StepAsync(Gap);
        Assert.IsEmpty(bench.Service.Calls); // they wait for the user
        bench.Accept(1);
        bench.Folder.Clock.Time += Soon;
        bench.Accept(0);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual((ReleaseState.Queued, ReleaseState.Sent), (bench.Of(0)!.State, bench.Of(1)!.State));
        Assert.AreEqual(bench.Of(1)!.SentAt!.Value + Gap, Releases.NextAt(bench.Base, "a1")); // QUE-4
    }

    [TestMethod]
    public async Task Que2_AcceptedBeforeItWasOnGoesOnlyByTheButton()
    {
        bench.Set(s => s with { On = false });
        Assert.IsNull(bench.Shown(0).TextToPublish);
        bench.Accept(0);
        Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(0)));
        bench.Set(s => s with { On = true });
        var publisher = await bench.StepAsync(Gap);
        Assert.IsEmpty(bench.Service.Calls);
        Releases.Ask(bench.Base, bench.Shown(0));
        await bench.StepAsync(Soon, publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    [TestMethod]
    [DataRow("off")]
    [DataRow("paused")]
    [DataRow("too soon")]
    [DataRow("withdrawn")]
    [DataRow("undone")]
    [DataRow("returned")]
    [DataRow("edited")]
    [DataRow("deleted")]
    [DataRow("another file")]
    [DataRow("no file")]
    [DataRow("another account")]
    public async Task Que5_WhatIsNotToGoAnyMoreDoesNot(string why)
    {
        bench.Accept(0);
        var id = bench.Clips[0];
        switch (why)
        {
            case "off": bench.Set(s => s with { On = false }); break;
            case "paused": bench.Paused = true; break;
            case "withdrawn": Releases.Withdraw(bench.Base, id); break;
            case "undone": ClipStates.Undo(bench.Base, id, VerdictTests.Versions); break;
            case "returned": ClipStates.Return(bench.Base, id); break;
            case "edited": bench.Base.Connection.Execute("UPDATE clips SET edit = '{}' WHERE id = $id", ("$id", id.ToString())); break;
            case "deleted": bench.Base.Connection.Execute("UPDATE clips SET file_deleted_at = 'x' WHERE id = $id", ("$id", id.ToString())); break;
            case "another file": File.WriteAllText(bench.Folder.Data.Clip(id), "другой"); break;
            case "no file": File.Delete(bench.Folder.Data.Clip(id)); break;
            case "another account":
                bench.Set(s => s with { On = true }, "a9");
                PublishSettings.Choose(bench.Base, bench.Channel, "a9");
                break;
        }

        await bench.StepAsync(why == "too soon" ? TimeSpan.FromSeconds(30) : Gap);
        Assert.IsEmpty(bench.Service.Calls);
        Assert.AreEqual(why is "off" or "paused" or "too soon", bench.Of(0) is not null);
    }

    /// <summary>The upload takes long: what changed during it counts.</summary>
    [TestMethod]
    [DataRow("returned")]
    [DataRow("off")]
    [DataRow("paused")]
    [DataRow("another file")]
    [DataRow("the key deleted")]
    [DataRow("the same moment went")]
    [DataRow("the hours ended")]
    [DataRow("another account")]
    [DataRow("the service asked to wait")]
    public async Task Que5_TakenBackDuringTheUpload(string why)
    {
        bench.Accept(0);
        await bench.StepAsync(Soon, bench.Start(point =>
        {
            if (point == "prepared")
                return;
            Assert.AreEqual("recognised", point); // the last look at everything is still ahead
            switch (why)
            {
                case "returned": ClipStates.Return(bench.Base, bench.Clips[0]); break;
                case "off": bench.Set(s => s with { On = false }); break;
                case "paused": bench.Paused = true; break;
                case "the key deleted": File.Delete(bench.SecretFile); break;
                case "the service asked to wait": bench.Base.Connection.Execute("UPDATE accounts SET send_after = '2099-01-01T00:00:00.000Z'"); break; // as a look answered meanwhile does
                case "another account":
                    bench.Set(s => s with { On = true }, "a9");
                    PublishSettings.Choose(bench.Base, bench.Channel, "a9");
                    break;
                case "the same moment went":
                    Move(1, 120);
                    bench.Base.Connection.Execute("INSERT INTO releases SELECT 'x', $clip, recording_id, channel_id, 120, 150, NULL, NULL, account, 'Unknown', 0, asked_at, NULL, changed_at, NULL, NULL, NULL FROM releases",
                        ("$clip", bench.Clips[1].ToString()));
                    bench.Base.Connection.Execute("UPDATE releases SET id = $id WHERE id = 'x'", ("$id", Guid.NewGuid().ToString()));
                    break;
                case "another file":
                    File.WriteAllText(bench.Folder.Data.Clip(bench.Clips[0]), "другой");
                    ClipStates.CompareFile(bench.Base, bench.Clips[0]);
                    break;
                default: bench.Folder.Clock.Time += TimeSpan.FromHours(10); break;
            }
        }));
        Assert.IsEmpty(bench.Service.Posts);
    }

    /// <summary>TEXT-3: what the user saw is what goes.</summary>
    [TestMethod]
    public async Task Text3_TheTextIsFixedWhenTheClipIsAccepted()
    {
        var shown = bench.Shown(0);
        bench.Set(s => s with { After = "#один" });
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(bench.Base, shown));
        Assert.AreEqual("подпись\n#один", bench.Shown(0).TextToPublish);
        bench.Accept(0);
        bench.Set(s => s with { After = "#два" });
        await bench.StepAsync(Soon);
        using var sent = JsonDocument.Parse(bench.Service.Posts.Single().Body);
        Assert.AreEqual("подпись\n#один", sent.RootElement.GetProperty("content").GetString());
    }

    [TestMethod]
    public void Text4_ATooLongOneDoesNotGoAndIsNotCut()
    {
        bench.Set(s => s with { After = new string('я', 2200 - "подпись\n".Length) });
        bench.Accept(0);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        bench.Set(s => s with { After = s.After + "я" });
        bench.Accept(1);
        Assert.AreEqual((ReleaseState.NotOut, Releases.TooLong), (bench.Of(1)!.State, bench.Of(1)!.Reason));
        bench.Set(s => s with { After = "" });
        Releases.Ask(bench.Base, bench.Shown(1));
        Assert.AreEqual(ReleaseState.Queued, bench.Of(1)!.State);
    }

    /// <summary>Nothing went yet: it is tried again by itself, after a pause (rule 3).</summary>
    [TestMethod]
    [DataRow("POST media/uploads", 500, "{}", 15)]
    [DataRow("PUT storage", 0, "", 15)]
    [DataRow("POST media/uploads/u1/complete", 404, "{}", 15)]
    [DataRow("POST posts/validations", 429, "{}", 5)]
    [DataRow("POST posts/validations", 200, "{}", 15)]
    [DataRow("POST posts/validations", 200, """{"valid": true, "issues": [], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": false, "reason": "x"}}]}""", 15)]
    [DataRow("POST posts/validations", 200, """{"valid": true, "issues": [], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true, "reason": "Draft (Creator Inbox)"}}]}""", 15)]
    [DataRow("POST posts/validations", 200, """{"valid": true, "issues": [], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true}}]}""", 15)]
    [DataRow("POST posts/validations", 200, """{"valid": true, "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true, "reason": "Account can publish now."}}]}""", 15)]
    public async Task Send2_AFailureBeforeTheSendingIsRepeatedAfterAPause(string call, int status, string body, int minutes)
    {
        bench.Service.Instead[call] = (status, body);
        bench.Service.RetryAfter = "300";
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        Assert.IsNotNull(publisher.ProblemOf("a1"));
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        bench.Service.Instead.Clear();
        var before = bench.Service.Calls.Count;
        await bench.StepAsync(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1), publisher);
        Assert.HasCount(before, bench.Service.Calls);
        await bench.StepAsync(TimeSpan.FromSeconds(1), publisher);
        Assert.HasCount(1, bench.Service.Posts);
        Assert.IsNull(Said(publisher));
    }

    /// <summary>A warning: the clip stays in the queue and nothing goes until the user says so.</summary>
    [TestMethod]
    public async Task Send2_AWarningOfTheCheckStopsAndIsShown()
    {
        bench.Service.Instead["POST posts/validations"] = (200, """{"valid": true, "issues": [{"severity": "warning", "code": "daily_cap", "message": "имя"}], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true, "reason": "Account can publish now."}}]}""");
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap, publisher);
        Assert.Contains("daily_cap", publisher.ProblemOf("a1")!);
        Assert.DoesNotContain("имя", publisher.ProblemOf("a1")!);
        Assert.IsEmpty(bench.Service.Posts);
        Assert.HasCount(1, bench.Service.Calls.Where(c => c.Call == "PUT storage"));
        Assert.AreEqual((ReleaseState.Queued, ReleaseState.Queued), (bench.Of(0)!.State, bench.Of(1)!.State));
        bench.Service.Instead.Clear();
        await publisher.AllowAsync("a1");
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
    }

    [TestMethod]
    [DataRow("POST media/uploads", 400)]
    [DataRow("PUT storage", 413)]
    [DataRow("POST posts/validations", 422)]
    public async Task Send2_AClipTheServiceCannotTakeDoesNotHoldTheQueue(string call, int status)
    {
        bench.Service.Instead[call] = (status, FakeZernio.Error("bad_file"));
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        Assert.AreEqual(ReleaseState.NotOut, bench.Of(0)!.State);
        Assert.Contains($"{status}", bench.Of(0)!.Reason!);
        bench.Service.Instead.Clear();
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(1)!.State);
    }

    /// <summary>SEND-2: two in a row are hardly about the clips, so the account stops and the second clip stays in the queue.</summary>
    [TestMethod]
    [DataRow("POST media/uploads", 400, "{}", 0)]
    [DataRow("PUT storage", 413, "{}", 0)]
    [DataRow("POST posts/validations", 422, "{}", 0)]
    [DataRow("POST posts/validations", 200, """{"valid": false}""", 0)]
    [DataRow("POST posts", 400, "{}", 2)]
    [DataRow("POST posts", 422, "{}", 2)]
    public async Task Send2_TheSecondRefusalInARowStopsTheAccount(string call, int status, string body, int posts)
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Service.Instead[call] = (status, body);
        bench.Accept(0);
        bench.Folder.Clock.Time += TimeSpan.FromSeconds(1);
        bench.Accept(1);
        var asked = bench.Of(1)!.AskedAt;
        var publisher = await bench.StepAsync(Soon);
        Assert.AreEqual((ReleaseState.NotOut, null), (bench.Of(0)!.State, publisher.ProblemOf("a1")));
        for (var i = 0; i < 3; i++)
            await bench.StepAsync(Soon, publisher);
        Assert.AreEqual((ReleaseState.Queued, asked), (bench.Of(1)!.State, bench.Of(1)!.AskedAt));
        Assert.IsNotNull(bench.Settings().Stopped);
        Assert.Contains("второй раз подряд", publisher.ProblemOf("a1")!);
        Assert.HasCount(posts, bench.Service.Posts);

        bench.Service.Instead.Clear();
        bench.Accept(2); // another account goes on
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual((ReleaseState.Sent, ReleaseState.Queued), (bench.Of(2)!.State, bench.Of(1)!.State));
        await publisher.AllowAsync("a1");
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(1)!.State);
    }

    /// <summary>A clip that was taken, and "go on", begin the count anew.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Send2_TheCountOfRefusalsBeginsAnew(bool isByAClip)
    {
        bench.AddChannel("a1");
        bench.Set(s => s with { GapMinutes = 1 });
        bench.Service.Instead["POST posts/validations"] = (422, "{}");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Instead.Clear();
        if (!isByAClip)
            await publisher.AllowAsync("a1");
        else
        {
            bench.Accept(1);
            await bench.StepAsync(Soon, publisher);
        }

        bench.Service.Instead["POST posts/validations"] = (422, "{}");
        bench.Accept(2);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual((ReleaseState.NotOut, null), (bench.Of(2)!.State, bench.Settings().Stopped));
    }

    // ACC: every streamer to its own account.

    /// <summary>ACC-2, ACC-4, TIME-1: each to its own account, and neither the gap, nor the limit, nor an upload of one holds another.</summary>
    [TestMethod]
    public async Task Acc4_TheAccountsDoNotWaitForEachOther()
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true, After = "#два" }, "a2");
        bench.Set(s => s with { PerDay = 1 });
        bench.Accept(0);
        bench.Accept(1);
        bench.Accept(2);
        using var isSent = new ManualResetEventSlim();
        var (prepared, isInTime) = (0, false);
        await bench.StepAsync(Soon, bench.Start(point =>
        {
            if (point == "sent")
                isSent.Set();
            if (point == "prepared" && Interlocked.Increment(ref prepared) == 1) // as if its upload were long
                isInTime = isSent.Wait(TimeSpan.FromSeconds(20));
        }));
        Assert.IsTrue(isInTime);
        CollectionAssert.AreEquivalent(new[] { "a1", "a2" }, bench.PostedTo.ToArray());
        Assert.AreEqual(("a1", "a2"), (bench.Of(0)!.Account, bench.Of(2)!.Account));
        Assert.AreEqual(("подпись", "подпись\n#два"), (bench.Of(0)!.Text, bench.Of(2)!.Text));
        await bench.StepAsync(Gap);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(1)!.State); // one a day here
        Assert.AreEqual(bench.Folder.Clock.Time.Date.AddDays(1), Releases.NextAt(bench.Base, "a1")!.Value.Date);
    }

    /// <summary>TIME-4: a long upload to one account does not hold the cancelling at another.</summary>
    [TestMethod]
    public async Task Acc4_AnUploadDoesNotHoldTheLooks()
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Service.Leg = """{"status": "uploading"}""";
        bench.Accept(0);
        using var isPrepared = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        var isSlow = false;
        var publisher = await bench.StepAsync(Soon, bench.Start(point =>
        {
            if (!isSlow || point != "prepared")
                return;
            isPrepared.Set();
            goOn.Wait(TimeSpan.FromSeconds(30));
        }));
        bench.Accept(2);
        isSlow = true;
        var upload = bench.StepAsync(Soon, publisher);
        Assert.IsTrue(await Task.Run(() => isPrepared.Wait(TimeSpan.FromSeconds(20))));
        bench.Folder.Clock.Time += Gap;
        var look = publisher.StepAsync(CancellationToken.None);
        for (var i = 0; i < 200 && bench.Of(0)!.State != ReleaseState.Unknown; i++)
            await Task.Delay(50);
        var then = bench.Of(0)!.State;
        goOn.Set();
        await Task.WhenAll(upload, look);
        Assert.AreEqual(ReleaseState.Unknown, then);
    }

    /// <summary>ACC-4: two streamers of one account are one queue with one gap.</summary>
    [TestMethod]
    public async Task Acc4_TwoStreamersOfOneAccountShareItsLimits()
    {
        bench.AddChannel("a1");
        bench.Accept(0);
        bench.Accept(2);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap - Soon, publisher);
        Assert.HasCount(1, bench.Service.Posts);
        await bench.StepAsync(Soon, publisher);
        CollectionAssert.AreEqual(new[] { "a1", "a1" }, bench.PostedTo.ToArray());
    }

    /// <summary>ACC-1: no account of its own — nowhere, never to the account of another.</summary>
    [TestMethod]
    public async Task Acc1_AClipOfAStreamerWithoutAnAccountGoesNowhere()
    {
        var channel = bench.AddChannel(null);
        var shown = bench.Shown(2);
        Assert.AreEqual((null, null, Releases.NoAccount), (shown.TextToPublish, shown.AccountToPublish, shown.WhyNotPublished));
        bench.Accept(2);
        Assert.AreEqual(Releases.NoAccount, Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(2))).Message);
        var publisher = await bench.StepAsync(Gap);
        PublishSettings.Choose(bench.Base, channel, "a1");
        await bench.StepAsync(Gap, publisher);
        Assert.IsEmpty(bench.Service.Calls); // not by itself
        Assert.AreEqual(("a1", null), (bench.Shown(2).AccountToPublish, bench.Shown(2).WhyNotPublished));
        Releases.Ask(bench.Base, bench.Shown(2));
        await bench.StepAsync(Soon, publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>ACC-3, ONCE-7: what waits does not move, what went is remembered whatever the account, and the queue of another streamer stays.</summary>
    [TestMethod]
    public async Task Acc3_AnotherAccountTakesNothingAlongAndForgetsNothing()
    {
        bench.AddChannel("a1");
        bench.Set(s => s with { On = true }, "a2");
        Move(1, 120);
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Soon, publisher);
        Move(1, 200);
        bench.Accept(1);
        bench.Accept(2);
        PublishSettings.Choose(bench.Base, bench.Channel, "a2");
        Assert.IsNull(bench.Of(1));
        Assert.AreEqual(ReleaseState.Queued, bench.Of(2)!.State);
        Assert.Contains("PublishingChanged", TestFolder.Events(bench.Base));
        Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(0)));
        Move(1, 120);
        Assert.AreEqual(Releases.SameMoment, Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(1))).Message);
        await bench.StepAsync(Gap, publisher);
        await bench.StepAsync(Gap, publisher);
        CollectionAssert.AreEqual(new[] { "a1", "a1" }, bench.PostedTo.ToArray());
        Move(1, 200);
        Releases.Ask(bench.Base, bench.Shown(1));
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual("a2", bench.PostedTo.Last());
    }

    /// <summary>TEXT-3: the user has seen one account, and the clip must not go to another.</summary>
    [TestMethod]
    public void Acc2_AcceptedOnlyForTheAccountThatWasSeen()
    {
        bench.Set(s => s with { On = true }, "a2");
        var shown = bench.Shown(0);
        PublishSettings.Choose(bench.Base, bench.Channel, "a2");
        Assert.ThrowsExactly<RefusedException>(() => ClipStates.Accept(bench.Base, shown));
        Assert.IsNull(bench.Of(0));
    }

    /// <summary>ACC-5: a refusal about one account stops it alone; about the key or the payment — all.</summary>
    [TestMethod]
    [DataRow(403, false)]
    [DataRow(404, false)]
    [DataRow(429, false)]
    [DataRow(401, true)]
    [DataRow(402, true)]
    public async Task Acc5_ARefusalStopsOnlyWhatItIsAbout(int status, bool isAll)
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Service.Instead["POST posts"] = (status, "{}");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Instead.Clear();
        bench.Accept(2);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(isAll ? ReleaseState.Queued : ReleaseState.Sent, bench.Of(2)!.State);
        Assert.AreEqual((isAll, !isAll), (PublishCommon.Read(bench.Base.Connection).Stopped is not null, bench.Settings().Stopped is not null));
        Assert.AreEqual((isAll, !isAll, false), (publisher.Problem is not null, publisher.ProblemOf("a1") is not null, publisher.ProblemOf("a2") is not null));
    }

    /// <summary>ACC-7, rule 7: connected anew, the same TikTok has another id at the service, and its limits go on.</summary>
    [TestMethod]
    [DataRow("invented", null, "INVENTED", null, "counts")]
    [DataRow("invented", "t1", "renamed", "t1", "counts")]
    [DataRow("invented", "t1", "renamed", "t2", "goes")] // certainly another one
    [DataRow("invented", null, "renamed", null, "asks")]
    [DataRow("invented", "t1", "renamed", null, "asks")]
    [DataRow("", null, "", null, "asks")] // the service tells nothing
    public async Task Acc7_TheLimitsStayWithTheTikTokAccountAndNotWithTheId(string name, string? user, string then, string? thenUser, string what)
    {
        bench.Service.Connected["a1"] = (name, user);
        bench.Set(s => s with { PerDay = 1 });
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Connected.Clear();
        bench.Service.Connected["a9"] = (then, thenUser);
        bench.Set(s => s with { On = true, PerDay = 1 }, "a9");
        PublishSettings.Choose(bench.Base, bench.Channel, "a9");
        bench.Accept(1);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(what == "goes" ? 2 : 1, bench.Service.Posts);
        Assert.HasCount(what == "goes" ? 2 : 1, bench.Service.Calls.Where(c => c.Call == "PUT storage")); // nothing is uploaded in vain
        Assert.AreEqual(what == "asks", bench.Settings("a9").Stopped is not null);
        if (what == "asks")
        {
            Assert.AreEqual((ReleaseState.Queued, bench.Settings("a9").Stopped), (bench.Of(1)!.State, publisher.ProblemOf("a9")));
            await publisher.AllowAsync("a9");
            await bench.StepAsync(Soon, publisher);
            Assert.HasCount(2, bench.Service.Posts); // the user has looked
        }
        else if (what == "counts")
        {
            await bench.StepAsync(TimeSpan.FromDays(1), publisher);
            Assert.HasCount(2, bench.Service.Posts);
        }
    }

    /// <summary>ACC-7: the same id, and another login behind it.</summary>
    [TestMethod]
    [DataRow("t1", "t1", false)]
    [DataRow("t1", "t2", true)]
    [DataRow(null, null, true)]
    [DataRow("", "", true)] // as if it were left out
    public async Task Acc7_AnotherLoginBehindTheIdIsNotPublishedTo(string? user, string? thenUser, bool isStopped)
    {
        bench.Service.Connected["a1"] = ("invented", user);
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Connected["a1"] = ("renamed", thenUser);
        await bench.StepAsync(Gap, publisher);
        Assert.AreEqual((isStopped, isStopped ? 1 : 2), (bench.Settings().Stopped is not null, bench.Service.Posts.Count()));
    }

    /// <summary>ACC-7, rule 7: one TikTok under two ids that are connected at the same time has one limit, or the user is asked.</summary>
    [TestMethod]
    [DataRow("", null, "", null, false, true)] // the service tells nothing
    [DataRow("invented", null, "renamed", null, false, false)] // the login was changed after the first sending
    [DataRow("invented", "t1", "renamed", "t1", true, false)]
    [DataRow("invented", null, "invented", null, true, false)]
    public async Task Acc7_TwoIdsOfOneTikTokHaveOneLimit(string name, string? user, string then, string? thenUser, bool isCopyBack, bool isAsked)
    {
        bench.Service.Connected["a1"] = (name, user);
        bench.Set(s => s with { PerDay = 1 });
        var copy = Backup.Make(bench.Base, Backup.Daily);
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        if (isCopyBack)
        {
            bench.Restore(copy); // it does not know who is behind the first id
            bench.Base.Connection.Execute("UPDATE clips SET state = 'Waiting'");
            publisher = await bench.StepAsync(Soon);
            await publisher.AllowAsync();
        }

        bench.Service.Connected["a1"] = bench.Service.Connected["a9"] = (then, thenUser);
        bench.Set(s => s with { On = true, PerDay = 1 }, "a9");
        PublishSettings.Choose(bench.Base, bench.Channel, "a9");
        bench.Accept(1);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual(isAsked, bench.Settings("a9").Stopped is not null);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(1)!.State);
    }

    /// <summary>ACC-7: another login behind the id of one account is not lost when another account is sent to first.</summary>
    [TestMethod]
    public async Task Acc7_AChangeSeenWhileSendingToAnotherAccountStopsTheRightOne()
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Connected["a1"] = ("renamed", null);
        bench.Accept(2);
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(2)!.State);
        bench.Accept(1);
        await bench.StepAsync(Gap, publisher);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(1)!.State);
        Assert.IsNotNull(publisher.ProblemOf("a1"));
    }

    /// <summary>ACC-7: the upload takes long, so who is behind the id is asked again after it.</summary>
    [TestMethod]
    [DataRow("another login")]
    [DataRow("disconnected")]
    [DataRow("no answer")]
    public async Task Acc7_TheAccountIsLookedAtAgainAfterTheUpload(string what)
    {
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon, bench.Start(_ =>
        {
            switch (what)
            {
                case "another login": bench.Service.Connected["a1"] = ("renamed", null); break;
                case "disconnected": bench.Service.Connected.Clear(); break;
                default: bench.Service.Instead["GET accounts"] = (500, "{}"); break;
            }
        }));
        Assert.IsEmpty(bench.Service.Posts);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        Assert.IsNotNull(publisher.ProblemOf("a1"));
    }

    /// <summary>ACC-7: not connected any more, or the access has run out: nothing is uploaded, the clip waits, the reason is seen.</summary>
    [TestMethod]
    [DataRow("""{"data": []}""", "в другом профиле")]
    [DataRow("""{"data": [{"id": "a1", "platform": "tiktok", "status": "disconnected"}]}""", "в другом профиле")]
    [DataRow("""{"data": [{"id": "a1", "platform": "tiktok", "status": "connected", "needsReconnection": true}]}""", "истёк")]
    public async Task Acc7_ADisconnectedAccountWaits(string accounts, string why)
    {
        bench.Service.Instead["GET accounts"] = (200, accounts);
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        Assert.Contains(why, publisher.ProblemOf("a1")!);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        Assert.IsEmpty(bench.Service.Calls.Where(c => c.Call.StartsWith("POST", StringComparison.Ordinal)));
        bench.Service.Instead.Clear();
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>Rule 3: only a limit the service calls that of the account holds one account; any other may be that of the key.</summary>
    [TestMethod]
    [DataRow("POST media/uploads", "account", false)]
    [DataRow("POST media/uploads", "team", true)]
    [DataRow("POST media/uploads", null, true)]
    [DataRow("POST posts", "account", false)]
    [DataRow("POST posts", "team", true)]
    [DataRow("POST posts", null, true)]
    [DataRow("GET posts/post1", "account", false)]
    [DataRow("GET posts/post1", "team", true)]
    public async Task Acc5_ALimitOfTheKeyHoldsAllAccounts(string call, string? scope, bool isAll)
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Accept(0);
        var publisher = call.StartsWith("GET", StringComparison.Ordinal) ? await bench.StepAsync(Soon) : bench.Start();
        bench.Service.RetryAfter = "3600";
        bench.Service.Instead[call] = (429, JsonSerializer.Serialize(new { error = new { code = "rate_limited", details = new { scope } } }));
        await bench.StepAsync(Soon, publisher);
        bench.Service.Instead.Clear();
        var before = bench.Service.Calls.Count;
        bench.Accept(2);
        Assert.AreEqual(isAll ? bench.Folder.Clock.Time.AddHours(1) : bench.Folder.Clock.Time.AddMinutes(1), Releases.NextAt(bench.Base, "a2")); // QUE-4
        publisher = await bench.StepAsync(Soon);
        Assert.AreEqual(isAll, bench.Service.Calls.Count == before);
        Assert.AreEqual(isAll ? ReleaseState.Queued : ReleaseState.Sent, bench.Of(2)!.State);
        await bench.StepAsync(TimeSpan.FromHours(1), publisher);
        Assert.AreNotEqual(ReleaseState.Queued, bench.Of(2)!.State);
    }

    /// <summary>Rule 3: the copy is from before the account was chosen, and what the service asked has to be kept all the same.</summary>
    [TestMethod]
    public async Task Once6_AWaitIsKeptForAnAccountTheCopyDoesNotKnow()
    {
        using var late = new PublishBench(isOn: false);
        var copy = Backup.Make(late.Base, Backup.Daily);
        PublishSettings.Choose(late.Base, late.Channel, "a1");
        late.Set(s => s with { On = true });
        late.Accept(0);
        await late.StepAsync(Soon);
        late.Restore(copy);
        late.Service.RetryAfter = "3000";
        late.Service.Instead["GET posts/post1"] = (429, """{"error": {"code": "rate_limited", "details": {"scope": "account"}}}""");
        var publisher = await late.StepAsync(Soon);
        var before = late.Service.Calls.Count;
        await late.StepAsync(Soon, publisher);
        Assert.HasCount(before, late.Service.Calls);
    }

    /// <summary>SEND-4: after the exit is asked for nothing new is sent.</summary>
    [TestMethod]
    public async Task Send4_NothingIsSentAfterTheExitIsAskedFor()
    {
        bench.Accept(0);
        using var exit = new CancellationTokenSource();
        bench.Folder.Clock.Time += Soon;
        await bench.Start(point =>
        {
            if (point == "recognised")
                exit.Cancel();
        }).StepAsync(exit.Token);
        Assert.IsEmpty(bench.Service.Posts);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
    }

    [TestMethod]
    public async Task Send2_AFileOfAClipHeldByAnotherProgramIsSaid()
    {
        bench.Accept(0);
        Publisher publisher;
        using (File.Open(bench.Folder.Data.Clip(bench.Clips[0]), FileMode.Open, FileAccess.Read, FileShare.None))
            publisher = await bench.StepAsync(Soon);
        Assert.Contains("занят", publisher.ProblemOf("a1")!);
        await bench.StepAsync(TimeSpan.FromMinutes(15), publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>It opens, but its bytes cannot be read: from the beginning, or only when they are sent to the storage.</summary>
    [TestMethod]
    [DataRow(null)]
    [DataRow("POST media/uploads")]
    public async Task Send2_AFileHeldInPartIsSaidToo(string? since)
    {
        File.WriteAllBytes(bench.Folder.Data.Clip(bench.Clips[0]), new byte[1_000_000]);
        bench.Base.Connection.Execute("UPDATE clips SET sha256 = $sha WHERE id = $id", ("$sha", ClipStates.Sha256(bench.Folder.Data.Clip(bench.Clips[0]))), ("$id", bench.Clips[0].ToString()));
        bench.Accept(0);
        FileStream? held = since is null ? bench.HoldPart(0) : null;
        bench.Service.OnCall = call => held ??= call == since ? bench.HoldPart(0) : null;
        var publisher = await bench.StepAsync(Soon);
        Assert.IsNotNull(held);
        Assert.AreEqual("Файл клипа занят другой программой или не читается", publisher.ProblemOf("a1"));
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        bench.Service.OnCall = _ => { };
        held.Dispose();
        await bench.StepAsync(TimeSpan.FromMinutes(14), publisher);
        Assert.IsEmpty(bench.Service.Posts);
        await bench.StepAsync(TimeSpan.FromMinutes(1), publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>ONCE-5: after the request to publish nothing is a failure of the file, and nothing is sent again.</summary>
    [TestMethod]
    public async Task Send2_AFileHeldAfterTheRequestChangesNothing()
    {
        bench.Accept(0);
        FileStream? held = null;
        bench.Service.OnCall = call => held ??= call == "POST posts" ? bench.HoldPart(0) : null;
        bench.Service.Instead["POST posts"] = (0, "");
        var publisher = await bench.StepAsync(Soon);
        using (held)
            await bench.StepAsync(TimeSpan.FromHours(1), publisher);
        Assert.IsNotNull(held);
        Assert.AreEqual(ReleaseState.Unknown, bench.Of(0)!.State);
        Assert.Contains("неясно, вышел ли клип", bench.Of(0)!.Reason!);
        Assert.IsNull(publisher.ProblemOf("a1"));
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>ACC-6: the program pays for nothing and says what the service refused.</summary>
    [TestMethod]
    [DataRow("GET connect/tiktok", 402, "payment_required")]
    [DataRow("GET connect/tiktok", 403, "platform_account_limit")]
    [DataRow("POST profiles", 403, "usage_limit_reached")]
    public async Task Acc6_TheLimitOfTheFreePlanIsSaid(string call, int status, string code)
    {
        bench.Service.Instead["GET profiles"] = (200, call == "POST profiles" ? """{"data": []}""" : """{"data": [{"id": "p1", "effectiveContentRetention": "none"}]}""");
        bench.Service.Instead[call] = (status, FakeZernio.Error(code));
        Assert.Contains("до двух аккаунтов", (await Assert.ThrowsExactlyAsync<RefusedException>(() => bench.Start().ConnectAsync())).Message);
    }

    /// <summary>The upload may take ten minutes: the buttons do not wait for it.</summary>
    [TestMethod]
    public async Task Send2_TheButtonsWorkDuringTheUpload()
    {
        bench.Accept(0);
        Publisher publisher = null!;
        var isDone = false;
        publisher = bench.Start(point =>
        {
            if (point == "prepared")
                isDone = publisher.AllowAsync().Wait(TimeSpan.FromSeconds(20));
        });
        await bench.StepAsync(Soon, publisher);
        Assert.IsTrue(isDone);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>PSET-6.</summary>
    [TestMethod]
    [DataRow(7)]
    [DataRow(2)]
    public async Task Pset6_AClipThatWaitedTooLongDoesNotGo(int days)
    {
        PublishCommon.ChangeShelf(bench.Base, days);
        bench.Accept(0);
        bench.Paused = true;
        var publisher = await bench.StepAsync(TimeSpan.FromDays(days) - TimeSpan.FromMinutes(1));
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        bench.Paused = false;
        await bench.StepAsync(TimeSpan.FromMinutes(1), publisher);
        Assert.AreEqual((ReleaseState.NotOut, Releases.TooOld), (bench.Of(0)!.State, bench.Of(0)!.Reason));
        Assert.IsEmpty(bench.Service.Calls);
        Releases.Ask(bench.Base, bench.Shown(0));
        await bench.StepAsync(Soon, publisher);
        Assert.HasCount(1, bench.Service.Posts);
    }

    /// <summary>Rule 7: .NET remembers the zone of Windows until it is told to forget it.</summary>
    [TestMethod]
    public async Task Time1_TheZoneOfThePcIsReadAnew()
    {
        var before = TimeZoneInfo.Local;
        await bench.StepAsync(Soon);
        Assert.AreNotSame(before, TimeZoneInfo.Local);
    }

    /// <summary>TEXT-2: with no caption and no own text the clip goes all the same; the screen tells it from "goes nowhere" (null).</summary>
    [TestMethod]
    public async Task Text2_AClipWithNoTextGoesWithAnEmptyOne()
    {
        bench.Base.Connection.Execute("UPDATE clips SET caption = ''");
        Assert.AreEqual("", bench.Shown(0).TextToPublish);
        bench.Accept(0);
        await bench.StepAsync(Soon);
        using var sent = JsonDocument.Parse(bench.Service.Posts.Single().Body);
        Assert.AreEqual("", sent.RootElement.GetProperty("content").GetString());
    }

    [TestMethod]
    public async Task Send2_ARefusedClipIsShownAndTheNextOneGoes()
    {
        bench.Service.Instead["POST posts/validations"] = (200, """{"valid": false, "issues": [{"code": "video_too_long", "message": "имя"}]}""");
        bench.Accept(0);
        bench.Accept(1);
        var publisher = await bench.StepAsync(Soon);
        Assert.AreEqual((ReleaseState.NotOut, "Сервис не принял клип (video_too_long)"), (bench.Of(0)!.State, bench.Of(0)!.Reason));
        bench.Service.Instead.Clear();
        await bench.StepAsync(Soon, publisher); // the first did not go, so there is no gap to wait for
        Assert.AreEqual(ReleaseState.Sent, bench.Of(1)!.State);
    }

    [TestMethod]
    public async Task Send3_NoAnswerToALookChangesNothingAndTheAddressMayComeLater()
    {
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        bench.Service.Instead["GET posts/post1"] = (0, "");
        await bench.StepAsync(Soon, publisher);
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
        bench.Service.Instead.Clear();
        bench.Service.Leg = """{"status": "published", "platformPostUrl": null}""";
        await bench.StepAsync(Soon);
        Assert.AreEqual((ReleaseState.Out, null), (bench.Of(0)!.State, bench.Of(0)!.Url));
        foreach (var bad in new[] { "https://example.com/other", """https://www.tiktok.com/@invented/video/1\",/select""" }) // with a quote it could end the argument of Explorer
        {
            bench.Service.Leg = $$"""{"status": "published", "platformPostUrl": "{{bad}}"}""";
            await bench.StepAsync(Soon);
            Assert.AreEqual((ReleaseState.Out, null), (bench.Of(0)!.State, bench.Of(0)!.Url)); // the window will open it: only TikTok
        }

        bench.Service.Leg = $$"""{"status": "published", "platformPostUrl": "{{FakeZernio.Address}}"}""";
        await bench.StepAsync(Soon);
        Assert.AreEqual(FakeZernio.Address, bench.Of(0)!.Url);
    }

    [TestMethod]
    public async Task Key1_OnlyAnAcceptedKeyIsSavedAndOnlyEncrypted()
    {
        var publisher = bench.Start();
        publisher.DeleteKey();
        Assert.IsFalse(publisher.HasKey);
        foreach (var wrong in new[] { "", "ключ", "two words", "sk_another" })
            Assert.DoesNotContain("sk_", (await Assert.ThrowsExactlyAsync<RefusedException>(() => publisher.SaveKeyAsync(wrong))).Message);
        Assert.IsFalse(File.Exists(bench.SecretFile));
        await publisher.SaveKeyAsync($" {FakeZernio.Key}\n");
        Assert.IsTrue(publisher.HasKey);
        Assert.DoesNotContain(FakeZernio.Key, Encoding.Latin1.GetString(File.ReadAllBytes(bench.SecretFile)));
        await Assert.ThrowsExactlyAsync<RefusedException>(() => publisher.SaveKeyAsync("sk_another"));
        Assert.AreEqual(FakeZernio.Key, ZernioKey.Read(Path.GetDirectoryName(bench.SecretFile)!)); // the former one stays
    }

    [TestMethod]
    public async Task Key2_TheLinkAndTheAccountsAreOfAProfileThatKeepsNothing()
    {
        var publisher = bench.Start();
        Assert.AreEqual("/login", (await publisher.ConnectAsync()).AbsolutePath);
        CollectionAssert.AreEqual(new[] { new TikTokAccount("a1", "invented") }, await publisher.AccountsAsync());
        Assert.IsEmpty(bench.Service.Calls.Where(c => c.Call == "POST profiles"));
        bench.Service.Instead["GET profiles"] = (200, """{"data": []}""");
        Assert.IsEmpty(await publisher.AccountsAsync());
        bench.Service.Instead["GET profiles"] = (200, """{"data": [], "pagination": {"hasMore": true}}""");
        await Assert.ThrowsExactlyAsync<RefusedException>(() => publisher.ConnectAsync()); // not a second profile
        bench.Service.Instead.Clear();
        bench.Service.Instead["GET accounts"] = (200, """{"data": [], "pagination": {"hasMore": true}}""");
        await Assert.ThrowsExactlyAsync<RefusedException>(() => publisher.AccountsAsync());
        bench.Service.Instead["GET profiles"] = (200, """{"data": []}""");
        await publisher.ConnectAsync();
        using var made = JsonDocument.Parse(bench.Service.Calls.Single(c => c.Call == "POST profiles").Body);
        Assert.AreEqual("none", made.RootElement.GetProperty("contentRetention").GetString());
    }
}
