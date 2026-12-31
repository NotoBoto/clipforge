using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens.Settings;

internal partial class ClipLengthBlock : UserControl
{
    public ClipLengthBlock()
    {
        InitializeComponent();
        Field.Save = Engine.Screens.ClipLengthBlock.Save;
    }

    public void Show(ClipLengthState? state)
    {
        Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        if (state is null)
            return;
        var now = Engine.Screens.ClipLengthBlock.From(state);
        Field.Show(now.Longest);
        WarningWords.Text = now.Warning;
        Warning.Visibility = now.Warning == "" ? Visibility.Collapsed : Visibility.Visible;
    }
}
