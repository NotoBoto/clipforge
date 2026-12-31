using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;

namespace ClipForge.App.Screens.Settings;

internal partial class SoundBlock : UserControl
{
    public SoundBlock() => InitializeComponent();

    public Action Play { get; set; } = null!; // given by the screen

    /// <param name="sound">Null: not known now.</param>
    public void Show(bool? sound) => Switch.IsChecked = sound ?? Switch.IsChecked;

    private void OnListen(object sender, RoutedEventArgs e) => Play();

    private async void OnClick(object sender, RoutedEventArgs e)
    {
        var window = (MainWindow)Window.GetWindow(this);
        if (await window.SaveAsync(null, Attention.Save(Switch.IsChecked == true)) is null)
            window.Say("Не сохранено: ошибка программы.");
    }
}
