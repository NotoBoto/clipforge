using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>SET-8 in words.</summary>
[TestClass]
public class PublishBlockTests
{
    internal static readonly DateTimeOffset Now = new(2027, 1, 5, 12, 0, 0, TimeSpan.FromHours(3));
    internal static readonly PublishSettings Off = new("acc_0001", false, 4, 120, 10, 22, "", "", null), On = Off with { On = true };
    internal static readonly PublishCommon Agreed = new(7, Now, null);

    /// <summary>One streamer, whose clips go to the first account; nobody's clips go to the others.</summary>
    internal static readonly PublishState Ready = new(Agreed, true, null, [new("c1", "primer_studio", "acc_0001", 0)], [new(Off)], Now);

    private static readonly TikTokAccount[] Known = [new("acc_0001", "invented_one"), new("acc_0002", "invented_two"), new("acc_0003", "")];

    private static PublishState With(AccountState account) => Ready with { Accounts = [account] };

    private static PublishBlock Of(PublishState state, IReadOnlyList<TikTokAccount>? known, bool isAgreed = false, bool paused = false, string error = "") =>
        PublishBlock.From(state, known, false, error, isAgreed, paused);

    /// <summary>PSET-1: every reason has words, and only when all of them are gone the switch works. The consent is asked once for all.</summary>
    [TestMethod]
    public void Set8_WhyItCannotBeTurnedOn()
    {
        var first = Ready with { Common = Agreed with { AgreedAt = null } };
        foreach (var (state, known, isAgreed, words) in new (PublishState, TikTokAccount[]?, bool, string)[]
        {
            (Ready with { HasKey = false }, Known, true, "Включить нельзя. Сначала сохраните ключ Zernio."),
            (Ready, null, true, "Включить нельзя. Сначала нужно узнать имя аккаунта: нажмите «Обновить список»."),
            (With(new(Off with { Account = "acc_0003" })), Known, true, "Включить нельзя. Сначала нужно узнать имя аккаунта: нажмите «Обновить список»."),
            (Ready, [Known[1]], true, "Включить нельзя. Сначала подключите этот аккаунт снова."),
            (Ready, [Known[0] with { NeedsLogin = true }], true, "Включить нельзя. Сначала подключите этот аккаунт снова."),
            (first, Known, false, "Чтобы включить, отметьте согласие."),
        })
        {
            var card = Of(state, known, isAgreed).Cards[0];
            Assert.AreEqual((words, false, words.StartsWith("Чтобы")), (card.Switch, card.CanSwitch, card.CanAgree));
        }

        Assert.AreEqual((true, true), (Of(first, Known, true).Cards[0].AsksConsent, Of(first, Known, true).Cards[0].CanSwitch));
        var ready = Of(With(new(Off, Waiting: 2)), Known).Cards[0]; // agreed once, for every account
        Assert.AreEqual((false, true, "Публиковать в @invented_one"), (ready.AsksConsent, ready.CanSwitch, ready.SwitchTitle));
        Assert.AreEqual("Принятые клипы будут выходить сами, сразу и видимыми всем. Принятые раньше сами не уйдут, но начнут выходить те, что уже в очереди: 2 клипа.", ready.Switch);
        foreach (var words in new[] { "сами", "сразу", "видимыми всем", "все аккаунты", "всех стримеров", "Удалить вышедший ролик программа не может" })
            Assert.Contains(words, PublishBlock.Consent);
        Assert.IsTrue(Of(With(new(On)) with { HasKey = false }, null).Cards[0].CanSwitch); // off is always possible
    }

    [TestMethod]
    public void Set8_WhatGoesOnWithAnAccount()
    {
        const string Streamer = " Стример primer_studio.";
        foreach (var (state, known, paused, mark, words) in new (PublishState, TikTokAccount[]?, bool, Mark, string)[]
        {
            (Ready, Known, false, Mark.Nothing, "Выключена|Стример primer_studio."),
            (With(new(Off, Waiting: 1)), Known, false, Mark.Nothing, "Выключена|Очередь ждёт включения: 1 клип." + Streamer),
            (With(new(On)), [Known[1]], false, Mark.Error, "Аккаунт не подключён|Так показала последняя проверка. Подключите его снова и нажмите «Обновить список». Не помогло — в Zernio он теперь новый: выберите новый стримеру и включите, числа и текст у него задаются заново." + Streamer),
            (With(new(On)), [Known[0] with { NeedsLogin = true }], false, Mark.Error, "Доступ к аккаунту истёк|Так показала последняя проверка. Нажмите «Подключить TikTok», войдите в этот же аккаунт, потом нажмите «Обновить список»." + Streamer),
            (With(new(On, Waiting: 1)) with { HasKey = false }, null, false, Mark.Held, "Клипы сейчас не уходят|Причина — вверху, под словом «Публикация». В очереди 1 клип." + Streamer),
            (With(new(On)) with { Problem = "Нет связи с Zernio" }, Known, false, Mark.Held, "Клипы сейчас не уходят|Причина — вверху, под словом «Публикация». Очередь пуста." + Streamer),
            (With(new(On, "Zernio просит подождать", 1)), Known, false, Mark.NeedsYou, "Клипы сейчас не уходят|Zernio просит подождать. Программа попробует снова сама. В очереди 1 клип." + Streamer),
            (With(new(On, null, 1, Now)), Known, true, Mark.Held, "Пауза: клипы не уходят|В очереди 1 клип." + Streamer),
            (With(new(On)), Known, false, Mark.Done, "Включена|Очередь пуста." + Streamer),
            (With(new(On)) with { Streamers = [] }, Known, false, Mark.Nothing, "Включена, но публиковать нечего|Стример не выбран."),
            (With(new(On, null, 3, Now.AddHours(2))), Known, false, Mark.Done, "Следующий клип уйдёт сегодня в 14:00|В очереди 3 клипа." + Streamer),
            (With(new(On, null, 3, Now.AddHours(22))), Known, false, Mark.Done, "Следующий клип уйдёт завтра в 10:00|В очереди 3 клипа." + Streamer),
            (With(new(On, null, 3, Now)), Known, false, Mark.Done, "Следующий клип уходит сейчас|В очереди 3 клипа." + Streamer),
            (With(new(On with { Stopped = "Zernio не даёт отправить клип" }, Waiting: 2)), Known, false, Mark.NeedsYou,
                "Остановлена и ждёт вас|Zernio не даёт отправить клип. В очереди 2 клипа. Сейчас задано: в сутки не больше 4, не чаще раза в 2 ч, с 10:00 до 22:00." + Streamer),
        })
        {
            var card = Of(state, known, paused: paused).Cards[0];
            Assert.AreEqual((mark, words), (card.Mark, $"{card.Title}|{card.Below}"));
        }

        // ONCE-6: without the name nothing goes on.
        var stopped = With(new(On with { Stopped = "Причина" }));
        Assert.AreEqual((true, "Продолжить публикацию в @invented_one"), (Of(stopped, Known).Cards[0].CanResume, Of(stopped, Known).Cards[0].Resume));
        Assert.AreEqual((false, "Продолжить публикацию в аккаунт …0001"), (Of(stopped, null).Cards[0].CanResume, Of(stopped, null).Cards[0].Resume));
        Assert.EndsWith("Сначала нужно узнать имя аккаунта: нажмите «Обновить список». Стример primer_studio.", Of(stopped, null).Cards[0].Below);
        Assert.AreEqual("", Of(Ready, Known).Cards[0].Resume);
    }

    [TestMethod]
    public void Set8_WhatGoesOnWithAll()
    {
        var on = With(new(On));
        var two = on with { Streamers = [new("c1", "primer_studio", "acc_0001", 0), new("c2", "gorod_igr", "acc_0002", 0)], Accounts = [new(On), new(On with { Account = "acc_0002", PerDay = 2 })] };
        foreach (var (state, known, paused, mark, words) in new (PublishState, TikTokAccount[]?, bool, Mark, string)[]
        {
            (Ready with { HasKey = false }, null, false, Mark.Nothing, "Публикация выключена|Начните с ключа Zernio."),
            (on with { HasKey = false, Problem = "Нет ключа Zernio" }, null, false, Mark.Error, "Клипы не уходят: нет ключа Zernio|Вставьте ключ ниже."),
            (Ready with { HasKey = false, HasKeyFolder = false }, null, false, Mark.Nothing, $"Публикация выключена|Не найдена папка ключей. {PublishState.NoFolder}"),
            (on with { HasKey = false, HasKeyFolder = false }, null, false, Mark.Error, $"Клипы не уходят: не найдена папка ключей|{PublishState.NoFolder}"),
            (Ready with { Accounts = [] }, [], false, Mark.Nothing, "Публикация выключена|Подключите аккаунт TikTok."),
            (Ready with { Streamers = [new("c1", "primer_studio", null, 0)] }, Known, false, Mark.Nothing, "Публикация выключена|Выберите ниже, какой стример в какой аккаунт публикуется."),
            (Ready, Known, false, Mark.Nothing, "Публикация выключена|Принятые клипы никуда не уходят. Включается она у каждого аккаунта отдельно."),
            (on with { Problem = "Нет связи с Zernio" }, Known, false, Mark.NeedsYou, "Клипы сейчас не уходят|Нет связи с Zernio. Программа попробует снова сама."),
            (two with { Accounts = [two.Accounts[0], new(two.Accounts[1].Settings with { Stopped = "Причина" })] }, Known, false, Mark.NeedsYou, "Ждёт вас: @invented_two|Причина и «Продолжить» — ниже, у аккаунта. Принятые клипы выходят в @invented_one."),
            (on, [Known[1]], false, Mark.Error, "Нужно подключить снова: аккаунт …0001|Так показала последняя проверка. Что сделать — ниже, у аккаунта."),
            (two, [Known[0]], true, Mark.Error, "Нужно подключить снова: аккаунт …0002|Так показала последняя проверка. Что сделать — ниже, у аккаунта."),
            (two with { Accounts = [two.Accounts[0], two.Accounts[1] with { Problem = "Причина" }] }, Known, false, Mark.NeedsYou, "Клипы сейчас не уходят в @invented_two|Причина — ниже, у аккаунта. Принятые клипы выходят в @invented_one."),
            (on with { Streamers = [] }, Known, false, Mark.Nothing, "Публикация включена, но публиковать нечего|Выберите ниже, чьи клипы идут в @invented_one."),
            (two with { Streamers = [two.Streamers[0]] }, Known, false, Mark.Done, "Публикация включена|Принятые клипы выходят в @invented_one."),
            (on, Known, true, Mark.Held, "Пауза: клипы не уходят|Отправка продолжится, когда вы снимете паузу."),
            (two, Known, false, Mark.Done, "Публикация включена|Принятые клипы выходят в @invented_one, @invented_two."),
        })
        {
            var block = Of(state, known, paused: paused);
            Assert.AreEqual((mark, words, ""), (block.Mark, $"{block.Title}|{block.Below}", block.Resume));
        }

        // ONCE-6: a common stop names every account that goes on, with its limits.
        var stopped = two with { Common = Agreed with { Stopped = "База вернулась к копии" } };
        var all = Of(stopped, Known);
        Assert.AreEqual(("Продолжить публикацию в @invented_one, @invented_two", true), (all.Resume, all.CanResume));
        Assert.AreEqual("""
            База вернулась к копии.
            @invented_one: стример primer_studio, в сутки не больше 4, не чаще раза в 2 ч, с 10:00 до 22:00.
            @invented_two: стример gorod_igr, в сутки не больше 2, не чаще раза в 2 ч, с 10:00 до 22:00.
            """.ReplaceLineEndings("\n"), all.Below);
        var half = Of(stopped, [Known[0]]);
        Assert.IsFalse(half.CanResume);
        Assert.EndsWith("\nПродолжить пока нельзя: неизвестно имя аккаунта. Для этого нажмите «Обновить список» или выключите аккаунт …0002.", half.Below);
        Assert.AreEqual(("Снять общую остановку", true), Of(Ready with { Common = stopped.Common }, null) is var off ? (off.Resume, off.CanResume) : default);
    }

    /// <summary>ACC-5: what is said after «Продолжить» is true.</summary>
    [TestMethod]
    public void Set8_OnlyWhatGoesOnIsSaidToGoOn()
    {
        AccountState one = new(On), two = new(On with { Account = "acc_0002" });
        var both = Ready with { Streamers = [new("c1", "primer_studio", "acc_0001", 0), new("c2", "gorod_igr", "acc_0002", 0)], Accounts = [one, two] };
        var half = both with { Accounts = [one, two with { Settings = two.Settings with { Stopped = "Причина" } }] };
        const string None = "Остановка снята, но клипы пока не уходят. Причина — в блоке «Публикация»";
        Assert.AreEqual("Публикация продолжается в @invented_one, @invented_two", Of(both, Known).Resumed(null));
        Assert.AreEqual("Публикация продолжается в @invented_two", Of(both, Known).Resumed("acc_0002"));
        Assert.AreEqual("Публикация продолжается в @invented_one. Пока не уходят в @invented_two", Of(half, Known).Resumed(null));
        Assert.AreEqual(None, Of(both, Known, paused: true).Resumed(null));
        Assert.AreEqual(None, Of(both with { Common = Agreed with { Stopped = "Причина" } }, Known).Resumed("acc_0001"));
        Assert.AreEqual("Остановка снята. Публикация выключена", Of(Ready, Known).Resumed(null));
        Assert.AreEqual("Продолжить публикацию в @invented_one", Of(half with { Common = Agreed with { Stopped = "Причина" } }, Known).Resume);
    }

    /// <summary>KEY-2: whom to choose from.</summary>
    [TestMethod]
    public void Set8_TheAccountsOfAStreamer()
    {
        string Choices(string? account, TikTokAccount[]? known) =>
            Of(Ready with { Streamers = [new("c1", "primer_studio", account, 0)] }, known).Streamers[0] is var row ? $"{string.Join("|", row.Choices)} -> {row.Chosen}" : "";
        Assert.AreEqual("Не публиковать|@invented_one|@invented_two -> Не публиковать", Choices(null, Known)); // the nameless one is not offered
        Assert.AreEqual("Не публиковать|@invented_one|@invented_two -> @invented_two", Choices("acc_0002", Known));
        Assert.AreEqual("Не публиковать|@invented_one|@invented_two|аккаунт …0003 -> аккаунт …0003", Choices("acc_0003", Known));
        Assert.AreEqual("Не публиковать|@invented_one|аккаунт …0002, не подключён -> аккаунт …0002, не подключён", Choices("acc_0002", [Known[0]]));
        Assert.AreEqual("Не публиковать|аккаунт …0002 -> аккаунт …0002", Choices("acc_0002", null)); // nobody has been asked
        Assert.AreEqual("до\n[подпись от нейросети]\n#после", PublishBlock.Example(Off, "до", "#после").Text);
        Assert.AreEqual("Имена аккаунтов узнать не получилось. Нет связи с Zernio.", Of(Ready, null, error: "Нет связи с Zernio.").Accounts);
    }
}
