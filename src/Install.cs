using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace CalloutsHelper;

// Installing for this Windows user only (no administrator rights): the program goes in %LOCALAPPDATA%\Programs\Callouts Helper,
// with a Start menu entry, an entry in Windows' Apps list (to uninstall it), callouts:// links (so a page can start it), and,
// if the player keeps it on, starting with Windows.
public static class Install
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CalloutsHelper";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ProtocolKey = @"Software\Classes\callouts";
    static string StartMenuLink => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), App.Name + ".lnk");

    // Run from somewhere else (the Downloads folder): installs at once, with no questions and no windows (in place of an
    // installed copy, if there is one), and starts the installed copy in the background. callouts.io shows that it is there.
    public static bool FromDownload()
    {
        try
        {
            Program.StopOther(); EndLeftovers();
            Directory.CreateDirectory(App.InstallDir);
            Updater.Swap(App.InstallDir, File.ReadAllBytes(App.Exe));      // (the same way as an update: a copy that will not close is no obstacle)
            Register();
            Process.Start(new ProcessStartInfo(App.InstalledExe, "--installed") { UseShellExecute = false })?.Dispose();
            return true;
        }
        catch (Exception e) { Log.Write("install: " + e.Message); Ui.Tell("Callouts Helper could not be installed: " + e.Message, true); return false; }
    }

    // An update: this is the new program, started by the old one from a file of its own beside it. It closes the old one, puts itself in
    // its place and starts from there. If that fails, whatever is installed (the old one: Swap puts it back) is started again.
    public static void FromUpdate()
    {
        try
        {
            Program.StopOther(); EndLeftovers();
            Updater.Swap(App.InstallDir, File.ReadAllBytes(App.Exe));
            WriteUninstallEntry(App.Version); Log.Write($"updated to {App.Version}");
            Process.Start(new ProcessStartInfo(App.InstalledExe, "--after-update") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception e)
        {
            Log.Write("update: " + e);
            try { if (File.Exists(App.InstalledExe)) Process.Start(new ProcessStartInfo(App.InstalledExe, "--background") { UseShellExecute = false })?.Dispose(); } catch (Exception x) { Log.Write("update: " + x.Message); }
        }
    }

    // Copies of the helper that run from its own folder and did not close when asked: ended. Only its own program, by its place on the disk.
    public static bool EndLeftovers()
    {
        var any = false;
        foreach (var p in Process.GetProcesses())
            using (p)
                try
                {
                    if (p.Id == Environment.ProcessId || !p.ProcessName.StartsWith("CalloutsHelper", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(Path.GetDirectoryName(p.MainModule?.FileName), App.InstallDir, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill(); p.WaitForExit(5000); any = true; Log.Write($"a leftover copy was ended ({p.Id})");
                }
                catch (Exception e) { Log.Write("leftover: " + e.Message); }
        return any;
    }

    static void Register()
    {
        WriteUninstallEntry(App.Version);
        using (var k = Registry.CurrentUser.CreateSubKey(ProtocolKey))
        {
            k.SetValue("", "URL:Callouts Helper"); k.SetValue("URL Protocol", "");
            using (var ic = k.CreateSubKey("DefaultIcon")) ic.SetValue("", $"\"{App.InstalledExe}\",0");
            using var c = k.CreateSubKey(@"shell\open\command"); c.SetValue("", $"\"{App.InstalledExe}\" \"%1\"");
        }
        SetStartWithWindows(Settings.StartWithWindows);
        try { MakeShortcut(StartMenuLink, App.InstalledExe, App.Name); } catch (Exception e) { Log.Write("shortcut: " + e.Message); }
    }

    public static void WriteUninstallEntry(string version)
    {
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", App.Name); k.SetValue("DisplayVersion", version); k.SetValue("Publisher", "callouts.io");
        k.SetValue("DisplayIcon", $"\"{App.InstalledExe}\",0"); k.SetValue("InstallLocation", App.InstallDir);
        k.SetValue("UninstallString", $"\"{App.InstalledExe}\" --uninstall"); k.SetValue("URLInfoAbout", App.Site);
        k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        try { k.SetValue("EstimatedSize", (int)(new FileInfo(App.InstalledExe).Length / 1024), RegistryValueKind.DWord); } catch { }
    }

    public static void SetStartWithWindows(bool on)
    {
        if (!App.IsInstalledCopy && !File.Exists(App.InstalledExe)) return;
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("CalloutsHelper", $"\"{App.InstalledExe}\" --background"); else k.DeleteValue("CalloutsHelper", false);
    }

    public static void UninstallAsk()
    {
        if (!Ui.Ask("Uninstall Callouts Helper?\n\ncallouts.io goes back to showing the steps for moving the files yourself.")) return;
        var keep = Ui.Ask("Keep the copies of the game's files it kept (so you can still go back to them by hand)?\n\nYes: keep them.  No: delete them too.");
        if (Frames.On) try { Frames.Set(false).GetAwaiter().GetResult(); } catch { }      // (its Windows group too: Windows asks once; a no leaves it)
        Uninstall(keep);
    }

    public static void Uninstall(bool keepCopies)
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(ProtocolKey, false); } catch { }
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey, true); k?.DeleteValue("CalloutsHelper", false); } catch { }
        try { File.Delete(StartMenuLink); } catch { }
        Program.StopOther();
        // The program cannot delete itself while it runs: Windows' command line does it a moment after it has closed.
        var del = $"rmdir /s /q \"{App.InstallDir}\"" + (keepCopies ? "" : $" & rmdir /s /q \"{App.DataDir}\"");
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & {del}") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() })?.Dispose();
        Log.Write("uninstalled");
        Program.ReleaseAndQuit();
    }

    // ---- a Start menu shortcut, through Windows' own shell link object ----
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder f, int n, IntPtr fd, uint flags);
        void GetIDList(out IntPtr pidl); void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder s, int n);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string s);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder s, int n);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string s);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder s, int n);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string s);
        void GetHotkey(out short k); void SetHotkey(short k);
        void GetShowCmd(out int c); void SetShowCmd(int c);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder s, int n, out int i);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string s, int i);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, uint r);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string s);
    }
    static void MakeShortcut(string lnk, string target, string desc)
    {
        var l = (IShellLinkW)new ShellLink();
        l.SetPath(target); l.SetDescription(desc); l.SetWorkingDirectory(Path.GetDirectoryName(target)!); l.SetIconLocation(target, 0);
        Directory.CreateDirectory(Path.GetDirectoryName(lnk)!);
        ((IPersistFile)l).Save(lnk, true);
        Marshal.FinalReleaseComObject(l);
    }
}
