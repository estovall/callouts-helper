using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CalloutsHelper;

// Version 0.12.0: how each session of a game went. Owner, 21 December 2026: "for the 'optimize my game' we should definitely keep an
// eye on their performance with their applied settings and see any crash errors to help continue to tweak settings for optimal
// performance regarding their PC specs".
//
// While a game runs, every 5 seconds: how busy the graphics card and the processor are and how much video memory is in use, from
// Windows' own performance counters (the ones Task Manager shows), and only while the game is the window in front. After it closes:
// the middle and high values, what was full, the graphics settings the game had, whether it crashed. No administrator rights.
// Nothing here opens, reads or touches the game's program: the counters are Windows', the settings are read from the game's files.
// Frame rates too, when the player turned them on (Frames.cs): Windows gives those only to administrators and one group of users.
// The last 60 sessions of a game are kept in this helper's own folder (sessions.json). With reports on, a session's summary goes
// to callouts.io (Auto.Send), so settings can be compared by graphics card.
//
// Version 0.15.0 (owner, 22 December 2026: "cant see his fps during the game or network overview or anything", "we need to send that
// data immediately after the game ends btw not whenever they close their game"): the numbers of this moment and one row a minute can be
// asked for while the game runs (Live), the report goes out every five minutes during play as well (the same session, so callouts.io
// keeps one of it), and the player's connection is watched beside the frame rate (Link.cs). The rows stay on the PC: with them the
// player's own page can show each match by itself, once callouts.io knows from when to when it ran.
public static class Sessions
{
    // CALLOUTS_HELPER_PERF_ANY: count samples also while the game is not in front, every second (only when building and testing the helper)
    public static readonly bool Any = Environment.GetEnvironmentVariable("CALLOUTS_HELPER_PERF_ANY") is { Length: > 0 };
    static readonly string FilePath = Path.Combine(App.DataDir, "sessions.json");
    static readonly object Gate = new();
    sealed class Run { public readonly string Sid = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(); public DateTime From = DateTime.UtcNow, Sent = DateTime.UtcNow; public Meter? Meter; public Link.Meter? Link; public JsonObject? Now; public readonly JsonArray Track = new(); public System.Threading.Timer? Timer; public int Busy; }
    static readonly TimeSpan Every = TimeSpan.FromMinutes(Any ? .25 : 5);
    static readonly Dictionary<string, Run> runs = new();

    public static void Begin(GameDef g)
    {
        var r = new Run();
        lock (Gate) { if (runs.Remove(g.Id, out var old)) Stop(old); runs[g.Id] = r; }
        var every = TimeSpan.FromSeconds(Any ? 1 : 5);
        r.Timer = new System.Threading.Timer(_ =>
        {
            if (Interlocked.Exchange(ref r.Busy, 1) == 1) return;
            try
            {
                r.Meter ??= new Meter(g); r.Link ??= Link.Meter.Open(); if (!Link.On && r.Link != null) { r.Link.Dispose(); r.Link = null; }
                r.Meter.Sample(Any); var net = r.Link?.Cut();
                var now = r.Meter.Now(net); var row = r.Meter.Minute(r.From, net, Any); lock (Gate) { r.Now = now; if (row != null && r.Track.Count < 720) r.Track.Add((JsonNode)row); }
                if (DateTime.UtcNow - r.Sent >= Every) { r.Sent = DateTime.UtcNow; if (Measured(g, r) is { } o && o["perf"] != null) { o["ok"] = true; o["crashed"] = false; o["known"] = new JsonArray(); o["live"] = true; Auto.SoFar(g, o); } }
            }
            catch (Exception e) { Log.Write("session: " + e.Message); r.Timer?.Dispose(); }
            finally { Interlocked.Exchange(ref r.Busy, 0); }
        }, null, every, every);
    }
    static void Stop(Run r) { r.Timer?.Dispose(); for (var i = 0; i < 40 && Volatile.Read(ref r.Busy) == 1; i++) Thread.Sleep(50); r.Meter?.Dispose(); r.Link?.Dispose(); }

    // a session as it stands: how long, the load and frame rates, the connection, the settings
    static JsonObject Measured(GameDef g, Run r)
    {
        var o = new JsonObject { ["at"] = r.From.ToString("o"), ["sid"] = r.Sid, ["mins"] = Math.Round((DateTime.UtcNow - r.From).TotalMinutes, 1) };
        try { if (r.Meter?.Summary() is { } p) o["perf"] = p; if (r.Link?.Summary(Any) is { } l) o["net"] = l; } catch (Exception e) { Log.Write("session: " + e.Message); }
        var set = Snapshot(g); if (set != null) o["set"] = set;
        if (Mark(g) is { } m && DateTime.TryParse(m["at"]?.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var mt) && mt < r.From) o["opt"] = m;
        return o;
    }

    // the game that runs now: this moment's numbers and a row a minute [minute, fps, slowest 1%, card %, processor %, video memory GB, ping ms, lost %]
    public static JsonObject Live(GameDef g)
    {
        lock (Gate)
        {
            if (!runs.TryGetValue(g.Id, out var r)) return new JsonObject { ["running"] = false };
            return new JsonObject { ["running"] = true, ["from"] = r.From.ToString("o"), ["sid"] = r.Sid, ["now"] = r.Now?.DeepClone(), ["track"] = r.Track.DeepClone(), ["fps"] = Frames.State(), ["net"] = Link.On };
        }
    }

    // the game closed: measuring stops now; the rest (its files, the crash) is read a few seconds later, in Finish
    static readonly Dictionary<string, JsonObject> ended = new();
    public static void End(GameDef g)
    {
        Run? r; lock (Gate) { if (!runs.Remove(g.Id, out r)) return; }
        r.Timer?.Dispose();
        for (var i = 0; i < 40 && Volatile.Read(ref r.Busy) == 1; i++) Thread.Sleep(50);      // (a look still being taken)
        // (the settings as they were in this session: read now, before a change waiting for the game to close goes in, Store.ApplyPending, 4 seconds on)
        var o = Measured(g, r); if (r.Track.Count > 0) o["track"] = r.Track.DeepClone();
        Stop(r);
        lock (Gate) ended[g.Id] = o;
    }

    // -> the finished session, kept in the list; null when nothing was measured (the helper started after the game did, or a few seconds' run)
    public static JsonObject? Finish(GameDef g, bool crashed, List<string> known)
    {
        JsonObject? o; lock (Gate) { if (!ended.Remove(g.Id, out o)) return null; }
        o["ok"] = !crashed && known.Count == 0; o["crashed"] = crashed; o["known"] = new JsonArray(known.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
        if (!crashed && known.Count == 0 && o["mins"]!.GetValue<double>() < (Any ? 0 : 3)) return null;      // (opened and closed again: says nothing)
        lock (Gate)
        {
            var all = Load(); var list = all[g.Id] as JsonArray ?? new JsonArray(); if (list.Parent == null) all[g.Id] = list;
            list.Add((JsonNode)o.DeepClone()); while (list.Count > 60) list.RemoveAt(0);
            for (var i = 0; i < list.Count - 15; i++) (list[i] as JsonObject)?.Remove("track");      // (the rows of the last 15 are enough)
            try { var tmp = FilePath + ".new"; File.WriteAllText(tmp, all.ToJsonString()); File.Move(tmp, FilePath, true); } catch (Exception e) { Log.Write("sessions: " + e.Message); }
        }
        Store.Changed();
        return o;
    }
    static JsonObject Load() { try { if (File.Exists(FilePath)) return JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? new(); } catch { } return new(); }
    public static JsonArray List(GameDef g) { lock (Gate) return (Load()[g.Id] as JsonArray)?.DeepClone() as JsonArray ?? new JsonArray(); }
    public static JsonObject? Last(GameDef g) => List(g).LastOrDefault(x => x?["perf"] != null)?.DeepClone() as JsonObject;

    // The game drew its last session on the processor's own graphics while the PC has a real card (laptops do this): what it ran on and
    // what it should. Null: fine, or not known. After the fix, only sessions from then on count.
    static readonly Regex Built = new(@"Intel\(R\) (U?HD|Iris)|Intel\(R\) Graphics|Radeon(\(TM\))?( (RX )?Vega \d+| \d{3}M)? Graphics$|Radeon\(TM\) \d{3}M$", RegexOptions.IgnoreCase);
    // (worked out again only after a session or the fix: the tray asks every 5 seconds)
    static readonly Dictionary<string, (string stamp, JsonObject? v)> wrong = new();
    public static JsonObject? WrongCard(GameDef g)
    {
        var stamp = (File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath).Ticks : 0) + "|" + Settings.Str("gpuPref:" + g.Id);
        lock (wrong) if (wrong.TryGetValue(g.Id, out var c) && c.stamp == stamp) return c.v?.DeepClone() as JsonObject;
        var v = FindWrongCard(g); lock (wrong) wrong[g.Id] = (stamp, v); return v?.DeepClone() as JsonObject;
    }
    static JsonObject? FindWrongCard(GameDef g)
    {
        if (Last(g) is not { } s || s["perf"]?["card"]?.GetValue<string>() is not { Length: > 0 } ran || !Built.IsMatch(ran)) return null;
        if (Settings.Str("gpuPref:" + g.Id) is { Length: > 0 } fixedAt && string.CompareOrdinal(s["at"]!.GetValue<string>(), fixedAt) < 0) return null;
        var have = ((Pc.Details(null)["gpus"] as JsonArray) ?? new()).Where(x => x?["name"]?.GetValue<string>() is { } n && !Built.IsMatch(n)).OrderByDescending(x => x?["vramGB"]?.GetValue<double?>() ?? 0).FirstOrDefault()?["name"]?.GetValue<string>();
        return have == null ? null : new JsonObject { ["ran"] = ran, ["have"] = have };
    }
    // Windows' own per-game choice (Settings, Display, Graphics: "High performance"), kept for this Windows user; no administrator rights
    public static (int code, string msg) PreferCard(GameDef g)
    {
        var (dir, _) = Check.Install(g); if (dir == null) return (404, $"{g.Name} was not found on this PC.");
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences");
            foreach (var e in g.Exes)
            {
                var exe = Path.Combine(dir, e); if (!File.Exists(exe)) continue;
                var old = Regex.Replace(k.GetValue(exe) as string ?? "", @"GpuPreference=\d+;?", "");      // (what else Windows keeps there stays)
                k.SetValue(exe, old + "GpuPreference=2;");
            }
            Settings.SetStr("gpuPref:" + g.Id, DateTime.UtcNow.ToString("o")); Store.Changed(); Log.Write($"{g.Name}: the fast graphics card chosen in Windows");
            return (200, $"Windows now runs {g.Name} on your fast graphics card. Restart the game if it is open.");
        }
        catch (Exception e) { Log.Write("graphics choice: " + e.Message); return (500, "Windows did not take the change."); }
    }

    // ---- what callouts.io put in last ("Optimize for my PC", or a single change), so sessions before and after it can be compared
    public static bool SetMark(GameDef g, string by, string ver)
    {
        if (!Regex.IsMatch(by, "^(optimize|settings|step)$") || !Regex.IsMatch(ver, "^[a-z0-9.]{0,12}$")) return false;
        Settings.SetStr("mark:" + g.Id, new JsonObject { ["at"] = DateTime.UtcNow.ToString("o"), ["by"] = by, ["v"] = ver }.ToJsonString()); Store.Changed(); return true;
    }
    public static JsonObject? Mark(GameDef g) { try { return Settings.Str("mark:" + g.Id) is { Length: > 0 } s ? JsonNode.Parse(s) as JsonObject : null; } catch { return null; } }

    // ---- the graphics settings in use, from the game's own files: only the names listed in Games.cs, never a whole file
    public static JsonObject? Snapshot(GameDef g)
    {
        if (g.Snap == null) return null; var o = new JsonObject();
        string text(string name) { var f = g.File(name); var b = f == null ? null : Store.Read(g, f); return b == null ? "" : b.Length > 1 && b[0] == 0xFF && b[1] == 0xFE ? Encoding.Unicode.GetString(b, 2, b.Length - 2) : Encoding.UTF8.GetString(b); }
        static string cut(string s) => s.Length > 40 ? s[..40] : s;
        try
        {
            void ini(string file, string[] keys, string pre)
            {
                if (keys.Length == 0) return; var want = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                foreach (var l in text(file).Split('\n')) { var e = l.IndexOf('='); if (e <= 0) continue; var k = l[..e].Trim(); if (want.TryGetValue(k, out var name)) o[pre + name] = cut(l[(e + 1)..].Trim()); }
            }
            ini("GameUserSettings.ini", g.Snap.Gus, ""); ini("Engine.ini", g.Snap.Engine, "+");
            var sf = g.File("GlobalUserSettings.sav");
            if (sf != null && g.Snap.Sav.Length > 0 && Store.Read(g, sf) is { } b && SavJson(b) is { } j)
                foreach (var k in g.Snap.Sav)
                {
                    var v = j[k]; if (v == null) continue;
                    o[k] = v is JsonObject c ? cut(c["valueName"]?.ToString() ?? c["newValue"]?.ToString() ?? "") : cut(v.ToJsonString());
                }
        }
        catch (Exception e) { Log.Write("settings read: " + e.Message); }
        return o.Count > 0 ? o : null;
    }
    // the menu's values are JSON inside the save: { ... } after "SettingsData", as UTF-8 or UTF-16
    static JsonObject? SavJson(byte[] b)
    {
        var i = b.AsSpan().IndexOf(Encoding.ASCII.GetBytes("SettingsData\0")); if (i < 0) return null;
        var j = b.AsSpan(i).IndexOf((byte)'{'); if (j < 0 || j > 200) return null; j += i; if (j < 4) return null;
        var len = BitConverter.ToInt32(b, j - 4); var bytes = len < 0 ? -len * 2 : len; if (bytes <= 2 || j + (long)bytes > b.Length) return null;
        var s = len < 0 ? Encoding.Unicode.GetString(b, j, bytes - 2) : Encoding.UTF8.GetString(b, j, bytes - 1);
        try { return JsonNode.Parse(s) as JsonObject; } catch { return null; }
    }

    // ---- Windows' performance counters
    sealed class Meter : IDisposable
    {
        readonly GameDef g; IntPtr q, cGpu, cMem, cCpu; string luid = ""; Card? card;
        readonly List<double> gpu = new(), game = new(), mem = new(), cpu = new(), core = new(); double ramMin = double.MaxValue; int seen;
        Frames.Meter? fm; bool wasFront; readonly List<double> fps = new(), low = new(); int hitch, shown; double shownMs;
        public Meter(GameDef g)
        {
            this.g = g; if (PdhOpenQueryW(null, IntPtr.Zero, out q) != 0) throw new Exception("performance counters are not available");
            PdhAddEnglishCounterW(q, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out cGpu);
            PdhAddEnglishCounterW(q, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out cMem);
            PdhAddEnglishCounterW(q, @"\Processor Information(*)\% Processor Time", IntPtr.Zero, out cCpu);
            PdhCollectQueryData(q);                                        // (rates need two readings)
        }
        public void Sample(bool any)
        {
            ahead = false; nFps = nLow = nGpu = nCpu = nMem = null;
            if (PdhCollectQueryData(q) != 0) return; seen++;
            var pids = new HashSet<string>(); foreach (var n in g.Processes) foreach (var p in Procs.Of(n)) pids.Add(p.ToString());
            if (pids.Count == 0) return;
            GetWindowThreadProcessId(GetForegroundWindow(), out var front); var inFront = pids.Contains(front.ToString()); if (any && !inFront) { inFront = true; front = uint.Parse(pids.First()); }
            // the pictures since the last look, when the game was in front both times
            if (inFront && fm?.Pid != (int)front) { fm?.Dispose(); fm = Frames.Meter.Open((int)front); wasFront = false; }
            if (fm != null) { var f = fm.Cut(); if (inFront && wasFront) Pictures(f); }
            wasFront = inFront; if (!inFront) return; ahead = true;
            // the busiest 3D engine the game draws on: how busy it is in all, and with the game alone
            var all = new Dictionary<string, double>(); var own = new Dictionary<string, double>();
            foreach (var (name, v) in Read(cGpu))
            {
                var m = Regex.Match(name, @"^pid_(\d+)_(luid_\w+?_\w+?_phys_\d+)_eng_(\d+)_engtype_3D$", RegexOptions.IgnoreCase); if (!m.Success) continue;
                var key = m.Groups[2].Value + "|" + m.Groups[3].Value; all[key] = all.GetValueOrDefault(key) + v; if (pids.Contains(m.Groups[1].Value)) own[key] = own.GetValueOrDefault(key) + v;
            }
            if (own.Count > 0)
            {
                var top = own.OrderByDescending(x => x.Value).First(); var l = top.Key.Split('|')[0];
                if (l != luid && (top.Value > 5 || luid.Length == 0)) { luid = l; card = Card.Of(l); }
                nGpu = Math.Min(100, all[top.Key]); gpu.Add(nGpu.Value); game.Add(Math.Min(100, top.Value));
            }
            if (luid.Length > 0) foreach (var (name, v) in Read(cMem)) if (string.Equals(name, luid, StringComparison.OrdinalIgnoreCase)) { nMem = v / 1073741824.0; mem.Add(nMem.Value); }
            double tot = -1, max = -1; foreach (var (name, v) in Read(cCpu)) { if (name == "_Total") tot = v; else if (!name.EndsWith("_Total")) max = Math.Max(max, v); }
            if (tot >= 0) { cpu.Add(tot); nCpu = tot; } if (max >= 0) core.Add(max);
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() }; if (GlobalMemoryStatusEx(ref ms)) ramMin = Math.Min(ramMin, ms.ullAvailPhys / 1073741824.0);
        }
        // One look's pictures (5 seconds): how many a second, and the rate the slowest 1 in 100 came at. Under 5 a second is loading, not playing.
        // A hitch: a picture that took over 100 ms and four times as long as usual then.
        void Pictures(List<float> ms)
        {
            double sum = 0; foreach (var x in ms) sum += x; if (ms.Count < 10 || sum <= 0 || ms.Count / sum * 1000 < 5) return;
            ms.Sort(); var mid = ms[ms.Count / 2]; fps.Add(ms.Count / sum * 1000); low.Add(1000 / ms[(int)Math.Min(ms.Count - 1, Math.Floor(ms.Count * .99))]); nFps = fps[^1]; nLow = low[^1];
            foreach (var x in ms) if (x > 100 && x > mid * 4) hitch++; shown += ms.Count; shownMs += sum;
        }
        // this moment, for the live view: the last look's numbers
        bool ahead; double? nFps, nLow, nGpu, nCpu, nMem;
        public JsonObject Now((double? ms, double? lost, double? router, double? down, double? up)? net)
        {
            JsonNode? n(double? v, int d = 0) => v == null ? null : JsonValue.Create(Math.Round(v.Value, d));
            return new JsonObject { ["at"] = DateTime.UtcNow.ToString("o"), ["front"] = ahead, ["fps"] = n(nFps), ["low"] = n(nLow), ["gpu"] = n(nGpu), ["cpu"] = n(nCpu), ["vram"] = n(nMem, 1), ["vramGB"] = card == null || card.GB < 2 ? null : n(card.GB, 1), ["card"] = card?.Name,
                ["ms"] = n(net?.ms, 0), ["lost"] = n(net?.lost, 1), ["router"] = n(net?.router, 1), ["down"] = n(net?.down, 1), ["up"] = n(net?.up, 1) };
        }
        // a row a minute, of the looks with the game in front
        long minute = -1; readonly List<double?[]> looks = new();
        public JsonArray? Minute(DateTime from, (double? ms, double? lost, double? router, double? down, double? up)? net, bool any)
        {
            var m = (long)((DateTime.UtcNow - from).TotalMinutes * (any ? 12 : 1)); JsonArray? row = null; if (minute < 0) minute = m;
            if (m != minute)
            {
                if (looks.Count > 0)
                {
                    JsonNode? mid(int i, int d = 0) { var l = looks.Where(x => x[i] != null).Select(x => x[i]!.Value).ToList(); return l.Count == 0 ? null : JsonValue.Create(Math.Round(i == 6 ? l.Average() : At(l, .5), d)); }
                    row = new JsonArray(JsonValue.Create(any ? Math.Round(minute / 12.0, 2) : minute), mid(0), mid(1), mid(2), mid(3), mid(4, 1), mid(5), mid(6, 1));
                }
                looks.Clear(); minute = m;
            }
            if (ahead) looks.Add(new[] { nFps, nLow, nGpu, nCpu, nMem, net?.ms, net?.lost });
            return row;
        }
        static double At(List<double> l, double p) { var s = l.OrderBy(x => x).ToList(); return s[(int)Math.Min(s.Count - 1, Math.Floor(p * s.Count))]; }
        public JsonObject? Summary()
        {
            if (cpu.Count < (Any ? 3 : 24)) return null;                   // (under two minutes in front: too little to say anything)
            var o = new JsonObject { ["n"] = cpu.Count };
            double g50 = -1, memShare = 0;
            if (gpu.Count >= cpu.Count / 2) { g50 = At(gpu, .5); o["gpu"] = Math.Round(g50); o["gpuHigh"] = Math.Round(At(gpu, .95)); o["gpuGame"] = Math.Round(At(game, .5)); }
            if (mem.Count > 0) { o["vram"] = Math.Round(At(mem, .5), 1); o["vramHigh"] = Math.Round(At(mem, .95), 1); }
            if (card != null && card.Name.Length > 0) { o["card"] = card.Name; if (card.GB >= 2 /* (the processor's own graphics set aside next to none: "full" says nothing there) */) { o["vramGB"] = Math.Round(card.GB, 1); if (mem.Count > 0) memShare = At(mem, .5) / card.GB; } }
            o["cpu"] = Math.Round(At(cpu, .5)); o["cpuHigh"] = Math.Round(At(cpu, .95)); var c50 = core.Count > 0 ? At(core, .5) : 0; o["core"] = Math.Round(c50);
            if (ramMin < double.MaxValue) o["ramFree"] = Math.Round(ramMin, 1);
            if (fps.Count >= (Any ? 3 : 12)) { o["fps"] = Math.Round(At(fps, .5)); o["fpsLow"] = Math.Round(At(low, .5)); o["hitch"] = Math.Round(hitch / (shownMs / 600000), 1); }      // (hitches in 10 minutes)
            // what was full most of the time: the video memory, the graphics card, one processor core; else nothing (a frame limit, V-Sync, the server)
            o["full"] = memShare >= .95 ? "vram" : g50 >= 93 ? "gpu" : c50 >= 88 || At(cpu, .5) >= 85 ? "cpu" : g50 < 0 ? "" : "none";
            return o;
        }
        static List<(string name, double v)> Read(IntPtr c)
        {
            var r = new List<(string, double)>(); if (c == IntPtr.Zero) return r; uint size = 0, n = 0;
            const uint FMT = 0x200 /* double */ | 0x8000 /* not cut at 100 */;
            if (PdhGetFormattedCounterArrayW(c, FMT, ref size, ref n, IntPtr.Zero) != 0x800007D2 /* more data */ || size == 0) return r;
            var buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArrayW(c, FMT, ref size, ref n, buf) != 0) return r;
                for (var i = 0; i < n; i++) { var p = buf + i * 24; if ((uint)Marshal.ReadInt32(p + 8) > 1) continue; r.Add((Marshal.PtrToStringUni(Marshal.ReadIntPtr(p)) ?? "", BitConverter.Int64BitsToDouble(Marshal.ReadInt64(p + 16)))); }
            }
            finally { Marshal.FreeHGlobal(buf); }
            return r;
        }
        public void Dispose() { fm?.Dispose(); fm = null; if (q != IntPtr.Zero) { PdhCloseQuery(q); q = IntPtr.Zero; } }
    }

    // the graphics card a counter names by its number (LUID): its name and memory, from Windows' display kernel (no rights needed)
    sealed record Card(string Name, double GB)
    {
        public static Card? Of(string luid)
        {
            var m = Regex.Match(luid, @"^luid_0x([0-9a-f]+)_0x([0-9a-f]+)", RegexOptions.IgnoreCase); if (!m.Success) return null;
            var a = new OPENLUID { High = Convert.ToInt32(m.Groups[1].Value, 16), Low = Convert.ToUInt32(m.Groups[2].Value, 16) }; if (D3DKMTOpenAdapterFromLuid(ref a) != 0) return null;
            var buf = Marshal.AllocHGlobal(2080);
            try
            {
                for (var i = 0; i < 2080; i += 8) Marshal.WriteInt64(buf + i, 0);
                var q = new QUERYINFO { Adapter = a.Handle, Type = 8 /* adapter registry info */, Data = buf, Size = 2080 }; var name = D3DKMTQueryAdapterInfo(ref q) == 0 ? Marshal.PtrToStringUni(buf) ?? "" : "";
                q = new QUERYINFO { Adapter = a.Handle, Type = 3 /* memory sizes */, Data = buf, Size = 24 }; var gb = D3DKMTQueryAdapterInfo(ref q) == 0 ? Marshal.ReadInt64(buf) / 1073741824.0 : 0;
                return new Card(name.Length > 80 ? name[..80] : name, gb);
            }
            finally { Marshal.FreeHGlobal(buf); var c = a.Handle; D3DKMTCloseAdapter(ref c); }
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct OPENLUID { public uint Low; public int High; public uint Handle; }
    [StructLayout(LayoutKind.Sequential)] struct QUERYINFO { public uint Adapter; public int Type; public IntPtr Data; public uint Size; }
    [StructLayout(LayoutKind.Sequential)] struct MEMORYSTATUSEX { public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr q);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterArrayW(IntPtr c, uint fmt, ref uint size, ref uint count, IntPtr buf);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr q);
    [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OPENLUID a);
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QUERYINFO q);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint handle);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
}
