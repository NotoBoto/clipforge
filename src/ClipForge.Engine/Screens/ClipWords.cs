using ClipForge.Engine.Data;

namespace ClipForge.Engine.Screens;

/// <summary>The words of docs/QUALITY_SPEC.md about a clip: its state, and what the check has found.</summary>
public static class ClipWords
{
    /// <summary>CLIP-1.</summary>
    /// <param name="isGoing">A step of the check is going.</param>
    /// <param name="error">CHK-6: why the check has not ended.</param>
    public static string Of(ClipState state, bool isGoing = false, string? error = null) => state switch
    {
        ClipState.Making => "Собирается",
        ClipState.Checking when error is not null => $"Проверка не закончилась: {error}",
        ClipState.Checking => isGoing ? "Проверяется" : "Ждёт проверки",
        ClipState.Waiting => "Ждёт вас",
        ClipState.Doubt => "Сомнение",
        ClipState.Refused => "Не прошёл проверку",
        ClipState.Accepted => "Принят",
        ClipState.Declined => "Отклонён вами",
        ClipState.Unchecked => "Не проверен",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    /// <summary>A reason or a note. With the phrase it is for the screen only (LOG-2); `status` takes the phrase away first.</summary>
    public static string Of(Finding finding) => (finding.Category, finding.Part, finding.Kind) switch
    {
        (FindingCategory.FileMissing, _, _) => "Файла клипа нет",
        (FindingCategory.FileBroken, _, _) => "Файл клипа повреждён",
        (FindingCategory.BlackFrame, _, _) => $"Чёрный кадр, {Span(finding)}",
        (FindingCategory.FrozenPicture, _, _) => $"Картинка долго не меняется, {Span(finding)}",
        (FindingCategory.NoSound, _, _) => $"Нет звука, {Span(finding)}",
        (FindingCategory.TooQuiet, _, _) => "Почти не слышно",
        (FindingCategory.SubtitlesTooWide, _, _) => "Субтитры не помещаются",
        (FindingCategory.SubtitlesOutOfSync, _, _) => "Субтитры не совпадают со звуком",
        (FindingCategory.WordCutAtStart, _, _) => "Слово обрезано в начале",
        (FindingCategory.WordCutAtEnd, _, _) => "Слово обрезано в конце",
        (FindingCategory.NotChecked, _, _) => $"Не проверено: {string.Join(", ", (finding.Also ?? []).Prepend(finding.Part).Order().Select(Name))}. Посмотрите и послушайте сами",
        (FindingCategory.Unreadable, CheckPart.Frames, _) => $"Проверить не получилось: кадр {Time(finding.From)}",
        (FindingCategory.Unreadable, CheckPart.Speech, FindingKind.Note) => "Проверить речь на намёки не получилось",
        (FindingCategory.Unreadable, _, _) => "Проверить не получилось: речь",
        (FindingCategory.Nudity, _, _) => $"На кадре нагота, {Time(finding.From)}",
        (FindingCategory.PersonalData, CheckPart.Frames, _) => $"На кадре видны личные данные, {Time(finding.From)}",
        (FindingCategory.DonationNotRead, _, _) => $"Сомнение: донат на экране не прочитан, {Time(finding.From)}",
        (FindingCategory.DonationsNotChecked, _, _) => "Донаты на экране не проверялись: не отмечено их место",
        (FindingCategory.Music, _, _) => $"В клипе есть музыка, с {Time(finding.From)}",
        (FindingCategory.MusicNotChecked, _, _) => "Музыка не проверялась",
        (FindingCategory.Swearing or FindingCategory.Slur or FindingCategory.Rudeness, _, FindingKind.Refusal) =>
            $"Брань в {(finding.Part == CheckPart.Donations ? "донате на экране" : "речи")}, {Time(finding.From)}{Phrase(finding)} — {Topic(finding.Category).There}",
        (_, CheckPart.Speech, FindingKind.Note) => finding.From is null
            ? $"Возможно, намёк: программе показалось, что в речи есть {Topic(finding.Category).There}, но точной фразы в речи не нашлось"
            : $"Возможно, намёк, {Time(finding.From)}{Phrase(finding)}. Похоже на {Topic(finding.Category).Like}",
        (_, CheckPart.Donations, _) => $"В донате на экране, {Time(finding.From)}{Phrase(finding)}. Похоже на {Topic(finding.Category).Like}",
        (_, _, FindingKind.Doubt) => $"Сомнение: программе показалось, что в речи есть {Topic(finding.Category).There}, но точной фразы в речи не нашлось. Послушайте сами",
        _ => $"Опасная фраза в речи, {Time(finding.From)}{Phrase(finding)}. Похоже на {Topic(finding.Category).Like}",
    };

    /// <summary>SAFE-3: «похоже на …», «в речи есть …».</summary>
    private static (string Like, string There) Topic(FindingCategory category) => category switch
    {
        FindingCategory.Swearing => ("мат", "мат"),
        FindingCategory.Slur => ("грубое название группы людей", "грубое название группы людей"),
        FindingCategory.Rudeness => ("грубое слово", "грубое слово"),
        FindingCategory.Hate => ("травлю по признаку", "травля по признаку"),
        FindingCategory.PersonalData => ("личные данные", "личные данные"),
        FindingCategory.Threat => ("угрозу", "угроза"),
        FindingCategory.SelfHarm => ("призыв навредить себе", "призыв навредить себе"),
        FindingCategory.Drugs => ("призыв употреблять или купить наркотики", "призыв употреблять или купить наркотики"),
        FindingCategory.Betting => ("рекламу ставок", "реклама ставок"),
        FindingCategory.Sexual => ("сексуальное содержание", "сексуальное содержание"),
        FindingCategory.Extremism => ("экстремизм", "экстремизм"),
        FindingCategory.OtherTopic => ("другую запрещённую тему", "другая запрещённая тема"),
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };

    private static string Name(CheckPart part) => part switch
    {
        CheckPart.Subtitles => "субтитры",
        CheckPart.Speech => "личные данные в речи", // the model looks for them, the dictionary is not there until 4.5а
        CheckPart.Donations => "донаты на экране",
        CheckPart.Frames => "кадры",
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };

    private static string Phrase(Finding finding) => finding.Phrase is null ? "" : $": «{finding.Phrase}»";

    private static string Span(Finding finding) => $"{Time(finding.From)}–{Time(finding.To)}";

    /// <summary>0:12 from the beginning of the clip.</summary>
    internal static string Time(double? seconds) => seconds is { } s ? $"{(int)s / 60}:{(int)s % 60:00}" : throw new ArgumentNullException(nameof(seconds));
}
