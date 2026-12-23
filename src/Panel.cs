using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using static CalloutsHelper.Native;

namespace CalloutsHelper;

// The helper's own panel (0.10.0; owner, 21 December 2026: "why cant we do something like this where it has its own custom UI, i dont
// like it opening a new window because it opens the default browser which in my case is signed into the wrong account"). A dark panel
// above the clock, like other tray programs': drawn by WebView2 (the page engine that comes with Windows 10 and 11) inside the helper
// itself, from Panel.html in the program. It has no account and loads nothing from the internet: everything in it comes from the helper
// (this bridge). It hides when it loses the focus, as tray panels do.
public static class Panel
{
    static IntPtr wnd; static CoreWebView2Controller? ctl; static CoreWebView2? wv; static bool starting;
    static readonly WndProc proc = Proc;
    const uint WM_ACTIVATE = 0x0006, WM_SIZE = 0x0005, WM_DPICHANGED = 0x02E0;

    // the main thread's own SynchronizationContext, so WebView2's awaits come back to the thread that owns it (the helper has a plain message loop)
    sealed class UiSync : SynchronizationContext { public override void Post(SendOrPostCallback d, object? s) => Ui.Post(() => { SetSynchronizationContext(this); d(s); }); public override void Send(SendOrPostCallback d, object? s) => d(s); }

    // (a click on the icon while the panel is open first takes the focus from it, which hides it: that click must not open it again)
    static long hidAt;
    public static void Toggle() { if (wnd != IntPtr.Zero && IsWindowVisible(wnd)) Hide(); else if (Environment.TickCount64 - hidAt > 400) Show(); }
    public static void Hide() { if (wnd != IntPtr.Zero) ShowWindow(wnd, 0); Advice.Hidden(); }
    public static bool Visible => wnd != IntPtr.Zero && IsWindowVisible(wnd);
    // for the page of recommendations beside this one (Advice.cs): the same window and the same page engine. Main thread only.
    static Task<CoreWebView2Environment>? env;
    public static Task<CoreWebView2Environment> Env() { Sync(); return env is { IsFaulted: false } ? env : env = CoreWebView2Environment.CreateAsync(null, Path.Combine(App.DataDir, "panel")); }
    public static IntPtr Window() { if (wnd == IntPtr.Zero) Create(); return wnd; }
    public static void Refit() => Fit();
    // (set once as the message loop starts, Ui.Run: every await on the main thread then comes back to it)
    public static void Sync() { if (SynchronizationContext.Current is not UiSync) SynchronizationContext.SetSynchronizationContext(new UiSync()); }

    // ---- messages and questions in the panel (0.11.0: Ui.Tell and Ui.Ask come here instead of Windows' message boxes)
    public static bool Failed;                                         // (no WebView2 on this PC: Windows' boxes, as before)
    static readonly object Gate = new(); static long nextId;
    static readonly List<JsonObject> notices = new();
    static readonly Dictionary<long, (string text, string yes, string no, TaskCompletionSource<bool> tcs)> asks = new();
    public static void Notice(string text, bool bad)
    {
        lock (Gate) { notices.Add(new JsonObject { ["id"] = ++nextId, ["text"] = text, ["bad"] = bad }); while (notices.Count > 4) notices.RemoveAt(0); }
        Log.Write("panel note: " + text); Ui.Post(Show);
    }
    public static async Task<bool> Confirm(string text, string yes, string no)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously); long id;
        lock (Gate) { id = ++nextId; asks[id] = (text, yes, no, tcs); }
        Ui.Post(Show);
        try { return await tcs.Task.WaitAsync(TimeSpan.FromMinutes(15)); }
        catch (TimeoutException) { return false; }
        finally { lock (Gate) asks.Remove(id); Push(); }
    }
    // (WebView2 could not start: what was waiting for the panel goes to Windows' boxes instead)
    static void FallBack()
    {
        List<JsonObject> ns; List<(string text, string yes, string no, TaskCompletionSource<bool> tcs)> qs;
        lock (Gate) { ns = notices.ToList(); notices.Clear(); qs = asks.Values.ToList(); }
        foreach (var n in ns) Ui.Tell(n["text"]!.GetValue<string>(), n["bad"]!.GetValue<bool>());
        foreach (var q in qs) q.tcs.TrySetResult(Ui.Box(q.text));
    }
    static long openedAt;                                              // (a crash since the panel was last opened puts the dot on the icon)

    public static async void Show()
    {
        try
        {
            Sync();
            if (wnd == IntPtr.Zero) Create();
            Place(); ShowWindow(wnd, 5); SetForegroundWindow(wnd); openedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (ctl == null && !starting)
            {
                starting = true;
                ctl = await (await Env()).CreateCoreWebView2ControllerAsync(wnd);
                ctl.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 10, 9, 8);
                wv = ctl.CoreWebView2;
                var s = wv.Settings; s.AreDevToolsEnabled = false; s.AreDefaultContextMenusEnabled = false; s.IsStatusBarEnabled = false; s.IsZoomControlEnabled = false; s.AreBrowserAcceleratorKeysEnabled = false;
                wv.WebMessageReceived += (_, e) => { try { Message(JsonNode.Parse(e.WebMessageAsJson) as JsonObject); } catch (Exception x) { Log.Write("panel: " + x.Message); } };
                wv.NewWindowRequested += (_, e) => { e.Handled = true; if (e.Uri.StartsWith("https://callouts.io/")) Ui.Open(e.Uri); };
                wv.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("data:") && !e.Uri.StartsWith("about:")) { e.Cancel = true; if (e.Uri.StartsWith("https://callouts.io/")) Ui.Open(e.Uri); } };
                Fit();
                using var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("CalloutsHelper.Panel.html")!; using var rd = new StreamReader(st);
                string font = ""; using (var fs = Assembly.GetExecutingAssembly().GetManifestResourceStream("CalloutsHelper.Inter.woff2")) if (fs != null) { using var ms = new MemoryStream(); fs.CopyTo(ms); font = Convert.ToBase64String(ms.ToArray()); }
                string dict = "{}"; using (var ds = Assembly.GetExecutingAssembly().GetManifestResourceStream("CalloutsHelper.Panel.i18n.json")) if (ds != null) { using var dr = new StreamReader(ds); dict = dr.ReadToEnd(); }
                wv.NavigateToString(rd.ReadToEnd().Replace("__INTER__", font).Replace("__I18N__", dict));      // (the site's typeface and the panel's languages, from inside the program)
                starting = false;
                // CALLOUTS_HELPER_PANEL_SHOT: a picture of the panel 4 seconds after it opens (only when building and testing the helper)
                if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_SHOT") is { Length: > 0 } shot)
                    _ = Task.Delay(4000).ContinueWith(_ => Ui.Post(async () => { try { using var fs = File.Create(shot); await wv!.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs); Log.Write("panel picture: " + shot);
                        // CALLOUTS_HELPER_PANEL_CLICK: then a button pressed by script, and a second picture 25 seconds later (testing only)
                        if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_CLICK") is { Length: > 0 } sel)
                        {
                            await wv!.ExecuteScriptAsync("document.querySelector(" + "'" + sel.Replace("'", "\\'") + "'" + ").click()");
                            _ = Task.Delay(3000).ContinueWith(_ => Ui.Post(async () => { try { using var f2 = File.Create(shot.Replace(".png", "-2.png")); await wv!.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, f2); Log.Write("panel picture 2"); } catch (Exception x) { Log.Write("panel picture 2: " + x.Message); } }));
                        }
                    } catch (Exception x) { Log.Write("panel picture: " + x.Message); } }));
            }
            else Push();
        }
        catch (Exception e)
        {
            starting = false; Log.Write("panel: " + e.Message); Failed = true; Hide();
            bool waiting; lock (Gate) waiting = notices.Count > 0 || asks.Count > 0;
            if (waiting) FallBack(); else Ui.OpenApp(App.Site + "/me/#game");      // (no WebView2 on this PC: the page in the browser, as before)
        }
    }

    static void Create()
    {
        var wc = new WNDCLASSEX { cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc), hInstance = GetModuleHandleW(null), lpszClassName = "CalloutsHelperPanel" };
        RegisterClassExW(ref wc);
        // WS_POPUP, no frame; a tool window (not in the taskbar or Alt+Tab), always on top
        wnd = CreateWindowExW(0x00000080 | 0x00000008, "CalloutsHelperPanel", App.Name, 0x80000000, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        var round = 2; DwmSetWindowAttribute(wnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref round, 4);      // (Windows 11: rounded corners)
        var dark = 1; DwmSetWindowAttribute(wnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, 4);
    }

    // above the clock: the bottom right of the screen's work area (the taskbar left out), sized for the screen's scale
    static void Place()
    {
        var wa = new RECT(); SystemParametersInfoW(0x0030 /* SPI_GETWORKAREA */, 0, ref wa, 0);
        var dpi = GetDpiForWindow(wnd); var k = dpi > 0 ? dpi / 96.0 : 1.0;
        int w = (int)(392 * k), h = Math.Min((int)(640 * k), wa.Bottom - wa.Top - (int)(24 * k)), m = (int)(12 * k);
        SetWindowPos(wnd, new IntPtr(-1), wa.Right - w - m, wa.Bottom - h - m, w, h, 0x0040 /* SWP_SHOWWINDOW */);
        if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_SHOT") is { Length: > 0 }) Log.Write($"panel placed at {wa.Right - w - m},{wa.Bottom - h - m} size {w}x{h}, work area {wa.Right}x{wa.Bottom}");
        Fit();
    }
    // (the page of recommendations, when shown, takes the panel below the title and its Back button: 98 of the page's pixels)
    static void Fit()
    {
        if (wnd == IntPtr.Zero) return; GetClientRect(wnd, out var r); int w = r.Right - r.Left, h = r.Bottom - r.Top, top = (int)(98 * Math.Max(96, GetDpiForWindow(wnd)) / 96.0);
        if (ctl != null) ctl.Bounds = new System.Drawing.Rectangle(0, 0, w, Advice.Shown != null ? Math.Min(h, top) : h);
        Advice.Fit(new System.Drawing.Rectangle(0, top, w, Math.Max(0, h - top)));
    }

    static IntPtr Proc(IntPtr h, uint msg, IntPtr wp, IntPtr lp)
    {
        if (msg == WM_ACTIVATE && (wp.ToInt64() & 0xFFFF) == 0) { if (IsWindowVisible(h)) hidAt = Environment.TickCount64; ShowWindow(h, 0); Advice.Hidden(); return IntPtr.Zero; }      // (it lost the focus: it hides, like the clock's own panels)
        if (msg == WM_SIZE || msg == WM_DPICHANGED) { Fit(); }
        if (msg == WM_CLOSE) { ShowWindow(h, 0); return IntPtr.Zero; }
        return DefWindowProcW(h, msg, wp, lp);
    }

    // ---- the bridge: the page asks (postMessage), the helper answers with its state
    // (always on the main thread, which owns the page: an await in Message can come back on another thread)
    static void Send(JsonObject o) { var json = o.ToJsonString(); Ui.Post(() => { try { wv?.PostWebMessageAsJson(json); } catch (Exception e) { Log.Write("panel: " + e.Message); } }); }
    public static void Push() { if (wv != null && wnd != IntPtr.Zero && IsWindowVisible(wnd)) Send(new JsonObject { ["state"] = State() }); }      // (State reads the helper's own data: any thread)

    // the language of this Windows user (asked of Windows: the program itself carries no languages), and the panel's words in it
    public static readonly string Lang = Environment.GetEnvironmentVariable("CALLOUTS_HELPER_LANG") is { Length: > 0 } tl ? tl : UserLang();      // (the env value: testing only)
    static string UserLang() { var b = new char[256]; uint n = 0, len = 256; return GetUserPreferredUILanguages(8 /* MUI_LANGUAGE_NAME */, out n, b, ref len) && n > 0 ? new string(b, 0, Math.Max(0, Array.IndexOf(b, '\0'))) : "en"; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserPreferredUILanguages(uint flags, out uint n, [Out] char[] buf, ref uint len);
    static JsonObject? words;
    public static string L(string s)
    {
        try { if (words == null) { using var ds = Assembly.GetExecutingAssembly().GetManifestResourceStream("CalloutsHelper.Panel.i18n.json"); words = (ds == null ? null : JsonNode.Parse(ds)?[Lang.Split('-')[0].ToLowerInvariant()]) as JsonObject ?? new JsonObject(); } return words[s]?.GetValue<string>() ?? s; } catch { return s; }
    }

    static JsonObject State()
    {
        var games = new JsonArray();
        foreach (var g in Games.All)
        {
            if (!g.Found()) continue;
            var st = Check.StateOf(g); var r = st["result"] as JsonObject;
            var o = new JsonObject { ["id"] = g.Id, ["name"] = g.Name, ["running"] = Store.IsRunning(g), ["checking"] = st["running"]?.GetValue<bool>() == true, ["at"] = st["at"]?.DeepClone(),
                ["eac"] = g.AntiCheat == "eac", ["hosted"] = g.Id == "bodycam", ["settings"] = g.Files.Any(f => f.Name == "GameUserSettings.ini") };
            if (r != null && r["found"]?.GetValue<bool>() != false && r["error"] == null)
            {
                var e = r["eac"] as JsonObject;
                o["eacOk"] = e == null ? null : e["service"]?.GetValue<string>() == "ok" && e["forGame"]?.GetValue<bool>() == true;
                o["risky"] = (r["extra"] as JsonArray)?.Count(x => x?["risky"]?.GetValue<bool>() == true) ?? 0;
                o["files"] = ((r["missing"] as JsonArray)?.Count ?? 0) + ((r["wrong"] as JsonArray)?.Count ?? 0);
                o["fwBlock"] = r["firewall"]?["block"]?.GetValue<int>() ?? 0;
                o["beside"] = new JsonArray(((r["beside"] as JsonArray) ?? new()).Where(b => b?["kind"]?.GetValue<string>() is "refused" or "vpn").Select(b => b!.DeepClone()).ToArray());
            }
            // (0.16.0) what the last look at the settings and sessions found; and after a kick or a failed join, the game's detailed network log
            o["tune"] = Advice.Has(g); if (Advice.Of(g) is { } ad) o["advice"] = ad;
            if (g.File("Engine.ini") != null) { o["netlog"] = Net.LogOn(g); o["kicked"] = Sessions.List(g).LastOrDefault()?["known"] is JsonArray kn && kn.Any(k => k?.GetValue<string>() is "handshake" or "notauth" or "token" or "register" or "dropped" or "timeout"); }
            o["wrongCard"] = Sessions.WrongCard(g); if (Store.IsRunning(g)) o["live"] = Sessions.Live(g);
            if (Sessions.Last(g) is { } ls) o["last"] = new JsonObject { ["at"] = ls["at"]?.DeepClone(), ["mins"] = ls["mins"]?.DeepClone(), ["crashed"] = ls["crashed"]?.DeepClone(), ["perf"] = ls["perf"]?.DeepClone(), ["net"] = ls["net"]?.DeepClone() };      // (0.12.0: how the last session ran)
            if (Sessions.Mark(g) is { } mk) { o["mark"] = mk["at"]?.DeepClone(); o["ran"] = new JsonArray(Sessions.List(g).Select(x => (JsonNode?)new JsonObject { ["at"] = x!["at"]?.DeepClone(), ["mins"] = x["mins"]?.DeepClone(), ["crashed"] = x["crashed"]?.DeepClone(), ["known"] = x["known"]?.DeepClone(), ["perf"] = x["perf"] != null, ["fps"] = x["perf"]?["fps"]?.DeepClone() }).ToArray()); }      // (0.14.0: did the change callouts.io put in help? The panel says it: Panel.html, verdict)
            var crash = Check.Crashes(g).FirstOrDefault(); if (crash != null) o["crash"] = new JsonObject { ["at"] = crash["at"]?.DeepClone(), ["error"] = crash["error"]?.DeepClone(), ["known"] = new JsonArray(Auto.KnownIn(crash["error"]?.GetValue<string>() ?? "", g).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()) };
            games.Add((JsonNode)o);
        }
        var o2 = new JsonObject
        {
            ["version"] = App.Version, ["connected"] = DateTime.UtcNow - Server.LastSeen < TimeSpan.FromMinutes(2), ["games"] = games, ["events"] = Auto.Events(0),
            ["fps"] = Frames.State(), ["fpsAsked"] = Settings.Str("fpsAsked") == "1", ["watchNet"] = Link.On, ["sendReports"] = Settings.SendReports, ["startWithWindows"] = Settings.StartWithWindows, ["autoUpdate"] = Settings.AutoUpdate, ["installed"] = App.IsInstalledCopy,
            ["welcome"] = Settings.Str("welcomed") != "1", ["updated"] = Settings.Str("seenVersion") is { Length: > 0 } sv && sv != App.Version ? App.Version : null,
            ["lang"] = Lang, ["view"] = Advice.Shown is { } vg ? new JsonObject { ["game"] = vg.Id, ["name"] = vg.Name } : null,
        };
        lock (Gate)
        {
            o2["notices"] = new JsonArray(notices.Select(n => (JsonNode?)n.DeepClone()).ToArray());
            if (asks.Count > 0) { var (id, q) = asks.OrderBy(k => k.Key).Select(k => (k.Key, k.Value)).First(); o2["ask"] = new JsonObject { ["id"] = id, ["text"] = q.text, ["yes"] = q.yes, ["no"] = q.no }; }
        }
        return o2;
    }

    // how many things need attention, for the dot on the icon: what the panel lists as problems, and a crash since it was last opened
    public static int Problems()
    {
        var n = 0;
        foreach (var g in Games.All)
        {
            if (!g.Found()) continue;
            var r = Check.StateOf(g)["result"] as JsonObject;
            if (r != null && r["found"]?.GetValue<bool>() != false && r["error"] == null)
            {
                if (r["eac"] is JsonObject e && !(e["service"]?.GetValue<string>() == "ok" && e["forGame"]?.GetValue<bool>() == true)) n++;
                if ((r["firewall"]?["block"]?.GetValue<int>() ?? 0) > 0) n++;
                if ((r["extra"] as JsonArray)?.Any(x => x?["risky"]?.GetValue<bool>() == true) == true) n++;
                if (((r["missing"] as JsonArray)?.Count ?? 0) + ((r["wrong"] as JsonArray)?.Count ?? 0) > 0) n++;
                if ((r["beside"] as JsonArray)?.Any(b => b?["kind"]?.GetValue<string>() == "refused") == true) n++;
            }
            if (Sessions.WrongCard(g) != null) n++;
            var c = Check.Crashes(g).FirstOrDefault();
            if (c?["at"]?.GetValue<string>() is { } at && DateTimeOffset.TryParse(at, out var t) && t.ToUnixTimeSeconds() > Math.Max(openedAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 86400)) n++;
        }
        return n;
    }

    static async void Message(JsonObject? m)
    {
        if (m == null) return; var cmd = m["cmd"]?.GetValue<string>() ?? ""; var g = Games.Get(m["game"]?.GetValue<string>()); JsonObject? said = null;
        void Say(int code, string msg) => said = new JsonObject { ["say"] = msg, ["bad"] = code is not (200 or 202), ["for"] = cmd, ["game"] = g?.Id };
        switch (cmd)
        {
            case "state": break;
            case "check": if (g != null) Check.Start(g, false); break;
            case "verify": if (g != null) { Check.Verify(g); Say(200, "Steam is checking the game's files."); } break;
            case "eac": if (g != null) { var (c, s) = await Check.RepairEac(g); Say(c, s); Check.Start(g, false); } break;
            case "firewall": if (g != null) { var (c, s) = await Pc.FixFirewall(g); Say(c, s); Check.Start(g, false); } break;
            case "gpu": if (g != null) { var (c, s) = Sessions.PreferCard(g); Say(c, c == 200 ? "Done. Windows runs it on the fast card from its next start." : s); } break;
            case "caches": if (g != null) { var (c, s) = Check.ClearCaches(g); Say(c, s); } break;
            case "fix": if (g != null) Advice.Open(g); return;
            case "back": Advice.Back(); break;
            case "netlog": if (g != null) { var (c, s) = Net.SetLog(g, m["on"]?.GetValue<bool>() != false); Say(c, s); } break;
            case "launch": if (g != null) { if (!Store.IsRunning(g)) Play.Launch(g); Say(200, $"Starting {g.Name} through Steam."); } break;
            case "open": { var u = m["url"]?.GetValue<string>() ?? ""; if (u.StartsWith("https://callouts.io/")) { Ui.Open(u); Hide(); } break; }
            case "set":
                {
                    var k = m["key"]?.GetValue<string>(); var v = m["on"]?.GetValue<bool>() == true;
                    if (k == "fps") { var (c, s) = await Frames.Set(v); Notice(s, c != 200); break; }
                    if (k == "watchNet") Link.Set(v); else if (k == "sendReports") Settings.SendReports = v; else if (k == "autoUpdate") Settings.AutoUpdate = v;
                    else if (k == "startWithWindows") { Settings.StartWithWindows = v; Install.SetStartWithWindows(v); }
                    break;
                }
            case "update": _ = Task.Run(() => Updater.Check(true)); break;
            case "answer": { var id = m["id"]?.GetValue<long>() ?? 0; TaskCompletionSource<bool>? t = null; lock (Gate) if (asks.TryGetValue(id, out var q)) t = q.tcs; t?.TrySetResult(m["yes"]?.GetValue<bool>() == true); break; }
            case "dismiss": { var id = m["id"]?.GetValue<long>() ?? 0; lock (Gate) notices.RemoveAll(n => n["id"]!.GetValue<long>() == id); break; }
            case "fpslater": Settings.SetStr("fpsAsked", "1"); break;
            case "startfps": { Settings.SetStr("welcomed", "1"); Settings.SetStr("fpsAsked", "1"); var (c, s) = await Frames.Set(true); Notice(s, c != 200); break; }      // (the welcome's button)
            case "welcomed": Settings.SetStr("welcomed", "1"); break;
            case "seen": Settings.SetStr("seenVersion", App.Version); break;
            case "hide": Hide(); return;
            case "quit": Hide(); Ui.Quit(); return;
        }
        var o = new JsonObject { ["state"] = State(), ["for"] = cmd }; if (said != null) o["said"] = said; Send(o);
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool SystemParametersInfoW(uint a, uint b, ref RECT r, uint c);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint f);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
}
