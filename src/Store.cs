using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// The files themselves: reading, writing (only while the game is closed), every version kept, and noticing changes.
//
// History: each file's versions live in %LOCALAPPDATA%\Callouts Helper\history\<game>\<file>\, one file per version named
// <time>_<who>_<sha12>.bin, newest last. A version is kept whenever the content is new: seen on disk (the game changed it),
// written for the site, or put back from an earlier one. So the version before any change is always there to go back to.
public static class Store
{
    const int KeepPerFile = 100;
    static readonly object Gate = new();
    static long rev;                                                   // goes up whenever anything the page shows changes
    static readonly Dictionary<string, bool> running = new();
    static readonly List<FileSystemWatcher> watchers = new();
    static readonly System.Threading.Timer[] timers = new System.Threading.Timer[1];
    static readonly Dictionary<string, DateTime> settleAt = new();     // file key -> when to look at it after a change

    public static long Rev => Interlocked.Read(ref rev);
    public static event Action<string, bool>? Notice;                  // a sentence for the player, and whether they must act (then the tray shows it)

    public static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static string Key(GameDef g, FileDef f) => g.Id + "/" + f.Name;
    static string HistDir(GameDef g, FileDef f) => Path.Combine(App.DataDir, "history", g.Id, f.Name);
    static string PendDir => Path.Combine(App.DataDir, "pending");
    static string PendPath(GameDef g, FileDef f) => Path.Combine(PendDir, g.Id + "__" + f.Name);

    public static void Changed() => Bump();
    // (a restart: the game has just closed; the running flag is brought up to date first, the tick may not have seen it yet)
    public static void ApplyPendingNow(GameDef g) { lock (Gate) running[g.Id] = g.Running(); Bump(); ApplyPending(g); }
    static void Bump() { Interlocked.Increment(ref rev); lock (waiters) { foreach (var w in waiters) w.TrySetResult(true); waiters.Clear(); } }
    static readonly List<TaskCompletionSource<bool>> waiters = new();

    // Waits until something changes (or the time is up); used by the page to follow the files without asking over and over.
    public static async Task<long> Wait(long since, TimeSpan max)
    {
        if (Rev != since) return Rev;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (waiters) waiters.Add(tcs);
        if (Rev != since) return Rev;
        await Task.WhenAny(tcs.Task, Task.Delay(max));
        lock (waiters) waiters.Remove(tcs);
        return Rev;
    }

    public static void Start()
    {
        foreach (var g in Games.All)
        {
            running[g.Id] = g.Running(); if (running[g.Id]) Sessions.Begin(g);
            foreach (var f in g.Files) TryKeep(g, f, "found");
            if (!Directory.Exists(g.Root)) continue;
            var w = new FileSystemWatcher(g.Root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime };
            void On(string? path)
            {
                if (path == null) return;
                foreach (var f in g.Files)
                    if (string.Equals(Path.GetFileName(path), f.Name, StringComparison.OrdinalIgnoreCase))
                        lock (settleAt) settleAt[Key(g, f)] = DateTime.UtcNow.AddMilliseconds(700);   // (the game may write it in pieces)
            }
            w.Changed += (_, e) => On(e.FullPath); w.Created += (_, e) => On(e.FullPath); w.Deleted += (_, e) => On(e.FullPath);
            w.Renamed += (_, e) => { On(e.FullPath); On(e.OldFullPath); };
            w.EnableRaisingEvents = true; watchers.Add(w);
        }
        timers[0] = new System.Threading.Timer(_ => Tick(), null, 1000, 1000);
    }

    static int tickN;
    static void Tick()
    {
        try
        {
            // files that changed and have settled
            List<string> due;
            lock (settleAt) { due = settleAt.Where(kv => kv.Value <= DateTime.UtcNow).Select(kv => kv.Key).ToList(); foreach (var k in due) settleAt.Remove(k); }
            foreach (var k in due)
            {
                var parts = k.Split('/'); var g = Games.Get(parts[0]); var f = g?.File(parts[1]);
                if (g != null && f != null) { TryKeep(g, f, "game"); Bump(); }
            }
            // every 3 seconds: is the game running? (and writes that wait for it to close)
            if (++tickN % 3 != 0) return;
            foreach (var g in Games.All)
            {
                var now = g.Running(); bool was;
                lock (Gate) { was = running.TryGetValue(g.Id, out var r) && r; running[g.Id] = now; }
                if (now != was) { Bump(); if (now) Sessions.Begin(g); else Sessions.End(g); if (!now) { closedAt[g.Id] = DateTime.UtcNow; var cg = g; _ = Task.Delay(6000).ContinueWith(_ => Check.CrashWatch(cg)); } }
                if (!now && closedAt.TryGetValue(g.Id, out var at) && DateTime.UtcNow - at > TimeSpan.FromSeconds(4)) { closedAt.Remove(g.Id); ApplyPending(g); }
                else if (!now && !closedAt.ContainsKey(g.Id) && tickN % 30 == 0) ApplyPending(g);     // (pending from before a restart)
            }
        }
        catch (Exception e) { Log.Write("tick: " + e.Message); }
    }
    static readonly Dictionary<string, DateTime> closedAt = new();

    public static bool IsRunning(GameDef g) { lock (Gate) return running.TryGetValue(g.Id, out var r) && r; }

    static byte[]? ReadNow(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
            catch (IOException) { Thread.Sleep(150); }                  // (the game has it open for a moment)
        }
        return null;
    }

    public static byte[]? Read(GameDef g, FileDef f) => ReadNow(g.PathOf(f));

    // the versions kept, oldest first: (id, time, who, sha12, size)
    public sealed record Version(string Id, DateTime At, string Who, string Sha12, long Size);
    public static List<Version> History(GameDef g, FileDef f)
    {
        var d = HistDir(g, f); var o = new List<Version>();
        if (!Directory.Exists(d)) return o;
        foreach (var p in Directory.GetFiles(d, "*.bin"))
        {
            var n = Path.GetFileNameWithoutExtension(p).Split('_');
            if (n.Length != 3 || !DateTime.TryParseExact(n[0], "yyyyMMdd-HHmmss-fff", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at)) continue;
            o.Add(new Version(Path.GetFileNameWithoutExtension(p), at, n[1], n[2], new FileInfo(p).Length));
        }
        return o.OrderBy(v => v.Id, StringComparer.Ordinal).ToList();
    }

    // keep the file's content as a version if it is not the newest one kept already
    static void TryKeep(GameDef g, FileDef f, string who)
    {
        try { var b = Read(g, f); if (b != null) Keep(g, f, b, who); } catch (Exception e) { Log.Write("keep: " + e.Message); }
    }
    static void Keep(GameDef g, FileDef f, byte[] b, string who)
    {
        lock (Gate)
        {
            var sha = Sha(b)[..12]; var h = History(g, f);
            if (h.Count > 0 && h[^1].Sha12 == sha) return;
            var d = HistDir(g, f); Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Combine(d, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{who}_{sha}.bin"), b);
            for (var i = 0; i < h.Count + 1 - KeepPerFile; i++) try { File.Delete(Path.Combine(d, h[i].Id + ".bin")); } catch { }
        }
    }
    public static byte[]? VersionBytes(GameDef g, FileDef f, string id)
    {
        if (id.Length > 80 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..")) return null;
        var p = Path.Combine(HistDir(g, f), id + ".bin"); return File.Exists(p) ? File.ReadAllBytes(p) : null;
    }

    public enum Put { Written, Waiting, Changed, Bad }
    // Writes the file for the site. base: the SHA-256 of the file the page made this from ("none": there was none), so a file
    // the game changed in the meantime is not overwritten with an older one made from it. While the game runs the write waits
    // (the game would put its own copy back when it closes) and is done once the game has closed.
    public static (Put, string) Write(GameDef g, FileDef f, byte[] b, string baseSha, string who = "callouts.io")
    {
        var bad = Games.Check(f, b); if (bad != null) return (Put.Bad, bad);
        lock (Gate)
        {
            var cur = Read(g, f); var curSha = cur == null ? "none" : Sha(cur);
            if (baseSha != "any" && baseSha != curSha) return (Put.Changed, "The game's file changed after the page read it. Read it again, then put it in again.");
            if (IsRunning(g))
            {
                Directory.CreateDirectory(PendDir);
                File.WriteAllBytes(PendPath(g, f), b); File.WriteAllText(PendPath(g, f) + ".base", curSha + "\n" + who);
                Bump(); return (Put.Waiting, $"Close {g.Name} to finish: it is done as soon as the game is closed.");
            }
            WriteNow(g, f, b, cur, who); return (Put.Written, "");
        }
    }
    static void WriteNow(GameDef g, FileDef f, byte[] b, byte[]? cur, string who)
    {
        if (cur != null) Keep(g, f, cur, "before");
        var path = g.PathOf(f); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".callouts-tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) { fs.Write(b); fs.Flush(true); }
        File.Move(tmp, path, true);
        Keep(g, f, b, who);
        Log.Write($"wrote {g.Id}/{f.Name} ({b.Length} bytes, {who})");
        Bump();
    }

    public static string? PendingOf(GameDef g, FileDef f) => File.Exists(PendPath(g, f)) ? (File.ReadAllText(PendPath(g, f) + ".base").Split('\n') is { Length: 2 } p ? p[1] : "callouts.io") : null;
    public static void CancelPending(GameDef g, FileDef f)
    {
        lock (Gate) { try { File.Delete(PendPath(g, f)); File.Delete(PendPath(g, f) + ".base"); } catch { } }
        Bump();
    }
    static void ApplyPending(GameDef g)
    {
        foreach (var f in g.Files)
        {
            var p = PendPath(g, f); if (!File.Exists(p)) continue;
            lock (Gate)
            {
                if (IsRunning(g)) return;
                try
                {
                    var b = File.ReadAllBytes(p); var meta = File.ReadAllText(p + ".base").Split('\n'); var baseSha = meta[0]; var who = meta.Length > 1 ? meta[1] : "callouts.io";
                    var cur = Read(g, f); var curSha = cur == null ? "none" : Sha(cur);
                    File.Delete(p); File.Delete(p + ".base");
                    if (baseSha != "any" && baseSha != curSha) { Notice?.Invoke($"{g.Name} changed {f.Name} while it was open, so the change from callouts.io was not made. Put it in again on callouts.io.", true); Bump(); continue; }
                    WriteNow(g, f, b, cur, who);
                    Notice?.Invoke(f.Name.StartsWith("Loadout", StringComparison.OrdinalIgnoreCase) ? $"Your loadout is in {g.Name} now." : $"{f.Name} is changed in {g.Name} now.", false);
                }
                catch (Exception e) { Log.Write("pending: " + e.Message); }
            }
        }
    }

    // put an earlier version back (the one there now is kept first)
    public static (Put, string) Restore(GameDef g, FileDef f, string id)
    {
        var b = VersionBytes(g, f, id); if (b == null) return (Put.Bad, "That version is not kept any more.");
        return Write(g, f, b, "any", "restored");
    }

    public static JsonObject Describe(GameDef g)
    {
        var files = new JsonArray();
        foreach (var f in g.Files)
        {
            var path = g.PathOf(f); var fi = new FileInfo(path); var b = fi.Exists ? ReadNow(path) : null;
            files.Add((JsonNode)new JsonObject
            {
                ["name"] = f.Name, ["kind"] = f.Kind, ["exists"] = b != null, ["size"] = b?.Length ?? 0,
                ["modified"] = fi.Exists ? fi.LastWriteTimeUtc.ToString("o") : null, ["sha"] = b == null ? "none" : Sha(b),
                ["pending"] = PendingOf(g, f) != null, ["versions"] = History(g, f).Count,
            });
        }
        return new JsonObject { ["id"] = g.Id, ["name"] = g.Name, ["running"] = IsRunning(g), ["play"] = Play.StateOf(g), ["steamApp"] = g.SteamApp, ["found"] = g.Found(), ["checks"] = new JsonObject { ["eac"] = g.AntiCheat == "eac", ["log"] = g.LogFile != null, ["crashes"] = g.CrashDir != null, ["netlog"] = g.File("Engine.ini") != null }, ["files"] = files };
    }
}
