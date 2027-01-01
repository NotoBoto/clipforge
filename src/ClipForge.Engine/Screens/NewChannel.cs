using System.Text.Json;
using System.Text.RegularExpressions;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens.State;
using ClipForge.Engine.Twitch;

namespace ClipForge.Engine.Screens;

/// <summary>CHN-1: a channel by its name or a link to it.</summary>
internal static partial class NewChannel
{
    private const string Kept = "Имя сохранено в поле, нажмите «Добавить» ещё раз";

    /// <param name="ask">A request of the API.</param>
    /// <param name="key">The state of the key after the request.</param>
    /// <returns>The name of the new channel, null: nothing changed; and what to say.</returns>
    public static async Task<(string? Name, string Words)> AddAsync(string typed, DataFolder folder, TimeProvider clock,
        Func<string, CancellationToken, Task<JsonElement>> ask, Func<KeyState?> key, CancellationToken cancel)
    {
        var name = Address().Match(typed.Trim().ToLowerInvariant()).Groups[1].Value;
        if (name == "")
            return (null, "Нужно имя канала или ссылка на него.");
        using var database = Database.Open(folder, clock);
        if (WatchedChannel.Read(database.Connection).Exists(c => c.Name == name))
            return (null, "Этот канал уже добавлен.");
        string? number;
        try
        {
            number = TwitchAnswer.Users(await ask($"users?login={name}", cancel)).Find(u => u.Login == name).Id;
        }
        catch (TwitchException e)
        {
            return (null, TwitchBlock.From(key()) is { Stops: true, Affair: { } affair } ? $"{affair}, поэтому канал не проверить. Подробности — в настройках."
                : e.Check == CheckResult.NoConnection ? $"Нет связи с Twitch. {Kept}, когда связь появится."
                : $"Проверить канал не получилось. {Kept} через минуту.");
        }

        if (number is null)
            return (null, "Twitch не знает такого канала. Проверьте имя: оно стоит в адресе канала после twitch.tv/.");
        if (Channel.Set(database, new Profile { Name = name }, number))
            return (name, "Канал добавлен.");
        // WATCH-7: of a channel that is not watched the new name is never known, and the user would look for it in the list in vain.
        var former = WatchedChannel.Read(database.Connection).Find(c => c.TwitchId == number && c.Name != name)?.Name;
        return (null, former is null ? "Этот канал уже добавлен." : $"Этот канал уже добавлен под прежним именем: {former}.");
    }

    // The first word of a link may be a page of Twitch itself: a recording, a category.
    [GeneratedRegex(@"\A(?:(?:https?://)?(?:www\.|m\.)?twitch\.tv/(?!(?:videos|directory|popout|moderator|embed|search|settings)(?:[/?#]|\z))([a-z0-9_]{1,25})/?(?:[/?#].*)?|(?<1>[a-z0-9_]{1,25}))\z")]
    private static partial Regex Address();
}
