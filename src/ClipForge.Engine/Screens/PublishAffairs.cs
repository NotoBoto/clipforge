using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>NOTE-10: when publishing waits for the user. What the program repeats by itself is not here.</summary>
internal static class PublishAffairs
{
    /// <summary>What a look before a sending has run into. The names are stored in the base (<see cref="Data.Notices"/>).</summary>
    private enum Need { Key, Plan, Pages, Lost, Expired, Denied, NoAnswer }

    /// <summary>How <see cref="Publisher.ProblemOf"/> begins; the tests take these words from the real one.</summary>
    private static readonly (string Words, Need Need)[] Problems =
    [
        ("Zernio не принял ключ", Need.Key),
        (Zernio.Plan, Need.Plan),
        ("В Zernio профилей или аккаунтов больше", Need.Pages),
        ("Zernio не показывает этот аккаунт TikTok", Need.Lost),
        ("Доступ Zernio к этому аккаунту TikTok истёк", Need.Expired),
        ("Zernio ответил ошибкой (403", Need.Denied), // ONCE-5: about the account, the key or the limit, and not about the clip
        ("Zernio ответил ошибкой (404", Need.Denied),
    ];

    /// <summary>The last answer before a sending: the key, the account and the plan have been good on the way to it.</summary>
    internal const string Passed = "TikTok сейчас не принимает клипы";

    public static IEnumerable<Affair> Of(ScreenState state)
    {
        List<AccountState> on = state.Publish?.Accounts.Where(a => a.Settings.On).ToList() ?? [];
        if (on.Count > 0 && state.Publish!.Common.Stopped is { } reason)
            yield return Make($"publish stopped {reason}", "Публикация в TikTok остановлена и ждёт вас",
                $"{reason.TrimEnd('.')}. Проверьте в настройках, куда идут клипы, и нажмите «Продолжить публикацию».", Mark.NeedsYou);
        foreach (var (settings, _, _, _) in on)
            if (settings.Stopped is { } why)
                yield return Make($"publish stopped {settings.Account} {why}", "Публикация в аккаунт TikTok остановлена и ждёт вас",
                    $"{Who(state, settings.Account)} {why.TrimEnd('.')}. Проверьте аккаунт в настройках и нажмите «Продолжить публикацию».", Mark.NeedsYou);

        if (state.Recordings.Items.SelectMany(item => item.Clips.Select(clip => (Clip: clip, item.Channel))).Where(c => c.Clip is { Release.State: ReleaseState.Unknown, Stored.FileDeleted: false }).ToList() is { Count: > 0 } unclear)
            yield return Make("publish unclear", unclear.Count == 1 ? "Неясно, вышел ли клип в TikTok" : $"Неясно, вышли ли клипы в TikTok: {Russian.Clips(unclear.Count)}",
                unclear.Count == 1 ? $"{Who(state, unclear[0].Clip.Release!.Account, $"стример {unclear[0].Channel}")} Посмотрите в TikTok, там ли он, и ответьте у клипа: «Вышел» или «Не вышел». Сама программа его больше не отправит."
                    : "Посмотрите в TikTok, там ли они, и ответьте у каждого клипа: «Вышел» или «Не вышел». Сама программа их больше не отправит.", Mark.NeedsYou) with
            { Button = AffairButton.Clip, ClipId = unclear[0].Clip.Id, Matters = new(unclear.Select(c => $"publish unclear {c.Clip.Release!.Id}")) };

        if (state.Publish is not { Common.Stopped: null } publish)
            yield break;
        if (!publish.HasKey)
        {
            if (on.Exists(a => a.Waiting > 0))
                yield return !publish.HasKeyFolder ? Make("publish nofolder", "Клипы не уходят в TikTok: не найдена папка ключей", $"Клипы ждут в очереди. {PublishState.NoFolder}")
                    : Make("publish nokey", "Клипы не уходят в TikTok: нет ключа Zernio", "Клипы ждут в очереди. Вставьте ключ в настройках.");
            yield break;
        }

        var found = Found(publish).ToList();
        foreach (var group in found.GroupBy(f => IsCommon(f.Need) ? $"publish {f.Need}" : $"publish {f.Need} {f.Account.Settings.Account}"))
        {
            var (account, need, _) = group.First();
            var who = Who(state, account.Settings.Account) + (account.Waiting == 0 ? "" : $" В очереди {Russian.Clips(account.Waiting)}.");
            const string then = "Дальше программа продолжит сама.",
                maybeNew = "Подключится прежним — программа продолжит сама. Не помогло — в Zernio он теперь новый: выберите новый стримеру и включите. Клипы из очереди тогда останутся принятыми, отправить их можно у клипа: «Опубликовать».";
            var (title, text) = need switch
            {
                Need.Key => ("Клипы не уходят в TikTok: Zernio не принял ключ", $"Вставьте новый ключ в настройках. {then}"),
                Need.Plan => ("Клипы не уходят в TikTok: не хватает тарифа Zernio", $"На бесплатном — до двух аккаунтов TikTok. Уберите лишний или оплатите тариф в кабинете Zernio: программа сама ничего не оплачивает. {then}"),
                Need.Pages => ("Клипы не уходят в TikTok: в Zernio слишком много аккаунтов", $"Профилей или аккаунтов там больше, чем программа умеет показать. Уберите лишние в кабинете Zernio. {then}"),
                Need.Denied => ("Клипы не уходят в аккаунт TikTok: Zernio отказывает", $"{who} Проверьте в кабинете Zernio этот аккаунт и права ключа. {then}"),
                Need.NoAnswer => ("Zernio отказывает в доступе к аккаунту TikTok", $"{who} Программа не может узнать, вышел ли отправленный клип; новые тоже могут не уйти. Проверьте в кабинете Zernio этот аккаунт, тариф и права ключа."),
                Need.Lost => ("Аккаунт TikTok не подключён", $"{who} Подключите его снова в настройках и нажмите «Обновить список». {maybeNew}"),
                _ => ("Доступ к аккаунту TikTok истёк", $"{who} В настройках нажмите «Подключить TikTok», войдите в этот же аккаунт и нажмите «Обновить список». {maybeNew}"),
            };
            yield return Make(group.Key, title, text) with { Matters = new(group.Select(f => f.Matter)) };
        }

        foreach (var affair in StandingClips.Of(state, on.FindAll(a => !found.Exists(f => f.Account == a)), account => Who(state, account)))
            yield return affair;
    }

    /// <summary>It is an affair at once, in words of its own.</summary>
    public static bool IsToldAtOnce(string problem) => Problems.Any(p => problem.StartsWith(p.Words, StringComparison.Ordinal));

    /// <summary>NOTE-1: the key, the plan and the list are one for all the accounts.</summary>
    public static string Together(string matter) => StandingClips.IsOne(matter) ? StandingClips.Key : matter.Split(' ') is ["publish", nameof(Need.Key) or nameof(Need.Plan) or nameof(Need.Pages), ..] words ? $"publish {words[1]}" : matter;

    /// <summary>A list that came after the matter began says that it is over.</summary>
    /// <param name="accounts">Null: the service has not answered.</param>
    public static bool IsOver(string matter, IReadOnlyList<TikTokAccount>? accounts) => accounts is not null && matter.Split(' ') switch
    {
        ["publish", nameof(Need.Key) or nameof(Need.Pages), ..] => true,
        ["publish", nameof(Need.Lost) or nameof(Need.Expired), var id, ..] => accounts.Any(a => a.Id == id && !a.NeedsLogin),
        _ => false,
    };

    /// <summary>
    /// What every account waits for. The publisher forgets the problem while it tries again, in the closed hours, on a pause and at a restart; the user does not get it solved by that.
    /// The only place that decides which refusal before a sending is a matter.
    /// </summary>
    private static IEnumerable<(AccountState Account, Need Need, string Matter)> Found(PublishState publish)
    {
        foreach (var account in publish.Accounts.Where(a => a.Settings is { On: true, Stopped: null }))
        {
            var isAskedLong = account.AskedSince <= publish.Now - PublishState.Patience;
            Need? now = Problems.Where(p => Says(p.Words)).Select(p => (Need?)p.Need).FirstOrDefault();
            if (now is (Need.Denied or Need.Plan) && account.AskedSince is not null) // maybe only to the question about a clip that has gone
                now = isAskedLong ? Need.NoAnswer : null;
            if (now is { } need && (IsCommon(need) || HasWork(need)))
                yield return (account, need, Matter(need));
            else
                foreach (var old in Enum.GetValues<Need>().Where(n => HasWork(n) && publish.Told.Contains(Matter(n)) && (n is Need.NoAnswer || !Says(Passed))).Take(1))
                    yield return (account, old, Matter(old));

            bool Says(string words) => account.Problem?.StartsWith(words, StringComparison.Ordinal) == true;
            bool HasWork(Need need) => need is Need.NoAnswer ? isAskedLong : account.Waiting > 0 || (account.AskedSince is not null && need is not (Need.Lost or Need.Expired));
            // A later sending to this account shows that the matter was over; one to another account does not: the plan may be short for this one only.
            string Matter(Need need) => $"publish {need} {account.Settings.Account} {(need is Need.NoAnswer ? "" : account.LastSent)}";
        }
    }

    /// <summary>One for all the accounts.</summary>
    private static bool IsCommon(Need need) => need is Need.Key or Need.Plan or Need.Pages;

    /// <param name="whose">Null: whose clips go there now.</param>
    private static string Who(ScreenState state, string account, string? whose = null)
    {
        var name = PublishBlock.Name(account, state.Accounts);
        return $"{char.ToUpperInvariant(name[0])}{name[1..]}" + ((whose ?? (state.Publish is { } publish ? PublishBlock.Whose(publish, account) : null)) is { } streamer ? $", {streamer}." : ".");
    }

    private static Affair Make(string key, string title, string text, Mark mark = Mark.Error) => new(key, title, text, mark) { Button = AffairButton.Publishing };
}
