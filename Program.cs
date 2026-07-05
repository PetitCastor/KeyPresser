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

    private bool _paused;

    private string _configPath = "";
    private string _keyName = DefaultKey;
    private ushort _vk;
    private int _intervalSeconds = DefaultIntervalSeconds;
    private int _holdMs = DefaultHoldMs;

    private DateTime? _lastTriggerUtc;
    private DateTime _nextTriggerUtc;
    private int _flashTicksRemaining;

    // Last icon state actually drawn, so Tick can skip redundant GDI work.
    private int _drawnSweepDegrees = -1;
    private bool _drawnFlash;

    public TrayAppContext()
    {
        LoadConfig();

        _statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
        _pauseItem = new ToolStripMenuItem("Pause", null, (_, _) => TogglePause());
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

        _trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = true,
            ContextMenuStrip = menu,
            Text = "KeyPresser"
        };

        ResetCountdown();

        _animTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _animTimer.Tick += (_, _) => Tick();
        _animTimer.Start();

        Tick();
    }

    private void LoadConfig()
    {
        _configPath = Path.Combine(AppContext.BaseDirectory, "config.ini");

        if (!File.Exists(_configPath))
        {
            File.WriteAllLines(_configPath, new[]
            {
                "; Key = single character or name (F1-F24, SPACE, ENTER, TAB, etc.)",
                "Key=W",
                "; Interval in seconds between presses",
                "IntervalSeconds=300",
                "; How long to hold the key down, milliseconds (Star Citizen needs ~100)",
                "HoldMs=100"
            });
        }

        string keyName = DefaultKey;
        int intervalSeconds = DefaultIntervalSeconds;
        int holdMs = DefaultHoldMs;

        foreach (var rawLine in File.ReadAllLines(_configPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;

            var parts = line.Split('=', 2);
            if (parts.Length != 2) continue;

            var name = parts[0].Trim();
            var value = parts[1].Trim();

            if (name.Equals("Key", StringComparison.OrdinalIgnoreCase))
                keyName = value;
            else if (name.Equals("IntervalSeconds", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, out var parsed) && parsed > 0)
                    intervalSeconds = parsed;
            }
            else if (name.Equals("HoldMs", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value, out var parsedHold) && parsedHold >= 0)
                    holdMs = parsedHold;
            }
        }

        if (!KeyMap.TryGetVirtualKey(keyName, out var vk))
        {
            keyName = DefaultKey;
            KeyMap.TryGetVirtualKey(DefaultKey, out vk);
        }

        _keyName = keyName;
        _vk = vk;
        _intervalSeconds = intervalSeconds;
        _holdMs = holdMs;
        ResetCountdown();
    }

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
        // SendKey sleeps for the hold duration; run it off the UI thread so the
        // tray menu and animation stay responsive while the key is held.
        var vk = _vk;
        var holdMs = _holdMs;
        Task.Run(() => NativeMethods.SendKey(vk, holdMs));

        _lastTriggerUtc = DateTime.UtcNow;
        ResetCountdown();
        _flashTicksRemaining = 5;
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

        oldIcon?.Dispose();
    }

    private void OpenConfigFolder()
    {
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_configPath}\"");
    }

    private void ExitApp()
    {
        _animTimer.Stop();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        Application.Exit();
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

    public static void SendKey(ushort vk, int holdMs)
    {
        // Send by hardware scan code, not virtual key. Games (Star Citizen)
        // that read raw/DirectInput ignore VK-only injects but honor scan codes.
        var scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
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
