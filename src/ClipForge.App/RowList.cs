using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ClipForge.Engine.Screens;

namespace ClipForge.App;

/// <summary>A list of recordings that a refresh changes in its place.</summary>
internal sealed class RowList : ItemsControl
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows), typeof(Same<OverviewRow>), typeof(RowList),
        new((list, now) => Change(((RowList)list).shown, (Same<OverviewRow>?)now.NewValue ?? new([]), r => r.Id)));

    private readonly ObservableCollection<OverviewRow> shown = [];

    /// <summary>A press on a row: its <see cref="OverviewRow.Id"/>; true: on its button that leads to the clips.</summary>
    public event Action<string, bool>? Opened;

    public RowList()
    {
        ItemsSource = shown;
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            var button = (Button)e.OriginalSource;
            Opened?.Invoke(((OverviewRow)button.DataContext).Id, button.Name == "Watch");
        }));
    }

    public Same<OverviewRow>? Rows
    {
        get => (Same<OverviewRow>?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    /// <summary>What is the same stays where it is, and what has changed changes in its place: the focus is not lost and does not go to another recording (UI-7).</summary>
    internal static void Change<T>(ObservableCollection<T> shown, List<T> now, Func<T, object> key)
    {
        for (var i = shown.Count - 1; i >= 0; i--)
            if (!now.Exists(n => key(n).Equals(key(shown[i]))))
                shown.RemoveAt(i);
        for (var i = 0; i < now.Count; i++)
        {
            var at = shown.ToList().FindIndex(s => key(s).Equals(key(now[i])));
            if (at < 0)
                shown.Insert(i, now[i]);
            else
            {
                if (at != i)
                    shown.Move(at, i);
                if (!Equals(shown[i], now[i]))
                    shown[i] = now[i];
            }
        }
    }
}
