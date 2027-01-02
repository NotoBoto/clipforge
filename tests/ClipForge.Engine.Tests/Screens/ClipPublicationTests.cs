using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Data;
using ClipForge.Engine.Tests.Publishing;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>docs/PUBLISH_SPEC.md, section 8: what the screen of clips says about TikTok, with a real base and the service on 127.0.0.1.</summary>
[TestClass]
public class ClipPublicationTests
{
    private static readonly TikTokAccount[] Known = [new("a1", "invented"), new("a4", "invented_two")];

    private readonly ManualTime clock = new();
    private readonly ClipsMemory memory = new();

    internal static ScreenState Read(PublishBench bench, IReadOnlyList<TikTokAccount>? known, Publisher publisher) =>
        new(RecordingsState.Read(bench.Base)) { Publish = PublishState.Read(bench.Base, publisher, known), Accounts = known };

    /// <summary>The first clip on the screen, the picture seen and the 0.9 s over.</summary>
    private (ClipsPage Page, BigClip Clip) Open(PublishBench bench, Publisher publisher, ClipList list = ClipList.Waiting, int n = 0)
    {
        ClipsPage page = new(clock, memory, list, bench.Clips[n]);
        var clip = page.Look(Read(bench, Known, publisher)).Clip!;
        page.Film = Film.Seen;
        clock.Add(ClipsPage.Hold);
        return (page, clip);
    }

    private static ClipOutcome Do(PublishBench bench, ClipsPage page, ClipOrder? order)
    {
        var outcome = ClipsPage.Do(bench.Base, order!);
        page.Finish(order!, outcome);
        return outcome;
    }

    /// <summary>ACC-1, TEXT-2, TEXT-4, ONCE-7: before «Принять» the whole text and the account are seen, or why the clip goes nowhere.</summary>
    [TestMethod]
    public void Pub8_BeforeTheDecision()
    {
        using var bench = new PublishBench(isOn: false);
        var publisher = bench.Start();
        (string, string, string, string) Seen(IReadOnlyList<TikTokAccount>? known = null) =>
            new ClipsPage(clock, memory, ClipList.Waiting, bench.Clips[0]).Look(Read(bench, known ?? Known, publisher)).Clip is { Publication: { } p } clip ? (p.Words, p.Account, p.Text, clip.Yes) : default;

        Assert.AreEqual(("После «Принять» клип никуда не уйдёт. У этого стримера не выбран аккаунт TikTok.", "", "", "Принять"), Seen());
        PublishSettings.Choose(bench.Base, bench.Channel, "a1");
        Assert.AreEqual(("После «Принять» клип никуда не уйдёт. Публикация в аккаунт TikTok этого стримера выключена.", "", "", "Принять"), Seen());
        bench.Set(s => s with { On = true, Before = "сверху", After = "#клип\n@канал" });
        const string Goes = "После «Принять» клип выйдет в TikTok, его увидят все.", Yes = "Принять и опубликовать в @invented", Two = Yes + "_two";
        Assert.AreEqual((Goes, "@invented", "сверху\nподпись\n#клип\n@канал", Yes), Seen());

        // Every streamer has an account of its own; its name may be not known, and that is said.
        PublishSettings.Choose(bench.Base, bench.Channel, "a4");
        bench.Set(s => s with { On = true }, "a4");
        Assert.AreEqual((Goes, "@invented_two", "подпись", Two), Seen());
        Assert.AreEqual((Goes, "…a4, выбранный для channel_one; он больше не подключён", "подпись", "Принять и опубликовать в аккаунт стримера channel_one"), Seen([Known[0]]));
        Assert.AreEqual("…a4, выбранный для channel_one; имя сейчас узнать не удалось", new ClipsPage(clock, memory, ClipList.Waiting, bench.Clips[0]).Look(Read(bench, null, publisher)).Clip!.Publication!.Account);

        Assert.AreEqual((Goes, "@invented_two, нужен новый вход", "подпись", Two), Seen([Known[1] with { NeedsLogin = true }]));

        bench.Base.Connection.Execute("UPDATE clips SET caption = ''");
        Assert.AreEqual((Goes, "@invented_two", "Без подписи", Two), Seen());
        bench.Base.Connection.Execute("UPDATE clips SET caption = $long", ("$long", new string('я', 2201)));
        Assert.AreEqual(("После «Принять» клип никуда не уйдёт. Текст длиннее 2200 знаков. Сократите свой текст в настройках.", "", "", "Принять"), Seen());
        bench.Base.Connection.Execute("UPDATE clips SET caption = 'подпись', start_s = 110, end_s = 140");
        bench.Accept(1);
        Assert.AreEqual(("После «Принять» клип никуда не уйдёт. Этот момент уже ушёл или ждёт очереди в другом клипе.", "", "", "Принять"), Seen());
    }

    /// <summary>INB-4, TEXT-3, ACC-2: another text or account while the clip is on the screen: the 0.9 s begin anew, and what was pressed before that sends nothing.</summary>
    [TestMethod]
    public void Pub8_TheTextOrTheAccountHasChanged()
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        foreach (var change in new Action[]
        {
            () => bench.Set(s => s with { After = "#новое" }),
            () => PublishSettings.Choose(bench.Base, bench.Channel, "a4"),
            () => bench.Set(s => s with { On = true }, "a4"),
        })
        {
            var (page, _) = Open(bench, publisher);
            Assert.IsTrue(page.CanAccept);
            change();
            page.Look(Read(bench, Known, publisher));
            Assert.IsFalse(page.CanAccept);
            clock.Add(ClipsPage.Hold);
            Assert.IsTrue(page.CanAccept);
        }

        var (late, _) = Open(bench, publisher);
        var order = late.Right();
        bench.Set(s => s with { Before = "ещё" }, "a4");
        Assert.AreEqual(ClipOutcome.PublicationChanged, Do(bench, late, order));
        var now = late.Look(Read(bench, Known, publisher));
        Assert.AreEqual("Ничего не сделано: изменилось то, что будет с клипом в TikTok. Посмотрите на него ещё раз.", now.Foot.Said);
        Assert.AreEqual((ClipState.Waiting, null, "ещё\nподпись", false), (bench.Shown(0).State, bench.Of(0), now.Clip!.Publication!.Text, late.CanAccept));
        clock.Add(ClipsPage.Hold);
        Assert.AreEqual(ClipOutcome.Done, Do(bench, late, late.Right()));
        Assert.AreEqual(("a4", "ещё\nподпись"), (bench.Of(0)!.Account, bench.Of(0)!.Text));
    }

    /// <summary>ONCE-7, PSCR-2: «никуда не уйдёт» is a promise too, and so is «выйдет»: if the other clip has left the queue or stood in it meanwhile, nothing is done.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Pub8_TheOtherClipOfTheMomentHasMovedMeanwhile(bool leaves)
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        bench.Base.Connection.Execute("UPDATE clips SET start_s = 110, end_s = 140");
        if (leaves)
            bench.Accept(1);
        var (page, clip) = Open(bench, publisher);
        Assert.AreEqual(!leaves, clip.Publication!.Goes);
        var order = page.Right();
        if (leaves)
            Releases.Withdraw(bench.Base, bench.Clips[1]);
        else
            bench.Accept(1);
        Assert.AreEqual(ClipOutcome.PublicationChanged, Do(bench, page, order));
        Assert.AreEqual((ClipState.Waiting, null), (bench.Shown(0).State, bench.Of(0)));
        Assert.AreEqual(leaves, page.Look(Read(bench, Known, publisher)).Clip!.Publication!.Goes);
        Assert.IsFalse(page.CanAccept);
        clock.Add(ClipsPage.Hold);
        Assert.AreEqual(ClipOutcome.Done, Do(bench, page, page.Right()));
        Assert.AreEqual(leaves ? ReleaseState.Queued : ReleaseState.NotOut, bench.Of(0)!.State); // the reason stays in the journal
    }

    /// <summary>QUE-5: the clip has begun to go since the last look.</summary>
    [TestMethod]
    public void Pub8_TooLateToTakeBack()
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        var (first, _) = Open(bench, publisher);
        Do(bench, first, first.Right());
        first.Look(Read(bench, Known, publisher));
        var (opened, _) = Open(bench, publisher, ClipList.Accepted);
        var orders = new[] { (first, first.Undo(isKey: true)), (opened, opened.Return()) };
        bench.Base.Connection.Execute("UPDATE releases SET state = 'Sending', step = 1");
        foreach (var (page, order) in orders)
        {
            Assert.AreEqual(ClipOutcome.HasGone, Do(bench, page, order));
            Assert.AreEqual("Клип уже отправлен в TikTok. Убрать его можно только там.", page.Look(Read(bench, Known, publisher)).Foot.Said);
        }
    }

    /// <summary>ACC-7: the names are asked for again while one is not known or there is something wrong with an account.</summary>
    [TestMethod]
    public void Pub8_WhenTheNamesAreAskedFor()
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        foreach (var (known, needs) in new (TikTokAccount[]?, bool)[] { (null, true), ([], true), ([Known[0]], false), ([Known[0] with { NeedsLogin = true }], true), ([Known[0] with { Name = "" }], true) })
            Assert.AreEqual(needs, ClipPublication.NeedsNames(Read(bench, known, publisher)));
        PublishSettings.Choose(bench.Base, bench.Channel, null);
        Assert.IsFalse(ClipPublication.NeedsNames(Read(bench, null, publisher)));
    }

    /// <summary>QUE-2, QUE-4, QUE-5: when it goes, why it stands, out of the queue and back.</summary>
    [TestMethod]
    public void Pub8_TheQueue()
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        bench.Accept(0);
        bench.Folder.Clock.Time += TimeSpan.FromSeconds(1);
        bench.Accept(1);
        string Row(int n, bool paused = false) => new ClipsPage(clock, memory, ClipList.Accepted).Look(Read(bench, Known, publisher) with { Paused = paused }).Groups[0].Rows.Single(r => r.Id == bench.Clips[n]).Note;
        Assert.AreEqual("В очереди. Уйдёт сегодня в 12:01. @invented", Row(0));
        Assert.AreEqual("В очереди. Перед ним 1 клип. @invented", Row(1));
        Assert.AreEqual("В очереди. Уйдёт, когда вы снимете паузу. @invented", Row(0, paused: true));
        bench.Folder.Clock.Time += TimeSpan.FromHours(11);
        Assert.AreEqual("В очереди. Уйдёт завтра в 10:00. @invented", Row(0));
        bench.Folder.Clock.Time -= TimeSpan.FromHours(10.5);
        Assert.AreEqual("В очереди. Уходит сейчас. @invented", Row(0));
        bench.Set(s => s with { On = false });
        Assert.AreEqual("В очереди. Публикация в этот аккаунт выключена. @invented", Row(0));
        bench.Set(s => s with { On = true });
        File.Move(bench.SecretFile, bench.SecretFile + "1");
        Assert.AreEqual("В очереди. Клипы не уходят: нет ключа Zernio. @invented", Row(0));
        File.Move(bench.SecretFile + "1", bench.SecretFile);
        var folder = Path.GetDirectoryName(bench.SecretFile)!;
        Directory.Move(folder, folder + "1");
        var without = Row(0);
        Directory.Move(folder + "1", folder);
        Assert.AreEqual("В очереди. Клипы не уходят: не найдена папка ключей. @invented", without);
        bench.Base.Connection.Execute("UPDATE accounts SET stopped = 'причина' WHERE id = 'a1'");
        Assert.AreEqual("В очереди. Публикация остановлена и ждёт вас в «Настройках». @invented", Row(0));
        bench.Base.Connection.Execute("UPDATE accounts SET stopped = NULL");

        // Out of the queue: it does not go by itself; «Опубликовать» waits for the picture and the 0.9 s as «Принять» does.
        var (page, clip) = Open(bench, publisher, ClipList.Accepted);
        Assert.AreEqual((true, false, "подпись", true), (clip.Publication!.CanWithdraw, clip.Publication.CanAsk, clip.Publication.Text, clip.CanReturn));
        Assert.IsNull(page.Publish());
        Assert.AreEqual(ClipOutcome.Done, Do(bench, page, page.Withdraw()));
        clip = page.Look(Read(bench, Known, publisher)).Clip!;
        Assert.AreEqual(("Сам не уйдёт. После «Опубликовать» выйдет в TikTok, его увидят все.", "@invented", "подпись", true), (clip.Publication!.Words, clip.Publication.Account, clip.Publication.Text, clip.Publication.CanAsk));
        Assert.AreEqual((ClipState.Accepted, null), (bench.Shown(0).State, bench.Of(0)));
        Assert.IsNull(page.Publish());
        clock.Add(ClipsPage.Hold);
        page.Film = Film.Opening;
        Assert.IsNull(page.Publish());
        page.Film = Film.Seen;
        var order = page.Publish();
        bench.Set(s => s with { After = "#другое" });
        Assert.AreEqual((ClipOutcome.PublicationChanged, null), (Do(bench, page, order), bench.Of(0)));
        page.Look(Read(bench, Known, publisher));
        clock.Add(ClipsPage.Hold);
        Assert.AreEqual(ClipOutcome.Done, Do(bench, page, page.Publish()));
        Assert.AreEqual((ReleaseState.Queued, "подпись\n#другое"), (bench.Of(0)!.State, bench.Of(0)!.Text));
        Assert.AreEqual("В очереди. Перед ним 1 клип. @invented", Row(0));

        // «Вернуть» takes it out too.
        page.Look(Read(bench, Known, publisher));
        clock.Add(ClipsPage.Hold);
        Do(bench, page, page.Return());
        Assert.IsNull(bench.Of(0));
    }

    /// <summary>ONCE-1, ONCE-5, QUE-5: every state in words; what may have gone is not returned or undone, and only the user answers about the unclear.</summary>
    [TestMethod]
    public async Task Pub8_WhatHasBecomeOfIt()
    {
        using var bench = new PublishBench();
        var publisher = bench.Start();
        var (first, _) = Open(bench, publisher);
        Do(bench, first, first.Right());
        Assert.AreEqual("Принят: подпись", first.Look(Read(bench, Known, publisher)).Foot.Text);
        Assert.IsTrue(first.CanUndo);

        BigClip Now(string set)
        {
            bench.Base.Connection.Execute($"UPDATE releases SET {set}");
            return Open(bench, publisher, ClipList.Accepted).Clip;
        }

        foreach (var (set, words) in new[]
        {
            ("state = 'Sending', step = 1", "Отправляется."), ("state = 'Sent', reason = 'предупреждение: код'", "Отправлен, ждём TikTok. Предупреждение: код."),
            ("state = 'Out', reason = NULL, url = 'https://www.tiktok.com/@invented/video/1'", "Опубликован."),
            ("state = 'Unknown', url = NULL", "Неясно, вышел ли. Посмотрите в TikTok и ответьте: сама программа его больше не отправит."),
        })
        {
            var clip = Now(set);
            Assert.AreEqual((words, "@invented", "подпись", false, false, false), (clip.Publication!.Words, clip.Publication.Account, clip.Publication.Text, clip.CanReturn, clip.Publication.CanAsk, clip.Publication.CanWithdraw));
            Assert.AreEqual((words.StartsWith("Опубликован") ? "https://www.tiktok.com/@invented/video/1" : "", words.StartsWith("Неясно")), (clip.Publication.Url, clip.Publication.Asks is not null));
        }

        Assert.AreEqual(("", false), (first.Look(Read(bench, Known, publisher)).Foot.Text, first.CanUndo));
        Assert.AreEqual("Неясно, вышел ли в @invented", new ClipsPage(clock, memory, ClipList.Accepted).Look(Read(bench, Known, publisher)).Groups[0].Rows[0].Note);

        var (page, _) = Open(bench, publisher, ClipList.Accepted);
        var order = page.Resolve(isOut: false)!;
        Assert.AreEqual((ClipDeed.DidNot, bench.Of(0)!.Id), (order.Deed, order.Release));
        await publisher.ResolveAsync(order.Release!.Value, isOut: false);
        page.Finish(order, ClipOutcome.Done);
        var after = page.Look(Read(bench, Known, publisher)).Clip!;
        Assert.AreEqual(("Не вышел, по словам пользователя. После «Опубликовать» выйдет в TikTok, его увидят все.", true, true), (after.Publication!.Words, after.Publication.CanAsk, after.CanReturn));
        Assert.AreEqual("Не вышел: причина. После «Опубликовать» выйдет в TikTok, его увидят все.", Now("state = 'NotOut', reason = 'причина'").Publication!.Words);
        Assert.AreEqual("Не вышел: вышел срок. После «Опубликовать» выйдет в TikTok, его увидят все.", Now("reason = 'Вышел срок'").Publication!.Words);
        Assert.AreEqual("Не вышел: TikTok отказал. После «Опубликовать» выйдет в TikTok, его увидят все.", Now("reason = 'TikTok отказал'").Publication!.Words);
        bench.Set(s => s with { On = false });
        var off = Open(bench, publisher, ClipList.Accepted).Clip.Publication!;
        Assert.AreEqual(("Не вышел: TikTok отказал. Публикация в аккаунт TikTok этого стримера выключена.", false, ""), (off.Words, off.CanAsk, off.Account));
    }
}
