using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>NOTE-10, a clip that stands for a day: the real publisher, the service on 127.0.0.1 and a clock that is moved. It begins at 12:00, the hours are from 10 to 22.</summary>
[TestClass]
public class StandingClipsTests
{
    private const string All = "Клипы больше суток не уходят в TikTok", One = "Клипы больше суток не уходят в аккаунт TikTok", Lost = "Аккаунт TikTok не подключён",
        NotNow = """{"valid": true, "issues": [], "destinations": [{"platform": "tiktok", "tiktokDirectPost": {"canPublish": false}}]}""";

    private readonly PublishBench bench = new();
    private Publisher publisher = null!;
    private Attention attention = null!;
    private int sounds;

    [TestInitialize]
    public void Start()
    {
        publisher = bench.Start();
        attention = new(Read, change =>
        {
            using var database = bench.Folder.Open();
            return change(database);
        }, () => sounds++, bench.Folder.Clock);
    }

    [TestCleanup]
    public void Clean()
    {
        if (File.Exists(bench.FilePath))
            File.SetAttributes(bench.FilePath, FileAttributes.Normal);
        bench.Dispose();
    }

    private ScreenState Read()
    {
        using var database = Database.OpenToRead(bench.Folder.Data, bench.Folder.Clock)!;
        return OverviewTests.State() with { Recordings = RecordingsState.Read(database), Publish = PublishState.Read(database, publisher, null), Sound = true, Paused = bench.Paused };
    }

    /// <summary>The titles now, and the sounds of all the time.</summary>
    private async Task<(string Titles, int Sounds)> WorkAsync(double hours, int step = 20)
    {
        for (var minutes = 0; minutes < hours * 60; minutes += step)
        {
            await bench.StepAsync(TimeSpan.FromMinutes(step), publisher);
            attention.Look();
        }

        return (string.Join('|', Affairs().Select(a => a.Title)), sounds);
    }

    private IReadOnlyList<Affair> Affairs() => Overview.From(attention.Look()).Affairs;

    private void Refuse(string call, int status, string body = "") => bench.Service.Instead[call] = (status, body == "" ? FakeZernio.Error("code") : body);

    [TestMethod]
    [DataRow("network", All, "Нет связи с Zernio. Проверьте интернет.", AffairButton.Publishing)]
    [DataRow("500", All, "Zernio ответил ошибкой (500 code). Это сбой у Zernio. Делать ничего не нужно, остаётся ждать: программа пробует снова сама.", AffairButton.Publishing)]
    [DataRow("429", All, "Zernio просит подождать. Делать ничего не нужно", AffairButton.Publishing)]
    [DataRow("418", One, "Zernio ответил ошибкой (418 code). Программа пробует снова сама. Если не проходит, посмотрите этот аккаунт в кабинете Zernio.", AffairButton.Publishing)] // nobody knows this one
    [DataRow("tiktok", One, "TikTok сейчас не принимает клипы. Делать ничего не нужно", AffairButton.Publishing)]
    [DataRow("read-only", All, "Файл отправок releases.jsonl занят или не записывается. Он лежит в папке данных.", AffairButton.Folder)]
    [DataRow("busy file", All, "Файл отправок releases.jsonl занят или не записывается. Он лежит в папке данных.", AffairButton.Folder)]
    [DataRow("clip", One, "Файл клипа занят другой программой или не читается. Закройте программу", AffairButton.Clip)]
    [DataRow("part of the clip", One, "Файл клипа занят другой программой или не читается. Закройте программу", AffairButton.Clip)]
    public async Task Note10_AFailureOfADayIsToldOnce(string failure, string title, string words, AffairButton button)
    {
        await WorkAsync(0.1, 5); // the file of the sendings is made
        bench.Accept(0);
        FileStream? held = null;
        switch (failure)
        {
            case "network":
                Refuse("GET profiles", 0);
                break;
            case "tiktok":
                Refuse("POST posts/validations", 200, NotNow);
                break;
            case "read-only":
                File.SetAttributes(bench.FilePath, FileAttributes.ReadOnly);
                break;
            case "busy file" or "clip":
                held = File.Open(failure == "clip" ? bench.Folder.Data.Clip(bench.Clips[0]) : bench.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
                break;
            case "part of the clip":
                held = bench.HoldPart(0);
                break;
            default:
                Refuse("GET accounts", int.Parse(failure));
                break;
        }

        Assert.AreEqual(("", 0), await WorkAsync(24), "the first failure was after the first twenty minutes");
        Assert.AreEqual((title, 1), await WorkAsync(1));
        var affair = Affairs().Single();
        Assert.Contains(words, affair.Text);
        Assert.Contains("Первая неудача — ", affair.Text);
        Assert.AreEqual((button, button == AffairButton.Clip ? bench.Clips[0] : null), (affair.Button, affair.ClipId));
        foreach (var secret in new[] { "invented", "a1", "подпись" })
            Assert.DoesNotContain(secret, TrayIcon.From(attention.Look()).Hint);

        Assert.AreEqual((title, 1), await WorkAsync(12), "the hours are closed");
        Start();
        Assert.AreEqual((title, 1), await WorkAsync(0.1, 1), "a restart");
        bench.Paused = true;
        Assert.AreEqual((title, 1), await WorkAsync(2));
        bench.Paused = false;
        Assert.AreEqual((title, 1), await WorkAsync(12));

        held?.Dispose();
        File.SetAttributes(bench.FilePath, FileAttributes.Normal);
        bench.Service.Instead.Clear();
        Assert.AreEqual(("", 1), await WorkAsync(1));
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
    }

    /// <summary>The reason changes, disappears for the time of an attempt and comes back: the clip stands all the same.</summary>
    [TestMethod]
    public async Task Note10_AnotherReasonDoesNotBeginTheDayAnew()
    {
        bench.Accept(0);
        for (var i = 0; i < 24; i++)
        {
            bench.Service.Instead.Clear();
            if (i % 3 == 0)
                Refuse("GET profiles", 0);
            else if (i % 3 == 1)
                Refuse("GET accounts", 500);
            else
                Refuse("POST posts/validations", 200, NotNow);
            Assert.AreEqual(("", 0), await WorkAsync(1, 10));
            if (i % 5 == 0)
                Start();
        }

        var (titles, told) = await WorkAsync(1, 10);
        Assert.AreEqual(1, told);
        Assert.StartsWith("Клипы больше суток не уходят", titles);
        Refuse("GET profiles", 0);
        Assert.AreEqual((All, 1), await WorkAsync(1, 10));
    }

    /// <summary>The program works for a part of the day: the day is by the clock.</summary>
    [TestMethod]
    [DataRow(8)]
    [DataRow(3)]
    public async Task Note10_AProgramThatWorksAPartOfTheDayTellsOnTheSecondDay(int hours)
    {
        bench.Accept(0);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(hours));
        Off(24 - hours);
        Assert.AreEqual((All, 1), await WorkAsync(1));
        Off(24);
        Assert.AreEqual((All, 1), await WorkAsync(1));
    }

    /// <summary>One break in the evening; in the morning everything is well, or the network is not up at once.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Note10_ABreakInTheEveningIsNotADay(bool isLateInTheMorning)
    {
        bench.Folder.Clock.Time += TimeSpan.FromHours(8.5); // 20:30
        bench.Accept(0);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(0.5, 5));
        Off(isLateInTheMorning ? 37.2 : 13.2); // 10:12
        if (isLateInTheMorning)
            Assert.AreEqual(("", 0), await WorkAsync(0.1, 2), "more than a day by the clock, but it was seen for some minutes only");
        bench.Service.Instead.Clear();
        Assert.AreEqual(("", 0), await WorkAsync(1, 10));
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
    }

    /// <summary>The PC was off for a day after the first failure: the first one after it is silent, an hour of them is not.</summary>
    [TestMethod]
    public async Task Note10_AnHourOfFailureAfterADayOff()
    {
        bench.Accept(0);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(0.1, 2));
        Off(24);
        Assert.AreEqual(("", 0), await WorkAsync(0.1, 2));
        Assert.AreEqual(("", 0), await WorkAsync(0.7, 5));
        Assert.AreEqual((All, 1), await WorkAsync(0.7, 5));
    }

    /// <summary>A day of a pause after half an hour of failure: the pause is not a failure that was seen.</summary>
    [TestMethod]
    public async Task Note10_APauseIsNotAFailureThatWasSeen()
    {
        bench.Accept(0);
        Refuse("GET profiles", 0);
        await WorkAsync(0.5, 5);
        bench.Paused = true;
        Assert.AreEqual(("", 0), await WorkAsync(25));
        bench.Paused = false;
        Assert.AreEqual(("", 0), await WorkAsync(0.25, 5));
        Assert.AreEqual((All, 1), await WorkAsync(1, 5));
    }

    /// <summary>The clock of the PC is set to another day and back.</summary>
    [TestMethod]
    [DataRow(-3)]
    [DataRow(3)]
    public async Task Note10_AClockThatIsSetToAnotherDay(int days)
    {
        bench.Accept(0);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(0.5, 5));
        bench.Folder.Clock.Time += TimeSpan.FromDays(days);
        Assert.AreEqual(("", 0), await WorkAsync(0.25, 5));
        bench.Folder.Clock.Time -= TimeSpan.FromDays(days);
        Assert.AreEqual(("", 0), await WorkAsync(22));
        Assert.AreEqual((All, 1), await WorkAsync(3));
    }

    /// <summary>Accepted before the clock was set back: nothing is written at every look, and it is told a day after the time it was accepted at.</summary>
    [TestMethod]
    public async Task Note10_AClipFromTheFutureIsCountedToo()
    {
        bench.Accept(0);
        bench.Folder.Clock.Time -= TimeSpan.FromHours(1);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(24.3));
        Assert.AreEqual((All, 1), await WorkAsync(2));
    }

    private void Off(double hours)
    {
        bench.Folder.Clock.Time += TimeSpan.FromHours(hours);
        Start();
    }

    /// <summary>A clip accepted long ago and a program that has only begun to work.</summary>
    [TestMethod]
    public async Task Note10_TheDayBeginsWithTheFirstFailure()
    {
        bench.Accept(0);
        bench.Folder.Clock.Time += TimeSpan.FromDays(4);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(24));
        Assert.AreEqual((All, 1), await WorkAsync(1));
    }

    /// <summary>The limit, the gap, the hours and publishing that is off; the questions about the clip that has gone fail meanwhile.</summary>
    [TestMethod]
    [DataRow("gap and hours")]
    [DataRow("gap")]
    [DataRow("limit")]
    [DataRow("off")]
    public async Task Note10_OrdinaryWaitingOfManyHoursIsSilent(string why)
    {
        bench.Set(s => s with { GapMinutes = why.StartsWith("gap") ? 1440 : 1, PerDay = 1 });
        bench.Accept(0);
        Refuse("GET posts/post1", 500);
        Refuse("DELETE posts/post1", 500);
        await WorkAsync(0.1, 2);
        Assert.AreEqual(1, bench.Service.Posts.Count());
        bench.Accept(1);
        if (why == "off")
        {
            Refuse("GET profiles", 0);
            bench.Set(s => s with { PerDay = 4 });
            await WorkAsync(1);
            bench.Set(s => s with { On = false });
            Assert.AreEqual(("", 0), await WorkAsync(26));
            bench.Set(s => s with { On = true });
            Assert.AreEqual(("", 0), await WorkAsync(1), "it begins anew");
            return;
        }

        if (why == "gap and hours") // the next one may go only the day after tomorrow
            bench.Set(s => s with { ToHour = 12 });
        Assert.AreEqual(("", 0), await WorkAsync(why switch { "gap" => 23.5, "limit" => 21.5, _ => 45 }));
        Assert.AreEqual(1, bench.Service.Posts.Count());
    }

    /// <summary>One reason of all the accounts is one affair and one sound; a reason of an account is its own.</summary>
    [TestMethod]
    public async Task Note10_TwoAccountsThatStand()
    {
        bench.AddChannel("a2");
        bench.Set(s => s with { On = true }, "a2");
        bench.Accept(0);
        Refuse("GET profiles", 0);
        Assert.AreEqual(("", 0), await WorkAsync(3));
        bench.Accept(2);
        Assert.AreEqual((All, 1), await WorkAsync(22));
        Assert.AreEqual((All, 1), await WorkAsync(5), "the other one has come to the same");
        Assert.AreEqual(2, Affairs().Single().Matters.Count);
        bench.Service.Instead.Clear();
        Refuse("POST posts/validations", 200, NotNow);
        Assert.AreEqual(($"{One}|{One}", 1), await WorkAsync(19));
    }

    /// <summary>It is over when the clip is taken out of the queue; another one begins its own day.</summary>
    [TestMethod]
    public async Task Note10_AClipTakenOutOfTheQueueEndsIt()
    {
        bench.Accept(0);
        Refuse("GET profiles", 0);
        Assert.AreEqual((All, 1), await WorkAsync(25));
        bench.Accept(1);
        Releases.Withdraw(bench.Base, bench.Clips[0]);
        Assert.AreEqual(("", 1), await WorkAsync(20));
        Assert.AreEqual((All, 2), await WorkAsync(5));
    }

    /// <summary>The words and the button about a file that is held go with its clip, and come back without a sound if the next one is held too.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Note10_TheAdviceAboutAClipGoesWithIt(bool isNextHeldToo)
    {
        bench.Accept(0);
        bench.Folder.Clock.Time += TimeSpan.FromMinutes(1);
        bench.Accept(1);
        using var first = bench.HoldPart(0);
        using var second = isNextHeldToo ? bench.HoldPart(1) : null;
        Assert.AreEqual((One, 1), await WorkAsync(24.5));
        Assert.AreEqual(bench.Clips[0], Affairs().Single().ClipId);
        Releases.Withdraw(bench.Base, bench.Clips[0]);
        Assert.IsEmpty(Affairs());
        Assert.AreEqual(("", 1), await WorkAsync(0.1, 2));
        Assert.AreEqual((isNextHeldToo ? One : "", 1), await WorkAsync(0.6, 2));
        if (isNextHeldToo)
            Assert.AreEqual(bench.Clips[1], Affairs().Single().ClipId);
        else
            Assert.AreEqual(ReleaseState.Out, bench.Of(1)!.State);
    }

    /// <summary>Another clip than the one that is held was taken out: the advice stays.</summary>
    [TestMethod]
    public async Task Note10_TheAdviceStaysWithItsClip()
    {
        bench.Accept(0);
        bench.Folder.Clock.Time += TimeSpan.FromMinutes(1);
        bench.Accept(1);
        using var held = bench.HoldPart(0);
        Assert.AreEqual((One, 1), await WorkAsync(24.5));
        Releases.Withdraw(bench.Base, bench.Clips[1]);
        Assert.AreEqual((One, 1), await WorkAsync(0.1, 2));
    }

    /// <summary>Two days without the account; it is connected again, and the next attempt meets one error of the service.</summary>
    [TestMethod]
    public async Task Note10_AfterAReasonToldAtOnceTheDayBeginsAnew()
    {
        bench.Accept(0);
        Refuse("GET profiles", 500);
        Assert.AreEqual(("", 0), await WorkAsync(2));
        bench.Service.Instead.Clear();
        bench.Service.Connected.Clear();
        Assert.AreEqual((Lost, 1), await WorkAsync(48));
        bench.Service.Connected["a1"] = ("invented", null);
        Refuse("GET accounts", 500);
        attention = new(() => Read() with { Accounts = [new("a1", "invented")] }, change =>
        {
            using var database = bench.Folder.Open();
            return change(database);
        }, () => sounds++, bench.Folder.Clock);
        Assert.AreEqual(("", 1), await WorkAsync(0.5, 5));
        bench.Service.Instead.Clear();
        Assert.AreEqual(("", 1), await WorkAsync(0.5, 5));
        Assert.AreEqual(ReleaseState.Out, bench.Of(0)!.State);
    }

    /// <summary>What was told at once is not told again after a day.</summary>
    [TestMethod]
    public async Task Note10_WhatWasToldAtOnceDoesNotSoundAfterADay()
    {
        bench.Accept(0);
        bench.Service.Connected.Clear();
        Assert.AreEqual((Lost, 1), await WorkAsync(1));
        Assert.AreEqual((Lost, 1), await WorkAsync(49));
        Refuse("GET profiles", 0);
        Assert.AreEqual((Lost, 1), await WorkAsync(3), "no network does not say that it is connected");
    }
}
