using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static CalloutsHelper.Native;

namespace CalloutsHelper;

// The icon by the clock, its menu, and the short messages. All of it runs on the program's main thread; other threads hand
// work to it through Post.
public static class Ui
{
    const uint TrayMsg = WM_APP + 1, RunMsg = WM_APP + 2;
    static IntPtr hwnd, icon; static uint taskbarCreated;
    static readonly WndProc proc = Proc;                               // (kept alive: Windows calls it)
    static readonly ConcurrentQueue<Action> queue = new();

    public static void Post(Action a) { queue.Enqueue(a); if (hwnd != IntPtr.Zero) PostMessageW(hwnd, RunMsg, IntPtr.Zero, IntPtr.Zero); }

    // Questions and messages (0.11.0): in the helper's panel, in its own style, when it is running and the panel works; otherwise
    // (no WebView2, the uninstaller, start-up errors) Windows' own message box. A question waits for its answer, so it is asked from a
    // background thread: the main thread draws the panel.
    public static bool Running; public static int MainThread;
    public static bool Ask(string text, string yes = "Yes", string no = "No")
    {
        if (Running && !Panel.Failed && Environment.CurrentManagedThreadId != MainThread) return Panel.Confirm(text, yes, no).GetAwaiter().GetResult();
        return Box(text);
    }
    public static bool Box(string text) => MessageBoxW(IntPtr.Zero, text, App.Name, MB_YESNO | MB_ICONQUESTION | MB_TOPMOST | MB_SETFOREGROUND) == IDYES;
    public static void Tell(string text, bool warn = false)
    {
        if (Running && !Panel.Failed) { Panel.Notice(text, warn); return; }
        MessageBoxW(IntPtr.Zero, text, App.Name, MB_OK | (warn ? MB_ICONWARNING : MB_ICONINFORMATION) | MB_TOPMOST | MB_SETFOREGROUND);
    }

    // a small note by the clock, only when the player has to do something (the rest only goes in the log: callouts.io shows it)
    static string? clickOpens;                                         // (a note whose click opens a page: the crash watcher's)
    public static void SayOpen(string text, string url) { Log.Write("note: " + text); Post(() => { clickOpens = url; Show(text, true); }); }
    public static void Say(string text, bool warn = false)
    {
        if (!warn) { Log.Write("note: " + text); return; }
        Post(() => Show(text, warn));
    }
    static void Show(string text, bool warn)
    {
        var d = Data(NIF_INFO); d.szInfo = text.Length > 255 ? text[..255] : text; d.szInfoTitle = App.Name; d.dwInfoFlags = warn ? NIIF_WARNING : NIIF_INFO;
        Shell_NotifyIconW(NIM_MODIFY, ref d);
    }

    static NOTIFYICONDATA Data(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = hwnd, uID = 1, uFlags = flags, uCallbackMessage = TrayMsg, hIcon = shown != IntPtr.Zero ? shown : icon,
        szTip = tip, szInfo = "", szInfoTitle = "",
    };

    // the hover text: whether a callouts.io page is connected and whether each game's files were found (the owner, 20 Dec 2026: so people
    // see it is on and running). Read again every few seconds; the icon is told only when it changes.
    static string tip = $"{App.Name} {App.Version}";
    public static string Tip()
    {
        var lines = new List<string> { $"{App.Name} {App.Version}" };
        var ago = DateTime.UtcNow - Server.LastSeen;
        lines.Add(ago < TimeSpan.FromMinutes(2) ? "Connected to callouts.io" : Settings.TokenCount > 0 ? "Connected to callouts.io (no page open)" : "Not connected: open callouts.io");
        foreach (var g in Games.All) lines.Add(!g.Found() ? $"{g.Name} not found" : Store.IsRunning(g) ? $"{g.Name} found, running" : $"{g.Name} found");
        var t = string.Join("\n", lines); return t.Length > 127 ? t[..127] : t;
    }
    // the icon with an amber dot while something needs attention (0.11.0): the problems the panel shows, and a crash since it was last opened
    static IntPtr alert, shown;
    static void Refresh()
    {
        var n = 0; try { n = Panel.Problems(); } catch (Exception e) { Log.Write("problems: " + e.Message); }
        var want = n > 0 && alert != IntPtr.Zero ? alert : icon;
        var t = Tip(); if (n > 0) t = (t + (n == 1 ? "\n1 thing needs attention: click" : $"\n{n} things need attention: click")) is var u && u.Length > 127 ? u[..127] : u;
        if (t == tip && want == shown) return; tip = t; shown = want;
        var d = Data(NIF_TIP | NIF_SHOWTIP | NIF_ICON); Shell_NotifyIconW(NIM_MODIFY, ref d);
    }
    static IntPtr LoadAlert()
    {
        try
        {
            var f = Path.Combine(App.DataDir, "alert.ico");
            using (var st = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("CalloutsHelper.helper-alert.ico")) { if (st == null) return IntPtr.Zero; using var o = File.Create(f); st.CopyTo(o); }
            int sz = GetSystemMetrics(49 /* SM_CXSMICON */); return LoadImageW(IntPtr.Zero, f, 1 /* IMAGE_ICON */, sz, sz, 0x10 /* LR_LOADFROMFILE */);
        }
        catch (Exception e) { Log.Write("alert icon: " + e.Message); return IntPtr.Zero; }
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadImageW(IntPtr inst, string name, uint type, int cx, int cy, uint load);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);

    static void AddIcon()
    {
        tip = Tip();
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP); Shell_NotifyIconW(NIM_ADD, ref d);
        d.uVersion = 4; Shell_NotifyIconW(NIM_SETVERSION, ref d);
    }

    public static void Run()
    {
        var small = new IntPtr[1]; ExtractIconExW(App.Exe, 0, null, small, 1); icon = small[0]; alert = LoadAlert(); shown = icon;
        MainThread = Environment.CurrentManagedThreadId; Panel.Sync(); Running = true;
        var wc = new WNDCLASSEX { cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc), hInstance = GetModuleHandleW(null), lpszClassName = "CalloutsHelperTray" };
        RegisterClassExW(ref wc);
        hwnd = CreateWindowExW(0, "CalloutsHelperTray", App.Name, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        AddIcon(); SetTimer(hwnd, (UIntPtr)1, 5000, IntPtr.Zero);
        if (!queue.IsEmpty) PostMessageW(hwnd, RunMsg, IntPtr.Zero, IntPtr.Zero);
        while (GetMessageW(out var m, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref m); DispatchMessageW(ref m); }
        var del = Data(0); Shell_NotifyIconW(NIM_DELETE, ref del);
    }
    public static void Quit() => Post(() => PostQuitMessage(0));

    static IntPtr Proc(IntPtr h, uint msg, IntPtr wp, IntPtr lp)
    {
        if (msg == RunMsg) { while (queue.TryDequeue(out var a)) try { a(); } catch (Exception e) { Log.Write("ui: " + e.Message); } return IntPtr.Zero; }
        if (msg == TrayMsg)
        {
            var ev = (uint)(lp.ToInt64() & 0xFFFF);
            if (ev == WM_RBUTTONUP) Menu();
            if (ev == WM_LBUTTONUP) Panel.Toggle();      // (0.10.0: a click on the icon opens the helper's own panel; right click, the menu)
            if (ev == 0x405 /* NIN_BALLOONUSERCLICK */ && clickOpens is { } u) { clickOpens = null; if (u.StartsWith("fix:") && Games.Get(u[4..]) is { } fg) Advice.Open(fg); else Panel.Show(); }
            return IntPtr.Zero;
        }
        if (msg == WM_TIMER) { try { Refresh(); } catch (Exception e) { Log.Write("tip: " + e.Message); } return IntPtr.Zero; }
        if (msg == taskbarCreated && taskbarCreated != 0) { AddIcon(); return IntPtr.Zero; }   // (Explorer restarted)
        return DefWindowProcW(h, msg, wp, lp);
    }

    static void Menu()
    {
        var m = CreatePopupMenu();
        void Item(uint id, string text, bool on = true, bool check = false) => AppendMenuW(m, MF_STRING | (on ? 0 : MF_GRAYED) | (check ? MF_CHECKED : 0), (UIntPtr)id, text);
        Item(0, $"{App.Name} {App.Version}", false);
        for (var i = 0; i < Games.All.Length; i++)
        {
            var g = Games.All[i]; var on = Store.IsRunning(g); var waits = g.Files.Any(f => Store.PendingOf(g, f) != null);
            Item(0, $"{g.Name}: {(on ? "running" : "closed")}{(waits ? ", a change waits for it to close" : "")}", false);
            if (!on) Item((uint)(100 + i), $"Start {g.Name}", Play.StateOf(g).Length == 0);
            else if (waits) Item((uint)(200 + i), $"Restart {g.Name} to put the change in", Play.StateOf(g).Length == 0);
        }
        AppendMenuW(m, MF_SEPARATOR, UIntPtr.Zero, null);
        Item(1, "Open my loadouts on callouts.io");
        Item(10, "Open Callouts Helper");
        Item(2, "Undo the last change from callouts.io…", LastSiteChange() != null);
        Item(7, "Open the kept copies of the game's files");
        AppendMenuW(m, MF_SEPARATOR, UIntPtr.Zero, null);
        Item(3, "Start with Windows", true, Settings.StartWithWindows);
        Item(11, "Send problem reports to callouts.io", true, Settings.SendReports);
        Item(4, "Install updates by themselves", App.UpdateRepo.Length > 0, Settings.AutoUpdate && App.UpdateRepo.Length > 0);
        Item(5, "Check for updates now", App.UpdateRepo.Length > 0 && App.IsInstalledCopy);
        Item(6, $"Disconnect the browsers ({Settings.TokenCount})", Settings.TokenCount > 0);
        AppendMenuW(m, MF_SEPARATOR, UIntPtr.Zero, null);
        Item(8, "Uninstall…", App.IsInstalledCopy);
        Item(9, "Quit");
        GetCursorPos(out var p); SetForegroundWindow(hwnd);
        var id = TrackPopupMenuEx(m, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, p.X, p.Y, hwnd, IntPtr.Zero);
        PostMessageW(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero); DestroyMenu(m);
        switch (id)
        {
            case 1: Open(App.Site + "/bodycam/loadouts/?view=mine"); break;
            case 2: _ = Task.Run(UndoLast); break;
            case 3: Settings.StartWithWindows = !Settings.StartWithWindows; Install.SetStartWithWindows(Settings.StartWithWindows); break;
            case 4: Settings.AutoUpdate = !Settings.AutoUpdate; break;
            case 5: _ = Task.Run(() => Updater.Check(true)); break;
            case 6: _ = Task.Run(() => { if (Ask("Disconnect every browser? callouts.io connects again the next time you use Callouts Helper there.", "Disconnect", "Cancel")) Settings.ForgetTokens(); }); break;
            case 7: var d = Path.Combine(App.DataDir, "history"); Directory.CreateDirectory(d); Open(d); break;
            case 8: _ = Task.Run(Install.UninstallAsk); break;
            case 9: Quit(); break;
            case 10: Panel.Show(); break;
            case 11: Settings.SendReports = !Settings.SendReports; break;
            case >= 100 and < 200 when id - 100 < Games.All.Length: Play.Launch(Games.All[id - 100]); break;
            case >= 200 and < 300 when id - 200 < Games.All.Length:
                var rg = Games.All[id - 200];
                _ = Task.Run(() => { if (Ask($"Restart {rg.Name} now? It closes the way its X button closes it, the change goes in, and Steam starts it again. If you are in a match, you leave it.", "Restart", "Cancel")) Play.Restart(rg); });
                break;
        }
    }

    public static void Open(string what) { try { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true })?.Dispose(); } catch (Exception e) { Log.Write("open: " + e.Message); } }
    // The helper's window (0.7.0; owner, 21 December 2026: "can we make the UI on the helper nicer?"): callouts.io's My game in an app
    // window of the player's own browser (Chrome, Edge or Brave open a page "as an app": its own window, no address bar or tabs). The
    // player's own browser, so the page has their sign-in and its connection to the helper. Any other browser: a normal tab.
    public static void OpenApp(string url)
    {
        try
        {
            var prog = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice", "ProgId", null) as string ?? "";
            string? exe(string name) => Microsoft.Win32.Registry.GetValue($@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{name}", "", null) as string
                                      ?? Microsoft.Win32.Registry.GetValue($@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{name}", "", null) as string;
            var path = prog.StartsWith("ChromeHTML", StringComparison.OrdinalIgnoreCase) ? exe("chrome.exe") : prog.StartsWith("MSEdge", StringComparison.OrdinalIgnoreCase) ? exe("msedge.exe")
                     : prog.StartsWith("BraveHTML", StringComparison.OrdinalIgnoreCase) ? exe("brave.exe") : null;
            if (path != null && File.Exists(path) && Regex.IsMatch(url, "^https://callouts\\.io/"))
            { Process.Start(new ProcessStartInfo(path, $"--app=\"{url}\"") { UseShellExecute = false })?.Dispose(); return; }
        }
        catch (Exception e) { Log.Write("app window: " + e.Message); }
        Open(url);
    }

    // the newest version written for the site, and the one before it (what undo puts back)
    static (GameDef g, FileDef f, Store.Version last, Store.Version before)? LastSiteChange()
    {
        (GameDef, FileDef, Store.Version, Store.Version)? best = null;
        foreach (var g in Games.All)
            foreach (var f in g.Files)
            {
                var h = Store.History(g, f);
                for (var i = h.Count - 1; i >= 1; i--)
                    if (h[i].Who is "callouts.io")
                    {
                        if (i == h.Count - 1 && (best == null || string.CompareOrdinal(h[i].Id, best.Value.Item3.Id) > 0)) best = (g, f, h[i], h[i - 1]);
                        break;
                    }
            }
        return best;
    }
    static void UndoLast()
    {
        var c = LastSiteChange(); if (c == null) { Tell("There is no change from callouts.io to undo."); return; }
        var (g, f, last, before) = c.Value;
        if (!Ask($"Put {f.Name} back as it was before callouts.io changed it ({last.At.ToLocalTime():d MMM, HH:mm})?", "Put it back", "Cancel")) return;
        var (r, msg) = Store.Restore(g, f, before.Id);
        if (r == Store.Put.Written) Tell($"{f.Name} is back as it was.");
        else if (r == Store.Put.Waiting) Tell(msg);
        else Tell(msg, true);
    }
}
