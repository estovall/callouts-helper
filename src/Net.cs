using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// Help with connection problems (version 0.5.0; owner, 21 December 2026, after players were kicked with "did not complete the
// anti-cheat handshake in time": "are we able to log traffic like that to be able to diagnose the issue"). Two tools, each only
// when the player turns it on, and nothing leaves the PC:
//   1. Detailed network log: lines in the player's own Engine.ini ([Core.Log]) that make the game write each step of
//      connecting, Epic's online services and the anti-cheat to its log. Written like every other change to that file (only
//      while the game is closed, with a copy kept first); turned off, the lines the helper added go and any it changed are
//      put back as they were.
//   2. Recording the connection: Windows' own packet monitor (pktmon, part of Windows 10 2004 and later) records the first
//      128 bytes of each packet (the addresses and ports; the game's traffic is encrypted) until the player stops it, or 15
//      minutes. It needs administrator rights: Windows asks once. The helper then lists who the PC talked to and when the
//      answers stopped. The recording stays in the helper's folder; it has internet addresses in it.
public static class Net
{
    // ---- 1. the detailed network log ----
    static readonly string[] Cats = { "LogNet", "LogHandshake", "LogEOSSDK", "LogEOS", "LogEOSShared", "LogSocketSubsystemEOS", "LogEOSAntiCheat", "LogAntiCheat", "LogOnline", "LogOnlineSession" };
    static string Saved => Path.Combine(App.DataDir, "netlog.json");       // what the helper changed: {key: the old value or null}

    static (string text, Encoding enc) Text(byte[]? b)
    {
        if (b == null) return ("", new UTF8Encoding(false));
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return (Encoding.Unicode.GetString(b, 2, b.Length - 2), Encoding.Unicode);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return (Encoding.UTF8.GetString(b, 3, b.Length - 3), new UTF8Encoding(true));
        return (Encoding.UTF8.GetString(b), new UTF8Encoding(false));
    }
    static byte[] Bytes(string s, Encoding enc) { var pre = enc.GetPreamble(); var body = enc.GetBytes(s); return pre.Concat(body).ToArray(); }

    // [Core.Log]'s lines: (start, end) line indexes of the section body, or (-1, -1)
    static (int a, int b) Section(List<string> lines)
    {
        var a = lines.FindIndex(l => l.Trim().Equals("[Core.Log]", StringComparison.OrdinalIgnoreCase)); if (a < 0) return (-1, -1);
        var b = a + 1; while (b < lines.Count && !lines[b].TrimStart().StartsWith("[")) b++;
        return (a + 1, b);
    }
    static string? ValueOf(List<string> lines, (int a, int b) s, string key)
    {
        if (s.a < 0) return null;
        for (var i = s.a; i < s.b; i++) { var l = lines[i]; var e = l.IndexOf('='); if (e > 0 && l[..e].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return l[(e + 1)..].Trim(); }
        return null;
    }

    public static bool LogOn(GameDef g)
    {
        var f = g.File("Engine.ini"); if (f == null) return false;
        var lines = Text(Store.Read(g, f)).text.Replace("\r\n", "\n").Split('\n').ToList(); var s = Section(lines);
        return Cats.All(c => string.Equals(ValueOf(lines, s, c), "Verbose", StringComparison.OrdinalIgnoreCase));
    }

    public static (int code, string msg) SetLog(GameDef g, bool on)
    {
        var f = g.File("Engine.ini"); if (f == null) return (404, "This game has no settings file the helper may change.");
        var cur = Store.Read(g, f); var (text, enc) = Text(cur); var crlf = text.Contains("\r\n") || cur == null;
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList(); if (lines.Count == 1 && lines[0] == "") lines.Clear();
        var s = Section(lines);
        var saved = File.Exists(Saved) ? JsonNode.Parse(File.ReadAllText(Saved)) as JsonObject ?? new JsonObject() : new JsonObject();
        if (on)
        {
            if (s.a < 0) { if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add(""); lines.Add("[Core.Log]"); s = (lines.Count, lines.Count); }
            foreach (var c in Cats)
            {
                var old = ValueOf(lines, s, c);
                if (string.Equals(old, "Verbose", StringComparison.OrdinalIgnoreCase)) continue;
                if (!saved.ContainsKey(c)) saved[c] = old;                                   // (null: the helper added the line)
                var idx = -1; for (var i = s.a; i < s.b; i++) { var e = lines[i].IndexOf('='); if (e > 0 && lines[i][..e].Trim().Equals(c, StringComparison.OrdinalIgnoreCase)) { idx = i; break; } }
                if (idx >= 0) lines[idx] = $"{c}=Verbose"; else { var at = s.b; while (at > s.a && lines[at - 1].Trim().Length == 0) at--; lines.Insert(at, $"{c}=Verbose"); s = (s.a, s.b + 1); }
            }
        }
        else
        {
            if (s.a >= 0)
                for (var i = s.b - 1; i >= s.a; i--)
                {
                    var e = lines[i].IndexOf('='); if (e <= 0) continue; var k = lines[i][..e].Trim();
                    var c = Cats.FirstOrDefault(x => x.Equals(k, StringComparison.OrdinalIgnoreCase)); if (c == null || !saved.ContainsKey(c)) continue;
                    var old = saved[c]?.GetValue<string>();
                    if (old == null) lines.RemoveAt(i); else lines[i] = $"{c}={old}";
                }
            saved = new JsonObject();
        }
        var outText = string.Join(crlf ? "\r\n" : "\n", lines); if (!outText.EndsWith("\n")) outText += crlf ? "\r\n" : "\n";
        var (r, msg) = Store.Write(g, f, Bytes(outText, enc), cur == null ? "none" : Store.Sha(cur), "Callouts Helper (network log)");
        if (r == Store.Put.Bad || r == Store.Put.Changed) return (409, msg);
        Directory.CreateDirectory(App.DataDir); File.WriteAllText(Saved, saved.ToJsonString());
        Log.Write($"network log {(on ? "on" : "off")} for {g.Name}");
        return (r == Store.Put.Waiting ? 202 : 200, msg);
    }

    // ---- 2. recording the connection ----
    static string CapRoot => Path.Combine(App.DataDir, "captures");
    static readonly object Gate = new();
    static string? recording;                                               // the folder of the recording under way
    static DateTime since;

    public static JsonObject State()
    {
        var o = new JsonObject();
        lock (Gate) if (recording != null) { if (File.Exists(Path.Combine(recording, "done")) || File.Exists(Path.Combine(recording, "failed"))) recording = null; else { o["recording"] = true; o["since"] = since.ToString("o"); } }
        var last = Directory.Exists(CapRoot) ? new DirectoryInfo(CapRoot).GetDirectories().OrderByDescending(d => d.Name).FirstOrDefault(d => File.Exists(Path.Combine(d.FullName, "summary.json"))) : null;
        if (last != null) { try { o["last"] = JsonNode.Parse(File.ReadAllText(Path.Combine(last.FullName, "summary.json"))); o["lastId"] = last.Name; } catch { } }
        return o;
    }

    public static async Task<(int code, string msg)> Start()
    {
        lock (Gate) if (recording != null) return (409, "A recording is already under way.");
        var pkt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pktmon.exe");
        if (!File.Exists(pkt)) return (404, "This version of Windows has no packet monitor (it came with Windows 10 version 2004).");
        var dir = Path.Combine(CapRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss")); Directory.CreateDirectory(dir);
        // one elevated PowerShell (one question from Windows) records until the helper leaves a "stop" file, or 15 minutes
        var ps = $@"$d = '{dir.Replace("'", "''")}'; $p = '{pkt}'
try {{
  & $p stop *> $null
  & $p start --capture --pkt-size 128 --file-name ""$d\capture.etl"" --file-size 512 *> ""$d\start.txt""
  if ($LASTEXITCODE -ne 0) {{ New-Item ""$d\failed"" -ItemType File | Out-Null; exit 1 }}
  New-Item ""$d\started"" -ItemType File | Out-Null
  $t = 0; while (-not (Test-Path ""$d\stop"") -and $t -lt 900) {{ Start-Sleep -Milliseconds 500; $t += 0.5 }}
  & $p stop *> ""$d\stop.txt""
  & $p etl2pcap ""$d\capture.etl"" --out ""$d\capture.pcapng"" *> ""$d\convert.txt""
  Remove-Item ""$d\capture.etl"" -ErrorAction SilentlyContinue
  New-Item ""$d\done"" -ItemType File | Out-Null
}} catch {{ New-Item ""$d\failed"" -ItemType File -Force | Out-Null }}";
        var enc = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {enc}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception x) when (x.NativeErrorCode == 1223) { try { Directory.Delete(dir, true); } catch { } return (409, "Windows did not get the yes it needs, so nothing is recorded."); }
        for (var i = 0; i < 60; i++)
        {
            if (File.Exists(Path.Combine(dir, "started"))) { lock (Gate) { recording = dir; since = DateTime.UtcNow; } Log.Write("recording the connection: " + dir); return (200, "Recording."); }
            if (File.Exists(Path.Combine(dir, "failed"))) { var why = File.Exists(Path.Combine(dir, "start.txt")) ? File.ReadAllText(Path.Combine(dir, "start.txt")).Trim() : ""; return (500, "Windows' packet monitor did not start. " + (why.Length > 300 ? why[..300] : why)); }
            await Task.Delay(500);
        }
        return (500, "Windows' packet monitor did not start in time.");
    }

    public static async Task<(int code, string msg)> Stop()
    {
        string? dir; lock (Gate) dir = recording; if (dir == null) return (409, "Nothing is being recorded.");
        File.WriteAllText(Path.Combine(dir, "stop"), "");
        for (var i = 0; i < 240 && !File.Exists(Path.Combine(dir, "done")) && !File.Exists(Path.Combine(dir, "failed")); i++) await Task.Delay(500);
        lock (Gate) recording = null;
        var pcap = Path.Combine(dir, "capture.pcapng"); if (!File.Exists(pcap)) return (500, "The recording could not be saved.");
        try { var sum = Summarize(pcap, since); File.WriteAllText(Path.Combine(dir, "summary.json"), sum.ToJsonString()); }
        catch (Exception e) { Log.Write("capture summary: " + e.Message); return (500, "The recording is saved, but could not be read: " + e.Message); }
        return (200, "The recording is saved.");
    }
    public static bool Open(string id)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^\\d{8}-\\d{6}$")) return false;
        var d = Path.Combine(CapRoot, id); if (!Directory.Exists(d)) return false; Ui.Open(d); return true;
    }

    // Who the PC talked to: per remote address, port and protocol, packets out and in, when they started and ended, and the
    // longest wait for an answer. (The packet monitor records a packet at several points on its way: copies of one packet,
    // seen within 20 ms with the same addresses, ports, length and IP id, are counted once.)
    public static JsonObject Summarize(string pcapng, DateTime from)
    {
        var mine = new HashSet<string>(NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address.ToString()));
        var flows = new Dictionary<string, Flow>(); var seen = new Dictionary<string, long>(); long packets = 0;
        var b = File.ReadAllBytes(pcapng); var pos = 0; var link = new List<int>(); var le = true; double res = 1e-6;
        while (pos + 12 <= b.Length)
        {
            var type = BitConverter.ToUInt32(b, pos); var len = (int)BitConverter.ToUInt32(b, pos + 4); if (len < 12 || pos + len > b.Length) break;
            if (type == 0x0A0D0D0A) { le = BitConverter.ToUInt32(b, pos + 8) == 0x1A2B3C4D; link.Clear(); }
            else if (type == 1) { link.Add(BitConverter.ToUInt16(b, pos + 8)); }
            else if (type == 6 && le)
            {
                var iface = (int)BitConverter.ToUInt32(b, pos + 8); var ts = ((ulong)BitConverter.ToUInt32(b, pos + 12) << 32) | BitConverter.ToUInt32(b, pos + 16);
                var cap = (int)BitConverter.ToUInt32(b, pos + 20); var data = pos + 28;
                var lt = iface < link.Count ? link[iface] : 1;
                Packet(b, data, Math.Min(cap, len - 28), lt, (long)(ts * res * 1000), mine, flows, seen, ref packets);
            }
            pos += len;
        }
        var list = flows.Values.OrderByDescending(f => f.Out + f.In).Take(20).Select(f => (JsonNode)new JsonObject
        {
            ["proto"] = f.Proto, ["addr"] = f.Addr, ["port"] = f.Port, ["out"] = f.Out, ["in"] = f.In,
            ["first"] = DateTimeOffset.FromUnixTimeMilliseconds(f.First).UtcDateTime.ToString("o"), ["last"] = DateTimeOffset.FromUnixTimeMilliseconds(f.Last).UtcDateTime.ToString("o"),
            ["lastIn"] = f.LastIn > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(f.LastIn).UtcDateTime.ToString("o") : null,
            ["gap"] = Math.Round(f.Gap / 1000.0, 1),                                            // the longest time it sent with no answer, seconds
        }).ToArray();
        return new JsonObject { ["from"] = from.ToString("o"), ["to"] = DateTime.UtcNow.ToString("o"), ["packets"] = packets, ["flows"] = new JsonArray(list) };
    }
    sealed class Flow { public string Proto = "", Addr = ""; public int Port; public long Out, In, First, Last, LastIn, LastOut, Gap, WaitFrom; }
    static void Packet(byte[] b, int p, int n, int linkType, long ms, HashSet<string> mine, Dictionary<string, Flow> flows, Dictionary<string, long> seen, ref long packets)
    {
        if (linkType == 1) { if (n < 14) return; var et = (b[p + 12] << 8) | b[p + 13]; p += 14; n -= 14; if (et == 0x8100 && n >= 4) { et = (b[p + 2] << 8) | b[p + 3]; p += 4; n -= 4; } if (et != 0x0800 && et != 0x86DD) return; }
        else if (linkType != 101 && linkType != 228 && linkType != 229) return;      // (raw IP)
        if (n < 20) return;
        int ver = b[p] >> 4, proto, hl, ipid = 0, total; IPAddress src, dst;
        if (ver == 4) { hl = (b[p] & 15) * 4; proto = b[p + 9]; ipid = (b[p + 4] << 8) | b[p + 5]; total = (b[p + 2] << 8) | b[p + 3]; src = new IPAddress(b.AsSpan(p + 12, 4)); dst = new IPAddress(b.AsSpan(p + 16, 4)); }
        else if (ver == 6 && n >= 40) { hl = 40; proto = b[p + 6]; total = ((b[p + 4] << 8) | b[p + 5]) + 40; src = new IPAddress(b.AsSpan(p + 8, 16)); dst = new IPAddress(b.AsSpan(p + 24, 16)); }
        else return;
        if (proto != 6 && proto != 17) return; if (n < hl + 4) return;
        int sp = (b[p + hl] << 8) | b[p + hl + 1], dp = (b[p + hl + 2] << 8) | b[p + hl + 3];
        string s = src.ToString(), d = dst.ToString(); bool outgoing = mine.Contains(s) && !mine.Contains(d), incoming = mine.Contains(d) && !mine.Contains(s);
        if (!outgoing && !incoming) return;
        var dup = $"{s}|{d}|{sp}|{dp}|{total}|{ipid}|{proto}";
        if (seen.TryGetValue(dup, out var at) && ms - at < 20) return; seen[dup] = ms;
        packets++;
        var key = $"{proto}|{(outgoing ? d : s)}|{(outgoing ? dp : sp)}";
        if (!flows.TryGetValue(key, out var f)) flows[key] = f = new Flow { Proto = proto == 17 ? "UDP" : "TCP", Addr = outgoing ? d : s, Port = outgoing ? dp : sp, First = ms };
        f.Last = ms;
        if (outgoing) { f.Out++; if (f.WaitFrom == 0 || ms - f.LastOut > 5000) f.WaitFrom = ms; else f.Gap = Math.Max(f.Gap, ms - f.WaitFrom); f.LastOut = ms; }      // (only while it keeps sending: a pause of its own is not a wait)
        else { f.In++; f.LastIn = ms; f.WaitFrom = 0; }
    }
}
