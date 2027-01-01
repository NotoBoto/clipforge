using System.Text.RegularExpressions;
using ClipForge.Engine.Data;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;

namespace ClipForge.Engine.Screens;

/// <summary>REC-3: what happened, why and what to do.</summary>
/// <param name="Title">Null: named by the clip that was not made or checked.</param>
internal sealed record Cause(string? Title, string Why, string Tip, ScreenAction Can = ScreenAction.Retry);

/// <summary>REC-3: the one list of what the engine writes as the reason of an error, in the words of the screens (UI-10).</summary>
internal static class Errors
{
    private const string Stopped = "^остановлен: .*раза подряд$", Path = "В settings.json неверный путь";

    private static readonly (string Reason, Func<StepRow, Match, Cause> Say)[] List =
    [
        // The settings: STEP-3, SRC-4.
        (@"^нужен полный путь к (\w+) в settings\.json$",
            (s, m) => Settings(s, "В settings.json нужен полный путь", $"Нужен полный путь к «{m.Groups[1]}»: вместе с диском и папками.")),
        (@"^путь (\w+) из settings\.json не найден$", (s, m) => Settings(s, Path, $"Путь «{m.Groups[1]}» ведёт к файлу, которого нет.")),
        (@"^в settings\.json нет пути (\w+)$", (s, m) => Settings(s, Path, $"Пути «{m.Groups[1]}» в нём нет.")),
        (@"^рядом с selection_model из settings\.json нет модели (\S+)$",
            (s, m) => Settings(s, Path, $"Рядом с моделью отбора нет файла {m.Groups[1]}, которым проверяется речь. Положите его туда или впишите «speech_check_model».")),
        (@"^speech_check_model в settings\.json ведёт к другой модели, нужна (\S+)$",
            (s, m) => Settings(s, Path, $"Путь «speech_check_model» ведёт к другой модели. Речь проверяет только {m.Groups[1]}.")),
        (@"^settings\.json нет или он не читается$", (s, _) => Settings(s, "Файл settings.json не читается", "Файла нет в папке данных, или в нём ошибка.")),
        (@"^рядом с программой (\w+) из settings\.json нет TwitchDownloaderCore\.dll$",
            (s, m) => Settings(s, Path, $"Рядом с программой по пути «{m.Groups[1]}» нет файла TwitchDownloaderCore.dll.")),
        (@"^TwitchDownloaderCore\.dll рядом с программой (\w+) из settings\.json не читается$",
            (s, m) => Settings(s, Path, $"Файл TwitchDownloaderCore.dll рядом с программой по пути «{m.Groups[1]}» не читается.")),
        (@"^путь (\w+) в settings\.json ведёт к чужому TwitchDownloader",
            (s, m) => Settings(s, Path, $"Путь «{m.Groups[1]}» ведёт к чужому TwitchDownloader, а нужна своя копия.")),
        // After the download too, so not "the step did not start".
        (@"^не удалось запустить программу по пути (\w+) из settings\.json$",
            (s, m) => Settings(s, Path, $"Программа по пути «{m.Groups[1]}» не запускается.", started: true)),
        ("^нет ответов о тексте донатов;", (_, _) => new("Донаты не прочитались",
            "Ответов модели о донатах нет: файл с ними пропал, или в settings.json теперь другая модель.", "Нажмите «Повторить»: модель прочитает донаты заново.")),

        // The base takes only a good profile, so this one was changed past the program or is of another version of it.
        ("^профиль не (читается|принят): ", (s, _) => new("Профиль канала не читается", "В профиле, записанном в базе, ошибка." + Tries(s),
            "Запишите профиль канала заново и нажмите «Повторить». Не поможет — снимите запись с обработки.")),

        // The video.
        ("^в плейлисте нет качества", (_, _) => new("Не удалось выбрать качество видео",
            "Среди качеств, которые отдаёт Twitch, нет подходящего. Скачивание не начиналось.", "Нажмите «Повторить» позже. Не поможет — снимите запись с обработки.")),
        ("^ffprobe завис", (_, _) => new("Видео не удалось проверить",
            "Видео скачалось, но программа, которая его проверяет, перестала отвечать.", "Нажмите «Повторить»: видео скачается заново.")),
        (@"^(video\.mp4: |часть кусков записи не скачалась$)", (s, _) => new("Видео скачалось не целиком",
            "Файл не совпал с записью по длине или размеру кадра, или в нём не хватает кусков." + Tries(s), "Нажмите «Повторить»: видео скачается заново.")),
        (@"^(TwitchDownloader \(|ответ Twitch о записи не разобрать$)", (s, _) => new("Видео не скачалось",
            "Связь обрывалась или Twitch не отвечал." + (s.Attempts == 3 ? " Попыток было 3, между ними паузы 1 и 10 минут." : Tries(s)), "Проверьте интернет и нажмите «Повторить».")),

        // Three stops in a row: STEP-8, GPU-4. The last one is shown.
        ("^место кончилось посреди шага: ", (s, _) => new("Место на диске кончалось три раза", ThreeTimes(s, "на диске оставалось меньше 2 ГБ"),
            "Сначала освободите место, потом нажмите «Повторить».", ScreenAction.FreeSpace | ScreenAction.Retry)),
        ("^остановлен: видеокарта не отвечает", (s, _) => new("Видеокарта не отвечала", ThreeTimes(s, "не удавалось узнать, сколько видеопамяти занято"),
            "Перезагрузите компьютер и нажмите «Повторить».")),
        (Stopped, (s, _) => CardWait.Parse(s.Reason!) is { UsedMiB: < CardGuard.StopMiB }
            ? new("Видеокарта перегревалась", ThreeTimes(s, $"видеокарта нагревалась до {CardGuard.StopC} °C"), "Дайте ей остыть и нажмите «Повторить».")
            : new("Не хватило видеопамяти", ThreeTimes(s, $"было занято не меньше {Russian.Number(CardGuard.StopMiB / 1024.0)} ГБ видеопамяти"),
                "Закройте программу, которая занимает видеокарту, например игру, и нажмите «Повторить».")),

        // The model and the programs: named by the step.
        ("^(ответы модели не разобраны: |клипов нет, а ответы модели разобраны не все: )", (s, _) => new(s.Name.IsCheck() ? null : Title(s.Name),
            "Слишком много ответов модели нельзя разобрать." + Tries(s), "При повторе эти вопросы зададутся заново, остальные ответы сохранены.")),
        ("^(прерван|готовый файл пропал), попытки кончились$", (s, m) => Broken(s, m.Groups[1].Value == "прерван"
            ? "ClipForge закрывался, не закончив этот шаг." : "Готовый файл этого шага пропал с диска.")),
        ("^файл клипа занят другой программой$", (s, _) => Broken(s, "Файл клипа открыт в другой программе. Закройте её.")),
        ("^камера не отмечена в профиле записи$", (s, _) => Broken(s, "У этой записи не отмечена камера.")),
        (@"^(программа |сервер модели |модель не |ошибка программы: |отбор закончился, но ничего не сохранил$|проверка ответила не о всех клипах$|[\w.-]+: (файла нет$|не |строка ))",
            (s, _) => Broken(s, s.Name switch
            {
                StepName.Video => "Программа скачивания завершалась с ошибкой или переставала отвечать.",
                StepName.Speech => "Программа распознавания завершалась с ошибкой или переставала отвечать.",
                StepName.AlertWindows => "Программа, которая просматривает кадры, завершалась с ошибкой.",
                StepName.AlertTexts or StepName.Selection => "Модель завершалась с ошибкой или переставала отвечать.",
                _ => "",
            })),
    ];

    /// <summary>Is the reason in the list? For the test: every one the engine writes has to be.</summary>
    public static bool Knows(string reason) => Array.Exists(List, l => Regex.IsMatch(reason, l.Reason));

    /// <summary>A reason that is not in the list still has a phrase: the step and the number of attempts.</summary>
    public static Cause Of(StepRow step)
    {
        foreach (var (reason, say) in List)
            if (Regex.Match(step.Reason ?? "", reason) is { Success: true } match)
                return say(step, match);
        return Broken(step, "");
    }

    private static Cause Settings(StepRow step, string title, string why, bool started = false) =>
        new(title, why + (started ? "" : step.Name == StepName.Video ? " Скачивание не начиналось." : " Шаг не запускался."),
            "Исправьте файл settings.json, он лежит в папке данных. Потом нажмите «Повторить».", ScreenAction.OpenData | ScreenAction.Retry);

    private static Cause Broken(StepRow step, string why) => new(step.Clip is null ? Title(step.Name) : null, (why + Tries(step)).TrimStart(),
        step.Clip is null ? "Нажмите «Повторить». Если ошибка вернётся, причина — в техническом журнале." : "");

    private static string Tries(StepRow step) => step.Attempts > 1 ? $" Попыток было {step.Attempts}." : "";

    private static string ThreeTimes(StepRow step, string what) => $"Шаг «{RecordingPage.Of(step.Name).Name}» три раза подряд останавливался: {what}.";

    private static string Title(StepName step) => step switch
    {
        StepName.Video => "Видео не скачалось",
        StepName.Chat => "Чат не скачался",
        StepName.Speech => "Речь не распозналась",
        StepName.AlertWindows => "Донаты в кадре не нашлись из-за ошибки",
        StepName.AlertTexts => "Донаты не прочитались",
        StepName.Selection => "Моменты не выбрались",
        _ => "Клип не собрался",
    };
}

/// <summary>What the loop and the guard of the card write about it, without their limits: a waiting step starts only at those of the start.</summary>
internal sealed partial record CardWait(int UsedMiB, int C)
{
    /// <summary>Null: there are no numbers in it.</summary>
    public static CardWait? Parse(string reason) => Numbers().Match(reason) is { Success: true, Groups: var g }
        ? new(int.Parse(g[1].ValueSpan), int.Parse(g[2].ValueSpan)) : null;

    [GeneratedRegex(@"занято (\d+) МиБ, .*; (\d+) °C")]
    private static partial Regex Numbers();
}
