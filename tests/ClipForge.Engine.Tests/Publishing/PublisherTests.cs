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
        if (then == ReleaseState.Unknown)
            await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: false);
        Releases.Ask(bench.Base, bench.Shown(0));
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(2, bench.Service.Posts.Select(p => p.Once).Distinct());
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
        Move(129);
        bench.Accept(0);
        bench.Accept(1);
        Assert.AreEqual((ReleaseState.NotOut, Releases.SameMoment), (bench.Of(1)!.State, bench.Of(1)!.Reason));
        var publisher = await bench.StepAsync(Soon);
        await bench.StepAsync(Gap, publisher);
        Assert.HasCount(1, bench.Service.Posts);
        Assert.AreEqual(Releases.SameMoment, Assert.ThrowsExactly<RefusedException>(() => Releases.Ask(bench.Base, bench.Shown(1))).Message);
        Move(130); // only touches it
        Releases.Ask(bench.Base, bench.Shown(1));

        void Move(int start) => bench.Base.Connection.Execute("UPDATE clips SET start_s = $start WHERE id = $id", ("$start", start), ("$id", bench.Clips[1].ToString()));
    }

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
    [DataRow("POST posts/validations", 200, """{"valid": true, "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": false}}]}""", 15)]
    [DataRow("POST posts/validations", 200, """{"valid": true, "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true, "reason": "Draft (Creator Inbox)"}}]}""", 15)]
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
        await bench.StepAsync(Gap, publisher);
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
        await publisher.ConnectAsync();
        using var made = JsonDocument.Parse(bench.Service.Calls.Single(c => c.Call == "POST profiles").Body);
        Assert.AreEqual("none", made.RootElement.GetProperty("contentRetention").GetString());
    }
}
