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
        CleanOld();
        if (App.UpdateRepo.Length == 0 || !App.IsInstalledCopy) return;
        timer = new System.Threading.Timer(_ => { if (Settings.AutoUpdate) _ = Check(false); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(6));
    }

    static void CleanOld() { try { var old = Path.Combine(App.InstallDir, "CalloutsHelper.old.exe"); if (File.Exists(old)) File.Delete(old); } catch { } }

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

    // Puts the new program in place of this one and starts it. (A running program cannot be overwritten on Windows, but it
    // can be renamed: this one becomes CalloutsHelper.old.exe, deleted by the new one when it starts.)
    static void Apply(byte[] exe, string ver)
    {
        var dir = App.InstallDir; var cur = App.InstalledExe; var neu = Path.Combine(dir, "CalloutsHelper.new.exe"); var old = Path.Combine(dir, "CalloutsHelper.old.exe");
        File.WriteAllBytes(neu, exe);
        // (an antivirus reads a program just written before letting go of it: the renames are tried again for up to 20 seconds)
        static void Retry(Action a) { for (var i = 0; ; i++) { try { a(); return; } catch (IOException) when (i < 40) { Thread.Sleep(500); } catch (UnauthorizedAccessException) when (i < 40) { Thread.Sleep(500); } } }
        try { if (File.Exists(old)) Retry(() => File.Delete(old)); } catch { }
        Retry(() => File.Move(cur, old));
        try { Retry(() => File.Move(neu, cur)); }
        catch { Retry(() => File.Move(old, cur)); throw; }
        Install.WriteUninstallEntry(ver);
        Log.Write($"updated to {ver}");
        Process.Start(new ProcessStartInfo(cur, "--after-update") { UseShellExecute = false })?.Dispose();
        Program.ReleaseAndQuit();
    }
}
