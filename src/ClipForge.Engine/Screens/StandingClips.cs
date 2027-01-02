using System.Globalization;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>
/// NOTE-10: a clip that could have gone and has not for a day because of a failure, whatever it is. The count is in the base
/// (<see cref="Notices"/>), a line for every account. The day is by the clock, but the program must have seen the failure itself for an hour of it:
/// one break in the evening and a network that is not up yet in the morning are not a day of failure.
/// </summary>
internal static class StandingClips
{
    /// <summary>The matter the user is told about: "publish stands", the account, and its last sending.</summary>
    public const string Key = "publish stands";

    private const string Counted = "publish failing";

    private static readonly TimeSpan Long = TimeSpan.FromHours(24), Seen = TimeSpan.FromHours(1),
        Step = TimeSpan.FromMinutes(10), // how often the count is written
        Gap = TimeSpan.FromHours(1); // between two looks: longer, and the program did not work

    private const string HeldClip = "Файл клипа";
    private const string Wait = "Делать ничего не нужно, остаётся ждать: программа пробует снова сама.";

    /// <summary>How the words of the publisher begin. What is not here is told too, with the last of <see cref="Advice"/>.</summary>
    private static readonly (string Words, string Advice, bool IsCommon, AffairButton Button)[] Known =
    [
        ("Нет связи с Zernio", "Проверьте интернет. Если он работает, остаётся ждать: программа пробует снова сама.", true, AffairButton.Publishing),
        ("Zernio ответил ошибкой (5", $"Это сбой у Zernio. {Wait}", true, AffairButton.Publishing),
        ("Zernio просит подождать", Wait, true, AffairButton.Publishing),
        ("Файл отправок releases.jsonl", "Он лежит в папке данных. Закройте программу, которая его держит, и снимите с него «Только чтение». Дальше программа продолжит сама.", true, AffairButton.Folder),
        (HeldClip, "Закройте программу, которая его держит, или уберите этот клип из очереди: тогда пойдут следующие.", false, AffairButton.Clip),
        (PublishAffairs.Passed, $"{Wait} Можно посмотреть, нет ли предупреждений в самом TikTok.", false, AffairButton.Publishing),
    ];

    private static readonly (string Words, string Advice, bool IsCommon, AffairButton Button) Unknown =
        ("", "Программа пробует снова сама. Если не проходит, посмотрите этот аккаунт в кабинете Zernio.", false, AffairButton.Publishing);

    /// <param name="Since">The first failure.</param>
    /// <param name="Minutes">How long the program has seen a failure since.</param>
    /// <param name="At">Until when they are counted.</param>
    /// <param name="Reason">The last one in the words of the publisher; empty: it was about a clip that has left the queue.</param>
    private sealed record Line(DateTimeOffset Since, int Minutes, DateTimeOffset At, string Reason);

    public static bool IsOne(string matter) => matter.StartsWith(Key, StringComparison.Ordinal);

    /// <param name="accounts">Without those about which something is said already.</param>
    public static IEnumerable<Affair> Of(ScreenState state, IEnumerable<AccountState> accounts, Func<string, string> who)
    {
        var publish = state.Publish!;
        var standing = accounts.Select(a => (Account: a, Line: Read(publish, a)!)).Where(a => a.Line is not null)
            .Select(a => (a.Account, a.Line, Matter: Matter(a.Account)))
            .Where(a => a.Line.Reason != "" && (publish.Told.Contains(a.Matter) || (publish.Now - a.Line.Since >= Long && a.Line.Minutes >= Seen.TotalMinutes && Failure(state, a.Account) is { } now && !PublishAffairs.IsToldAtOnce(now))))
            .Select(a => (a.Account, a.Line, a.Matter, Kind: Known.FirstOrDefault(k => a.Line.Reason.StartsWith(k.Words, StringComparison.Ordinal), Unknown)));
        foreach (var group in standing.GroupBy(a => a.Kind.IsCommon ? $"{Key} {a.Kind.Words}" : $"{Key} {a.Account.Settings.Account}"))
        {
            var (account, line, _, kind) = group.First();
            var since = group.Min(a => a.Line.Since).ToOffset(publish.Now.Offset);
            yield return new(group.Key, kind.IsCommon ? "Клипы больше суток не уходят в TikTok" : "Клипы больше суток не уходят в аккаунт TikTok",
                $"{(kind.IsCommon ? "" : $"{who(account.Settings.Account)} ")}Первая неудача — {Russian.Day(since, publish.Now)} в {Russian.Time(since)}. {line.Reason.TrimEnd('.')}. {kind.Advice}", Mark.Error)
            {
                Button = kind.Button,
                ClipId = kind.Button != AffairButton.Clip ? null : state.Recordings.Items.SelectMany(item => item.Clips)
                    .Where(c => c.Release is { State: Publishing.ReleaseState.Queued } release && release.Account == account.Settings.Account).MinBy(c => c.Release!.AskedAt)?.Id,
                Matters = new(group.Select(a => a.Matter)),
            };
        }
    }

    /// <summary>What is to be kept in the base: the counts as they are now, and what was told while its count goes on, also when something else is shown instead.</summary>
    public static IEnumerable<string> Count(ScreenState state)
    {
        if (state.Publish is not { Common.Stopped: null } publish)
            yield break;
        foreach (var account in publish.Accounts.Where(a => a.Settings is { On: true, Stopped: null }))
        {
            var failure = Failure(state, account);
            var former = Read(publish, account);
            var isToldAtOnce = failure is not null && PublishAffairs.IsToldAtOnce(failure);
            if (isToldAtOnce && !publish.Told.Contains(Matter(account))) // what comes after it is solved begins a day of its own
                continue;
            // Not before the clip was put into the queue: the clock of the PC may have been set back.
            if ((former ?? (failure is null ? null : new(account.OldestAskedAt > publish.Now ? account.OldestAskedAt.Value : publish.Now, 0, publish.Now, ""))) is not { } line)
                continue;
            var passed = publish.Now - line.At;
            if (passed < TimeSpan.Zero || passed > Gap || (passed >= Step && (state.Paused || !account.IsDue)))
                line = line with { At = publish.Now };
            else if (passed >= Step && failure is not null) // without it the publisher is trying again: the next look will tell
                line = line with { Minutes = line.Minutes + (int)passed.TotalMinutes, At = line.At.AddMinutes((int)passed.TotalMinutes) };
            if (failure is not null && !isToldAtOnce)
                line = line with { Reason = failure };
            yield return $"{Begins(account)}{Database.Stamp(line.Since)} {line.Minutes} {Database.Stamp(line.At)} {line.Reason}";
            if (former is not null && publish.Told.Contains(Matter(account)))
                yield return Matter(account);
        }
    }

    /// <summary>What stands in the way of a clip that may go now; null: nothing, or it waits as it should.</summary>
    private static string? Failure(ScreenState state, AccountState account) =>
        account.IsDue && !state.Paused && state.Publish!.HasKey && (state.Publish.Problem ?? account.Problem) is { } problem && !IsOfAGoneClip(account, problem) ? problem : null;

    private static bool IsOfAGoneClip(AccountState account, string reason) => account.HasFirstLeft && reason.StartsWith(HeldClip, StringComparison.Ordinal);

    /// <summary>Null: no failure since the last sending, or none of the clips that waited then is in the queue.</summary>
    private static Line? Read(PublishState publish, AccountState account) =>
        publish.Told.FirstOrDefault(m => m.StartsWith(Begins(account), StringComparison.Ordinal))?[Begins(account).Length..].Split(' ', 4) is [var since, var minutes, var at, var reason]
        && Time(since) is var first && account.OldestAskedAt <= first ? new(first, int.Parse(minutes, CultureInfo.InvariantCulture), Time(at), IsOfAGoneClip(account, reason) ? "" : reason) : null;

    private static DateTimeOffset Time(string stamp) => DateTimeOffset.Parse(stamp, CultureInfo.InvariantCulture);

    private static string Begins(AccountState account) => $"{Counted} {account.Settings.Account} {account.LastSent} ";

    private static string Matter(AccountState account) => $"{Key} {account.Settings.Account} {account.LastSent}";
}
