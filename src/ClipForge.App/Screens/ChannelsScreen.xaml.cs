using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

/// <summary>CHN-2.</summary>
internal partial class ChannelsScreen : UserControl, IScreen
{
    private readonly Action<string> open;
    private readonly ObservableCollection<ChannelRow> rows = [];

    /// <param name="open">By the name.</param>
    public ChannelsScreen(Action<string> open, NewChannelDraft adding)
    {
        this.open = open;
        InitializeComponent();
        List.ItemsSource = rows;
        New.Show(adding);
    }

    public void Show(ScreenState state)
    {
        RowList.Change(rows, ChannelPage.List(state), r => r.Id);
        (Nothing.Visibility, Box.Visibility) = rows.Count == 0 ? (Visibility.Visible, Visibility.Collapsed) : (Visibility.Collapsed, Visibility.Visible);
    }

    private void OnRow(object sender, RoutedEventArgs e) => open(((ChannelRow)((FrameworkElement)sender).DataContext).Name);
}
