using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace BattTray
{
    internal static class Program
    {
        private const uint TIMER_POLL = 1;
        private const uint TIMER_DEBOUNCE_DEV = 2;
        private const uint TIMER_AUTOPIN = 3;
        private const uint POLL_INTERVAL_MS = 20000; // 20s background poll + instant WM_DEVICECHANGE wake
        private const uint WM_POLL_DONE = NativeWin32.WM_USER + 100;

        // Context menu command IDs
        private const uint CMD_REFRESH = 1001;
        private const uint CMD_STYLE_BAR = 1002;
        private const uint CMD_STYLE_NUM = 1003;
        private const uint CMD_CHIME_TOGGLE = 1004;
        private const uint CMD_THRESH_10 = 1010;
        private const uint CMD_THRESH_15 = 1015;
        private const uint CMD_THRESH_20 = 1020;
        private const uint CMD_THRESH_25 = 1025;
        private const uint CMD_TEST_LOW = 1030;
        private const uint CMD_TEST_CRIT = 1031;
        private const uint CMD_STARTUP = 1040;
        private const uint CMD_PIN_ALL = 1041;
        private const uint CMD_HIDE_SLEEP = 1042;
        private const uint CMD_EXIT = 1099;

        private sealed class ActiveIcon
        {
            public uint Uid;
            public IntPtr HIcon;
        }

        private static IntPtr _hWnd;
        private static uint _wmTaskbarCreated;
        private static NativeWin32.WndProcDelegate _wndProcKeepAlive;
        private static IntPtr _devNotifyHid;
        private static IntPtr _devNotifyBatt;
        private static IntPtr _devNotifyBt;

        private static readonly object _syncLock = new object();
        private static readonly Dictionary<string, PeripheralState> _tracked = new Dictionary<string, PeripheralState>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, ActiveIcon> _trayIcons = new Dictionary<string, ActiveIcon>(StringComparer.OrdinalIgnoreCase);
        private static HashSet<string> _lastPresent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static int _pollingFlag;

        // User settings (persisted in batttray.ini)
        private static bool _numberMode = false;
        private static bool _chimeEnabled = true;
        private static int _lowThreshold = 20;
        private static bool _autoPin = true;
        private static bool _hideSleeping = false;
        private static bool _lightTaskbar = false;
        private static string _iniPath;

        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length > 0 && string.Equals(args[0], "--dump", StringComparison.OrdinalIgnoreCase))
            {
                var tmp = new Dictionary<string, PeripheralState>(StringComparer.OrdinalIgnoreCase);
                var pres = DeviceReaders.DiscoverAndPoll(tmp);
                string outFile = args.Length > 1 ? args[1] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "status.txt");
                using (var sw = new StreamWriter(outFile, false))
                {
                    foreach (var kv in tmp)
                    {
                        if (!pres.Contains(kv.Key)) continue;
                        sw.WriteLine(kv.Value.BuildMenuSummary());
                        sw.WriteLine("  " + kv.Value.BuildTooltip().Replace("\n", " | "));
                    }
                }
                return;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\BattTray_SingleInstance_v1", out createdNew))
            {
                if (!createdNew) return;

                NativeWin32.SetProcessDPIAware();
                _iniPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "batttray.ini");
                LoadConfig();
                _lightTaskbar = IsLightTaskbar();

                IntPtr hInst = NativeWin32.GetModuleHandleW(null);
                _wndProcKeepAlive = WndProc;

                var wc = new NativeWin32.WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(NativeWin32.WNDCLASSEXW)),
                    lpfnWndProc = _wndProcKeepAlive,
                    hInstance = hInst,
                    lpszClassName = "BattTrayHiddenWndClass"
                };
                if (NativeWin32.RegisterClassExW(ref wc) == 0) return;

                _hWnd = NativeWin32.CreateWindowExW(0, wc.lpszClassName, "BattTray", 0,
                    0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                if (_hWnd == IntPtr.Zero) return;

                _wmTaskbarCreated = NativeWin32.RegisterWindowMessageW("TaskbarCreated");

                // Register instant Windows plug/unplug & Bluetooth arrival notifications
                _devNotifyHid = RegisterDevInterface(_hWnd, NativeWin32.GUID_DEVINTERFACE_HID);
                _devNotifyBatt = RegisterDevInterface(_hWnd, NativeWin32.GUID_BATT_SVC);
                _devNotifyBt = RegisterDevInterface(_hWnd, NativeWin32.GUID_DEVINTERFACE_BLUETOOTH);

                // Discover all currently connected devices immediately + periodic poll
                TriggerPollAsync();
                NativeWin32.SetTimer(_hWnd, (UIntPtr)TIMER_POLL, POLL_INTERVAL_MS, IntPtr.Zero);

                NativeWin32.MSG msg;
                while (NativeWin32.GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                {
                    NativeWin32.TranslateMessage(ref msg);
                    NativeWin32.DispatchMessageW(ref msg);
                }

                UnregisterNotifications();
                RemoveAllTrayIcons();
            }
        }

        private static IntPtr RegisterDevInterface(IntPtr hWnd, Guid classGuid)
        {
            int sz = Marshal.SizeOf(typeof(NativeWin32.DEV_BROADCAST_DEVICEINTERFACE));
            IntPtr buf = Marshal.AllocHGlobal(sz);
            try
            {
                var filter = new NativeWin32.DEV_BROADCAST_DEVICEINTERFACE
                {
                    dbcc_size = sz,
                    dbcc_devicetype = NativeWin32.DBT_DEVTYP_DEVICEINTERFACE,
                    dbcc_classguid = classGuid
                };
                Marshal.StructureToPtr(filter, buf, false);
                return NativeWin32.RegisterDeviceNotificationW(hWnd, buf, NativeWin32.DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private static void UnregisterNotifications()
        {
            if (_devNotifyHid != IntPtr.Zero) NativeWin32.UnregisterDeviceNotification(_devNotifyHid);
            if (_devNotifyBatt != IntPtr.Zero) NativeWin32.UnregisterDeviceNotification(_devNotifyBatt);
            if (_devNotifyBt != IntPtr.Zero) NativeWin32.UnregisterDeviceNotification(_devNotifyBt);
        }

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == _wmTaskbarCreated && _wmTaskbarCreated != 0)
            {
                RebuildAllTrayIcons();
                return IntPtr.Zero;
            }

            switch (msg)
            {
                case NativeWin32.WM_TIMER:
                    uint id = (uint)wParam.ToInt64();
                    if (id == TIMER_POLL)
                    {
                        TriggerPollAsync();
                    }
                    else if (id == TIMER_DEBOUNCE_DEV)
                    {
                        NativeWin32.KillTimer(hWnd, (UIntPtr)TIMER_DEBOUNCE_DEV);
                        TriggerPollAsync();
                    }
                    else if (id == TIMER_AUTOPIN)
                    {
                        NativeWin32.KillTimer(hWnd, (UIntPtr)TIMER_AUTOPIN);
                        if (_autoPin) SetIconsPinned(true);
                    }
                    return IntPtr.Zero;

                case WM_POLL_DONE:
                    SyncTrayIcons();
                    CheckLowBatteryChimes();
                    TrimMemory();
                    return IntPtr.Zero;

                case NativeWin32.WM_SETTINGCHANGE:
                    bool light = IsLightTaskbar();
                    if (light != _lightTaskbar)
                    {
                        _lightTaskbar = light;
                        SyncTrayIcons();
                    }
                    return IntPtr.Zero;

                case NativeWin32.WM_DEVICECHANGE:
                    int evtType = (int)wParam;
                    if (evtType == NativeWin32.DBT_DEVNODES_CHANGED ||
                        evtType == NativeWin32.DBT_DEVICEARRIVAL ||
                        evtType == NativeWin32.DBT_DEVICEREMOVECOMPLETE)
                    {
                        // Fast 1.2s debounce so newly turned-on controllers/headsets appear right away
                        NativeWin32.SetTimer(hWnd, (UIntPtr)TIMER_DEBOUNCE_DEV, 1200, IntPtr.Zero);
                    }
                    return IntPtr.Zero;

                case NativeWin32.WM_POWERBROADCAST:
                    if ((int)wParam == NativeWin32.PBT_APMRESUMEAUTOMATIC)
                    {
                        NativeWin32.SetTimer(hWnd, (UIntPtr)TIMER_DEBOUNCE_DEV, 2000, IntPtr.Zero);
                    }
                    return IntPtr.Zero;

                case NativeWin32.WM_TRAYICON:
                    int evt = (int)(lParam.ToInt64() & 0xFFFF);
                    if (evt == NativeWin32.WM_RBUTTONUP || evt == NativeWin32.WM_CONTEXTMENU || evt == NativeWin32.WM_LBUTTONUP)
                    {
                        ShowContextMenu(hWnd);
                    }
                    return IntPtr.Zero;

                case NativeWin32.WM_DESTROY:
                    NativeWin32.KillTimer(hWnd, (UIntPtr)TIMER_POLL);
                    NativeWin32.PostQuitMessage(0);
                    return IntPtr.Zero;
            }

            return NativeWin32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static void TriggerPollAsync()
        {
            if (Interlocked.CompareExchange(ref _pollingFlag, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    lock (_syncLock)
                    {
                        _lastPresent = DeviceReaders.DiscoverAndPoll(_tracked);
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _pollingFlag, 0);
                    if (_hWnd != IntPtr.Zero)
                        NativeWin32.PostMessageW(_hWnd, WM_POLL_DONE, IntPtr.Zero, IntPtr.Zero);
                }
            });
        }

        private static int GetTrayIconSize()
        {
            int sz = NativeWin32.GetSystemMetrics(NativeWin32.SM_CXSMICON);
            return sz >= 16 ? sz : 16;
        }

        private static List<PeripheralState> GetVisibleDevicesSnapshot()
        {
            var list = new List<PeripheralState>();
            lock (_syncLock)
            {
                foreach (var kv in _tracked)
                {
                    if (!_lastPresent.Contains(kv.Key)) continue;
                    var st = kv.Value;
                    if (_hideSleeping && !st.Online) continue;
                    list.Add(st);
                }
            }
            list.Sort((a, b) =>
            {
                int cmp = ((int)a.Kind).CompareTo((int)b.Kind);
                return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        /// <summary>
        /// Dynamically adds tray icons for newly detected devices, updates existing ones,
        /// and cleanly removes tray icons for disconnected devices.
        /// </summary>
        private static void SyncTrayIcons()
        {
            var visible = GetVisibleDevicesSnapshot();
            var visibleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int size = GetTrayIconSize();
            bool addedAny = false;

            foreach (var st in visible)
            {
                visibleIds.Add(st.Id);
                IntPtr hIcon = TrayIcons.CreateIcon(st, _lightTaskbar, _numberMode, size);

                ActiveIcon existing;
                if (_trayIcons.TryGetValue(st.Id, out existing))
                {
                    IntPtr old = existing.HIcon;
                    existing.HIcon = hIcon;
                    var nid = new NativeWin32.NOTIFYICONDATAW
                    {
                        cbSize = (uint)Marshal.SizeOf(typeof(NativeWin32.NOTIFYICONDATAW)),
                        hWnd = _hWnd,
                        uID = existing.Uid,
                        uFlags = NativeWin32.NIF_ICON | NativeWin32.NIF_TIP | NativeWin32.NIF_SHOWTIP,
                        hIcon = hIcon,
                        szTip = st.BuildTooltip()
                    };
                    NativeWin32.Shell_NotifyIconW(NativeWin32.NIM_MODIFY, ref nid);
                    if (old != IntPtr.Zero) NativeWin32.DestroyIcon(old);
                }
                else
                {
                    var nid = new NativeWin32.NOTIFYICONDATAW
                    {
                        cbSize = (uint)Marshal.SizeOf(typeof(NativeWin32.NOTIFYICONDATAW)),
                        hWnd = _hWnd,
                        uID = st.TrayUid,
                        uFlags = NativeWin32.NIF_MESSAGE | NativeWin32.NIF_ICON | NativeWin32.NIF_TIP | NativeWin32.NIF_SHOWTIP,
                        uCallbackMessage = NativeWin32.WM_TRAYICON,
                        hIcon = hIcon,
                        szTip = st.BuildTooltip()
                    };
                    NativeWin32.Shell_NotifyIconW(NativeWin32.NIM_ADD, ref nid);
                    nid.uTimeoutOrVersion = NativeWin32.NOTIFYICON_VERSION_4;
                    NativeWin32.Shell_NotifyIconW(NativeWin32.NIM_SETVERSION, ref nid);

                    _trayIcons[st.Id] = new ActiveIcon { Uid = st.TrayUid, HIcon = hIcon };
                    addedAny = true;
                }
            }

            // Remove icons for disconnected devices
            var toRemove = new List<string>();
            foreach (var kv in _trayIcons)
            {
                if (!visibleIds.Contains(kv.Key)) toRemove.Add(kv.Key);
            }
            foreach (string remId in toRemove)
            {
                var ai = _trayIcons[remId];
                var nid = new NativeWin32.NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(NativeWin32.NOTIFYICONDATAW)),
                    hWnd = _hWnd,
                    uID = ai.Uid
                };
                NativeWin32.Shell_NotifyIconW(NativeWin32.NIM_DELETE, ref nid);
                if (ai.HIcon != IntPtr.Zero) NativeWin32.DestroyIcon(ai.HIcon);
                _trayIcons.Remove(remId);
            }

            // If new devices appeared and Auto-Pin is ON, promote them on Windows 11 taskbar after Explorer registers them
            if (addedAny && _autoPin)
            {
                NativeWin32.SetTimer(_hWnd, (UIntPtr)TIMER_AUTOPIN, 450, IntPtr.Zero);
            }
        }

        private static void RebuildAllTrayIcons()
        {
            RemoveAllTrayIcons();
            SyncTrayIcons();
        }

        private static void RemoveAllTrayIcons()
        {
            foreach (var kv in _trayIcons)
            {
                var nid = new NativeWin32.NOTIFYICONDATAW
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(NativeWin32.NOTIFYICONDATAW)),
                    hWnd = _hWnd,
                    uID = kv.Value.Uid
                };
                NativeWin32.Shell_NotifyIconW(NativeWin32.NIM_DELETE, ref nid);
                if (kv.Value.HIcon != IntPtr.Zero) NativeWin32.DestroyIcon(kv.Value.HIcon);
            }
            _trayIcons.Clear();
        }

        private static void CheckLowBatteryChimes()
        {
            if (!_chimeEnabled) return;
            bool playCrit = false, playLow = false;

            lock (_syncLock)
            {
                foreach (var kv in _tracked)
                {
                    if (!_lastPresent.Contains(kv.Key)) continue;
                    var d = kv.Value;
                    if (!d.Online || d.Percent < 0) continue;

                    if (d.Charging || d.Full || d.Percent > _lowThreshold + 5)
                        d.LowChimeFired = false;
                    if (d.Charging || d.Full || d.Percent > 15)
                        d.CriticalChimeFired = false;

                    if (d.Charging || d.Full) continue;

                    if (d.Percent <= 10 && !d.CriticalChimeFired)
                    {
                        d.CriticalChimeFired = true;
                        d.LowChimeFired = true;
                        playCrit = true;
                    }
                    else if (d.Percent <= _lowThreshold && !d.LowChimeFired)
                    {
                        d.LowChimeFired = true;
                        playLow = true;
                    }
                }
            }

            if (playCrit) ChimeAudio.PlayCritical();
            else if (playLow) ChimeAudio.PlayLow();
        }

        private static void ShowContextMenu(IntPtr hWnd)
        {
            IntPtr menu = NativeWin32.CreatePopupMenu();
            IntPtr styleSub = NativeWin32.CreatePopupMenu();
            IntPtr chimeSub = NativeWin32.CreatePopupMenu();

            var visible = GetVisibleDevicesSnapshot();
            if (visible.Count == 0)
            {
                NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING | NativeWin32.MF_GRAYED | NativeWin32.MF_DISABLED,
                    UIntPtr.Zero, "Scanning for wireless devices...");
            }
            else
            {
                foreach (var d in visible)
                {
                    NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING | NativeWin32.MF_GRAYED | NativeWin32.MF_DISABLED,
                        UIntPtr.Zero, d.BuildMenuSummary());
                }
            }
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_SEPARATOR, UIntPtr.Zero, null);

            NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING, (UIntPtr)CMD_REFRESH, "Scan / Refresh Now");

            NativeWin32.AppendMenuW(styleSub, NativeWin32.MF_STRING | (!_numberMode ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_STYLE_BAR, "Fluent Icon + Battery Bar");
            NativeWin32.AppendMenuW(styleSub, NativeWin32.MF_STRING | (_numberMode ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_STYLE_NUM, "Compact Percentage");
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_POPUP, (UIntPtr)(ulong)styleSub.ToInt64(), "Icon Style");

            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING | (_chimeEnabled ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_CHIME_TOGGLE, "Enable Low-Battery Chime");
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING | (_lowThreshold == 10 ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_THRESH_10, "Alert at 10%");
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING | (_lowThreshold == 15 ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_THRESH_15, "Alert at 15%");
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING | (_lowThreshold == 20 ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_THRESH_20, "Alert at 20%");
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING | (_lowThreshold == 25 ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_THRESH_25, "Alert at 25%");
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING, (UIntPtr)CMD_TEST_LOW, "Test Low Chime");
            NativeWin32.AppendMenuW(chimeSub, NativeWin32.MF_STRING, (UIntPtr)CMD_TEST_CRIT, "Test Critical Chime");
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_POPUP, (UIntPtr)(ulong)chimeSub.ToInt64(), "Low-Battery Chime");

            NativeWin32.AppendMenuW(menu, NativeWin32.MF_SEPARATOR, UIntPtr.Zero, null);

            bool autoStart = IsStartupEnabled();
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING | (autoStart ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_STARTUP, "Start with Windows");
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING | (_autoPin ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_PIN_ALL, "Always Show Icons on Taskbar");
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING | (_hideSleeping ? NativeWin32.MF_CHECKED : 0),
                (UIntPtr)CMD_HIDE_SLEEP, "Hide Sleeping Devices");

            NativeWin32.AppendMenuW(menu, NativeWin32.MF_SEPARATOR, UIntPtr.Zero, null);
            NativeWin32.AppendMenuW(menu, NativeWin32.MF_STRING, (UIntPtr)CMD_EXIT, "Exit");

            NativeWin32.POINT pt;
            NativeWin32.GetCursorPos(out pt);
            NativeWin32.SetForegroundWindow(hWnd);

            uint cmd = NativeWin32.TrackPopupMenuEx(menu,
                NativeWin32.TPM_RIGHTBUTTON | NativeWin32.TPM_NONOTIFY | NativeWin32.TPM_RETURNCMD | NativeWin32.TPM_BOTTOMALIGN,
                pt.X, pt.Y, hWnd, IntPtr.Zero);

            NativeWin32.DestroyMenu(menu);
            NativeWin32.PostMessageW(hWnd, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_REFRESH:
                    TriggerPollAsync();
                    break;
                case CMD_STYLE_BAR:
                    _numberMode = false; SaveConfig(); SyncTrayIcons();
                    break;
                case CMD_STYLE_NUM:
                    _numberMode = true; SaveConfig(); SyncTrayIcons();
                    break;
                case CMD_CHIME_TOGGLE:
                    _chimeEnabled = !_chimeEnabled; SaveConfig();
                    break;
                case CMD_THRESH_10: SetThreshold(10); break;
                case CMD_THRESH_15: SetThreshold(15); break;
                case CMD_THRESH_20: SetThreshold(20); break;
                case CMD_THRESH_25: SetThreshold(25); break;
                case CMD_TEST_LOW: ChimeAudio.PlayLow(); break;
                case CMD_TEST_CRIT: ChimeAudio.PlayCritical(); break;
                case CMD_STARTUP:
                    SetStartupEnabled(!autoStart);
                    break;
                case CMD_PIN_ALL:
                    _autoPin = !_autoPin;
                    SaveConfig();
                    SetIconsPinned(_autoPin);
                    break;
                case CMD_HIDE_SLEEP:
                    _hideSleeping = !_hideSleeping;
                    SaveConfig();
                    SyncTrayIcons();
                    break;
                case CMD_EXIT:
                    NativeWin32.DestroyWindow(hWnd);
                    break;
            }
        }

        private static void SetThreshold(int val)
        {
            _lowThreshold = val;
            lock (_syncLock)
            {
                foreach (var d in _tracked.Values) d.LowChimeFired = false;
            }
            SaveConfig();
        }

        private static bool IsLightTaskbar()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("SystemUsesLightTheme");
                        if (v is int) return ((int)v) != 0;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                    return key != null && key.GetValue("BattTray") != null;
            }
            catch { return false; }
        }

        private static void SetStartupEnabled(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (enable)
                        key.SetValue("BattTray", "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\"");
                    else
                        key.DeleteValue("BattTray", false);
                }
            }
            catch { }
        }

        private static void SetIconsPinned(bool pin)
        {
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                using (var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", true))
                {
                    if (root == null) return;
                    foreach (string subName in root.GetSubKeyNames())
                    {
                        using (var sub = root.OpenSubKey(subName, true))
                        {
                            if (sub == null) continue;
                            string path = sub.GetValue("ExecutablePath") as string;
                            if (path == null || !path.Equals(exe, StringComparison.OrdinalIgnoreCase)) continue;
                            sub.SetValue("IsPromoted", pin ? 1 : 0, RegistryValueKind.DWord);
                        }
                    }
                }
            }
            catch { }
        }

        private static void LoadConfig()
        {
            try
            {
                if (!File.Exists(_iniPath)) return;
                foreach (string raw in File.ReadAllLines(_iniPath))
                {
                    string line = raw.Trim();
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (k == "NumberMode") _numberMode = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "ChimeEnabled") _chimeEnabled = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "AutoPin") _autoPin = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "HideSleeping") _hideSleeping = (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "LowThreshold")
                    {
                        int t;
                        if (int.TryParse(v, out t) && t >= 5 && t <= 50) _lowThreshold = t;
                    }
                }
            }
            catch { }
        }

        private static void SaveConfig()
        {
            try
            {
                File.WriteAllLines(_iniPath, new[]
                {
                    "NumberMode=" + (_numberMode ? "1" : "0"),
                    "ChimeEnabled=" + (_chimeEnabled ? "1" : "0"),
                    "LowThreshold=" + _lowThreshold,
                    "AutoPin=" + (_autoPin ? "1" : "0"),
                    "HideSleeping=" + (_hideSleeping ? "1" : "0")
                });
            }
            catch { }
        }

        private static void TrimMemory()
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, false);
                NativeWin32.EmptyWorkingSet(NativeWin32.GetCurrentProcess());
            }
            catch { }
        }
    }
}
