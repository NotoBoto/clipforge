using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using ClipForge.Engine.Cameras;
using ClipForge.Engine.Channels;
using ClipForge.Engine.Screens;
using ClipForge.Engine.Screens.State;
using Place = ClipForge.Engine.Channels.Rect;

namespace ClipForge.App.Screens;

/// <param name="name">For the screen reader (UI-7).</param>
internal sealed class CardBorder(string name) : Border
{
    public override string ToString() => name;
}

internal sealed record ThumbItem(CameraThumb Thumb, ImageSource Image)
{
    public override string ToString() => Thumb.Name;
}

/// <summary>CAM-1…CAM-12: the camera and the banners are marked by hand on the frames of a recording.</summary>
internal partial class CameraScreen : UserControl, IScreen
{
    private readonly CameraDesk desk;
    private readonly string channel;
    private readonly bool onlyBanners;
    private readonly Dictionary<double, (Same<Place> Places, Picture? Picture)> blurred = []; // the last one of every scene
    private readonly ObservableCollection<ThumbItem> thumbs = [];
    private CancellationTokenSource stop = new();
    private MainWindow? window; // remembered: the last words are said when the screen is no longer in it
    private CameraStart? start;
    private CameraPage? page;
    private CameraDraft? kept; // as it is in the base; null: there is none
    private CameraDraft? opened;
    private int saves;
    private bool isSaving;
    private bool isDrawing, isTaking, isAsking, isBlurring, isChecking;

    /// <param name="channel">Our id.</param>
    public CameraScreen(CameraDesk desk, string channel, bool onlyBanners = false)
    {
        (this.desk, this.channel, this.onlyBanners) = (desk, channel, onlyBanners);
        InitializeComponent();
        Foot = new() { Press = OnPress, Save = OnSave, Leave = () => Leave() };
        Thumbs.ItemsSource = thumbs;
        (OffTitle.Text, OffText.Text) = (CameraPage.Off, CameraPage.OffText);
        Frame.Changed = isDone =>
        {
            if (isDone)
            {
                DropUndo();
                Draw(keep: true);
            }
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
        if (state.Profiles.FirstOrDefault(p => p.Channel.Id == channel) is { } it)
            Channel.Content = it.Channel.Name; // WATCH-7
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

    /// <summary>CAM-12: "Отменить" also works from another screen; the camera of this channel, opened meanwhile, would write over the marking it does not show.</summary>
    internal static Task ReloadAsync(MainWindow window, string channel) =>
        window.Place.Content is CameraScreen open && open.channel == channel ? open.LoadAsync() : Task.CompletedTask;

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
            start = await Task.Run(() => desk.Read(channel, onlyBanners));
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

        var draft = opened = start.Draft ?? start.New!;
        blurred.Clear();
        var pictures = new Dictionary<double, Picture>();
        foreach (var scene in draft.Scenes)
        {
            MessageText.Text = $"Готово: {pictures.Count} из {draft.Scenes.Count}";
            if (await desk.TakeAsync(recording, scene.At, cancel) is { } picture)
            {
                pictures[scene.At] = picture;
                // CHN-4: the banners are marked only where the kind of the scene is known.
                if (draft.OnlyBanners && scene.Answer is null && await desk.KindAsync(recording, scene.At, draft.Camera, cancel) is { } kind)
                    draft = draft with { Scenes = [.. draft.Scenes.Select(s => s.At == scene.At ? draft.Told(s, kind) : s)] };
            }

            if (cancel.IsCancellationRequested)
                return;
        }

        opened = start.Draft ?? draft; // the kinds alone are not a change
        if (draft.Scenes.All(s => !pictures.ContainsKey(s.At) || (draft.OnlyBanners && s.Answer is null))) // it may have been deleted meanwhile
        {
            var isGone = await Task.Run(() => desk.Read(channel)) is { Recording: null };
            if (!cancel.IsCancellationRequested)
                Tell(isGone ? CameraMessage.Gone : CameraMessage.Failed);
            return;
        }

        Seek.Maximum = Math.Floor(start.Length);
        page = new(draft, start.Length, pictures, desk.Clock);
        Message.Visibility = Visibility.Collapsed;
        Opened();
        _ = AskAsync();
    }

    /// <summary>CHN-4: the program looks at one frame after another; the person does not wait for it.</summary>
    private async Task AskAsync()
    {
        if (isAsking)
            return; // it takes the next one itself
        isAsking = true;
        while (!stop.IsCancellationRequested && page is { Asks: { } question } now)
        {
            var kind = await desk.KindAsync(now.Draft.Recording, question.At, question.Camera, stop.Token);
            if (isSaving)
                break; // it would write a draft after the marking; if the base refuses, the next press asks again
            if (stop.IsCancellationRequested || now != page)
                continue;
            var (was, buttons) = (now.Now, now.Buttons);
            now.Told(question, kind);
            if (was.At != now.Now.At)
                Opened();
            else if (!Frame.IsMouseCaptured) // otherwise it is drawn when the hand lets the frame go
            {
                Draw(keep: true);
                if (!buttons.Equals(now.Buttons))
                    Foot.Hold();
            }
        }

        isAsking = false;
    }

    /// <summary>CAM-9: the clips on the screen with their banners blurred; until then as they are.</summary>
    private async Task BlurAsync()
    {
        if (isBlurring)
            return;
        isBlurring = true;
        while (!stop.IsCancellationRequested && page is { } now && now.Examples.FirstOrDefault(c => c.Blurred.Count > 0 && !(blurred.TryGetValue(c.Scene.At, out var made) && made.Places.Equals(c.Blurred))) is { Scene: { } scene } next)
        {
            var picture = await desk.BlurAsync(now.Draft.Recording, now.PictureOf(scene.At), next.Blurred, stop.Token);
            if (stop.IsCancellationRequested || now != page)
                continue;
            blurred[scene.At] = (next.Blurred, picture);
            DrawClips(now);
        }

        isBlurring = false;
    }

    /// <summary>CAM-14: would the layout know the window by this frame; nobody waits for it.</summary>
    private async Task CheckAsync()
    {
        if (isChecking)
            return; // it takes the newest frame itself
        isChecking = true;
        while (!stop.IsCancellationRequested && page is { Checks: { } question } now)
        {
            var (pictures, cancel) = (question.At.Select(now.PictureOf).ToList(), stop.Token);
            var answer = await Task.Run(() => desk.SeenAsync(now.Draft.Recording, pictures, question.Place, cancel)); // tens of megabytes go to the disk
            if (stop.IsCancellationRequested || now != page)
                continue;
            now.Checked(question, answer);
            if (!Frame.IsMouseCaptured) // otherwise it is drawn when the hand lets the frame go
                Draw(keep: false);
        }

        isChecking = false;
    }

    private void DrawClips(CameraPage now)
    {
        var views = now.Stage == CameraStage.Sum ? [.. Cards.Items.Cast<FrameworkElement>().Select(c => (ClipView)c.Tag)] : new[] { Sample };
        NoBlur.Visibility = now.Examples.Any(c => c.Blurred.Count > 0 && blurred.TryGetValue(c.Scene.At, out var made) && made.Places.Equals(c.Blurred) && made.Picture is null) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var ((scene, places), view) in now.Examples.Zip(views))
            view.Show(now.ClipOf(scene), places.Count > 0 && blurred.TryGetValue(scene.At, out var made) && made.Places.Equals(places) && made.Picture is { } picture ? picture : now.PictureOf(scene.At));
    }

    private void Tell(CameraMessage message)
    {
        page = null;
        (MessageTitle.Text, MessageText.Text) = (message.Title, message.Text);
        (Message.Visibility, Work.Visibility, Sum.Visibility, NoBlur.Visibility) = (Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed);
        GiveUpGone.Visibility = kept is null ? Visibility.Collapsed : Visibility.Visible;
        Foot.Show(null);
    }

    /// <summary>Another scene: the bar waits, the focus is on the button that helps.</summary>
    private void Opened()
    {
        Draw(keep: true);
        Foot.Hold();
        if (Sum.IsVisible)
        {
            window!.Scroll.ScrollToTop();
            Heading.Focus(); // not on "Сохранить": it is looked at first
            return;
        }

        Question.BringIntoView(new(0, 0, 1, Frame.ActualHeight + 80)); // with the frame, as far as it fits
        if (!Foot.FocusMain())
            Question.Focus();
    }

    private void Draw(bool keep)
    {
        if (page is not { } now)
            return;
        isDrawing = true;
        Heading.Text = now.Heading;
        Under.Text = now.UnderHeading != "" ? now.UnderHeading : CameraPage.Under(start!.Date, desk.Clock.GetLocalNow());
        var isSum = now is { Stage: CameraStage.Sum, Look: null };
        (Work.Visibility, Sum.Visibility) = (Seen(!isSum), Seen(isSum));
        if (isSum)
            DrawSum(now);
        (Question.Text, Below.Text, Where.Text) = (now.Title, now.Below, now.Where);
        Frame.Show(now);
        DrawClips(now);
        _ = BlurAsync();
        var wasOff = Off.IsVisible;
        Off.Visibility = Seen(now.IsNowOff);
        if (Off.IsVisible && !wasOff)
            UIElementAutomationPeer.CreatePeerForElement(OffTitle).RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        Example.Visibility = Seen(now.Look is null && now.ClipOf(now.Now).Count > 0);
        BannerPlace.Visibility = Seen(now.CanAddBanner);
        if (now.Banners is var banners && !banners.Equals(Banners.ItemsSource))
            Banners.ItemsSource = banners;
        OffWords.Visibility = Seen(banners.Count > 0);
        ExampleWords.Text = $"Так выглядит в клипе {now.Title.Split('.')[0].Split(" из ")[0].ToLowerInvariant()}:";
        Hint.Visibility = Seen(now.HasFrame);
        // The room of the links stays, or the pictures below would jump under the mouse.
        Links.MinHeight = 2 * (double)FindResource("F14");
        (Remove.Visibility, ReturnMine.Visibility, ReturnFormer.Visibility) = (Seen(now.CanRemove), Seen(now.CanReturnMine), Seen(now.CanReturnFormer));
        var items = now.Thumbs.ConvertAll(t => new ThumbItem(t, Images.Of(now.PictureOf(t.At))));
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
        GiveUp.Visibility = GiveUpSum.Visibility = Seen(kept is not null);
        _ = CheckAsync(); // the last: it may draw at once

        static Visibility Seen(bool seen) => seen ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>CAM-11.</summary>
    private void DrawSum(CameraPage now)
    {
        KindPlace.Visibility = now.Kind is null ? Visibility.Collapsed : Visibility.Visible;
        (NoCamera.IsChecked, NoWindow.IsChecked) = (now.Kind == CameraKind.None, now.Kind == CameraKind.NoWindow);
        KindWords.Text = now.Kind == CameraKind.NoWindow
            ? "Лицо на весь кадр будет крупно, экран без лица — целиком, сверху и снизу размытый фон. Крупное лицо в чужом видео программа может принять за стримера."
            : "В клипах экран будет виден целиком, сверху и снизу размытый фон.";
        if (now.Notes is var notes && !notes.Equals(Notes.ItemsSource))
            Notes.ItemsSource = notes;
        Rare.Text = $"Показано {Scenes(now.Scenes.Count)}, редкую сцену они могли пропустить." + (now.Draft.OnlyBanners ? "" : " Окошко бывает в другом месте или другого размера? Добавьте эту сцену.");
        if (now.Cards is var cards && !cards.Equals(Cards.Tag))
        {
            Cards.Tag = cards;
            Cards.ItemsSource = cards.ConvertAll(Card);
        }

        static string Scenes(int n) => $"{n} " + (n % 10 == 1 && n != 11 ? "кадр" : n % 10 is >= 2 and <= 4 && n is < 11 or > 14 ? "кадра" : "кадров");
    }

    private Border Card(CameraCard card)
    {
        var clip = new ClipView { Width = 108, VerticalAlignment = VerticalAlignment.Top, Margin = new(0, 0, 12, 0) };
        System.Windows.Automation.AutomationProperties.SetName(clip, $"Пример клипа: {card.Name}");
        var change = new Button { Content = "Изменить", HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetHelpText(change, card.Name);
        change.SetResourceReference(StyleProperty, "Link");
        change.Click += (_, _) => Open(card.At);
        var below = new TextBlock { Text = card.Banners, Margin = new(0, 4, 0, 4) };
        below.SetResourceReference(StyleProperty, "Quiet");
        var words = new StackPanel { Children = { new TextBlock { Text = card.Name, FontWeight = FontWeights.SemiBold }, new TextBlock { Text = card.Answer, Margin = new(0, 4, 0, 0) }, below, change } };
        DockPanel.SetDock(clip, Dock.Left);
        var border = new CardBorder(card.Name) { Tag = clip, BorderThickness = new(1), CornerRadius = new(8), Padding = new(10), Margin = new(0, 0, 12, 12), Child = new DockPanel { Children = { clip, words } } };
        border.SetResourceReference(WidthProperty, "CardWidth");
        border.SetResourceReference(BackgroundProperty, "Surface");
        border.SetResourceReference(BorderBrushProperty, "Line");
        return border;
    }

    /// <summary>Before the change is drawn and kept. Not for what the program finds itself.</summary>
    private void DropUndo()
    {
        if (page is { } now && !ReferenceEquals(now.Draft, kept ?? opened))
            window?.DropUndo((typeof(CameraScreen), channel));
    }

    private async void Keep(CameraDraft draft)
    {
        kept = draft;
        if (!await SaveAsync(draft))
            window?.Say("Не сохранено: ошибка программы.");
    }

    /// <summary>One after another; what is already out of date is not written.</summary>
    /// <param name="isFinal">"Сохранить": the draft becomes the marking.</param>
    private async Task<bool> SaveAsync(CameraDraft? draft, bool isFinal = false)
    {
        var mine = ++saves;
        await desk.One.WaitAsync();
        try
        {
            return (mine != saves && !isFinal) || await Task.Run(() => isFinal ? desk.Finish(start!.ChannelId, draft!) : desk.Save(start!.ChannelId, draft));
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
        DropUndo();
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
        _ = AskAsync();
        _ = TakeAsync();
    }

    private async void OnSave()
    {
        if (isSaving || page is not { IsHeld: false } now)
            return;
        if (!now.Save())
        {
            Opened();
            return;
        }

        isSaving = true;
        Foot.IsEnabled = Sum.IsEnabled = false;
        if (!await SaveAsync(now.Draft, isFinal: true))
        {
            isSaving = false;
            Foot.IsEnabled = Sum.IsEnabled = true;
            window?.Say("Не сохранено: ошибка программы. Прежняя отметка не изменилась."
                + (now.Draft.OnlyBanners ? " Если камеру с тех пор меняли, отмените изменения и отметьте баннеры заново." : ""));
            return;
        }

        kept = null; // there is no draft any more
        if (IsLoaded)
            Leave();
        window?.Say("Отметка сохранена. Записи, которые её ждали, обрабатываются дальше.");
    }

    private void OnChannel(object sender, RoutedEventArgs e) => Leave();

    private void OnThumb(object sender, RoutedEventArgs e) => Open(((CameraThumb)((FrameworkElement)sender).DataContext).At);

    private void Open(double at)
    {
        page!.Open(at);
        Opened();
    }

    private void OnFind(object sender, RoutedEventArgs e) => OnPress(CameraButton.Find);

    private void OnKind(object sender, RoutedEventArgs e)
    {
        page!.SetKind(sender == NoCamera ? CameraKind.None : CameraKind.NoWindow);
        DropUndo();
        Draw(keep: true);
    }

    private void OnRemoveWindow(object sender, RoutedEventArgs e)
    {
        page!.RemoveWindow(((CameraNote)((FrameworkElement)sender).DataContext).Window!.Value);
        DropUndo();
        Draw(keep: true);
        Heading.Focus();
    }

    private void OnSwitch(object sender, RoutedEventArgs e) => Change(p => p.Switch(((BannerRow)((FrameworkElement)sender).DataContext).Index));

    private void OnRemoveBanner(object sender, RoutedEventArgs e) => Change(p => p.RemoveBanner(((BannerRow)((FrameworkElement)sender).DataContext).Index));

    private void OnAddBanner(object sender, RoutedEventArgs e) => Change(p => p.AddBanner());

    private void OnSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (isDrawing || page is not { } now)
            return;
        if (now.Look is null)
            Foot.Hold();
        now.LookAt(Math.Floor(Seek.Value));
        Draw(keep: false);
        _ = TakeAsync();
    }

    private async Task TakeAsync()
    {
        if (isTaking || page is not { } now)
            return; // it takes the newest place itself
        isTaking = true;
        while (now is { IsWaiting: true, Picture: null, Look: { } at } && now == page)
        {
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
        DropUndo();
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
            await ReloadAsync(window, channel);
        }, (typeof(CameraScreen), channel));
    }
}
