using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
static class P
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("msctf.dll")] static extern int TF_GetThreadMgr(out ITfThreadMgr? m);
    [ComImport, Guid("aa80e801-2021-11d2-93e0-0060b067b86e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITfThreadMgr { void Activate(out int id); void Deactivate(); }
    static int fg, threads, notDeactivated;
    // <where: thread|main|exit> <close|leave> <fix|asis> <count> <parallel>
    [STAThread]
    static int Main(string[] a)
    {
        if (a[0] != "thread") { One(a); Console.WriteLine($"main over, foreground {fg}"); return 0; }
        var left = int.Parse(a[3]);
        var workers = Enumerable.Range(0, int.Parse(a[4])).Select(_ => new Thread(() =>
        {
            while (Interlocked.Decrement(ref left) >= 0)
            {
                var t = new Thread(() => One(a)); t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join(); Interlocked.Increment(ref threads);
            }
        })).ToList();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine($"threads {threads}, foreground {fg}, deactivated by us {notDeactivated}");
        workers.ForEach(w => w.Start()); workers.ForEach(w => w.Join());
        return 0;
    }
    const BindingFlags F = BindingFlags.NonPublic | BindingFlags.Instance;
    static void Report(string when, object? tls)
    {
        var h = tls!.GetType().GetProperty("TextServicesHost", F)!.GetValue(tls);
        object? G(string n) => h?.GetType().GetField(n, F)!.GetValue(h);
        int hr = TF_GetThreadMgr(out var m);
        Console.WriteLine($"  {when}: stores {G("_registeredtextstorecount")}, manager {G("_threadManager") != null}, shut {G("_isDispatcherShutdownFinished")}, native hr {hr:x} {m != null}");
    }
    static void One(string[] a)
    {
        var d = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(d));
        object? tls = null;
        d.InvokeAsync(async () =>
        {
            tls = await Show(a);
            if (a[1] == "gc2") { var other = new Window { Width = 200, Height = 100 }; other.Show(); other.Activate(); }
            if (a[1][..2] == "gc") { for (int k = 0; k < 3; k++) { await Task.Delay(50); } GC.Collect(); GC.WaitForPendingFinalizers(); }
            if (a[0] == "exit") Environment.Exit(0);
            d.InvokeShutdown();
        });
        Dispatcher.Run();
        Report("after Run", tls);
        if (a[2] is "drop" or "dropfix") // as when the collector takes the wrapper of the manager
        {
            var host = tls!.GetType().GetProperty("TextServicesHost", F)!.GetValue(tls);
            if (host?.GetType().GetField("_threadManager", F)!.GetValue(host) is { } manager) Console.WriteLine($"  refs {Marshal.FinalReleaseComObject(manager)}");
        }

        if (a[2] is "fix" or "dropfix" && TF_GetThreadMgr(out var m) == 0 && m is not null) { try { m.Deactivate(); Interlocked.Increment(ref notDeactivated); } catch (COMException e) { Console.WriteLine(e.HResult.ToString("x")); } Report("after fix", tls); }
    }
    static async Task<object> Show(string[] a)
    {
        var box = new TextBox(); var w = new Window { Content = box, Width = 200, Height = 100 };
        object tls;
        w.Show(); w.Activate(); box.Focus();
        await Task.Delay(100 + Random.Shared.Next(300));
        if (GetForegroundWindow() == new WindowInteropHelper(w).Handle) { Interlocked.Increment(ref fg); }
        Console.WriteLine($"{Environment.CurrentManagedThreadId} foreground total {fg}");
        tls = typeof(TextBox).Assembly.GetType("System.Windows.Documents.TextEditor")!.GetProperty("_ThreadLocalStore", F | BindingFlags.Static)!.GetValue(null)!;
        Report("open", tls);
        if (a[1] != "leave") w.Close();
        return tls;
    }
}
