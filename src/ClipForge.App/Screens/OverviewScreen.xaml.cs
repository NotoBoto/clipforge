using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal partial class OverviewScreen : UserControl, IScreen
{
    public OverviewScreen() => InitializeComponent();

    public void Show(ScreenState state)
    {
        var now = Overview.From(state);
        if (!now.Equals(DataContext)) // nothing new: nothing is redrawn
            DataContext = now;
    }
}
