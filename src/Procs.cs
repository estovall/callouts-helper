using System.Runtime.InteropServices;

namespace CalloutsHelper;

// The names and numbers of the programs running, from one look at Windows' own list (no program is opened). One look serves everyone
// who asks within a second: the helper asks every 3 seconds while Windows runs, and .NET's own way read far more than names each time.
public static class Procs
{
    static readonly object Gate = new(); static long at = -10000; static Dictionary<string, List<int>> now = new(StringComparer.OrdinalIgnoreCase);
    public static IReadOnlyList<int> Of(string name) { lock (Gate) { if (Environment.TickCount64 - at > 900) { now = Look(); at = Environment.TickCount64; } return now.TryGetValue(name, out var l) ? l : Array.Empty<int>(); } }
    static Dictionary<string, List<int>> Look()
    {
        var d = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var h = CreateToolhelp32Snapshot(2 /* processes */, 0); if (h == new IntPtr(-1)) return d;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(h, ref e); ok; ok = Process32NextW(h, ref e))
            {
                var n = e.szExeFile.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? e.szExeFile[..^4] : e.szExeFile;
                if (!d.TryGetValue(n, out var l)) d[n] = l = new List<int>(1); l.Add((int)e.th32ProcessID);
            }
        }
        finally { CloseHandle(h); }
        return d;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W { public uint dwSize, cntUsage, th32ProcessID; public UIntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
