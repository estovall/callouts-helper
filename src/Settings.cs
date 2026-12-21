using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// Where things are, and the few choices the player makes. Kept in %LOCALAPPDATA%\Callouts Helper\settings.json.
public static class App
{
    public const string Name = "Callouts Helper";
    public const string Site = "https://callouts.io";
    // The GitHub repository the updates come from (Updater.cs). Its releases must carry files signed with the key whose
    // public half is in Updater.PublicKey. Empty: no updates are looked for.
    public const string UpdateRepo = "estovall/callouts-helper";
    public static readonly int[] Ports = { 47615, 47616, 47617 };      // the page tries these in order (the first free one is used)

    public static readonly string Version = typeof(App).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";
    public static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string InstallDir = Path.Combine(Local, "Programs", Name);
    public static readonly string InstalledExe = Path.Combine(InstallDir, "CalloutsHelper.exe");
    public static readonly string DataDir = Environment.GetEnvironmentVariable("CALLOUTS_HELPER_DATA") is { Length: > 0 } d ? d : Path.Combine(Local, Name);
    public static string Exe => Environment.ProcessPath ?? InstalledExe;
    public static bool IsInstalledCopy => string.Equals(Path.GetFullPath(Exe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);
}

public static class Settings
{
    static readonly object Gate = new();
    static readonly string FilePath = Path.Combine(App.DataDir, "settings.json");
    static JsonObject? data;

    static JsonObject D
    {
        get
        {
            if (data != null) return data;
            try { data = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject; } catch { }
            return data ??= new JsonObject();
        }
    }
    static void Save()
    {
        Directory.CreateDirectory(App.DataDir);
        var tmp = FilePath + ".tmp"; File.WriteAllText(tmp, D.ToJsonString()); File.Move(tmp, FilePath, true);
    }

    static bool Flag(string k, bool dflt) { lock (Gate) return D[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : dflt; }
    static void SetFlag(string k, bool v) { lock (Gate) { D[k] = v; Save(); } }

    public static bool AutoUpdate { get => Flag("autoUpdate", true); set => SetFlag("autoUpdate", value); }
    public static bool StartWithWindows { get => Flag("startWithWindows", true); set => SetFlag("startWithWindows", value); }
    // 0.6.1: problem reports to callouts.io (on unless the player turns it off in the tray menu), a random id of this install, and
    // what the last note by the clock said (so the same problems are not told twice)
    public static bool SendReports { get => Flag("sendReports", true); set => SetFlag("sendReports", value); }
    public static string ReportId
    {
        get { lock (Gate) { if (D["reportId"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length >= 12) return s; var id = "h" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(); D["reportId"] = id; Save(); return id; } }
    }
    public static string Str(string k) { lock (Gate) return D[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : ""; }
    public static void SetStr(string k, string v) { lock (Gate) { D[k] = v; Save(); } }

    // Pages from another address that may use the helper too: only for testing the site on the builder's own PC
    // (an address such as http://127.0.0.1:8932). Set by hand in settings.json; the helper never adds one itself.
    public static string[] ExtraOrigins
    {
        get { lock (Gate) return D["extraOrigins"] is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToArray() : Array.Empty<string>(); }
    }

    // The connected browsers (a random key each; only its SHA-256 is kept here)
    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
    public static bool TokenOk(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return false;
        var h = Hash(token);
        lock (Gate) return D["tokens"] is JsonArray a && a.Any(x => x?.GetValue<string>() == h);
    }
    public static string NewToken()
    {
        var t = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        lock (Gate)
        {
            var a = D["tokens"] as JsonArray ?? new JsonArray(); D["tokens"] = a;
            a.Add((JsonNode)JsonValue.Create(Hash(t))); while (a.Count > 20) a.RemoveAt(0);
            Save();
        }
        return t;
    }
    public static void ForgetTokens() { lock (Gate) { D["tokens"] = new JsonArray(); Save(); } }
    public static int TokenCount { get { lock (Gate) return D["tokens"] is JsonArray a ? a.Count : 0; } }
}

public static class Log
{
    static readonly object Gate = new();
    public static void Write(string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(App.DataDir);
                var f = Path.Combine(App.DataDir, "log.txt");
                if (File.Exists(f) && new FileInfo(f).Length > 1 << 20) File.Move(f, f + ".old", true);
                File.AppendAllText(f, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
