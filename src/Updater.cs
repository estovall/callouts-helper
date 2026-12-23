using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// Updates, from the GitHub repository's newest release. A release has three files:
//   CalloutsHelper.exe       the new program
//   CalloutsHelper.json      {"version":"0.1.1","sha256":"<the exe's SHA-256, hex>","size":<bytes>}
//   CalloutsHelper.json.sig  the json file's signature (ECDSA P-256, SHA-256, DER, base64), made with the private key kept
//                            on callouts.io's build machine (tools/sign-release.mjs). Its public half is below.
// An update is installed only if the signature is right, the exe matches the json, and the version is newer: someone who got
// into the GitHub repository could not push a program of their own, or an older one, to players.
public static class Updater
{
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEk6yJDPkVbiWCSiCtxEGmLl7xg48mRUBgzMMU0JMwhh9/a5h1S+nErnKo5rLxab567oJraCffuk+S6c1V3AjOCw==";
    static readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(5) };
    static int busy;
    static System.Threading.Timer? timer;

    static Updater()
    {
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CalloutsHelper", App.Version));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public static void Start()
    {
        if (App.IsInstalledCopy) { CleanOld(); _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => CleanOld()); }      // (before the first look for an update, a minute after starting)
        if (App.UpdateRepo.Length == 0 || !App.IsInstalledCopy) return;
        timer = new System.Threading.Timer(_ => { if (Settings.AutoUpdate) _ = Check(false); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(6));
    }

    // the programs earlier updates put aside: one that is still running cannot be deleted, so each has its own name and is tried again later
    // (and the new programs that put themselves in place: see Apply)
    public static void CleanOld(string? folder = null) { foreach (var n in new[] { "CalloutsHelper.old*.exe", "CalloutsHelper.new*.exe" }) try { foreach (var f in Directory.GetFiles(folder ?? App.InstallDir, n)) try { File.Delete(f); } catch { } } catch { } }

    public static bool Verify(byte[] manifest, string sigB64)
    {
        try
        {
            using var k = ECDsa.Create(); k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            return k.VerifyData(manifest, Convert.FromBase64String(sigB64.Trim()), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch { return false; }
    }
    public static bool VerifyFolder(string dir)
    {
        try
        {
            var manifest = File.ReadAllBytes(Path.Combine(dir, "CalloutsHelper.json"));
            if (!Verify(manifest, File.ReadAllText(Path.Combine(dir, "CalloutsHelper.json.sig")))) return false;
            var m = JsonNode.Parse(manifest)!; var exe = File.ReadAllBytes(Path.Combine(dir, "CalloutsHelper.exe"));
            return exe.Length == m["size"]!.GetValue<long>() && Store.Sha(exe) == m["sha256"]!.GetValue<string>().ToLowerInvariant();
        }
        catch { return false; }
    }
    // (the program is trimmed: many of .NET's own error texts are left out, so the kind of error and its code are said too, never a blank)
    static string Why(Exception e) { var b = e.GetBaseException(); return $"{b.GetType().Name}, code 0x{b.HResult:X8}{(string.IsNullOrWhiteSpace(b.Message) ? "" : ": " + b.Message)}"; }
    static Version V(string s) => System.Version.TryParse(s.TrimStart('v', 'V'), out var v) ? v : new Version(0, 0, 0);

    public static async Task Check(bool byHand)
    {
        if (App.UpdateRepo.Length == 0 || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
        try
        {
            // (a newer one is on the disk already: this is the old copy, still running after an update. It makes way for it.)
            if (App.IsInstalledCopy && InstalledVersion() is { } onDisk && V(onDisk) > V(App.Version)) { Log.Write($"update: {onDisk} is installed already; starting it"); HandOver(); return; }
            var rel = JsonNode.Parse(await http.GetStringAsync($"https://api.github.com/repos/{App.UpdateRepo}/releases/latest"))!;
            string? Url(string name) => (rel["assets"] as JsonArray)?.FirstOrDefault(a => a?["name"]?.GetValue<string>() == name)?["browser_download_url"]?.GetValue<string>();
            var mu = Url("CalloutsHelper.json"); var su = Url("CalloutsHelper.json.sig"); var eu = Url("CalloutsHelper.exe");
            if (mu == null || su == null || eu == null) { if (byHand) Ui.Tell("No update is ready."); return; }
            var manifest = await http.GetByteArrayAsync(mu); var sig = await http.GetStringAsync(su);
            if (!Verify(manifest, sig)) { Log.Write("update: the signature is wrong; not installed"); if (byHand) Ui.Tell("The update's signature is not right, so it was not installed.", true); return; }
            var m = JsonNode.Parse(manifest)!; var ver = m["version"]!.GetValue<string>(); var sha = m["sha256"]!.GetValue<string>().ToLowerInvariant(); var size = m["size"]!.GetValue<long>();
            if (V(ver) <= V(App.Version)) { if (byHand) Ui.Tell($"Callouts Helper is up to date ({App.Version})."); return; }
            if (byHand && !Ui.Ask($"Callouts Helper {ver} is ready (you have {App.Version}). Install it now? It restarts by itself in a few seconds.", "Install now", "Later")) return;
            var exe = await http.GetByteArrayAsync(eu);
            if (exe.Length != size || Store.Sha(exe) != sha) { Log.Write("update: the download does not match its signed description"); if (byHand) Ui.Tell("The download was not complete. Try again later.", true); return; }
            Apply(exe, ver);
        }
        catch (Exception e) { Log.Write("update: " + e); if (byHand) Ui.Tell("The update did not work: " + Why(e) + "\n\nYou can also download the newest Callouts Helper from callouts.io and run it: it installs over this one.", true); }
        finally { Interlocked.Exchange(ref busy, 0); }
    }

    static string? InstalledVersion() { try { return FileVersionInfo.GetVersionInfo(App.InstalledExe) is { FileMajorPart: var a, FileMinorPart: var b, FileBuildPart: var c } ? $"{a}.{b}.{c}" : null; } catch { return null; } }

    // The new program puts itself in place (Install.FromUpdate): it is written beside this one and started, and this one closes.
    // This one must not rename itself while it runs: the program is one file that holds all its parts, each read from that file, by
    // its name, when first needed. Until 0.15.0 an update renamed the running program and then needed another part: "FileNotFoundException,
    // code 0x80070002", with the new version already on the disk but not started (the owner, 23 December 2026).
    static void Apply(byte[] exe, string ver)
    {
        CleanOld(); var neu = Path.Combine(App.InstallDir, $"CalloutsHelper.new-{DateTime.UtcNow.Ticks:x}.exe");
        File.WriteAllBytes(neu, exe);
        Log.Write($"update: {ver} is here; it puts itself in place");
        HandOver(neu, "--apply-update");
    }
    // starts the program on the disk and ends this one, whatever happens: if closing hangs, it is ended after 10 seconds
    static void HandOver(string? program = null, string how = "--after-update")
    {
        // (an antivirus may still be reading a program just written: tried again for up to 20 seconds)
        for (var i = 0; ; i++) try { Process.Start(new ProcessStartInfo(program ?? App.InstalledExe, how) { UseShellExecute = false })?.Dispose(); break; } catch (System.ComponentModel.Win32Exception) when (i < 40) { Thread.Sleep(500); }
        new Thread(() => { Thread.Sleep(10000); Environment.Exit(0); }) { IsBackground = true }.Start();
        Program.ReleaseAndQuit();
    }

    // Puts the new program in place of the installed one. (A running program cannot be overwritten on Windows, but it can be renamed:
    // it becomes CalloutsHelper.old-<number>.exe, deleted when the new one runs. Until 0.13.0 that name was always CalloutsHelper.old.exe:
    // one leftover that could not be deleted made every later update fail with "Cannot create a file when that file already exists";
    // the owner, 21 December 2026: "this happens every time".)
    public static void Swap(string dir, byte[] exe)
    {
        CleanOld(dir); var tag = DateTime.UtcNow.Ticks.ToString("x");
        var cur = Path.Combine(dir, "CalloutsHelper.exe"); var neu = Path.Combine(dir, $"CalloutsHelper.new-{tag}.exe"); var old = Path.Combine(dir, $"CalloutsHelper.old-{tag}.exe");
        File.WriteAllBytes(neu, exe);
        // (an antivirus reads a program just written before letting go of it: the renames are tried again for up to 20 seconds)
        static void Retry(Action a) { for (var i = 0; ; i++) { try { a(); return; } catch (IOException) when (i < 40) { Thread.Sleep(500); } catch (UnauthorizedAccessException) when (i < 40) { Thread.Sleep(500); } } }
        if (File.Exists(cur)) Retry(() => File.Move(cur, old));
        try { Retry(() => File.Move(neu, cur)); }
        catch { if (File.Exists(old)) Retry(() => File.Move(old, cur)); throw; }
    }
}
