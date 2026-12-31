using System.Net;
using System.Text;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Pipeline;
using ClipForge.Engine.Tests.Processes;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>SET-6 with made-up keys and answers, without the network. After every test the key is looked for where it must not be.</summary>
[TestClass]
public sealed class TwitchLinkTests
{
    private const string Good = "bait-good", Other = "bait-other", Bad = "bait-bad", Token = "bait-token";

    private readonly TestFolder folder = new();
    private readonly CancellationTokenSource stop = new();
    private readonly List<string> asked = []; // the secrets the token was asked for
    private readonly List<string> seen = []; // what may be seen: addresses, exceptions, states
    private readonly List<TechLog> logs = [];
    private Func<HttpRequestMessage, string, HttpResponseMessage?> twitch = (_, _) => null; // null: the ordinary answer
    private Func<byte[], byte[]>? protect;
    private int sent, tokens;

    private string Secrets => Path.Combine(folder.Data.Root, "keys");
    private string Open => Path.Combine(Secrets, "twitch.json");
    private string Copy => Path.Combine(Secrets, "twitch.key");
    private string Part => Path.Combine(Secrets, "twitch.part.key");

    [TestInitialize]
    public void Start() => Directory.CreateDirectory(Secrets);

    [TestCleanup]
    public void Cleanup()
    {
        logs.ForEach(l => l.Dispose());
        seen.AddRange(Directory.GetFiles(folder.Data.Logs).Select(File.ReadAllText));
        folder.Dispose();
        Assert.DoesNotContain("bait", string.Join('\n', seen), StringComparison.OrdinalIgnoreCase);
    }

    private TwitchLink Link(string? secrets = null)
    {
        logs.Add(TechLog.Daily(folder.Data.Logs, folder.Clock));
        return new(new Surroundings { Secrets = secrets ?? Secrets, Clock = folder.Clock, Network = () => new Fake(Answer) }, logs[^1], stop.Token, protect);
    }

    private HttpResponseMessage Answer(HttpRequestMessage request, string body)
    {
        sent++;
        seen.Add(request.RequestUri!.ToString());
        var isLogin = request.RequestUri.AbsoluteUri == "https://id.twitch.tv/oauth2/token";
        var secret = body.Split("client_secret=")[^1].Split('&')[0];
        if (isLogin)
        {
            Assert.AreEqual((HttpMethod.Post, $"client_id=bait-id&client_secret={secret}&grant_type=client_credentials"), (request.Method, body));
            asked.Add(secret);
        }

        if (twitch(request, body) is { } other)
            return other;
        if (isLogin)
            return secret == Bad ? Refusal() : Json(200, $$"""{"access_token": "{{Token}}{{++tokens}}", "expires_in": 5000000, "token_type": "bearer"}""");
        Assert.AreEqual("https://api.twitch.tv/helix/streams?user_id=1", request.RequestUri.AbsoluteUri);
        Assert.AreEqual("bait-id", request.Headers.GetValues("Client-Id").Single());
        return request.Headers.Authorization?.ToString() == $"Bearer {Token}{tokens}" ? Json(200, """{"data": [{"id": "7"}]}""") : Json(401, """{"message": "Invalid OAuth token"}""");
    }

    /// <summary>An answer with the time of Twitch, which is right.</summary>
    private HttpResponseMessage Dated(int status, params (string Name, long Value)[] headers)
    {
        var answer = Json(status, """{"data": []}""", headers);
        answer.Headers.Date = folder.Clock.Time;
        return answer;
    }

    private static HttpResponseMessage Json(int status, string body, params (string Name, long Value)[] headers)
    {
        var answer = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
            answer.Headers.Add(name, $"{value}");
        return answer;
    }

    private static HttpResponseMessage Refusal() => Json(403, """{"status": 403, "message": "invalid client secret"}""");

    private void Put(string secret) => File.WriteAllText(Open, $$"""{"client_id": "bait-id", "client_secret": "{{secret}}"}""");

    /// <summary>A copy of the good key as the program makes it, and no open file.</summary>
    private async Task MakeCopyAsync()
    {
        Put(Good);
        using var link = Link();
        await link.LookAsync(false);
        Assert.IsTrue(File.Exists(Copy));
        File.Delete(Open);
        asked.Clear();
    }

    private async Task<TwitchBlock> LookAsync(TwitchLink link, KeyFile file, KeyCopy copy, bool again = false, bool offline = false)
    {
        await link.LookAsync(again);
        seen.Add($"{link.State} {TwitchBlock.From(link.State)}");
        Assert.AreEqual((file, copy, offline), (link.State!.File, link.State.Copy, link.State.Check != CheckResult.Good));
        return TwitchBlock.From(link.State);
    }

    private void Minute() => folder.Clock.Time += TimeSpan.FromMinutes(1);

    private void Asked(params string[] secrets)
    {
        CollectionAssert.AreEqual(secrets, asked);
        asked.Clear();
    }

    [TestMethod]
    [DataRow(KeyFile.None, KeyCopy.Works, "Связь есть.", null, false, null)]
    [DataRow(KeyFile.NotChecked, KeyCopy.Works, "Новый файл twitch.json ещё не проверен. Не удаляйте его.", null, false, null)]
    [DataRow(KeyFile.NotChecked, KeyCopy.None, "Новый файл twitch.json ещё не проверен. Не удаляйте его.", null, false, null)]
    [DataRow(KeyFile.NotChecked, KeyCopy.Rejected, "Новый файл twitch.json ещё не проверен. Не удаляйте его.", null, false, null)]
    [DataRow(KeyFile.Accepted, KeyCopy.Works, "Ключ Twitch зашифрован. Удалите открытый файл twitch.json насовсем (Shift+Delete): из корзины ключ можно достать.",
        "Удалите насовсем открытый файл с ключом Twitch", false, null)]
    [DataRow(KeyFile.Accepted, KeyCopy.NotSaved, "Ключ не удалось зашифровать, он лежит открытым.", "Ключ Twitch лежит открытым", false, null)]
    [DataRow(KeyFile.Rejected, KeyCopy.Works, "Twitch не принял новый ключ. Работает прежний.", "Новый ключ Twitch не подошёл", false, null)]
    [DataRow(KeyFile.Unreadable, KeyCopy.Works, "Файл twitch.json не читается: нужны поля client_id и client_secret. Работает прежний ключ.",
        "Новый ключ Twitch не подошёл", false, null)]
    [DataRow(KeyFile.None, KeyCopy.Rejected, Refused, "Twitch не принял ключ", true, "Новые стримы не видны: Twitch не принял ключ")]
    [DataRow(KeyFile.Rejected, KeyCopy.Rejected, Refused, "Twitch не принял ключ", true, "Новые стримы не видны: Twitch не принял ключ")]
    [DataRow(KeyFile.Unreadable, KeyCopy.Rejected, Refused, "Twitch не принял ключ", true, "Новые стримы не видны: Twitch не принял ключ")]
    [DataRow(KeyFile.Rejected, KeyCopy.None, Refused, "Twitch не принял ключ", true, "Новые стримы не видны: Twitch не принял ключ")]
    [DataRow(KeyFile.Unreadable, KeyCopy.None, "Файл twitch.json не читается: нужны поля client_id и client_secret.", "Не найден ключ Twitch", true,
        "Новые стримы не видны: нет ключа Twitch")]
    [DataRow(KeyFile.None, KeyCopy.None, "Ключ Twitch не найден. Положите в эту папку файл twitch.json с полями client_id и client_secret.", "Не найден ключ Twitch", true,
        "Новые стримы не видны: нет ключа Twitch")]
    public void Set6_EveryRowHasItsWords(KeyFile file, KeyCopy copy, string words, string? affair, bool stops, string? heading)
    {
        Directory.CreateDirectory(folder.Data.Logs);
        var block = TwitchBlock.From(new(file, copy, SecretsFolder.There, "folder"));
        Assert.AreEqual((words, affair, stops, heading, "folder"), ($"{block.Title} {block.Below}".Trim(), block.Affair, block.Stops, block.Heading, block.Folder));
        var offline = TwitchBlock.From(new(file, copy, SecretsFolder.There, "folder", Check: CheckResult.NoConnection));
        Assert.Contains("Нет связи с Twitch. Проверим снова через минуту.", $"{offline.Title} {offline.Below} {offline.Connection}");
        Assert.DoesNotContain("Связь есть", offline.Title);
        Assert.AreEqual((affair, heading), (offline.Affair, offline.Heading));
        var failed = TwitchBlock.From(new(file, copy, SecretsFolder.There, "folder", Check: CheckResult.Failed));
        Assert.Contains("Проверить каналы не получилось. Проверим снова через минуту.", $"{failed.Title} {failed.Below} {failed.Connection}");
        Assert.DoesNotContain("вязь", $"{failed.Title} {failed.Connection}");
    }

    private const string Refused = "Twitch не принял ключ Если файл twitch.json на месте, проверьте, нет ли в нём опечатки. Опечатки нет или файл удалён — "
        + "создайте новый секрет на dev.twitch.tv и положите файл целиком, с обоими полями: client_id и client_secret.";

    [TestMethod]
    public async Task Set6_TheFileIsEncryptedAndThenNotNeeded()
    {
        Put(Good);
        var link = Link();
        Assert.IsNull(link.State);
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
        Assert.DoesNotContain("bait", Encoding.UTF8.GetString(File.ReadAllBytes(Copy)));
        Assert.AreEqual(0, File.ReadAllBytes(Copy)[40] & 4); // the flags of DPAPI: not CRYPTPROTECT_LOCAL_MACHINE, which any user of the PC can open
        CollectionAssert.AreEquivalent(new[] { Open, Copy }, Directory.GetFiles(Secrets)); // the open file is not deleted by the program

        // The request to delete lives through a restart, without connection too.
        var second = Link();
        twitch = (_, _) => throw new HttpRequestException("down");
        await LookAsync(second, KeyFile.Accepted, KeyCopy.Works, offline: true);
        twitch = (_, _) => null;
        File.Delete(Open);
        await LookAsync(second, KeyFile.None, KeyCopy.Works);
        Asked(Good, Good, Good);
        await LookAsync(second, KeyFile.None, KeyCopy.Works);
        Asked(); // nothing new: Twitch is left alone

        await LookAsync(Link(), KeyFile.None, KeyCopy.Works);
        Asked(Good);
    }

    [TestMethod]
    [DataRow("write")]
    [DataRow("read back")]
    [DataRow("put in place")]
    public async Task Set6_ACopyThatIsNotSaved(string where)
    {
        await MakeCopyAsync();
        var before = File.ReadAllBytes(Copy);
        FileStream? held = null;
        Break();
        Put(Other);
        var link = Link();
        await LookAsync(link, KeyFile.Accepted, KeyCopy.NotSaved);
        Asked(Other);
        Assert.AreEqual(1, (await link.GetAsync("streams?user_id=1", default)).GetProperty("data").GetArrayLength()); // works with the file
        Mend();
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Copy));
        Assert.IsFalse(File.Exists(Part));

        await LookAsync(link, KeyFile.Accepted, KeyCopy.NotSaved); // not by itself
        if (where != "read back")
        {
            await LookAsync(link, KeyFile.Accepted, KeyCopy.Works, again: true);
            File.WriteAllBytes(Copy, before);
        }

        await LookAsync(Link(), KeyFile.Accepted, KeyCopy.Works); // the next start tries by itself
        CollectionAssert.AreNotEqual(before, File.ReadAllBytes(Copy));

        void Break()
        {
            if (where == "write")
                Directory.CreateDirectory(Part);
            else if (where == "read back")
                protect = open => [.. open.Reverse()];
            else
                held = new FileStream(Copy, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        void Mend()
        {
            held?.Dispose();
            protect = null;
            if (Directory.Exists(Part))
                Directory.Delete(Part);
        }
    }

    [TestMethod]
    public async Task Set6_WithoutAFormerCopyTheFileWorks()
    {
        Directory.CreateDirectory(Part);
        Put(Good);
        var link = Link();
        await LookAsync(link, KeyFile.Accepted, KeyCopy.NotSaved);
        await link.GetAsync("streams?user_id=1", default);
        File.Delete(Open);
        await LookAsync(link, KeyFile.None, KeyCopy.None);
        await NoAnswerAsync(link, null);
    }

    [TestMethod]
    [DataRow(Other, KeyFile.Accepted, KeyCopy.Works)]
    [DataRow(Bad, KeyFile.Rejected, KeyCopy.Rejected)]
    public async Task Set6_TheCopyIsRejectedAndTheFileIsTriedOnce(string secret, KeyFile file, KeyCopy copy)
    {
        await MakeCopyAsync();
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        asked.Clear();
        Put(secret); // not read yet
        twitch = (_, body) => body.Contains(Good) ? Refusal() : null;
        tokens++; // the token in hand is no longer good
        if (file == KeyFile.Accepted)
            await link.GetAsync("streams?user_id=1", default);
        else
            await NoAnswerAsync(link, null);
        CollectionAssert.Contains(asked, secret);
        await LookAsync(link, file, copy);
        await LookAsync(link, file, copy);
        Assert.AreEqual(1, asked.Count(a => a == secret));
    }

    [TestMethod]
    public async Task Set6_AFileThatWorksIsRejectedAndTheFormerCopyIsTried()
    {
        await MakeCopyAsync();
        Directory.CreateDirectory(Part);
        Put(Other);
        var link = Link();
        await LookAsync(link, KeyFile.Accepted, KeyCopy.NotSaved);
        twitch = (_, body) => body.Contains(Other) ? Refusal() : null;
        tokens++;
        await link.GetAsync("streams?user_id=1", default);
        await LookAsync(link, KeyFile.Rejected, KeyCopy.Works);
        Asked(Other, Other, Good);
    }

    [TestMethod]
    public async Task Set6_ANewFileIsReadWithoutTheButton()
    {
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.None);
        Put(Good);
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works); // no key at all, less than a minute later
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
        Asked(Good);

        // Changed while the request to delete it hangs: the request goes at once and comes back with the new copy.
        var before = File.ReadAllBytes(Copy);
        KeyState? during = null;
        Put(Other);
        twitch = (_, _) =>
        {
            during = link.State;
            throw new HttpRequestException("down");
        };
        Assert.IsNull((await LookAsync(link, KeyFile.NotChecked, KeyCopy.Works, offline: true)).Affair);
        Assert.AreEqual((KeyFile.NotChecked, KeyCopy.Works), (during!.File, during.Copy));
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Copy));
        await LookAsync(link, KeyFile.NotChecked, KeyCopy.Works, offline: true);
        Asked(Other); // the pause has not passed
        twitch = (_, body) => body.Contains(Other) ? throw new HttpRequestException("down") : null;
        await link.GetAsync("streams?user_id=1", default); // the former key works meanwhile
        tokens++;
        await link.GetAsync("streams?user_id=1", default); // and gets a new token without waiting
        Asked(Other, Good);
        twitch = (_, _) => null;
        Minute();
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
        Asked(Other);
        CollectionAssert.AreNotEqual(before, File.ReadAllBytes(Copy));
    }

    [TestMethod]
    public async Task Set6_ARejectedKeyIsNotAskedAgain()
    {
        await MakeCopyAsync();
        Put(Bad);
        var link = Link();
        await LookAsync(link, KeyFile.Rejected, KeyCopy.Works);
        Asked(Bad, Good);
        for (var i = 0; i < 60; i++, Minute())
            await LookAsync(link, KeyFile.Rejected, KeyCopy.Works);
        Asked();
        await LookAsync(link, KeyFile.Rejected, KeyCopy.Works, again: true);
        Asked(Bad, Good);
        File.Delete(Open);
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        Put(Bad);
        await LookAsync(link, KeyFile.Rejected, KeyCopy.Works);
        Asked(Bad); // a new file
        await LookAsync(Link(), KeyFile.Rejected, KeyCopy.Works);
        Asked(Bad, Good); // a restart

        File.Delete(Copy);
        await LookAsync(link, KeyFile.Rejected, KeyCopy.None);
        await NoAnswerAsync(link, null);
        Asked();
    }

    [TestMethod]
    public async Task Set6_ARejectedCopyIsNotAskedAgain()
    {
        await MakeCopyAsync();
        twitch = (_, _) => Refusal();
        var link = Link();
        for (var i = 0; i < 60; i++, Minute())
            await LookAsync(link, KeyFile.None, KeyCopy.Rejected);
        Asked(Good);
        await LookAsync(link, KeyFile.None, KeyCopy.Rejected, again: true);
        Asked(Good); // the button
        Put(Good); // a new file with the same key: asked once
        await LookAsync(link, KeyFile.Rejected, KeyCopy.Rejected);
        await LookAsync(link, KeyFile.Rejected, KeyCopy.Rejected);
        Asked(Good);
        File.Delete(Open);
        await LookAsync(link, KeyFile.None, KeyCopy.Rejected);
        twitch = (_, _) => null;
        Put(Good);
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
        Asked(Good);
    }

    [TestMethod]
    [DataRow("no answer")]
    [DataRow("timeout")]
    [DataRow("429")]
    [DataRow("500")]
    [DataRow("503")]
    [DataRow("not JSON")]
    [DataRow("403 of somebody else")]
    [DataRow("400 about something else")]
    [DataRow("no token")]
    [DataRow("a list")]
    public async Task Set6_AFailureIsNotARefusal(string what)
    {
        await MakeCopyAsync();
        var before = File.ReadAllBytes(Copy);
        Put(Other);
        twitch = (_, _) => what switch
        {
            "no answer" => throw new HttpRequestException("down"),
            "timeout" => throw new TaskCanceledException(),
            "429" => Json(429, """{"message": "Too Many Requests"}"""),
            "500" => Json(500, """{"message": "invalid client secret"}"""),
            "503" => Json(503, ""),
            "not JSON" => Json(200, "<html>"),
            "403 of somebody else" => Json(403, "<html>invalid client</html>"),
            "400 about something else" => Json(400, """{"message": "missing grant type"}"""),
            "no token" => Json(200, """{"token_type": "bearer"}"""),
            _ => Json(200, "[]"),
        };
        var link = Link();
        await LookAsync(link, KeyFile.NotChecked, KeyCopy.Works, offline: true);
        Assert.AreEqual(what is "no answer" or "timeout" ? CheckResult.NoConnection : CheckResult.Failed, link.State!.Check); // OVR-1
        CollectionAssert.AreEqual(before, File.ReadAllBytes(Copy));
        await NoAnswerAsync(link);
        var tried = sent;
        await LookAsync(link, KeyFile.NotChecked, KeyCopy.Works, offline: true);
        Assert.AreEqual(tried, sent); // the settings were opened again: the pause has not passed
        twitch = (_, _) => null;
        Minute();
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
    }

    [TestMethod]
    public async Task Rule3_AfterTheLimitNothingIsSentUntilItsEnd()
    {
        await MakeCopyAsync();
        var link = Link();
        long In(int seconds) => folder.Clock.Time.ToUnixTimeSeconds() + seconds;
        await LookAsync(link, KeyFile.None, KeyCopy.Works);

        twitch = (_, _) => Dated(200, ("Ratelimit-Remaining", 0), ("Ratelimit-Reset", In(40)));
        await link.GetAsync("streams?user_id=1", default); // the last one that was allowed
        await QuietAsync(39);
        twitch = (_, _) => Dated(429, ("Ratelimit-Remaining", 0), ("Ratelimit-Reset", In(90)));
        await NoAnswerAsync(link, 429);
        await QuietAsync(89);
        twitch = (_, _) => Dated(429, ("Ratelimit-Reset", In(1_000_000))); // absurd
        await NoAnswerAsync(link, 429);
        await QuietAsync(119);
        twitch = (_, _) => Dated(429, ("Ratelimit-Reset", In(-5)));
        await NoAnswerAsync(link, 429);
        await QuietAsync(59);
        twitch = (_, _) => Json(429, "{}", ("Ratelimit-Reset", In(5))); // without the time of Twitch it means nothing
        await NoAnswerAsync(link, 429);
        await QuietAsync(59);
        twitch = (_, _) => Json(200, """{"data": []}""", ("Ratelimit-Remaining", 799), ("Ratelimit-Reset", In(1)));
        await link.GetAsync("streams?user_id=1", default);
        await link.GetAsync("streams?user_id=1", default);

        async Task QuietAsync(int seconds)
        {
            var before = sent;
            folder.Clock.Time += TimeSpan.FromSeconds(seconds);
            await NoAnswerAsync(link, 429);
            await link.LookAsync(again: true); // the button does not go round the limit
            Assert.AreEqual(before, sent);
            folder.Clock.Time += TimeSpan.FromSeconds(1);
            twitch = (_, _) => null;
            await LookAsync(link, KeyFile.None, KeyCopy.Works, again: true);
        }
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(-5)]
    public async Task Rule3_TheClockOfThePcIsWrongAtTheLimit(int minutes)
    {
        await MakeCopyAsync();
        folder.Clock.Wrong = TimeSpan.FromMinutes(minutes);
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        twitch = (_, _) => Dated(429, ("Ratelimit-Reset", folder.Clock.Time.ToUnixTimeSeconds() + 50));
        await NoAnswerAsync(link, 429);
        twitch = (_, _) => null;
        var before = sent;
        folder.Clock.Time += TimeSpan.FromSeconds(49);
        await NoAnswerAsync(link, 429);
        Assert.AreEqual(before, sent);
        folder.Clock.Time += TimeSpan.FromSeconds(1);
        await link.GetAsync("streams?user_id=1", default);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rule3_TheClockIsSetBackDuringThePause(bool limit)
    {
        await MakeCopyAsync();
        twitch = (_, _) => limit ? Json(429, "{}") : throw new HttpRequestException("down");
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.Works, offline: true);
        Asked(Good);
        twitch = (_, _) => null;
        folder.Clock.Wrong = TimeSpan.FromHours(-3);
        await LookAsync(link, KeyFile.None, KeyCopy.Works, offline: true);
        Asked();
        Minute();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        Asked(Good);
    }

    /// <summary>"We will check again in a minute" is kept when the file that was not checked is no longer there.</summary>
    [TestMethod]
    public async Task Set6_AFileComesAndGoesWithoutConnection()
    {
        await MakeCopyAsync();
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        twitch = (_, _) => throw new HttpRequestException("down");
        Put(Other);
        await LookAsync(link, KeyFile.NotChecked, KeyCopy.Works, offline: true);
        File.Delete(Open);
        await LookAsync(link, KeyFile.None, KeyCopy.Works, offline: true); // still down, and it is known, not guessed
        Asked(Good, Other, Good);
        twitch = (_, _) => null;
        Minute();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        Minute();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        Asked(Good);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Set6_TheButtonKeepsTheTokenUntilThereIsANewOne(bool isCopy)
    {
        if (isCopy)
            await MakeCopyAsync();
        else
        {
            Put(Good);
            Directory.CreateDirectory(Part); // the copy is not saved: works with the file
        }

        var link = Link();
        var (file, copy) = isCopy ? (KeyFile.None, KeyCopy.Works) : (KeyFile.NotChecked, KeyCopy.None);
        await link.LookAsync(false);
        twitch = (request, _) => request.Method == HttpMethod.Post ? Json(503, "bait") : null;
        await LookAsync(link, file, copy, again: true, offline: true);
        await link.GetAsync("streams?user_id=1", default);
        Assert.AreEqual(1, tokens - (isCopy ? 1 : 0));

        twitch = (_, _) => null;
        await link.LookAsync(true); // a new one is taken
        await link.GetAsync("streams?user_id=1", default);
        Assert.AreEqual(2, tokens - (isCopy ? 1 : 0));
        twitch = (_, _) => Refusal();
        await link.LookAsync(true);
        await NoAnswerAsync(link, null); // refused: the old one is not used any more
    }

    [TestMethod]
    [DataRow(503, "503")]
    [DataRow(403, "403")]
    [DataRow(0, "no answer")]
    public async Task Set6_TheStatusIsInTheLog(int status, string words)
    {
        await MakeCopyAsync();
        twitch = (_, _) => status switch
        {
            0 => throw new HttpRequestException("bait"),
            403 => Json(403, """{"message": "invalid client secret bait"}"""),
            _ => Json(status, """{"message": "bait"}"""),
        };
        await Link().LookAsync(false);
        logs.ForEach(l => l.Dispose());
        Assert.Contains($"no token. Twitch: {words}", string.Join('\n', Directory.GetFiles(folder.Data.Logs).Select(File.ReadAllText)));
    }

    [TestMethod]
    public async Task Set6_AnExpiredTokenIsReplaced()
    {
        await MakeCopyAsync();
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        tokens++;
        await link.GetAsync("streams?user_id=1", default);
        Asked(Good, Good);
        await LookAsync(link, KeyFile.None, KeyCopy.Works);

        twitch = (request, _) => request.Method == HttpMethod.Get ? Json(401, """{"message": "invalid client"}""") : null; // a new one does not help: asked once, not for ever
        await NoAnswerAsync(link, 401);
        Asked(Good);
        await LookAsync(link, KeyFile.None, KeyCopy.Works, offline: true);
        twitch = (_, _) => null;
        await link.GetAsync("streams?user_id=1", default);
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
    }

    [TestMethod]
    [DataRow("garbage")]
    [DataRow("cut")]
    [DataRow("another user")]
    [DataRow("empty")]
    public async Task Set6_ACopyThatDoesNotOpenIsNone(string what)
    {
        await MakeCopyAsync();
        var bytes = File.ReadAllBytes(Copy);
        switch (what)
        {
            case "garbage": bytes = [1, 2, 3]; break;
            case "cut": bytes = bytes[..(bytes.Length / 2)]; break;
            case "empty": bytes = []; break;
            default: bytes[24] ^= 1; break; // the number of the key of the user: Windows does not have such a one, as with another user
        }

        File.WriteAllBytes(Copy, bytes);
        await LookAsync(Link(), KeyFile.None, KeyCopy.None);
        Asked();
        Put(Bad);
        await LookAsync(Link(), KeyFile.Rejected, KeyCopy.None);
        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(Copy)); // a key that was not accepted does not touch it
        Put(Good);
        await LookAsync(Link(), KeyFile.Accepted, KeyCopy.Works);
        File.Delete(Open);
        await LookAsync(Link(), KeyFile.None, KeyCopy.Works);
    }

    [TestMethod]
    public async Task Set6_KilledInTheMiddleOfTheCopy()
    {
        await MakeCopyAsync();
        var before = File.ReadAllBytes(Copy);
        File.WriteAllBytes(Part, before[..50]);
        await LookAsync(Link(), KeyFile.None, KeyCopy.Works); // the former one works
        Put(Other);
        await LookAsync(Link(), KeyFile.Accepted, KeyCopy.Works);
        Assert.IsFalse(File.Exists(Part));
        CollectionAssert.AreNotEqual(before, File.ReadAllBytes(Copy));
    }

    /// <summary>Another program holds the copy for a moment: the key is not lost. It is gone while the open file is there: a new one is made.</summary>
    [TestMethod]
    public async Task Set6_TheCopyIsHeldOrGone()
    {
        await MakeCopyAsync();
        var link = Link();
        await LookAsync(link, KeyFile.None, KeyCopy.Works);
        using (new FileStream(Copy, FileMode.Open, FileAccess.Read, FileShare.None))
            await LookAsync(link, KeyFile.None, KeyCopy.Works);
        Put(Good);
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
        File.Delete(Copy);
        Minute();
        await LookAsync(link, KeyFile.Accepted, KeyCopy.Works);
        Assert.IsTrue(File.Exists(Copy));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("")]
    [DataRow("bait")]
    [DataRow("[]")]
    [DataRow("""{"client_id": "bait-id"}""")]
    [DataRow("""{"client_id": "bait-id", "client_secret": " "}""")]
    [DataRow("""{"client_id": "bait-id", "client_secret": 1}""")]
    [DataRow("""{"client_id": "bait-id", "client_secret": null}""")]
    public async Task Set6_AFileThatIsNotRead(string text)
    {
        File.WriteAllText(Open, text);
        await LookAsync(Link(), KeyFile.Unreadable, KeyCopy.None);
        Asked();
        File.Delete(Open);
        await MakeCopyAsync();
        File.WriteAllText(Open, text);
        await LookAsync(Link(), KeyFile.Unreadable, KeyCopy.Works);
        twitch = (_, _) => Refusal();
        await LookAsync(Link(), KeyFile.Unreadable, KeyCopy.Rejected);
        Asked(Good, Good);
    }

    [TestMethod]
    public async Task Set6_SpacesAndTheMarkOfNotepadDoNotMatter()
    {
        File.WriteAllText(Open, $$"""{"client_id": " bait-id", "client_secret": "{{Good}}\n", "more": 1}""", new UTF8Encoding(true));
        await LookAsync(Link(), KeyFile.Accepted, KeyCopy.Works);
        Asked(Good);
        using (new FileStream(Open, FileMode.Open, FileAccess.Read, FileShare.None))
            await LookAsync(Link(), KeyFile.Unreadable, KeyCopy.Works);
    }

    [TestMethod]
    public async Task Set6_NoFolder()
    {
        foreach (var value in new[] { "", " ", "keys" })
        {
            var link = Link(value);
            await link.RunAsync().WaitAsync(TimeSpan.FromSeconds(30)); // nothing to wait for before a restart
            Assert.AreEqual(new KeyState(KeyFile.None, KeyCopy.None, SecretsFolder.NotSet), link.State);
        }

        Same("Не задана папка секретов. Нужна переменная Windows CLIPFORGE_SECRETS. Задайте её и запустите ClipForge заново.", TwitchBlock.From(new(default, default, SecretsFolder.NotSet)));

        Put(Good);
        var late = Link();
        await LookAsync(late, KeyFile.Accepted, KeyCopy.Works);
        Directory.Move(Secrets, Secrets + "-2");
        await late.LookAsync(false);
        Same($"Папки секретов нет: {Secrets}. Создайте её и нажмите «Проверить ещё раз».", TwitchBlock.From(late.State));
        await NoAnswerAsync(late, null);
        Directory.Move(Secrets + "-2", Secrets);
        await LookAsync(late, KeyFile.Accepted, KeyCopy.Works, again: true);

        static void Same(string words, TwitchBlock block) => Assert.AreEqual((words, "Не найден ключ Twitch", "Новые стримы не видны: нет ключа Twitch", null),
            ($"{block.Title} {block.Below}", block.Affair, block.Heading, block.Folder));
    }

    /// <summary>The application as it is: the check goes by itself, and the key is not in the base either (rule 10).</summary>
    [TestMethod]
    public async Task Rule10_TheKeyIsNotInTheDataFolder()
    {
        using var bench = new Bench();
        Put(Bad);
        var minute = new SemaphoreSlim(0);
        await using (var session = Session.Open(bench.Folder.Data.Root, bench.Around with
        {
            Secrets = Secrets,
            Network = () => new Fake(Answer),
            Wait = async (time, cancel) =>
            {
                Assert.AreEqual(TimeSpan.FromMinutes(1), time);
                await minute.WaitAsync(cancel);
            },
        })!)
        {
            await UntilAsync(() => session.Read().Key is { File: KeyFile.Rejected });
            Put(Good);
            minute.Release(10);
            await UntilAsync(() => session.Read().Key is { File: KeyFile.Accepted, Copy: KeyCopy.Works });
        }

        foreach (var file in Directory.GetFiles(bench.Folder.Data.Root, "*", SearchOption.AllDirectories))
            seen.Add(Encoding.Latin1.GetString(File.ReadAllBytes(file)));
        Directory.CreateDirectory(folder.Data.Logs);
        Assert.IsTrue(seen.Any(s => s.Contains("Twitch: file Accepted, copy Works, folder There")));
        Assert.AreEqual("TwitchKey", new TwitchKey("bait-id", Good).ToString());

        static async Task UntilAsync(Func<bool> condition)
        {
            for (var i = 0; !condition(); i++)
            {
                Assert.IsLessThan(600, i, "waited for 30 seconds");
                await Task.Delay(50);
            }
        }
    }

    /// <summary>WATCH-1 in the whole program: a stream begins and ends, its recording is processed; the words of SET-6 are said only while the channels are really checked.</summary>
    [TestMethod]
    public async Task Set6_Watch1_TheChannelsAreCheckedInTheWindow()
    {
        using var bench = new Bench();
        await MakeCopyAsync();
        var (isUnclear, isDown) = (false, false);
        var (isLive, status, videos, asked) = (false, 200, 200, 0);
        twitch = (request, _) => request.RequestUri!.AbsolutePath.Split('/')[^1] switch
        {
            _ when isDown => throw new HttpRequestException("down"),
            "users" => Json(200, """{"data": [{"id": "1", "login": "channel_one"}]}"""),
            "streams" when status != 200 => Json(status, "{}"),
            "streams" when isUnclear => Json(200, "{}"),
            "videos" when Interlocked.Increment(ref asked) > 0 && videos != 200 => Json(videos, "{}"),
            "streams" => Json(200, isLive ? """{"data": [{"id": "7", "user_id": "1", "title": "x", "type": "live", "started_at": "2026-12-26T10:00:00Z"}], "pagination": {}}""" : """{"data": []}"""),
            "videos" => Json(200, """{"data": [{"id": "70", "stream_id": "7", "title": "x", "created_at": "2026-12-26T10:00:05Z", "duration": "1h0m5s", "user_id": "1", "user_login": "channel_one", "type": "archive"}]}"""),
            _ => null,
        };
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with
        {
            Secrets = Secrets,
            Network = () => new Fake(Answer),
            Wait = async (time, cancel) =>
            {
                await Task.Delay(20, cancel);
                lock (bench)
                    bench.Folder.Clock.Time += time;
            },
        })!;
        await Says("Связь есть.", ""); // there is nothing to check
        Assert.IsNotNull(session.Change(d => $"{Engine.Channels.Channel.Set(d, Engine.Channels.Profile.Parse(Bench.Profile))}"));
        await Says("Связь есть.", "Каналы проверяются раз в минуту.");
        status = 429;
        await Says("Проверить каналы не получилось.", "Проверим снова через минуту.");
        Assert.IsFalse(session.Read().Channels!.Polls);
        isDown = true;
        await Says("Нет связи с Twitch.", "Проверим снова через минуту.");
        isDown = false;
        (status, isUnclear) = (200, true); // it is an answer, but nobody can read it
        await Says("Связь есть.", "Каналы проверяются раз в минуту.", not: true);
        await FakeStep.Until(() => session.Read() is { Key.Check: CheckResult.Failed, Channels.Check: CheckResult.Failed } now && Overview.From(now) is { Heading: "Проверить каналы не получилось" }, "unclear");
        await Task.Delay(200);
        Assert.AreEqual(CheckResult.Failed, session.Read().Key!.Check);
        (isUnclear, isLive) = (false, true);
        await FakeStep.Until(() => session.Read().Channels is { Items: [{ Live: true }], Check: CheckResult.Good }, "the stream is seen");
        Assert.AreEqual(("Ждём новых стримов", "Каналы проверяются раз в минуту.", "Сейчас в эфире: channel_one"),
            Overview.From(session.Read()) is var live ? (live.Heading, live.Below, live.Channels!.Live) : default);
        await session.Actions.DoAsync(ScreenAction.Pause); // WIN-2: the channels are checked and the recording is queued all the same
        (videos, isLive) = (500, false); // about one channel only: the others are checked
        for (asked = 0; asked < 10; await Task.Delay(5))
            Assert.IsTrue(session.Read() is { Key.Check: CheckResult.Good, Channels.Polls: true });
        videos = 200;
        await FakeStep.Until(() => session.Read().Recordings is { Items: [{ Row.Id: "70" }], Streams: [{ Row.State: Engine.Channels.StreamState.Queued }] }, "the recording is queued");
        await Task.Delay(200);
        Assert.IsEmpty(bench.Started);
        await session.Actions.DoAsync(ScreenAction.Resume);
        await FakeStep.Until(() => session.Read().Recordings.Items is [{ Row: { Id: "70", State: RecordingState.Finished } }], "the recording is processed");

        Task Says(string title, string below, bool not = false) =>
            FakeStep.Until(() => session.Read() is var now && TwitchBlock.From(now.Key, now.Channels is { Polls: true }) is var block && ((block.Title, block.Below) == (title, below)) != not, title + below);
    }

    /// <summary>OVR-1: the clock stands still, so everything after the repair happens without waiting for a minute.</summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow("no key")]
    [DataRow("no connection")]
    public async Task Ovr1_AfterTheRepairTheChannelsAreCheckedAtOnce(string what)
    {
        using var bench = new Bench();
        Directory.CreateDirectory(folder.Data.Logs);
        using (var database = bench.Folder.Open())
            Engine.Channels.Channel.Set(database, Engine.Channels.Profile.Parse(Bench.Profile));
        var isDown = what == "no connection";
        if (isDown)
            await MakeCopyAsync();
        twitch = (request, _) => isDown ? throw new HttpRequestException("down") : request.RequestUri!.AbsolutePath.Split('/')[^1] switch
        {
            "users" => Json(200, """{"data": [{"id": "1", "login": "channel_one"}]}"""),
            "streams" => Json(200, """{"data": []}"""),
            _ => null,
        };
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Secrets = Secrets, Network = () => new Fake(Answer), Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        await FakeStep.Until(() => session.Read() is { Channels: not null } now && Overview.From(now).Heading == (isDown ? "Нет связи с Twitch" : "Новые стримы не видны: нет ключа Twitch"), "the failure is said");
        Assert.AreEqual(isDown ? CheckResult.NoConnection : CheckResult.Failed, session.Read().Channels!.Check); // without a key nobody was asked
        isDown = false;
        if (what == "no key")
            Put(Good);
        await session.Twitch.LookAsync(again: true);
        Assert.IsTrue(Overview.From(session.Read()).Heading is "Проверяем связь с Twitch…" or "Ждём новых стримов", Overview.From(session.Read()).Heading);
        await FakeStep.Until(() => session.Read().Channels is { Polls: true }, "the channels are checked");
        var all = sent;
        await session.Twitch.LookAsync(again: true); // nothing was wrong: only the key is asked about
        await Task.Delay(100);
        Assert.IsLessThanOrEqualTo(all + 2, sent);
    }

    [TestMethod]
    public async Task Set6_TheExitDoesNotWaitForTwitch()
    {
        Put(Good);
        var link = Link();
        twitch = (_, _) =>
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        };
        await link.RunAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await link.LookAsync(true); // the button after the exit has begun
        Asked(Good);
    }

    /// <summary>The key must not be carried to another address.</summary>
    [TestMethod]
    public void Rule10_RedirectsAreNotFollowed()
    {
        Directory.CreateDirectory(folder.Data.Logs);
        using var network = (SocketsHttpHandler)new Surroundings().Network();
        Assert.IsFalse(network.AllowAutoRedirect);
    }

    private async Task NoAnswerAsync(TwitchLink link, int? status = -1)
    {
        var error = await Assert.ThrowsExactlyAsync<TwitchException>(() => link.GetAsync("streams?user_id=1", default));
        seen.Add(error.ToString());
        Assert.IsFalse(error.Refused); // only the answer about the token can refuse a key
        if (status != -1)
            Assert.AreEqual(status, error.Status);
    }

    private sealed class Fake(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            answer(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancel));
    }
}
