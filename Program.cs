using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace KeyPresser;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // This app runs elevated (see app.manifest). UIPI drops broadcasts sent
        // from lower-integrity processes, and explorer.exe broadcasts the
        // "TaskbarCreated" message at medium integrity when it restarts. Without
        // this filter the message never arrives, the tray icon is never re-added,
        // and the app keeps running with no icon at all. Must run before any
        // window is created; the filter is process-wide.
        NativeMethods.AllowTaskbarCreatedMessage();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayAppContext());
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private const string DefaultKey = "W";
    private const int DefaultIntervalSeconds = 300;
    private const int DefaultHoldMs = 100;

    private const int IconSize = 32;
    private static readonly Color RingBackColor = Color.FromArgb(90, 90, 90);
    private static readonly Color RingProgressColor = Color.FromArgb(0, 190, 255);
    private static readonly Color RingFlashColor = Color.FromArgb(80, 230, 90);

    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly TaskbarCreatedWindow _taskbarWatcher;

    private bool _paused = true;

    // Handle of the shell's tray host window as of the last check. A change
    // (including zero -> non-zero) means explorer restarted, or finally came up,
    // and our icon needs re-adding. Polled as a backstop for the broadcast.
    private IntPtr _lastTrayWnd;
    private int _trayCheckTicks;
    private int _readdRetriesLeft;

    // NotifyIcon starts out holding a shared static icon we must not dispose.
    private bool _ownsIcon;

    // Config schema: single source of truth for keys, comments and defaults.
    // Used both to generate a fresh config.ini and to self-heal an old one.
    private static readonly (string Key, string Comment, string Default)[] Schema =
    {
        ("Key", "; Key = single character or name (F1-F24, SPACE, ENTER, TAB, arrows, etc.)", DefaultKey),
        ("IntervalSeconds", "; Seconds between presses", DefaultIntervalSeconds.ToString()),
        ("HoldMs", "; How long to hold the key down, milliseconds (Star Citizen needs ~100)", DefaultHoldMs.ToString()),
        ("TargetProcess", "; Optional process to focus before pressing (e.g. StarCitizen). Blank = active window.", ""),
    };

    private string _configPath = "";
    private string _keyName = DefaultKey;
    private ushort _vk;
    private int _intervalSeconds = DefaultIntervalSeconds;
    private int _holdMs = DefaultHoldMs;
    private string _targetProcess = "";

    private DateTime? _lastTriggerUtc;
    private DateTime _nextTriggerUtc;
    private int _flashTicksRemaining;
    private int _sendInFlight; // 0/1 guard so overlapping holds cannot stack (Interlocked)

    // Last icon state actually drawn, so Tick can skip redundant GDI work.
    private int _drawnSweepDegrees = -1;
    private bool _drawnFlash;

    public TrayAppContext()
    {
        LoadConfig();

        _statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
        _pauseItem = new ToolStripMenuItem(_paused ? "Resume" : "Pause", null, (_, _) => TogglePause());
        var triggerNowItem = new ToolStripMenuItem("Trigger now", null, (_, _) => TriggerNow());
        var reloadItem = new ToolStripMenuItem("Reload config", null, (_, _) => LoadConfig());
        var openFolderItem = new ToolStripMenuItem("Open config folder", null, (_, _) => OpenConfigFolder());
        var exitItem = new ToolStripMenuItem("Exit", null, (_, _) => ExitApp());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_pauseItem);
        menu.Items.Add(triggerNowItem);
        menu.Items.Add(reloadItem);
        menu.Items.Add(openFolderItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        // Record the shell state before adding the icon, so CheckTrayHost only
        // fires on an actual change from here on.
        _lastTrayWnd = NativeMethods.FindTrayWindow();

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = menu,
            Text = "KeyPresser"
        };

        // Instant recovery path: explorer broadcasts "TaskbarCreated" once its
        // tray is ready. WinForms' own handling of it is unreliable for us, so
        // we listen ourselves. CheckTrayHost is the slower backstop.
        _taskbarWatcher = new TaskbarCreatedWindow(OnShellRestarted);

        ResetCountdown();

        _animTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _animTimer.Tick += (_, _) => Tick();
        _animTimer.Start();

        Tick();
    }

    // The shell is back. Re-add immediately, then again on the next few ticks:
    // the tray can still refuse an icon for a second or two after it announces
    // itself, and a silently dropped add would otherwise be permanent.
    private void OnShellRestarted()
    {
        _readdRetriesLeft = 3;
        ReaddTrayIcon();
    }

    // Re-adds the tray icon after the shell has been restarted. Shell_NotifyIcon
    // state is lost with the old explorer, so the icon must be deleted and added
    // again: assigning Visible = true alone is a no-op when the property is
    // already true.
    private void ReaddTrayIcon()
    {
        try
        {
            _trayIcon.Visible = false;
            _trayIcon.Visible = true;

            // Force the next UpdateIcon to redraw rather than short-circuiting on
            // its cache, in case the icon handle did not survive the re-add. The
            // timer tick refreshes tooltip and status text right after.
            _drawnSweepDegrees = -1;
            _drawnFlash = false;
        }
        catch (Exception)
        {
            // A failed re-add must not kill the timer or the message loop; the
            // next CheckTrayHost transition will try again.
        }
    }

    // Backstop for ReaddTrayIcon: if the broadcast is missed for any reason, a
    // changed tray host handle still tells us the shell was replaced. Also
    // covers the logon race where the shell was not up yet when we started.
    private void CheckTrayHost()
    {
        var hwnd = NativeMethods.FindTrayWindow();
        if (hwnd == _lastTrayWnd) return;

        _lastTrayWnd = hwnd;
        if (hwnd == IntPtr.Zero) return; // shell is down; re-add when it returns

        OnShellRestarted();
    }

    private void LoadConfig()
    {
        _configPath = GetConfigPath();
        var values = ReadOrCreateConfig();

        var keyName = values["Key"];
        if (!KeyMap.TryGetVirtualKey(keyName, out var vk))
        {
            keyName = DefaultKey;
            KeyMap.TryGetVirtualKey(DefaultKey, out vk);
        }

        _keyName = keyName;
        _vk = vk;
        _intervalSeconds = ParseInt(values["IntervalSeconds"], DefaultIntervalSeconds, min: 1);
        _holdMs = ParseInt(values["HoldMs"], DefaultHoldMs, min: 0);
        _targetProcess = values["TargetProcess"].Trim();
        ResetCountdown();
    }

    // Config lives in %LOCALAPPDATA%\KeyPresser so it is writable without admin
    // rights, regardless of where the exe is installed (e.g. Program Files).
    private static string GetConfigPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KeyPresser");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "config.ini");
    }

    // Reads config.ini into a key/value map, creating it (or appending any keys
    // added in newer versions) so every Schema entry is always present.
    private Dictionary<string, string> ReadOrCreateConfig()
    {
        if (!File.Exists(_configPath))
            File.WriteAllLines(_configPath, Schema.SelectMany(ToLines));

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in File.ReadAllLines(_configPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;

            var sep = line.IndexOf('=');
            if (sep <= 0) continue;
            values[line[..sep].Trim()] = line[(sep + 1)..].Trim();
        }

        var missing = Schema.Where(s => !values.ContainsKey(s.Key)).ToArray();
        if (missing.Length > 0)
        {
            File.AppendAllLines(_configPath, missing.SelectMany(ToLines));
            foreach (var s in missing) values[s.Key] = s.Default;
        }
        return values;

        static IEnumerable<string> ToLines((string Key, string Comment, string Default) s)
            => new[] { s.Comment, $"{s.Key}={s.Default}" };
    }

    private static int ParseInt(string value, int fallback, int min)
        => int.TryParse(value, out var v) && v >= min ? v : fallback;

    private void ResetCountdown()
    {
        _nextTriggerUtc = DateTime.UtcNow.AddSeconds(_intervalSeconds);
    }

    private void TriggerNow()
    {
        SendKeyAndReset();
        Tick();
    }

    private void TogglePause()
    {
        _paused = !_paused;
        _pauseItem.Text = _paused ? "Resume" : "Pause";
        if (!_paused) ResetCountdown(); // fresh full interval on resume
        Tick();
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;

        // ~1x/sec, not every 100ms tick: FindWindow is cheap but not free.
        if (++_trayCheckTicks >= 10)
        {
            _trayCheckTicks = 0;

            // Retries run before the check so a restart detected on this tick
            // does not also re-add twice in the same tick.
            if (_readdRetriesLeft > 0)
            {
                _readdRetriesLeft--;
                ReaddTrayIcon();
            }

            CheckTrayHost();
        }

        if (_paused)
        {
            // Freeze the countdown: keep pushing the target out so it never fires.
            _nextTriggerUtc = now.AddSeconds(_intervalSeconds);
            UpdateIcon(0.0);
            var pausedLast = _lastTriggerUtc is { } l ? l.ToLocalTime().ToString("HH:mm:ss") : "never";
            _trayIcon.Text = $"KeyPresser [{_keyName}] (paused)";
            _statusItem.Text = $"PAUSED  |  Last: {pausedLast}";
            return;
        }

        var remaining = (_nextTriggerUtc - now).TotalSeconds;

        if (remaining <= 0)
        {
            SendKeyAndReset();
            remaining = _intervalSeconds;
        }

        var fraction = 1.0 - Math.Clamp(remaining / _intervalSeconds, 0.0, 1.0);
        UpdateIcon(fraction);

        var lastText = _lastTriggerUtc is { } last ? last.ToLocalTime().ToString("HH:mm:ss") : "never";
        var remainingText = FormatSeconds(remaining);
        var tooltip = $"KeyPresser [{_keyName}]\nLast: {lastText}\nNext in: {remainingText}";
        _trayIcon.Text = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        _statusItem.Text = $"Last: {lastText}  |  Next in: {remainingText}";

        if (_flashTicksRemaining > 0)
            _flashTicksRemaining--;
    }

    private void SendKeyAndReset()
    {
        _lastTriggerUtc = DateTime.UtcNow;
        ResetCountdown();
        _flashTicksRemaining = 5;

        // Skip if a previous hold is still in flight (only possible with a very
        // short interval); prevents overlapping presses from stacking.
        if (Interlocked.CompareExchange(ref _sendInFlight, 1, 0) != 0)
            return;

        // The send sleeps for the hold duration, so run it off the UI thread to
        // keep the tray responsive. Optionally focus the game window first.
        var vk = _vk;
        var holdMs = _holdMs;
        var target = _targetProcess;
        Task.Run(() =>
        {
            try
            {
                if (target.Length > 0)
                    NativeMethods.FocusProcessWindow(target);
                NativeMethods.SendKey(vk, holdMs);
            }
            finally
            {
                Interlocked.Exchange(ref _sendInFlight, 0);
            }
        });
    }

    private static string FormatSeconds(double seconds)
    {
        seconds = Math.Max(0, seconds);
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes}:{ts.Seconds:00}";
    }

    private void UpdateIcon(double fraction)
    {
        // Tick runs 10x/sec but the ring only moves ~once per second. Skip the
        // GDI work (and icon handle churn) unless the visible state changed.
        var sweepDegrees = (int)Math.Round(360.0 * fraction);
        var flash = _flashTicksRemaining > 0;
        if (sweepDegrees == _drawnSweepDegrees && flash == _drawnFlash)
            return;
        _drawnSweepDegrees = sweepDegrees;
        _drawnFlash = flash;

        var oldIcon = _trayIcon.Icon;

        using var bmp = new Bitmap(IconSize, IconSize);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            const int pad = 3;
            var rect = new Rectangle(pad, pad, IconSize - pad * 2, IconSize - pad * 2);

            using (var backPen = new Pen(RingBackColor, 4))
                g.DrawEllipse(backPen, rect);

            if (sweepDegrees > 0)
            {
                var color = flash ? RingFlashColor : RingProgressColor;
                using var progressPen = new Pen(color, 4) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(progressPen, rect, -90f, sweepDegrees);
            }
        }

        var hIcon = bmp.GetHicon();
        try
        {
            _trayIcon.Icon = (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }

        // Only icons we drew ourselves may be disposed: the first one is the
        // process-wide cached SystemIcons.Application, and disposing that breaks
        // it for every later use in this process.
        if (_ownsIcon) oldIcon?.Dispose();
        _ownsIcon = true;
    }

    private void OpenConfigFolder()
    {
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_configPath}\"");
    }

    private void ExitApp()
    {
        _animTimer.Stop();
        _taskbarWatcher.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        Application.Exit();
    }

    // Receives the shell's "TaskbarCreated" broadcast. Must be a real top-level
    // window: HWND_BROADCAST does not reach message-only windows. Never shown -
    // no WS_VISIBLE, and WS_EX_TOOLWINDOW keeps it out of alt-tab.
    private sealed class TaskbarCreatedWindow : NativeWindow, IDisposable
    {
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        private readonly Action _onTaskbarCreated;

        public TaskbarCreatedWindow(Action onTaskbarCreated)
        {
            _onTaskbarCreated = onTaskbarCreated;
            CreateHandle(new CreateParams
            {
                Caption = "KeyPresserTaskbarWatcher",
                Style = 0,
                ExStyle = WS_EX_TOOLWINDOW,
                X = 0,
                Y = 0,
                Width = 0,
                Height = 0,
                Parent = IntPtr.Zero,
            });
        }

        protected override void WndProc(ref Message m)
        {
            if (NativeMethods.WmTaskbarCreated != 0 && (uint)m.Msg == NativeMethods.WmTaskbarCreated)
                _onTaskbarCreated();

            base.WndProc(ref m);
        }

        public void Dispose() => DestroyHandle();
    }
}

internal static class KeyMap
{
    private static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SPACE"] = 0x20,
        ["ENTER"] = 0x0D,
        ["TAB"] = 0x09,
        ["ESC"] = 0x1B,
        ["ESCAPE"] = 0x1B,
        ["BACKSPACE"] = 0x08,
        ["SHIFT"] = 0x10,
        ["CTRL"] = 0x11,
        ["ALT"] = 0x12,
        ["UP"] = 0x26,
        ["DOWN"] = 0x28,
        ["LEFT"] = 0x25,
        ["RIGHT"] = 0x27,
    };

    public static bool TryGetVirtualKey(string key, out ushort vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;

        if (Named.TryGetValue(key, out vk)) return true;

        if (key.Length >= 2 && (key[0] is 'F' or 'f') && int.TryParse(key.AsSpan(1), out var fn) && fn is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + (fn - 1));
            return true;
        }

        if (key.Length == 1)
        {
            char c = char.ToUpperInvariant(key[0]);
            if (c is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                vk = c;
                return true;
            }
        }

        return false;
    }
}

internal static class NativeMethods
{
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        // Forces the union (and therefore INPUT) to the size Windows expects:
        // the real INPUT union is sized by MOUSEINPUT (largest member).
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ChangeWindowMessageFilter(uint message, uint dwFlag);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    private const uint MSGFLT_ADD = 1;

    // The shell broadcasts this to every top-level window once its tray is ready
    // to take icons again. Zero means registration failed, in which case the
    // polled tray-host check is the only recovery path.
    public static readonly uint WmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    // Lets the "TaskbarCreated" broadcast past UIPI's integrity-level filter.
    // Needed because this process runs elevated while explorer, which sends it,
    // does not. Process-wide, and applies to windows created after this call.
    public static void AllowTaskbarCreatedMessage()
    {
        if (WmTaskbarCreated != 0)
            ChangeWindowMessageFilter(WmTaskbarCreated, MSGFLT_ADD);
    }

    // The shell's tray host window. Its handle changes when explorer restarts.
    public static IntPtr FindTrayWindow() => FindWindow("Shell_TrayWnd", null);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // Brings the named process's main window to the foreground so the injected
    // key lands in it. Lets the presser work while the game is not focused.
    // Best-effort: SetForegroundWindow can be refused by the OS; the caller
    // sends regardless. processName is the .exe name without extension.
    public static void FocusProcessWindow(string processName)
    {
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(processName))
        {
            using (p)
            {
                if (p.MainWindowHandle == IntPtr.Zero) continue;
                SetForegroundWindow(p.MainWindowHandle);
                Thread.Sleep(50); // let focus settle before the key is sent
                return;
            }
        }
    }

    public static void SendKey(ushort vk, int holdMs)
    {
        // Send by hardware scan code, not virtual key. Games (Star Citizen)
        // that read raw/DirectInput ignore VK-only injects but honor scan codes.
        var scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        if (scan == 0) return; // no scan-code mapping for this key; nothing to send

        var baseFlags = KEYEVENTF_SCANCODE | (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0);

        // Star Citizen ignores a same-tick down+up. Hold the key for holdMs so
        // the game samples it as pressed across at least one input frame.
        SendOne(scan, baseFlags);                      // key down
        if (holdMs > 0) Thread.Sleep(holdMs);
        SendOne(scan, baseFlags | KEYEVENTF_KEYUP);    // key up
    }

    private static void SendOne(ushort scan, uint flags)
    {
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wScan = scan, dwFlags = flags } }
            }
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
    }

    private static bool IsExtendedKey(ushort vk) => vk switch
    {
        0x25 or 0x26 or 0x27 or 0x28 => true, // arrows
        0x2D or 0x2E => true,                 // insert, delete
        0x24 or 0x23 => true,                 // home, end
        0x21 or 0x22 => true,                 // page up, page down
        _ => false,
    };
}
