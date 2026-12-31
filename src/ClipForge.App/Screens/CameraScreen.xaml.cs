using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;

namespace ClipForge.App.Screens;

internal sealed record ThumbItem(CameraThumb Thumb, ImageSource Image);

/// <summary>CAM-1…CAM-8, CAM-12: the camera is marked by hand on the frames of a recording.</summary>
internal partial class CameraScreen : UserControl, IScreen
{
    private readonly CameraDesk desk;
    private readonly string channel;
    private readonly ObservableCollection<ThumbItem> thumbs = [];
    private CancellationTokenSource stop = new();
    private MainWindow? window; // remembered: the last words are said when the screen is no longer in it
    private CameraStart? start;
    private CameraPage? page;
    private CameraDraft? kept; // as it is in the base; null: there is none
    private CameraDraft? opened;
    private int saves;
    private bool isDrawing, isTaking;

    public CameraScreen(CameraDesk desk, string channel)
    {
        (this.desk, this.channel) = (desk, channel);
        InitializeComponent();
        Foot = new() { Press = OnPress, Leave = () => Leave() };
        Channel.Text = channel;
        Thumbs.ItemsSource = thumbs;
        Frame.Changed = isDone =>
        {
            if (isDone)
                Draw(keep: true);
            else if (page is not null)
                Frame.Show(page); // other words and buttons take another room, and the picture would move under the hand
        };
        Frame.Say = words => window?.Say(words);
        Loaded += (_, _) => OnLoaded();
        Unloaded += (_, _) => OnUnloaded();
    }

    public CameraFoot Foot { get; }
    public Action Leave { get; init; } = () => { };

    /// <summary>The frames do not change by themselves; only the video can go away.</summary>
    public void Show(ScreenState state)
    {
        if (page is not null && state.Recordings.Items.Any(i => i.Row.Id == page.Draft.Recording && i.Row.VideoDeleted))
            Tell(CameraMessage.Gone);
    }

    private void OnLoaded()
    {
        window = Window.GetWindow(this) as MainWindow;
        window!.Scroll.SizeChanged += OnRoom;
        OnRoom(this, null);
        _ = LoadAsync();
    }

    private void OnUnloaded()
    {
        stop.Cancel();
        window!.Scroll.SizeChanged -= OnRoom;
        if (kept is not null && !window.MayClose)
            window.Say("Отметка не сохранена, но не потеряна: её можно продолжить");
    }

    /// <summary>A frame that does not fit into the window could not be drawn on without scrolling.</summary>
    private void OnRoom(object sender, SizeChangedEventArgs? e) => Frame.MaxHeight = Math.Max(120, window!.Scroll.ActualHeight - 16);

    private async Task LoadAsync()
    {
        stop.Cancel();
        stop = new();
        var cancel = stop.Token;
        Tell(CameraMessage.Preparing);
        GiveUpGone.Visibility = Visibility.Collapsed;
        await desk.One.WaitAsync();
        try
        {
            start = await Task.Run(() => desk.Read(channel));
        }
        finally
        {
            desk.One.Release();
        }

        if (cancel.IsCancellationRequested)
            return;
        kept = start?.Draft;
        Under.Text = CameraPage.Under(start?.Date, desk.Clock.GetLocalNow());
        if (start?.Recording is not { } recording)
        {
            Tell(start is null ? CameraMessage.Failed : start.VideoGone ? CameraMessage.Gone : CameraMessage.NotYet);
            return;
        }

        var draft = opened = start.Draft ?? CameraDraft.New(recording, start.Length);
        var pictures = new Dictionary<double, Picture>();
        foreach (var scene in draft.Scenes)
        {
            MessageText.Text = $"Готово: {pictures.Count} из {draft.Scenes.Count}";
            if (await desk.TakeAsync(recording, scene.At, cancel) is { } picture)
                pictures[scene.At] = picture;
            if (cancel.IsCancellationRequested)
                return;
        }

        if (pictures.Count == 0) // it may have been deleted meanwhile
        {
            var isGone = await Task.Run(() => desk.Read(channel)) is { Recording: null };
            if (!cancel.IsCancellationRequested)
                Tell(isGone ? CameraMessage.Gone : CameraMessage.Failed);
            return;
        }

        Seek.Maximum = Math.Floor(start.Length);
        page = new(draft, start.Length, pictures, desk.Clock);
        (Message.Visibility, Work.Visibility) = (Visibility.Collapsed, Visibility.Visible);
        Opened();
    }

    private void Tell(CameraMessage message)
    {
        page = null;
        (MessageTitle.Text, MessageText.Text) = (message.Title, message.Text);
        (Message.Visibility, Work.Visibility) = (Visibility.Visible, Visibility.Collapsed);
        GiveUpGone.Visibility = kept is null ? Visibility.Collapsed : Visibility.Visible;
        Foot.Show(null);
    }

    /// <summary>Another scene: the bar waits, the focus is on the button that helps.</summary>
    private void Opened()
    {
        Draw(keep: true);
        Foot.Hold();
        Question.BringIntoView(new(0, 0, 1, Frame.ActualHeight + 80)); // with the frame, as far as it fits
        if (!Foot.FocusMain())
            Question.Focus();
    }

    private void Draw(bool keep)
    {
        if (page is not { } now)
            return;
        isDrawing = true;
        (Question.Text, Below.Text, Where.Text) = (now.Title, now.Below, now.Where);
        Frame.Show(now);
        Sample.Show(now);
        Example.Visibility = Seen(now.Clip.Count > 0);
        ExampleWords.Text = $"Так выглядит в клипе {now.Title.Split('.')[0].Split(" из ")[0].ToLowerInvariant()}:";
        Hint.Visibility = Seen(now.CanRemove);
        // The room of the links stays, or the pictures below would jump under the mouse.
        Links.MinHeight = 2 * (double)FindResource("F14");
        (Remove.Visibility, ReturnMine.Visibility, ReturnFormer.Visibility) = (Seen(now.CanRemove), Seen(now.CanReturnMine), Seen(now.CanReturnFormer));
        var items = now.Thumbs.ConvertAll(t => new ThumbItem(t, Images.Of(now.PictureOf(t))));
        for (var i = 0; i < Math.Max(items.Count, thumbs.Count); i++)
            if (i == thumbs.Count)
                thumbs.Add(items[i]);
            else if (i == items.Count)
                thumbs.RemoveAt(i--);
            else if (thumbs[i] != items[i])
                thumbs[i] = items[i];
        if (now.Look is null)
            Seek.Value = now.Now.At;
        Foot.Show(now);
        isDrawing = false;
        if (keep && !ReferenceEquals(now.Draft, kept ?? opened)) // CAM-12: only looked at — no draft
            Keep(now.Draft);
        GiveUp.Visibility = Seen(kept is not null);

        static Visibility Seen(bool seen) => seen ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Keep(CameraDraft draft)
    {
        kept = draft;
        if (!await SaveAsync(draft))
            window?.Say("Не сохранено: ошибка программы.");
    }

    /// <summary>One after another; what is already out of date is not written.</summary>
    private async Task<bool> SaveAsync(CameraDraft? draft)
    {
        var mine = ++saves;
        await desk.One.WaitAsync();
        try
        {
            return mine != saves || await Task.Run(() => desk.Save(start!.ChannelId, draft));
        }
        finally
        {
            desk.One.Release();
        }
    }

    private void OnPress(CameraButton button)
    {
        if (page is not { IsHeld: false } now)
            return;
        var words = now.Press(button);
        if (button is CameraButton.Fix or CameraButton.AddFrame)
        {
            Draw(keep: true);
            if (button == CameraButton.AddFrame)
                Foot.Hold();
            Frame.Focus();
        }
        else
            Opened();
        if (words is not null)
            window?.Say(words);
    }

    private void OnThumb(object sender, RoutedEventArgs e)
    {
        page!.Open(((CameraThumb)((FrameworkElement)sender).DataContext).At);
        Opened();
    }

    private async void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (isDrawing || page is not { } now)
            return;
        if (now.Look is null)
            Foot.Hold();
        now.LookAt(Math.Floor(Seek.Value));
        Draw(keep: false);
        if (isTaking)
            return; // it takes the newest place itself
        isTaking = true;
        while (now.IsWaiting && now == page)
        {
            var at = now.Look!.Value;
            now.Found(at, await desk.TakeAsync(now.Draft.Recording, at, stop.Token));
            Draw(keep: false);
        }

        isTaking = false;
    }

    private void OnReturnMine(object sender, RoutedEventArgs e) => Change(p => p.ReturnMine());

    private void OnReturnFormer(object sender, RoutedEventArgs e) => Change(p => p.ReturnFormer());

    private void OnRemove(object sender, RoutedEventArgs e) => Change(p => p.Remove());

    private void Change(Action<CameraPage> change)
    {
        change(page!);
        Draw(keep: true);
        Frame.Focus(); // the link may be gone
    }

    /// <summary>CAM-12, UI-9: without a question, but it can be taken back.</summary>
    private async void OnGiveUp(object sender, RoutedEventArgs e)
    {
        var former = kept;
        if (!await SaveAsync(null))
        {
            window?.Say("Не сохранено: ошибка программы.");
            return;
        }

        kept = null;
        _ = LoadAsync();
        window?.Say("Отметка отменена", async () =>
        {
            await SaveAsync(former);
            if (IsLoaded)
                await LoadAsync();
        });
    }
}
