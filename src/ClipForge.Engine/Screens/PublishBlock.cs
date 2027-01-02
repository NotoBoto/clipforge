using ClipForge.Engine.Data;
using ClipForge.Engine.Publishing;
using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <param name="Id">Null: the clips of the streamer are not published.</param>
public sealed record AccountChoice(string? Id, string Name)
{
    public override string ToString() => Name; // the list and the screen reader
}

/// <param name="Waiting">Its clips in the queue: another account takes them out of it.</param>
public sealed record StreamerRow(string Id, string Name, string? Account, int Waiting, Same<AccountChoice> Choices)
{
    public AccountChoice Chosen => Choices.First(c => c.Id == Account);

    public string Consequences => $"Из очереди уйдут клипы этого стримера: {Waiting}. Они останутся принятыми, но сами уже не выйдут.";
}

/// <summary>What becomes of the clips of an account.</summary>
public enum Flow { Off, Stopped, Lost, Waits, Problem, NoStreamer, Goes }

/// <summary>One account, in words.</summary>
/// <param name="To">The name; null: Zernio has not named it, or it is not connected any more (then nothing can be turned on).</param>
/// <param name="Name">The same, or what to call it without a name.</param>
/// <param name="Resume">The button; empty: this account is not stopped.</param>
/// <param name="AsksConsent">PSET-1: nobody has agreed yet.</param>
/// <param name="Whose">Whose clips go there.</param>
/// <param name="Switch">Under «Публиковать»: what is going on, or why it cannot be turned on.</param>
public sealed record AccountCard(string Id, string? To, string Name, Mark Mark, string Title, string Below, PublishSettings Settings, string Resume, bool AsksConsent, bool CanAgree,
    string Switch, bool CanSwitch, string Whose, Flow Flow)
{
    public bool CanResume => To is not null;
    public string SwitchTitle => $"Публиковать в {Name}";
    public string Spoken => $"{Name}. {Title}. {Below}";
}

/// <summary>SET-8: publishing in the settings, in words.</summary>
/// <param name="Resume">The button for all the accounts; empty: there is no common stop.</param>
/// <param name="Accounts">About the list of the connected ones; may be empty.</param>
public sealed record PublishBlock(Mark Mark, string Title, string Below, string Resume, bool CanResume, bool HasKey, string Accounts, int ShelfDays,
    string Choosing, Same<StreamerRow> Streamers, Same<AccountCard> Cards)
{
    public bool HasKeyFolder { get; init; } = true;

    public const string Consent = "Согласен: клипы, которые я приму, выходят в TikTok сами, сразу и видимыми всем, во все аккаунты, где я включу публикацию. Удалить вышедший ролик программа не может, это делаю я сам в TikTok. Соглашаюсь с правилами TikTok за все такие клипы всех стримеров.";

    private const string AskNames = "нажмите «Обновить список»";

    /// <param name="isAgreed">The consent is ticked.</param>
    public static PublishBlock From(PublishState state, IReadOnlyList<TikTokAccount>? accounts, bool isAsked, string error, bool isAgreed, bool paused)
    {
        var known = state.HasKey ? accounts : null;
        var cards = state.Accounts.Select(a => Card(state, a, known, isAgreed, paused)).ToList();
        var on = cards.FindAll(c => c.Settings.On);
        var (mark, title, below) = State(state, cards, on, paused);
        return new(mark, title, below,
            state.Common.Stopped is null ? "" : on.FindAll(c => c.Flow != Flow.Stopped) is { Count: > 0 } resumed ? $"Продолжить публикацию в {Names(resumed)}" : "Снять общую остановку", on.TrueForAll(c => c.To is not null), state.HasKey,
            !state.HasKey ? First(state)
                : isAsked ? "Спрашиваем у Zernio имена аккаунтов…"
                : error != "" ? $"Имена аккаунтов узнать не получилось. {error}"
                : known is [] ? "Подключённых аккаунтов пока нет."
                : known is not null ? $"Подключено: {string.Join(", ", known.Select(a => Name(a.Id, known)))}."
                : "",
            state.Common.ShelfDays,
            state.Streamers.Count == 0 ? "Стримеров пока нет. Добавьте канал в разделе «Каналы»." : cards.Count == 0 ? "Выбирать пока не из чего: сначала подключите аккаунт TikTok." : "Сюда выйдут клипы, которые вы примете. Одному аккаунту можно дать несколько стримеров.",
            new(state.Streamers.Select(s => new StreamerRow(s.Id, s.Name, s.Account, s.Waiting, Choices(s, known)))),
            new(cards))
        { HasKeyFolder = state.HasKeyFolder };
    }

    /// <summary>The names the user reads on «Продолжить».</summary>
    /// <param name="account">Null: the common stop; it lets go only those that are on.</param>
    public List<TikTokAccount> ToResume(string? account) => Cards.FindAll(c => account is null ? c.Settings.On : c.Id == account).ConvertAll(c => new TikTokAccount(c.Id, c.To?[1..] ?? ""));

    /// <summary>After "Продолжить": only what goes on is said to go on.</summary>
    /// <param name="account">Null: the common stop was lifted.</param>
    public string Resumed(string? account)
    {
        var on = Cards.FindAll(c => c.Settings.On && (account is null || c.Id == account));
        var (goes, rest) = (on.FindAll(c => c.Flow == Flow.Goes), on.FindAll(c => c.Flow != Flow.Goes));
        return on.Count == 0 ? "Остановка снята. Публикация выключена"
            : goes.Count == 0 ? "Остановка снята, но клипы пока не уходят. Причина — в блоке «Публикация»"
            : $"Публикация продолжается в {Names(goes)}" + (rest.Count == 0 ? "" : $". Пока не уходят в {Names(rest)}");
    }

    /// <summary>TEXT-1, TEXT-2: what will be under a clip, and the warning (may be empty); also while it is being typed.</summary>
    public static (string Text, string Warning) Example(PublishSettings settings, string before, string after) =>
        settings with { Before = before, After = after } is var typed ? (typed.Text("[подпись от нейросети]"), typed.Warning is { } warning ? $"{warning}." : "") : default;

    /// <summary>A nameless account is offered only to the one who has it already: to choose is to publish there.</summary>
    private static Same<AccountChoice> Choices(StreamerState streamer, IReadOnlyList<TikTokAccount>? known)
    {
        List<AccountChoice> all = [new(null, "Не публиковать"), .. (known ?? []).Where(a => a.Name != "").Select(a => new AccountChoice(a.Id, $"@{a.Name}"))];
        if (all.TrueForAll(c => c.Id != streamer.Account))
            all.Add(new(streamer.Account, Name(streamer.Account!, known) + (known?.Any(a => a.Id == streamer.Account) == false ? ", не подключён" : "")));
        return new(all);
    }

    private static AccountCard Card(PublishState state, AccountState account, IReadOnlyList<TikTokAccount>? known, bool isAgreed, bool paused)
    {
        var settings = account.Settings;
        var found = known?.FirstOrDefault(a => a.Id == settings.Account);
        var (name, to, isLost) = (Name(settings.Account, known), found is { Name: not "" } ? $"@{found.Name}" : null, known is not null && found is null);
        var isExpired = found is { NeedsLogin: true };
        var missing = !state.HasKey ? First(state)
            : isLost || isExpired ? "Сначала подключите этот аккаунт снова."
            : to is null ? $"Сначала нужно узнать имя аккаунта: {AskNames}."
            : "";
        var isAsking = state.Common.AgreedAt is null && !settings.On;
        var (flow, mark, title, below) = State(state, account, isLost, isExpired, missing, paused, state.Streamers.Any(s => s.Account == settings.Account));
        var whose = Whose(state, settings.Account);
        return new(settings.Account, to, name, mark, title, $"{below} {char.ToUpper(whose[0])}{whose[1..]}.".TrimStart(), settings, settings.Stopped is null ? "" : $"Продолжить публикацию в {name}", isAsking, missing == "",
            settings.On ? "Принятые клипы выходят сами, сразу и видимыми всем. Если выключить, очередь остановится, но не сотрётся."
                : missing != "" ? $"Включить нельзя. {missing}"
                : isAsking && !isAgreed ? "Чтобы включить, отметьте согласие."
                : "Принятые клипы будут выходить сами, сразу и видимыми всем. Принятые раньше сами не уйдут" + (account.Waiting == 0 ? "." : $", но начнут выходить те, что уже в очереди: {Russian.Clips(account.Waiting)}."),
            settings.On || (missing == "" && (!isAsking || isAgreed)), whose, flow);
    }

    /// <summary>Of one account.</summary>
    private static (Flow, Mark, string Title, string Below) State(PublishState state, AccountState account, bool isLost, bool isExpired, string missing, bool paused, bool hasStreamers)
    {
        var (settings, queue) = (account.Settings, account.Waiting == 0 ? "Очередь пуста." : Queue(account.Waiting));
        if (settings.Stopped is { } reason)
            return (Flow.Stopped, Mark.NeedsYou, "Остановлена и ждёт вас", $"{reason.TrimEnd('.')}. {queue} Сейчас задано: {Limits(settings)}.{(missing == "" ? "" : $" {missing}")}");
        if (isLost && !hasStreamers) // what is left of a former connection: nobody waits for it
            return (settings.On ? Flow.NoStreamer : Flow.Off, Mark.Nothing, "Аккаунт не подключён", settings.On ? "Клипов для него нет, его можно выключить." : "");
        if (isLost)
            return (Flow.Lost, Mark.Error, "Аккаунт не подключён", "Так показала последняя проверка. Подключите его снова и нажмите «Обновить список». Не помогло — в Zernio он теперь новый: выберите новый стримеру и включите, числа и текст у него задаются заново.");
        if (isExpired) // ACC-7
            return (Flow.Lost, Mark.Error, "Доступ к аккаунту истёк", "Так показала последняя проверка. Нажмите «Подключить TikTok», войдите в этот же аккаунт, потом нажмите «Обновить список».");
        if (!settings.On)
            return (Flow.Off, Mark.Nothing, "Выключена", account.Waiting == 0 ? "" : $"Очередь ждёт включения: {Russian.Clips(account.Waiting)}.");
        if (!state.HasKey || state.Common.Stopped is not null || state.Problem is not null)
            return (Flow.Waits, Mark.Held, "Клипы сейчас не уходят", $"Причина — вверху, под словом «Публикация». {queue}");
        if (account.Problem is { } problem)
            return (Flow.Problem, Mark.NeedsYou, "Клипы сейчас не уходят", $"{problem.TrimEnd('.')}. Программа попробует снова сама. {queue}");
        if (paused)
            return (Flow.Waits, Mark.Held, "Пауза: клипы не уходят", queue);
        if (account.NextAt is not { } next)
            return hasStreamers ? (Flow.Goes, Mark.Done, "Включена", queue) : (Flow.NoStreamer, Mark.Nothing, "Включена, но публиковать нечего", "");
        return (Flow.Goes, Mark.Done, next <= state.Now ? "Следующий клип уходит сейчас"
            : $"Следующий клип уйдёт {(next.Date == state.Now.Date ? "сегодня" : next.Date == state.Now.Date.AddDays(1) ? "завтра" : Russian.Day(next, state.Now))} в {Russian.Time(next)}", queue);
    }

    /// <summary>Of all of them.</summary>
    private static (Mark, string Title, string Below) State(PublishState state, List<AccountCard> cards, List<AccountCard> on, bool paused)
    {
        if (state.Common.Stopped is { } reason) // ONCE-6: the accounts and the limits before "Продолжить"
            return (Mark.NeedsYou, "Публикация остановлена и ждёт вас", string.Join('\n', on.Select(c => $"{c.Name}: {c.Whose}, {Limits(c.Settings)}{(c.Flow == Flow.Stopped ? ". Остановлен и сам, продолжить его можно ниже" : "")}.").Prepend($"{reason.TrimEnd('.')}."))
                + (on.Find(c => c.To is null) is { } nameless ? $"\nПродолжить пока нельзя: {(state.HasKey ? $"неизвестно имя аккаунта. Для этого {AskNames} или выключите {nameless.Name}" : state.HasKeyFolder ? "нет ключа Zernio" : "не найдена папка ключей")}." : ""));
        if (state is { HasKey: false, HasKeyFolder: false })
            return on.Count == 0 ? (Mark.Nothing, "Публикация выключена", $"Не найдена папка ключей. {PublishState.NoFolder}") : (Mark.Error, "Клипы не уходят: не найдена папка ключей", PublishState.NoFolder);
        if (!state.HasKey)
            return on.Count == 0 ? (Mark.Nothing, "Публикация выключена", "Начните с ключа Zernio.") : (Mark.Error, "Клипы не уходят: нет ключа Zernio", "Вставьте ключ ниже.");
        if (on.Count == 0)
            return (Mark.Nothing, "Публикация выключена", cards.Count == 0 ? "Подключите аккаунт TikTok."
                : state.Streamers.All(s => s.Account is null) ? "Выберите ниже, какой стример в какой аккаунт публикуется."
                : "Принятые клипы никуда не уходят. Включается она у каждого аккаунта отдельно.");
        if (state.Problem is { } problem)
            return (Mark.NeedsYou, "Клипы сейчас не уходят", $"{problem.TrimEnd('.')}. Программа попробует снова сама.");
        List<AccountCard> Of(Flow flow) => on.FindAll(c => c.Flow == flow);
        var others = Of(Flow.Goes) is { Count: > 0 } going ? $" Принятые клипы выходят в {Names(going)}." : "";
        if (Of(Flow.Stopped) is { Count: > 0 } stopped)
            return (Mark.NeedsYou, $"Ждёт вас: {Names(stopped)}", "Причина и «Продолжить» — ниже, у аккаунта." + others);
        if (Of(Flow.Lost) is { Count: > 0 } lost)
            return (Mark.Error, $"Нужно подключить снова: {Names(lost)}", "Так показала последняя проверка. Что сделать — ниже, у аккаунта." + others);
        if (paused)
            return (Mark.Held, "Пауза: клипы не уходят", "Отправка продолжится, когда вы снимете паузу.");
        if (Of(Flow.Problem) is { Count: > 0 } held)
            return (Mark.NeedsYou, $"Клипы сейчас не уходят в {Names(held)}", "Причина — ниже, у аккаунта." + others);
        return others != "" ? (Mark.Done, "Публикация включена", others.TrimStart())
            : (Mark.Nothing, "Публикация включена, но публиковать нечего", $"Выберите ниже, чьи клипы идут в {Names(on)}.");
    }

    /// <summary>PSET-1: of the account whose name the user has read.</summary>
    public static Func<Database, Saved> TurnOn(AccountCard card) => database => Change(database, card.Id, s => s with { On = true }, $"Публикация в {card.To} включена");

    public static Func<Database, Saved> TurnOff(AccountCard card) => database => Change(database, card.Id, s => s with { On = false }, $"Публикация в {card.Name} выключена");

    public static Saved TurnAllOff(Database database) => OrRefused(() =>
    {
        foreach (var account in PublishSettings.All(database.Connection).Where(s => s.On))
            PublishSettings.Change(database, account.Account, s => s with { On = false });
        return new(0, null, "Публикация выключена");
    });

    /// <summary>KEY-2. The row is what the user has read; if the account is another one meanwhile, nothing is changed.</summary>
    public static Func<Database, Saved> Choose(StreamerRow row, AccountChoice to) => database => OrRefused(() =>
    {
        if (PublishSettings.AccountOf(database.Connection, row.Id) != row.Account)
            throw new RefusedException("Аккаунт стримера сменился, посмотрите ещё раз");
        PublishSettings.Choose(database, row.Id, to.Id);
        return new(0, null, to.Id is null ? $"{row.Name}: клипы не публикуются"
            : PublishSettings.Read(database.Connection, to.Id).On ? $"{row.Name}: принятые клипы выйдут в {to.Name}"
            : $"{row.Name}: выбран {to.Name}. Публикация в него пока выключена");
    });

    public static Saved SavePerDay(Database database, string account, string text) =>
        Number(database, account, text, s => s.PerDay, _ => (1, PublishSettings.MostPerDay, ""), (s, n) => s with { PerDay = n });

    public static Saved SaveGap(Database database, string account, string text) => Number(database, account, text, s => s.GapMinutes, _ => (1, 1440, ""), (s, n) => s with { GapMinutes = n });

    public static Saved SaveFrom(Database database, string account, string text) => Number(database, account, text, s => s.FromHour, s => (0, s.ToHour - 1, ""), (s, n) => s with { FromHour = n },
        s => $"Начало можно от 0 до {s.ToHour - 1}: конец сейчас в {s.ToHour}:00. Чтобы начинать позже, сначала измените конец");

    public static Saved SaveTo(Database database, string account, string text) =>
        Number(database, account, text, s => s.ToHour, s => (s.FromHour + 1, 24, ""), (s, n) => s with { ToHour = n },
            s => $"Конец можно от {s.FromHour + 1} до 24: начало сейчас в {s.FromHour}:00. Чтобы заканчивать раньше, сначала измените начало");

    /// <summary>PSET-6.</summary>
    public static Saved SaveShelf(Database database, string text) => OrRefused(() =>
    {
        var saved = Saved.Of(text, PublishCommon.Read(database.Connection).ShelfDays, 1, 90);
        PublishCommon.ChangeShelf(database, saved.Value);
        return saved;
    });

    public static Saved SaveBefore(Database database, string account, string text) => Change(database, account, s => s with { Before = text }, "Сохранено");

    public static Saved SaveAfter(Database database, string account, string text) => Change(database, account, s => s with { After = text }, "Сохранено");

    /// <summary>UI-8: the nearest number allowed.</summary>
    /// <param name="refusal">If given, nothing is changed instead: an hour that was not asked for could send a clip at a wrong time.</param>
    private static Saved Number(Database database, string account, string text, Func<PublishSettings, int> of, Func<PublishSettings, (int Least, int Most, string Why)> limits, Func<PublishSettings, int, PublishSettings> with, Func<PublishSettings, string>? refusal = null) => OrRefused(() =>
    {
        Saved? saved = null;
        PublishSettings.Change(database, account, s =>
        {
            var (least, most, why) = limits(s);
            saved = Saved.Of(text, of(s), least, most, why);
            return refusal is null || saved.Words == "Сохранено" ? with(s, saved.Value) : throw new RefusedException(refusal(s));
        });
        return saved!;
    });

    private static Saved Change(Database database, string account, Func<PublishSettings, PublishSettings> change, string words) => OrRefused(() =>
    {
        var isNew = false;
        PublishSettings.Change(database, account, s => change(s) is var after && (isNew = after != s) ? after : s);
        return new(0, isNew ? 0 : null, words);
    });

    /// <summary>A refusal has words for the user, and <see cref="Pipeline.Session.Change"/> would lose them.</summary>
    private static Saved OrRefused(Func<Saved> change)
    {
        try
        {
            return change();
        }
        catch (RefusedException e)
        {
            return new(0, null, $"Не сохранено. {e.Message.TrimEnd('.')}.") { IsRefused = true };
        }
    }

    /// <summary>Without a name the end of the number tells one from another.</summary>
    internal static string Name(string id, IReadOnlyList<TikTokAccount>? known) =>
        known?.FirstOrDefault(a => a.Id == id) is { Name: not "" } account ? $"@{account.Name}" : $"аккаунт …{id[^Math.Min(4, id.Length)..]}";

    internal static string Whose(PublishState state, string account) => state.Streamers.Where(s => s.Account == account).Select(s => s.Name).ToList() switch
    {
        [] => "стример не выбран",
        [var one] => $"стример {one}",
        var several => $"стримеры {string.Join(", ", several)}",
    };

    private static string First(PublishState state) => state.HasKeyFolder ? "Сначала сохраните ключ Zernio." : "Сначала нужна папка ключей.";

    private static string Names(List<AccountCard> cards) => string.Join(", ", cards.Select(c => c.Name));

    private static string Queue(int clips) => $"В очереди {Russian.Clips(clips)}.";

    private static string Limits(PublishSettings settings) => $"в сутки не больше {settings.PerDay}, не чаще раза в {Russian.Length(settings.GapMinutes * 60)}, с {settings.FromHour}:00 до {settings.ToHour}:00";
}
