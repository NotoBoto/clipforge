using System.Windows;

namespace ClipForge.App;

/// <summary>UI-11, UI-5: the program cannot work; a message instead of the window.</summary>
internal partial class MessageWindow : Window
{
    public MessageWindow(string words)
    {
        InitializeComponent();
        Theme.Follow(this);
        Words.Text = char.ToUpperInvariant(words[0]) + words[1..];
    }
}
