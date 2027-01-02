using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using Words = ClipForge.Engine.Screens.PublishBlock;

namespace ClipForge.App.Screens.Settings;

internal partial class PublishStreamer : UserControl
{
    private StreamerRow? shown;
    private AccountChoice? asked;
    private bool isFilling;

    public PublishStreamer() => InitializeComponent();

    /// <summary>Saves, says what came of it and shows the rows again.</summary>
    public required Func<Func<Database, Saved>, Task> Save { get; init; }

    public bool IsAsking => asked is not null;

    public void Show(StreamerRow row)
    {
        if (IsAsking || Choice.IsDropDownOpen) // the question is about what was read
            return;
        isFilling = true;
        if (!row.Choices.Equals(shown?.Choices))
            Choice.ItemsSource = row.Choices;
        Choice.SelectedItem = row.Chosen;
        isFilling = false;
        Choice.IsEnabled = row.Choices.Count > 1;
        AutomationProperties.SetName(Choice, $"Аккаунт TikTok для {Streamer.Text = row.Name}");
        shown = row;
    }

    private async void OnChoice(object sender, SelectionChangedEventArgs e)
    {
        if (isFilling || Choice.SelectedItem is not AccountChoice to)
            return;
        Choice.IsDropDownOpen = false; // now, or it would take the focus from the question later
        Choice.Focus();
        if (shown!.Waiting == 0)
        {
            await Save(Words.Choose(shown, to));
            return;
        }

        asked = to;
        QuestionTitle.Text = to.Id is null ? $"Не публиковать клипы {shown.Name}?" : $"Публиковать клипы {shown.Name} в {to.Name}?";
        Consequences.Text = shown.Consequences;
        Question.Visibility = Visibility.Visible;
        UpdateLayout();
        Keep.Focus(); // UI-9: the answer that changes nothing
        Question.BringIntoView();
    }

    private async void OnReplace(object sender, RoutedEventArgs e)
    {
        var to = asked!;
        Close();
        await Save(Words.Choose(shown!, to));
    }

    private void OnKeep(object sender, RoutedEventArgs e)
    {
        Close();
        Show(shown!);
    }

    private void Close()
    {
        (asked, Question.Visibility) = (null, Visibility.Collapsed);
        Choice.Focus();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsAsking)
            return;
        OnKeep(sender, e);
        e.Handled = true;
    }

    /// <summary>In a closed list the arrows would change the account at every press: they open it instead.</summary>
    private void OnChoiceKey(object sender, KeyEventArgs e)
    {
        if (Choice.IsDropDownOpen || e.Key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown))
            return;
        Choice.IsDropDownOpen = e.Handled = true;
    }

    /// <summary>The wheel over a closed list moves the page, not the account.</summary>
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Choice.IsDropDownOpen)
            return;
        e.Handled = true;
        RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }
}
