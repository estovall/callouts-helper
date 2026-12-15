namespace CalloutsHelper;

// The whole list of files the helper will ever read or write. Nothing outside it can be asked for: a request names a game
// and a file by these short names, never a path. A new game or file is added here, in the open, one at a time.
//
// Kinds: "gvas" is an Unreal Engine save (starts with the bytes "GVAS"); "ini" is a text settings file.
public sealed record FileDef(string Name, string Kind, int MaxBytes, string[] Paths);
public sealed record GameDef(string Id, string Name, uint SteamApp, string[] Processes, string Root, FileDef[] Files)
{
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
        foreach (var n in Processes)
        {
            var ps = System.Diagnostics.Process.GetProcessesByName(n);
            var any = ps.Length > 0; foreach (var p in ps) p.Dispose();
            if (any) return true;
        }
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
        }),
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
