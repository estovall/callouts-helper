using System.Text.RegularExpressions;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace CalloutsHelper;

// "Check my game" and its fixes (version 0.5.0, asked for by callouts.io's owner on 21 December 2026).
//
// The check compares the game's folder with the list of every file that Steam build installs. callouts.io makes that list on
// its build machine from a real Steam download (tools/game-files.mjs) and signs it with the same key as the helper's updates,
// so the helper only trusts a list made there. It finds:
//   - files the game does not have (ReShade, dxgi.dll / d3d12.dll "boost" packs, mods): Steam's own file check leaves these;
//   - missing files and files of the wrong size (and, in the full check, the wrong contents);
//   - whether Easy Anti-Cheat is set up for the game.
// The fixes, each one only when the player presses it on the page and only while the game is closed:
//   - set aside: moves the extra files out of the game's folder into the helper's own folder (never deletes); undo puts them back;
//   - Steam's "Verify integrity of game files" (steam://validate), which puts back missing and changed files;
//   - anti-cheat repair: runs the game's own EasyAntiCheat_EOS_Setup.exe (repair, then install for the game's product id), after
//     checking that program is the one in the signed list. Windows asks the player for administrator rights once;
//   - empties the graphics drivers' shader caches (they are rebuilt by the driver), first fix for a game drawing nothing;
//   - shows the game's own log, so the player can copy it for whoever helps them. Nothing is sent anywhere by the helper.
public static class Check
{
    const string ListUrl = "https://callouts.io/data/helper/";             // <game>/<build>.json and .json.sig
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(2) };
    static Check() { http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CalloutsHelper", App.Version)); }

    // ---- where the game is installed (Steam's libraries) ----
    // CALLOUTS_HELPER_INSTALL_<GAME>: a test folder in place of the game's (used only when building and testing the helper)
    public static (string? dir, long build) Install(GameDef g)
    {
        var t = Environment.GetEnvironmentVariable("CALLOUTS_HELPER_INSTALL_" + g.Id.ToUpperInvariant());
        if (t is { Length: > 0 }) return (Directory.Exists(t) ? t : null, BuildOf(Path.Combine(t, "steamapps", $"appmanifest_{g.SteamApp}.acf")));
        foreach (var lib in Libraries())
        {
            var acf = Path.Combine(lib, "steamapps", $"appmanifest_{g.SteamApp}.acf"); if (!File.Exists(acf)) continue;
            var txt = File.ReadAllText(acf); var m = System.Text.RegularExpressions.Regex.Match(txt, "\"installdir\"\\s+\"([^\"]+)\"");
            if (!m.Success) continue;
            var dir = Path.Combine(lib, "steamapps", "common", m.Groups[1].Value);
            if (Directory.Exists(dir)) return (dir, BuildOf(acf));
        }
        return (null, 0);
    }
    static long BuildOf(string acf) { try { var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(acf), "\"buildid\"\\s+\"(\\d+)\""); return m.Success ? long.Parse(m.Groups[1].Value) : 0; } catch { return 0; } }
    static IEnumerable<string> Libraries()
    {
        var steam = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string)?.Replace('/', '\\')
                 ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
        if (string.IsNullOrEmpty(steam)) yield break;
        yield return steam;
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf"); string txt;
        try { txt = File.ReadAllText(vdf); } catch { yield break; }
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\""))
        {
            var p = m.Groups[1].Value.Replace("\\\\", "\\");
            if (!string.Equals(Path.GetFullPath(p).TrimEnd('\\'), Path.GetFullPath(steam).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) yield return p;
        }
    }

    // ---- the signed list of the game's files ----
    sealed record Listed(string P, long S, string H);
    static async Task<(Dictionary<string, Listed>? files, string? why)> List(GameDef g, long build)
    {
        var dir = Path.Combine(App.DataDir, "gamefiles", g.Id); Directory.CreateDirectory(dir);
        var jf = Path.Combine(dir, $"{build}.json"); var sf = jf + ".sig";
        byte[]? list = null; string? sig = null;
        if (File.Exists(jf) && File.Exists(sf)) { list = File.ReadAllBytes(jf); sig = File.ReadAllText(sf); if (!Updater.Verify(list, sig)) list = null; }
        // (0.14.0: a kept list is asked for again once it is 12 hours old, since a list can be corrected: until 22 December 2026 one
        // named a file that was never the game's, and every helper that had it went on saying it was missing. No answer: the kept one.)
        if (list != null && DateTime.UtcNow - File.GetLastWriteTimeUtc(jf) > TimeSpan.FromHours(12))
        {
            try
            {
                var nl = await http.GetByteArrayAsync($"{ListUrl}{g.Id}/{build}.json"); var ns = await http.GetStringAsync($"{ListUrl}{g.Id}/{build}.json.sig");
                if (Updater.Verify(nl, ns)) { if (!nl.AsSpan().SequenceEqual(list)) Log.Write($"check: the list of build {build} was corrected"); list = nl; sig = ns; File.WriteAllBytes(jf, nl); File.WriteAllText(sf, ns); }
            }
            catch (Exception e) { Log.Write("check: list again: " + e.Message); }
        }
        if (list == null)
        {
            try
            {
                var r = await http.GetAsync($"{ListUrl}{g.Id}/{build}.json");
                if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return (null, "nolist");
                r.EnsureSuccessStatusCode(); list = await r.Content.ReadAsByteArrayAsync();
                sig = await http.GetStringAsync($"{ListUrl}{g.Id}/{build}.json.sig");
            }
            catch (Exception e) { Log.Write("check: list: " + e.Message); return (null, "offline"); }
            if (!Updater.Verify(list, sig!)) { Log.Write("check: the list's signature is wrong"); return (null, "badlist"); }
            File.WriteAllBytes(jf, list); File.WriteAllText(sf, sig!);
        }
        var o = JsonNode.Parse(list)!;
        if (o["app"]?.GetValue<long>() != g.SteamApp || o["build"]?.GetValue<long>() != build) return (null, "badlist");
        var d = new Dictionary<string, Listed>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in (JsonArray)o["files"]!) { var e = new Listed(f!["p"]!.GetValue<string>(), f["s"]!.GetValue<long>(), f["h"]!.GetValue<string>()); d[e.P] = e; }
        return (d, null);
    }

    // ---- the check, run in the background; the page asks how far it is ----
    static readonly object Gate = new();
    static readonly Dictionary<string, JsonObject> state = new();         // game id -> {running, done, total, result}
    public static JsonObject StateOf(GameDef g) { lock (Gate) return state.TryGetValue(g.Id, out var s) ? (JsonObject)s.DeepClone() : new JsonObject { ["running"] = false }; }
    static void Put(GameDef g, Action<JsonObject> f) { lock (Gate) { if (!state.TryGetValue(g.Id, out var s)) state[g.Id] = s = new JsonObject(); f(s); } }

    public static bool Start(GameDef g, bool full)
    {
        lock (Gate) { if (state.TryGetValue(g.Id, out var s) && s["running"]?.GetValue<bool>() == true) return false; state[g.Id] = new JsonObject { ["running"] = true, ["full"] = full, ["done"] = 0, ["total"] = 0 }; }
        _ = Task.Run(async () =>
        {
            JsonObject res;
            try { res = await Run(g, full); }
            catch (Exception e) { Log.Write("check: " + e.Message); res = new JsonObject { ["error"] = "The check stopped: " + e.Message }; }
            Put(g, s => { s["running"] = false; s["result"] = res; s["at"] = DateTime.UtcNow.ToString("o"); });
            Store.Changed();
        });
        return true;
    }

    // Files a game's folder gets that are not the game's but are harmless, never reported: Steam's and Windows' own.
    static bool Harmless(string rel) => rel.StartsWith("_CommonRedist/", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(rel, "^[^/]+/Saved/", RegexOptions.IgnoreCase) || rel.EndsWith("steam_autocloud.vdf", StringComparison.OrdinalIgnoreCase) || rel.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || rel.EndsWith("/desktop.ini", StringComparison.OrdinalIgnoreCase) || rel.EndsWith("Thumbs.db", StringComparison.OrdinalIgnoreCase);
    // Kinds of extra file that load into the game or change it (the ones that trouble the anti-cheat and cause crashes)
    static bool Risky(string rel) { var x = Path.GetExtension(rel).ToLowerInvariant(); return x is ".dll" or ".asi" or ".exe" or ".pak" or ".ucas" or ".utoc" or ".sig" or ".ini" or ".fx" or ".fxh" or ".addon64" or ".addon"; }

    static async Task<JsonObject> Run(GameDef g, bool full)
    {
        var (dir, build) = Install(g);
        var res = new JsonObject { ["game"] = g.Id, ["full"] = full, ["running"] = Store.IsRunning(g) };
        if (dir == null) { res["found"] = false; return res; }
        res["found"] = true; res["folder"] = dir; res["build"] = build;
        if (g.AntiCheat == "eac") res["eac"] = Eac(g, dir);
        res["pc"] = Pc.Details(dir); res["firewall"] = Pc.Firewall(g, dir); res["beside"] = Pc.Beside();      // (0.6.0)
        var (list, why) = build > 0 ? await List(g, build) : (null, "nobuild");
        if (list == null) { res["list"] = why; return res; }
        res["list"] = "ok";

        var extra = new JsonArray(); var missing = new JsonArray(); var wrong = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }).ToList();
        long total = full ? list.Values.Sum(f => f.S) : list.Values.Where(Small).Sum(f => f.S), done = 0;
        Put(g, s => { s["total"] = total; s["done"] = 0; });
        foreach (var full_ in all)
        {
            var rel = Path.GetRelativePath(dir, full_).Replace('\\', '/');
            if (rel.StartsWith("steamapps/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!list.TryGetValue(rel, out var e)) { if (!Harmless(rel) && !g.Ignore.Any(p => Regex.IsMatch(rel, p, RegexOptions.IgnoreCase))) extra.Add((JsonNode)new JsonObject { ["p"] = rel, ["s"] = new FileInfo(full_).Length, ["risky"] = Risky(rel) }); continue; }
            seen.Add(rel);
            long size; try { size = new FileInfo(full_).Length; } catch { size = -1; }
            if (size != e.S) { wrong.Add((JsonNode)new JsonObject { ["p"] = rel, ["why"] = "size" }); continue; }
            if (full || Small(e))
            {
                string h; try { h = await Sha(full_, n => { done += n; Put(g, s => s["done"] = done); }); } catch { wrong.Add((JsonNode)new JsonObject { ["p"] = rel, ["why"] = "read" }); continue; }
                if (!string.Equals(h, e.H, StringComparison.OrdinalIgnoreCase)) wrong.Add((JsonNode)new JsonObject { ["p"] = rel, ["why"] = "content" });
            }
        }
        foreach (var e in list.Values) if (!seen.Contains(e.P) && !Harmless(e.P) && !wrong.Any(w => w!["p"]!.GetValue<string>() == e.P)) missing.Add((JsonNode)new JsonObject { ["p"] = e.P, ["s"] = e.S });
        res["files"] = list.Count; res["extra"] = extra; res["missing"] = missing; res["wrong"] = wrong;
        return res;
    }
    // In the quick check, the game's program files and small files are read in full; the big data files only by size.
    static bool Small(Listed f) { var x = Path.GetExtension(f.P).ToLowerInvariant(); return f.S <= (64 << 20) || x is ".exe" or ".dll" or ".sys"; }
    static async Task<string> Sha(string path, Action<long> step)
    {
        using var sha = SHA256.Create(); var buf = new byte[4 << 20];
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, buf.Length, FileOptions.SequentialScan);
        int n; while ((n = await fs.ReadAsync(buf)) > 0) { sha.TransformBlock(buf, 0, n, null, 0); step(n); }
        sha.TransformFinalBlock(buf, 0, 0); return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    // ---- Easy Anti-Cheat ----
    static string? EacSetup(string dir) { var p = Path.Combine(dir, "EasyAntiCheat", "EasyAntiCheat_EOS_Setup.exe"); return File.Exists(p) ? p : null; }
    static string? ProductId(string dir)
    {
        try { var o = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "EasyAntiCheat", "Settings.json")))!; var id = o["productid"]?.GetValue<string>() ?? "";
              return System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-f]{32}$") ? id : null; }
        catch { return null; }
    }
    static JsonObject Eac(GameDef g, string dir)
    {
        var o = new JsonObject();
        var setup = EacSetup(dir); var pid = ProductId(dir);
        o["setup"] = setup != null; o["product"] = pid != null;
        // the service's start type, from the registry (no administrator rights needed): 2 automatic, 3 manual (normal: the game starts it), 4 disabled
        var start = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\EasyAntiCheat_EOS", "Start", null) as int?;
        o["service"] = start == null ? "missing" : start == 4 ? "disabled" : "ok";
        if (setup != null && pid != null && start != null)
        {
            // the setup's own check (exit 0: set up for this game); it needs no administrator rights
            try
            {
                using var p = Process.Start(new ProcessStartInfo(setup, $"verify-installation {pid}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(setup)! })!;
                o["forGame"] = p.WaitForExit(20000) && p.ExitCode == 0;
            }
            catch (Exception e) { Log.Write("check: eac verify: " + e.Message); }
        }
        else o["forGame"] = false;
        return o;
    }

    // Repair: one elevated run (one question from Windows) that reinstalls the service, sets it up for the game, and makes sure it
    // is not disabled. Only the setup program the signed list names, unchanged, is run with administrator rights.
    public static async Task<(int code, string msg)> RepairEac(GameDef g)
    {
        if (g.AntiCheat != "eac") return (404, $"{g.Name} does not use Easy Anti-Cheat.");
        if (Store.IsRunning(g)) return (409, $"Close {g.Name} first.");
        var (dir, build) = Install(g); if (dir == null) return (404, $"{g.Name} is not installed through Steam on this PC.");
        var setup = EacSetup(dir); var pid = ProductId(dir);
        if (setup == null || pid == null) return (404, "The game's anti-cheat setup is missing. Verify the game's files in Steam first.");
        var (list, _) = build > 0 ? await List(g, build) : (null, null);
        var rel = Path.GetRelativePath(dir, setup).Replace('\\', '/');
        if (list == null || !list.TryGetValue(rel, out var e)) return (409, "Callouts Helper has no list for this version of the game yet, so it will not run the anti-cheat setup. Try again later.");
        if (!string.Equals(await Sha(setup, _ => { }), e.H, StringComparison.OrdinalIgnoreCase)) return (409, "The anti-cheat setup in the game's folder is not the game's own. Verify the game's files in Steam first.");
        var sc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe");
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        // (cmd /c with every path in quotes; the product id is 32 hex characters, checked above)
        var line = $"/d /c \"\"{setup}\" repair & \"{setup}\" install {pid} & \"{sc}\" config EasyAntiCheat_EOS start= demand\"";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(cmd, line) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(setup)! })!;
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        catch (System.ComponentModel.Win32Exception x) when (x.NativeErrorCode == 1223) { return (409, "Windows did not get the yes it needs, so nothing was changed."); }
        catch (Exception x) { Log.Write("eac repair: " + x.Message); return (500, "The repair could not run: " + x.Message); }
        var after = Eac(g, dir); Log.Write($"eac repair: service {after["service"]}, set up for the game {after["forGame"]}");
        return after["forGame"]?.GetValue<bool>() == true && after["service"]?.GetValue<string>() == "ok" ? (200, "The anti-cheat is repaired and set up for the game.") : (500, "The repair ran, but the anti-cheat is still not set up for the game. Restart the PC and try again.");
    }

    // ---- extra files: set aside and back ----
    static string AsideDir(GameDef g) => Path.Combine(App.DataDir, "set-aside", g.Id);
    public static (int code, string msg, int moved) SetAside(GameDef g, IEnumerable<string> rels)
    {
        if (Store.IsRunning(g)) return (409, $"Close {g.Name} first.", 0);
        var (dir, _) = Install(g); if (dir == null) return (404, $"{g.Name} is not installed through Steam on this PC.", 0);
        JsonArray? extra; lock (Gate) extra = state.TryGetValue(g.Id, out var s) ? s["result"]?["extra"] as JsonArray : null;
        var allowed = new HashSet<string>(extra?.Select(x => x!["p"]!.GetValue<string>()) ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss"); var to = Path.Combine(AsideDir(g), id); int n = 0; var failed = new List<string>();
        foreach (var rel in rels.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!allowed.Contains(rel)) continue;                                                       // only what the last check found
            var from = Path.GetFullPath(Path.Combine(dir, rel));
            if (!from.StartsWith(Path.GetFullPath(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || !File.Exists(from)) continue;
            var dest = Path.Combine(to, rel.Replace('/', '\\'));
            try { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Move(from, dest); n++; }
            catch (Exception e) { failed.Add(rel); Log.Write($"set aside {rel}: {e.Message}"); }
        }
        if (n > 0) { File.WriteAllText(Path.Combine(to, "_from.txt"), dir); Log.Write($"set aside {n} files from {g.Name}'s folder into {to}"); }
        Put(g, s => s.Remove("result"));
        return failed.Count == 0 ? (200, n == 1 ? "1 file was moved out of the game's folder." : $"{n} files were moved out of the game's folder.", n)
                                 : (500, $"{n} moved; {failed.Count} could not be moved (in use, or Windows did not allow it): {string.Join(", ", failed.Take(5))}", n);
    }
    public static JsonArray Asides(GameDef g)
    {
        var a = new JsonArray(); var root = AsideDir(g); if (!Directory.Exists(root)) return a;
        foreach (var d in Directory.GetDirectories(root).OrderByDescending(x => x))
        {
            var files = Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "_from.txt").Select(f => Path.GetRelativePath(d, f).Replace('\\', '/')).ToList();
            if (files.Count == 0) continue;
            a.Add((JsonNode)new JsonObject { ["id"] = Path.GetFileName(d), ["files"] = new JsonArray(files.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()) });
        }
        return a;
    }
    public static (int code, string msg) PutBack(GameDef g, string id)
    {
        if (Store.IsRunning(g)) return (409, $"Close {g.Name} first.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^\\d{8}-\\d{6}$")) return (400, "No such set of files.");
        var from = Path.Combine(AsideDir(g), id); if (!Directory.Exists(from)) return (404, "No such set of files.");
        var (dir, _) = Install(g); if (dir == null) return (404, $"{g.Name} is not installed through Steam on this PC.");
        int n = 0, skipped = 0;
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).ToList())
        {
            if (Path.GetFileName(f) == "_from.txt") continue;
            var dest = Path.Combine(dir, Path.GetRelativePath(from, f));
            if (File.Exists(dest)) { skipped++; continue; }
            try { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Move(f, dest); n++; } catch (Exception e) { skipped++; Log.Write("put back: " + e.Message); }
        }
        if (skipped == 0) try { Directory.Delete(from, true); } catch { }
        Put(g, s => s.Remove("result"));
        Log.Write($"put back {n} files into {g.Name}'s folder");
        return (200, skipped == 0 ? $"{n} files are back in the game's folder." : $"{n} files are back; {skipped} were left where they are, because the game's folder has a file of that name now.");
    }

    // ---- Steam's own file check ----
    public static void Verify(GameDef g) { if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_NO_STEAM") == "1") Log.Write($"steam: steam://validate/{g.SteamApp}"); else Ui.Open($"steam://validate/{g.SteamApp}"); }

    // ---- the graphics drivers' shader caches (NVIDIA, AMD, Intel, DirectX) ----
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string LocalLow = Path.Combine(Path.GetDirectoryName(Local)!, "LocalLow");
    static string[] Caches() => new[]
    {
        Path.Combine(Local, "NVIDIA", "DXCache"), Path.Combine(Local, "NVIDIA", "GLCache"), Path.Combine(LocalLow, "NVIDIA", "PerDriverVersion", "DXCache"),
        Path.Combine(Local, "AMD", "DxCache"), Path.Combine(Local, "AMD", "DxcCache"), Path.Combine(Local, "AMD", "VkCache"),
        Path.Combine(LocalLow, "Intel", "ShaderCache"), Path.Combine(Local, "D3DSCache"),
    };
    public static (int code, string msg) ClearCaches(GameDef g)
    {
        if (Store.IsRunning(g)) return (409, $"Close {g.Name} first.");
        long freed = 0; int files = 0, busy = 0;
        foreach (var c in Caches())
        {
            if (!Directory.Exists(c)) continue;
            foreach (var f in Directory.EnumerateFiles(c, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList())
            {
                try { var n = new FileInfo(f).Length; File.Delete(f); freed += n; files++; } catch { busy++; }
            }
        }
        Log.Write($"shader caches: {files} files, {freed >> 20} MB removed, {busy} in use");
        return (200, files == 0 && busy == 0 ? "The shader caches were already empty." : $"Emptied the shader caches ({freed >> 20} MB)." + (busy > 0 ? $" {busy} files were in use by another program and stay." : "") + " The first match after this loads slower while they are rebuilt.");
    }

    // ---- the game's crashes: Unreal writes each into Saved\Crashes\<folder> (CrashContext.runtime-xml, a minidump, the log) ----
    // The list says when, the error, and which program files (modules) were on the crashing thread's stack, so a crash inside a
    // graphics driver or an overlay shows apart from one in the game's own code. Nothing is sent; "open" shows the folder.
    static string CrashRoot(GameDef g) => g.CrashDir == null || g.Root.Length == 0 ? "" : Path.Combine(g.Root, g.CrashDir);
    // Windows' own files every crash passes through (they hand the error on; not the cause)
    static readonly HashSet<string> WindowsOwn = new() { "kernel32", "kernelbase", "ntdll", "user32", "win32u", "gdi32", "gdi32full", "ucrtbase", "msvcp140", "vcruntime140", "vcruntime140-1", "combase", "rpcrt4", "ws2-32", "sechost", "advapi32", "shell32", "ole32", "bcrypt", "crypt32" };
    // (read again only when a crash folder is new or changed: the tray asks every 5 seconds, and this looks through the game's whole folder)
    static readonly Dictionary<string, (string stamp, JsonArray list)> crashCache = new();
    public static JsonArray Crashes(GameDef g)
    {
        var root = CrashRoot(g); if (root.Length == 0 || !Directory.Exists(root)) return new JsonArray();
        var dirs = new DirectoryInfo(root).GetDirectories(); var stamp = $"{dirs.Length}|{(dirs.Length > 0 ? dirs.Max(d => d.LastWriteTimeUtc.Ticks) : 0)}|{Install(g).dir}";
        lock (crashCache) if (crashCache.TryGetValue(g.Id, out var c) && c.stamp == stamp) return (JsonArray)c.list.DeepClone();
        var l = ReadCrashes(g); lock (crashCache) crashCache[g.Id] = (stamp, l); return (JsonArray)l.DeepClone();
    }
    static JsonArray ReadCrashes(GameDef g)
    {
        var a = new JsonArray(); var root = CrashRoot(g); if (root.Length == 0 || !Directory.Exists(root)) return a;
        // the game's own program files: every .exe and .dll in its folder (names compared with - for _, as the crash file writes them)
        var own = new HashSet<string>();
        try { var (dir, _) = Install(g); if (dir != null) foreach (var f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories)) { var x = Path.GetExtension(f).ToLowerInvariant(); if (x is ".exe" or ".dll") own.Add(Path.GetFileNameWithoutExtension(f).Replace('_', '-').ToLowerInvariant()); } } catch { }
        foreach (var d in new DirectoryInfo(root).GetDirectories().OrderByDescending(x => x.LastWriteTimeUtc).Take(5))
        {
            var o = new JsonObject { ["id"] = d.Name, ["at"] = d.LastWriteTimeUtc.ToString("o") };
            var xf = d.GetFiles("CrashContext.runtime-xml").FirstOrDefault();
            if (xf != null)
            {
                try
                {
                    var x = System.Xml.Linq.XDocument.Load(xf.FullName); string? V(string n) => x.Descendants(n).FirstOrDefault()?.Value?.Trim();
                    var msg = V("ErrorMessage") ?? ""; o["error"] = msg.Length > 900 ? msg[..900] : msg;      // (400 cut the error code off the end of some)
                    o["kind"] = V("CrashType") ?? "";
                    var mods = new JsonArray(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in ((V("PCallStack") ?? "") + "\n" + (V("CallStack") ?? "")).Split('\n'))
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(line.Trim(), @"^([A-Za-z0-9_.\-]+?)(?:\.(?:dll|exe|sys))?(?:\s|!|$)");
                        if (!m.Success) continue; var name = m.Groups[1].Value; if (name.Length < 3 || !seen.Add(name)) continue;
                        var key = name.Replace('_', '-').ToLowerInvariant();
                        mods.Add((JsonNode)new JsonObject { ["name"] = name, ["game"] = own.Contains(key) || key.StartsWith(g.Name.ToLowerInvariant()), ["windows"] = WindowsOwn.Contains(key) });
                    }
                    o["modules"] = mods;
                }
                catch (Exception e) { Log.Write("crash read: " + e.Message); }
            }
            o["dump"] = d.GetFiles("*.dmp").Any();
            a.Add((JsonNode)o);
        }
        return a;
    }
    // The crash watcher (0.6.0): a few seconds after the game closed, a crash folder written in the last three minutes means it
    // crashed. A note by the clock says so; clicking it opens the explained crash on My Callouts. Once per crash.
    static readonly HashSet<string> told = new();
    public static void CrashWatch(GameDef g)
    {
        try
        {
            var root = CrashRoot(g); if (root.Length == 0 || !Directory.Exists(root)) { Auto.AfterSession(g, false); return; }
            var d = new DirectoryInfo(root).GetDirectories().OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault();
            if (d == null || DateTime.UtcNow - d.LastWriteTimeUtc > TimeSpan.FromMinutes(3)) { Auto.AfterSession(g, false); return; }
            lock (told) if (!told.Add(d.FullName)) return;
            Log.Write($"crash seen: {g.Name}, {d.Name}");
            Ui.SayOpen($"{g.Name} crashed. Click to see what happened and what to try.", App.Site + "/me/#game");
            Auto.Event(g, "crash", KnownInCrash(d), "crashed"); Changed(); Auto.AfterSession(g, true);
        }
        catch (Exception e) { Log.Write("crash watch: " + e.Message); }
    }
    static void Changed() => Store.Changed();
    static IEnumerable<string> KnownInCrash(DirectoryInfo d) { try { var x = d.GetFiles("CrashContext.runtime-xml").FirstOrDefault(); return x == null ? Array.Empty<string>() : Auto.KnownIn(File.ReadAllText(x.FullName)); } catch { return Array.Empty<string>(); } }

    public static bool OpenCrash(GameDef g, string id)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^[A-Za-z0-9_\-\.]{1,120}$")) return false;
        var d = Path.Combine(CrashRoot(g), id); if (!Directory.Exists(d)) return false;
        Ui.Open(d); return true;
    }

    // ---- the game's own log (the newest, at most its last 1 MB) ----
    public static (string? text, string name) GameLog(GameDef g)
    {
        if (g.LogFile == null || g.Root.Length == 0) return (null, "");
        var f = Path.Combine(g.Root, g.LogFile); var dir = Path.GetDirectoryName(f)!;
        if (!File.Exists(f)) { var any = Directory.Exists(dir) ? new DirectoryInfo(dir).GetFiles("*.log").OrderByDescending(x => x.LastWriteTimeUtc).FirstOrDefault() : null; if (any == null) return (null, ""); f = any.FullName; }
        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var take = (int)Math.Min(fs.Length, 1 << 20); fs.Seek(-take, SeekOrigin.End); var b = new byte[take]; fs.ReadExactly(b);
        return (System.Text.Encoding.UTF8.GetString(b), Path.GetFileName(f));
    }
}
