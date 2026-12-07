using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacShell.Services;

/// <summary>
/// Stipple (whole-screen 8-colour dithering) comes inside MacShell.exe and is updated with it, without questions:
///  - A standalone Stipple is replaced by MacShell's copy, keeping Stipple's settings and whether it was running.
///  - On a PC that never had Stipple it is only put in Launchpad. It stays off until someone opens it.
///  - A copy in Program Files that was signed on that PC (so its overlay may sit above the Start menu) stays that kind
///    and is replaced in place; only Windows' own permission prompt appears.
/// An update must not get stuck, so every step is checked and has a next method:
///  1. The new copy is tried out first ("can you run here?") while the old one is still on. If Windows or antivirus won't
///     run it there, other folders are tried.
///  2. The usual place is used if its file can be replaced, else a folder of its own for this version.
///  3. The old copy is asked to close, then closed, then (once per version) closed with Windows' permission.
///  4. After starting the new one, it is checked that it stays up. If not, the old one is started again.
///  5. Whatever failed is tried again every two minutes, and shown in Software Update. Stipple's startup entry already
///     points at the new copy, so signing in again finishes an update that couldn't close the old one.
/// Stipple starts with Windows by itself, so the screen never depends on MacShell running.
/// </summary>
public static class StippleApp
{
    const string Exe = "Stipple.exe", UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Stipple", RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string OurKey = @"Software\MacShell", Certificate = "CN=Stipple Local Code Signing";

    // Test hooks (--stipple-probe): a folder that stands in for the user's folders and registry; real copies are left alone.
    static string _testRoot;
    static Func<string, bool> _testBlocked;   // "Windows won't run anything here"
    static bool _testCertificate;

    static string LocalData => _testRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static string OurDir => Path.Combine(LocalData, "MacShell", "Stipple");
    static string Standalone => Path.Combine(LocalData, "Programs", "Stipple", Exe);
    static string Machine => Path.Combine(_testRoot != null ? Path.Combine(_testRoot, "ProgramFiles") : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Stipple", Exe);
    static string Shortcut => Path.Combine(_testRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Stipple.lnk");
    static RegistryKey Reg(string path, bool create = false)
    {
        string p = (_testRoot != null ? @"Software\MacShellTest\" : "") + path;
        return create ? Registry.CurrentUser.CreateSubKey(p) : Registry.CurrentUser.OpenSubKey(p, true);
    }
    static string Remembered(string name) { using var k = Reg(OurKey); return k?.GetValue(name) as string; }
    static void Remember(string name, string value) { using var k = Reg(OurKey, true); k.SetValue(name, value); }

    /// <summary>MacShell's copy: usually LocalAppData\MacShell\Stipple, or wherever the last update had to put it.</summary>
    static string Ours => Remembered("Stipple") is { } p && File.Exists(p) ? p : Path.Combine(OurDir, Exe);

    /// <summary>
    /// The Program Files copy counts only where it can be kept as the special kind: the certificate it is signed with lives
    /// on the PC it was made on. Anywhere else it is an ordinary old copy.
    /// </summary>
    static bool KeepMachine => File.Exists(Machine) && HasCertificate() && Remembered("StippleOwnCopy") == null;

    static bool HasCertificate()
    {
        if (_testRoot != null) return _testCertificate;
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            return store.Certificates.Any(c => c.Subject == Certificate && c.HasPrivateKey);
        }
        catch { return false; }
    }

    /// <summary>The Stipple version inside this MacShell.</summary>
    public static readonly Version Bundled = Version.Parse(Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "StippleVersion").Value);

    /// <summary>The copy in use on this PC, or null.</summary>
    public static string InstalledPath => KeepMachine ? Machine : File.Exists(Ours) ? Ours : null;
    public static Version InstalledVersion => VersionOf(InstalledPath);
    /// <summary>The special Program Files copy is older than ours: Windows will ask permission to replace it.</summary>
    public static bool NeedsPermission => KeepMachine && VersionOf(Machine) < Bundled;
    /// <summary>What went wrong with the last update, or "" (shown in Software Update).</summary>
    public static string Problem { get; private set; } = "";
    /// <summary>Nothing left to do.</summary>
    public static bool UpToDate => Problem == "" && InstalledVersion is { } v && v >= Bundled;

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

    /// <summary>A moment after MacShell started, then every two minutes.</summary>
    public static void Start()
    {
        bool busy = false;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        t.Tick += async (_, _) =>
        {
            t.Interval = TimeSpan.FromMinutes(2);
            if (busy) return;
            busy = true;
            try
            {
                await Task.Run(SyncNow);
                if (NeedsPermission && Remembered("StippleAsked") != Bundled.ToString()) await UpdateMachineCopyAsync(byHand: false);
            }
            catch (Exception ex) { App.Log("Stipple: " + ex); }
            finally { busy = false; }
        };
        t.Start();
    }

    static readonly object SyncLock = new();

    public static void SyncNow()
    {
        lock (SyncLock)
            try { Sync(); Problem = ""; }
            catch (Exception ex)
            {
                if (ex.Message != Problem) App.Log("Stipple update: " + ex);   // (tried again every two minutes)
                Problem = ex.Message;
            }
    }

    // ------------------------------------------------------------ updating

    /// <summary>Everything that needs no permission. Does nothing when all is in place.</summary>
    static void Sync()
    {
        if (KeepMachine)
        {
            // the Program Files copy is the one in use; a second standalone copy would only confuse
            if (!RunningPaths().Any(p => Same(p, Standalone))) RemoveStandalone(Machine);
            return;
        }
        var running = RunningPaths();
        string ours = Ours;
        string old = running.FirstOrDefault(p => !Same(p, ours)) ?? (File.Exists(Standalone) ? Standalone : null);
        if (old != null && VersionOf(old) > Bundled) return;   // (a newer one, started by hand: leave it)
        if (VersionOf(ours) is { } v && v >= Bundled && File.Exists(ours) && old == null) return;

        App.Log($"Stipple: updating {old ?? ours} ({VersionOf(old ?? ours)}) to {Bundled}; running: {(running.Count == 0 ? "no" : string.Join(", ", running))}");
        bool wasOn = running.Count > 0;
        string ready = Prepare();          // the new copy, tried out; the old one is still on
        string target = null;
        try
        {
            if (wasOn) CloseRunning(ready);
            target = Settle(ready);
            Remember("Stipple", target);
            if (File.Exists(Machine)) Remember("StippleOwnCopy", "1");   // (an ordinary copy in Program Files: not used any more)
            PointStartupAt(target);
            MakeShortcut(target);
            if (wasOn) StartAndCheck(target);
        }
        catch
        {
            // whatever happened: if Stipple was on, some Stipple comes back on
            if (wasOn && RunningPaths().Count == 0)
                foreach (string p in new[] { target, old, ours }.Where(p => p != null && File.Exists(p)).Distinct())
                    if (TryStart(p)) break;
            throw;
        }
        // an old copy kept somewhere else (the desktop, Downloads) would bring the old version back when it's opened
        if (old != null && !Same(old, Standalone) && !Same(old, Machine))
            try { Patiently(() => File.Copy(target, old, true), 5); } catch (Exception ex) { App.Log($"Stipple: {old} couldn't be replaced: {ex.Message}"); }
        RemoveStandalone(target);
        CleanUp(target);
        App.Log($"Stipple {Bundled} is in place: {target}");
    }

    /// <summary>Folders to put the new copy in, best first.</summary>
    static IEnumerable<string> Folders()
    {
        yield return OurDir;
        yield return Path.Combine(LocalData, "Programs", "MacShell Stipple");
        yield return Path.Combine(_testRoot != null ? Path.Combine(_testRoot, "Profile") : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "MacShell Stipple");
        if (_testRoot == null) yield return Path.Combine(Path.GetDirectoryName(Environment.ProcessPath), "Stipple");
    }

    /// <summary>Writes the new copy into the first folder where Windows lets it be written and run. Returns its path.</summary>
    static string Prepare()
    {
        var why = new List<string>();
        foreach (string dir in Folders())
        {
            string exe = Path.Combine(dir, Bundled.ToString(), Exe);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(exe));
                if (!(File.Exists(exe) && RunningPaths().Any(p => Same(p, exe)))) Patiently(() => File.WriteAllBytes(exe, Resource("Stipple.exe")), 5);
                int code = Hello(exe);
                if (code == 77) return exe;
                why.Add($"{dir}: it doesn't run here (code {code})");
            }
            catch (Exception ex) { why.Add($"{dir}: {ex.Message}"); }
            App.Log("Stipple: " + why[^1]);
        }
        throw new InvalidOperationException("Windows won't run the new copy. " + why[0]);
    }

    /// <summary>Asks a copy whether it can run on this PC; 77 = yes. It shows nothing and leaves a running Stipple alone.</summary>
    static int Hello(string exe)
    {
        if (_testBlocked?.Invoke(exe) == true) throw new Win32Exception(5);
        using var p = Process.Start(new ProcessStartInfo(exe, "--hello") { UseShellExecute = false, CreateNoWindow = true });
        if (p.WaitForExit(30000)) return p.ExitCode;
        p.Kill();
        return -1;
    }

    /// <summary>Moves the tried copy to the usual, lasting place (pins keep working); if that file won't budge, it stays where it is.</summary>
    static string Settle(string ready)
    {
        string usual = Path.Combine(OurDir, Exe);
        if (!ready.StartsWith(OurDir, StringComparison.OrdinalIgnoreCase)) return ready;
        try { Patiently(() => File.Copy(ready, usual, true), 6); return usual; }
        catch (Exception ex) { App.Log($"Stipple: {usual} is held ({ex.Message}); using {ready}"); return ready; }
    }

    static void StartAndCheck(string exe)
    {
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            if (TryStart(exe)) return;
            App.Log($"Stipple: the new copy didn't stay up (try {attempt})");
        }
        throw new InvalidOperationException("The new Stipple didn't stay open.");
    }

    /// <summary>Starts a copy and makes sure it is still there a few seconds later.</summary>
    static bool TryStart(string exe)
    {
        Launch(exe, _testRoot != null ? "--hello 7000" : "--startup");
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 15000 && RunningPaths().Count == 0) Thread.Sleep(200);
        Thread.Sleep(_testRoot != null ? 500 : 4000);
        return RunningPaths().Count > 0;
    }

    /// <summary>Asks the running copy to close (it takes its overlay away and gives the pointers back), then insists, then asks Windows.</summary>
    static void CloseRunning(string withExe)
    {
        bool Gone(int ms) { var sw = Stopwatch.StartNew(); while (RunningPaths().Count > 0) { if (sw.ElapsedMilliseconds > ms) return false; Thread.Sleep(100); } return true; }
        if (_testRoot == null)
        {
            try { using var p = Process.Start(new ProcessStartInfo(withExe, "--quit") { UseShellExecute = false }); p.WaitForExit(5000); }
            catch (Exception ex) { App.Log("Stipple quit: " + ex.Message); }
            if (Gone(6000)) return;
        }
        foreach (var (pid, _) in Running())
            try { using var p = Process.GetProcessById(pid); p.Kill(); } catch (Exception ex) { App.Log("Stipple close: " + ex.Message); }
        if (Gone(4000)) return;
        if (_testRoot == null && Remembered("StippleCloseAsked") != Bundled.ToString())
        {
            Remember("StippleCloseAsked", Bundled.ToString());
            try
            {
                string ids = string.Concat(Running().Select(r => $" /PID {r.Pid}"));
                using var p = Process.Start(new ProcessStartInfo("taskkill.exe", "/F" + ids) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
                p.WaitForExit(15000);
            }
            catch (Exception ex) { App.Log("Stipple close with permission: " + ex.Message); }
            if (Gone(4000)) return;
        }
        PointStartupAt(withExe);
        throw new InvalidOperationException("The old Stipple can't be closed. Restart the PC to finish the update.");
    }

    /// <summary>Windows and antivirus hold on to an exe for a moment after it was written or closed.</summary>
    static void Patiently(Action work, int seconds)
    {
        for (int i = 1; ; i++)
            try { work(); return; }
            catch (Exception ex) when (i < seconds * 5 && ex is (IOException or UnauthorizedAccessException)) { Thread.Sleep(200); }
    }

    static void RemoveStandalone(string keep)
    {
        bool had = File.Exists(Standalone);
        try
        {
            if (had) { Patiently(() => File.Delete(Standalone), 4); Directory.Delete(Path.GetDirectoryName(Standalone)); }   // (only if the folder is empty)
        }
        catch (Exception ex) { App.Log("Stipple: old copy stays for now: " + ex.Message); }
        (_testRoot != null ? Registry.CurrentUser.CreateSubKey(@"Software\MacShellTest") : Registry.CurrentUser).DeleteSubKeyTree(UninstallKey, false);
        if (had) { PointStartupAt(keep); MakeShortcut(keep); }
    }

    /// <summary>Removes version folders that aren't in use.</summary>
    static void CleanUp(string keep)
    {
        var inUse = RunningPaths();
        foreach (string dir in Folders().Where(Directory.Exists).SelectMany(d => Directory.GetDirectories(d)))
        {
            string exe = Path.Combine(dir, Exe);
            if (!Version.TryParse(Path.GetFileName(dir), out _) || Same(exe, keep) || inUse.Any(p => Same(p, exe))) continue;
            try { if (File.Exists(exe)) File.Delete(exe); Directory.Delete(dir); } catch { }
        }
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

    // ------------------------------------------------------------ the special Program Files copy

    static bool _updating;

    /// <summary>At start, once per new version, with only Windows' own permission prompt; or from Software Update.</summary>
    public static async Task UpdateMachineCopyAsync(bool byHand)
    {
        if (!NeedsPermission || _updating) return;
        _updating = true;
        bool ok;
        try { ok = await Task.Run(UpdateMachineCopy); }
        finally { _updating = false; }
        Remember("StippleAsked", Bundled.ToString());
        if (!ok && byHand) ShellHost.ShowAlert("Stipple wasn’t updated", "The copy you had still works. MacShell’s log says why.");
    }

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
            for ($i = 1; ; $i++) { try { Move-Item -LiteralPath $new -Destination $exe -Force; break } catch { if ($i -ge 30) { throw }; Start-Sleep -Milliseconds 200 } }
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

    static readonly int Session = Process.GetCurrentProcess().SessionId;

    static List<string> RunningPaths() => Running().Select(r => r.Path).ToList();

    /// <summary>Running copies, found by name and by Stipple's own hidden window (a renamed "Stipple (1).exe" counts too).</summary>
    static List<(int Pid, string Path)> Running()
    {
        var pids = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("Stipple")) using (p) if (p.SessionId == Session) pids.Add(p.Id);
        if (_testRoot == null && FindWindowW(null, "Stipple.MessageWindow") is var w && w != IntPtr.Zero) { GetWindowThreadProcessId(w, out int pid); if (pid != 0) pids.Add(pid); }
        var list = new List<(int, string)>();
        foreach (int pid in pids)
        {
            string path = ImagePath(pid);
            if (path != "" && (_testRoot == null || path.StartsWith(_testRoot, StringComparison.OrdinalIgnoreCase))) list.Add((pid, path));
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
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
    [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    static byte[] Resource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------ probe

    /// <summary>--stipple-probe &lt;dir&gt;: updates on made-up PCs inside a folder, each with something going wrong.</summary>
    public static void Probe(string dir)
    {
        dir = Path.GetFullPath(dir);
        var log = new StringBuilder();
        string ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");   // stands in for an old Stipple (can be left running)
        void Put(string path) { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.Copy(ping, path, true); }
        void Run(string path) { Process.Start(new ProcessStartInfo(path, "-n 90 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false }); Thread.Sleep(400); }
        string RunValue() { using var k = Reg(RunKey, true); return k.GetValue("Stipple") as string; }
        bool OnlyNewRunning() => RunningPaths() is { Count: 1 } r && VersionOf(r[0]) == Bundled;
        void Case(string name, Action prepare, Func<bool> check)
        {
            _testRoot = Path.Combine(dir, name);
            _testBlocked = null;
            _testCertificate = false;
            Directory.CreateDirectory(_testRoot);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\MacShellTest", false);
            prepare();
            SyncNow();
            bool ok = check();
            string state = $"ours={VersionOf(Ours)} at {Path.GetRelativePath(_testRoot, Ours)}, running={string.Join(",", RunningPaths().Select(p => VersionOf(p)))}{(Problem == "" ? "" : ", says: " + Problem)}";
            foreach (var (pid, _) in Running()) try { using var p = Process.GetProcessById(pid); p.Kill(); p.WaitForExit(3000); } catch { }
            log.AppendLine($"{(ok ? "ok  " : "FAIL")} {name}: {state}");
        }

        Case("never-had-it", () => { }, () => VersionOf(Ours) == Bundled && File.Exists(Shortcut) && RunValue() == null && RunningPaths().Count == 0);
        Case("standalone-closed", () =>
        {
            Put(Standalone);
            using var k = Reg(RunKey, true); k.SetValue("Stipple", $"\"{Standalone}\" --startup");
            using var u = Reg(UninstallKey, true); u.SetValue("DisplayName", "Stipple");
        }, () => VersionOf(Ours) == Bundled && !File.Exists(Standalone) && RunValue()?.Contains(Ours) == true && Reg(UninstallKey) == null);
        Case("standalone-running", () => { Put(Standalone); Run(Standalone); }, () => OnlyNewRunning() && !File.Exists(Standalone));
        Case("own-copy-running", () => { Put(Ours); Run(Ours); }, () => OnlyNewRunning() && Same(RunningPaths()[0], Path.Combine(OurDir, Exe)));
        FileStream hold = null;
        Case("own-copy-locked-for-good", () => { Put(Ours); hold = new FileStream(Ours, FileMode.Open, FileAccess.Read, FileShare.Read); }, () => VersionOf(Ours) == Bundled && Ours.Contains(Bundled.ToString()));
        hold.Dispose();
        Case("usual-folder-blocked", () => { Put(Standalone); Run(Standalone); string bad = OurDir; _testBlocked = p => p.StartsWith(bad); }, () => OnlyNewRunning() && Ours.Contains("MacShell Stipple"));
        Case("blocked-everywhere-keeps-old", () => { Put(Standalone); Run(Standalone); _testBlocked = _ => true; }, () => RunningPaths() is { Count: 1 } r && Same(r[0], Standalone) && Problem != "");
        Case("old-copy-on-desktop", () => { string d = Path.Combine(_testRoot, "Desktop", "Stipple.exe"); Put(d); Run(d); }, () => OnlyNewRunning() && VersionOf(Path.Combine(_testRoot, "Desktop", "Stipple.exe")) == Bundled);
        Case("program-files-without-certificate", () => { Put(Machine); Run(Machine); }, () => OnlyNewRunning() && Same(InstalledPath, Ours));
        Case("program-files-special-copy", () => { Put(Machine); Put(Standalone); _testCertificate = true; }, () => NeedsPermission && Same(InstalledPath, Machine) && !File.Exists(Standalone));

        Registry.CurrentUser.DeleteSubKeyTree(@"Software\MacShellTest", false);
        _testRoot = null;
        _testBlocked = null;
        log.AppendLine($"     this PC: certificate {HasCertificate()}, in use {InstalledPath} {InstalledVersion}, running {string.Join(", ", RunningPaths())}");
        string mine = Path.Combine(dir, "MacShell.exe"), locked = Path.Combine(Environment.SystemDirectory, "MacShell.exe");
        bool target = Updater.PickTarget(mine, dir) == mine && Updater.PickTarget(locked, dir) == Path.Combine(dir, "Programs", "MacShell", "MacShell.exe");
        log.AppendLine($"{(target ? "ok  " : "FAIL")} MacShell's own update: own folder, or the user's programs folder when that is locked");
        log.AppendLine($"bundled Stipple {Bundled}; both copies inside: {Resource("Stipple.exe").Length} and {Resource("StippleAbove.exe").Length} bytes");
        File.WriteAllText(Path.Combine(dir, "admin-script.ps1"), ElevatedScript(@"C:/Users/O'Neil/StippleAbove.exe", "ABC"));
        File.WriteAllText(Path.Combine(dir, "stipple.txt"), log.ToString());
    }
}
