using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>NOTE-10 with the real publisher and the service on 127.0.0.1: its words, one sound for one matter, and none for what the program waits for by itself.</summary>
[TestClass]
public class PublishAffairsTests
{
    private const string Lost = "Аккаунт TikTok не подключён", Expired = "Доступ к аккаунту TikTok истёк", NoKey = "Клипы не уходят в TikTok: Zernio не принял ключ",
        Denied = "Клипы не уходят в аккаунт TikTok: Zernio отказывает", NoAnswer = "Zernio отказывает в доступе к аккаунту TikTok", Plan = "Клипы не уходят в TikTok: не хватает тарифа Zernio", OfAccount = "Публикация в аккаунт TikTok остановлена и ждёт вас", OfAll = "Публикация в TikTok остановлена и ждёт вас", Unclear = "Неясно, вышел ли клип в TikTok";

    private readonly PublishBench bench = new();
    private readonly ManualTime clock = new();
    private IReadOnlyList<TikTokAccount>? known;
    private Publisher publisher = null!;
    private Attention attention = null!;
    private int sounds;

    [TestInitialize]
    public void Start()
    {
        known = null;
        publisher = bench.Start();
        attention = new(Read, change =>
        {
            using var database = bench.Folder.Open();
            return change(database);
        }, () => sounds++, clock);
    }

    [TestCleanup]
    public void Clean() => bench.Dispose();

    private ScreenState Read()
    {
        using var database = Database.OpenToRead(bench.Folder.Data, bench.Folder.Clock)!;
        return OverviewTests.State() with { Recordings = RecordingsState.Read(database), Publish = PublishState.Read(database, publisher, known), Accounts = known, Sound = true, Paused = bench.Paused };
    }

    /// <summary>What a look of the window finds: the titles of the affairs and how many sounds it brings.</summary>
    private (string Titles, int Sounds) Look()
    {
        clock.Add(TimeSpan.FromMinutes(1));
        var before = sounds;
        var state = attention.Look();
        var affairs = Overview.From(state).Affairs;
        Assert.AreEqual(affairs.Count > 0 ? TrayForm.NeedsYou : bench.Paused ? TrayForm.Paused : TrayForm.Waits, TrayIcon.From(state).Form);
        foreach (var secret in new[] { "invented", FakeZernio.Key, "подпись", "a1" }) // the name of the account, the key and the text of the clip
            Assert.DoesNotContain(secret, TrayIcon.From(state).Hint + string.Concat(affairs.Select(a => a.Title)));
        return (string.Join('|', affairs.Select(a => a.Title)), sounds - before);
    }

    private async Task<(string, int)> StepAsync(double minutes)
    {
        await bench.StepAsync(TimeSpan.FromMinutes(minutes), publisher);
        return Look();
    }

    /// <summary>What the service answers and what the user is told; the words of the publisher are the real ones.</summary>
    [TestMethod]
    [DataRow("GET accounts", 200, """{"data": []}""", Lost)]
    [DataRow("GET accounts", 200, """{"data": [{"id": "a1", "platform": "tiktok", "status": "connected", "username": "invented", "needsReconnection": true}]}""", Expired)]
    [DataRow("GET profiles", 401, "", NoKey)]
    [DataRow("GET profiles", 403, "", Denied)]
    [DataRow("GET accounts", 403, "", Denied)]
    [DataRow("POST media/uploads", 403, "", Denied)]
    [DataRow("POST posts/validations", 404, "", Denied)]
    [DataRow("POST media/uploads", 402, "", Plan)]
    [DataRow("POST media/uploads", 403, "profile_over_limit", Plan)]
    [DataRow("GET accounts", 200, """{"data": [], "pagination": {"hasMore": true}}""", "Клипы не уходят в TikTok: в Zernio слишком много аккаунтов")]
    [DataRow("POST posts", 401, "", OfAll)]
    [DataRow("POST posts", 402, "", OfAll)]
    [DataRow("POST posts", 403, "", OfAccount)]
    [DataRow("POST posts", 429, "", OfAccount)]
    [DataRow("POST posts/validations", 200, """{"valid": true, "issues": [{"code": "odd"}], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": true, "reason": "Account can publish now."}}]}""", OfAccount)]
    [DataRow("POST posts", 500, "", Unclear)]
    [DataRow("POST posts", 0, "", Unclear)]
    public async Task Note10_OneSoundForOneMatter(string call, int status, string body, string title)
    {
        bench.Accept(0);
        Assert.AreEqual(("", 0), Look());
        bench.Service.Instead[call] = (status, status == 200 ? body : FakeZernio.Error(body == "" ? "code" : body));
        Assert.AreEqual((title, 1), await StepAsync(2));
        var posts = bench.Service.Posts.Count();
        for (var i = 0; i < 20; i++) // the publisher tries again twice meanwhile
            Assert.AreEqual((title, 0), await StepAsync(1));
        Start();
        Assert.AreEqual((title, 0), Look(), "a restart, the publisher has not looked yet");
        Assert.AreEqual((title, 0), await StepAsync(0));
        bench.Paused = true;
        Assert.AreEqual((title, 0), await StepAsync(20));
        bench.Paused = false;
        Assert.AreEqual((title, 0), await StepAsync(60 * 11), "the hours are closed");
        Assert.AreEqual(posts, bench.Service.Posts.Count());
    }

    /// <summary>Between two attempts the publisher has no problem; the affair stays all the same.</summary>
    [TestMethod]
    public async Task Note10_ItStaysWhileThePublisherTriesAgain()
    {
        bench.Accept(0);
        bench.Service.Connected.Clear();
        Assert.AreEqual((Lost, 1), await StepAsync(2));
        bench.Paused = true;
        await bench.StepAsync(TimeSpan.FromMinutes(1), publisher);
        bench.Paused = false;
        Assert.IsNull(publisher.ProblemOf("a1"));
        Assert.AreEqual((Lost, 0), Look());

        // Another reason is another matter.
        bench.Service.Instead["GET profiles"] = (401, FakeZernio.Error("unauthorized"));
        Assert.AreEqual((NoKey, 1), await StepAsync(16));
        bench.Service.Instead.Clear();
        Assert.AreEqual((Lost, 1), await StepAsync(16));

        // It is over: the clip has gone. The same again is a new one.
        bench.Service.Connected["a1"] = ("invented", null);
        Assert.AreEqual(("", 0), await StepAsync(16));
        bench.Service.Connected.Clear();
        bench.Accept(1);
        Assert.AreEqual((Lost, 1), await StepAsync(180));
    }

    /// <summary>In the closed hours nothing is sent, so only a new list can show that the user has done it; an old one cannot.</summary>
    [TestMethod]
    [DataRow(Lost)]
    [DataRow(NoKey)]
    public async Task Note10_ANewListOfAccountsEndsIt(string title)
    {
        known = [new("a1", "invented")]; // asked before the trouble
        bench.Accept(0);
        if (title == Lost)
            bench.Service.Connected.Clear();
        else
            bench.Service.Instead["GET profiles"] = (401, FakeZernio.Error("unauthorized"));
        Assert.AreEqual((title, 1), await StepAsync(2));
        Assert.AreEqual((title, 0), await StepAsync(60 * 12));
        Assert.IsNull(publisher.ProblemOf("a1"));
        if (title == Lost)
        {
            known = [new("a2", "invented_two")];
            Assert.AreEqual((title, 0), Look());
            known = [new("a1", "invented") { NeedsLogin = true }];
            Assert.AreEqual((title, 0), Look());
        }

        known = [new("a1", "invented")];
        Assert.AreEqual(("", 0), Look());
        Start();
        Assert.AreEqual(("", 0), Look());
    }

    /// <summary>After these answers the program goes on by itself; a refusal of one clip (SEND-2) does not hold the others.</summary>
    [TestMethod]
    [DataRow("GET profiles", 0, "")]
    [DataRow("GET accounts", 500, "code")]
    [DataRow("GET accounts", 429, "code")]
    [DataRow("POST media/uploads", 400, "code")]
    public async Task Note10_WhatIsRepeatedOrOnlyOfOneClipIsSilent(string call, int status, string code)
    {
        bench.Accept(0);
        bench.Service.RetryAfter = status == 429 ? "600" : null;
        bench.Service.Instead[call] = (status, FakeZernio.Error(code));
        for (var i = 0; i < 3; i++)
            Assert.AreEqual(("", 0), await StepAsync(20), publisher.ProblemOf("a1"));
    }

    [TestMethod]
    public async Task Note10_OrdinaryWaitingIsSilent()
    {
        bench.Accept(0);
        bench.Accept(1);
        Assert.AreEqual(("", 0), await StepAsync(0)); // the first minute
        Assert.AreEqual(("", 0), await StepAsync(2)); // one is sent
        Assert.AreEqual(("", 0), await StepAsync(2)); // it is out, the gap holds the other one
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
        bench.Set(s => s with { PerDay = 1 });
        Assert.AreEqual(("", 0), await StepAsync(150)); // the limit
        Assert.AreEqual(("", 0), await StepAsync(60 * 9)); // the hours
        bench.Paused = true;
        Assert.AreEqual(("", 0), await StepAsync(60 * 11));
        bench.Paused = false;
        using (File.Open(bench.Folder.Data.Clip(bench.Clips[1]), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.AreEqual(("", 0), await StepAsync(1));
        bench.Set(s => s with { On = false });
        File.Delete(bench.SecretFile);
        Assert.AreEqual(("", 0), await StepAsync(60 * 24 * 8)); // off, without a key, too old
    }

    /// <summary>A stop goes with «Продолжить»; the same reason after it is new. The common one is seen with the one of the account.</summary>
    [TestMethod]
    public async Task Note10_AStopGoesAndComesBack()
    {
        bench.Accept(0);
        bench.Service.Instead["POST posts"] = (403, FakeZernio.Error("forbidden"));
        Assert.AreEqual((OfAccount, 1), await StepAsync(2));
        await publisher.AllowAsync("a1");
        Assert.AreEqual(("", 0), Look());
        bench.Accept(1);
        Assert.AreEqual((OfAccount, 1), await StepAsync(125));
        File.Delete(bench.FilePath);
        Assert.AreEqual(($"{OfAll}|{OfAccount}", 1), await StepAsync(1));
        bench.Set(s => s with { On = false });
        Assert.AreEqual(("", 0), Look());
    }

    /// <summary>ONCE-5: until the answer, at every clip of its own; one without a file cannot be answered about.</summary>
    [TestMethod]
    public async Task Note10_AnUnclearClipWaitsForTheAnswer()
    {
        bench.Accept(0);
        bench.Service.Instead["POST posts"] = (500, "");
        Assert.AreEqual((Unclear, 1), await StepAsync(2));
        var affair = Overview.From(attention.Look()).Affairs.Single();
        Assert.AreEqual((AffairButton.Clip, bench.Clips[0]), (affair.Button, affair.ClipId));
        Assert.StartsWith("Аккаунт …a1, стример channel_one. ", affair.Text);
        known = [new("a1", "invented")];
        Assert.StartsWith("@invented, стример channel_one. ", Overview.From(attention.Look()).Affairs.Single().Text);
        bench.Accept(1);
        Assert.AreEqual(("Неясно, вышли ли клипы в TikTok: 2 клипа", 1), await StepAsync(125));
        await publisher.ResolveAsync(bench.Of(0)!.Id, isOut: true);
        Assert.AreEqual((Unclear, 0), Look());
        bench.Base.Connection.Execute("UPDATE clips SET file_deleted_at = $now WHERE id = $id", ("$now", bench.Base.Now()), ("$id", bench.Clips[1].ToString()));
        Assert.AreEqual(("", 0), Look());
    }

    /// <summary>The key is one for all the accounts, a lost account is a matter of its own.</summary>
    [TestMethod]
    public async Task Note10_TwoAccounts()
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true, FromHour = 14 }, "a2");
        bench.Accept(0);
        bench.Accept(2);
        bench.Service.Instead["GET profiles"] = (401, FakeZernio.Error("unauthorized"));
        Assert.AreEqual((NoKey, 1), await StepAsync(2));
        Assert.AreEqual((NoKey, 0), await StepAsync(125), "the other one has come to the same");
        Assert.AreEqual(2, attention.Look().Publish!.Told.Count(m => m.StartsWith("publish Key ", StringComparison.Ordinal)));
        bench.Service.Instead.Clear();
        bench.Service.Connected.Clear();
        Assert.AreEqual(($"{Lost}|{Lost}", 1), await StepAsync(16));
        bench.Service.Connected["a1"] = ("invented", null);
        Assert.AreEqual((Lost, 0), await StepAsync(16));
    }

    /// <summary>The question about a clip that has gone is refused; nothing else waits.</summary>
    [TestMethod]
    public async Task Note10_ARefusedQuestionIsOneSoundToo()
    {
        bench.Accept(0);
        Assert.AreEqual(("", 0), await StepAsync(2));
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
        bench.Service.Instead["GET posts/post1"] = (401, FakeZernio.Error("unauthorized"));
        Assert.AreEqual((NoKey, 1), await StepAsync(1));
        Start();
        Assert.AreEqual((NoKey, 0), Look(), "a restart, the publisher has not looked yet");
        bench.Service.Instead["GET posts/post1"] = (0, "");
        Assert.AreEqual((NoKey, 0), await StepAsync(1), "no network");
        bench.Service.Instead["GET posts/post1"] = (401, FakeZernio.Error("unauthorized"));
        Assert.AreEqual((NoKey, 0), await StepAsync(1));
        bench.Service.Instead.Clear();
        Assert.AreEqual(("", 0), await StepAsync(1));
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
    }

    /// <summary>402 or 403 to the questions alone does not hold the queue, so it is not said that the clips do not go; told when it does not pass with the hour of TIME-4, once for all the sendings.</summary>
    [TestMethod]
    [DataRow(402, "payment_required")]
    [DataRow(403, "forbidden")]
    public async Task Note10_DeniedQuestionsAreOneMatterWhileTheClipsGo(int status, string code)
    {
        bench.Set(s => s with { GapMinutes = 90 });
        bench.Accept(0);
        Assert.AreEqual(("", 0), await StepAsync(2));
        bench.Service.Instead["GET posts/post1"] = bench.Service.Instead["DELETE posts/post1"] = (status, FakeZernio.Error(code));
        Assert.AreEqual(("", 0), await StepAsync(30));
        Assert.AreEqual((NoAnswer, 1), await StepAsync(35));
        Assert.DoesNotContain("В очереди", Overview.From(attention.Look()).Affairs.Single().Text);
        bench.Accept(1);
        for (var i = 0; i < 5; i++)
            Assert.AreEqual((NoAnswer, 0), await StepAsync(25));
        Assert.AreEqual(2, bench.Service.Posts.Count());
        Start();
        Assert.AreEqual((NoAnswer, 0), Look(), "a restart, the publisher has not looked yet");
        bench.Service.Instead.Clear();
        Assert.AreEqual(ReleaseState.Sent, bench.Of(0)!.State);
        Assert.AreEqual(("", 0), await StepAsync(1));
    }

    /// <summary>TikTok is asked last: what stood before it is over, whatever it answers.</summary>
    [TestMethod]
    [DataRow("GET accounts", 200, """{"data": []}""", Lost)]
    [DataRow("GET profiles", 401, "", NoKey)]
    [DataRow("POST media/uploads", 403, "", Denied)]
    public async Task Note10_ALaterAnswerEndsIt(string call, int status, string body, string title)
    {
        bench.Accept(0);
        bench.Service.Instead[call] = (status, body == "" ? FakeZernio.Error("code") : body);
        Assert.AreEqual((title, 1), await StepAsync(2));
        bench.Service.Instead.Clear();
        bench.Service.Instead["POST posts/validations"] = (200, """{"valid": true, "issues": [], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": false}}]}""");
        Assert.AreEqual(("", 0), await StepAsync(16), publisher.ProblemOf("a1"));
        Assert.AreEqual(("", 0), await StepAsync(1));
    }

    /// <summary>The plan is enough for the first account and not for the second one: that the first has sent solves nothing for the other.</summary>
    [TestMethod]
    public async Task Note10_ThePlanOfOneAccountStaysWhileAnotherSends()
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Accept(0);
        bench.Accept(2);
        bench.Service.Instead["POST media/uploads"] = (402, FakeZernio.Error("payment_required"));
        Assert.AreEqual((Plan, 1), await StepAsync(2));
        bench.Service.Instead.Clear();
        bench.Set(s => s with { FromHour = 20 }, "a2");
        Assert.AreEqual((Plan, 0), await StepAsync(16));
        Assert.AreEqual("a1", string.Join(',', bench.PostedTo));
        bench.Service.Instead["POST media/uploads"] = (402, FakeZernio.Error("payment_required"));
        bench.Set(s => s with { FromHour = 10 }, "a2");
        Assert.AreEqual((Plan, 0), await StepAsync(16), "the second one is refused again");
        bench.Paused = true;
        Assert.AreEqual((Plan, 0), await StepAsync(1));
        Assert.IsNull(publisher.ProblemOf("a2"));
        bench.Paused = false;
        Start();
        Assert.AreEqual((Plan, 0), Look(), "a restart, the publisher has not looked yet");
        Assert.AreEqual((Plan, 0), await StepAsync(60 * 11), "the hours are closed");
        bench.Service.Instead.Clear();
        Assert.AreEqual(("", 0), await StepAsync(60 * 12));
        Assert.AreEqual("a1,a2", string.Join(',', bench.PostedTo));
    }

    /// <summary>ACC-7: connected under a new number. It is not solved until the user has chosen it, and the words say so.</summary>
    [TestMethod]
    public async Task Note10_ANewNumberOfTheAccount()
    {
        bench.Accept(0);
        bench.Service.Connected.Clear();
        Assert.AreEqual((Lost, 1), await StepAsync(2));
        bench.Service.Connected["a9"] = ("invented", null);
        known = [new("a9", "invented")];
        Assert.AreEqual((Lost, 0), await StepAsync(16));
        var text = Overview.From(attention.Look()).Affairs.Single().Text;
        Assert.Contains("выберите новый стримеру и включите. Клипы из очереди тогда останутся принятыми", text);
        Assert.DoesNotContain("Дальше программа продолжит сама", text);
    }

    /// <summary>The streamer of the clip, and not the one whose clips go to the account now.</summary>
    [TestMethod]
    public async Task Note10_AnUnclearClipNamesItsOwnStreamer()
    {
        bench.Accept(0);
        bench.Service.Instead["POST posts"] = (500, "");
        Assert.AreEqual((Unclear, 1), await StepAsync(2));
        PublishSettings.Choose(bench.Base, bench.Channel, null);
        bench.AddChannel("a1");
        Assert.StartsWith("Аккаунт …a1, стример channel_one. ", Overview.From(attention.Look()).Affairs.Single().Text);
    }

    /// <summary>A return to a copy stops publishing always; who never used it is not told.</summary>
    [TestMethod]
    public void Note10_WhoDoesNotPublishHearsNothing()
    {
        bench.Set(s => s with { On = false });
        PublishSettings.Stop(bench.Base.Connection, null, "База вернулась к копии. Проверьте настройки публикации");
        Assert.AreEqual(("", 0), Look());
        bench.Set(s => s with { On = true });
        Assert.AreEqual((OfAll, 1), Look());
    }

    [TestMethod]
    public void Note10_WithoutAKeyOnlyIfSomethingWaits()
    {
        File.Delete(bench.SecretFile);
        Assert.AreEqual(("", 0), Look());
        bench.Accept(0);
        Assert.AreEqual(("Клипы не уходят в TikTok: нет ключа Zernio", 1), Look());
        Assert.AreEqual(("Клипы не уходят в TikTok: нет ключа Zernio", 0), Look());
    }

    /// <summary>The key is whole, only its folder is not seen: it must not be said that there is no key.</summary>
    [TestMethod]
    public void Note10_WithoutTheFolderOfTheKeys()
    {
        bench.Accept(0);
        var folder = Path.GetDirectoryName(bench.SecretFile)!;
        Directory.Move(folder, folder + "-away");
        try
        {
            Assert.AreEqual(("Клипы не уходят в TikTok: не найдена папка ключей", 1), Look());
        }
        finally
        {
            Directory.Move(folder + "-away", folder);
        }

        Assert.AreEqual(("", 0), Look());
    }
}
