using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens.Settings;

internal partial class PublishBlock : UserControl
{
    private ScreenState? last;
    private bool isAgreed, isAtWork, hasLooked;

    public PublishBlock()
    {
        InitializeComponent();
        Shelf.Save = Engine.Screens.PublishBlock.SaveShelf;
    }

    /// <summary>Null: the block is not shown.</summary>
    public PublishDesk? Desk { get; set; }

    /// <summary>Opens this page in the browser.</summary>
    public Action<string> Open { get; set; } = _ => { };

    public bool IsAsking => KeyQuestion.Visibility == Visibility.Visible || Streamers.Children.Cast<PublishStreamer>().Any(s => s.IsAsking);

    private Engine.Screens.PublishBlock Now => (Engine.Screens.PublishBlock)DataContext;

    public void Show(ScreenState state)
    {
        if (Desk is null || state.Publish is not { } publish)
            return;
        last = state;
        Desk.Changed = () => Show(last);
        Visibility = Visibility.Visible;
        if (!hasLooked && publish.HasKey && Desk.Accounts is null)
        {
            hasLooked = true;
            _ = Desk.LookAsync(); // comes back here
        }

        Shelf.Show(publish.Common.ShelfDays);
        isAgreed &= publish.Common.AgreedAt is null;
        var now = Engine.Screens.PublishBlock.From(publish, Desk.Accounts, Desk.IsAsked, Desk.Error, isAgreed, state.Paused);
        Fit(Streamers, now.Streamers.Select(s => s.Id), _ => new PublishStreamer { Save = SaveAsync });
        foreach (var (row, place) in now.Streamers.Zip(Streamers.Children.Cast<PublishStreamer>()))
            place.Show(row);
        Fit(Cards, now.Cards.Select(c => c.Id), id => new PublishCard(id) { Save = SaveAsync, Allow = card => AllowAsync(card.Id, card.Name, card.Settings.On), Agree = Agree, Fold = { IsExpanded = now.Cards.Count == 1 } });
        foreach (var (card, place) in now.Cards.Zip(Cards.Children.Cast<PublishCard>()))
            place.Show(card, isAgreed);
        if (now.Equals(DataContext))
            return;
        DataContext = now;
        Box.SetResourceReference(Border.BackgroundProperty, now.Mark switch { Mark.Error => "BadSoft", Mark.NeedsYou or Mark.Held => "WarnSoft", _ => "Sunken" });
        Resume.Visibility = Seen(now.Resume != "");
        KeyWords.Text = now.HasKey ? "Ключ сохранён и зашифрован, показать его нельзя. Чтобы заменить, вставьте новый." : "Создайте ключ в кабинете Zernio и вставьте сюда. Программа проверит его и сохранит зашифрованным.";
        DeleteKey.Visibility = Seen(now.HasKey && KeyQuestion.Visibility != Visibility.Visible);
    }

    /// <summary>One control for each id, in this order. Those that stay are not touched: the focus and what is typed are in them.</summary>
    private static void Fit(Panel panel, IEnumerable<string> ids, Func<string, FrameworkElement> make)
    {
        var wanted = ids.ToList();
        foreach (var gone in panel.Children.Cast<FrameworkElement>().Where(c => !wanted.Contains((string)c.Tag)).ToList())
            panel.Children.Remove(gone);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < panel.Children.Count && (string)((FrameworkElement)panel.Children[i]).Tag == wanted[i])
                continue;
            var place = panel.Children.Cast<FrameworkElement>().FirstOrDefault(c => (string)c.Tag == wanted[i]);
            if (place is null)
                (place = make(wanted[i])).Tag = wanted[i];
            else
                panel.Children.Remove(place);
            panel.Children.Insert(i, place);
        }
    }

    private static Visibility Seen(bool isSeen) => isSeen ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>One press at a time; the button is not disabled: the focus would be lost (UI-7).</summary>
    private async Task WorkAsync(Button? by, string words, Func<MainWindow, Task> work)
    {
        if (isAtWork || Window.GetWindow(this) is not MainWindow window)
            return;
        isAtWork = true;
        var former = by?.Content;
        if (by is not null)
            by.Content = words;
        try
        {
            await work(window);
        }
        finally
        {
            if (by is not null)
                by.Content = former;
            isAtWork = false;
        }
    }

    /// <summary>A change of the base.</summary>
    /// <returns>False: it was not saved, and the user is told.</returns>
    private async Task<bool> SaveAsync(MainWindow window, Func<Database, Saved> change)
    {
        var saved = await window.SaveAsync(null, change);
        window.Say(saved?.Words ?? "Не сохранено: ошибка программы.");
        Show(last!); // a switch that was not obeyed goes back
        return saved is { IsRefused: false };
    }

    private Task SaveAsync(Func<Database, Saved> change) => SaveAsync((MainWindow)Window.GetWindow(this), change);

    private static void Put(TextBlock error, string? words)
    {
        error.Text = words ?? "";
        if (words is not null)
            UIElementAutomationPeer.CreatePeerForElement(error).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnKeyEnter(object sender, KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
            OnSaveKey(sender, e);
    }

    private async void OnSaveKey(object sender, RoutedEventArgs e) => await WorkAsync(SaveKey, "Проверяем…", async window =>
    {
        SaveKey.Focus(); // while the field has the focus, nothing on the screen changes
        Put(KeyError, null);
        var error = await Desk!.SaveKeyAsync(Key.Password);
        Put(KeyError, error);
        if (error is not null)
            return;
        Key.Clear();
        window.Say("Ключ сохранён");
        await window.RefreshAsync();
    });

    private void OnAskDelete(object sender, RoutedEventArgs e)
    {
        (KeyQuestion.Visibility, DeleteKey.Visibility) = (Visibility.Visible, Visibility.Collapsed);
        UpdateLayout();
        KeepKey.Focus(); // UI-9: the answer that changes nothing
        KeyQuestion.BringIntoView();
    }

    private async void OnDeleteKey(object sender, RoutedEventArgs e) => await WorkAsync(null, "", async window =>
    {
        Close();
        Key.Focus();
        // Off first: with another key the publishing would go on by itself.
        if (!await SaveAsync(window, Engine.Screens.PublishBlock.TurnAllOff))
            return;
        var error = await Desk!.DeleteKeyAsync();
        Put(KeyError, error);
        SaveKey.Focus(); // as above
        await window.RefreshAsync();
        window.Say(error is null ? "Ключ удалён, публикация выключена" : "Ключ не удалён, публикация выключена");
    });

    private async void OnConnect(object sender, RoutedEventArgs e) => await WorkAsync(Connect, "Открываем…", async _ =>
    {
        Put(ConnectError, null);
        var (page, error) = await Desk!.ConnectAsync();
        Put(ConnectError, error);
        if (page is not null)
            Open(page.AbsoluteUri);
    });

    private async void OnAgain(object sender, RoutedEventArgs e) => await WorkAsync(Again, "Спрашиваем…", async _ =>
    {
        Put(ConnectError, null);
        await Desk!.LookAsync();
        UIElementAutomationPeer.CreatePeerForElement(AccountWords).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    });

    private async void OnResume(object sender, RoutedEventArgs e)
    {
        var on = Now.Cards.FindAll(c => c.Settings.On);
        Heading.Focus(); // the button is about to go
        await AllowAsync(null, string.Join(", ", on.Select(c => c.Name)), on.Count > 0);
    }

    /// <param name="account">Null: the common stop.</param>
    private Task AllowAsync(string? account, string names, bool isOn) => WorkAsync(null, "", async window =>
    {
        var error = await Desk!.AllowAsync(account);
        await window.RefreshAsync();
        window.Say(error ?? (isOn ? $"Публикация продолжается в {names}" : "Остановка снята. Публикация выключена"));
    });

    private void Agree(bool agreed)
    {
        isAgreed = agreed;
        Show(last!);
    }

    private void Close()
    {
        KeyQuestion.Visibility = Visibility.Collapsed;
        DeleteKey.Visibility = Seen(Now.HasKey);
    }

    private void OnKeep(object sender, RoutedEventArgs e)
    {
        Close();
        DeleteKey.Focus();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape || KeyQuestion.Visibility != Visibility.Visible)
            return;
        OnKeep(sender, e);
        e.Handled = true;
    }
}
