using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>NOTE-10: when publishing waits for the user. What the program repeats by itself is not here.</summary>
internal static class PublishAffairs
{
    /// <summary>What a look before a sending has run into. The names are stored in the base (<see cref="Data.Notices"/>).</summary>
    private enum Need { Key, Plan, Pages, Lost, Expired }

    /// <summary>How <see cref="Publisher.ProblemOf"/> begins; the tests take these words from the real one.</summary>
    private static readonly (string Words, Need Need)[] Problems =
    [
        ("Zernio не принял ключ", Need.Key),
        (Zernio.Plan, Need.Plan),
        ("В Zernio профилей или аккаунтов больше", Need.Pages),
        ("Zernio не показывает этот аккаунт TikTok", Need.Lost),
        ("Доступ Zernio к этому аккаунту TikTok истёк", Need.Expired),
    ];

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

        if (state.Recordings.Items.SelectMany(item => item.Clips).Where(c => c is { Release.State: ReleaseState.Unknown, Stored.FileDeleted: false }).ToList() is { Count: > 0 } unclear)
            yield return Make("publish unclear", unclear.Count == 1 ? "Неясно, вышел ли клип в TikTok" : $"Неясно, вышли ли клипы в TikTok: {Russian.Clips(unclear.Count)}",
                unclear.Count == 1 ? $"{Who(state, unclear[0].Release!.Account)} Посмотрите в TikTok, там ли он, и ответьте у клипа: «Вышел» или «Не вышел». Сама программа его больше не отправит."
                    : "Посмотрите в TikTok, там ли они, и ответьте у каждого клипа: «Вышел» или «Не вышел». Сама программа их больше не отправит.", Mark.NeedsYou) with
            { Button = AffairButton.Clip, ClipId = unclear[0].Id, Matters = new(unclear.Select(c => $"publish unclear {c.Release!.Id}")) };

        if (state.Publish is not { Common.Stopped: null } publish)
            yield break;
        if (!publish.HasKey)
        {
            if (on.Exists(a => a.Waiting > 0))
                yield return Make("publish nokey", "Клипы не уходят в TikTok: нет ключа Zernio", "Клипы ждут в очереди. Вставьте ключ в настройках.");
            yield break;
        }

        foreach (var group in on.Where(a => a.Settings.Stopped is null).Select(a => (Account: a, Need: NeedOf(a, publish.Told))).Where(a => a.Need is not null)
            .GroupBy(a => a.Need is Need.Lost or Need.Expired ? $"publish {a.Need} {a.Account.Settings.Account}" : $"publish {a.Need}"))
        {
            var (account, need) = group.First();
            var who = $"{Who(state, account.Settings.Account)} В очереди {Russian.Clips(account.Waiting)}.";
            var (title, text) = need switch
            {
                Need.Key => ("Клипы не уходят в TikTok: Zernio не принял ключ", "Вставьте новый ключ в настройках."),
                Need.Plan => ("Клипы не уходят в TikTok: не хватает тарифа Zernio", "На бесплатном — до двух аккаунтов TikTok. Уберите лишний или оплатите тариф в кабинете Zernio: программа сама ничего не оплачивает."),
                Need.Pages => ("Клипы не уходят в TikTok: в Zernio слишком много аккаунтов", "Профилей или аккаунтов там больше, чем программа умеет показать. Уберите лишние в кабинете Zernio."),
                Need.Lost => ("Аккаунт TikTok не подключён", $"{who} Подключите его снова в настройках и нажмите «Обновить список»."),
                _ => ("Доступ к аккаунту TikTok истёк", $"{who} В настройках нажмите «Подключить TikTok», войдите в этот же аккаунт и нажмите «Обновить список»."),
            };
            yield return Make(group.Key, title, $"{text} Дальше программа продолжит сама.") with { Matters = new(group.Select(a => Matter(a.Account, a.Need!.Value))) };
        }
    }

    /// <summary>NOTE-1: the key, the plan and the list are one for all the accounts.</summary>
    public static string Together(string matter) => matter.Split(' ') is ["publish", nameof(Need.Key) or nameof(Need.Plan) or nameof(Need.Pages), ..] words ? $"publish {words[1]}" : matter;

    /// <summary>A list that came after the matter began says that it is over.</summary>
    /// <param name="accounts">Null: the service has not answered.</param>
    public static bool IsOver(string matter, IReadOnlyList<TikTokAccount>? accounts) => accounts is not null && matter.Split(' ') switch
    {
        ["publish", nameof(Need.Key) or nameof(Need.Pages), ..] => true,
        ["publish", nameof(Need.Lost) or nameof(Need.Expired), var id, ..] => accounts.Any(a => a.Id == id && !a.NeedsLogin),
        _ => false,
    };

    /// <summary>The publisher forgets the problem while it tries again, in the closed hours, on a pause and at a restart; the user does not get it solved by that.</summary>
    private static Need? NeedOf(AccountState account, IReadOnlySet<string> told)
    {
        Need? now = Problems.Where(p => account.Problem?.StartsWith(p.Words, StringComparison.Ordinal) == true).Select(p => (Need?)p.Need).FirstOrDefault();
        return now is Need.Key or Need.Plan or Need.Pages ? now // also when it is asked what became of a clip that was sent
            : account.Waiting == 0 ? null
            : now ?? Enum.GetValues<Need>().Cast<Need?>().FirstOrDefault(n => told.Contains(Matter(account, n!.Value)));
    }

    /// <summary>With the last sending: one that came later shows that the matter was over.</summary>
    private static string Matter(AccountState account, Need need) => $"publish {need} {account.Settings.Account} {account.LastSent}";

    private static string Who(ScreenState state, string account)
    {
        var name = PublishBlock.Name(account, state.Accounts);
        return $"{char.ToUpperInvariant(name[0])}{name[1..]}" + (state.Publish is { } publish ? $", {PublishBlock.Whose(publish, account)}." : ".");
    }

    private static Affair Make(string key, string title, string text, Mark mark = Mark.Error) => new(key, title, text, mark) { Button = AffairButton.Publishing };
}
