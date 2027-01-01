using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Screens;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Tests.Twitch;

/// <summary>CHN-3, CHN-7: what the window says about a recording the user asks for.</summary>
public sealed partial class WatchingTests
{
    private HandDesk Desk(KeyState? key = null, bool paused = false, CancellationToken stop = default) =>
        new(Hand, bench.Folder.Clock, log, () => key ?? OverviewTests.Works, () => paused, () => queued++, stop);

    private Task<LinkAnswer> Said(string link, KeyState? key = null, bool paused = false) => Desk(key, paused).PutAsync(Channel_("channel_one").Id, link);

    [TestMethod]
    public async Task Chn7_EveryAnswerHasItsWords()
    {
        Watch();
        Watch("channel_two", 2);
        users[3] = "chuzhoy_primer";
        Passed(101, Now.AddDays(-1));
        Passed(102, Now.AddDays(-1));
        Passed(103, Now.AddDays(-1), 300);
        Passed(104, Now.AddMinutes(-5), 300);
        Passed(105, Now.AddDays(-1));
        uploads.Add(105);
        videos.Add((106, 2, 80106, Hour));
        videos.Add((107, 4, 80107, Hour)); // the owner has no name in the answer

        foreach (var wrong in new[] { "", "запись", "https://primer.test/videos/101", "https://www.twitch.tv/channel_one" })
            Assert.AreEqual(new LinkAnswer("Нужна ссылка на запись, например twitch.tv/videos/1000000001, или её номер."), await Said(wrong));
        Assert.IsEmpty(asked); // WATCH-5: nothing but a link or a number
        Assert.AreEqual(new LinkAnswer("Это запись другого канала: channel_two. Обработать её можно на экране того канала."), await Said("106"));
        Assert.AreEqual(new LinkAnswer("Это запись другого канала. Обработать её можно на экране того канала."), await Said("107"));
        Assert.AreEqual(new LinkAnswer("Это не запись стрима, а нарезка или загруженное видео. Такие программа не берёт."), await Said("105"));
        Assert.AreEqual(new LinkAnswer("Twitch не находит эту запись. Возможно, её удалили. Проверьте ссылку."), await Said("999"));
        twitch = _ => throw new TwitchException(null, inner: new HttpRequestException());
        Assert.AreEqual(new LinkAnswer("Нет связи с Twitch. Ссылка осталась в поле, попробуйте ещё раз позже."), await Said("101"));
        Assert.AreEqual(new LinkAnswer("Не найден ключ Twitch, поэтому запись не проверить. Подробности — в настройках."), await Said("101", OverviewTests.NoKey));
        Assert.AreEqual(new LinkAnswer("Twitch не принял ключ, поэтому запись не проверить. Подробности — в настройках."), await Said("101", OverviewTests.Works with { Copy = KeyCopy.Rejected }));
        twitch = _ => throw new TwitchException(500);
        Assert.AreEqual(new LinkAnswer("Twitch ответил ошибкой. Ссылка осталась в поле, попробуйте ещё раз позже."), await Said("101"));
        Assert.AreEqual(new LinkAnswer("Twitch ответил ошибкой. Попробуйте ещё раз позже."), await Desk().PutAsync(Channel_("channel_one").Id, "101", isLast: true)); // no link was typed
        twitch = _ => throw new InvalidDataException();
        Assert.AreEqual(new LinkAnswer("Не получилось: ошибка программы. Подробности — в техническом журнале, папка logs."), await Said("101"));
        twitch = _ => null;
        Queue_();
        Assert.AreEqual(0, queued);

        Assert.AreEqual(new LinkAnswer("Запись в очереди.", Done: true), await Said("https://www.twitch.tv/videos/101 "));
        Assert.AreEqual(new LinkAnswer("Запись в очереди. Программа на паузе: скачивание начнётся, когда вы снимете паузу.", Done: true), await Said("102", paused: true));
        Assert.AreEqual(2, queued);
        Assert.AreEqual(new LinkAnswer("Эта запись уже в списке."), await Said("101"));
        Assert.AreEqual(new LinkAnswer("Запись короче 10 минут, программа её пропустила. Если она нужна, откройте её в списке и нажмите «Всё равно обработать».", Done: true), await Said("103"));
        Assert.AreEqual(new LinkAnswer("Запись ещё не готова. Программа подождёт и сама решит: от 10 минут — в очередь, короче — пропустит.", Done: true), await Said("104"));
        Queue_(101, 102);
        Assert.AreEqual(2, queued);
    }

    [TestMethod]
    public async Task Chn3_TheLastRecordingOrWeDoNotKnow()
    {
        Watch();
        bench.Folder.Clock.Zone = TimeZoneInfo.CreateCustomTimeZone("x", TimeSpan.FromHours(3), "x", "x");
        var channel = Channel_("channel_one").Id;
        Assert.AreEqual(new LastAnswer(null), await Desk().LastAsync(channel));
        Passed(101, Now.AddDays(-2));
        var (offer, again) = await Desk().LastAsync(channel);
        Assert.AreEqual(("101", Now.AddDays(-2).AddSeconds(-Hour), TimeSpan.FromHours(3), Hour, false), (offer!.Id, offer.StartedAt, offer.StartedAt.Offset, (int)offer.Seconds, again));
        Assert.AreEqual("2,6 ГБ", $"{offer.Bytes / (double)(1L << 30):0.0} ГБ".Replace('.', ','));

        foreach (var why in new Exception[] { new RecordingGoneException("x", sure: false), new RecordingGoneException("x", notReady: true), new InvalidDataException("x") })
        {
            closed[101] = why;
            Assert.AreEqual(new LastAnswer(null, AskAgain: true), await Desk().LastAsync(channel));
        }

        closed[101] = new RecordingGoneException("x"); // only for subscribers
        Assert.AreEqual(new LastAnswer(null), await Desk().LastAsync(channel));
        twitch = _ => throw new TwitchException(null);
        Assert.AreEqual(new LastAnswer(null, AskAgain: true), await Desk().LastAsync(channel));
    }

    /// <summary>The exit in the middle of a question: it is over before the base is closed, and nothing is thrown into the window.</summary>
    [TestMethod]
    public async Task Chn7_TheExitWaitsForTheQuestion()
    {
        Watch();
        Passed(101, Now.AddDays(-1));
        using var stop = new CancellationTokenSource();
        var asks = new TaskCompletionSource();
        var desk = new HandDesk(new ByHand(bench.Folder.Data, bench.Around, async (_, cancel) =>
        {
            asks.SetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            return default;
        }, (_, _) => throw new InvalidOperationException()), bench.Folder.Clock, log, () => null, () => false, () => queued++, stop.Token);
        var put = desk.PutAsync(Channel_("channel_one").Id, "101");
        await asks.Task;
        var exit = desk.FinishAsync();
        Assert.IsFalse(exit.IsCompleted);
        await stop.CancelAsync();
        await exit;
        Assert.IsTrue(put.IsCompletedSuccessfully);
        Queue_();
    }
}
