using System.ComponentModel;
using System.Windows;
using ClipForge.Engine.Data;
using ClipForge.Engine.Logs;
using ClipForge.Engine.Pipeline;
using ClipForge.Engine.Processes;
using ClipForge.Engine.Screens;

namespace ClipForge.App;

public partial class App : Application
{
    // A helper that does not close must not hold the exit: Windows closes it with the process (RUN-2).
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(10);

    private Session? session;
    private MainWindow? window;
    private Tray? tray;

    /// <summary>CMD-7: where the program lies; tests give another folder.</summary>
    internal string Program { get; init; } = AppContext.BaseDirectory;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var variable = Environment.GetEnvironmentVariable("CLIPFORGE_DATA");
        var data = variable;
        try
        {
            KillOnCloseJob.Enter(); // RUN-2
            data = DataPointer.Find(variable, Program);
            session = Session.Open(data, new Surroundings { Secrets = Environment.GetEnvironmentVariable("CLIPFORGE_SECRETS") });
        }
        catch (Exception error)
        {
            // UI-11, UI-5: the message instead of the window.
            new MessageWindow(Words(error, data)).ShowDialog();
            Shutdown(1);
            return;
        }

        if (session is null) // UI-5: the window that was already open is in front of the user
        {
            Shutdown();
            return;
        }

        var autostart = Autostart.OfWindows();
        if (string.IsNullOrWhiteSpace(variable)) // the installed program, not one in development
            autostart.Follow();

        window = new MainWindow(new Attention(session.Read, session.Change, Sound.Play, TimeProvider.System).Look)
        {
            CheckKey = session.Twitch.LookAsync,
            Change = session.Change,
            AddChannel = session.AddChannelAsync,
            Do = session.Actions.DoAsync,
            DeleteVideo = session.Actions.DeleteVideoAsync,
            AskDeleteChannel = session.Actions.AskDeleteChannelAsync,
            DeleteChannel = session.Actions.DeleteChannelAsync,
            Data = session.Folder.Root,
            Hand = session.Hand,
            Cameras = session.Cameras,
            Publishing = session.Publishing,
            Autostart = autostart,
            Seen = state => tray?.Show(state),
            PlaySound = Sound.Play,
        };
        tray = new Tray(open: window.Open, overview: window.OpenOverview, exit: ExitAsync, isPaused: () => session.Paused, press: action => window.Press(action));
        if (!e.Args.Contains(Autostart.Quiet)) // SET-3; a refusal above is shown all the same
            window.Open();
        window.OpenFor(session);
    }

    /// <summary>UI-10: no inner words; what they were is in the technical log, and it is named only if it could be written.</summary>
    internal static string Words(Exception error, string? data)
    {
        if (error is RefusedException)
            return error.Message;
        var written = false;
        if (DataFolder.Given(data) is { } folder)
        {
            using var log = TechLog.Daily(folder.Logs);
            written = log.Write("the start", error);
        }

        return error is Win32Exception ? "Windows не дала связать помощников с программой; работа не начата"
            : "ClipForge не открылся: ошибка программы. Проверьте папку данных: возможно, она закрыта для записи или на диске нет места."
                + (written ? " Подробности — в техническом журнале, папка logs." : "");
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (window is null)
            return;
        // Windows gives 5 seconds. What is not in time goes on after the next start as after a crash (STEP-5).
        window.MayClose = true;
        Task.Run(async () => await session!.DisposeAsync()).Wait(TimeSpan.FromSeconds(4));
    }

    private async void ExitAsync()
    {
        window!.MayClose = true;
        window.Close();
        tray!.Dispose();
        try
        {
            await session!.DisposeAsync().AsTask().WaitAsync(ExitLimit);
        }
        catch (TimeoutException)
        {
        }

        Shutdown();
    }
}
