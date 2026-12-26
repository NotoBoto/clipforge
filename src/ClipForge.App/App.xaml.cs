using System.Windows;
using ClipForge.Engine.Processes;

namespace ClipForge.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        KillOnCloseJob.Enter(); // RUN-2: refused by Windows — the application does not start
        base.OnStartup(e);
    }
}
