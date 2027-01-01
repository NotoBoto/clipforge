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
            "PublishingChanged: изменены настройки публикации 0", "PublishingChanged: публикация включена, согласие с правилами TikTok дано 0",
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
            await publisher.AllowAsync();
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
        Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), (await bench.StepAsync(Gap)).Problem!); // after a new start too
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual((then, ReleaseState.Queued), (bench.Of(0)!.State, bench.Of(1)!.State));

        bench.Service.Instead.Clear();
        await publisher.AllowAsync();
        await bench.StepAsync(Soon, publisher);
        Assert.HasCount(1, bench.Service.Posts); // the service asked to wait for longer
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
            Assert.IsNotNull(publisher.Problem);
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
    [DataRow(false)]
    [DataRow(true)]
    public async Task Once4_ALostRefusalBeforeASecondSendingDoesNotBlockTheWayOut(bool isBetween)
    {
        var copy = Backup.Make(bench.Base, Backup.Daily);
        bench.Service.Instead["POST posts"] = (500, "{}");
        bench.Accept(0);
        var publisher = await bench.StepAsync(Soon);
        if (isBetween)
            copy = Backup.Make(bench.Base, Backup.Upgrade);
        await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: false);
        bench.Service.Instead.Clear();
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
        Assert.AreEqual(bench.Of(1)!.SentAt!.Value + Gap, Releases.NextAt(bench.Base)); // QUE-4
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
                bench.Set(s => s with { Account = "a9" });
                bench.Set(s => s with { On = true });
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
    public async Task Que5_TakenBackDuringTheUpload(string why)
    {
        bench.Accept(0);
        await bench.StepAsync(Soon, bench.Start(point =>
        {
            Assert.AreEqual("prepared", point);
            switch (why)
            {
                case "returned": ClipStates.Return(bench.Base, bench.Clips[0]); break;
                case "off": bench.Set(s => s with { On = false }); break;
                case "paused": bench.Paused = true; break;
                case "the key deleted": File.Delete(bench.SecretFile); break;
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
        Assert.IsNotNull(publisher.Problem);
        Assert.AreEqual(ReleaseState.Queued, bench.Of(0)!.State);
        bench.Service.Instead.Clear();
        var before = bench.Service.Calls.Count;
        await bench.StepAsync(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1), publisher);
        Assert.HasCount(before, bench.Service.Calls);
        await bench.StepAsync(TimeSpan.FromSeconds(1), publisher);
        Assert.HasCount(1, bench.Service.Posts);
        Assert.IsNull(publisher.Problem);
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
        Assert.Contains("daily_cap", publisher.Problem!);
        Assert.DoesNotContain("имя", publisher.Problem!);
        Assert.IsEmpty(bench.Service.Posts);
        Assert.HasCount(1, bench.Service.Calls.Where(c => c.Call == "PUT storage"));
        Assert.AreEqual((ReleaseState.Queued, ReleaseState.Queued), (bench.Of(0)!.State, bench.Of(1)!.State));
        bench.Service.Instead.Clear();
        await publisher.AllowAsync();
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
        bench.Set(s => s with { ShelfDays = days });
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
        bench.Service.Leg = """{"status": "published", "platformPostUrl": "https://example.com/other"}""";
        await bench.StepAsync(Soon);
        Assert.IsNull(bench.Of(0)!.Url); // the window will open it: only TikTok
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
