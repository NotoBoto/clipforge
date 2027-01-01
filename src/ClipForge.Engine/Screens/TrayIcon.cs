using ClipForge.Engine.Screens.State;

namespace ClipForge.Engine.Screens;

/// <summary>NOTE-7: the forms of the icon.</summary>
public enum TrayForm { Waits, Works, Paused, NeedsYou }

/// <summary>NOTE-7: the icon in the tray.</summary>
/// <param name="Hint">Seen under the mouse.</param>
public sealed record TrayIcon(TrayForm Form, string Hint)
{
    public static TrayIcon From(ScreenState state)
    {
        var affairs = Affairs.Of(state, null, out _).FindAll(a => a.Stops);
        return new(affairs.Count > 0 ? TrayForm.NeedsYou : state.Paused ? TrayForm.Paused : state.Recordings.IsGoing ? TrayForm.Works : TrayForm.Waits,
            $"{Product.Name}: " + (affairs switch
            {
                [] => Overview.From(state).Heading,
                [var one] => one.Title,
                _ => $"Нужно ваше внимание: {Russian.Count(affairs.Count, "дело", "дела", "дел")}",
            }) + (affairs.Count > 0 && state.Paused ? ". Пауза" : ""));
    }
}
