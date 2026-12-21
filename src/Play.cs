using System.Text.RegularExpressions;
using static CalloutsHelper.Native;

namespace CalloutsHelper;

// Starting a game, joining a lobby, and restarting a game so that a waiting change goes in.
//
// The helper never starts the game itself and never touches it while it runs: it gives Steam the same steam:// address the
// Play button and a lobby invite use, so Steam starts the game its normal way, anti-cheat included. To close the game it
// sends the game's window the message the window's X sends (as if the player closed it); it never ends the process.
public static class Play
{
    static readonly object Gate = new();
    static readonly Dictionary<string, string> state = new();          // game id -> "closing" | "starting" | "" (for the page)

    public static string StateOf(GameDef g) { lock (Gate) return state.TryGetValue(g.Id, out var s) ? s : ""; }
    static void Set(GameDef g, string s) { lock (Gate) state[g.Id] = s; Store.Changed(); }

    // CALLOUTS_HELPER_NO_STEAM=1: the address is only written to the log (when building and testing the helper)
    static void Steam(string url) { if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_NO_STEAM") == "1") Log.Write("steam: " + url); else Ui.Open(url); }
    public static void Launch(GameDef g) => Steam($"steam://rungameid/{g.SteamApp}");

    // Only a lobby of this game: steam://joinlobby/<app>/<lobby>[/<player>]
    public static bool JoinOk(GameDef g, string url) => Regex.IsMatch(url, $"^steam://joinlobby/{g.SteamApp}/[0-9]{{1,20}}(/[0-9]{{1,20}})?$");
    public static void Join(GameDef g, string url) { Auto.Joined(g, url); Steam(url); Ui.Say($"Joining the lobby in {g.Name}. Steam starts the game if it is closed."); }

    // The game's own visible windows (found from the window list, by process id; the game itself is not opened)
    static List<IntPtr> Windows(GameDef g)
    {
        var ids = new HashSet<uint>();
        foreach (var n in g.Processes) foreach (var p in System.Diagnostics.Process.GetProcessesByName(n)) { ids.Add((uint)p.Id); p.Dispose(); }
        var found = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (ids.Contains(pid) && IsWindowVisible(h) && GetWindow(h, 4 /* GW_OWNER */) == IntPtr.Zero) found.Add(h);
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Close the game the normal way, let the waiting changes go in, start it again through Steam.
    // false: nothing to do (it is not running and nothing waits), or a restart is already under way.
    public static bool Restart(GameDef g)
    {
        lock (Gate) { if (state.TryGetValue(g.Id, out var s) && s.Length > 0) return false; state[g.Id] = "closing"; }
        Store.Changed();
        _ = Task.Run(async () =>
        {
            try
            {
                if (g.Running())
                {
                    var wins = Windows(g);
                    if (wins.Count == 0) { Ui.Say($"{g.Name}'s window was not found. Quit it from its menu: the change goes in as soon as it closes.", true); return; }
                    Ui.Say($"Closing {g.Name} to put your change in. It starts again by itself.");
                    foreach (var h in wins) PostMessageW(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    var until = DateTime.UtcNow.AddSeconds(25);
                    while (g.Running() && DateTime.UtcNow < until) await Task.Delay(500);
                    if (g.Running()) { Ui.Say($"{g.Name} did not close. Quit it from its menu: the change goes in as soon as it closes.", true); return; }
                    await Task.Delay(2500);                            // (Steam sees it closed; the game's last writes are done)
                }
                Set(g, "starting");
                Store.ApplyPendingNow(g);
                await Task.Delay(1000);
                Launch(g);
                await Task.Delay(8000);                                // (the page shows "starting" while Steam opens it)
            }
            catch (Exception e) { Log.Write("restart: " + e.Message); }
            finally { Set(g, ""); }
        });
        return true;
    }
}
