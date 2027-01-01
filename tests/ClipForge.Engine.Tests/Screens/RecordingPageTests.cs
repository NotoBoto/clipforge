using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Tests.Pipeline;
using static ClipForge.Engine.Screens.ScreenAction;

namespace ClipForge.Engine.Tests.Screens;

[TestClass]
public class RecordingPageTests
{
    internal const string Id = "1000000001";
    internal static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.FromHours(3));

    /// <summary>A recording whose steps are done up to this one; from the layout on, ten clips, and this one is the fourth.</summary>
    internal static RecordingItem Item(StepName at, StepState state, string? reason = null, long attempts = 0, double endedBefore = 0, string chat = "yes",
        int others = 9, bool begun = true)
    {
        long id = 0;
        List<StepRow> steps = [.. Enum.GetValues<StepName>().Where(n => n < StepName.Layout).Select(n => Row(n, null, n < at, n == at))];
        List<ClipItem> clips = [];
        if (at >= StepName.Layout)
            for (var n = 1; n <= 10; n++)
            {
                var clip = new Guid(n, 0, 0, new byte[8]);
                var done = at.IsCheck() || (n != 4 && (n < 4 ? n : n - 1) <= others);
                steps.AddRange([Row(StepName.Layout, clip, done || (n == 4 && at > StepName.Layout), n == 4 && at == StepName.Layout), Row(StepName.Render, clip, done, n == 4 && at == StepName.Render)]);
                clips.Add(new(clip, n * 1300, (n * 1300) + 20 + (n * 3), 80 + n, "Спор о ладье закончился смехом", n == 3 ? "" : $"Спор о ладье, часть {n}",
                    done || state == StepState.Done ? $@"D:\Primer\clips\{clip}.mp4" : null));
            }

        if (at.IsCheck())
            steps.AddRange(Bench.CheckSteps.Select(n => Row(n, null, n < at, n == at)));
        return new(new(Id, null, chat, false, steps), "primer_studio", "primer_studio", Now, new(2026, 12, 25, 19, 5, 0, TimeSpan.FromHours(3)), 15120)
        {
            Title = "Вечер разговоров и шахмат",
            VideoBytes = at == StepName.Video && state != StepState.Done ? null : 11_703_000_000,
            Clips = clips,
        };

        StepRow Row(StepName name, Guid? clip, bool isDone, bool isThis) => new(++id, Id, clip, name, isDone ? StepState.Done : isThis ? state : StepState.Queued,
            isThis ? attempts : 0, 0, 0, isThis ? reason : null, isDone || (isThis && begun), isThis && endedBefore > 0 ? Now.AddMinutes(-endedBefore) : null, false);
    }

    internal static RecordingItem With(RecordingItem item, Func<RecordingRow, RecordingRow> change) => item with { Row = change(item.Row) };

    internal static WatchedStream Stream(StreamState state, long id = 1, string? recording = null, int rejected = 0, bool wasNotReady = false, bool cancelled = false) =>
        new("channel", "4000000001", Now.AddHours(-5), state) { Id = id, RecordingId = recording, Rejected = rejected, WasNotReady = wasNotReady, Cancelled = cancelled, Title = "Вечер" };

    internal static RecordingsState State(RecordingItem? item, params WatchedStream[] streams) =>
        new(item is null ? [] : [item]) { At = Now, Streams = [.. streams.Select(s => new StreamItem(s, "primer_studio"))] };

    internal const string Card = "занято 6246 МиБ, нужно не больше 4000; 81 °C, нужно не больше 78";
    internal const string Stop = "остановлен: занято {0} МиБ, нужно меньше 11900; {1} °C, нужно меньше 83; 3 раза подряд";

    /// <summary>Every row of the table REC-1 about a recording: the words, the icon, the buttons besides "do not process".</summary>
    internal static IEnumerable<(string Name, RecordingItem Item, bool Paused, string Line, Mark Mark, ScreenAction Can)> Rows()
    {
        var done = Item(StepName.Render, StepState.Done);
        var off = Item(StepName.Render, StepState.Cancelled, others: 3);
        off = With(off, r => r with { Steps = [.. r.Steps.Select(s => s.State == StepState.Queued ? s with { State = StepState.Cancelled } : s)] });
        yield return ("queue", Item(StepName.Speech, StepState.Queued, begun: false), false, "В очереди", Mark.Waits, DoNotProcess);
        yield return ("queue-paused", Item(StepName.Speech, StepState.Queued, begun: false), true, "В очереди, начнётся после паузы", Mark.Waits, DoNotProcess | Resume);
        yield return ("running", Item(StepName.Speech, StepState.Running), false, "Распознаётся речь: 2 ч 30 мин из 4 ч 12 мин", Mark.Works, DoNotProcess);
        yield return ("running-clips", Item(StepName.Render, StepState.Running, others: 3), false, "Собираются клипы: 3 из 10", Mark.Works, DoNotProcess);
        yield return ("running-paused", Item(StepName.Speech, StepState.Queued), true, "На паузе, шаг «Распознать речь»", Mark.Held, DoNotProcess | Resume);
        yield return ("stopping", Item(StepName.Speech, StepState.Running), true, "Останавливается, шаг «Распознать речь»", Mark.Held, DoNotProcess | Resume);
        yield return ("again-video", Item(StepName.Video, StepState.Queued, "нет сети", 2, 1), false, "Видео не скачалось, повторим через 9 минут", Mark.Held, DoNotProcess);
        yield return ("again-chat", Item(StepName.Chat, StepState.Queued, "нет сети", 1, 0.5), false, "Чат не скачался, повторим через минуту", Mark.Held, DoNotProcess);
        yield return ("card", Item(StepName.Selection, StepState.WaitsForGpu, Card.Replace("81", "60")), false, "Ждёт видеокарту: занято 6,1 ГБ, нужно не больше 3,9", Mark.Held, DoNotProcess);
        yield return ("card-hot", Item(StepName.Selection, StepState.WaitsForGpu, Card.Replace("6246", "900")), false, "Ждёт, пока остынет видеокарта: 81 °C, нужно 78", Mark.Held, DoNotProcess);
        yield return ("card-both", Item(StepName.Selection, StepState.WaitsForGpu, Card), false,
            "Ждёт видеокарту: занято 6,1 ГБ, нужно не больше 3,9. Ждёт, пока остынет видеокарта: 81 °C, нужно 78", Mark.Held, DoNotProcess);
        yield return ("card-silent", Item(StepName.Selection, StepState.WaitsForGpu, "видеокарта не отвечает"), false, "Ждёт ответа видеокарты", Mark.Held, DoNotProcess);
        yield return ("space", Item(StepName.Video, StepState.WaitsForSpace, "свободно 12.5 ГиБ, нужно 41.8 ГиБ"), false, "Ждёт места: нужно 41,8 ГБ, свободно 12,5", Mark.NeedsYou, DoNotProcess | FreeSpace);
        yield return ("space-ended", Item(StepName.Speech, StepState.WaitsForSpace, "место кончилось посреди шага: свободно 1.5 ГиБ, нужно 5 ГиБ"), false,
            "Место кончилось во время шага", Mark.NeedsYou, DoNotProcess | FreeSpace);
        yield return ("limit", Item(StepName.Video, StepState.WaitsForLimit, "занято 195.3 ГиБ, нужно ещё 10.7 ГиБ, предел 200 ГиБ"), false, "Ждёт места: записи дошли до предела 200 ГБ", Mark.NeedsYou, DoNotProcess | OpenDisk);
        yield return ("camera", Item(StepName.Selection, StepState.WaitsForCamera), false, "Ждёт отметки камеры", Mark.NeedsYou, DoNotProcess | MarkCamera);
        yield return ("words", Item(StepName.Selection, StepState.WaitsForSwearWords, "в словаре брани нет слов"), false, "Ждёт словаря брани", Mark.NeedsYou, DoNotProcess | CheckAgain | OpenData);
        yield return ("restored", Item(StepName.Speech, StepState.WaitsAfterRestore), false, "Ждёт вас после возврата к копии", Mark.NeedsYou, DoNotProcess | Continue);
        yield return ("error", Item(StepName.Speech, StepState.Failed, "программа закончилась с кодом 1", 3), false, "Ошибка: речь не распозналась", Mark.Error, DoNotProcess | Retry | OpenLogs);
        yield return ("error-paused", Item(StepName.Speech, StepState.Failed, "программа закончилась с кодом 1", 3), true, "Ошибка: речь не распозналась", Mark.Error, DoNotProcess | Retry | OpenLogs | Resume);
        yield return ("error-path", Item(StepName.Speech, StepState.Failed, "путь python из settings.json не найден", 1), false,
            "Ошибка: в settings.json неверный путь", Mark.Error, DoNotProcess | Retry | OpenLogs | OpenData);
        yield return ("error-clip", Item(StepName.Render, StepState.Failed, "программа закончилась с кодом 1", 3), false, "Ошибка: клип 4 не собрался, остальные готовы", Mark.Error, DoNotProcess | Retry | OpenLogs);
        yield return ("error-clip-queue", Item(StepName.Render, StepState.Failed, "программа закончилась с кодом 1", 3, others: 2), false,
            "Ошибка: клип 4 не собрался, ещё 2 готовы. В очереди", Mark.Error, DoNotProcess | Retry | OpenLogs);
        yield return ("gone-deleted", Item(StepName.Video, StepState.Unavailable, "запись удалена"), false, "Недоступна: удалена на Twitch", Mark.Nothing, DoNotProcess | CheckAgain);
        yield return ("gone-closed", Item(StepName.Video, StepState.Unavailable, "запись только для подписчиков"), false, "Недоступна: открыта не всем", Mark.Nothing, DoNotProcess | CheckAgain);
        yield return ("gone-live", Item(StepName.Video, StepState.Unavailable, "стрим ещё идёт, или запись не готова"), false, "Недоступна: стрим ещё идёт", Mark.Nothing, DoNotProcess | CheckAgain);
        yield return ("gone-unclear", Item(StepName.Video, StepState.Unavailable, "Twitch не отдал запись: удалена, закрыта или сбой; можно повторить"), false,
            "Недоступна: Twitch не отдал запись. Она удалена, закрыта или у Twitch сбой; можно повторить", Mark.NeedsYou, DoNotProcess | Retry);
        yield return ("off", off, false, "Вы отменили обработку, 3 клипа готовы", Mark.Nothing, Requeue);
        yield return ("off-early", Item(StepName.Video, StepState.Cancelled) is var early ? With(early, r => r with { Steps = [.. r.Steps.Select(s => s with { State = StepState.Cancelled })] }) : null!, false,
            "Вы отменили обработку", Mark.Nothing, Requeue);
        yield return ("off-deleted", With(off, r => r with { VideoDeleted = true }) with { VideoBytes = null }, false, "Отменено: видео удалено", Mark.Nothing, None);
        yield return ("off-left", With(off, r => r with { VideoDeleted = true }), false, "Отменено: видео удалено, но файл остался", Mark.NeedsYou, DeleteAgain);
        yield return ("done", done, false, "Готово: 10 клипов", Mark.Done, None);
        yield return ("done-close", done with { Clips = [.. done.Clips.Select((c, n) => c with { Start = 9000 + (n * 60), End = 9030 + (n * 60) })] }, false, "Готово: 10 клипов", Mark.Done, None);
        yield return ("done-chat-empty", With(done, r => r with { Chat = "empty" }), false, "Готово: 10 клипов, чат пуст", Mark.Done, None);
        yield return ("done-no-chat", With(done, r => r with { Chat = "none" }), false,
            "Готово: 10 клипов. Чат не скачался, клипы сделаны без него. Делать ничего не нужно", Mark.NeedsYou, None);
        yield return ("done-left", With(done, r => r with { VideoDeleted = true }), false, "Готово: 10 клипов. Видео удалено, но файл остался", Mark.NeedsYou, DeleteAgain);
        yield return ("done-deleted", With(done, r => r with { VideoDeleted = true }) with { VideoBytes = null }, false, "Готово: 10 клипов", Mark.Done, None);
        yield return ("no-moments", With(Item(StepName.Selection, StepState.Done), r => r with { NoClipsReason = "модель не предложила ни одного клипа" }), false,
            "Готово, подходящих моментов нет", Mark.Done, None);
        yield return ("no-speech", With(Item(StepName.Speech, StepState.Done), r => r with { NoClipsReason = "в записи нет речи" }), false, "Готово, речи в записи нет", Mark.Done, None);
        yield return ("back-to-waiting", Item(StepName.Video, StepState.Queued) with { Stream = Stream(StreamState.WaitsForRecording, recording: Id) }, false,
            "Стрим закончился, ждём запись", Mark.Waits, DoNotProcess);
        yield return ("not-ready", Item(StepName.Video, StepState.Queued) with { Stream = Stream(StreamState.NotReady, recording: Id, rejected: 2) }, false,
            "Запись не готова: скачали дважды, оба раза она ещё менялась", Mark.NeedsYou, DoNotProcess | CheckAgain);
        yield return ("queued-stream", Item(StepName.Video, StepState.Queued) with { Stream = Stream(StreamState.Queued, recording: Id) }, false, "В очереди", Mark.Waits, DoNotProcess);
    }

    /// <summary>The rows of REC-1 about a stream; the recording of the row before it is there or not.</summary>
    internal static IEnumerable<(string Name, RecordingsState State, string Line, Mark Mark, ScreenAction Can)> Streams()
    {
        yield return ("stream-live", State(null, Stream(StreamState.Live)), "Стрим идёт, запись появится после него", Mark.Waits, DoNotProcess);
        yield return ("stream-waits", State(null, Stream(StreamState.WaitsForRecording)), "Стрим закончился, ждём запись", Mark.Waits, DoNotProcess);
        yield return ("stream-not-ready", State(null, Stream(StreamState.NotReady)), "Запись не готова: Twitch не закончил её за сутки", Mark.NeedsYou, CheckAgain | DoNotProcess);
        yield return ("stream-none", State(null, Stream(StreamState.NoRecording)), "Записи нет: Twitch не выложил её за час", Mark.Nothing, CheckAgain);
        yield return ("stream-short", State(null, Stream(StreamState.Skipped)), "Пропущена: короче 10 минут", Mark.Nothing, ProcessAnyway);
        yield return ("stream-off", State(null, Stream(StreamState.WaitsForRecording, cancelled: true)), "Вы отменили обработку", Mark.Nothing, Requeue);
        yield return ("stream-rest", State(Item(StepName.Render, StepState.Done), Stream(StreamState.Queued, 1, Id), Stream(StreamState.NoRecording, 2)),
            "Эфир продолжился, но отдельной записи нет: остаток не обработан", Mark.Nothing, CheckAgain);
        yield return ("stream-rest-whole", State(Item(StepName.Render, StepState.Done), Stream(StreamState.Queued, 1, Id, wasNotReady: true), Stream(StreamState.NoRecording, 2)),
            "Эфир продолжился, отдельной записи нет", Mark.Nothing, CheckAgain);
        yield return ("stream-rest-waits", State(Item(StepName.Video, StepState.Queued), Stream(StreamState.Queued, 1, Id), Stream(StreamState.NoRecording, 2)),
            "Эфир продолжился, отдельной записи нет", Mark.Nothing, CheckAgain);
    }

    internal static RecordingsState Going(RecordingItem item) => State(item) with { Going = new(3, new(9000, 15120)) };

    [TestMethod]
    public void Rec1_EveryRowOfTheTable()
    {
        foreach (var (name, item, paused, line, mark, can) in Rows())
        {
            var words = RecordingWords.Of(Going(item), item, paused);
            Assert.AreEqual((line, mark, can), (words.Line, words.Mark, words.Can), name);
            foreach (var one in words.Boxes)
                Assert.AreEqual(ScreenAction.None, one.Can & ~words.Can, name);
        }

        foreach (var (name, state, line, mark, can) in Streams())
        {
            var words = RecordingWords.Of(state, state.Streams[^1]);
            Assert.AreEqual((line, mark, can), (words.Line, words.Mark, words.Can), name);
            Assert.IsNotEmpty(RecordingPage.Of(new ScreenState(state), state.Streams[^1].Row.Id)!.Boxes, name);
        }
    }

    [TestMethod]
    public void Rec1_NoStateIsWithoutWords()
    {
        foreach (var step in Enum.GetValues<StepName>())
            foreach (var state in Enum.GetValues<StepState>())
                foreach (var paused in new[] { false, true })
                {
                    var item = Item(step, state);
                    Assert.AreNotEqual("", RecordingWords.Of(State(item), item, paused).Line, $"{step} {state}");
                    Assert.HasCount(state == StepState.Unavailable ? 0 : 8, RecordingPage.Of(new ScreenState(State(item), Paused: paused), Id)!.Steps);
                }

        foreach (var state in Enum.GetValues<StreamState>())
            Assert.AreNotEqual("", RecordingWords.Of(State(null), new StreamItem(Stream(state), "")).Line, $"{state}");
        CollectionAssert.IsSubsetOf(Enum.GetValues<RecordingState>(), Rows().Select(r => r.Item.Row.State).Distinct().ToList());
    }

    /// <summary>REC-6: nothing lets a clip out or deletes it. UI-10: nothing of the inside is said.</summary>
    [TestMethod]
    public void Rec6_OnlyKnownButtonsAndNoInnerWords()
    {
        CollectionAssert.AreEqual(new[]
        {
            "Проверить ещё раз", "Продолжить обработку", "Всё равно обработать", "Вернуть в очередь", "Отметить камеру", "Освободить место",
            "Открыть папку данных", "Повторить", "Открыть технический журнал", "Удалить файл ещё раз", "Снять паузу", "Не обрабатывать эту запись", "Пауза", "Открыть место на диске", "Понятно",
        }, ((ScreenAction)~0).Each().Select(ScreenActions.Of).ToList());
        foreach (var said in Rows().Select(r => RecordingPage.Of(new ScreenState(Going(r.Item), Paused: r.Paused), Id)! is var page ? (page with { Deletion = null }).ToString() + page.Deletion?.Title + page.Deletion?.Text + string.Join('\n', RecordingWords.Of(Going(r.Item), r.Item).Boxes) : ""))
        {
            Assert.DoesNotContain(Id, said);
            Assert.DoesNotContain("retry", said);
            Assert.DoesNotContain("ГиБ", said); // UI-6
        }
    }

    [TestMethod]
    public void Rec1_HowTheRecordingIsNamed()
    {
        var item = Item(StepName.Speech, StepState.Queued);
        Assert.AreEqual(("Вечер разговоров и шахмат", "25 декабря, 19:05 · 4 ч 12 мин"), Named(item));
        Assert.AreEqual(("Стрим 25 декабря", "25 декабря, 19:05 · 4 ч 12 мин"), Named(item with { Title = null }));
        Assert.AreEqual(("Запись, добавлена 26 декабря", ""), Named(item with { Title = null, StartedAt = null, LengthS = null }));
        Assert.AreEqual("Стрим 25 декабря 2025", Named(item with { Title = null, StartedAt = item.StartedAt!.Value.AddYears(-1) }).Item1);

        static (string, string) Named(RecordingItem item) => RecordingPage.Of(new ScreenState(State(item)), Id)!.Head is var head ? (head.Title, head.Below) : default;
    }

    [TestMethod]
    [DataRow("нужен полный путь к whisper в settings.json", "В settings.json нужен полный путь", "Нужен полный путь к «whisper»: вместе с диском и папками. Шаг не запускался.", StepName.Speech)]
    [DataRow("нужен полный путь к ffmpeg в settings.json", "В settings.json нужен полный путь", "Нужен полный путь к «ffmpeg»: вместе с диском и папками. Скачивание не начиналось.", StepName.Video)]
    [DataRow("путь python из settings.json не найден", "В settings.json неверный путь", "Путь «python» ведёт к файлу, которого нет. Шаг не запускался.", StepName.Render)]
    [DataRow("путь twitch_downloader из settings.json не найден", "В settings.json неверный путь", "Путь «twitch_downloader» ведёт к файлу, которого нет. Шаг не запускался.", StepName.Chat)]
    [DataRow("TwitchDownloader (videodownload): программа закончилась с кодом 1: нет связи с Twitch", "Видео не скачалось", "Попыток было 3, между ними паузы 1 и 10 минут.", StepName.Video)]
    [DataRow("video.mp4: длина 100 с, а у записи 15120 с", "Видео скачалось не целиком", "Попыток было 3.", StepName.Video)]
    [DataRow("место кончилось посреди шага: свободно 1 ГиБ, нужно 5 ГиБ; 3 раза подряд", "Место на диске кончалось три раза", "Шаг «Распознать речь» три раза подряд останавливался: на диске", StepName.Speech)]
    [DataRow("остановлен: занято 11950 МиБ, нужно меньше 11900; 70 °C, нужно меньше 83; 3 раза подряд", "Не хватило видеопамяти", "не меньше 11,6 ГБ", StepName.Selection)]
    [DataRow("остановлен: занято 9000 МиБ, нужно меньше 11900; 84 °C, нужно меньше 83; 3 раза подряд", "Видеокарта перегревалась", "до 83 °C", StepName.Speech)]
    [DataRow("остановлен: видеокарта не отвечает; 3 раза подряд", "Видеокарта не отвечала", "сколько видеопамяти занято", StepName.AlertTexts)]
    [DataRow("ответы модели не разобраны: first — 30 из 100", "Моменты не выбрались", "нельзя разобрать", StepName.Selection)]
    [DataRow("профиль не читается: строка 3, поле camera", "Профиль канала не читается", "ошибка. Попыток было 3.", StepName.Selection)]
    [DataRow("нечто новое", "Донаты не прочитались", "Попыток было 3.", StepName.AlertTexts)]
    public void Rec3_TheReasonIsTheRealOne(string reason, string title, string why, StepName step)
    {
        var box = RecordingWords.Of(State(null), Item(step, StepState.Failed, reason, 3)).Boxes.Single();
        Assert.AreEqual(title, box.Title);
        Assert.Contains(why, box.Text);
        Assert.IsTrue(box.Can.HasFlag(OpenLogs));
    }

    [TestMethod]
    public void Rec3_ClipsThatFailedForOneReasonSayItTogether()
    {
        var item = Item(StepName.Render, StepState.Failed, "программа зависла и закрыта", 3);
        var second = item.Row.Steps[^1];
        item = With(item, r => r with { Steps = [.. r.Steps.SkipLast(1), second with { State = StepState.Failed, Reason = "программа закончилась с кодом 1", Attempts = 3 }] });
        Assert.AreEqual("Ошибка: клипы 4, 10 не собрались, остальные готовы", RecordingWords.Of(State(item), item).Line);
        item = With(item, r => r with { Steps = [.. r.Steps.SkipLast(1), second with { State = StepState.WaitsForSpace, Reason = "свободно 1 ГиБ, нужно 5 ГиБ" }] });
        Assert.AreEqual("Ошибка: клип 4 не собрался, ещё 8 готовы. Ждёт места: нужно 5 ГБ, свободно 1", RecordingWords.Of(State(item), item).Line); // all the reasons
    }

    /// <summary>REC-3: what the code of the engine can write as a reason is looked for in the code itself, so a new one without words fails here.</summary>
    [TestMethod]
    public void Rec3_EveryReasonOfTheEngineHasWords()
    {
        var engine = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "..", "src", "ClipForge.Engine"));
        var written = new Regex(""""(?:new (?:StepResult\.)?(?:Failed|Error)\(|new (?:Settings|Refused)Exception\(|GiveUp\(\w+, |Save\(clip, \[\], |"", \[\], |RefusedException Unclear\(\) => new\(|Stopped\("\w+", [\w.]+, |NoQuality = )\$?"([^"]*[а-яё][^"]*)"""");
        var reasons = new[] { @"Pipeline\Work", @"Pipeline\IStep.cs", @"Pipeline\Loop.cs", "Checks", "Llm", @"Sources", "Channels", @"Data\DataFolder.cs" }.Select(p => Path.Combine(engine, p))
            .SelectMany(p => File.Exists(p) ? [p] : Directory.GetFiles(p, "*.cs"))
            .SelectMany(f => written.Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Where(r => r is not ("номер записи должен состоять из цифр" or "такого канала нет; сначала channel set")).ToList(); // only when a recording is added
        Assert.IsGreaterThan(25, reasons.Count, string.Join('\n', reasons));
        // The commas of the loop: a file by its name, the reason of the guard, the room; the name of a path.
        string Filled(string reason) => Regex.Replace(reason.Replace("{reason}", "занято 11950 МиБ, нужно меньше 11900; 70 °C, нужно меньше 83")
            .Replace("{Path.GetFileName(bad.Path)}", "video.mp4").Replace("{otherwise}", "модель не ответила").Replace("{command}", "info"), @"\{(?:[^{}]|\{[^{}]*\})*\}", "x1");
        var unknown = reasons.Select(Filled).Select(r => r.StartsWith("остановлен") ? r + "; 3 раза подряд" : r).Where(r => !Errors.Knows(r)).ToList();
        Assert.IsEmpty(unknown, string.Join('\n', unknown));
        foreach (var file in new[] { "video.mp4: не читается как видео", "transcript.jsonl: строка 5 не читается как JSON", "alerts.json: не читается как JSON", "a-1.json: не лист монтажа", "alerts: файла нет",
            "модель не загрузилась за 10 мин", "готовый файл пропал, попытки кончились" })
            Assert.IsTrue(Errors.Knows(file), file);
        Assert.IsFalse(Errors.Knows("нечто новое"));

        // SRC-3: a clear answer has words of its own and not those of an unclear one.
        var gone = Regex.Matches(File.ReadAllText(Path.Combine(engine, @"Sources\TwitchDownloader.cs")), @"RecordingGoneException\(""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.HasCount(2, gone);
        foreach (var reason in gone)
            Assert.AreEqual("Запись недоступна", RecordingWords.Of(State(null), Item(StepName.Video, StepState.Unavailable, reason)).Boxes[0].Title, reason);
    }

    private static string Here([CallerFilePath] string path = "") => path;

    [TestMethod]
    public void Rec2_TheChatIsInTheSteps()
    {
        Assert.AreEqual(("Чат пуст: сообщений в записи нет. Это не ошибка", Mark.Done), Chat(Item(StepName.Speech, StepState.Running, chat: "empty")));
        Assert.AreEqual(("Не получилось. Моменты выбираются без чата", Mark.NeedsYou), Chat(Item(StepName.Selection, StepState.Running, chat: "none")));
        var later = Item(StepName.Speech, StepState.Running, chat: null!);
        later = With(later, r => r with { Steps = [.. r.Steps.Select(s => s.Name == StepName.Chat ? s with { State = StepState.Queued, Attempts = 2, FinishedAt = Now } : s)] });
        Assert.AreEqual(("Не скачался дважды. Третья попытка — перед выбором моментов, запись пока идёт дальше", Mark.Held), Chat(later));
        Assert.AreEqual("Распознаётся речь: 2 ч 30 мин из 4 ч 12 мин", RecordingWords.Of(Going(later), later).Line);

        var box = RecordingWords.Of(State(null), With(Item(StepName.Render, StepState.Done), r => r with { Chat = "none" })).Boxes.Single();
        Assert.AreEqual(("Чат скачать не удалось", "Клипы сделаны без него: выбор мог получиться хуже. Делать ничего не нужно."), (box.Title, box.Text));

        Assert.AreEqual("В очереди", RecordingPage.Of(new ScreenState(State(Item(StepName.Speech, StepState.Queued))), Id)!.Steps[2].Note);

        static (string, Mark) Chat(RecordingItem item) => RecordingPage.Of(new ScreenState(Going(item)), Id)!.Steps[1] is var chat ? (chat.Note, chat.Mark) : default;
    }

    [TestMethod]
    public void Rec6_TheClips()
    {
        var item = Item(StepName.Render, StepState.Done);
        var page = RecordingPage.Of(new ScreenState(State(item)), Id)!;
        Assert.AreEqual("10 клипов", page.Head.Clips);
        Assert.AreEqual(new ClipRow("1. Спор о ладье, часть 1", "0:21:40 · 23 с", "Спор о ладье закончился смехом. Балл 81.", $@"D:\Primer\clips\{item.Clips[0].Id}.mp4"), page.Clips[0]);
        Assert.AreEqual("3. Без подписи", page.Clips[2].Title);
        Assert.AreEqual(new TapeMark("1", 1300 / 15120.0, 23 / 15120.0, "Клип 1, 0:21:40"), page.Tape.Marks[0]);

        var late = item with { LengthS = 100_000, Clips = [item.Clips[0] with { Start = 94_205.9, End = 94_230 }, .. item.Clips.Skip(1)] }; // more than a day
        page = RecordingPage.Of(new ScreenState(State(late)), Id)!;
        Assert.AreEqual(("26:10:05 · 24 с", "27 ч 47 мин"), (page.Clips[0].Below, page.Tape.Length));

        // A deleted clip is not shown, the numbers of the others stay.
        item = With(item, r => r with { Steps = [.. r.Steps.Select(s => s.Clip == item.Clips[1].Id ? s with { ClipDeleted = true } : s)] });
        page = RecordingPage.Of(new ScreenState(State(item)), Id)!;
        CollectionAssert.AreEqual(new[] { "1", "3", "4" }, page.Clips.Take(3).Select(c => c.Title.Split('.')[0]).ToList());
        Assert.AreEqual("Готово: 9 клипов", RecordingWords.Of(State(item), item).Line);
    }

    /// <summary>The whole way with imitations: the words are made from what the loop really writes to the base.</summary>
    [TestMethod]
    public async Task Rec1_TheLoopAndTheScreenAgree()
    {
        using var bench = new Bench();
        await bench.FillAsync();
        RecordingPage Page() => RecordingPage.Of(new(bench.Look(RecordingsState.Read)), Bench.First)!;
        string Line() => bench.Look(RecordingsState.Read) is var state ? RecordingWords.Of(state, state.Items[0]).Line : "";
        List<string> seen = [];
        bench.OnWait = () => seen.Add(Line());
        bench.Free = () => seen.Count == 0 ? 3 * Bench.GiB : 1000 * Bench.GiB;
        bench.Card = () => seen.Count switch { < 3 => new(6246, 50), 3 => new(900, 81), 4 => null, _ => new(900, 45) };
        bench.Behaviors[StepName.Video] = (_, start, _) => Task.FromResult<StepResult?>(start == 1 ? new StepResult.Failed("нет сети") : null);
        await bench.DoAsync("run");
        CollectionAssert.AreEqual(new[]
        {
            "Ждёт места: нужно 20 ГБ, свободно 3", "Видео не скачалось, повторим через минуту", "Ждёт видеокарту: занято 6,1 ГБ, нужно не больше 3,9",
            "Ждёт, пока остынет видеокарта: 81 °C, нужно 78", "Ждёт ответа видеокарты",
        }, seen);
        var page = Page();
        Assert.AreEqual("Готово: 2 клипа", Line());
        Assert.AreEqual(("Запись, добавлена 26 декабря", "2 клипа"), (page.Head.Title, page.Head.Clips));
        Assert.IsTrue(page.Clips.All(c => File.Exists(c.ClipFile)));
        Assert.AreEqual("Пропущен: место доната не отмечено", page.Steps[3].Note);

        File.Delete(page.Clips[0].ClipFile!);
        Assert.IsNull(Page().Clips[0].ClipFile);
        using (File.Open(bench.Folder.Data.Video(Bench.First), FileMode.Open, FileAccess.Read, FileShare.Read)) // DEL-4: held by a player
            Assert.AreEqual(1, (await bench.DoAsync($"delete video {Bench.First} --yes")).Code);
        Assert.AreEqual("Готово: 2 клипа. Видео удалено, но файл остался", Line());
        await bench.DoAsync($"delete video {Bench.First} --yes");
        Assert.AreEqual("Готово: 2 клипа", Line());
        Assert.AreEqual("Видео записи удалено.", Page().Head.VideoGone);
    }

    /// <summary>A stream comes with the recording it gave, and its title and the local time are read.</summary>
    [TestMethod]
    public async Task Rec1_TheStreamOfTheRecordingIsRead()
    {
        using var bench = new Bench();
        bench.Folder.Clock.Zone = TimeZoneInfo.CreateCustomTimeZone("+3", TimeSpan.FromHours(3), null, null);
        await bench.FillAsync();
        using (var database = bench.Folder.Open())
            database.Write(transaction =>
            {
                var channel = database.Connection.Scalar<string>("SELECT id FROM channels")!;
                WatchedStream.Add(transaction, Stream(StreamState.WaitsForRecording, recording: Bench.First) with { ChannelId = channel });
                database.Connection.Execute("UPDATE recordings SET title = 'Вечер', stream_started_at = '2026-12-25T16:05:00.000Z', length_s = 900");
            });
        var state = bench.Look(RecordingsState.Read);
        Assert.AreEqual("Стрим закончился, ждём запись", RecordingWords.Of(state, state.Items[0]).Line);
        var page = RecordingPage.Of(new(state), Bench.First)!;
        Assert.AreEqual(("Вечер", "25 декабря, 19:05 · 15 мин"), (page.Head.Title, page.Head.Below));
        Assert.IsEmpty(page.Steps);
        Assert.AreEqual("channel_one", state.Streams.Single().Channel);
    }

    [TestMethod]
    public async Task Rec1_TheProgressComesFromTheStep()
    {
        using var bench = new Bench();
        await bench.FillAsync();
        var (reported, end) = (new TaskCompletionSource(), new TaskCompletionSource());
        bench.Behaviors[StepName.Speech] = async (job, _, cancel) =>
        {
            job.OnProgress!(new(600, 5400));
            reported.SetResult();
            await end.Task.WaitAsync(cancel);
            return null;
        };
        await using var session = Session.Open(bench.Folder.Data.Root, bench.Around with { Wait = (_, cancel) => Task.Delay(Timeout.Infinite, cancel) })!;
        await reported.Task;
        var state = session.Read().Recordings;
        Assert.AreEqual("Распознаётся речь: 10 мин из 1 ч 30 мин", RecordingWords.Of(state, state.Items[0]).Line);
        end.SetResult();
    }

    /// <summary>What the step before has said is not said of this one.</summary>
    [TestMethod]
    public void Rec1_TheProgressOfAnotherStepIsNotShown()
    {
        var item = Item(StepName.Speech, StepState.Running);
        var state = Going(item) with { Going = new(2, new(9000, 15120)) };
        Assert.AreEqual("Распознаётся речь", RecordingWords.Of(state, item).Line);
        var page = RecordingPage.Of(new ScreenState(state), Id)!;
        Assert.AreEqual(("Идёт", 0.0), (page.Steps[2].Note, page.Tape.Done));
        Assert.AreEqual(9000 / 15120.0, RecordingPage.Of(new ScreenState(Going(item)), Id)!.Tape.Done);
    }

    [TestMethod]
    [DataRow(1, "1 клип")]
    [DataRow(3, "3 клипа")]
    [DataRow(11, "11 клипов")]
    [DataRow(21, "21 клип")]
    [DataRow(112, "112 клипов")]
    public void Numbers_AreInRussian(int n, string words) => Assert.AreEqual(words, Russian.Clips(n));
}
