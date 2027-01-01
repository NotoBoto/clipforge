using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

public sealed record AccountRow(string Id, string Name, bool IsChosen)
{
    public override string ToString() => Name + (IsChosen ? ", выбран" : "");
}

/// <summary>SET-8: publishing in the settings, in words.</summary>
/// <param name="To">The name of the chosen account; null: not chosen, or Zernio has not named it (then nothing can be turned on).</param>
/// <param name="CanAgree">The consent names the account, so it waits for the name.</param>
/// <param name="Switch">Under «Публиковать»: what is going on, or why it cannot be turned on.</param>
public sealed record PublishBlock(Mark Mark, string Title, string Below, PublishSettings Settings, bool HasKey, string? To, string Account, Same<AccountRow> Accounts,
    string Consent, bool CanAgree, string Switch, bool CanSwitch, int Waiting)
{
    public string Resume => $"Продолжить публикацию{(To is null ? "" : $" в {To}")}";

    /// <param name="agreed">The account the consent was ticked for; null: it was not.</param>
    public static PublishBlock From(PublishState state, IReadOnlyList<TikTokAccount>? accounts, bool isAsked, string error, string? agreed, bool paused)
    {
        var settings = state.Settings;
        var to = state.HasKey && accounts?.FirstOrDefault(a => a.Id == settings.Account) is { } chosen ? Name(chosen) : null;
        var isLost = state.HasKey && settings.Account is not null && accounts is not null && to is null;
        var missing = !state.HasKey ? "Сначала сохраните ключ Zernio."
            : settings.Account is null ? "Сначала выберите аккаунт TikTok."
            : isLost ? "Сначала подключите выбранный аккаунт снова или выберите другой."
            : to is null ? "Сначала нужно узнать имя аккаунта: нажмите «Обновить список»."
            : "";
        var (mark, title, below) = State(state, to, isLost, missing, paused);
        return new(mark, title, below, settings, state.HasKey, to,
            !state.HasKey ? "Сначала сохраните ключ Zernio."
                : isAsked ? "Спрашиваем у Zernio имена аккаунтов…"
                : error != "" ? $"Имена аккаунтов узнать не получилось. {error}"
                : isLost ? "Выбранного аккаунта больше нет среди подключённых. Подключите его снова или выберите другой."
                : accounts is [] ? "Подключённых аккаунтов пока нет."
                : settings.Account is null && accounts is not null ? "Выберите, куда публиковать."
                : "",
            new(state.HasKey ? (accounts ?? []).Select(a => new AccountRow(a.Id, Name(a), a.Id == settings.Account)) : []),
            $"Согласен: все клипы, которые я приму, выходят в TikTok сами, сразу и видимыми всем, в аккаунт {to ?? "TikTok"}. Соглашаюсь с правилами TikTok за все такие клипы всех стримеров.",
            missing == "",
            settings.On ? $"Принятые клипы выходят сами, сразу и видимыми всем{(to is null ? "" : $", в {to}")}. Если выключить, очередь остановится, но не сотрётся."
                : missing != "" ? $"Включить нельзя. {missing}"
                : agreed != settings.Account ? "Чтобы включить, отметьте согласие."
                : "Клипы, принятые раньше, сами не уйдут." + (state.Waiting == 0 ? "" : $" А те, что уже в очереди, начнут выходить: {Russian.Clips(state.Waiting)}."),
            settings.On || (missing == "" && agreed == settings.Account), state.Waiting);
    }

    /// <summary>TEXT-1, TEXT-2: what will be under a clip, and the warning (may be empty); also while it is being typed.</summary>
    public static (string Text, string Warning) Example(string before, string after) =>
        new PublishSettings(false, null, 1, 1, 0, 24, before, after, null) is var typed ? (typed.Text("[подпись от нейросети]"), typed.Warning is { } warning ? $"{warning}." : "") : default;

    private static (Mark, string, string) State(PublishState state, string? to, bool isLost, string missing, bool paused)
    {
        var settings = state.Settings;
        if (settings.Stopped is { } reason)
            return (Mark.NeedsYou, "Публикация остановлена и ждёт вас",
                $"{reason.TrimEnd('.')}. {(state.Waiting == 0 ? "Очередь пуста" : Queue(state.Waiting))}. Сейчас задано: {(to is null ? "" : $"аккаунт {to}, ")}в сутки не больше {settings.PerDay}, не чаще раза в {Every(settings)}, с {settings.FromHour}:00 до {settings.ToHour}:00."
                + (missing == "" ? "" : $" {missing}"));
        if (!settings.On)
            return (Mark.Nothing, "Публикация выключена", state.Waiting == 0 ? "Принятые клипы никуда не уходят." : $"Очередь ждёт включения: {Russian.Clips(state.Waiting)}.");
        if (!state.HasKey)
            return (Mark.Error, "Клипы не уходят: нет ключа Zernio", "Вставьте ключ ниже.");
        if (isLost)
            return (Mark.Error, "Выбранный аккаунт TikTok больше не подключён", "Подключите его снова или выберите другой.");
        if (state.Problem is { } problem)
            return (Mark.NeedsYou, "Сейчас клипы не уходят", $"{problem.TrimEnd('.')}. Программа попробует снова сама.");
        if (paused)
            return (Mark.Held, "Пауза: клипы не уходят", "Отправка продолжится, когда вы снимете паузу.");
        if (state.NextAt is not { } next)
            return (Mark.Done, "Публикация включена", $"Очередь пуста. Следующий принятый клип уйдёт в {to ?? "TikTok"}.");
        return (Mark.Done, next <= state.Now ? "Следующий клип уходит сейчас"
            : $"Следующий клип уйдёт {(next.Date == state.Now.Date ? "сегодня" : next.Date == state.Now.Date.AddDays(1) ? "завтра" : Russian.Day(next, state.Now))} в {Russian.Time(next)}",
            $"{Queue(state.Waiting)}{(to is null ? "" : $", аккаунт {to}")}.");
    }

    /// <summary>PSET-1: consent and switch in one. The account is the one the user has read; another one meanwhile is refused.</summary>
    public static Func<Database, Saved> TurnOn(string account, string name) => database => Change(database,
        s => s.Account == account ? s with { On = true } : throw new RefusedException("Аккаунт сменился, посмотрите ещё раз"), $"Публикация включена. Принятые клипы выйдут в {name}");

    public static Saved TurnOff(Database database) => Change(database, s => s with { On = false }, "Публикация выключена");

    /// <summary>KEY-2: turns publishing off and empties the queue if there was another one.</summary>
    public static Func<Database, Saved> Choose(AccountRow row) => database => Change(database, s => s with { Account = row.Id }, $"Выбран аккаунт {row.Name}");

    public static Saved SavePerDay(Database database, string text) =>
        Number(database, text, s => s.PerDay, _ => (1, PublishSettings.MostPerDay, ""), (s, n) => s with { PerDay = n });

    public static Saved SaveGap(Database database, string text) => Number(database, text, s => s.GapMinutes, _ => (1, 1440, ""), (s, n) => s with { GapMinutes = n });

    public static Saved SaveFrom(Database database, string text) => Number(database, text, s => s.FromHour, s => (0, s.ToHour - 1, ""), (s, n) => s with { FromHour = n });

    public static Saved SaveTo(Database database, string text) =>
        Number(database, text, s => s.ToHour, s => (s.FromHour + 1, 24, "Конец должен быть позже начала."), (s, n) => s with { ToHour = n });

    /// <summary>PSET-6.</summary>
    public static Saved SaveShelf(Database database, string text) => Number(database, text, s => s.ShelfDays, _ => (1, 90, ""), (s, n) => s with { ShelfDays = n });

    public static Saved SaveBefore(Database database, string text) => Change(database, s => s with { Before = text }, "Сохранено");

    public static Saved SaveAfter(Database database, string text) => Change(database, s => s with { After = text }, "Сохранено");

    /// <summary>UI-8: the nearest number allowed.</summary>
    private static Saved Number(Database database, string text, Func<PublishSettings, int> of, Func<PublishSettings, (int Least, int Most, string Why)> limits, Func<PublishSettings, int, PublishSettings> with)
    {
        Saved? saved = null;
        PublishSettings.Change(database, s =>
        {
            var (least, most, why) = limits(s);
            saved = Saved.Of(text, of(s), least, most, why);
            return with(s, saved.Value);
        });
        return saved!;
    }

    /// <summary>A refusal has words for the user, and <see cref="Pipeline.Session.Change"/> would lose them.</summary>
    private static Saved Change(Database database, Func<PublishSettings, PublishSettings> change, string words)
    {
        try
        {
            var isNew = false;
            PublishSettings.Change(database, s => change(s) is var after && (isNew = after != s) ? after : s);
            return new(0, isNew ? 0 : null, words);
        }
        catch (RefusedException e)
        {
            return new(0, null, $"Не сохранено. {e.Message.TrimEnd('.')}.") { IsRefused = true };
        }
    }

    private static string Name(TikTokAccount account) => account.Name == "" ? "аккаунт без имени" : $"@{account.Name}";

    private static string Queue(int clips) => $"В очереди {Russian.Clips(clips)}";

    private static string Every(PublishSettings settings) => Russian.Length(settings.GapMinutes * 60);
}
