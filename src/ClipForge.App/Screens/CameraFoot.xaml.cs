using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ClipForge.Engine.Screens;

namespace ClipForge.App.Screens;

/// <summary>The bottom bar of the camera: it stays in its place while the screen is scrolled.</summary>
internal partial class CameraFoot : UserControl
{
    private CameraPage? page;

    public CameraFoot()
    {
        InitializeComponent();
        // In a narrow window the answers get the whole width, or the bar would hide the frame.
        SizeChanged += (_, _) => DockPanel.SetDock(End, ActualWidth < 52 * (double)FindResource("F14") ? Dock.Bottom : Dock.Right);
    }

    public Action<CameraButton> Press { get; init; } = _ => { };
    public Action Save { get; init; } = () => { };
    public Action Leave { get; init; } = () => { };

    /// <param name="page">Null: there are no frames to answer about.</param>
    public void Show(CameraPage? page)
    {
        this.page = page;
        SavePlace.MinWidth = 8.5 * (double)FindResource("F14");
        SavePlace.MaxWidth = SavePlace.MinWidth + 10;
        Answered.Text = page?.Answered;
        Keep.Visibility = page is { Stage: CameraStage.Sum, Look: null } ? Visibility.Visible : Visibility.Collapsed;
        if (page?.Buttons is var now && !Equals(Buttons.ItemsSource, now))
            Buttons.ItemsSource = now;
        Buttons.IsEnabled = page?.IsWaiting != true;
    }

    /// <summary>CAM-8: the bar does not listen for a moment, and it is seen.</summary>
    public void Hold()
    {
        if (SystemParameters.ClientAreaAnimation)
            Bar.BeginAnimation(OpacityProperty, new DoubleAnimation(0.4, 1, TimeSpan.FromSeconds(0.9)));
    }

    /// <summary>The button that helps; false: there is none.</summary>
    public bool FocusMain()
    {
        UpdateLayout();
        return page?.Buttons.FindIndex(b => b.IsMain) is >= 0 and var i && Buttons.ItemContainerGenerator.ContainerFromIndex(i) is { } item
            && VisualTreeHelper.GetChild(item, 0) is Button button && button.Focus();
    }

    /// <summary>CAM-8: a key held down does not answer for one scene after another.</summary>
    private void OnKey(object sender, KeyEventArgs e) => e.Handled = e is { IsRepeat: true, Key: Key.Enter or Key.Space };

    private void OnPress(object sender, RoutedEventArgs e) => Press(((CameraChoice)((FrameworkElement)sender).DataContext).Button);

    private void OnKeep(object sender, RoutedEventArgs e) => Save();

    private void OnLater(object sender, RoutedEventArgs e)
    {
        if (page?.IsHeld != true)
            Leave();
    }
}
