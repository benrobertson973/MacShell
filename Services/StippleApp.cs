using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacShell.Services;

/// <summary>
/// Stipple (whole-screen 8-colour dithering) comes inside MacShell.exe and is updated with it. At start, MacShell:
///  - replaces a standalone Stipple with its own copy, keeping Stipple's settings and whether it was running;
///  - updates its own copy when a newer one came with a MacShell update;
///  - on a PC that never had Stipple, only puts it in Launchpad. It stays off until someone opens it.
/// A copy in Program Files (signed on that PC so its overlay may sit above the Start menu) stays that kind: it is
/// replaced in place, which Windows asks permission for. Stipple starts with Windows by itself, so the screen never
/// depends on MacShell running.
/// </summary>
public static class StippleApp
{
    const string Exe = "Stipple.exe", UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Stipple", RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>Test hook (--stipple-probe): stands in for the user's folders and registry, and real copies are left alone.</summary>
    static string _testRoot;

    static string LocalData => _testRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string OurDir => Path.Combine(LocalData, "MacShell", "Stipple");
    static string Ours => Path.Combine(OurDir, Exe);
    static string Standalone => Path.Combine(LocalData, "Programs", "Stipple", Exe);
    static string Machine => Path.Combine(_testRoot != null ? Path.Combine(_testRoot, "ProgramFiles") : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Stipple", Exe);
    static string Shortcut => Path.Combine(_testRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Stipple.lnk");
    static string DeclinedFile => Path.Combine(OurDir, "declined.txt");
    static RegistryKey Reg(string path, bool create = false)
    {
        string p = (_testRoot != null ? @"Software\MacShellTest\" : "") + path;
        return create ? Registry.CurrentUser.CreateSubKey(p) : Registry.CurrentUser.OpenSubKey(p, true);
    }

    /// <summary>The Stipple version inside this MacShell.</summary>
    public static readonly Version Bundled = Version.Parse(Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "StippleVersion").Value);

    /// <summary>The copy in use on this PC, or null.</summary>
    public static string InstalledPath => File.Exists(Machine) ? Machine : File.Exists(Ours) ? Ours : null;
    public static Version InstalledVersion => VersionOf(InstalledPath);
    /// <summary>The Program Files copy is older than ours: Windows will ask permission to replace it.</summary>
    public static bool NeedsPermission => File.Exists(Machine) && VersionOf(Machine) < Bundled;

    static Version VersionOf(string path)
    {
        try
        {
            if (path == null) return null;
            var v = FileVersionInfo.GetVersionInfo(path);
            if (_testRoot != null && v.FileMajorPart >= 10) return new Version(0, 0, 0);   // (a Windows exe standing in for an old Stipple)
            return new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart);
        }
        catch { return new Version(0, 0, 0); }
    }

    /// <summary>A moment after MacShell started.</summary>
    public static void Start()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        t.Tick += async (_, _) =>
        {
            // again every 10 minutes: an update that failed is retried, and an old copy started by hand is replaced
            t.Interval = TimeSpan.FromMinutes(10);
            try
            {
                await Task.Run(SyncNow);
                if (NeedsPermission && Declined() != Bundled.ToString()) await UpdateMachineCopyAsync(byHand: false);
            }
            catch (Exception ex) { App.Log("Stipple: " + ex); }
        };
        t.Start();
    }

    static readonly object SyncLock = new();
    /// <summary>What went wrong with the last update, or "" (shown in Software Update).</summary>
    public static string Problem { get; private set; } = "";
    /// <summary>Nothing left to replace.</summary>
    public static bool UpToDate => Problem == "" && InstalledVersion is { } v && v >= Bundled;

    public static void SyncNow()
    {
        lock (SyncLock)
            try { Sync(); Problem = ""; }
            catch (Exception ex) { Problem = ex.Message; App.Log("Stipple update: " + ex); }
    }

    /// <summary>Everything that needs no permission. Does nothing when all is in place.</summary>
    static void Sync()
    {
        if (File.Exists(Machine))
        {
            // the Program Files copy is the one in use; a second standalone copy would only confuse
            if (!RunningPaths().Any(p => Same(p, Standalone))) RemoveStandalone(Machine);
            return;
        }
        var running = RunningPaths();
        string old = running.FirstOrDefault(p => !Same(p, Ours)) ?? (File.Exists(Standalone) ? Standalone : null);
        if (old != null && VersionOf(old) > Bundled) return;   // (a newer one, started by hand: leave it)
        bool current = VersionOf(Ours) is { } v && v >= Bundled;
        if (current && old == null) return;

        Directory.CreateDirectory(OurDir);
        string fresh = Path.Combine(OurDir, "Stipple.update.exe");
        App.Log($"Stipple: updating {(old ?? Ours)} ({VersionOf(old ?? Ours)}) to {Bundled}, running {running.Count}");
        Patiently(() => File.WriteAllBytes(fresh, Resource("Stipple.exe")));
        bool start = running.Count > 0;
        try
        {
            if (start) QuitRunning(fresh);
            Patiently(() => File.Move(fresh, Ours, true));
            MakeShortcut(Ours);
            PointStartupAt(Ours);
        }
        finally
        {
            // whatever happened: if Stipple was on, it comes back on
            if (start && _testRoot == null && RunningPaths().Count == 0) Launch(File.Exists(Ours) ? Ours : old, "--startup");
        }
        RemoveStandalone(Ours);
        App.Log($"Stipple {Bundled} is in place{(old != null ? " (replaced the standalone copy)" : "")}");
    }

    /// <summary>Windows and antivirus hold on to an exe for a moment after it was written or closed.</summary>
    static void Patiently(Action work)
    {
        for (int i = 1; ; i++)
            try { work(); return; }
            catch (Exception ex) when (i < 50 && ex is (IOException or UnauthorizedAccessException)) { Thread.Sleep(200); }
    }

    static void RemoveStandalone(string keep)
    {
        bool had = File.Exists(Standalone);
        for (int i = 0; File.Exists(Standalone) && i < 20; i++)
            try { File.Delete(Standalone); } catch { Thread.Sleep(150); }   // (Windows holds on to an exe for a moment after it closed)
        try { if (had) Directory.Delete(Path.GetDirectoryName(Standalone)); } catch { }   // (only if the folder is empty)
        (_testRoot != null ? Registry.CurrentUser.CreateSubKey(@"Software\MacShellTest") : Registry.CurrentUser).DeleteSubKeyTree(UninstallKey, false);
        if (had) { PointStartupAt(keep); MakeShortcut(keep); }
    }

    /// <summary>If Stipple starts with Windows, it starts this copy.</summary>
    static void PointStartupAt(string exe)
    {
        using var k = Reg(RunKey);
        if (k?.GetValue("Stipple") != null) k.SetValue("Stipple", $"\"{exe}\" --startup");
    }

    static void MakeShortcut(string exe)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(Shortcut);
            link.TargetPath = exe;
            link.WorkingDirectory = Path.GetDirectoryName(exe);
            link.Description = "Your screen in 8 pure colours";
            link.Save();
        }
        catch (Exception ex) { App.Log("Stipple shortcut: " + ex.Message); }
    }

    // ------------------------------------------------------------ the Program Files copy

    static bool _updating;

    /// <summary>
    /// At start, once per new version, without a question from MacShell (only Windows' own permission prompt);
    /// or from Software Update.
    /// </summary>
    public static async Task UpdateMachineCopyAsync(bool byHand)
    {
        if (!NeedsPermission || _updating) return;
        _updating = true;
        bool ok;
        try { ok = await Task.Run(UpdateMachineCopy); }
        finally { _updating = false; }
        if (ok) return;
        Decline();
        if (byHand) { ShellHost.ShowAlert("Stipple wasn’t updated", "The copy you had still works. You can try again in System Settings › General › Software Update."); }
    }

    static string Declined() { try { return File.ReadAllText(DeclinedFile).Trim(); } catch { return ""; } }
    static void Decline() { try { Directory.CreateDirectory(OurDir); File.WriteAllText(DeclinedFile, Bundled.ToString()); } catch { } }

    static bool UpdateMachineCopy()
    {
        byte[] exe = Resource("StippleAbove.exe");
        Directory.CreateDirectory(OurDir);
        string src = Path.Combine(OurDir, "StippleAbove.exe");
        File.WriteAllBytes(src, exe);
        bool wasRunning = RunningPaths().Count > 0;
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(ElevatedScript(src, Convert.ToHexString(SHA256.HashData(exe))))))
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            p.WaitForExit();
            App.Log($"Stipple: Program Files copy, exit {p.ExitCode}, now {VersionOf(Machine)}");
        }
        catch (Exception ex) { App.Log("Stipple: " + ex.Message); }   // (permission refused)
        finally
        {
            try { File.Delete(src); } catch { }
            if (wasRunning && RunningPaths().Count == 0) Launch(Machine, "--startup");
        }
        return !NeedsPermission;
    }

    /// <summary>
    /// Copies the new exe into Program Files, checks there that it is the one MacShell brought (the source folder isn't
    /// protected), signs it with the certificate that was made on this PC for this, and only then swaps it in.
    /// </summary>
    internal static string ElevatedScript(string src, string sha256) => $$"""
        $ErrorActionPreference = 'Stop'
        $dir = Join-Path $env:ProgramFiles 'Stipple'; $exe = Join-Path $dir 'Stipple.exe'; $new = Join-Path $dir 'Stipple.new.exe'
        try {
            Copy-Item -LiteralPath '{{src.Replace("'", "''")}}' -Destination $new -Force
            if ((Get-FileHash -LiteralPath $new -Algorithm SHA256).Hash -ne '{{sha256}}') { throw 'not the file MacShell brought' }
            $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq 'CN=Stipple Local Code Signing' -and $_.HasPrivateKey } | Select-Object -First 1
            if (-not $cert) { throw 'no signing certificate' }
            if ((Set-AuthenticodeSignature -FilePath $new -Certificate $cert -HashAlgorithm SHA256).Status -ne 'Valid') { throw 'signing failed' }
            if (Get-Process Stipple -ErrorAction SilentlyContinue) {
                try { Start-Process -FilePath $exe -ArgumentList '--quit' } catch { }
                for ($i = 0; $i -lt 40 -and (Get-Process Stipple -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 100 }
                Get-Process Stipple -ErrorAction SilentlyContinue | Stop-Process -Force
                Start-Sleep -Milliseconds 200
            }
            Move-Item -LiteralPath $new -Destination $exe -Force
            exit 0
        } catch { Remove-Item -LiteralPath $new -Force -ErrorAction SilentlyContinue; exit 1 }
        """;

    // ------------------------------------------------------------ running copies

    public static void Open()
    {
        if (InstalledPath is { } p) Launch(p, "");
    }

    static void Launch(string exe, string args)
    {
        try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }); }
        catch (Exception ex) { App.Log("Stipple start: " + ex.Message); }
    }

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Asks a running copy to close (it takes its overlay away and gives the pointers back), then insists.</summary>
    static void QuitRunning(string withExe)
    {
        if (_testRoot == null)
            try
            {
                using var p = Process.Start(new ProcessStartInfo(withExe, "--quit") { UseShellExecute = false });
                p.WaitForExit(5000);
            }
            catch (Exception ex) { App.Log("Stipple quit: " + ex.Message); }
        var sw = Stopwatch.StartNew();
        while (RunningPaths().Count > 0 && sw.ElapsedMilliseconds < (_testRoot == null ? 5000 : 200)) Thread.Sleep(100);
        foreach (var (pid, _) in Running())
            try { using var p = Process.GetProcessById(pid); p.Kill(); p.WaitForExit(3000); } catch { }
    }

    static readonly int Session = Process.GetCurrentProcess().SessionId;

    static List<string> RunningPaths() => Running().Select(r => r.Path).ToList();

    static List<(int Pid, string Path)> Running()
    {
        var list = new List<(int, string)>();
        foreach (var p in Process.GetProcessesByName("Stipple"))
            using (p)
            {
                if (p.SessionId != Session) continue;   // (someone else signed in on this PC)
                string path = ImagePath(p.Id);
                if (path != "" && (_testRoot == null || path.StartsWith(_testRoot, StringComparison.OrdinalIgnoreCase))) list.Add((p.Id, path));
            }
        return list;
    }

    static string ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /* query limited */, false, pid);
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int size);

    static byte[] Resource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------ probe

    /// <summary>--stipple-probe &lt;dir&gt;: the replacing, on made-up PCs inside a folder.</summary>
    public static void Probe(string dir)
    {
        dir = Path.GetFullPath(dir);
        var log = new StringBuilder();
        string old = Path.Combine(Environment.SystemDirectory, "PING.EXE");   // stands in for an old Stipple (can be left running)
        void Case(string name, Action<string> prepare, Func<bool> check)
        {
            _testRoot = Path.Combine(dir, name);
            Directory.CreateDirectory(_testRoot);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\MacShellTest", false);
            prepare(_testRoot);
            Sync();
            bool ok = check();
            var t1 = VersionOf(Ours);
            Sync();   // a second start changes nothing
            log.AppendLine($"{(ok ? "ok  " : "FAIL")} {name}: ours={t1}, standalone left={File.Exists(Standalone)}, running={RunningPaths().Count}");
        }
        void PutOld(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.Copy(old, path, true); }
        string RunValue() { using var k = Reg(RunKey, true); return k.GetValue("Stipple") as string; }

        Case("never-had-it", _ => { }, () => VersionOf(Ours) == Bundled && File.Exists(Shortcut) && RunValue() == null);
        Case("standalone", _ =>
        {
            PutOldStipple(Standalone);
            using var k = Reg(RunKey, true); k.SetValue("Stipple", $"\"{Standalone}\" --startup");
            using var u = Reg(UninstallKey, true); u.SetValue("DisplayName", "Stipple");
        }, () => VersionOf(Ours) == Bundled && !File.Exists(Standalone) && !Directory.Exists(Path.GetDirectoryName(Standalone)) && RunValue()?.Contains(Ours) == true && Reg(UninstallKey) == null);
        Case("standalone-running", _ =>
        {
            PutOldStipple(Standalone);
            Process.Start(new ProcessStartInfo(Standalone, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false });
            Thread.Sleep(400);
        }, () => VersionOf(Ours) == Bundled && !File.Exists(Standalone) && RunningPaths().Count == 0);
        Case("own-copy-running", _ =>
        {
            PutOldStipple(Ours);
            Process.Start(new ProcessStartInfo(Ours, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false });
            Thread.Sleep(400);
        }, () => VersionOf(Ours) == Bundled && RunningPaths().Count == 0);
        Case("own-copy-held-by-antivirus", _ =>
        {
            PutOldStipple(Ours);
            var hold = new FileStream(Ours, FileMode.Open, FileAccess.Read, FileShare.Read);
            Task.Delay(1500).ContinueWith(_ => hold.Dispose());
        }, () => VersionOf(Ours) == Bundled);
        Case("program-files", _ => { PutOldStipple(Machine); PutOldStipple(Standalone); },
            () => !File.Exists(Ours) && File.Exists(Machine) && !File.Exists(Standalone));
        Registry.CurrentUser.DeleteSubKeyTree(@"Software\MacShellTest", false);
        string mine = Path.Combine(dir, "MacShell.exe"), locked = Path.Combine(Environment.SystemDirectory, "MacShell.exe");
        bool target = Updater.PickTarget(mine, dir) == mine && Updater.PickTarget(locked, dir) == Path.Combine(dir, "Programs", "MacShell", "MacShell.exe");
        log.AppendLine($"{(target ? "ok  " : "FAIL")} update target: own folder, or the user's programs folder when that is locked");
        string offThread = "works";
        Task.Run(() => { try { _ = new MacShell.Apps.MacAlert("t", "m", new[] { "OK" }); } catch (Exception ex) { offThread = ex.Message; } }).Wait();
        log.AppendLine("     a message window made on a background thread: " + offThread);
        log.AppendLine($"bundled Stipple {Bundled}; both copies inside: {Resource("Stipple.exe").Length} and {Resource("StippleAbove.exe").Length} bytes");
        File.WriteAllText(Path.Combine(dir, "admin-script.ps1"), ElevatedScript(@"C:/Users/O'Neil/StippleAbove.exe", "ABC"));
        File.WriteAllText(Path.Combine(dir, "stipple.txt"), log.ToString());
        _testRoot = null;

        void PutOldStipple(string path) => PutOld(path);
    }
}
