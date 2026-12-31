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

    /// <summary>Saves the text; the limits are those of the engine.</summary>
    public Func<Database, string, Saved>? Save { get; set; }

    /// <summary>What is typed and not saved yet stays.</summary>
    public void Show(int value)
    {
        if ($"{value}" != shown)
            Input.Text = shown = $"{value}";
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
        var saved = await window.SaveAsync(Input, database => Save!(database, text));
        Input.Text = shown = saved is null ? shown : $"{saved.Value}";
        Input.IsReadOnly = false;
        if (saved is null)
            window.Say("Не сохранено: ошибка программы.");
        else if (!isUndo || $"{saved.Value}" != text)
            window.Say(saved.Words, saved.Before is { } before ? () =>
            {
                Input.Focus(); // the button is about to go
                SaveAsync(window, $"{before}", isUndo: true);
            }
            : null);
    }
}
