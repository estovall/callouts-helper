using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace CalloutsHelper;

// Version 0.6.0 (owner, 21 December 2026: "yes build 0.6.0 with all three"):
//   - the PC's details, so problems can be told apart by graphics card, driver, memory and Windows version;
//   - Windows Firewall's rules for the game (a match is hosted on a player's PC: a blocked game cannot be joined), with a fix;
//   - programs running beside the game that are known to load into games or to change their connection (overlays, VPNs, tools
//     the anti-cheat refuses). Only names from the list below are reported; nothing else about the PC's programs.
// Everything here is read without administrator rights; only the firewall fix asks Windows for them.
public static class Pc
{
    // ---- the PC ----
    public static JsonObject Details(string? gameDir)
    {
        var o = new JsonObject();
        try
        {
            var gpus = new JsonArray();
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls != null)
                foreach (var n in cls.GetSubKeyNames().Where(x => x.Length == 4 && x.All(char.IsDigit)))
                {
                    try
                    {
                        using var k = cls.OpenSubKey(n); if (k == null) continue;
                        var name = k.GetValue("DriverDesc") as string; if (string.IsNullOrEmpty(name) || name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) || name.Contains("Remote", StringComparison.OrdinalIgnoreCase)) continue;
                        long mem = k.GetValue("HardwareInformation.qwMemorySize") is long q ? q : k.GetValue("HardwareInformation.MemorySize") is int i ? (uint)i : k.GetValue("HardwareInformation.MemorySize") is byte[] b && b.Length >= 4 ? BitConverter.ToUInt32(b, 0) : 0;
                        gpus.Add((JsonNode)new JsonObject { ["name"] = name, ["driver"] = k.GetValue("DriverVersion") as string, ["date"] = k.GetValue("DriverDate") as string, ["vramGB"] = mem > 0 ? Math.Round(mem / 1073741824.0, 1) : null });
                    }
                    catch { }
                }
            // CALLOUTS_HELPER_GPUS "name|GB;name|GB": other cards than this PC's (only when building and testing the helper)
            if (Environment.GetEnvironmentVariable("CALLOUTS_HELPER_GPUS") is { Length: > 0 } tg) { gpus.Clear(); foreach (var x in tg.Split(';')) gpus.Add((JsonNode)new JsonObject { ["name"] = x.Split('|')[0], ["vramGB"] = double.Parse(x.Split('|')[1], System.Globalization.CultureInfo.InvariantCulture) }); }
            o["gpus"] = gpus;
        }
        catch { }
        try { o["cpu"] = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim(); o["threads"] = Environment.ProcessorCount; } catch { }
        try { var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() }; if (GlobalMemoryStatusEx(ref m)) { o["ramGB"] = Math.Round(m.ullTotalPhys / 1073741824.0, 1); o["ramFreeGB"] = Math.Round(m.ullAvailPhys / 1073741824.0, 1); } } catch { }
        try
        {
            const string NT = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion";
            var build = Registry.GetValue(NT, "CurrentBuild", null) as string; var ubr = Registry.GetValue(NT, "UBR", null) as int?;
            o["windows"] = $"{(int.TryParse(build, out var bn) && bn >= 22000 ? "Windows 11" : "Windows 10")} {Registry.GetValue(NT, "DisplayVersion", null) as string} (build {build}{(ubr != null ? "." + ubr : "")})";
        }
        catch { }
        try { o["gpuScheduling"] = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", null) is int h ? h == 2 : null; } catch { }
        try { o["gameMode"] = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\GameBar", "AutoGameModeEnabled", null) is int gm ? gm != 0 : true; } catch { }
        if (gameDir != null)
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(gameDir))!; var d = new DriveInfo(root);
                o["drive"] = new JsonObject { ["freeGB"] = Math.Round(d.AvailableFreeSpace / 1073741824.0, 1), ["ssd"] = Ssd(root) };
            }
            catch { }
        return o;
    }

    // Whether the drive has no seek penalty (an SSD), as Windows reports it. null: not known.
    static bool? Ssd(string root)
    {
        try
        {
            using var h = CreateFileW(@"\\.\" + root.TrimEnd('\\'), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var q = new STORAGE_PROPERTY_QUERY { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 };
            var outBuf = new DEVICE_SEEK_PENALTY_DESCRIPTOR();
            return DeviceIoControl(h, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref q, (uint)Marshal.SizeOf(q), ref outBuf, (uint)Marshal.SizeOf(outBuf), out _, IntPtr.Zero) ? !outBuf.IncursSeekPenalty : null;
        }
        catch { return null; }
    }

    // ---- Windows Firewall and the game's programs ----
    static string[] Programs(GameDef g, string dir) => g.Exes.Select(e => Path.Combine(dir, e)).Where(File.Exists).ToArray();

    // The inbound rules for the game's programs: blocked ones matter (Windows makes one when "Cancel" is pressed on its question
    // the first time a game hosts). Read with PowerShell's firewall commands, whose values (Allow, Block, True) are the same in
    // every language of Windows; no administrator rights needed.
    public static JsonObject Firewall(GameDef g, string? dir)
    {
        var o = new JsonObject(); if (dir == null) return o;
        var progs = Programs(g, dir); o["programs"] = progs.Length; if (progs.Length == 0) return o;
        var list = string.Join(",", progs.Select(p => "'" + p.Replace("'", "''") + "'"));
        var ps = $"$p = @({list}); $r = @(Get-NetFirewallApplicationFilter -ErrorAction SilentlyContinue | Where-Object {{ $p -contains [Environment]::ExpandEnvironmentVariables($_.Program) }} | Get-NetFirewallRule -ErrorAction SilentlyContinue | Where-Object {{ $_.Direction -eq 'Inbound' }}); "
               + "$a = @($r | Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Allow' }).Count; $b = @($r | Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Block' }).Count; $d = @($r | Where-Object { $_.Enabled -ne 'True' }).Count; "
               + "$f = @(Get-NetFirewallProfile -ErrorAction SilentlyContinue | Where-Object { $_.Enabled -eq 'True' }).Count; \"$a $b $d $f\"";
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(ps))) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using var p = Process.Start(psi)!; var t = p.StandardOutput.ReadToEndAsync(); p.WaitForExit(60000);
            var n = (t.IsCompleted ? t.Result : "").Trim().Split(' ').Select(x => int.TryParse(x, out var v) ? v : -1).ToArray();
            if (n.Length == 4 && n.All(v => v >= 0)) { o["allow"] = n[0]; o["block"] = n[1]; o["disabled"] = n[2]; o["profilesOn"] = n[3]; o["read"] = true; }
            else o["read"] = false;
        }
        catch (Exception e) { Log.Write("firewall: " + e.Message); o["read"] = false; }
        return o;
    }

    // The fix: one elevated netsh run (one question from Windows) that removes the inbound rules for the game's programs and adds
    // one that allows each of them, on every network profile.
    public static async Task<(int code, string msg)> FixFirewall(GameDef g)
    {
        if (Store.IsRunning(g)) return (409, $"Close {g.Name} first.");
        var (dir, _) = Check.Install(g); if (dir == null) return (404, $"{g.Name} is not installed through Steam on this PC.");
        var progs = Programs(g, dir); if (progs.Length == 0) return (404, "The game's programs are missing. Verify the game's files in Steam first.");
        var netsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe");
        var parts = new List<string>();
        foreach (var p in progs)
        {
            parts.Add($"\"{netsh}\" advfirewall firewall delete rule name=all dir=in program=\"{p}\"");
            parts.Add($"\"{netsh}\" advfirewall firewall add rule name=\"{g.Name} ({Path.GetFileNameWithoutExtension(p)}, Callouts Helper)\" dir=in action=allow program=\"{p}\" enable=yes profile=any");
        }
        var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        try
        {
            using var pr = Process.Start(new ProcessStartInfo(cmd, "/d /c \"" + string.Join(" & ", parts) + "\"") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            await pr.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        }
        catch (System.ComponentModel.Win32Exception x) when (x.NativeErrorCode == 1223) { return (409, "Windows did not get the yes it needs, so nothing was changed."); }
        catch (Exception x) { Log.Write("firewall fix: " + x.Message); return (500, "The firewall could not be changed: " + x.Message); }
        var after = Firewall(g, dir); Log.Write($"firewall fix: allow {after["allow"]}, block {after["block"]}");
        return after["block"]?.GetValue<int>() == 0 && after["allow"]?.GetValue<int>() > 0 ? (200, "Windows Firewall now lets the game take connections.") : (500, "The rules were changed, but the firewall still does not show the game as allowed.");
    }

    // ---- programs beside the game (only these names are looked for; the list says what each is) ----
    static readonly (string proc, string name, string kind)[] Known =
    {
        ("RTSS", "RivaTuner Statistics Server", "overlay"), ("RTSSHooksLoader64", "RivaTuner Statistics Server", "overlay"), ("MSIAfterburner", "MSI Afterburner", "overlay"),
        ("Overwolf", "Overwolf", "overlay"), ("Medal", "Medal", "overlay"), ("obs64", "OBS Studio (game capture)", "capture"),
        ("NahimicSvc64", "Nahimic audio", "overlay"), ("NahimicSvc32", "Nahimic audio", "overlay"), ("SonicStudio3", "Sonic Studio", "overlay"),
        ("FPSMonitor", "FPS Monitor", "overlay"), ("PresentMon", "PresentMon", "overlay"), ("Lossless Scaling", "Lossless Scaling", "overlay"), ("LosslessScaling", "Lossless Scaling", "overlay"),
        ("cheatengine-x86_64", "Cheat Engine", "refused"), ("cheatengine-x86_64-SSE4-AVX2", "Cheat Engine", "refused"), ("ProcessHacker", "Process Hacker", "refused"), ("SystemInformer", "System Informer", "refused"),
        ("x64dbg", "x64dbg", "refused"), ("ida64", "IDA", "refused"), ("HttpDebuggerUI", "HTTP Debugger", "refused"), ("Fiddler", "Fiddler", "refused"), ("Wireshark", "Wireshark", "capture"),
    };
    static readonly string[] Vpn = { "WireGuard", "OpenVPN", "TAP-Windows", "NordLynx", "Mullvad", "ProtonVPN", "ExpressVPN", "Wintun", "Tailscale", "ZeroTier", "Hamachi", "Radmin VPN", "Cloudflare WARP", "Surfshark", "CyberGhost", "PIA", "Private Internet Access", "Windscribe", "Hotspot Shield", "Fortinet", "Cisco AnyConnect", "GlobalProtect" };
    public static JsonArray Beside()
    {
        var a = new JsonArray(); var seen = new HashSet<string>();
        foreach (var (proc, name, kind) in Known)
        {
            var any = Procs.Of(proc).Count > 0;
            if (any && seen.Add(name)) a.Add((JsonNode)new JsonObject { ["name"] = name, ["kind"] = kind });
        }
        try
        {
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                var v = Vpn.FirstOrDefault(x => n.Description.Contains(x, StringComparison.OrdinalIgnoreCase) || n.Name.Contains(x, StringComparison.OrdinalIgnoreCase));
                if (v != null && seen.Add("vpn:" + v)) a.Add((JsonNode)new JsonObject { ["name"] = v, ["kind"] = "vpn" });
            }
        }
        catch { }
        return a;
    }

    // ---- Windows ----
    [StructLayout(LayoutKind.Sequential)] struct MEMORYSTATUSEX { public uint dwLength, dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [StructLayout(LayoutKind.Sequential)] struct STORAGE_PROPERTY_QUERY { public int PropertyId, QueryType; public byte AdditionalParameters; }
    [StructLayout(LayoutKind.Sequential)] struct DEVICE_SEEK_PENALTY_DESCRIPTOR { public uint Version, Size; [MarshalAs(UnmanagedType.U1)] public bool IncursSeekPenalty; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, ref STORAGE_PROPERTY_QUERY inBuf, uint inSize, ref DEVICE_SEEK_PENALTY_DESCRIPTOR outBuf, uint outSize, out uint ret, IntPtr ov);
}
