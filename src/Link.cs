using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// Version 0.15.0: the player's own connection while a game runs, on unless turned off in the panel (owner, 22 December 2026: "the
// logging network is a bit hidden and should be opt out"). The game itself writes nothing about its connection that can be read, and
// its traffic is not touched. What this does is what "ping" does: one small packet a second to the player's own router and one to
// callouts.io (no other address), and it notes how long the answers take and which never come. That tells apart
//   - the player's home (the router itself answers late or not at all: Wi-Fi, a busy line),
//   - what comes after it (the router answers, callouts.io does not: the internet provider),
//   - and neither: then a kick or lag came from the match's host or the game.
// It cannot see the ping to the match's host. No administrator rights. Beside it, how much the whole PC sent and received, from
// Windows' own counters, so a download running beside the game shows.
public static class Link
{
    const string Far = "callouts.io";
    public static bool On => Settings.Str("watchNet") != "0";
    public static void Set(bool on) { Settings.SetStr("watchNet", on ? "" : "0"); Store.Changed(); Log.Write("connection view " + (on ? "on" : "off")); }

    public sealed class Meter : IDisposable
    {
        readonly CancellationTokenSource stop = new(); readonly object lk = new();
        readonly List<float> far = new(), near = new(); int farLost, farAll, nearLost, nearAll, spikes, row, rowNear; DateTime rowAt; float usual;
        readonly List<(DateTime at, double secs, bool home)> drops = new();
        readonly List<float> cut = new(); int cutLost, cutAll; float lastMs = -1, lastNear = -1;      // (since the last look: Cut)
        IPAddress? farIp, nearIp; NetworkInterface? nic; string kind = ""; long inB = -1, outB = -1; DateTime inAt; readonly List<double> down = new(), up = new();

        public static Meter? Open() { if (!On) return null; try { var m = new Meter(); _ = Task.Run(m.Loop); return m; } catch (Exception e) { Log.Write("connection view: " + e.Message); return null; } }

        // the network card the PC reaches the internet through, its router, and whether it is Wi-Fi
        async Task Find()
        {
            farIp = (await Dns.GetHostAddressesAsync(Far, AddressFamily.InterNetwork, stop.Token)).FirstOrDefault(); if (farIp == null) return;
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); s.Connect(farIp, 53);      // (sends nothing: Windows only picks the way out)
            var me = (s.LocalEndPoint as IPEndPoint)?.Address;
            nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(me)));
            nearIp = nic?.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            kind = nic?.NetworkInterfaceType switch { NetworkInterfaceType.Wireless80211 => "wifi", NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT => "cable", NetworkInterfaceType.Wwanpp or NetworkInterfaceType.Wwanpp2 => "mobile", null => "", _ => "other" };
        }

        static async Task<float> One(Ping p, IPAddress? ip)
        {
            if (ip == null) return -2;
            var t = System.Diagnostics.Stopwatch.GetTimestamp();
            try { var r = await p.SendPingAsync(ip, 1000, new byte[24]); return r.Status != IPStatus.Success ? -1 : r.RoundtripTime > 0 ? r.RoundtripTime : (float)Math.Min(1, System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds); } catch { return -1; }
        }

        async Task Loop()
        {
            using var a = new Ping(); using var b = new Ping(); var tries = 0;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var next = Task.Delay(1000, stop.Token);
                    // (not found yet, or a minute without a single answer: the PC may have moved to another network)
                    if (farIp == null || row >= 60 && row % 60 == 0) { try { await Find(); } catch (OperationCanceledException) { return; } catch { farIp ??= null; } }
                    if (farIp == null) { if (++tries > 30) await Task.Delay(30000, stop.Token); else await next; continue; }
                    var x = One(a, farIp); var y = One(b, nearIp); await Task.WhenAll(x, y); Take(x.Result, y.Result);
                    await next;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception e) { Log.Write("connection view: " + e.Message); return; }
            }
        }

        // --link-test "far,near;far,near;...": made-up answers in ms, -1 for none, -2 for no router; prints the summary (for tests)
        public static string Test(string l) { var m = new Meter { kind = "wifi" }; foreach (var p in l.Split(';')) { var v = p.Split('*'); var c = v[0].Split(','); for (var i = v.Length > 1 ? int.Parse(v[1]) : 1; i > 0; i--) m.Take(float.Parse(c[0]), float.Parse(c[1])); } return m.Summary(true)?.ToJsonString() ?? "null"; }

        void Take(float f, float n)
        {
            lock (lk)
            {
                if (n > -2) { nearAll++; if (n < 0) nearLost++; else { if (near.Count < 40000) near.Add(n); lastNear = n; } }
                farAll++; cutAll++;
                if (f < 0) { farLost++; cutLost++; if (row++ == 0) { rowAt = DateTime.UtcNow; rowNear = 0; } if (n == -1) rowNear++; lastMs = -1; return; }
                if (row >= 3) { drops.Add((rowAt, Math.Round((DateTime.UtcNow - rowAt).TotalSeconds), RouterAnswers && rowNear * 2 >= row)); if (drops.Count > 30) drops.RemoveAt(0); }
                row = 0; lastMs = f; if (far.Count < 40000) far.Add(f); cut.Add(f);
                // (a spike: an answer three times as slow as usual and at least 50 ms slower)
                if (far.Count >= 20) { if (far.Count % 20 == 0) usual = At(far, .5); if (usual > 0 && f > usual * 3 && f > usual + 50) spikes++; }
            }
        }
        // (some routers never answer a ping: that says nothing about them)
        bool RouterAnswers => nearAll > 0 && near.Count * 4 >= nearAll;
        static float At(List<float> l, double p) { var s = l.OrderBy(x => x).ToList(); return s[(int)Math.Min(s.Count - 1, Math.Floor(p * s.Count))]; }

        // what came since the last look (every 5 seconds): the usual time and the share lost, for the live view and each minute's row
        public (double? ms, double? lost, double? router, double? down, double? up) Cut()
        {
            double? d = null, u = null;
            try { if (nic?.GetIPStatistics() is { } st) { var t = DateTime.UtcNow; if (inB >= 0 && st.BytesReceived >= inB && (t - inAt).TotalSeconds is var s && s > .5) { d = (st.BytesReceived - inB) * 8 / s / 1e6; u = (st.BytesSent - outB) * 8 / s / 1e6; down.Add(d.Value); up.Add(u.Value); } inB = st.BytesReceived; outB = st.BytesSent; inAt = t; } } catch { }
            lock (lk)
            {
                if (cutAll == 0) return (null, null, null, d, u);
                var r = (cut.Count > 0 ? (double?)Math.Round(At(cut, .5), 1) : null, (double?)Math.Round(100.0 * cutLost / cutAll, 1), lastNear >= 0 && RouterAnswers ? (double?)Math.Round(lastNear, 1) : null, d == null ? null : (double?)Math.Round(d.Value, 1), u == null ? null : (double?)Math.Round(u.Value, 1));
                cut.Clear(); cutLost = cutAll = 0; return r;
            }
        }

        // the session so far; null: too little (under a minute, or no internet at all)
        public JsonObject? Summary(bool any)
        {
            lock (lk)
            {
                if (farAll < (any ? 5 : 60) || far.Count == 0) return null;
                var o = new JsonObject { ["n"] = farAll, ["ms"] = Math.Round(At(far, .5)), ["msHigh"] = Math.Round(At(far, .95)), ["lost"] = Math.Round(100.0 * farLost / farAll, 1), ["spikes"] = Math.Round(spikes / (farAll / 600.0), 1), ["via"] = kind };
                var home = false;
                if (RouterAnswers) { var nl = 100.0 * nearLost / nearAll; o["router"] = Math.Round(At(near, .5), 1); o["routerHigh"] = Math.Round(At(near, .95), 1); o["routerLost"] = Math.Round(nl, 1); home = nl >= 1 || At(near, .95) >= 40; }
                if (down.Count > 2) { o["down"] = Math.Round(down.OrderBy(x => x).ElementAt(down.Count / 2), 1); o["downHigh"] = Math.Round(down.OrderBy(x => x).ElementAt((int)(down.Count * .95)), 1); o["up"] = Math.Round(up.OrderBy(x => x).ElementAt(up.Count / 2), 1); }
                var ds = drops.ToList(); if (row >= 3) ds.Add((rowAt, Math.Round((DateTime.UtcNow - rowAt).TotalSeconds), RouterAnswers && rowNear * 2 >= row));
                o["drops"] = new JsonArray(ds.Select(d => (JsonNode?)new JsonObject { ["at"] = d.at.ToString("o"), ["secs"] = d.secs, ["home"] = d.home }).ToArray());
                // where the trouble was, if any: "home" (as far as the router), "line" (after it, or the router does not say), "" (none)
                var bad = 100.0 * farLost / farAll >= 1 || spikes / (farAll / 600.0) >= 6 || ds.Count > 0;
                o["where"] = !bad ? "" : home || ds.Any(d => d.home) ? "home" : RouterAnswers ? "line" : "own";
                return o;
            }
        }
        public void Dispose() { try { stop.Cancel(); } catch { } }
    }
}
