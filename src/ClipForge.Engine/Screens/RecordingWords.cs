using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Sources;

namespace ClipForge.Engine.Screens;

/// <summary>One thing to say about a recording.</summary>
/// <param name="Line">For a row of a list; empty: it is said only on the screen of the recording.</param>
/// <param name="Title">Of the box on the screen of the recording; empty: the line is enough, no box.</param>
/// <param name="Can">The buttons in the box.</param>
public sealed record Said(Mark Mark, string Line, string Title = "", string Text = "", ScreenAction Can = ScreenAction.None)
{
    public IEnumerable<ActionButton> Buttons => Can.Each().Select(a => new ActionButton(a, ScreenActions.Of(a), Mark is Mark.Error or Mark.NeedsYou
        && a is ScreenAction.CheckAgain or ScreenAction.Continue or ScreenAction.Retry or ScreenAction.MarkCamera));

    public override string ToString() => Title == "" ? Text : Title;
}

/// <summary>REC-1: the states of a recording and of a stream in words. No state or reason of the engine is without them.</summary>
/// <param name="Line">The row of a list.</param>
/// <param name="Boxes">On the screen of the recording, from the top.</param>
/// <param name="Can">Everything that can be done.</param>
public sealed record RecordingWords(string Line, Mark Mark, IReadOnlyList<Said> Boxes, ScreenAction Can)
{
    /// <summary>CHK-6: the end of the title.</summary>
    internal const string NotChecked = ": проверка не закончилась";

    private static readonly Mark[] Worst = [Mark.Error, Mark.NeedsYou, Mark.Works, Mark.Held, Mark.Waits, Mark.Done, Mark.Nothing];

    public static RecordingWords Of(RecordingsState state, RecordingItem item, bool paused = false)
    {
        var row = item.Row;
        var going = row.State is not (RecordingState.NoClips or RecordingState.Cancelled or RecordingState.Finished);
        var cancel = row.CanCancel ? ScreenAction.DoNotProcess : ScreenAction.None; // WIN-3; only the checks are left: KEEP-7
        List<Said> said = row.State switch
        {
            RecordingState.NoClips when row.NoClipsReason == "в записи нет речи" => // ASR-4
                [new(Mark.Done, "Готово, речи в записи нет", "Клипов нет", "В записи не нашлось речи. Моменты программа ищет по словам.")],
            RecordingState.NoClips =>
                [new(Mark.Done, "Готово, подходящих моментов нет", "Клипов нет", "Программа не нашла подходящих моментов. Это не ошибка.")],
            RecordingState.Cancelled => [Cancelled(item)],
            RecordingState.Finished => [Finished(item)],
            RecordingState.Failed or RecordingState.Unavailable or RecordingState.WaitsForUser or RecordingState.InQueue => Going(state, item, paused),
            _ => throw new ArgumentOutOfRangeException(nameof(item)),
        };
        // WATCH-2: it came back from the queue, one row for the recording and its stream.
        if (going && item.Stream is { State: StreamState.Live or StreamState.WaitsForRecording or StreamState.NotReady })
            said = [Of(state, item.Stream), .. said.Where(s => s.Mark is Mark.Error or Mark.NeedsYou)];
        var line = string.Join(". ", said.Select(s => s.Line));
        if (going && said.FindLastIndex(s => s.Title != "") is >= 0 and var last) // WIN-3; no box: the screen shows it alone
            said[last] = said[last] with { Can = said[last].Can | cancel };
        if (going && paused)
            said.Insert(0, state.IsGoing ? new(Mark.Held, "", "Останавливаем", "Идущий шаг ещё не закрылся. Пока включена пауза, новые шаги не начнутся.", ScreenAction.Resume)
                : new(Mark.Held, "", "Пауза", "Пока она включена, записи не обрабатываются.", ScreenAction.Resume));
        if (row.Chat == "none" && (row.State != RecordingState.Cancelled || Ready(item) > 0)) // REC-2
            said.Add(new(Mark.Held, "", "Чат скачать не удалось", (Ready(item) > 0 ? "Клипы сделаны без него: выбор мог получиться хуже."
                : going ? "Моменты выбираются без него: выбор может получиться хуже." : "Моменты выбирались без него.") + " Делать ничего не нужно."));
        if (item.VideoLeft) // REC-5
        {
            line += row.State == RecordingState.Cancelled ? ", но файл остался" : ". Видео удалено, но файл остался";
            said.Insert(0, new(Mark.NeedsYou, "", "Видео отмечено удалённым, но файл остался",
                $"Он занимает {Russian.Gb(item.VideoBytes!.Value)}. Если он открыт в другой программе, закройте её и удалите файл ещё раз. Если дело в другом, программа скажет, что мешает. Вернуть запись в работу уже нельзя.",
                ScreenAction.DeleteAgain));
        }

        return Of(line, said, cancel);
    }

    /// <summary>A stream whose recording is not in the queue.</summary>
    public static RecordingWords Of(RecordingsState state, StreamItem stream)
    {
        var said = Of(state, stream.Row);
        return Of(said.Line, [said], ScreenAction.None);
    }

    /// <summary>What one unfinished step waits for or does. Nothing: only the queue. The error is not here: several clips say it together.</summary>
    internal static IEnumerable<Said> Of(RecordingsState state, RecordingItem item, StepRow step, bool paused)
    {
        var (name, going) = RecordingPage.Of(step.Name);
        var reason = step.Reason ?? "";
        switch (step.State)
        {
            case StepState.Running when paused:
                yield return new(Mark.Held, $"Останавливается, шаг «{name}»");
                break;
            case StepState.Queued when paused && step.Begun:
                yield return new(Mark.Held, $"На паузе, шаг «{name}»");
                break;
            case StepState.Running:
                yield return new(Mark.Works, going + (Progress(state, item, step) is { } done ? $": {done}" : ""));
                break;
            case StepState.Queued when !paused && step.FinishedAt + Loop.Pause(step) - state.At is { } left && left > TimeSpan.Zero:
                var (what, minutes) = (step.Name == StepName.Video ? "Видео" : "Чат", (int)Math.Ceiling(left.TotalMinutes));
                var wait = "через " + (minutes == 1 ? "минуту" : Russian.Count(minutes, "минуту", "минуты", "минут"));
                yield return new(Mark.Held, $"{what} не скачал{(step.Name == StepName.Video ? "ось" : "ся")}, повторим {wait}",
                    $"{what} пока не скачал{(step.Name == StepName.Video ? "ось" : "ся")}",
                    (step.Attempts == 1 ? "Первая попытка не удалась. Вторая" : "Попытка 2 из 3 не удалась. Третья") + $" — {wait}, программа сделает её сама.");
                break;
            case StepState.Queued or StepState.Done or StepState.Failed:
                break;
            case StepState.WaitsForGpu when CardWait.Parse(reason) is { } card:
                if (card.UsedMiB > CardGuard.DefaultStartMiB || card.C <= CardGuard.StartC)
                    yield return new(Mark.Held, $"Ждёт видеокарту: занято {Gb(card.UsedMiB)} ГБ, нужно не больше {Gb(CardGuard.DefaultStartMiB)}", "Ждёт видеокарту",
                        $"Сейчас занято {Gb(card.UsedMiB)} ГБ видеопамяти. Продолжим, когда будет занято не больше {Gb(CardGuard.DefaultStartMiB)} ГБ. Ничего делать не нужно.");
                if (card.C > CardGuard.StartC)
                    yield return new(Mark.Held, $"Ждёт, пока остынет видеокарта: {card.C} °C, нужно {CardGuard.StartC}", "Видеокарта горячая",
                        $"Сейчас {card.C} °C. Продолжим, когда остынет до {CardGuard.StartC} °C.");
                break;
            case StepState.WaitsForGpu:
                yield return new(Mark.Held, "Ждёт ответа видеокарты", "Видеокарта не отвечает", "Не удаётся узнать, сколько видеопамяти занято. Проверяем снова.");
                break;
            case StepState.WaitsForSpace when reason.StartsWith("место кончилось", StringComparison.Ordinal):
                yield return new(Mark.NeedsYou, "Место кончилось во время шага", "Место кончилось во время шага",
                    $"Шаг «{name}» остановлен, недописанные файлы убраны. Программа проверит место сама, не раньше чем через 10 минут, и "
                    + (step.Name == StepName.Video ? "начнёт скачивание заново" : "продолжит") + ". После трёх таких остановок подряд она перестанет пробовать.", ScreenAction.FreeSpace);
                break;
            case StepState.WaitsForSpace:
                // "свободно 3.5 ГиБ, нужно 5 ГиБ"
                var (free, need) = reason.Split(' ') is [_, var a, _, _, var b, ..] ? (a.Replace('.', ','), b.Replace('.', ',')) : ("?", "?");
                yield return new(Mark.NeedsYou, $"Ждёт места: нужно {need} ГБ, свободно {free}", "Ждёт места на диске",
                    $"Нужно {need} ГБ, свободно {free}. Программа проверяет место сама и продолжит, как только его хватит.", ScreenAction.FreeSpace);
                break;
            case StepState.WaitsForLimit:
                // "занято 195.3 ГиБ, нужно ещё 10.7 ГиБ, предел 200 ГиБ"; the second one is not always known
                var said = reason.Replace('.', ',').Split(' ');
                var limit = said.ElementAtOrDefault(^2) ?? "?";
                yield return new(Mark.NeedsYou, $"Ждёт места: записи дошли до предела {limit} ГБ", "Записи дошли до предела",
                    $"Вы разрешили записям занимать не больше {limit} ГБ" + (said.Length == 10 ? $". Сейчас они занимают {said[1]} ГБ, а этой нужно ещё {said[5]} ГБ" : "")
                    + ". Удалите ненужные видео или увеличьте предел: программа продолжит сама.", ScreenAction.OpenDisk);
                break;
            case StepState.WaitsForCamera:
                yield return new(Mark.NeedsYou, "Ждёт отметки камеры", "Отметьте камеру", "Запись разобрана, осталось выбрать моменты и собрать клипы.", ScreenAction.MarkCamera);
                break;
            case StepState.WaitsForSwearWords:
                yield return new(Mark.NeedsYou, "Ждёт словаря брани", "Нет словаря брани",
                    "Файл words.tsv не найден, пуст или неполон. Без него подписи к клипам не проверить, поэтому моменты не выбираются.\n"
                    + "Верните файл в папку данных и нажмите «Проверить ещё раз». Сделанные шаги не повторятся.", ScreenAction.CheckAgain | ScreenAction.OpenData);
                break;
            case StepState.WaitsAfterRestore:
                yield return new(Mark.NeedsYou, "Ждёт вас после возврата к копии", "Ждёт вас после возврата к копии",
                    "Базу вернули из копии. Копия не помнит, что было с этой записью потом, поэтому сама программа её не продолжает. "
                    + Again(item), ScreenAction.Continue);
                break;
            case StepState.Unavailable:
                yield return Unavailable(reason);
                break;
            case StepState.Cancelled:
                yield return new(Mark.Nothing, "Отменён");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(step));
        }

        static string Gb(int mib) => Russian.Number(mib / 1024.0);
    }

    /// <summary>DB-8: what "Продолжить" costs.</summary>
    internal static string Again(RecordingItem item) => !NoVideo(item) ? "Видео на месте."
        : "Видео нет. Если продолжить, оно скачается заново" + (Download(item) is { } bytes ? $", около {Russian.Gb(bytes)}." : ".");

    internal static bool NoVideo(RecordingItem item) => item is { VideoBytes: null, UnknownVideo: false };

    /// <summary>How much a download takes; null: the length is not known.</summary>
    internal static long? Download(RecordingItem item) => item.LengthS is { } length ? new RecordingInfo(default, length, null).Bytes : null;

    /// <summary>The errors of the recording; clips that failed for one reason say it together, without the reason's own title (REC-3).</summary>
    /// <param name="only">Of these steps.</param>
    internal static List<Said> Failed(RecordingItem item, IReadOnlyList<StepRow>? only = null)
    {
        var numbers = item.Row.Steps.Where(s => s.Clip is not null).Select(s => s.Clip).Distinct().ToList();
        return [.. (only ?? [.. item.Row.Steps, .. item.Row.CheckErrors]).Where(s => s.State == StepState.Failed && s.Counts).GroupBy(Errors.Of, s => s).Select(g =>
        {
            var (cause, clips) = (g.Key, g.Select(s => s.Clip).Distinct().ToList());
            var title = cause.Title;
            var tip = cause.Tip;
            if (title is null && g.First().Name.IsCheck()) // CHK-6
            {
                title = (clips.Count == 1 ? "Клип " : "Клипы ") + string.Join(", ", clips.Select(c => numbers.IndexOf(c) + 1)) + NotChecked;
                tip = clips.Count == 1 ? "«Повторить» проверит только этот клип." : "«Повторить» проверит только эти клипы.";
            }
            else if (title is null)
            {
                var (one, ready) = (clips.Count == 1, Ready(item));
                title = (one ? "Клип " : "Клипы ") + string.Join(", ", clips.Select(c => numbers.IndexOf(c) + 1)) + (one ? " не собрался" : " не собрались")
                    + (ready == 0 ? "" : ready == item.Clips.Count - clips.Count ? ", остальные готовы" : $", ещё {Russian.Count(ready, "готов", "готовы", "готовы")}");
                tip = one ? "«Повторить» соберёт только этот клип." : "«Повторить» соберёт только эти клипы.";
            }
            else if (g.First() is { Name: not StepName.Video })
                tip += " Готовые шаги не повторятся.";
            return new Said(Mark.Error, $"Ошибка: {char.ToLowerInvariant(title[0])}{title[1..]}", title, $"{cause.Why}\n{tip}".TrimStart(), cause.Can | ScreenAction.OpenLogs);
        })];
    }

    /// <summary>2 ч 30 мин из 4 ч 12 мин, 3 из 10; null: the step does not say.</summary>
    internal static string? Progress(RecordingsState state, RecordingItem item, StepRow step) => step switch
    {
        { Clip: not null } => $"{Ready(item)} из {item.Row.Steps.Count(s => s is { Name: StepName.Render, Counts: true })}",
        { Name: StepName.Speech or StepName.AlertWindows } when state.Going is { } going && going.Id == step.Id && (going.Progress.Total ?? item.LengthS) is { } total =>
            $"{Russian.Length(Math.Min(going.Progress.Done, total))} из {Russian.Length(total)}",
        _ => null,
    };

    internal static int Ready(RecordingItem item) => item.Row.Steps.Count(s => s is { Name: StepName.Render, State: StepState.Done, ClipDeleted: false });

    private static RecordingWords Of(string line, List<Said> said, ScreenAction can) => new(line,
        said.Where(s => s.Line != "" || s.Can == ScreenAction.DeleteAgain).MinBy(s => Array.IndexOf(Worst, s.Mark))!.Mark,
        said.FindAll(s => s.Title != ""), said.Aggregate(can, (all, s) => all | s.Can));

    private static List<Said> Going(RecordingsState state, RecordingItem item, bool paused)
    {
        var next = item.Row.Next().Where(s => s.Counts).ToList();
        List<Said> said = [.. Failed(item), .. next.SelectMany(s => Of(state, item, s, paused)).DistinctBy(s => s.Line)];
        if (next.Exists(s => s.State is StepState.Queued) && said.TrueForAll(s => s.Mark == Mark.Error))
            said.Add(new(Mark.Waits, paused ? "В очереди, начнётся после паузы" : "В очереди"));
        return said;
    }

    private static Said Finished(RecordingItem item)
    {
        var line = $"Готово: {Russian.Clips(Ready(item))}";
        return item.Row.Chat switch
        {
            "none" => new(Mark.NeedsYou, line + ". Чат не скачался, клипы сделаны без него. Делать ничего не нужно"), // the box: REC-2
            "empty" => new(Mark.Done, line + ", чат пуст"),
            _ => new(Mark.Done, line),
        };
    }

    private static Said Cancelled(RecordingItem item)
    {
        var ready = Ready(item);
        return item.Row.VideoDeleted // DEL-5
            ? new(Mark.Nothing, "Отменено: видео удалено", "Обработка отменена",
                "Видео удалено раньше, чем запись была готова. Заново оно не скачивается, поэтому вернуть запись в очередь нельзя." + (ready > 0 ? " Готовые клипы остались." : ""))
            : new(Mark.Nothing, "Вы отменили обработку" + (ready > 0 ? $", {Russian.Count(ready, "клип готов", "клипа готовы", "клипов готовы")}" : ""), "Вы отменили обработку",
                (item.VideoBytes is { } bytes ? $"Видео остаётся на диске, {Russian.Gb(bytes)}." : "Видео этой записи не скачано.") + (ready > 0 ? " Готовые клипы на месте." : ""),
                ScreenAction.Requeue);
    }

    /// <summary>SRC-3: only what the engine has written; nothing is guessed.</summary>
    private static Said Unavailable(string reason)
    {
        var (line, text) = reason switch
        {
            "запись удалена" => ("удалена на Twitch", "Записи на Twitch больше нет."), // shortcut: SRC-3 names it, but Twitch never says it clearly so far
            "запись только для подписчиков" => ("открыта не всем", "Запись открыта не всем зрителям. Такие записи программа не берёт."),
            "стрим ещё идёт, или запись не готова" => ("стрим ещё идёт", "Стрим ещё идёт. Когда закончится, нажмите «Проверить ещё раз»."),
            _ => ("", ""),
        };
        return line != "" ? new(Mark.Nothing, $"Недоступна: {line}", "Запись недоступна", text, ScreenAction.CheckAgain)
            : new(Mark.NeedsYou, "Недоступна: Twitch не отдал запись. Она удалена, закрыта или у Twitch сбой; можно повторить", "Twitch не отдал запись",
                "Она удалена, закрыта или у Twitch сбой. Сама программа не повторяет.", ScreenAction.Retry);
    }

    private static Said Of(RecordingsState state, WatchedStream stream)
    {
        const string no = "Сама программа больше не проверяет.";
        if (stream.Cancelled)
            return new(Mark.Nothing, "Вы отменили обработку", "Вы отменили обработку", "Записи у этого стрима ещё не было.", ScreenAction.Requeue);
        switch (stream.State)
        {
            case StreamState.Live:
                return new(Mark.Waits, "Стрим идёт, запись появится после него", "Стрим идёт", "Запись появится после него.", ScreenAction.DoNotProcess);
            case StreamState.WaitsForRecording:
                return new(Mark.Waits, "Стрим закончился, ждём запись", "Ждём запись",
                    "Twitch ещё готовит её. Начнём, когда длина перестанет меняться. Не появится за час — будем считать, что её нет.", ScreenAction.DoNotProcess);
            case StreamState.Queued:
                return new(Mark.Waits, "В очереди");
            case StreamState.NotReady:
                var why = stream.Rejected > 1 ? "скачали дважды, оба раза она ещё менялась" : "Twitch не закончил её за сутки";
                return new(Mark.NeedsYou, $"Запись не готова: {why}", "Запись не готова", $"{char.ToUpperInvariant(why[0])}{why[1..]}. {no}",
                    ScreenAction.CheckAgain | ScreenAction.DoNotProcess);
            case StreamState.Skipped:
                return new(Mark.Nothing, "Пропущена: короче 10 минут", "Запись пропущена", "Записи короче 10 минут программа пропускает.", ScreenAction.ProcessAnyway);
            case StreamState.NoRecording:
                // WATCH-2: the stream went on after its recording had been taken.
                var former = state.Streams.LastOrDefault(s => s.Row.StreamId == stream.StreamId && s.Row.Id < stream.Id && s.Row.RecordingId is not null)?.Row;
                if (former is null)
                    return new(Mark.Nothing, "Записи нет: Twitch не выложил её за час", "Записи нет", $"Twitch не выложил её за час после стрима. {no}", ScreenAction.CheckAgain);
                var line = !former.WasNotReady && state.Items.Any(i => i.Row.Id == former.RecordingId && i.Row.Steps.Any(s => s is { Name: StepName.Video, State: StepState.Done }))
                    ? "Эфир продолжился, но отдельной записи нет: остаток не обработан" : "Эфир продолжился, отдельной записи нет";
                return new(Mark.Nothing, line, "Отдельной записи нет", $"{line}. {no}", ScreenAction.CheckAgain);
            default:
                throw new ArgumentOutOfRangeException(nameof(stream));
        }
    }
}
