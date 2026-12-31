using System.Windows.Controls;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class SettingsScreen : UserControl, IScreen
{
    /// <param name="checkKey">SET-6: the key is looked at when the settings are opened, and by the button.</param>
    public SettingsScreen(Func<bool, Task> checkKey)
    {
        InitializeComponent();
        Twitch.Check = checkKey;
        _ = Task.Run(() => checkKey(false));
    }

    public void Show(ScreenState state)
    {
        ClipLength.Show(state.ClipLength);
        Twitch.Show(state.Key, state.Channels is { Polls: true });
    }
}
