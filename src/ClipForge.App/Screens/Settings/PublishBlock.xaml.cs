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
    private string? agreed; // the account the consent was ticked for
    private AccountRow? asked;
    private bool isAtWork, hasLooked;

    public PublishBlock()
    {
        InitializeComponent();
        (PerDay.Save, Gap.Save, From.Save, To.Save) = (Engine.Screens.PublishBlock.SavePerDay, Engine.Screens.PublishBlock.SaveGap, Engine.Screens.PublishBlock.SaveFrom, Engine.Screens.PublishBlock.SaveTo);
        (Shelf.Save, Before.Save, After.Save) = (Engine.Screens.PublishBlock.SaveShelf, Engine.Screens.PublishBlock.SaveBefore, Engine.Screens.PublishBlock.SaveAfter);
        Before.Input.TextChanged += (_, _) => ShowExample(); // at once: while a field has the focus, nothing else is redrawn
        After.Input.TextChanged += (_, _) => ShowExample();
    }

    /// <summary>Null: the block is not shown.</summary>
    public PublishDesk? Desk { get; set; }

    /// <summary>Opens this page in the browser.</summary>
    public Action<string> Open { get; set; } = _ => { };

    public bool IsAsking => KeyQuestion.Visibility == Visibility.Visible || asked is not null;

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

        PerDay.Show(publish.Settings.PerDay);
        Gap.Show(publish.Settings.GapMinutes);
        From.Show(publish.Settings.FromHour);
        To.Show(publish.Settings.ToHour);
        Shelf.Show(publish.Settings.ShelfDays);
        Before.Show(publish.Settings.Before);
        After.Show(publish.Settings.After);
        ShowExample();
        if (publish.Settings.On || publish.Settings.Account != agreed)
            agreed = null; // every turning on is a consent of its own
        var now = Engine.Screens.PublishBlock.From(publish, Desk.Accounts, Desk.IsAsked, Desk.Error, agreed, state.Paused);
        (Consent.IsChecked, Switch.IsChecked) = (agreed is not null, publish.Settings.On);
        if (now.Equals(DataContext))
            return;
        DataContext = now;
        Box.SetResourceReference(Border.BackgroundProperty, now.Mark switch { Mark.Error => "BadSoft", Mark.NeedsYou or Mark.Held => "WarnSoft", _ => "Sunken" });
        Resume.Visibility = Seen(publish.Settings.Stopped is not null);
        Resume.IsEnabled = now.CanAgree;
        KeyWords.Text = now.HasKey ? "Ключ сохранён и зашифрован, показать его нельзя. Чтобы заменить, вставьте новый." : "Создайте ключ в кабинете Zernio и вставьте сюда. Программа проверит его и сохранит зашифрованным.";
        DeleteKey.Visibility = Seen(now.HasKey && KeyQuestion.Visibility != Visibility.Visible);
        Consent.Visibility = Seen(!publish.Settings.On);
    }

    private void ShowExample()
    {
        (Example.Text, WarningWords.Text) = Engine.Screens.PublishBlock.Example(Before.Input.Text, After.Input.Text);
        Warning.Visibility = Seen(WarningWords.Text != "");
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
        OnKeep(sender, e); // one question at a time
        (KeyQuestion.Visibility, DeleteKey.Visibility) = (Visibility.Visible, Visibility.Collapsed);
        Face(KeyQuestion, KeepKey);
    }

    private async void OnDeleteKey(object sender, RoutedEventArgs e) => await WorkAsync(null, "", async window =>
    {
        Close();
        Key.Focus();
        // Off first: with another key the publishing would go on by itself.
        if (!await SaveAsync(window, Engine.Screens.PublishBlock.TurnOff))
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

    private async void OnChoose(object sender, RoutedEventArgs e)
    {
        var row = (AccountRow)((FrameworkElement)sender).DataContext;
        if (Now.Settings.Account is null)
        {
            await SaveAsync((MainWindow)Window.GetWindow(this), Engine.Screens.PublishBlock.Choose(row));
            Again.Focus(); // the button that was pressed is gone
            return;
        }

        Close();
        asked = row;
        AccountTitle.Text = $"Сменить аккаунт на {row.Name}?";
        AccountConsequences.Text = "Публикация выключится, очередь опустеет." + (Now.Waiting == 0 ? "" : $" Сейчас в ней клипов: {Now.Waiting}. Они останутся принятыми, но сами уже не выйдут.");
        AccountQuestion.Visibility = Visibility.Visible;
        Face(AccountQuestion, KeepAccount);
    }

    private async void OnSwitchAccount(object sender, RoutedEventArgs e) => await WorkAsync(null, "", async window =>
    {
        var row = asked!;
        Close();
        Again.Focus();
        await SaveAsync(window, Engine.Screens.PublishBlock.Choose(row));
    });

    private async void OnResume(object sender, RoutedEventArgs e) => await WorkAsync(null, "", async window =>
    {
        var error = await Desk!.AllowAsync();
        Heading.Focus(); // the button is about to go
        await window.RefreshAsync();
        window.Say(error ?? (Now.Settings.On ? $"Публикация продолжается, в {Now.To}" : "Остановка снята. Публикация выключена, включить её можно ниже"));
    });

    private void OnConsent(object sender, RoutedEventArgs e)
    {
        agreed = Consent.IsChecked == true ? Now.Settings.Account : null;
        Show(last!);
    }

    /// <summary>Not through <see cref="WorkAsync"/>: turning off must not wait for an answer of Zernio.</summary>
    private async void OnSwitch(object sender, RoutedEventArgs e) => await SaveAsync((MainWindow)Window.GetWindow(this),
        Switch.IsChecked == true ? Engine.Screens.PublishBlock.TurnOn(Now.Settings.Account!, Now.To!) : Engine.Screens.PublishBlock.TurnOff);

    /// <summary>UI-9: the focus is on the answer that changes nothing.</summary>
    private void Face(FrameworkElement question, Button keep)
    {
        UpdateLayout();
        keep.Focus();
        question.BringIntoView();
    }

    private void Close()
    {
        KeyQuestion.Visibility = AccountQuestion.Visibility = Visibility.Collapsed;
        DeleteKey.Visibility = Seen(Now.HasKey);
        asked = null;
    }

    private void OnKeep(object sender, RoutedEventArgs e)
    {
        var (wasKey, row) = (KeyQuestion.Visibility == Visibility.Visible, asked);
        Close();
        if (wasKey)
            DeleteKey.Focus();
        else if (row is not null)
            Again.Focus();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape || !IsAsking)
            return;
        OnKeep(sender, e);
        e.Handled = true;
    }
}
