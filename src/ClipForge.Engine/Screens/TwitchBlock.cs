using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>SET-6: every row of its table in words.</summary>
/// <param name="Connection">Said besides the state of the key; empty: nothing to add.</param>
/// <param name="Affair">OVR-4, for task 3.5; null: nothing is asked of the user.</param>
/// <param name="Stops">OVR-4: the affair changes the icon in the tray and comes as a notification.</param>
/// <param name="Heading">OVR-1, for task 3.5; null: the program has a key or does not know yet.</param>
public sealed record TwitchBlock(string Title, string Below, Mark Mark, string? Affair = null, bool Stops = false, string? Heading = null,
    string Connection = "", string? Folder = null)
{
    private const string Fields = "Файл twitch.json не читается: нужны поля client_id и client_secret.",
        NewIsBad = "Новый ключ Twitch не подошёл", Later = "Проверим снова через минуту.";

    /// <summary>OVR-1: what did not work out.</summary>
    internal static string Of(CheckResult check) => check == CheckResult.NoConnection ? "Нет связи с Twitch" : "Проверить каналы не получилось";

    /// <param name="polls">The watched channels are really being checked.</param>
    public static TwitchBlock From(KeyState? key, bool polls = false)
    {
        if (key is null)
            return new("Проверяем связь с Twitch…", "", Mark.Waits);
        var block = (key.Folder, key.File, key.Copy) switch
        {
            (SecretsFolder.NotSet, _, _) => None("Не задана папка секретов.", "Нужна переменная Windows CLIPFORGE_SECRETS. Задайте её и запустите ClipForge заново."),
            (SecretsFolder.Missing, _, _) => None($"Папки секретов нет: {key.Path}.", "Создайте её и нажмите «Проверить ещё раз»."),
            (_, KeyFile.NotChecked, _) => new("Новый файл twitch.json ещё не проверен.", "Не удаляйте его.", Mark.Waits),
            (_, KeyFile.Accepted, KeyCopy.NotSaved) => new("Ключ не удалось зашифровать, он лежит открытым.", "", Mark.NeedsYou, "Ключ Twitch лежит открытым"),
            (_, KeyFile.Accepted, KeyCopy.Works) => new("Ключ Twitch зашифрован.",
                "Удалите открытый файл twitch.json насовсем (Shift+Delete): из корзины ключ можно достать.", Mark.NeedsYou, "Удалите насовсем открытый файл с ключом Twitch"),
            (_, KeyFile.None, KeyCopy.Works) => key.Check != CheckResult.Good ? new($"{Of(key.Check)}.", Later, Mark.Waits) : new("Связь есть.", polls ? "Каналы проверяются раз в минуту." : "", Mark.Done),
            (_, KeyFile.Rejected, KeyCopy.Works) => new("Twitch не принял новый ключ.", "Работает прежний.", Mark.NeedsYou, NewIsBad),
            (_, KeyFile.Unreadable, KeyCopy.Works) => new(Fields, "Работает прежний ключ.", Mark.NeedsYou, NewIsBad),
            (_, KeyFile.Rejected, _) or (_, _, KeyCopy.Rejected) => new("Twitch не принял ключ",
                "Если файл twitch.json на месте, проверьте, нет ли в нём опечатки. Опечатки нет или файл удалён — создайте новый секрет на dev.twitch.tv "
                + "и положите файл целиком, с обоими полями: client_id и client_secret.",
                Mark.Error, "Twitch не принял ключ", true, "Новые стримы не видны: Twitch не принял ключ"),
            (_, KeyFile.Unreadable, _) => None(Fields, ""),
            _ => None("Ключ Twitch не найден.", "Положите в эту папку файл twitch.json с полями client_id и client_secret."),
        };
        return block with
        {
            Connection = key.Check != CheckResult.Good && block.Below != Later ? $"{Of(key.Check)}. {Later}" : "",
            Folder = key.Folder == SecretsFolder.There ? key.Path : null,
        };

        static TwitchBlock None(string title, string below) =>
            new(title, below, Mark.Error, "Не найден ключ Twitch", true, "Новые стримы не видны: нет ключа Twitch");
    }
}
