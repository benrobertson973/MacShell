using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MacShell.Apps;
using MacShell.Finder;
using MacShell.Native;
using MacShell.Services;
using MacShell.Shell;
using Microsoft.Win32;
using static MacShell.Native.NativeMethods;

namespace MacShell;

/// <summary>Central coordinator for the shell: owns the menu bar, Dock, desktops and global services.</summary>
public static class ShellHost
{
    public const double MenuBarHeight = 24;
    public static double Scale { get; private set; } = 1;
    public static Size ScreenDip { get; private set; }
    public static RECT ScreenPx { get; private set; }
    public static bool TakeoverEnabled { get; private set; }
    public static bool Offscreen { get; set; }

    public static MenuBarWindow MenuBar { get; private set; }
    public static DockWindow Dock { get; private set; }
    public static readonly List<DesktopWindow> Desktops = new();
    static KeyboardHook _hook;
    static DispatcherTimer _maintain;
    static List<IntPtr> _shownDesktopMinimized;
    static bool _fullscreen;
    /// <summary>An app fills the screen (a game, a video): the menu bar and the Dock are hidden.</summary>
    public static bool FullscreenAppInFront => _fullscreen;
    /// <summary>One of MacShell's own windows in full screen (a movie): the menu bar and the Dock hide while it's in front.</summary>
    public static IntPtr OwnFullscreen { get; set; }

    /// <summary>The menu bar and the Dock checked again for a full-screen window in front (one of MacShell's own changed).</summary>
    public static void RecheckFullscreen() => UI.BeginInvoke(CheckFullscreen);

    public static Dispatcher UI => Application.Current.Dispatcher;

    public static void Start(bool noTakeover)
    {
        TakeoverEnabled = !noTakeover;
        Settings.Load();
        LoginItem.Initialize();
        Controls.MenuFit.Install();
        Theme.Apply();
        Theme.ApplyScrollBars();
        ComputeMetrics();
        Wallpaper.Load();
        AppCatalog.Loaded += () =>
        {
            Dock?.EnsureDefaultPins();
            Dock?.NormalizePins();
            WindowTracker.Refresh();
            Dock?.Rebuild();
            MenuBar?.RebuildMenus();
        };
        _ = AppCatalog.LoadAsync();

        if (TakeoverEnabled) Takeover.Engage(Settings.Current.HideWindowsTaskbar);
        FileDialogTakeover.RestoreLeftovers();   // (dialogs hidden when MacShell stopped unexpectedly: shown again)

        foreach (var mon in GetMonitors())
        {
            var d = new DesktopWindow(mon.bounds, mon.primary);
            Desktops.Add(d);
            d.Show();
        }

        MenuBar = new MenuBarWindow();
        MenuBar.Show();
        MenuBar.DpiChanged += (_, _) => UI.BeginInvoke(ScheduleRelayout);   // (the display's scale changed)
        if (Settings.Current.MenuBarTrayIcons) TrayHost.Start(MenuBar.TrayIconRect);
        TimerBanner.Install();
        EatingHud.Install();
        Apps.Mail.MailService.Start();   // (with accounts: checked for new mail from now on - the Dock badge, banners)
        CountdownTimer.Initialize();   // (a timer still running from before a restart)
        Weather.Start();
        Dock = new DockWindow();
        Dock.Show();
        Dock.DpiChanged += (_, _) => UI.BeginInvoke(ScheduleRelayout);
        UpdateWorkArea();

        WindowTracker.Start();
        WindowTracker.ForegroundChanged += CheckFullscreen;
        Badges.Start();
        Updater.Start();
        StippleApp.Start();
        HotCorners.Start();

        _hook = new KeyboardHook(UI)
        {
            Combo = OnCombo,
            WinTapAction = () => Settings.Current.WinKeyAction ?? "nothing",
            ReplaceAltTab = () => Settings.Current.ReplaceAltTab,
            AltSpaceSpotlight = () => Settings.Current.AltSpaceSpotlight,
        };
        _hook.WinTap += () => LaunchpadWindow.Toggle();
        _hook.SwitcherStart += rev => AppSwitcherWindow.Begin(rev);
        _hook.SwitcherStep += rev => AppSwitcherWindow.Step(rev);
        _hook.SwitcherCommit += () => AppSwitcherWindow.Commit();
        _hook.SwitcherCancel += () => AppSwitcherWindow.Cancel();
        _hook.SwitcherKey += vk => AppSwitcherWindow.Key(vk);
        _hook.Install();

        _maintain = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.5) };
        _maintain.Tick += (_, _) =>
        {
            if (TakeoverEnabled) Takeover.Maintain();
            TrayHost.Maintain();
            CheckFullscreen();
            CheckBarsInPlace();
        };
        _maintain.Start();

        SystemEvents.DisplaySettingsChanged += (_, _) => UI.BeginInvoke(OnDisplayChanged);
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General && Settings.Current.Appearance == "auto")
                UI.BeginInvoke(() => Theme.Apply());
        };
        Settings.Changed += () => UpdateWorkArea();

        // First launch: can the whole screen be seen? (a TV or a covered edge cuts some off - Screen Edges)
        if (Settings.IsFirstRun && !Settings.Current.ScreenTrimAsked && !Offscreen)
            UI.BeginInvoke(() => ScreenEdgesWindow.Open(firstRun: true), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>The main display, all of it (pixels) - <see cref="ScreenPx"/> is what's left of it inside the screen edges
    /// cut off (Settings › Displays › Screen Edges).</summary>
    public static RECT MonitorPx { get; private set; }
    /// <summary>The screen edges cut off (pixels), as they apply to this display (no more than leaves half of it).</summary>
    public static (int Left, int Top, int Right, int Bottom) TrimPx { get; private set; }

    /// <summary>Probes: a made-up main display (somewhere off-screen, pixels and scale) in place of the real one.</summary>
    public static (RECT Px, double Scale)? TestScreen { get; set; }

    /// <summary>The main display measured again (probes: after <see cref="TestScreen"/> changed).</summary>
    public static void Remeasure() => ComputeMetrics();

    /// <summary>The scale WPF draws a window with right now - its display's, as far as WPF has heard (the main display's
    /// before it has a handle).</summary>
    public static double WindowScale(System.Windows.Media.Visual v) =>
        PresentationSource.FromVisual(v)?.CompositionTarget?.TransformToDevice.M11 is double m && m > 0 ? m : Scale;

    /// <summary>
    /// Puts a window exactly on a rectangle of screen pixels. WPF turns Left/Top/Width/Height into pixels with the
    /// window's own scale, which after a new resolution or another display can still be the old display's, while
    /// <see cref="Scale"/> is already the new one's; and once its numbers are set it skips setting the same ones again,
    /// even when the window is no longer there. (That put the Dock in the middle of the screen, or off it, for good.)
    /// So WPF's numbers are worked out with the window's own scale, and the pixels are made sure of at the end.
    /// </summary>
    public static void PlaceOnPixels(Window w, RECT r)
    {
        double s = WindowScale(w);
        w.Left = r.Left / s;
        w.Top = r.Top / s;
        w.Width = (r.Right - r.Left) / s;
        w.Height = (r.Bottom - r.Top) / s;
        var h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero && GetWindowRect(h, out RECT now) && (now.Left != r.Left || now.Top != r.Top || now.Right != r.Right || now.Bottom != r.Bottom))
            SetWindowPos(h, IntPtr.Zero, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, SWP_NOZORDER | SWP_NOACTIVATE);
    }

    static void ComputeMetrics()
    {
        if (TestScreen is { } fake)
        {
            MonitorPx = ScreenPx = fake.Px;
            TrimPx = (0, 0, 0, 0);
            Scale = fake.Scale;
            ScreenDip = new Size(ScreenPx.Width / Scale, ScreenPx.Height / Scale);
            return;
        }
        var mons = GetMonitors();
        var primary = mons.FirstOrDefault(m => m.primary);
        if (primary.handle == IntPtr.Zero && mons.Count > 0) primary = mons[0];
        MonitorPx = primary.bounds;
        var t = Settings.Current.ScreenTrim is { Length: 4 } st ? st : new int[4];
        int w = MonitorPx.Width, h = MonitorPx.Height;
        int l = Math.Clamp(t[0], 0, w / 4), r = Math.Clamp(t[2], 0, w / 4), tp = Math.Clamp(t[1], 0, h / 4), b = Math.Clamp(t[3], 0, h / 4);
        TrimPx = (l, tp, r, b);
        ScreenPx = new RECT(MonitorPx.Left + l, MonitorPx.Top + tp, MonitorPx.Right - r, MonitorPx.Bottom - b);
        // the primary display's scale now (the system DPI stays what it was at sign-in, even after the scale changes
        // with a new resolution - and MacShell's windows follow the display's)
        Scale = primary.handle != IntPtr.Zero && GetDpiForMonitor(primary.handle, 0, out uint dpi, out _) == 0 && dpi > 0
            ? dpi / 96.0 : GetDpiForSystem() / 96.0;
        if (Scale <= 0) Scale = 1;
        ScreenDip = new Size(ScreenPx.Width / Scale, ScreenPx.Height / Scale);
    }

    static void OnDisplayChanged()
    {
        ComputeMetrics();
        App.Log($"display changed: {ScreenPx.Width}x{ScreenPx.Height} px at {Scale * 100:0}%");
        Wallpaper.Load();
        var mons = GetMonitors();
        foreach (var d in Desktops.ToList()) d.Close();
        Desktops.Clear();
        foreach (var mon in mons)
        {
            var d = new DesktopWindow(mon.bounds, mon.primary);
            Desktops.Add(d);
            d.Show();
        }
        ScheduleRelayout();
    }

    static DispatcherTimer _relayout;
    static int _relayoutStep;

    /// <summary>
    /// The menu bar and the Dock put back on the screen's edges, with the screen space they keep - now and again after
    /// 0.5, 1.5 and 4 seconds: a new resolution comes with several changes in a row (the mode, the scale, the work area),
    /// and Windows moves windows around while they arrive.
    /// </summary>
    public static void ScheduleRelayout()
    {
        Relayout();
        _relayoutStep = 0;
        if (_relayout == null)
        {
            _relayout = new DispatcherTimer();
            _relayout.Tick += (_, _) =>
            {
                Relayout();
                double[] next = { 1.0, 2.5 };   // (seconds after the previous one)
                if (_relayoutStep < next.Length) _relayout.Interval = TimeSpan.FromSeconds(next[_relayoutStep++]);
                else _relayout.Stop();
            };
        }
        _relayout.Stop();
        _relayout.Interval = TimeSpan.FromSeconds(0.5);
        _relayout.Start();
    }

    static void Relayout()
    {
        ComputeMetrics();
        MenuBar?.Reposition();
        Dock?.Reposition();
        UpdateWorkArea(force: true);
    }

    static DateTime _lastBarsFix;

    /// <summary>
    /// Every 1.5 s: are the menu bar and the Dock still on the screen's edges, at its current size and scale? Windows can
    /// move them, or change the screen, without MacShell hearing of it - then they're put back (not more often than
    /// every 10 s, so nothing can make them fight).
    /// </summary>
    static void CheckBarsInPlace()
    {
        if (_fullscreen || MenuBar == null || Dock == null || MenuBar.Handle == IntPtr.Zero || Dock.Handle == IntPtr.Zero) return;
        if ((DateTime.Now - _lastBarsFix).TotalSeconds < 10) return;
        var screenBefore = ScreenPx;
        double scaleBefore = Scale;
        ComputeMetrics();
        bool screenChanged = !ScreenPx.Equals(screenBefore) || Scale != scaleBefore;
        bool menuBarOk = MenuBar.IsVisible && OnEdge(MenuBar.Handle, top: true), dockOk = Dock.IsVisible && OnEdge(Dock.Handle, top: false);
        if (!screenChanged && menuBarOk && dockOk) return;
        _lastBarsFix = DateTime.Now;
        App.Log($"menu bar / Dock out of place (screen {(screenChanged ? "changed" : "same")}, menu bar {(menuBarOk ? "ok" : "off")}, Dock {(dockOk ? "ok" : "off")}): " +
                $"putting them back at {ScreenPx.Width}x{ScreenPx.Height} px, {Scale * 100:0}%");
        if (!MenuBar.IsVisible) MenuBar.Show();
        if (!Dock.IsVisible) Dock.Show();
        MenuBar.Reposition();
        Dock.Reposition();
        UpdateWorkArea(force: screenChanged);
    }

    static bool OnEdge(IntPtr h, bool top)
    {
        GetWindowRect(h, out RECT r);
        var s = ScreenPx;
        return Math.Abs(top ? r.Top - s.Top : r.Bottom - s.Bottom) <= 2 && Math.Abs(r.Left - s.Left) <= 2 && Math.Abs(r.Right - s.Right) <= 2;
    }

    static string ExeName(int pid)
    {
        try { return Process.GetProcessById(pid).ProcessName; } catch { return "?"; }
    }

    /// <param name="force">tell Windows the reserved edges again even if their sizes haven't changed (the screen has)</param>
    public static void UpdateWorkArea(bool force = false)
    {
        if (!TakeoverEnabled || Dock == null || MenuBar == null) return;
        // (the screen edges cut off are kept out of the work area too: maximized windows fit inside what's left)
        var t = TrimPx;
        Takeover.Reserve(MenuBar.Handle, t.Top + (int)Math.Round(MenuBarHeight * Scale), Dock.Handle, t.Bottom + (int)Math.Round(Dock.ReservedHeight * Scale),
                         t.Left, t.Right, force);
    }

    /// <summary>The screen edges cut off were changed (Settings › Displays): everything laid out again inside them.</summary>
    public static void ApplyScreenTrim() => OnDisplayChanged();

    public static bool IsDesktopWindow(IntPtr h) => Desktops.Any(d => d.Handle == h);

    static void Post(Action a) => UI.BeginInvoke(a);

    /// <summary>Global shortcut dispatch (runs inside the keyboard hook: decide fast, post the work).</summary>
    static bool OnCombo(int vk, Mods mods)
    {
        if (mods == Mods.Win)
        {
            switch (vk)
            {
                case VK_SPACE: Post(SpotlightWindow.Toggle); return true;
                case 0x45: /*E*/ Post(() => OpenFinder(null)); return true;
                case 0x44: /*D*/ Post(ToggleShowDesktop); return true;
                case VK_UP: Post(MissionControlWindow.Toggle); return true;
                case VK_OEM_COMMA: Post(() => SettingsWindow.ShowPane(null)); return true;
            }
        }
        if (mods == (Mods.Win | Mods.Shift))
        {
            if (vk == 0x33) { Post(() => Screenshot.CaptureFullScreen()); return true; }
            if (vk == 0x34) { Post(() => Screenshot.CaptureArea()); return true; }
            if (vk == 0x35) { Post(Apps.QuickTime.ScreenRecorder.ShowToolbar); return true; }
        }
        // ⌃⌘Esc: stop the screen recording
        if (mods == (Mods.Ctrl | Mods.Win) && vk == VK_ESCAPE && Apps.QuickTime.ScreenRecorder.Recording) { Post(Apps.QuickTime.ScreenRecorder.Stop); return true; }
        if (mods == (Mods.Ctrl | Mods.Alt) && vk == VK_ESCAPE) { Post(ForceQuitWindow.ShowWindow); return true; }
        if (mods == (Mods.Win | Mods.Alt) && vk == VK_ESCAPE) { Post(ForceQuitWindow.ShowWindow); return true; }
        if (mods == (Mods.Ctrl | Mods.Alt | Mods.Shift) && vk == 0x51) { Post(Quit); return true; }
        return false;
    }

    /// <summary>
    /// Scriptable entry point: "MacShell.exe --open launchpad" etc.
    /// finder[:path] | launchpad | spotlight[:query] | missioncontrol | settings[:pane] | controlcenter |
    /// notifications | about | forcequit | screenshot | area | menu:N | quit
    /// </summary>
    public static void RunCommand(string cmd)
    {
        string arg = null;
        int colon = cmd.IndexOf(':');
        if (colon > 0 && !(cmd.Length > colon + 1 && cmd[colon + 1] == '\\')) { arg = cmd[(colon + 1)..]; cmd = cmd[..colon]; }
        else if (colon == 1) { arg = cmd; cmd = "finder"; } // a bare path like C:\Users
        switch (cmd.ToLowerInvariant())
        {
            case "finder": OpenFinder(string.IsNullOrEmpty(arg) ? null : arg); break;
            case "launchpad": LaunchpadWindow.Toggle(); break;
            case "spotlight": SpotlightWindow.Toggle(); if (arg != null) SpotlightWindow.SetQuery(arg); break;
            case "missioncontrol": MissionControlWindow.Toggle(); break;
            case "settings": SettingsWindow.ShowPane(arg); break;
            case "controlcenter": ControlCenterWindow.Toggle(null); break;
            case "notifications": NotificationCenterWindow.Toggle(null); break;
            case "about": AboutWindow.ShowWindow(); break;
            case "forcequit": ForceQuitWindow.ShowWindow(); break;
            case "screenshot": Screenshot.CaptureFullScreen(); break;
            case "area": Screenshot.CaptureArea(); break;
            case "switcher": AppSwitcherWindow.Begin(false); break;
            case "switcherend": AppSwitcherWindow.Cancel(); break;
            case "menu": if (int.TryParse(arg, out int m)) MenuBar?.OpenMenu(m); break;
            case "menuclose": MenuBar?.OpenMenu(-1); break;
            case "offscreen": Offscreen = arg == "on"; break;
            case "delay": { var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; t.Tick += (_, _) => { t.Stop(); RunCommand(arg); }; t.Start(); break; }
            case "previewdo":   // (only ever the test pictures, never a document the user has open; previewdo:<title>|<action> picks one)
                {
                    int bar = (arg ?? "").IndexOf('|');
                    string title = bar > 0 ? arg[..bar] : null, act = bar > 0 ? arg[(bar + 1)..] : arg;
                    Apps.Preview.PreviewWindow.All.FirstOrDefault(w => w.Title.StartsWith("pvtest", StringComparison.OrdinalIgnoreCase) && (title == null || w.Title == title))?.TestAction(act);
                    break;
                }
            case "openwithdump":   // diagnostics: what can open <file>, and what it opens with
                File.WriteAllText(Path.Combine(Settings.DataDirectory, "openwith.txt"),
                    $"default: {OpenWith.DefaultFor(arg)?.Name} [{OpenWith.DefaultFor(arg)?.Key}] macshell={OpenWith.HasMacShellDefault(arg)} windows={OpenWith.WindowsDefaultName(Path.GetExtension(arg))}\n" +
                    string.Join("\n", OpenWith.AppsFor(arg, false).Select(a => $"{(a.Recommended ? "*" : " ")} {a.Name} [{a.Key}] icon={a.IconSource}")));
                break;
            case "chooser": Finder.AppChooserWindow.Choose(arg, false); break;
            case "menutest":   // diagnostics: menutest:x,y (DIPs) opens a long menu there and logs where it really landed
                {
                    var xy = (arg ?? "0,0").Split(',').Select(double.Parse).ToArray();
                    var items = Enumerable.Range(1, 18).Select(i => (object)Controls.Mb.Item($"Menu item number {i}")).ToArray();
                    var cm = Controls.Mb.Context(items);
                    cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Absolute;
                    cm.HorizontalOffset = xy[0];
                    cm.VerticalOffset = xy[1];
                    cm.Opened += (_, _) =>
                    {
                        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };   // (after MenuFit has moved it)
                        t.Tick += (_, _) =>
                        {
                            t.Stop();
                            var r = Controls.MenuFit.VisibleRect(cm);
                            File.AppendAllText(Path.Combine(Settings.DataDirectory, "menutest.txt"), $"asked {xy[0]},{xy[1]} -> visible px {r.Left:0},{r.Top:0} - {r.Right:0},{r.Bottom:0}\n");
                            cm.IsOpen = false;
                        };
                        t.Start();
                    };
                    cm.IsOpen = true;
                    break;
                }
            case "dockrecents": Dock?.TestRecents(); break;
            case "stacktest": DockWindow.StackPopup.Test(arg ?? "info"); break;   // diagnostics: stacktest:all | none | box:x,y,w,h | info → stack.txt
            case "mailtest":   // diagnostics: mailtest:add|remove - an account on a test mail server on this computer (IMAP 1143, SMTP 1025)
                if (arg == "add" && Apps.Mail.MailService.Accounts.All(a => a.Provider != Apps.Mail.MailProvider.Test))
                {
                    var t = new Apps.Mail.MailAccount { Id = "atest", Provider = Apps.Mail.MailProvider.Test, Email = "test@example.test", Name = "Test User", TestImapPort = 1143, TestSmtpPort = 1025 };
                    t.Password = "test-password-123";
                    Apps.Mail.MailService.AddAccount(t);
                }
                else if (arg == "remove")
                    foreach (var t in Apps.Mail.MailService.Accounts.Where(a => a.Provider == Apps.Mail.MailProvider.Test).ToList()) Apps.Mail.MailService.RemoveAccount(t);
                else if (Apps.Mail.MailService.Accounts.FirstOrDefault(a => a.Provider == Apps.Mail.MailProvider.Test) is { } ta && Apps.Mail.MailService.Sync(ta.Id) is { } ts)
                    _ = MailTestAsync(arg, ts);
                break;
            case "mailopen": Apps.Mail.MailWindow.OpenApp(); break;
            case "notes": Apps.Notes.NotesWindow.OpenApp(); break;
            case "notestest": Apps.Notes.NotesWindow.Test(arg); break;   // diagnostics: notestest:sample | format | roundtrip | cleanup
            case "notesstate": File.WriteAllText(Path.Combine(Settings.DataDirectory, "notesstate.txt"), Apps.Notes.NotesWindow.TestState()); break;
            case "quicktime": if (string.IsNullOrEmpty(arg)) Apps.QuickTime.QuickTimeWindow.OpenApp(); else Apps.QuickTime.QuickTimeWindow.Open(arg, silent: true); break;   // (tests: muted, never a sound)
            case "qttest": Apps.QuickTime.QuickTimeWindow.Test(arg); break;   // diagnostics: qttest:play | pause | seek | forward | back | controls | full | pip | rotate | flip | bigger | smaller | float | close
            case "qtstate": File.WriteAllText(Path.Combine(Settings.DataDirectory, "qtstate.txt"), Apps.QuickTime.QuickTimeWindow.TestState()); break;
            case "screenrecord": Apps.QuickTime.ScreenRecorder.Test(arg); break;   // diagnostics: screenrecord:start | stop | state
            case "winfo":   // diagnostics: winfo:<title> - a window's sizes → winfo.txt
                if (Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Title == arg) is { } wi)
                {
                    var fe = wi.Content as FrameworkElement;
                    File.WriteAllText(Path.Combine(Settings.DataDirectory, "winfo.txt"),
                        $"Min {wi.MinWidth}x{wi.MinHeight} Max {wi.MaxWidth}x{wi.MaxHeight} Size {wi.Width}x{wi.Height} Actual {wi.ActualWidth}x{wi.ActualHeight} " +
                        $"SizeToContent={wi.SizeToContent} State={wi.WindowState} Content desired {fe?.DesiredSize} min {fe?.MinHeight} actual {fe?.ActualWidth}x{fe?.ActualHeight}");
                }
                break;
            case "appmenus":   // diagnostics: the menu bar's menus for each running app (no native menu) → appmenus.txt
                File.WriteAllText(Path.Combine(Settings.DataDirectory, "appmenus.txt"), string.Concat(WindowTracker.Apps.Values
                    .Where(a => !a.IsInternal && a.Windows.Count > 0 && GetMenu(a.Windows[0].Hwnd) == IntPtr.Zero)
                    .Select(a => AppMenus.Describe(a, a.Windows[0].Hwnd))));
                break;
            case "mailfetchtest":   // diagnostics: each account downloads one Inbox message not yet downloaded (read-only; it stays unread) → mail.log
                foreach (var s in Apps.Mail.MailService.All)
                    if (s.FolderByRole("inbox") is { } ibx && s.Messages(ibx.FullName).FirstOrDefault(m => !File.Exists(Apps.Mail.MailStore.MessageFile(m)) && m.Size < 2_000_000) is { } one)
                        _ = s.GetMessageAsync(one);
                break;
            case "screenedges": ScreenEdgesWindow.Open(firstRun: arg == "first"); break;   // the Screen Edges screen (screenedges:first - as on a first run)
            case "screentrim":   // diagnostics: screentrim:<left>,<top>,<right>,<bottom> (pixels) - screentrim: alone, none
                {
                    var v = (arg ?? "").Split(',').Select(x => int.TryParse(x.Trim(), out int n) ? n : 0).ToArray();
                    Settings.Current.ScreenTrim = v.Length == 4 && v.Any(n => n > 0) ? v : null;
                    Settings.Save(notify: false);
                    ApplyScreenTrim();
                    File.WriteAllText(Path.Combine(Settings.DataDirectory, "screentrim.txt"),
                        $"monitor={MonitorPx.Left},{MonitorPx.Top} {MonitorPx.Width}x{MonitorPx.Height} visible={ScreenPx.Left},{ScreenPx.Top} {ScreenPx.Width}x{ScreenPx.Height} trim={TrimPx}");
                    break;
                }
            case "filepanel":   // diagnostics: filepanel:open | save | folder | multi[:<the app's words>] - a panel to look at (as another app's); filepanel:pick:<path>|<path>; filepanel:cancel; filepanel:test:<what>; filepanel:state → filepanel.txt
                {
                    string verb = (arg ?? "").Split(':')[0];
                    string rest = arg != null && arg.Length > verb.Length ? arg[(verb.Length + 1)..] : "";
                    switch (verb)
                    {
                        case "open" or "save" or "folder" or "multi":
                            Finder.FilePanel.Show(new Finder.FilePanelRequest
                            {
                                Save = verb == "save", Folders = verb == "folder", Multiple = verb == "multi", FileName = "Untitled.txt", AppName = "Test", AppKey = "test.exe",
                                Title = rest.Length > 0 ? rest : null, OfferWindowsDialog = true,
                                Filters = verb == "folder" ? new() : new() { "Text files (*.txt)", "Images (*.png;*.jpg)", "All files (*.*)" },
                            }, r => File.WriteAllText(Path.Combine(Settings.DataDirectory, "filepanel-answer.txt"), r == null ? "cancelled" : string.Join("|", r.Paths) + $" filter={r.FilterIndex}"));
                            break;
                        case "pick": Finder.FilePanel.Current?.TestPick(rest.Split('|', StringSplitOptions.RemoveEmptyEntries)); break;
                        case "cancel": Finder.FilePanel.Current?.TestCancel(); break;
                        case "test": Finder.FilePanel.Current?.Test(rest); break;
                        case "state":
                            File.WriteAllText(Path.Combine(Settings.DataDirectory, "filepanel.txt"),
                                (Finder.FilePanel.Current?.TestState() ?? "no panel") + "\ntaken over: " + FileDialogTakeover.Describe());
                            break;
                    }
                    break;
                }
            case "mailstate":   // diagnostics: what Mail's front window shows (counts only) → mailstate.txt
                File.WriteAllText(Path.Combine(Settings.DataDirectory, "mailstate.txt"), Apps.Mail.MailWindow.TestState());
                break;
            case "maildump":   // diagnostics: each account's sync health (no addresses, no messages) → maildump.txt
                File.WriteAllLines(Path.Combine(Settings.DataDirectory, "maildump.txt"), Apps.Mail.MailService.All.Select(s =>
                    $"{s.Account.Provider}: error={s.Error ?? "none"} push={s.Pushing} busy={s.Busy} mailboxes={s.Folders.Count} " +
                    string.Join(" ", s.Folders.Where(f => f.Role != null).Select(f => $"{f.Role}={s.Messages(f.FullName).Count}/{f.Total}({f.Unread} unread, {s.Messages(f.FullName).Count(m => !m.Seen)} here)")) +
                    "\n   mailboxes: " + string.Join("; ", s.Folders.Select(f => $"{f.FullName}={f.Role ?? "-"} [{f.ServerFlags ?? "?"}]"))));
                break;
            case "dockclick": Dock?.TestClick(arg); break;   // diagnostics: dockclick:<kind or key> (finder, app:brave …)
            case "dockmenudump": Dock?.DumpMenu(arg); break;  // diagnostics: that Dock icon's menu items → dockmenu.txt
            case "forcequitdump":   // diagnostics: what Force Quit would end for each open app (nothing is ended) → forcequit.txt
                File.WriteAllLines(Path.Combine(Settings.DataDirectory, "forcequit.txt"), WindowTracker.Apps.Values.Where(a => a.Windows.Count > 0).Select(a =>
                    $"{a.Name} [{a.Key}]: " + string.Join(", ", WindowTracker.ForceQuitPids(a).Select(p => $"{p} {Path.GetFileName(GetProcessPath(p) ?? "?")}")) +
                    $"   (window pids: {string.Join(", ", a.Windows.Select(w => w.Pid).Distinct())})"));
                break;
            case "displaychanged": OnDisplayChanged(); break;   // diagnostics: what a new resolution sets off
            case "trashtest":   // diagnostics: trashtest:putback:<original path> | trashtest:moveout:<original path>|<folder>
                {
                    string mode = arg[..arg.IndexOf(':')], rest = arg[(mode.Length + 1)..];
                    string original = rest.Split('|')[0];
                    string bin = Path.Combine(Path.GetPathRoot(original)!, "$Recycle.Bin", System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value);
                    string recycled = Directory.EnumerateFileSystemEntries(bin, "$R*")
                        .FirstOrDefault(r => string.Equals(Finder.RecycleBin.OriginalPath(r), original, StringComparison.OrdinalIgnoreCase));
                    if (recycled == null) break;
                    if (mode == "putback") Task.Run(() => Finder.RecycleBin.Restore(new[] { recycled }));
                    else Finder.FileOps.CopyOrMove(new[] { recycled }, rest.Split('|')[1], true);
                    break;
                }
            case "timerpop": MenuBar?.ToggleTimerPopover(); break;   // diagnostics: the timer's drop-down
            case "weatherpop": MenuBar?.ToggleWeatherPopover(); break;   // diagnostics: the weather's drop-down
            case "weatherdump":   // diagnostics: what the menu bar's weather knows (not where) → weather.txt
                File.WriteAllText(Path.Combine(Settings.DataDirectory, "weather.txt"),
                    $"temp={Weather.Temperature} feels={Weather.FeelsLike} high={Weather.High} low={Weather.Low} code={Weather.Code} ({Weather.Describe(Weather.Code)}) " +
                    $"day={Weather.IsDay} hours={string.Join(",", Weather.Hours.Select(h => $"{h.Time:htt}:{Weather.Degrees(h.Temp)}/{h.Code}"))} automatic={Weather.Automatic} " +
                    $"placeKnown={!string.IsNullOrEmpty(Weather.PlaceName)} updated={Weather.Updated:T} current={Weather.Current} error={Weather.Error ?? "none"} " +
                    $"shown={MenuBar?.WeatherShown}");
                break;
            case "weatherplace":   // diagnostics: weatherplace:<city or ZIP> - the best match used; weatherplace: - automatic again
                if (string.IsNullOrEmpty(arg)) Weather.SetPlace(null, null, null);
                else _ = Task.Run(() => Weather.SearchAsync(arg)).ContinueWith(t =>
                {
                    if (t.Result.Count > 0) UI.BeginInvoke(() => Weather.SetPlace(t.Result[0].name, t.Result[0].lat, t.Result[0].lon));
                });
                break;
            case "weathersearch":   // diagnostics: weathersearch:<city or ZIP> - the places found (nothing chosen) → weathersearch.txt
                _ = Task.Run(async () => File.WriteAllLines(Path.Combine(Settings.DataDirectory, "weathersearch.txt"),
                    (await Weather.SearchAsync(arg)).Select(p => $"{p.name} ({p.lat:0.##}, {p.lon:0.##})")));
                break;
            case "menubarhide": MenuBarWindow.SetHidden(arg, arg, true); break;    // diagnostics: menubarhide:<key>
            case "menubarshow": MenuBarWindow.SetHidden(arg, arg, false); break;
            case "dumpmenubar":   // diagnostics: the menu bar's app icons (keys, names) and what's taken out
                File.WriteAllLines(Path.Combine(Settings.DataDirectory, "menubar.txt"),
                    MenuBarWindow.TrayApps().Select(a => $"{a.key} | {a.name} | hidden={MenuBarWindow.IsHidden(a.key)}")
                        .Concat(Settings.Current.MenuBarHidden.Select(h => $"hidden: {h.Key} = {h.Value}")));
                break;
            case "timer":   // diagnostics: timer:<seconds> | at:<time> | parse:<time>|<time>… | pause | resume | cancel | repeat | snooze | dump
                switch (arg)
                {
                    case "pause": CountdownTimer.Pause(); break;
                    case "resume": CountdownTimer.Resume(); break;
                    case "cancel": CountdownTimer.Cancel(); break;
                    case "repeat": CountdownTimer.Repeat(); break;
                    case "snooze": CountdownTimer.Snooze(); break;
                    case "eat": CountdownTimer.StartEating(); break;
                    case "chime": CountdownTimer.PlayChime(); break;
                    case { } a when a.StartsWith("eat:"): CountdownTimer.StartEating(TimeSpan.FromSeconds(double.Parse(a[4..]))); break;
                    case { } a when a.StartsWith("restorepaused:"):   // restorepaused:<seconds left>:<length in seconds>
                        {
                            var v = a[14..].Split(':');
                            CountdownTimer.RestorePaused(TimeSpan.FromSeconds(double.Parse(v[0])), TimeSpan.FromSeconds(double.Parse(v[1])));
                            break;
                        }
                    case "dump": File.WriteAllText(Path.Combine(Settings.DataDirectory, "timer.txt"), $"{CountdownTimer.Status} {CountdownTimer.Text} of {CountdownTimer.Duration} rings={CountdownTimer.RingsAt} sound={Settings.Current.TimerSound}"); break;
                    case { } a when a.StartsWith("text:"): Settings.Current.TimerText = a[5..]; Settings.Save(false); break;
                    case { } a when a.StartsWith("at:"):
                        if (CountdownTimer.TryParseTimeOfDay(a[3..], DateTime.Now, Settings.Current.Clock24Hour, out var when)) CountdownTimer.StartAt(when);
                        break;
                    case { } a when a.StartsWith("parse:"):
                        File.WriteAllLines(Path.Combine(Settings.DataDirectory, "timer.txt"), a[6..].Split('|').Select(t =>
                            $"{t} -> " + (!CountdownTimer.TryParse(t, DateTime.Now, out var len, out var w) ? "no" : w is DateTime d ? "rings " + d.ToString("ddd HH:mm") : "timer " + len)));
                        break;
                    default: if (double.TryParse(arg, out double sec)) CountdownTimer.Start(TimeSpan.FromSeconds(sec)); break;
                }
                break;
            case "webdroptest":   // diagnostics: webdroptest:<folder> - a virtual-file drag and a link-only drag, saved into <folder>
                {
                    var png = File.ReadAllBytes(Path.Combine(arg, "..", "pvtest-orig.png"));
                    var desc = new byte[4 + 592];
                    BitConverter.GetBytes(1).CopyTo(desc, 0);
                    System.Text.Encoding.Unicode.GetBytes("cute cat.png").CopyTo(desc, 4 + 72);
                    var d1 = new DataObject();
                    d1.SetData("FileGroupDescriptorW", new MemoryStream(desc));
                    d1.SetData("FileContents", new MemoryStream(png));
                    d1.SetData("UniformResourceLocatorW", new MemoryStream(System.Text.Encoding.Unicode.GetBytes("https://example.com/cat-page\0")));
                    var d2 = new DataObject();
                    d2.SetData("HTML Format", "Version:0.9\r\nSourceURL:http://localhost:8766/page.html\r\n<html><body><!--StartFragment--><img src=\"/images/dog.png\" alt=x><!--EndFragment--></body></html>");
                    d2.SetData("UniformResourceLocatorW", new MemoryStream(System.Text.Encoding.Unicode.GetBytes("http://localhost:8766/page.html\0")));
                    var i1 = WebDrop.Extract(d1);
                    var i2 = WebDrop.Extract(d2);
                    File.WriteAllText(Path.Combine(arg, "extract.txt"),
                        $"virtual: {string.Join(",", i1.Select(x => $"{x.Name} bytes={x.Data?.Length} url={x.Url}"))}\n" +
                        $"link: {string.Join(",", i2.Select(x => $"{x.Name} bytes={x.Data?.Length} url={x.Url}"))}\n" +
                        $"has1={WebDrop.Has(d1)} has2={WebDrop.Has(d2)}\n");
                    _ = WebDrop.SaveAsync(i1.Concat(i2).ToList(), arg, null);
                    break;
                }
            case "closetitle": foreach (var w in Application.Current.Windows.OfType<Window>().Where(x => x.Title == arg).ToList()) w.Close(); break;
            case "closechooser": foreach (var w in Application.Current.Windows.OfType<Finder.AppChooserWindow>().ToList()) w.Close(); break;
            case "preview": if (string.IsNullOrEmpty(arg)) Apps.Preview.PreviewWindow.OpenApp(); else Apps.Preview.PreviewWindow.Open(arg); break;
            case "checkupdate": _ = Updater.CheckAsync(userInitiated: true); break;
            case "updaterestart": if (Updater.Staged != null) Updater.Restart(); break;
            case "dumpversion": File.WriteAllText(Path.Combine(Settings.DataDirectory, "version.txt"), $"{Updater.VersionText} exe={Environment.ProcessPath}"); break;
            case "tray": if (arg == "on") TrayHost.Start(MenuBar.TrayIconRect); else TrayHost.Stop(); break;
            case "trayclick":   // diagnostics: trayclick:<pid>[:right]
                {
                    var parts = (arg ?? "").Split(':');
                    var icon = TrayHost.Icons.FirstOrDefault(i => i.ProcessId.ToString() == parts[0]);
                    if (icon != null) TrayHost.Click(icon, parts.Length > 1 && parts[1] == "right", false, new Point(0, 0));
                    break;
                }
            case "dumptray":
                File.WriteAllText(Path.Combine(Settings.DataDirectory, "tray.txt"), string.Join(Environment.NewLine,
                    TrayHost.Icons.Select(i => $"pid={i.ProcessId} exe={ExeName(i.ProcessId)} v={i.Version} hidden={i.Hidden} img={i.Image?.PixelWidth} cb=0x{i.CallbackMessage:X}"))
                    + Environment.NewLine + $"running={TrayHost.Running} first={FindWindow("Shell_TrayWnd", null) == TrayHost.Hwnd}");
                break;
            case "theme": Settings.Current.Appearance = arg; Settings.Save(); Theme.Apply(); break;
            case "snap": Snapshot(arg); break;
            case "dumpspotlater": { var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) }; t.Tick += (_, _) => { t.Stop(); File.WriteAllText(Path.Combine(Settings.DataDirectory, "spotlight.txt"), SpotlightWindow.Describe()); }; t.Start(); break; }
            case "snaplater": { var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) }; t.Tick += (_, _) => { t.Stop(); Snapshot(arg); }; t.Start(); break; }
            case "dumpdock":
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var p in Settings.Current.DockApps ?? new List<PinnedApp>())
                        sb.AppendLine($"pin  {p.Name} | {p.Target} | key={WindowTracker.KeyForTarget(p.Target, p.ExePath)}");
                    foreach (var line in Dock?.DescribeItems() ?? Enumerable.Empty<string>()) sb.AppendLine(line);
                    File.WriteAllText(Path.Combine(Settings.DataDirectory, "dock.txt"), sb.ToString());
                    break;
                }
            case "dumpapps":
                {
                    // diagnostics: app identities only (no window titles)
                    var sb = new System.Text.StringBuilder();
                    foreach (var w in WindowTracker.Windows)
                        sb.AppendLine($"window key={w.AppKey} aumid={w.Aumid} exe={Path.GetFileName(w.ExePath ?? "")}");
                    foreach (var a in AppCatalog.Apps.Where(a => a.Name.Contains("Claude", StringComparison.OrdinalIgnoreCase) || a.Name.Contains("BDS", StringComparison.OrdinalIgnoreCase)))
                        sb.AppendLine($"catalog name={a.Name} parsing={a.ParsingName} target={a.TargetPath}");
                    File.WriteAllText(Path.Combine(Settings.DataDirectory, "apps.txt"), sb.ToString());
                    break;
                }
            case "getinfo":
                if (File.Exists(arg)) GetInfoWindow.ShowFor(FileItem.FromInfo(new FileInfo(arg)));
                else if (Directory.Exists(arg)) GetInfoWindow.ShowFor(FileItem.FromInfo(new DirectoryInfo(arg)));
                break;
            case "quicklook":
                if (File.Exists(arg)) QuickLookWindow.Toggle(null, FileItem.FromInfo(new FileInfo(arg)));
                break;
            case "closeall":
                foreach (Window w in Application.Current.Windows.Cast<Window>().ToList())
                    if (w is Controls.MacWindow) w.Close();
                break;
            case "desktop": ToggleShowDesktop(); break;
            case "quit": Quit(); break;
        }
    }

    /// <summary>Renders a MacShell window's WPF content to %APPDATA%\MacShell\snap.png (for automated visual checks).</summary>
    /// <summary>Diagnostics on the test mail account (mailtest:send | ops | dump): results to mailtest.txt.</summary>
    static async Task MailTestAsync(string what, Apps.Mail.MailSync s)
    {
        var log = new System.Text.StringBuilder();
        try
        {
            var inbox = s.FolderByRole("inbox");
            switch (what)
            {
                case "send":
                    var m = new MimeKit.MimeMessage();
                    m.From.Add(new MimeKit.MailboxAddress("Test User", s.Account.Email));
                    m.To.Add(new MimeKit.MailboxAddress("Alice", "alice@example.test"));
                    m.Subject = "Sent by the Mail test";
                    m.Body = new MimeKit.BodyBuilder { TextBody = "Hello from MacShell Mail.", HtmlBody = "<p>Hello from <b>MacShell Mail</b>.</p>" }.ToMessageBody();
                    await s.SendAsync(m);
                    await Task.Delay(1500);
                    var sent = s.FolderByRole("sent");
                    await s.SyncFolderAsync(sent.FullName);
                    log.AppendLine($"sent: {string.Join(" | ", s.Messages(sent.FullName).Select(x => x.Subject))}");
                    break;
                case "ops":
                    var list = s.Messages(inbox.FullName);
                    var a = list[^1]; var b = list[^2]; var c = list[^3];
                    log.AppendLine($"before: inbox {list.Count}, unread {inbox.Unread}");
                    await s.SetFlagAsync(new[] { a }, MailKit.MessageFlags.Seen, false);
                    await s.SetFlagAsync(new[] { a }, MailKit.MessageFlags.Flagged, true);
                    await s.MoveAsync(new[] { b }, s.FolderByRole("archive").FullName);
                    await s.MoveAsync(new[] { c }, s.FolderByRole("trash").FullName);
                    await s.SyncFolderAsync(inbox.FullName);
                    var trash = s.FolderByRole("trash");
                    await s.SyncFolderAsync(trash.FullName);
                    var inTrash = s.Messages(trash.FullName).FirstOrDefault(x => x.Subject == c.Subject);
                    if (inTrash != null) await s.EraseAsync(new[] { inTrash });
                    await s.SyncFolderAsync(trash.FullName);
                    await s.SyncFolderAsync(s.FolderByRole("archive").FullName);
                    var now = s.Messages(inbox.FullName);
                    var a2 = now.FirstOrDefault(x => x.Subject == a.Subject);
                    log.AppendLine($"after: inbox {now.Count}, unread {inbox.Unread}; '{a.Subject}' seen={a2?.Seen} flagged={a2?.Flagged}");
                    log.AppendLine($"archive has '{b.Subject}': {s.Messages(s.FolderByRole("archive").FullName).Any(x => x.Subject == b.Subject)}");
                    log.AppendLine($"trash has '{c.Subject}' after erasing: {s.Messages(trash.FullName).Any(x => x.Subject == c.Subject)}");
                    break;
            }
            log.AppendLine("error: " + (s.Error ?? "none"));
        }
        catch (Exception ex) { log.AppendLine("exception: " + ex); }
        File.WriteAllText(Path.Combine(Settings.DataDirectory, "mailtest.txt"), log.ToString());
    }

    static void Snapshot(string title)
    {
        var w = Application.Current.Windows.Cast<Window>().FirstOrDefault(x => x.Title == title);
        if (w?.Content is not FrameworkElement fe || fe.ActualWidth < 1) return;
        double s = System.Windows.Media.VisualTreeHelper.GetDpi(w).DpiScaleX;   // the real screen scale
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = Theme.Res(w is Controls.MacWindow ? "SidebarBackgroundBrush" : "WindowBackgroundBrush");
            dc.DrawRectangle(bg, null, new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
            dc.DrawRectangle(new System.Windows.Media.VisualBrush(fe), null, new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
        }
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(fe.ActualWidth * s), (int)(fe.ActualHeight * s), 96 * s, 96 * s, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(Settings.DataDirectory, "snap.png"));
        enc.Save(fs);
    }

    // ------------------------------------------------------------------ internal apps

    public static void OpenInternal(string key)
    {
        switch (key)
        {
            case "internal:finder": OpenFinderOrActivate(); break;
            case "internal:launchpad": LaunchpadWindow.Toggle(); break;
            case "internal:settings": SettingsWindow.ShowPane(null); break;
            case Apps.Preview.PreviewWindow.AppId: Apps.Preview.PreviewWindow.OpenApp(); break;
            case Apps.Mail.MailWindow.AppId: Apps.Mail.MailWindow.OpenApp(); break;
            case Apps.Notes.NotesWindow.AppId: Apps.Notes.NotesWindow.OpenApp(); break;
            case Apps.QuickTime.QuickTimeWindow.AppId: Apps.QuickTime.QuickTimeWindow.OpenApp(); break;
            case "internal:missioncontrol": MissionControlWindow.Toggle(); break;
            case "internal:trash": OpenFinder(FinderLocation.Trash); break;
            case "internal:downloads": OpenFinder(GetKnownFolder(FOLDERID_Downloads)); break;
        }
    }

    public static void QuitInternal(string key)
    {
        if (key == "internal:settings") SettingsWindow.Instance?.Close();
        else if (key == Apps.Notes.NotesWindow.AppId) Apps.Notes.NotesWindow.Instance?.Close();
        else if (key == Apps.QuickTime.QuickTimeWindow.AppId) Apps.QuickTime.QuickTimeWindow.QuitApp();
        else if (key == Apps.Preview.PreviewWindow.AppId) { foreach (var w in Apps.Preview.PreviewWindow.All.ToList()) w.Close(); Apps.Preview.PreviewPanels.CloseAll(); }
        else if (key == Apps.Mail.MailWindow.AppId)
        {
            // (its windows: the accounts keep being checked, for the Dock badge and new-mail banners)
            foreach (var w in Application.Current.Windows.OfType<Window>().Where(w => w is Apps.Mail.MailWindow or Apps.Mail.MailComposeWindow or Apps.Mail.MailSetupWindow).ToList()) w.Close();
        }
        else if (key == WindowTracker.FinderKey) foreach (var w in FinderWindow.All.ToList()) w.Close();
    }

    public static void OpenFinderOrActivate()
    {
        var wins = FinderWindow.All.ToList();
        if (wins.Count == 0) { OpenFinder(null); return; }
        var app = WindowTracker.FindByKey(WindowTracker.FinderKey);
        if (app != null && app.Windows.Count > 0) { if (!WindowTracker.CycleWindows(app)) WindowTracker.ActivateApp(app); }
        else { var w = wins.Last(); if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal; w.Activate(); }
    }

    public static FinderWindow OpenFinder(string path)
    {
        var w = new FinderWindow(path);
        w.Show();
        if (!Offscreen) w.Activate();
        return w;
    }

    public static void RevealInFinder(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        string dir = Directory.Exists(path) && !File.Exists(path) ? Path.GetDirectoryName(path.TrimEnd('\\')) : Path.GetDirectoryName(path);
        if (dir == null) { OpenFinder(path); return; }
        var w = OpenFinder(dir);
        w.SelectPathWhenLoaded(path);
    }

    /// <summary>Shows a message and waits for the answer. Any thread may ask (windows only work on the UI thread).</summary>
    public static string Alert(string title, string message, params string[] buttons)
    {
        if (!UI.CheckAccess()) return UI.Invoke(() => Alert(title, message, buttons));
        var a = new MacAlert(title, message, buttons.Length == 0 ? new[] { "OK" } : buttons);
        a.ShowDialog();
        return a.Result;
    }

    public static void ShowAlert(string title, string message) => UI.BeginInvoke(() => Alert(title, message, "OK"));

    // ------------------------------------------------------------------ desktop / windows

    public static void ToggleShowDesktop()
    {
        if (_shownDesktopMinimized != null && _shownDesktopMinimized.Count > 0)
        {
            foreach (var h in _shownDesktopMinimized.AsEnumerable().Reverse())
                if (IsWindow(h) && IsIconic(h)) ShowWindow(h, SW_SHOWNOACTIVATE);
            _shownDesktopMinimized = null;
            return;
        }
        _shownDesktopMinimized = new List<IntPtr>();
        foreach (var w in WindowTracker.Windows.Where(w => !w.Minimized))
        {
            ShowWindow(w.Hwnd, SW_SHOWMINNOACTIVE);
            _shownDesktopMinimized.Add(w.Hwnd);
        }
        Desktops.FirstOrDefault(d => d.IsPrimary)?.Activate();
    }

    static void CheckFullscreen()
    {
        if (MenuBar == null || Dock == null) return;
        var fg = GetForegroundWindow();
        bool fs = false;
        if (fg != IntPtr.Zero && fg == OwnFullscreen) fs = true;
        else if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid != (uint)Environment.ProcessId)
            {
                string cls = GetClassNameOf(fg);
                if (cls is not ("Progman" or "WorkerW" or "Shell_TrayWnd") && IsWindowVisible(fg) && !IsIconic(fg))
                {
                    GetWindowRect(fg, out RECT r);
                    var mi = NativeMethods.GetMonitorInfo(MonitorFromWindow(fg, 2));
                    var m = mi.rcMonitor;
                    fs = r.Left <= m.Left && r.Top <= m.Top && r.Right >= m.Right && r.Bottom >= m.Bottom
                         && (mi.dwFlags & 1) != 0;
                }
            }
        }
        if (fs == _fullscreen) return;
        _fullscreen = fs;
        MenuBar.SetHiddenForFullscreen(fs);
        Dock.SetHiddenForFullscreen(fs);
    }

    /// <summary>
    /// Windows' own sound controls (output devices + per-app volume mixer): Win+Ctrl+V opens Quick Settings
    /// straight on its sound page on Windows 11.
    /// </summary>
    public static void OpenWindowsSoundFlyout()
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        t.Tick += (_, _) => { t.Stop(); SendKeys(0x5B, 0x11, 0x56); };
        t.Start();
    }

    /// <summary>Sends a keyboard shortcut to the frontmost external app (the menu bar's menus for it): once the menu
    /// has closed and that app is in front - never to whatever else is (it's given up after a third of a second).</summary>
    public static void SendToApp(params ushort[] keys)
    {
        var target = WindowTracker.LastExternalForeground;
        if (target == IntPtr.Zero || !IsWindow(target)) return;
        GetWindowThreadProcessId(target, out uint pid);
        bool InFront()
        {
            var fg = GetForegroundWindow();
            if (fg == target || GetAncestor(fg, GA_ROOTOWNER) == target) return true;
            GetWindowThreadProcessId(fg, out uint fgPid);
            return fg != IntPtr.Zero && fgPid == pid;   // (one of its own dialogs or windows)
        }
        if (!InFront()) ActivateWindow(target);
        int tries = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        t.Tick += (_, _) =>
        {
            bool front = InFront();
            if (!front && tries == 3) ActivateWindow(target);
            if (!front && ++tries < 8) return;
            t.Stop();
            if (front) SendKeys(keys);
        };
        t.Start();
    }

    // ------------------------------------------------------------------ power

    public static void Sleep() { try { SetSuspendState(false, false, false); } catch { } }
    public static void Lock() => LockWorkStation();

    public static void ConfirmRestart()
    {
        if (Alert("Are you sure you want to restart your computer now?", "If you do nothing, the computer will restart when you click Restart.", "Cancel", "Restart") == "Restart")
            RunQuiet("shutdown", "/r /t 0");
    }

    public static void ConfirmShutDown()
    {
        if (Alert("Are you sure you want to shut down your computer now?", "Any open applications will be asked to quit.", "Cancel", "Shut Down") == "Shut Down")
            RunQuiet("shutdown", "/s /t 0");
    }

    public static void ConfirmLogOut()
    {
        if (Alert($"Are you sure you want to quit all applications and log out now?", "Any unsaved changes will be lost.", "Cancel", "Log Out") == "Log Out")
        {
            Takeover.Release();
            ExitWindowsEx(0, 0);
        }
    }

    public static void ConfirmExitToWindows()
    {
        if (Alert("Return to Windows?", "MacShell will quit and the Windows taskbar and desktop will be restored. Your apps keep running.", "Cancel", "Return to Windows") == "Return to Windows")
            Quit();
    }

    static void RunQuiet(string exe, string args)
    {
        try { Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }); } catch { }
    }

    public static void Quit()
    {
        // (the checks stop first: the menu bar and the Dock close on the way out, and aren't to be shown again)
        _maintain?.Stop();
        _relayout?.Stop();
        try { Apps.QuickTime.ScreenRecorder.StopForQuit(); } catch { }
        try { Settings.SaveNow(); } catch { }
        try { Apps.Preview.PreviewWindow.AutoSaveAll(); } catch { }
        try { WindowGuard.Release(); } catch { }
        try { FileDialogTakeover.RestoreAll(); } catch { }
        try { _hook?.Dispose(); } catch { }
        try { WindowTracker.Stop(); } catch { }
        try { TrayHost.Stop(); } catch { }
        try { Takeover.Release(); } catch { }
        Application.Current.Shutdown();
    }
}
