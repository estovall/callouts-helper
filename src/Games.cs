namespace CalloutsHelper;

// The whole list of files the helper will ever read or write. Nothing outside it can be asked for: a request names a game
// and a file by these short names, never a path. A new game or file is added here, in the open, one at a time.
//
// Kinds: "gvas" is an Unreal Engine save (starts with the bytes "GVAS"); "ini" is a text settings file.
public sealed record FileDef(string Name, string Kind, int MaxBytes, string[] Paths);
// The graphics settings a session's summary names (Sessions.cs): lines of GameUserSettings.ini, names in the settings save, lines of Engine.ini
public sealed record SnapDef(string[] Gus, string[] Sav, string[] Engine);
public sealed record GameDef(string Id, string Name, uint SteamApp, string[] Processes, string Root, FileDef[] Files)
{
    // What "Check my game" needs to know of a game (0.8.0, owner, 21 December 2026: "build it with the ability to scale to other
    // games, like CS2"). Each is optional: a game without one simply does not get that part of the check.
    public string[] Exes { get; init; } = Array.Empty<string>();          // its programs, in its install folder (Windows Firewall)
    public string? AntiCheat { get; init; }                               // "eac": Easy Anti-Cheat (EOS) set up from its own EasyAntiCheat folder
    public string? LogFile { get; init; }                                 // its log, in Root (Unreal: Logs\<name>.log)
    public string? CrashDir { get; init; }                                // its crash folders, in Root (Unreal: Crashes)
    public string[] Errors { get; init; } = Array.Empty<string>();
    public SnapDef? Snap { get; init; }                                   // the settings read after a session (0.12.0)
    public string[] Ignore { get; init; } = Array.Empty<string>();        // what the player keeps in its folder, never "extra" (patterns on the path, / between folders)
    // found on this PC: its own folder of saves, or its install through Steam (cached for a minute: the tray asks every 5 seconds)
    DateTime foundAt; bool foundWas;
    public bool Found() { if (DateTime.UtcNow - foundAt < TimeSpan.FromMinutes(1)) return foundWas; foundAt = DateTime.UtcNow; return foundWas = (Root.Length > 0 && Directory.Exists(Root)) || Check.Install(this).dir != null; }        // which groups of known errors its log can have (Auto.cs): "eac", "unreal", "gpu"
    public FileDef? File(string name) => Files.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    // Where the file is: the first of its places that exists, else the first place (where a new one would go). For the
    // settings files the folder name differs between game builds (Windows or WindowsClient): the one in use is taken.
    public string PathOf(FileDef f)
    {
        foreach (var p in f.Paths) { var full = System.IO.Path.Combine(Root, p); if (System.IO.File.Exists(full)) return full; }
        if (f.Kind == "ini")
            foreach (var p in f.Paths)
            {
                var dir = System.IO.Path.GetDirectoryName(System.IO.Path.Combine(Root, p))!;
                if (System.IO.File.Exists(System.IO.Path.Combine(dir, "GameUserSettings.ini"))) return System.IO.Path.Combine(Root, p);
            }
        return System.IO.Path.Combine(Root, f.Paths[0]);
    }

    public bool Running()
    {
        foreach (var n in Processes) if (Procs.Of(n).Count > 0) return true;
        return false;
    }
}

public static class Games
{
    static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    // CALLOUTS_HELPER_ROOT_BODYCAM: a test folder in place of the game's (used only when building and testing the helper)
    static string RootOf(string id, string normal) => Environment.GetEnvironmentVariable("CALLOUTS_HELPER_ROOT_" + id.ToUpperInvariant()) is { Length: > 0 } t ? t : normal;

    public static readonly GameDef[] All =
    {
        new("bodycam", "Bodycam", 2406770, new[] { "Bodycam-Win64-Shipping", "Bodycam" }, RootOf("bodycam", Path.Combine(Local, "Bodycam", "Saved")), new FileDef[]
        {
            new("Loadout.sav", "gvas", 4 << 20, new[] { @"SaveGames\Loadout.sav" }),                          // the game's loadouts
            new("GlobalUserSettings.sav", "gvas", 4 << 20, new[] { @"SaveGames\GlobalUserSettings.sav" }),    // drone and other settings
            new("DroneJoystickSettings.sav", "gvas", 1 << 20, new[] { @"SaveGames\DroneJoystickSettings.sav" }), // a radio or joystick for the drone
            new("GameUserSettings.ini", "ini", 512 << 10, new[] { @"Config\Windows\GameUserSettings.ini", @"Config\WindowsClient\GameUserSettings.ini" }), // graphics and other menu settings
            new("Engine.ini", "ini", 512 << 10, new[] { @"Config\Windows\Engine.ini", @"Config\WindowsClient\Engine.ini" }),                             // the player's own engine settings (settings presets)
        })
        {
            Exes = new[] { @"Bodycam\Binaries\Win64\Bodycam-Win64-Shipping.exe", "Bodycam.exe" }, AntiCheat = "eac", LogFile = @"Logs\Bodycam.log", CrashDir = "Crashes",
            Errors = new[] { "eac", "unreal", "gpu" },
            Ignore = new[] { @"^Bodycam/Binaries/Win64/Bodycam-Win64-Shipping\.exe\.local$" },      // (the game makes it itself while it runs; Steam does not install it)
            Snap = new(
                new[] { "sg.ShadowQuality", "sg.GlobalIlluminationQuality", "sg.ReflectionQuality", "sg.EffectsQuality", "sg.ViewDistanceQuality", "sg.ShadingQuality", "sg.FoliageQuality", "sg.PostProcessQuality", "sg.AntiAliasingQuality", "sg.TextureQuality", "FrameRateLimit", "FullscreenMode", "ResolutionSizeX", "ResolutionSizeY" },
                new[] { "Upscaling Method", "Upscaling Quality", "AA Method", "Frame Generation Method", "FG Method", "DLSS Frames", "VSync", "Resolution Scale", "Magnified Optics Quality", "Motion Blur Quality", "Virtual Shadow Maps" },
                new[] { "r.Lumen.HardwareRayTracing", "r.Shadow.Virtual.ResolutionLodBiasLocalMoving", "r.VolumetricFog.GridPixelSize", "r.VolumetricFog.GridSizeZ", "r.Streaming.PoolSize", "r.FidelityFX.FI.OverrideSwapChainDX12", "r.AllowOcclusionQueries", "r.HZBOcclusion", "r.Shadow.Virtual.UseHZB", "r.Shadow.Virtual.NonNanite.UseHZB", "r.ContactShadows" }),
        },
        // Counter-Strike 2 (Valve's Source 2, VAC): the folder check, Windows Firewall, the programs beside it and the PC; its settings and
        // logs come later. No files of its own for the site yet.
        new("counter-strike-2", "Counter-Strike 2", 730, new[] { "cs2" }, "", Array.Empty<FileDef>())
        {
            Exes = new[] { @"game\bin\win64\cs2.exe" }, Errors = new[] { "gpu" },
            // (the player's own configs, demos, replays, screenshots, workshop maps and console log live in the game's folder)
            Ignore = new[] { @"^game/csgo/cfg/", @"\.dem$", @"^game/csgo/replays/", @"^game/csgo/screenshots/", @"^game/csgo/maps/workshop/", @"console\.log$", @"^game/csgo/demoheader\.tmp$" },
        },
    };

    public static GameDef? Get(string? id) => All.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.OrdinalIgnoreCase));

    // Is this what such a file looks like? (a page could otherwise write anything into the game's folder)
    public static string? Check(FileDef f, byte[] b)
    {
        if (b.Length == 0) return "The file is empty.";
        if (b.Length > f.MaxBytes) return "The file is too large.";
        if (f.Kind == "gvas")
        {
            if (b.Length < 32 || b[0] != (byte)'G' || b[1] != (byte)'V' || b[2] != (byte)'A' || b[3] != (byte)'S') return "That is not a game save file.";
            return null;
        }
        if (f.Kind == "ini")
        {
            // UTF-16 (with its mark, as Unreal writes some ini files) or UTF-8 text, no NUL characters
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return b.Length % 2 == 0 ? null : "That is not a settings file.";
            try { var s = new System.Text.UTF8Encoding(false, true).GetString(b); return s.Contains('\0') ? "That is not a settings file." : null; }
            catch { return "That is not a settings file."; }
        }
        return "That file cannot be written.";
    }
}
