using System.Windows.Controls;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class SettingsScreen : UserControl, IScreen
{
    /// <param name="checkKey">SET-6: the key is looked at when the settings are opened, and by the button.</param>
    /// <param name="data">The path of the data folder.</param>
    /// <param name="openFolder">Opens this folder in Explorer, or this page in the browser: explorer.exe does both.</param>
    /// <param name="deleteVideo">The user has agreed to this question.</param>
    public SettingsScreen(Func<bool, Task> checkKey, Autostart autostart, string data, Action<string> openFolder, Action<DeletionQuestion> deleteVideo, Action playSound, PublishDesk? publishing)
    {
        InitializeComponent();
        Startup.Autostart = autostart;
        (Folders.DataContext, Folders.Open) = (new DataFolder(data), openFolder);
        Disk.DeleteVideo = deleteVideo;
        Sound.Play = playSound;
        (Publish.Desk, Publish.Open) = (publishing, openFolder);
        (Twitch.Check, Twitch.Open) = (checkKey, openFolder);
        _ = Task.Run(() => checkKey(false));
    }

    /// <summary>UI-9: a question waits for an answer.</summary>
    public bool IsAsking => Disk.IsAsking || Publish.IsAsking;

    public void Show(ScreenState state)
    {
        Disk.Show(state);
        Startup.Show();
        Sound.Show(state.Sound);
        ClipLength.Show(state.ClipLength);
        Publish.Show(state);
        Twitch.Show(state.Key, state.Channels is { Polls: true });
    }
}
