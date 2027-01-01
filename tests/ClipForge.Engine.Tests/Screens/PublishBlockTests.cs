using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Tests.Screens;

/// <summary>SET-8 in words.</summary>
[TestClass]
public class PublishBlockTests
{
    internal static readonly DateTimeOffset Now = new(2027, 1, 5, 12, 0, 0, TimeSpan.FromHours(3));
    internal static readonly PublishSettings Settings = new(false, "a1", 4, 120, 10, 22, "", "", null);
    internal static readonly PublishState Ready = new(Settings, true, null, 0, null, Now), On = Ready with { Settings = Settings with { On = true } };
    private static readonly TikTokAccount[] Known = [new("a1", "invented_one"), new("a2", "")];

    private static PublishBlock Of(PublishState state, IReadOnlyList<TikTokAccount>? accounts, string? agreed = null, bool paused = false, string error = "") =>
        PublishBlock.From(state, accounts, false, error, agreed, paused);

    /// <summary>PSET-1: every reason has words, and only when all of them are gone the switch works.</summary>
    [TestMethod]
    public void Set8_WhyItCannotBeTurnedOn()
    {
        foreach (var (state, accounts, agreed, words) in new (PublishState, TikTokAccount[]?, string?, string)[]
        {
            (Ready with { HasKey = false }, Known, "a1", "Включить нельзя. Сначала сохраните ключ Zernio."),
            (Ready with { Settings = Settings with { Account = null } }, Known, null, "Включить нельзя. Сначала выберите аккаунт TikTok."),
            (Ready, null, "a1", "Включить нельзя. Сначала нужно узнать имя аккаунта: нажмите «Обновить список»."),
            (Ready, [Known[1]], "a1", "Включить нельзя. Сначала подключите выбранный аккаунт снова или выберите другой."),
            (Ready, Known, null, "Чтобы включить, отметьте согласие."),
            (Ready, Known, "a2", "Чтобы включить, отметьте согласие."), // given for another account
        })
        {
            var block = Of(state, accounts, agreed);
            Assert.AreEqual((words, false), (block.Switch, block.CanSwitch));
            Assert.AreEqual(words.StartsWith("Чтобы"), block.CanAgree);
        }

        var ready = Of(Ready with { Waiting = 2 }, Known, "a1");
        Assert.AreEqual((true, "Клипы, принятые раньше, сами не уйдут. А те, что уже в очереди, начнут выходить: 2 клипа."), (ready.CanSwitch, ready.Switch));
        foreach (var words in new[] { "сами", "видимыми всем", "@invented_one", "всех стримеров" })
            Assert.Contains(words, ready.Consent);
        Assert.IsTrue(Of(On with { HasKey = false }, null).CanSwitch); // off is always possible
    }

    [TestMethod]
    public void Set8_WhatGoesOnNow()
    {
        foreach (var (state, accounts, paused, mark, words) in new (PublishState, TikTokAccount[]?, bool, Mark, string)[]
        {
            (Ready, Known, false, Mark.Nothing, "Публикация выключена|Принятые клипы никуда не уходят."),
            (Ready with { Waiting = 1 }, Known, false, Mark.Nothing, "Публикация выключена|Очередь ждёт включения: 1 клип."),
            (On with { HasKey = false, Problem = "Нет ключа Zernio" }, null, false, Mark.Error, "Клипы не уходят: нет ключа Zernio|Вставьте ключ ниже."),
            (On, [Known[1]], false, Mark.Error, "Выбранный аккаунт TikTok больше не подключён|Подключите его снова или выберите другой."),
            (On with { Problem = "Нет связи с Zernio" }, null, false, Mark.NeedsYou, "Сейчас клипы не уходят|Нет связи с Zernio. Программа попробует снова сама."),
            (On with { Waiting = 1, NextAt = Now }, Known, true, Mark.Held, "Пауза: клипы не уходят|Отправка продолжится, когда вы снимете паузу."),
            (On, Known, false, Mark.Done, "Публикация включена|Очередь пуста. Следующий принятый клип уйдёт в @invented_one."),
            (On with { Waiting = 3, NextAt = Now.AddHours(2) }, Known, false, Mark.Done, "Следующий клип уйдёт сегодня в 14:00|В очереди 3 клипа, аккаунт @invented_one."),
            (On with { Waiting = 3, NextAt = Now.AddHours(22) }, Known, false, Mark.Done, "Следующий клип уйдёт завтра в 10:00|В очереди 3 клипа, аккаунт @invented_one."),
            (On with { Waiting = 3, NextAt = Now }, Known, false, Mark.Done, "Следующий клип уходит сейчас|В очереди 3 клипа, аккаунт @invented_one."),
            (On with { Settings = On.Settings with { Stopped = "База вернулась к копии. Проверьте настройки публикации" } }, Known, false, Mark.NeedsYou,
                "Публикация остановлена и ждёт вас|База вернулась к копии. Проверьте настройки публикации. Очередь пуста. Сейчас задано: аккаунт @invented_one, в сутки не больше 4, не чаще раза в 2 ч, с 10:00 до 22:00."),
            (On with { Waiting = 2, Settings = On.Settings with { Stopped = "Сервис отказал. Сервис не принял клип (402 limit)" } }, null, false, Mark.NeedsYou, // the queue is whole, the name is not known
                "Публикация остановлена и ждёт вас|Сервис отказал. Сервис не принял клип (402 limit). В очереди 2 клипа. Сейчас задано: в сутки не больше 4, не чаще раза в 2 ч, с 10:00 до 22:00. Сначала нужно узнать имя аккаунта: нажмите «Обновить список»."),
        })
        {
            var block = Of(state, accounts, paused: paused);
            Assert.AreEqual((mark, words), (block.Mark, $"{block.Title}|{block.Below}"));
        }

        Assert.AreEqual("Продолжить публикацию в @invented_one", Of(On, Known).Resume);
        Assert.AreEqual("аккаунт без имени", Of(On, Known).Accounts[1].Name);
        Assert.AreEqual("до\n[подпись от нейросети]\n#после", PublishBlock.Example("до", "#после").Text);
        Assert.AreEqual("Имена аккаунтов узнать не получилось. Нет связи с Zernio.", Of(Ready, null, error: "Нет связи с Zernio.").Account);
    }
}
