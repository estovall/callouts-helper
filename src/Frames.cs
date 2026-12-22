using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace CalloutsHelper;

// Version 0.13.0: real frame rates, only when the player turns them on (owner, 21 December 2026: "go ahead with the real frame rates,
// opt-in"). Windows itself notes each finished picture a program hands to the screen (its DXGI events, the ones PresentMon reads), but
// tells only administrators and the members of its group "Performance Log Users". Turning it on puts this Windows user in that group:
// one question from Windows, and it counts from the next sign-in. Turning it off takes the user out again, if this helper put them in.
// The helper itself never runs as administrator. Nothing here opens or reads the game: Windows sends the time of each picture.
public static class Frames
{
    static readonly SecurityIdentifier Group = new("S-1-5-32-559");
    const string SessionName = "CalloutsHelperFrames";
    static readonly object Gate = new(); static int lastError;

    public static bool On => Settings.Str("fps") == "1";
    // whether this sign-in may ask Windows for the events (an administrator's program may too: only when testing, the helper never is one)
    static bool Allowed() { using var me = WindowsIdentity.GetCurrent(); return me.Groups?.Contains(Group) == true || new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator); }
    // "off"; "signout": on, waiting for the player to sign out of Windows and in again; "on"; "refused": Windows still says no (code)
    public static JsonObject State()
    {
        var s = !On ? "off" : !Allowed() ? "signout" : lastError != 0 ? "refused" : "on";
        return new JsonObject { ["state"] = s, ["code"] = s == "refused" ? lastError : null, ["free"] = !On && Allowed() };      // (free: this user is in the group already, no question from Windows)
    }

    public static async Task<(int code, string msg)> Set(bool on)
    {
        if (on)
        {
            if (!Allowed() && !Member())
            {
                var (c, m) = await Change("/add"); if (c != 200) return (c, m);
                if (!Member()) return (500, "Windows ran the change, but your user is not in the group. Frame rates stay off.");
                Settings.SetStr("fpsAdded", "1");
            }
            Settings.SetStr("fps", "1"); lastError = 0; Store.Changed(); Log.Write("frame rates on");
            return (200, Allowed() ? "Frame rates are on. They show after your next session." : "Almost done: sign out of Windows and in again, or restart the PC. Frame rates show after the next session.");
        }
        if (Settings.Str("fpsAdded") == "1" && Member())
        {
            var (c, m) = await Change("/delete"); if (c != 200) return (c, m);
            if (Member()) return (500, "Windows did not take your user out of the group.");
        }
        Settings.SetStr("fpsAdded", ""); Settings.SetStr("fps", ""); lastError = 0; Store.Changed(); Log.Write("frame rates off");
        return (200, "Frame rates are off, and your Windows user is as it was before.");
    }

    static async Task<(int code, string msg)> Change(string what)
    {
        try
        {
            var name = ((NTAccount)Group.Translate(typeof(NTAccount))).Value; name = name[(name.IndexOf('\\') + 1)..];      // (its name in this Windows' language)
            using var me = WindowsIdentity.GetCurrent();
            var net = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "net.exe");
            using var p = Process.Start(new ProcessStartInfo(net, $"localgroup \"{name}\" \"{me.Name}\" {what}") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); Log.Write($"group {what}: {p.ExitCode}");
            return (200, "");
        }
        catch (System.ComponentModel.Win32Exception x) when (x.NativeErrorCode == 1223) { return (409, "Windows did not get the yes it needs, so nothing was changed."); }
        catch (Exception x) { Log.Write("frame rates: " + x.Message); return (500, "Windows could not make the change: " + x.Message); }
    }

    // is this user in the group (whether or not this sign-in knows it yet)
    static bool Member()
    {
        try
        {
            var name = ((NTAccount)Group.Translate(typeof(NTAccount))).Value; name = name[(name.IndexOf('\\') + 1)..]; using var me = WindowsIdentity.GetCurrent();
            if (NetLocalGroupGetMembers(null, name, 0, out var buf, -1, out var n, out _, IntPtr.Zero) != 0) return false;
            try { for (var i = 0; i < n; i++) if (new SecurityIdentifier(Marshal.ReadIntPtr(buf, i * IntPtr.Size)).Equals(me.User!)) return true; return false; }
            finally { NetApiBufferFree(buf); }
        }
        catch (Exception e) { Log.Write("group: " + e.Message); return false; }
    }

    // ---- the pictures of one running game. Cut() gives those since the last Cut, as the milliseconds between them.
    public sealed class Meter : IDisposable
    {
        public readonly int Pid; ulong session, trace; readonly Dictionary<ulong, (long last, List<float> ms)> chains = new(); readonly object lk = new();
        readonly Callback cb; IntPtr nameMem, logMem; Thread? th;
        delegate void Callback(IntPtr rec);

        public static Meter? Open(int pid)
        {
            if (!On || !Allowed()) return null;
            try { var m = new Meter(pid); if (lastError != 0) { lastError = 0; Store.Changed(); } return m; }
            catch (System.ComponentModel.Win32Exception e) { Log.Write($"frame rates: Windows said {e.NativeErrorCode}"); lastError = e.NativeErrorCode; Store.Changed(); return null; }
        }

        Meter(int pid)
        {
            Pid = pid; cb = Event; var props = Props();
            try
            {
                var r = StartTraceW(out session, SessionName, props);
                if (r == 183) { ControlTraceW(0, SessionName, props, 1 /* stop: one left by a helper that was ended */); Marshal.FreeHGlobal(props); props = Props(); r = StartTraceW(out session, SessionName, props); }
                if (r != 0) throw new System.ComponentModel.Win32Exception(r);
            }
            finally { Marshal.FreeHGlobal(props); }
            try { Enable(); Consume(); } catch { Stop(); throw; }
        }

        static IntPtr Props()
        {
            const int size = 120 + 2 * 128; var p = Marshal.AllocHGlobal(size); for (var i = 0; i < size; i += 8) Marshal.WriteInt64(p, i, 0);
            Marshal.WriteInt32(p, 0, size); Marshal.WriteInt32(p, 40, 1 /* the precise clock */); Marshal.WriteInt32(p, 44, 0x20000 /* WNODE_FLAG_TRACED_GUID */);
            Marshal.WriteInt32(p, 48, 64 /* KB a buffer */); Marshal.WriteInt32(p, 52, 4); Marshal.WriteInt32(p, 56, 32); Marshal.WriteInt32(p, 64, 0x100 /* as it happens, no file */); Marshal.WriteInt32(p, 68, 1 /* sent every second */);
            Marshal.WriteInt32(p, 116, 120 /* where the session's name goes */); return p;
        }

        // Windows' DXGI events, only "a picture is handed over" (42; 55 for several layers), only of this process
        void Enable()
        {
            var g = new Guid("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9"); var pids = Marshal.AllocHGlobal(4); var ids = Marshal.AllocHGlobal(8); var desc = Marshal.AllocHGlobal(32); var par = Marshal.AllocHGlobal(48);
            try
            {
                Marshal.WriteInt32(pids, Pid); Marshal.WriteByte(ids, 0, 1); Marshal.WriteByte(ids, 1, 0); Marshal.WriteInt16(ids, 2, 2); Marshal.WriteInt16(ids, 4, 42); Marshal.WriteInt16(ids, 6, 55);
                Marshal.WriteInt64(desc, 0, pids.ToInt64()); Marshal.WriteInt32(desc, 8, 4); Marshal.WriteInt32(desc, 12, unchecked((int)0x80000004));
                Marshal.WriteInt64(desc, 16, ids.ToInt64()); Marshal.WriteInt32(desc, 24, 8); Marshal.WriteInt32(desc, 28, unchecked((int)0x80000200));
                for (var i = 0; i < 48; i += 8) Marshal.WriteInt64(par, i, 0); Marshal.WriteInt32(par, 0, 2 /* the structure's version */); Marshal.WriteInt64(par, 32, desc.ToInt64()); Marshal.WriteInt32(par, 40, 2);
                var r = EnableTraceEx2(session, ref g, 1, 4, 0, 0, 0, par); if (r != 0) throw new System.ComponentModel.Win32Exception(r);
            }
            finally { Marshal.FreeHGlobal(pids); Marshal.FreeHGlobal(ids); Marshal.FreeHGlobal(desc); Marshal.FreeHGlobal(par); }
        }

        void Consume()
        {
            nameMem = Marshal.StringToHGlobalUni(SessionName); logMem = Marshal.AllocHGlobal(448); for (var i = 0; i < 448; i += 8) Marshal.WriteInt64(logMem, i, 0);      // (EVENT_TRACE_LOGFILEW)
            Marshal.WriteIntPtr(logMem, 8, nameMem); Marshal.WriteInt32(logMem, 28, 0x100 | 0x10000000 /* as it happens; event records */); Marshal.WriteIntPtr(logMem, 424, Marshal.GetFunctionPointerForDelegate(cb));
            trace = OpenTraceW(logMem); if (trace == ulong.MaxValue) { trace = 0; throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
            th = new Thread(() => { try { ProcessTrace(new[] { trace }, 1, IntPtr.Zero, IntPtr.Zero); } catch (Exception e) { Log.Write("frame rates: " + e.Message); } }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }; th.Start();
        }

        // one picture handed over: its time against the one before it on the same surface (a test call that shows nothing is left out)
        void Event(IntPtr r)
        {
            try
            {
                if (Marshal.ReadInt32(r, 12) != Pid) return; var id = Marshal.ReadInt16(r, 40); if (id != 42 && id != 55) return;
                var n = (ushort)Marshal.ReadInt16(r, 86); var d = Marshal.ReadIntPtr(r, 96); if (n < 12 || d == IntPtr.Zero) return;
                if (id == 42 && (Marshal.ReadInt32(d, 8) & 1) != 0) return;
                var chain = (ulong)Marshal.ReadInt64(d); var at = Marshal.ReadInt64(r, 16);
                lock (lk)
                {
                    if (!chains.TryGetValue(chain, out var c)) c = (0, new List<float>());
                    if (c.last > 0 && at > c.last && c.ms.Count < 100000) c.ms.Add((float)((at - c.last) / 10000.0)); chains[chain] = (at, c.ms);
                }
            }
            catch { }
        }

        public List<float> Cut() { lock (lk) { var best = chains.Values.Select(c => c.ms).OrderByDescending(l => l.Count).FirstOrDefault(); var o = best == null ? new List<float>() : new List<float>(best); foreach (var c in chains.Values) c.ms.Clear(); return o; } }
        void Stop() { if (session != 0) { var p = Props(); ControlTraceW(session, null, p, 1); Marshal.FreeHGlobal(p); session = 0; } }
        public void Dispose()
        {
            Stop(); if (trace != 0) { CloseTrace(trace); trace = 0; }
            var done = th == null || th.Join(3000);
            if (done) { Marshal.FreeHGlobal(logMem); Marshal.FreeHGlobal(nameMem); }      // (still being read: left, a few hundred bytes)
            GC.KeepAlive(cb);
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int StartTraceW(out ulong h, string name, IntPtr props);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int ControlTraceW(ulong h, string? name, IntPtr props, uint code);
    [DllImport("advapi32.dll")] static extern int EnableTraceEx2(ulong h, ref Guid provider, uint code, byte level, ulong any, ulong all, uint timeout, IntPtr par);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ulong OpenTraceW(IntPtr log);
    [DllImport("advapi32.dll")] static extern int ProcessTrace(ulong[] h, uint n, IntPtr from, IntPtr to);
    [DllImport("advapi32.dll")] static extern int CloseTrace(ulong h);
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)] static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buf, int max, out int read, out int total, IntPtr resume);
    [DllImport("netapi32.dll")] static extern int NetApiBufferFree(IntPtr buf);
}
