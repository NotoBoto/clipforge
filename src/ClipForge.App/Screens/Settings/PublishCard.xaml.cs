using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Data;
using ClipForge.Engine.Screens;
using Words = ClipForge.Engine.Screens.PublishBlock;

namespace ClipForge.App.Screens.Settings;

internal partial class PublishCard : UserControl
{
    /// <param name="account">The id; the card is of this account for as long as it lives.</param>
    public PublishCard(string account)
    {
        InitializeComponent();
        PerDay.Save = (database, text) => Words.SavePerDay(database, account, text);
        Gap.Save = (database, text) => Words.SaveGap(database, account, text);
        From.Save = (database, text) => Words.SaveFrom(database, account, text);
        To.Save = (database, text) => Words.SaveTo(database, account, text);
        Before.Save = (database, text) => Words.SaveBefore(database, account, text);
        After.Save = (database, text) => Words.SaveAfter(database, account, text);
        Before.Input.TextChanged += (_, _) => ShowExample(); // at once: while a field has the focus, nothing else is redrawn
        After.Input.TextChanged += (_, _) => ShowExample();
        Before.Settled += ShowExample;
        After.Settled += ShowExample;
    }

    /// <summary>Saves, says what came of it and shows the cards again.</summary>
    public required Func<Func<Database, Saved>, Task> Save { get; init; }

    /// <param name="by">The button.</param>
    public delegate Task Allowing(Button by, string account);

    public required Allowing Allow { get; init; }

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
        (Example.Text, WarningWords.Text) = Words.Example(Now.Settings, Before.Input.Text, After.Input.Text);
        ExampleTitle.Text = Before.IsSaved && After.IsSaved ? "Под клипом будет:" : "Ещё не сохранено, клипы выходят с прежним текстом. Если сохранится, под клипом будет:";
        Warning.Visibility = Seen(WarningWords.Text != "");
    }

    private async void OnResume(object sender, RoutedEventArgs e)
    {
        ((UIElement)Fold.Template.FindName("HeaderSite", Fold)).Focus(); // the button is about to go
        await Allow(Resume, Now.Id);
    }

    private void OnConsent(object sender, RoutedEventArgs e) => Agree(Consent.IsChecked == true);

    private async void OnSwitch(object sender, RoutedEventArgs e) => await Save(Switch.IsChecked == true ? Words.TurnOn(Now) : Words.TurnOff(Now));
}
