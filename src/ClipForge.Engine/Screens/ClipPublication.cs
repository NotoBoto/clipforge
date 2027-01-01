using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>docs/PUBLISH_SPEC.md, section 8: what becomes of a clip in TikTok, in words. All of it is in <see cref="BigClip.Key"/>: another text or account begins the 0.9 s anew.</summary>
/// <param name="Words">What «Принять» will do, or what has become of the clip.</param>
/// <param name="Account">Where it goes; empty: nowhere.</param>
/// <param name="Text">All that will be under the video; empty: nothing goes.</param>
/// <param name="Note">The same for a row of a list, in short.</param>
public sealed record ClipPublication(Mark Mark, string Words, string Account = "", string Text = "", string Note = "")
{
    public const string JustAccept = "Принять";

    /// <summary>«Принять» or «Опубликовать» sends the clip, and everyone will see it.</summary>
    public bool Goes { get; init; }

    /// <summary>With the account: in a small window the rest may be below the edge.</summary>
    public string Accept => Goes ? $"Принять и опубликовать в {(Account.StartsWith('@') ? Account.Split(',')[0] : "TikTok")}" : JustAccept;
    public bool CanAsk { get; init; }
    public bool CanWithdraw { get; init; }

    /// <summary>ONCE-5: nobody knows whether this release is out; null: it is known.</summary>
    public Guid? Asks { get; init; }

    /// <summary>Of the video; empty: not known.</summary>
    public string Url { get; init; } = "";

    /// <summary>QUE-5: a clip that went or may have gone is neither returned nor undone.</summary>
    public static bool HasGone(Release? release) => release is { State: not (ReleaseState.Queued or ReleaseState.NotOut) };

    /// <param name="isMine">It waits for the decision.</param>
    /// <returns>Null: there is nothing to say yet.</returns>
    public static ClipPublication? Of(ScreenState state, RecordingItem item, ClipItem clip, bool isMine, bool hasFile)
    {
        var (stored, release) = (clip.Stored!, clip.Release);
        var isAccepted = stored is { State: ClipState.Accepted, HasEdit: false };
        if (release is not null && (HasGone(release) || (isAccepted && release.State == ReleaseState.Queued)))
        {
            var account = Name(state, item, release.Account);
            var (mark, words) = release.State switch
            {
                ReleaseState.Queued => (Mark.Waits, $"В очереди. {Wait(state, release)}".TrimEnd()),
                ReleaseState.Sending => (Mark.Works, "Отправляется."),
                ReleaseState.Sent => (Mark.Works, "Отправлен, ждём TikTok."),
                ReleaseState.Out => (Mark.Done, "Опубликован."),
                _ => (Mark.NeedsYou, "Неясно, вышел ли. Посмотрите в TikTok и ответьте: сама программа его больше не отправит."),
            };
            return new(mark, words + (release is { State: ReleaseState.Sent or ReleaseState.Unknown, Reason: { } reason } ? $" {Sentence(reason)}" : ""), account, OrNone(release.Text),
                release.State == ReleaseState.Unknown ? $"Неясно, вышел ли в {account}" : $"{words} {account}")
            {
                CanWithdraw = release.State == ReleaseState.Queued,
                Asks = release.State == ReleaseState.Unknown ? release.Id : null,
                Url = release.Url ?? "",
            };
        }

        if (!isAccepted && !(isMine && hasFile))
            return null;
        var former = isAccepted && release is { State: ReleaseState.NotOut, Reason: var cause } ? Sentence(cause is null ? "не вышел" : cause.StartsWith("не вышел", StringComparison.Ordinal) ? cause : $"не вышел: {(cause[0] is >= 'А' and <= 'Я' ? char.ToLowerInvariant(cause[0]) : cause[0])}{cause[1..]}") : "";
        // The engine refuses these two only when the clip is asked for, and the user has to know before that.
        var why = stored.WhyNotPublished ?? (stored.TextToPublish is null ? null
            : !hasFile ? "Файла клипа нет"
            : stored.TextToPublish.Length > PublishSettings.LongestText ? Releases.TooLong
            : item.Clips.Any(c => c.Id != clip.Id && c.Release is { State: not ReleaseState.NotOut } && c.Start < clip.End && c.End > clip.Start) ? Releases.SameMoment : null);
        if (why is null && stored.TextToPublish is null)
            return former == "" ? null : new(Mark.Error, former, Note: former);
        if (why is not null)
            return new(former == "" ? Mark.Nothing : Mark.Error,
                isMine ? $"После «Принять» клип никуда не уйдёт. {Sentence(why)}" : former == "" ? $"Никуда не уйдёт. {Sentence(why)}" : former.Contains(why[1..], StringComparison.Ordinal) ? former : $"{former} {Sentence(why)}",
                Note: former == "" ? Sentence(why) : former);
        return new(former == "" ? Mark.Nothing : Mark.Error,
            isMine ? "После «Принять» клип выйдет в TikTok, его увидят все." : $"{(former == "" ? "Сам не уйдёт." : former)} После «Опубликовать» выйдет в TikTok, его увидят все.",
            Name(state, item, stored.AccountToPublish!), OrNone(stored.TextToPublish), former == "" ? "Не отправлен" : former)
        {
            Goes = true,
            CanAsk = isAccepted,
        };
    }

    /// <summary>QUE-4, or why it stands.</summary>
    private static string Wait(ScreenState state, Release release)
    {
        if (state.Publish is not { } publish)
            return "";
        var account = publish.Accounts.FirstOrDefault(a => a.Settings.Account == release.Account);
        var before = state.Recordings.Items.SelectMany(item => item.Clips).Count(c => c.Release is { State: ReleaseState.Queued } other && other.Account == release.Account && other.AskedAt < release.AskedAt);
        return publish.Common.Stopped is not null || account?.Settings.Stopped is not null ? "Публикация остановлена и ждёт вас в «Настройках»."
            : account is { Settings.On: false } ? "Публикация в этот аккаунт выключена."
            : !publish.HasKey ? "Клипы не уходят: нет ключа Zernio."
            : (publish.Problem ?? account?.Problem) is { } problem ? $"Сейчас клипы не уходят. {Sentence(problem)}"
            : state.Paused ? "Уйдёт, когда вы снимете паузу."
            : before > 0 ? $"Перед ним {Russian.Clips(before)}."
            : account?.NextAt is not { } next ? ""
            : next <= publish.Now ? "Уходит сейчас."
            : $"Уйдёт {(next.Date == publish.Now.Date ? "сегодня" : next.Date == publish.Now.Date.AddDays(1) ? "завтра" : Russian.Day(next, publish.Now))} в {Russian.Time(next)}.";
    }

    /// <summary>ACC-2. Without a name the end of the number, as in the settings.</summary>
    private static string Name(ScreenState state, RecordingItem item, string id)
    {
        var found = state.Accounts?.FirstOrDefault(a => a.Id == id);
        return found is { Name: not "" } ? $"@{found.Name}{(found.NeedsLogin ? ", нужен новый вход" : "")}"
            : $"аккаунт …{id[^Math.Min(4, id.Length)..]}, выбранный для {item.Channel}; {(state.Accounts is not null && found is null ? "он больше не подключён" : "имя сейчас узнать не удалось")}";
    }

    private static string OrNone(string? text) => string.IsNullOrEmpty(text) ? "Без подписи" : text;

    private static string Sentence(string words) => $"{char.ToUpperInvariant(words[0])}{words[1..].TrimEnd('.')}.";
}
