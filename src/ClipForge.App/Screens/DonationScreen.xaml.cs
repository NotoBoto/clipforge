using System.Windows;
using System.Windows.Controls;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using Place = ClipForge.Engine.Channels.Rect;

namespace ClipForge.App.Screens;

/// <summary>CHN-5: where the donations come up, one frame by the rules of the camera (CAM-7) over any moment of the newest recording.</summary>
internal partial class DonationScreen : UserControl, IScreen
{
    private readonly CameraDesk desk;
    private ChannelProfile channel;
    private readonly RecordingItem recording;
    private readonly CancellationTokenSource stop = new();
    private MainWindow? window;
    private CameraPage? page; // null: no picture yet
    private Place? place;
    private bool isSaved;

    public DonationScreen(CameraDesk desk, ChannelProfile channel, RecordingItem recording)
    {
        (this.desk, this.channel, this.recording, place) = (desk, channel, recording, channel.Profile.DonationArea);
        InitializeComponent();
        Under.Text = ChannelPage.UnderDonations(recording, desk.Clock.GetLocalNow());
        Frame.Changed = _ => Draw();
        Frame.Say = words => window?.Say(words);
        Seek.Maximum = Math.Floor(recording.LengthS!.Value);
        Loaded += (_, _) =>
        {
            window = (MainWindow)Window.GetWindow(this);
            window.Scroll.SizeChanged += OnRoom;
            OnRoom(this, null);
            Seek.Value = Math.Floor(Seek.Maximum / 2);
        };
        Unloaded += (_, _) =>
        {
            stop.Cancel();
            window!.Scroll.SizeChanged -= OnRoom;
            if (!isSaved && place != channel.Profile.DonationArea && !window.MayClose)
                window.Say("Место доната не сохранено");
        };
        ShowLinks();
    }

    /// <summary>A picture for the slider is being made.</summary>
    internal bool IsTaking { get; private set; }

    public Action Leave { get; init; } = () => { };

    /// <summary>UI-9: "Отменить" of the former marking may come to this screen as it was opened again.</summary>
    public void Show(ScreenState state)
    {
        if (state.Profiles.FirstOrDefault(p => p.Channel.Id == channel.Channel.Id) is not { } now)
            return;
        Channel.Content = now.Channel.Name; // WATCH-7
        if (now.Profile.DonationArea == channel.Profile.DonationArea)
            return;
        (channel, place) = (now, now.Profile.DonationArea);
        if (page is not null)
            Put(page.Now.At, page.PictureOf(page.Now.At));
    }

    /// <summary>"Сохранить" and the slider are seen together with the frame, unless the window is very low.</summary>
    private void OnRoom(object sender, SizeChangedEventArgs? e) => Frame.MaxHeight = Math.Max(200, window!.Scroll.ActualHeight - 340);

    private async void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        Where.Text = ChannelPage.WhereDonations(Seek.Value, Seek.Maximum);
        if (IsTaking)
            return; // it takes the newest place itself
        IsTaking = true;
        for (var at = -1.0; at != Seek.Value && !stop.IsCancellationRequested;)
        {
            at = Seek.Value;
            var picture = await desk.TakeAsync(recording.Row.Id, at, stop.Token);
            if (stop.IsCancellationRequested)
                return;
            Wrong.Visibility = picture is null ? Visibility.Visible : Visibility.Collapsed;
            if (picture is null)
                continue;
            Frame.ReleaseMouseCapture(); // what is being drawn stays as it is now
            Put(at, picture);
        }

        IsTaking = false;
    }

    private void Put(double at, Picture picture)
    {
        page = new(new(recording.Row.Id, [new(at, place)]), Seek.Maximum, [new(at, picture)], desk.Clock) { Name = "Место доната" };
        Draw();
    }

    private void Draw()
    {
        if (page!.Now.Place != place)
            window!.DropUndo((typeof(DonationScreen), channel.Channel.Id));
        place = page.Now.Place;
        Frame.Show(page);
        ShowLinks();
    }

    private void ShowLinks() => (Keep.IsEnabled, Remove.Visibility, ReturnMine.Visibility) =
        (page is not null, page is null || place is null ? Visibility.Collapsed : Visibility.Visible, page is { CanReturnMine: true } ? Visibility.Visible : Visibility.Collapsed);

    private void OnRemove(object sender, RoutedEventArgs e) => Change(p => p.Remove());

    private void OnReturnMine(object sender, RoutedEventArgs e) => Change(p => p.ReturnMine());

    private void Change(Action<CameraPage> change)
    {
        change(page!);
        Draw();
        Frame.Focus(); // the link may be gone
    }

    private void OnLeave(object sender, RoutedEventArgs e) => Leave();

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var (window, id, area, former) = (this.window!, channel.Channel.Id, place, channel.Profile.DonationArea);
        if (await window.SaveAsync(null, database => ChannelFields.DonationArea(database, id, area)) is not { } saved)
        {
            window.Say("Не сохранено: ошибка программы.");
            return;
        }

        isSaved = true;
        if (IsLoaded)
            Leave();
        window.Say(area is null ? "Места доната больше нет" : "Место доната сохранено",
            saved.Before is null ? null : async () => await window.SaveAsync(null, database => ChannelFields.DonationArea(database, id, former)), (typeof(DonationScreen), id));
    }
}
