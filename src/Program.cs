namespace CalloutsHelper;

// Starting up. Ways in:
//   (nothing)           from the Downloads folder: installs, with no windows; installed: starts by the clock (already running: opens callouts.io)
//   --background        started with Windows (no messages unless something needs the player)
//   --installed         right after installing
//   --apply-update      an update, just downloaded: puts itself in place of the installed one (Install.FromUpdate)
//   --after-update      right after an update installed itself
//   --uninstall         from Windows' Apps list
//   callouts://...      a link on callouts.io (starts it if it is not running; nothing else)
// One copy runs at a time.
public static class Program
{
    static Mutex? one;
    static EventWaitHandle? quitSignal;
    const string MutexName = @"Local\CalloutsHelper.One", QuitName = @"Local\CalloutsHelper.Quit", ShowName = @"Local\CalloutsHelper.Show";

    [STAThread]
    public static int Main(string[] args)
    {
        var a = args.FirstOrDefault() ?? "";
        try
        {
            if (a == "--uninstall") { if (File.Exists(App.InstalledExe)) Install.UninstallAsk(); return 0; }
            // (for the release script: is a signed release in this folder one that this helper would install? 0: yes)
            if (a == "--verify-release" && args.Length > 1) return Updater.VerifyFolder(args[1]) ? 0 : 2;
            if (a == "--swap-test" && args.Length > 2) { Updater.Swap(args[1], File.ReadAllBytes(args[2])); Console.WriteLine("swapped"); return 0; }      // (an update's file step, in a folder of its own, for tests)
            if (a == "--print-lang") { Console.WriteLine($"{Panel.Lang} / {System.Globalization.CultureInfo.CurrentUICulture.Name}"); return 0; }      // (the language the panel is in, for tests)
            if (a == "--print-tip") { Console.WriteLine(Ui.Tip()); return 0; }      // (the tray icon's hover text, for tests)
            if (a == "--link-test" && args.Length > 1) { Console.WriteLine(Link.Meter.Test(args[1])); return 0; }      // (what a run of ping answers is read as, for tests)
            if (a == "--summarize-capture" && args.Length > 1) { Console.WriteLine(Net.Summarize(args[1], DateTime.UtcNow).ToJsonString()); return 0; }      // (a recording's summary, for tests)

            if (a == "--apply-update" && !App.IsInstalledCopy) { Install.FromUpdate(); return 0; }
            if (!App.IsInstalledCopy && Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PORTABLE") != "1")
            {
                Install.FromDownload(); return 0;
            }

            one = new Mutex(true, MutexName, out var first);
            if (!first && a is "--after-update" or "--installed")
            {
                // (the copy this one replaces is still closing: wait for it)
                try { first = one.WaitOne(TimeSpan.FromSeconds(15)); } catch (AbandonedMutexException) { first = true; }
            }
            // (it did not close in time: a leftover copy, ended here so that the new one does run)
            if (!first && a is "--after-update" or "--installed" && Install.EndLeftovers()) try { first = one.WaitOne(TimeSpan.FromSeconds(10)); } catch (AbandonedMutexException) { first = true; }
            if (!first)
            {
                // (from the Start menu while it runs: the running copy opens its panel; an older copy without that, the site as before)
                if (a.Length == 0) { if (EventWaitHandle.TryOpenExisting(ShowName, out var sh)) { sh.Set(); sh.Dispose(); } else Ui.Open(App.Site + "/bodycam/loadouts/?view=mine"); }
                return 0;
            }
            quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, QuitName);
            new Thread(() => { quitSignal.WaitOne(); Ui.Quit(); }) { IsBackground = true }.Start();
            var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowName);
            new Thread(() => { while (true) { showSignal.WaitOne(); Ui.Post(Panel.Show); } }) { IsBackground = true }.Start();
            // the welcome after installing (the panel opens by itself once, with what it is and where it lives); someone who had it
            // before 0.11.0 is not welcomed again, and sees what changed instead
            if (a == "--installed") { Settings.SetStr("seenVersion", App.Version); if (Settings.Str("welcomed") == "1") Settings.SetStr("welcomed", ""); _ = Task.Delay(2500).ContinueWith(_ => Ui.Post(Panel.Show)); }
            else { if (Settings.Str("welcomed") == "") Settings.SetStr("welcomed", "1"); if (Settings.Str("seenVersion") == "") Settings.SetStr("seenVersion", "before 0.11.0"); }
            if (a == "--after-update") Ui.SayOpen($"Callouts Helper is updated to {App.Version}. Click to see what changed.", "");

            Log.Write($"start {App.Version} {a}");
            Store.Notice += (m, warn) => Ui.Say(m, warn);
            Store.Start();
            if (!Server.Start()) { Ui.Tell("Callouts Helper could not start: another program is using its ports (47615 to 47617).", true); return 1; }
            Updater.Start();
            Auto.Start();
            if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_SHOT") is { Length: > 0 }) _ = Task.Delay(3000).ContinueWith(_ => Ui.Post(Panel.Show));
            if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_ASK") is { Length: > 0 } tq) _ = Task.Run(async () => { await Task.Delay(5000); Log.Write("test question answered: " + Ui.Ask(tq, "Put it back", "Cancel")); });      // (test: a question in the panel)      // (test: the panel opens by itself)      // (0.6.1: the daily check, notes after a session, reports)
            Ui.Run();
            return 0;
        }
        catch (Exception e) { Log.Write("fatal: " + e); try { Ui.Tell("Callouts Helper stopped: " + e.Message, true); } catch { } return 1; }
        finally { try { one?.ReleaseMutex(); } catch { } }
    }

    // ask a running copy to close, and wait for it (installing over it, uninstalling)
    public static void StopOther()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(QuitName, out var ev)) return;
            using (ev) ev.Set();
            for (var i = 0; i < 40; i++)
            {
                if (!Mutex.TryOpenExisting(MutexName, out var m)) return;
                m.Dispose(); Thread.Sleep(250);
            }
        }
        catch { }
    }

    public static void ReleaseAndQuit()
    {
        try { one?.ReleaseMutex(); } catch { }      // (only the thread that took it may let go of it; ending does it otherwise)
        Ui.Quit();
    }
}
