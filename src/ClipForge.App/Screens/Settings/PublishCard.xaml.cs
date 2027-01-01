using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;

namespace ClipForge.App.Screens.Settings;

internal partial class PublishCard : UserControl
{
    /// <param name="account">The id; the card is of this account for as long as it lives.</param>
    public PublishCard(string account)
    {
        InitializeComponent();
        PerDay.Save = (database, text) => PublishBlock.SavePerDay(database, account, text);
        Gap.Save = (database, text) => PublishBlock.SaveGap(database, account, text);
        From.Save = (database, text) => PublishBlock.SaveFrom(database, account, text);
        To.Save = (database, text) => PublishBlock.SaveTo(database, account, text);
        Before.Save = (database, text) => PublishBlock.SaveBefore(database, account, text);
        After.Save = (database, text) => PublishBlock.SaveAfter(database, account, text);
        Before.Input.TextChanged += (_, _) => ShowExample(); // at once: while a field has the focus, nothing else is redrawn
        After.Input.TextChanged += (_, _) => ShowExample();
    }

    /// <summary>Saves, says what came of it and shows the cards again.</summary>
    public required Func<Func<Database, Saved>, Task> Save { get; init; }

    public required Func<AccountCard, Task> Allow { get; init; }

    public required Action<bool> Agree { get; init; }

    private AccountCard Now => (AccountCard)DataContext;

    public void Show(AccountCard card, bool isAgreed)
    {
        var wasStopped = DataContext is AccountCard { Resume: not "" };
        if (!card.Equals(DataContext))
            DataContext = card;
        var settings = card.Settings;
        PerDay.Show(settings.PerDay);
        Gap.Show(settings.GapMinutes);
        From.Show(settings.FromHour);
        To.Show(settings.ToHour);
        Before.Show(settings.Before);
        After.Show(settings.After);
        ShowExample();
        Resume.Visibility = Seen(card.Resume != "");
        Consent.Visibility = Seen(card.AsksConsent);
        (Consent.IsChecked, Switch.IsChecked) = (isAgreed, settings.On); // a switch that was not obeyed goes back
        if (card.Resume != "" && !wasStopped)
            Fold.IsExpanded = true; // the button that is waited for is inside
    }

    private static Visibility Seen(bool isSeen) => isSeen ? Visibility.Visible : Visibility.Collapsed;

    private void ShowExample()
    {
        if (DataContext is null)
            return;
        (Example.Text, WarningWords.Text) = PublishBlock.Example(Now.Settings, Before.Input.Text, After.Input.Text);
        Warning.Visibility = Seen(WarningWords.Text != "");
    }

    private async void OnResume(object sender, RoutedEventArgs e)
    {
        ((UIElement)Fold.Template.FindName("HeaderSite", Fold)).Focus(); // the button is about to go
        await Allow(Now);
    }

    private void OnConsent(object sender, RoutedEventArgs e) => Agree(Consent.IsChecked == true);

    private async void OnSwitch(object sender, RoutedEventArgs e) => await Save(Switch.IsChecked == true ? PublishBlock.TurnOn(Now) : PublishBlock.TurnOff(Now));
}
