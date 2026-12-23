using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// A very small web server on this PC only (127.0.0.1), for callouts.io's pages to talk to.
// - Only pages from callouts.io get an answer (the browser says where a page is from, in "Origin").
// - Asked for by another name than 127.0.0.1 or localhost (a trick some sites use to reach programs on a PC), it answers nothing.
// - Everything except "hello" and "pair" needs the key this browser got from "pair". A callouts.io page gets one without a
//   question: the browser itself asks the player before a site may reach programs on the PC, and only callouts.io is answered.
public static class Server
{
    public static int Port { get; private set; }
    public static DateTime LastSeen = DateTime.MinValue;                // (the last answer to a connected callouts.io page)
    static TcpListener? listener;

    public static bool Start()
    {
        foreach (var p in App.Ports)
        {
            try { var l = new TcpListener(IPAddress.Loopback, p); l.Start(); listener = l; Port = p; break; }
            catch (SocketException) { }
        }
        if (listener == null) { Log.Write("no free port"); return false; }
        Log.Write($"listening on 127.0.0.1:{Port}");
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(() => Serve(c));
            }
        });
        return true;
    }

    sealed class Req
    {
        public string Method = "", Path = "", Origin = "";
        public Dictionary<string, string> Query = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = Array.Empty<byte>();
        public bool Local;                                                // (asked by the helper's own panel, not over the network)
    }

    static async Task Serve(TcpClient c)
    {
        using var _ = c; c.NoDelay = true;
        var s = c.GetStream(); s.ReadTimeout = 15000;
        try
        {
            for (var n = 0; n < 50; n++)                                  // (keep-alive: a few requests on one connection)
            {
                var q = await ReadReq(s); if (q == null) return;
                await Handle(q, s);
                if (q.Headers.TryGetValue("connection", out var cn) && cn.Equals("close", StringComparison.OrdinalIgnoreCase)) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        catch (Exception e) { Log.Write("serve: " + e.Message); }
    }

    static void Target(Req q, string target)
    {
        var qi = target.IndexOf('?');
        q.Path = qi < 0 ? target : target[..qi];
        if (qi >= 0)
            foreach (var kv in target[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var e = kv.IndexOf('='); var k = Uri.UnescapeDataString(e < 0 ? kv : kv[..e]); var v = e < 0 ? "" : Uri.UnescapeDataString(kv[(e + 1)..].Replace('+', ' '));
                q.Query[k] = v;
            }
    }

    // The same questions, asked from inside the helper by the callouts.io page its panel shows (Advice.cs): no port, no key.
    public static async Task<(int status, string sha, byte[] body)> Local(string method, string target, byte[] body)
    {
        var q = new Req { Method = method.ToUpperInvariant(), Origin = App.Site, Body = body, Local = true }; Target(q, target); q.Headers["host"] = $"127.0.0.1:{Port}";
        using var ms = new MemoryStream(); await Handle(q, ms); var all = ms.ToArray(); var end = all.AsSpan().IndexOf("\r\n\r\n"u8); if (end < 0) return (500, "", Array.Empty<byte>());
        var head = Encoding.ASCII.GetString(all, 0, end).Split("\r\n");
        return (int.Parse(head[0].Split(' ')[1]), head.FirstOrDefault(l => l.StartsWith("X-Sha256: "))?[10..] ?? "", all[(end + 4)..]);
    }

    static async Task<Req?> ReadReq(NetworkStream s)
    {
        var head = new MemoryStream(); var last4 = 0;
        var one = new byte[1];
        while (true)
        {
            var r = await s.ReadAsync(one.AsMemory(0, 1)); if (r == 0) return null;
            head.WriteByte(one[0]); last4 = (last4 << 8) | one[0];
            if ((last4 & 0xFFFFFFFF) == 0x0D0A0D0A) break;
            if (head.Length > 16384) return null;
        }
        var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
        var first = lines[0].Split(' '); if (first.Length < 3) return null;
        var q = new Req { Method = first[0].ToUpperInvariant() };
        Target(q, first[1]);
        foreach (var l in lines.Skip(1)) { var i = l.IndexOf(':'); if (i > 0) q.Headers[l[..i].Trim()] = l[(i + 1)..].Trim(); }
        q.Origin = q.Headers.TryGetValue("origin", out var o) ? o : "";
        if (q.Headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var len) && len > 0)
        {
            if (len > 8 << 20) return null;
            q.Body = new byte[len]; var got = 0;
            while (got < len) { var r = await s.ReadAsync(q.Body.AsMemory(got, len - got)); if (r == 0) return null; got += r; }
        }
        return q;
    }

    static bool OriginOk(string o) => o == App.Site || Settings.ExtraOrigins.Contains(o);
    static bool HostOk(Req q) => q.Headers.TryGetValue("host", out var h) && (h == $"127.0.0.1:{Port}" || h == $"localhost:{Port}");

    static async Task Send(Stream s, Req q, int code, byte[] body, string type, Dictionary<string, string>? extra = null)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {Reason(code)}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n");
        if (OriginOk(q.Origin))
        {
            sb.Append($"Access-Control-Allow-Origin: {q.Origin}\r\nVary: Origin\r\nAccess-Control-Expose-Headers: X-Sha256, X-Helper-Version\r\n");
            if (q.Method == "OPTIONS")
            {
                sb.Append("Access-Control-Allow-Methods: GET, POST, PUT, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type, X-Callouts-Token\r\nAccess-Control-Max-Age: 600\r\n");
                if (q.Headers.ContainsKey("access-control-request-private-network")) sb.Append("Access-Control-Allow-Private-Network: true\r\n");
            }
        }
        sb.Append($"X-Helper-Version: {App.Version}\r\n");
        if (extra != null) foreach (var kv in extra) sb.Append($"{kv.Key}: {kv.Value}\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString())); if (body.Length > 0) await s.WriteAsync(body);
    }
    static string Reason(int c) => c switch { 200 => "OK", 202 => "Accepted", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 409 => "Conflict", 423 => "Locked", 429 => "Too Many Requests", _ => "Error" };
    static Task Json(Stream s, Req q, int code, JsonNode o) => Send(s, q, code, Encoding.UTF8.GetBytes(o.ToJsonString()), "application/json; charset=utf-8");
    static Task Err(Stream s, Req q, int code, string msg, string? why = null) => Json(s, q, code, new JsonObject { ["error"] = msg, ["why"] = why });

    static async Task Handle(Req q, Stream s)
    {
        if (!HostOk(q)) { await Send(s, q, 403, Array.Empty<byte>(), "text/plain"); return; }
        if (!OriginOk(q.Origin)) { await Send(s, q, 403, Encoding.UTF8.GetBytes("Callouts Helper answers only callouts.io."), "text/plain; charset=utf-8"); return; }
        if (q.Method == "OPTIONS") { await Send(s, q, 204, Array.Empty<byte>(), "text/plain"); return; }

        var token = q.Headers.TryGetValue("x-callouts-token", out var t) ? t : null;
        var paired = q.Local || Settings.TokenOk(token);
        if (paired && !q.Local) LastSeen = DateTime.UtcNow;                         // (for the tray icon's hover text: a callouts.io page is talking to the helper)

        if (q.Path == "/v1/hello" && q.Method == "GET")
        {
            await Json(s, q, 200, new JsonObject { ["app"] = "callouts-helper", ["version"] = App.Version, ["paired"] = paired });
            return;
        }
        if (q.Path == "/v1/pair" && q.Method == "POST")
        {
            if (paired) { await Json(s, q, 200, new JsonObject { ["token"] = token }); return; }
            await Json(s, q, 200, new JsonObject { ["token"] = Settings.NewToken() });
            Log.Write("a browser was connected");
            return;
        }
        if (!paired) { await Err(s, q, 401, "Allow this browser in Callouts Helper first.", "pair"); return; }

        // ---- paired ----
        if (q.Path == "/v1/games" && q.Method == "GET")
        {
            var a = new JsonArray(); foreach (var g in Games.All) a.Add((JsonNode)Store.Describe(g));
            await Json(s, q, 200, new JsonObject { ["rev"] = Store.Rev, ["games"] = a, ["version"] = App.Version }); return;
        }
        if (q.Path == "/v1/wait" && q.Method == "GET")
        {
            long.TryParse(q.Query.GetValueOrDefault("rev"), out var since);
            await Json(s, q, 200, new JsonObject { ["rev"] = await Store.Wait(since, TimeSpan.FromSeconds(25)) }); return;
        }
        if (q.Path == "/v1/status" && q.Method == "GET")                 // only whether each game is running (for matchmaking's "ready")
        {
            var a = new JsonObject(); foreach (var g in Games.All) a[g.Id] = Store.IsRunning(g);
            await Json(s, q, 200, new JsonObject { ["running"] = a }); return;
        }

        // starting, joining and restarting a game (through Steam; see Play.cs)
        if ((q.Path == "/v1/launch" || q.Path == "/v1/join" || q.Path == "/v1/restart") && q.Method == "POST")
        {
            var pg = Games.Get(q.Query.GetValueOrDefault("game"));
            if (pg == null) { await Err(s, q, 404, "Callouts Helper does not know that game.", "unknown"); return; }
            if (q.Path == "/v1/launch")
            {
                var already = Store.IsRunning(pg); if (!already) Play.Launch(pg);
                await Json(s, q, 200, new JsonObject { ["done"] = true, ["already"] = already }); return;
            }
            if (q.Path == "/v1/join")
            {
                var url = q.Query.GetValueOrDefault("url") ?? "";
                if (!Play.JoinOk(pg, url)) { await Err(s, q, 400, $"That is not a {pg.Name} lobby.", "bad"); return; }
                Play.Join(pg, url); await Json(s, q, 200, new JsonObject { ["done"] = true }); return;
            }
            // restart: only to put in a change that waits for the game to close
            if (!pg.Files.Any(f => Store.PendingOf(pg, f) != null)) { await Err(s, q, 409, "No change is waiting for the game.", "nothing"); return; }
            if (!Play.Restart(pg)) { await Err(s, q, 409, $"{pg.Name} is already restarting.", "busy"); return; }
            await Json(s, q, 202, new JsonObject { ["done"] = false, ["restarting"] = true }); return;
        }

        // "Check my game" and its fixes (Check.cs); each fix only when the player presses it on the page
        if (q.Path.StartsWith("/v1/check") || q.Path == "/v1/pc" || q.Path == "/v1/sessions" || q.Path == "/v1/live" || q.Path == "/v1/net" || q.Path == "/v1/fps" || q.Path == "/v1/mark" || q.Path == "/v1/events" || q.Path.StartsWith("/v1/fix/") || q.Path.StartsWith("/v1/aside") || q.Path == "/v1/gamelog" || q.Path.StartsWith("/v1/crash") || q.Path.StartsWith("/v1/capture"))
        {
            var cg = Games.Get(q.Query.GetValueOrDefault("game"));
            if (cg == null) { await Err(s, q, 404, "Callouts Helper does not know that game.", "unknown"); return; }
            if (q.Path == "/v1/events" && q.Method == "GET") { long.TryParse(q.Query.GetValueOrDefault("since"), out var since); await Json(s, q, 200, new JsonObject { ["events"] = Auto.Events(since) }); return; }      // (0.7.0)
            if (q.Path == "/v1/sessions" && q.Method == "GET") { await Json(s, q, 200, new JsonObject { ["sessions"] = Sessions.List(cg), ["mark"] = Sessions.Mark(cg), ["now"] = Sessions.Snapshot(cg), ["fps"] = Frames.State(), ["net"] = Link.On }); return; }      // (0.12.0: how each session went)
            if (q.Path == "/v1/live" && q.Method == "GET") { await Json(s, q, 200, Sessions.Live(cg)); return; }      // (0.15.0: this moment's numbers)
            if (q.Path == "/v1/net" && q.Method == "POST") { Link.Set(q.Query.GetValueOrDefault("on") == "1"); await Json(s, q, 200, new JsonObject { ["done"] = true, ["net"] = Link.On }); return; }      // (0.15.0: the connection view, on or off)
            if (q.Path == "/v1/fps" && q.Method == "GET") { await Json(s, q, 200, Frames.State()); return; }      // (0.13.0: real frame rates, on or off; only when the player presses it)
            if (q.Path == "/v1/fps" && q.Method == "POST") { var (code, msg) = await Frames.Set(q.Query.GetValueOrDefault("on") == "1"); await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["say"] = msg, ["fps"] = Frames.State() }) : Err(s, q, code, msg, "fps")); return; }
            if (q.Path == "/v1/mark" && q.Method == "POST") { var ok = Sessions.SetMark(cg, q.Query.GetValueOrDefault("by") ?? "", q.Query.GetValueOrDefault("v") ?? ""); await (ok ? Json(s, q, 200, new JsonObject { ["done"] = true }) : Err(s, q, 400, "Not a change this helper knows.", "bad")); return; }
            if (q.Path == "/v1/pc" && q.Method == "GET") { var (pdir, _) = Check.Install(cg); await Json(s, q, 200, Pc.Details(pdir)); return; }      // (0.6.1: for the settings page's Optimize, without a whole check)
            if (q.Path == "/v1/check" && q.Method == "GET") { var st = Check.StateOf(cg); st["asides"] = Check.Asides(cg); st["crashes"] = Check.Crashes(cg); st["netlog"] = Net.LogOn(cg); st["capture"] = Net.State(); st["wrongCard"] = Sessions.WrongCard(cg); await Json(s, q, 200, st); return; }
            if (q.Path == "/v1/fix/gpu" && q.Method == "POST") { var (code, msg) = Sessions.PreferCard(cg); await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["say"] = msg }) : Err(s, q, code, msg, "gpu")); return; }
            if (q.Path == "/v1/fix/firewall" && q.Method == "POST")
            {
                var (code, msg) = await Pc.FixFirewall(cg);
                await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["say"] = msg }) : Err(s, q, code, msg, "firewall")); return;
            }
            if (q.Path == "/v1/fix/netlog" && q.Method == "POST")
            {
                var (code, msg) = Net.SetLog(cg, q.Query.GetValueOrDefault("on") == "1");
                await (code is 200 or 202 ? Json(s, q, code, new JsonObject { ["done"] = code == 200, ["waiting"] = code == 202, ["say"] = msg }) : Err(s, q, code, msg, "netlog")); return;
            }
            if (q.Path == "/v1/capture/start" && q.Method == "POST") { var (code, msg) = await Net.Start(); await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true }) : Err(s, q, code, msg, "capture")); return; }
            if (q.Path == "/v1/capture/stop" && q.Method == "POST") { var (code, msg) = await Net.Stop(); await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true }) : Err(s, q, code, msg, "capture")); return; }
            if (q.Path == "/v1/capture/open" && q.Method == "POST") { var ok = Net.Open(q.Query.GetValueOrDefault("id") ?? ""); await (ok ? Json(s, q, 200, new JsonObject { ["done"] = true }) : Err(s, q, 404, "That recording is not there any more.", "missing")); return; }
            if (q.Path == "/v1/crash/open" && q.Method == "POST") { var ok = Check.OpenCrash(cg, q.Query.GetValueOrDefault("id") ?? ""); await (ok ? Json(s, q, 200, new JsonObject { ["done"] = true }) : Err(s, q, 404, "That crash is not there any more.", "missing")); return; }
            if (q.Path == "/v1/check/start" && q.Method == "POST")
            {
                var started = Check.Start(cg, q.Query.GetValueOrDefault("full") == "1");
                await Json(s, q, started ? 202 : 409, new JsonObject { ["started"] = started }); return;
            }
            if (q.Path == "/v1/fix/aside" && q.Method == "POST")
            {
                var paths = new List<string>();
                try { if (JsonNode.Parse(q.Body)?["paths"] is JsonArray pa) foreach (var p in pa) if (p?.GetValue<string>() is { Length: > 0 } ps) paths.Add(ps); } catch { }
                var (code, msg, moved) = Check.SetAside(cg, paths);
                await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["moved"] = moved, ["say"] = msg }) : Err(s, q, code, msg, "aside")); return;
            }
            if (q.Path == "/v1/aside/back" && q.Method == "POST")
            {
                var (code, msg) = Check.PutBack(cg, q.Query.GetValueOrDefault("id") ?? "");
                await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["say"] = msg }) : Err(s, q, code, msg, "back")); return;
            }
            if (q.Path == "/v1/fix/verify" && q.Method == "POST") { Check.Verify(cg); await Json(s, q, 200, new JsonObject { ["done"] = true }); return; }
            if (q.Path == "/v1/fix/eac" && q.Method == "POST")
            {
                var (code, msg) = await Check.RepairEac(cg);
                await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["say"] = msg }) : Err(s, q, code, msg, "eac")); return;
            }
            if (q.Path == "/v1/fix/caches" && q.Method == "POST")
            {
                var (code, msg) = Check.ClearCaches(cg);
                await (code == 200 ? Json(s, q, 200, new JsonObject { ["done"] = true, ["say"] = msg }) : Err(s, q, code, msg, "caches")); return;
            }
            if (q.Path == "/v1/gamelog" && q.Method == "GET")
            {
                var (text, name) = Check.GameLog(cg);
                if (text == null) { await Err(s, q, 404, $"{cg.Name} has not written a log yet. Start it once.", "missing"); return; }
                await Json(s, q, 200, new JsonObject { ["name"] = name, ["text"] = text }); return;
            }
            await Err(s, q, 404, "Not here.", "path"); return;
        }

        var game = Games.Get(q.Query.GetValueOrDefault("game")); var file = game?.File(q.Query.GetValueOrDefault("name") ?? "");
        if (game == null || file == null) { await Err(s, q, 404, "Callouts Helper does not look at that file.", "unknown"); return; }

        if (q.Path == "/v1/file" && q.Method == "GET")
        {
            var b = Store.Read(game, file); if (b == null) { await Err(s, q, 404, $"{file.Name} is not there yet. Start {game.Name} once.", "missing"); return; }
            await Send(s, q, 200, b, "application/octet-stream", new() { ["X-Sha256"] = Store.Sha(b) }); return;
        }
        if (q.Path == "/v1/file" && q.Method == "PUT")
        {
            var baseSha = q.Query.GetValueOrDefault("base") ?? "";
            if (baseSha.Length == 0) { await Err(s, q, 400, "Missing the file it was made from.", "base"); return; }
            var (r, msg) = Store.Write(game, file, q.Body, baseSha);
            await (r switch
            {
                Store.Put.Written => Json(s, q, 200, new JsonObject { ["done"] = true, ["sha"] = Store.Sha(q.Body) }),
                Store.Put.Waiting => Json(s, q, 202, new JsonObject { ["done"] = false, ["waiting"] = true, ["say"] = msg }),
                Store.Put.Changed => Err(s, q, 409, msg, "changed"),
                _ => Err(s, q, 400, msg, "bad"),
            });
            if (r == Store.Put.Written) Ui.Say($"callouts.io changed {file.Name} in {game.Name}.");
            return;
        }
        if (q.Path == "/v1/pending/cancel" && q.Method == "POST") { Store.CancelPending(game, file); await Json(s, q, 200, new JsonObject { ["done"] = true }); return; }
        if (q.Path == "/v1/history" && q.Method == "GET")
        {
            var a = new JsonArray();
            foreach (var v in Store.History(game, file).AsEnumerable().Reverse()) a.Add((JsonNode)new JsonObject { ["id"] = v.Id, ["at"] = v.At.ToString("o"), ["who"] = v.Who, ["sha12"] = v.Sha12, ["size"] = v.Size });
            await Json(s, q, 200, new JsonObject { ["versions"] = a }); return;
        }
        if (q.Path == "/v1/version" && q.Method == "GET")
        {
            var b = Store.VersionBytes(game, file, q.Query.GetValueOrDefault("id") ?? ""); if (b == null) { await Err(s, q, 404, "That version is not kept any more.", "missing"); return; }
            await Send(s, q, 200, b, "application/octet-stream", new() { ["X-Sha256"] = Store.Sha(b) }); return;
        }
        if (q.Path == "/v1/restore" && q.Method == "POST")
        {
            var (r, msg) = Store.Restore(game, file, q.Query.GetValueOrDefault("id") ?? "");
            await (r switch
            {
                Store.Put.Written => Json(s, q, 200, new JsonObject { ["done"] = true }),
                Store.Put.Waiting => Json(s, q, 202, new JsonObject { ["done"] = false, ["waiting"] = true, ["say"] = msg }),
                _ => Err(s, q, 400, msg, "bad"),
            });
            return;
        }
        await Err(s, q, 404, "Not here.", "path");
    }
}
