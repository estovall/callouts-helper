using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace CalloutsHelper;

// Version 0.16.0 (owner, 23 December 2026: "it's harder to explain them to download the helper and go to their profile and enable x y
// and z and then play the game and then exit and then come back and see what it thinks", "if we detect really shitty performance and
// settings already arent optimal we should tell them that without them having to go hunt it down in our pages menus").
//
// After a game session, callouts.io's own page of recommendations (/helper/panel/) is opened out of sight inside the helper. It reads
// the settings and the sessions through this class, says what it found, and a note by the clock tells the player when that is new.
// A click on the note, or "Recommended settings" in the panel, shows the same page in the panel under a Back button: one press puts the
// changes in (with a copy kept, as always) and starts the game again; one press takes them back.
// The page is the site's, so the rules can get better without a new helper. It may ask exactly what callouts.io's pages may ask over
// 127.0.0.1 (Server.Local), and only from that one address; any other address does not load here.
public static class Advice
{
    static readonly string Site = Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_SITE") is { Length: > 0 } u ? u : App.Site;      // (another address only when building and testing)
    static string Page => Site + "/helper/panel/";
    static CoreWebView2Controller? ctl; static GameDef? game; static int run; static bool quiet;
    public static GameDef? Shown { get; private set; }                  // (the game whose page the panel shows now)

    public static bool Has(GameDef g) => g.Files.Any(f => f.Name == "GlobalUserSettings.sav") && !Panel.Failed;
    // what the last look found, until a change was put in after it
    public static JsonObject? Of(GameDef g)
    {
        try
        {
            if (Settings.Str("advice:" + g.Id) is not { Length: > 0 } s || JsonNode.Parse(s) is not JsonObject o) return null;
            return Sessions.Mark(g)?["at"]?.GetValue<string>() is { } m && string.CompareOrdinal(m, o["at"]!.GetValue<string>()) > 0 ? null : o;
        }
        catch { return null; }
    }

    // after a session: out of sight, then closed again. (wait: another note is on the screen)
    public static void Look(GameDef g, int wait = 3)
    {
        if (!Has(g)) { AskFps(g); return; }
        _ = Task.Delay(TimeSpan.FromSeconds(wait)).ContinueWith(_ => Ui.Post(async () => { if (Shown == null && !Store.IsRunning(g)) await Load(g, true); }));
    }
    public static void Open(GameDef g) => Ui.Post(async () => { Shown = g; Panel.Show(); await Load(g, false); });
    public static void Back() { Shown = null; Close(); Panel.Refit(); Panel.Push(); }
    // the panel was hidden: the page stays a while (a change may be waiting for the game to close), then goes
    public static void Hidden() { if (Shown == null) return; var r = run; _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ => Ui.Post(() => { if (r == run && !Panel.Visible) Back(); })); }
    static void Close() { run++; var c = ctl; ctl = null; game = null; try { c?.Close(); } catch { } }

    static async Task Load(GameDef g, bool q)
    {
        Close(); var r = run; quiet = q; game = g;
        try
        {
            var env = await Panel.Env(); if (r != run) return;
            var c = await env.CreateCoreWebView2ControllerAsync(Panel.Window()); if (r != run) { c.Close(); return; }
            ctl = c; c.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 10, 9, 8); c.IsVisible = !q; var v = c.CoreWebView2;
            var s = v.Settings; s.AreDevToolsEnabled = false; s.AreDefaultContextMenusEnabled = false; s.IsStatusBarEnabled = false; s.IsZoomControlEnabled = false; s.AreBrowserAcceleratorKeysEnabled = false;
            v.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith(Page, StringComparison.Ordinal)) e.Cancel = true; };
            v.NewWindowRequested += (_, e) => e.Handled = true;
            v.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            v.NavigationCompleted += (_, e) => { if (!e.IsSuccess && r == run) { Log.Write("advice: the page did not load (" + e.WebErrorStatus + ")"); if (quiet) Close(); else { Back(); Ui.Tell("callouts.io could not be reached. Check your connection and try again.", true); } } };
            v.WebMessageReceived += (_, e) => { try { if (r == run && e.Source.StartsWith(Page, StringComparison.Ordinal)) Message(g, r, JsonNode.Parse(e.WebMessageAsJson) as JsonObject); } catch (Exception x) { Log.Write("advice: " + x.Message); } };
            Panel.Refit();
            v.Navigate($"{Page}?game={g.Id}&name={Uri.EscapeDataString(g.Name)}&lang={Uri.EscapeDataString(Panel.Lang)}{(q ? "&quiet=1" : "")}");
            // (testing only: pictures of the page, and buttons pressed by script between them)
            if (!q && Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PANEL_SHOT") is { Length: > 0 } shot) _ = Shots(shot, r).ContinueWith(t => { if (t.IsFaulted) Log.Write("advice picture: " + t.Exception!.GetBaseException()); });
            if (q) _ = Task.Delay(TimeSpan.FromSeconds(90)).ContinueWith(_ => Ui.Post(() => { if (r == run && Shown == null) { Log.Write("advice: no answer"); Close(); } }));
        }
        catch (Exception e) { Log.Write("advice: " + e.Message); if (r == run) { Close(); if (!q) { Shown = null; Panel.Refit(); Panel.Push(); Ui.OpenApp(App.Site + "/me/#settings"); } } }
    }
    static async Task Shots(string shot, int r)
    {
        var n = 0; foreach (var sel in ("|" + Environment.GetEnvironmentVariable("CALLOUTS_HELPER_FIX_CLICK")).Split('|'))
        {
            if (r != run || ctl == null) return; if (sel.Length > 0) await ctl.CoreWebView2.ExecuteScriptAsync("document.querySelector('" + sel + "')?.click()");
            await Task.Delay(n == 0 ? 6000 : 5000); if (r != run || ctl == null) return;
            using var fs = File.Create(shot.Replace(".png", $"-fix{++n}.png")); await ctl.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs); Log.Write("advice picture " + n);
        }
    }
    public static void Fit(System.Drawing.Rectangle r) { if (ctl == null) return; try { ctl.Bounds = r; ctl.IsVisible = Shown != null; } catch { } }

    static async void Message(GameDef g, int r, JsonObject? m)
    {
        if (m == null) return;
        try
        {
            if (m["id"] is JsonValue idv)                                 // a question for the helper, answered as over 127.0.0.1
            {
                var id = idv.GetValue<int>(); var body = m["body"]?.GetValue<string>() ?? "";
                var a = await Server.Local(m["method"]?.GetValue<string>() ?? "GET", m["path"]?.GetValue<string>() ?? "", body.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(body));
                var o = new JsonObject { ["id"] = id, ["status"] = a.status, ["sha"] = a.sha, ["body"] = Convert.ToBase64String(a.body) }.ToJsonString();
                Ui.Post(() => { if (r == run) try { ctl?.CoreWebView2.PostWebMessageAsJson(o); } catch (Exception e) { Log.Write("advice: " + e.Message); } }); return;
            }
            switch (m["cmd"]?.GetValue<string>())
            {
                case "advice": Found(g, m); break;
                case "hide": Panel.Hide(); break;
                case "open": if (m["url"]?.GetValue<string>() is { } url && url.StartsWith(Site + "/")) { Ui.Open(url); Panel.Hide(); } break;
            }
        }
        catch (Exception e) { Log.Write("advice: " + e.Message); }
    }

    // what the page found: kept for the panel; told by the clock once for each thing (its key), and only after a session
    static void Found(GameDef g, JsonObject m)
    {
        static string clean(JsonNode? n, int max) { var s = new string((n?.GetValue<string>() ?? "").Where(c => !char.IsControl(c)).ToArray()); return s.Length > max ? s[..max] : s; }
        var kind = clean(m["kind"], 12); var key = clean(m["key"], 400); var say = clean(m["say"], 170); var click = clean(m["click"], 80); var after = quiet;
        if (m["error"] != null) Log.Write("advice: " + clean(m["error"], 120)); else Log.Write($"advice: {(kind.Length == 0 ? "nothing to say" : kind)}");
        if (m["error"] == null) Settings.SetStr("advice:" + g.Id, kind.Length == 0 || say.Length == 0 ? "" : new JsonObject { ["kind"] = kind, ["say"] = say, ["at"] = DateTime.UtcNow.ToString("o") }.ToJsonString());
        if (after) Close(); Panel.Push(); if (!after) return;
        if (kind.Length > 0 && say.Length > 0 && key != Settings.Str("advised:" + g.Id)) { Settings.SetStr("advised:" + g.Id, key); Ui.SayOpen((say + " " + click).Trim(), "fix:" + g.Id); }
        else AskFps(g);
    }

    // frame rates are off and were never asked about: asked once, after a session, by the clock (the panel has the button; Windows wants a yes for it)
    static void AskFps(GameDef g)
    {
        if (Frames.State()["state"]?.GetValue<string>() != "off" || Settings.Str("fpsAsked") == "1" || Settings.Str("fpsNoted") == "1" || Settings.Str("welcomed") != "1") return;
        Settings.SetStr("fpsNoted", "1"); Ui.SayOpen(Panel.L("Want to see your real frame rates, live and after every match? Click to turn it on."), "");
    }
}
