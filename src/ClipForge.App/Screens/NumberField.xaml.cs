using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;

namespace ClipForge.App.Screens;

internal partial class NumberField : UserControl
{
    private string shown = "";
    private bool isText;

    public NumberField() => InitializeComponent();

    public string Title
    {
        get => Heading.Text;
        set => AutomationProperties.SetName(Input, Heading.Text = value);
    }

    public string Hint
    {
        get => Below.Text;
        set => AutomationProperties.SetHelpText(Input, Below.Text = value);
    }

    /// <summary>It is a text and not a number, under its title and as wide as the place. More than one: Enter begins a new line.</summary>
    public int Lines
    {
        get => Input.MinLines;
        set
        {
            isText = true;
            (Place.Style, Input.Width, Input.HorizontalAlignment) = (null, double.NaN, HorizontalAlignment.Stretch);
            Place.Margin = new(0, 6, 0, 0);
            DockPanel.SetDock(Place, Dock.Bottom);
            (Input.MinLines, Input.AcceptsReturn, Input.TextWrapping) = (value, value > 1, value > 1 ? TextWrapping.Wrap : TextWrapping.NoWrap);
        }
    }

    /// <summary>The title is only for the screen reader: it is written above the column.</summary>
    public bool IsBare { set => (Words.Visibility, Place.Margin) = value ? (Visibility.Collapsed, default) : (Visibility.Visible, Place.Margin); }

    /// <summary>Saves the text; the limits are those of the engine.</summary>
    public Func<Database, string, Saved>? Save { get; set; }

    /// <summary>What is in the field is what is in the base.</summary>
    public bool IsSaved => Input.Text == shown;

    /// <summary>A save has ended, well or not.</summary>
    public event Action? Settled;

    /// <summary>What is typed and not saved yet stays.</summary>
    public void Show(int value) => Show($"{value}");

    public void Show(string value)
    {
        if (value != shown)
            Input.Text = shown = value;
    }

    private void OnLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not (MenuBase or System.Windows.Controls.MenuItem)) // "Insert" by the mouse is still typing
            SaveTyped();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            SaveTyped();
    }

    private void SaveTyped()
    {
        if (!Input.IsReadOnly && Input.Text != shown && Window.GetWindow(this) is MainWindow window)
            SaveAsync(window, Input.Text);
    }

    /// <param name="window">Remembered: "Отменить" also works from another screen, when this field is no longer in the window.</param>
    private async void SaveAsync(MainWindow window, string text, bool isUndo = false)
    {
        window.Say(null); // its "Отменить" would take back this change too
        Input.IsReadOnly = true; // not disabled: the focus would be lost (UI-7)
        var former = shown;
        var saved = await window.SaveAsync(Input, database => Save!(database, text));
        var isLost = saved is null or { IsRefused: true };
        if (isLost && isText && !isUndo)
            Input.Text = text; // not lost: it is saved when the field is left again
        else
            Input.Text = shown = isLost ? former : isText ? text : $"{saved!.Value}";
        Input.IsReadOnly = false;
        Settled?.Invoke();
        if (saved is null)
            window.Say("Не сохранено: ошибка программы.");
        else if (saved.IsRefused)
            window.Say(saved.Words);
        else if (isText && saved.Before is null) // nothing in the base has changed
            return;
        else if (!isUndo || Input.Text != text)
            window.Say(saved.Words, saved.Before is { } before ? () =>
            {
                Input.Focus(); // the button is about to go
                SaveAsync(window, isText ? former : $"{before}", isUndo: true);
            }
            : null);
    }
}
