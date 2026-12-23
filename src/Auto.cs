using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CalloutsHelper;

// Version 0.6.1 (owner, 21 December 2026: "all this needs to be automatic for everyone, this stuff is waay too hidden and noone will
// ever find or use it"). Without anyone opening callouts.io:
//   - after each game session: the game's log is read for the errors below (and the crash watcher looks for a crash); a note by the
//     clock says what happened, and clicking it opens the explanation on My Callouts;
//   - two minutes after the helper starts, once a day, and when Steam has updated the game: the quick check runs (never while the
//     game runs); a note says when something new needs the player;
//   - after either, a report goes to callouts.io unless "Send problem reports to callouts.io" is off in the tray menu: the same report
//     the site sends (what the check found, crash errors, the log's known errors with only those lines, the PC's details), under a
//     random id of this install. Never files, the whole log, or a recording.
public static class Auto
{
    const string Page = "/me/#game";
    // CALLOUTS_HELPER_REPORT_URL: another address for the reports (only when building and testing the helper)
    static readonly string ReportUrl = Environment.GetEnvironmentVariable("CALLOUTS_HELPER_REPORT_URL") is { Length: > 0 } u ? u : "https://callouts.io/api/diag/report";
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
    static Auto() { http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CalloutsHelper", App.Version)); }
    static System.Threading.Timer? timer;

    // The errors (the same as the site's list, chrome.js CalloutsCheck): key, pattern, what the note says
    static readonly (string k, Regex re, string say)[] Known =      // (each key's group: Group below)
    {
        ("handshake", new(@"did not complete the anti-cheat handshake in time", RegexOptions.IgnoreCase), "the anti-cheat check did not finish in time"),
        ("notauth", new(@"was not authenticated in time", RegexOptions.IgnoreCase), "the game was not signed in to the anti-cheat in time"),
        ("token", new(@"identity token was rejected", RegexOptions.IgnoreCase), "the game's sign-in was rejected"),
        ("register", new(@"player could not be registered", RegexOptions.IgnoreCase), "the anti-cheat could not register you"),
        ("dropped", new(@"connection to the player was (interrupted|closed)", RegexOptions.IgnoreCase), "the connection to the match dropped"),
        ("gpucrash", new(@"GPU Crash dump Triggered|Aftermath", RegexOptions.IgnoreCase), "the graphics card crashed"),
        ("hang", new(@"timed out waiting for RenderThread|GPU hang", RegexOptions.IgnoreCase), "the game froze waiting for the graphics card"),
        ("device", new(@"DXGI_ERROR_DEVICE_(REMOVED|HUNG|RESET)|GPU crashed|D3D Device (Removed|Lost)|device removed", RegexOptions.IgnoreCase), "the graphics card stopped responding"),
        ("rhi11", new(@"Unable to launch with RHI '?D3D11", RegexOptions.IgnoreCase), "the game was told to start in DirectX 11"),
        ("framegen", new(@"(Streamline/)?DLSSG[^\n]{0,40}failed", RegexOptions.IgnoreCase), "NVIDIA frame generation failed"),
        ("resize", new(@"ResizeBuffers\([\s\S]{0,300}?failed", RegexOptions.IgnoreCase), "the game could not change its window"),
        ("vram", new(@"out of video memory|OutOfVideoMemory", RegexOptions.IgnoreCase), "the graphics card ran out of memory"),
        ("ram", new(@"Ran out of memory|Out of memory trying to allocate", RegexOptions.None), "the PC ran out of memory"),
        ("untrusted", new(@"Untrusted system file|Game security violation", RegexOptions.IgnoreCase), "the anti-cheat did not trust a file"),
        ("timeout", new(@"Connection TIMED OUT|NetworkFailure.*(ConnectionTimeout|ConnectionLost)|ConnectionLost", RegexOptions.IgnoreCase), "the connection to the match timed out"),
        ("assert", new(@"Assertion failed|Fatal error!?\s*:?\s*\[File:|LowLevelFatalError(?![\s\S]{0,900}?(Unable to launch with RHI|DLSSG|ResizeBuffers|DXGI_ERROR_DEVICE|out of video memory|OutOfVideoMemory))", RegexOptions.IgnoreCase), "the game stopped itself on an error in its own code"),
        ("access", new(@"EXCEPTION_ACCESS_VIOLATION", RegexOptions.None), "the game used memory it did not have"),
    };
    // What happened lately, for the callouts.io pages that are open (0.7.0, GET /v1/events): a page waiting on /v1/wait hears of it at once
    static readonly List<JsonObject> events = new(); static long eventId;
    public static void Event(GameDef g, string kind, IEnumerable<string> keys, string say)
    {
        lock (events) { events.Add(new JsonObject { ["id"] = ++eventId, ["at"] = DateTime.UtcNow.ToString("o"), ["game"] = g.Id, ["kind"] = kind, ["keys"] = new JsonArray(keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()), ["say"] = say }); while (events.Count > 30) events.RemoveAt(0); }
        Store.Changed();
    }
    public static JsonArray Events(long since) { lock (events) return new JsonArray(events.Where(e => e["id"]!.GetValue<long>() > since).Select(e => (JsonNode?)e.DeepClone()).ToArray()); }
    static readonly Dictionary<string, string> Group = new() { ["timeout"] = "unreal", ["handshake"] = "eac", ["notauth"] = "eac", ["token"] = "eac", ["register"] = "eac", ["dropped"] = "eac", ["untrusted"] = "eac", ["gpucrash"] = "gpu", ["hang"] = "unreal", ["device"] = "gpu", ["vram"] = "gpu", ["rhi11"] = "unreal", ["framegen"] = "unreal", ["resize"] = "unreal", ["ram"] = "unreal", ["assert"] = "unreal", ["access"] = "unreal" };
    public static List<string> KnownIn(string text, GameDef? g = null) => Known.Where(x => (g == null || g.Errors.Contains(Group.GetValueOrDefault(x.k, ""))) && x.re.IsMatch(text)).Select(x => x.k).ToList();

    public static void Start()
    {
        timer = new System.Threading.Timer(_ => { try { Daily(); } catch (Exception e) { Log.Write("auto: " + e.Message); } }, null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30));
    }

    // every 30 minutes: is a check due (none yet today, or the game's build changed since the last one)?
    static void Daily()
    {
        foreach (var g in Games.All)
        {
            if (Store.IsRunning(g)) continue;
            var (dir, build) = Check.Install(g); if (dir == null) continue;
            var last = Settings.Str("autoAt:" + g.Id); var lastBuild = Settings.Str("autoBuild:" + g.Id);
            var due = !DateTime.TryParse(last, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) || DateTime.UtcNow - at > TimeSpan.FromHours(24) || lastBuild != build.ToString();
            if (!due) continue;
            Settings.SetStr("autoAt:" + g.Id, DateTime.UtcNow.ToString("o")); Settings.SetStr("autoBuild:" + g.Id, build.ToString());
            if (!Check.Start(g, false)) continue;
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 200 && Check.StateOf(g)["running"]?.GetValue<bool>() == true; i++) await Task.Delay(3000);
                AfterCheck(g);
            });
        }
    }

    // a check finished: tell the player what is new, and send the report
    static void AfterCheck(GameDef g)
    {
        var st = Check.StateOf(g); var r = st["result"] as JsonObject; if (r == null) return;
        var items = new List<string>();
        var eac = r["eac"] as JsonObject; if (eac != null && (eac["service"]?.GetValue<string>() != "ok" || eac["forGame"]?.GetValue<bool>() != true)) items.Add("the anti-cheat is not set up");
        var risky = (r["extra"] as JsonArray)?.Count(x => x?["risky"]?.GetValue<bool>() == true) ?? 0; if (risky > 0) items.Add(risky == 1 ? "1 file in its folder loads into the game" : $"{risky} files in its folder load into the game");
        var bad = ((r["missing"] as JsonArray)?.Count ?? 0) + ((r["wrong"] as JsonArray)?.Count ?? 0); if (bad > 0) items.Add($"{bad} game files are missing or changed");
        if ((r["firewall"]?["block"]?.GetValue<int>() ?? 0) > 0) items.Add("Windows Firewall blocks it");
        if ((r["beside"] as JsonArray)?.Any(x => x?["kind"]?.GetValue<string>() == "refused") == true) items.Add("a program the anti-cheat does not allow is running");
        var key = string.Join("|", items);
        if (items.Count > 0 && key != Settings.Str("noted:" + g.Id)) { Settings.SetStr("noted:" + g.Id, key); Event(g, "check", items, items[0]); Ui.SayOpen($"{g.Name}: {items[0]}{(items.Count > 1 ? $", and {items.Count - 1} more" : "")}. Click to see how to fix it.", App.Site + Page); }
        Send(g, st, null);
    }

    // The lobby joined through the helper (0.9.0): the report of the session that follows names it, and callouts.io finds its host in
    // its lobby list. Kept four hours. (Owner, 21 December 2026: see both sides of a failed join, one host's problem or the game's.)
    static readonly Dictionary<string, (string lobby, DateTime at)> joined = new();
    public static void Joined(GameDef g, string url) { var m = Regex.Match(url, @"^steam://joinlobby/\d+/(\d{15,20})"); if (m.Success) lock (joined) joined[g.Id] = (m.Groups[1].Value, DateTime.UtcNow); }
    static JsonObject? JoinOf(GameDef g) { lock (joined) return joined.TryGetValue(g.Id, out var j) && DateTime.UtcNow - j.at < TimeSpan.FromHours(4) ? new JsonObject { ["lobby"] = j.lobby, ["at"] = j.at.ToString("o"), ["via"] = "helper" } : null; }

    // the game closed: its log, and the crash watcher's crash
    public static void AfterSession(GameDef g, bool crashed)
    {
        try
        {
            var (log, _) = Check.GameLog(g); var known = log == null ? new List<string>() : KnownIn(log, g);
            if (!crashed && known.Count > 0)
            {
                var say = Known.First(x => x.k == known[0]).say;
                Event(g, "error", known, say);
                Ui.SayOpen($"{g.Name}: {say}. Click to see what it means and what to try.", App.Site + Page);
            }
            // (after a join, every session is reported, the good ones too: that is what tells one host's problem from the game's)
            var join = JoinOf(g);
            // (0.12.0: and every session that was measured, so settings can be compared by graphics card: crashes need the good sessions beside them)
            var ses = Sessions.Finish(g, crashed, known);
            if (crashed || known.Count > 0 || join != null || ses != null) Send(g, Check.StateOf(g), log, join, ses ?? new JsonObject { ["ok"] = !crashed && known.Count == 0, ["crashed"] = crashed, ["known"] = new JsonArray(known.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()) });
            // (0.16.0: how it ran and which settings to change, when there is something new to say; after a crash's or an error's own note)
            if (ses?["perf"] != null && ses["mins"]!.GetValue<double>() >= (Sessions.Any ? 0 : 8)) Advice.Look(g, crashed || known.Count > 0 ? 25 : 3);
        }
        catch (Exception e) { Log.Write("after session: " + e.Message); }
    }

    // (0.15.0) a session still being played: its numbers so far, every five minutes. The same "sid" each time, so callouts.io keeps the newest.
    public static void SoFar(GameDef g, JsonObject session) { try { Send(g, new JsonObject(), null, JoinOf(g), session); } catch (Exception e) { Log.Write("report: " + e.Message); } }

    static JsonObject PcOf(JsonObject pc) => new() { ["gpus"] = pc["gpus"]?.DeepClone(), ["cpu"] = pc["cpu"]?.DeepClone(), ["threads"] = pc["threads"]?.DeepClone(), ["ramGB"] = pc["ramGB"]?.DeepClone(), ["windows"] = pc["windows"]?.DeepClone(), ["gpuScheduling"] = pc["gpuScheduling"]?.DeepClone(), ["ssd"] = pc["drive"]?["ssd"]?.DeepClone(), ["freeGB"] = pc["drive"]?["freeGB"]?.DeepClone() };

    // the report (the same fields as the site's, server.mjs diag), unless the player turned reports off
    static readonly Regex NotGame = new(@"^_CommonRedist/|^[^/]+/Saved/|(^|/)steam_autocloud\.vdf$", RegexOptions.IgnoreCase);
    static void Send(GameDef g, JsonObject st, string? log, JsonObject? join = null, JsonObject? session = null)
    {
        if (!Settings.SendReports) return; session = session?.DeepClone() as JsonObject; session?.Remove("track");      // (the rows stay on the PC)
        try
        {
            var crashes = new JsonArray();
            foreach (var c in Check.Crashes(g))
                crashes.Add((JsonNode)new JsonObject { ["at"] = c!["at"]?.DeepClone(), ["error"] = c["error"]?.DeepClone(), ["kind"] = c["kind"]?.DeepClone(), ["modules"] = new JsonArray(((c["modules"] as JsonArray) ?? new()).Where(m => m?["windows"]?.GetValue<bool>() != true).Select(m => (JsonNode?)JsonValue.Create(m!["name"]!.GetValue<string>())).ToArray()), ["known"] = new JsonArray(KnownIn(c["error"]?.GetValue<string>() ?? "").Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()) });
            var rep = new JsonObject { ["game"] = g.Id, ["anon"] = Settings.ReportId, ["helper"] = App.Version, ["crashes"] = crashes, ["join"] = join, ["session"] = session };
            if (st["result"] is JsonObject r && r["error"] == null && r["found"]?.GetValue<bool>() != false)
            {
                rep["build"] = r["build"]?.DeepClone();
                JsonArray paths(string k, bool withRisky) => new(((r[k] as JsonArray) ?? new()).Where(x => !NotGame.IsMatch(x!["p"]!.GetValue<string>())).Select(x => withRisky ? (JsonNode?)new JsonObject { ["p"] = x!["p"]!.DeepClone(), ["risky"] = x["risky"]?.DeepClone() } : JsonValue.Create(x!["p"]!.GetValue<string>())).ToArray());
                rep["check"] = r["list"]?.GetValue<string>() == "ok"
                    ? new JsonObject { ["list"] = "ok", ["files"] = r["files"]?.DeepClone(), ["full"] = r["full"]?.DeepClone(), ["extra"] = paths("extra", true), ["missing"] = paths("missing", false), ["wrong"] = paths("wrong", false), ["eac"] = r["eac"]?.DeepClone() }
                    : new JsonObject { ["list"] = r["list"]?.DeepClone(), ["eac"] = r["eac"]?.DeepClone() };
                if (r["pc"] is JsonObject pc) rep["pc"] = PcOf(pc);
                if (r["firewall"] is JsonObject fw && fw["read"]?.GetValue<bool>() == true) rep["firewall"] = new JsonObject { ["allow"] = fw["allow"]?.DeepClone(), ["block"] = fw["block"]?.DeepClone() };
                if (r["beside"] is JsonArray bs) rep["beside"] = new JsonArray(bs.Select(b => (JsonNode?)JsonValue.Create(b!["name"]!.GetValue<string>())).ToArray());
            }
            else if (session != null) { var (pd, pb) = Check.Install(g); if (pb > 0) rep["build"] = pb; rep["pc"] = PcOf(Pc.Details(pd)); }      // (not checked yet since the helper started)
            if (log != null) { var lines = log.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => Known.Any(x => x.re.IsMatch(l))).TakeLast(60); rep["log"] = new JsonObject { ["known"] = new JsonArray(KnownIn(log).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()), ["lines"] = new JsonArray(lines.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()) }; }
            _ = http.PostAsync(ReportUrl, new StringContent(rep.ToJsonString(), Encoding.UTF8, "application/json")).ContinueWith(t => { if (t.IsFaulted) Log.Write("report: " + t.Exception?.GetBaseException().Message); else Log.Write($"report sent ({(int)t.Result.StatusCode})"); });
        }
        catch (Exception e) { Log.Write("report: " + e.Message); }
    }
}
