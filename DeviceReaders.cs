using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace BattTray
{
    internal enum PeripheralKind
    {
        Mouse = 0,
        Keyboard = 1,
        Headset = 2,
        Controller = 3,
        Earbuds = 4,
        Generic = 5
    }

    internal sealed class PeripheralState
    {
        public string Id;             // Stable hardware key (e.g. "razer:1532:00B9", "ble:686CE6415894")
        public uint TrayUid;          // Deterministic Win32 tray uID so Windows remembers pin state
        public PeripheralKind Kind;
        public string Name;
        public string ShortName;
        public string Transport;      // "2.4GHz", "BLE", "Bluetooth", "LIGHTSPEED", "XInput"
        public bool IsDongleBacked;   // USB dongle still plugged in -> keep dimmed when device sleeps
        public bool Online;
        public int Percent = -1;
        public int LastKnownPercent = -1;
        public bool Charging;
        public bool Full;
        public int VoltageMv;
        public string CapacityLabel;
        public double RatedHours = 40.0;

        // Live drain tracker
        public DateTime DrainAnchorTime;
        public int DrainAnchorPercent = -1;
        public double MeasuredHoursPerPct = -1;

        // Low-battery chime hysteresis
        public bool LowChimeFired;
        public bool CriticalChimeFired;

        public int DisplayPercent
        {
            get { return Online && Percent >= 0 ? Percent : LastKnownPercent; }
        }

        public void ApplyReading(bool online, int pct, bool charging, bool full, string transport, int voltageMv, double ratedHours, string capacityLabel)
        {
            Online = online;
            Transport = transport;
            Charging = charging;
            Full = full;
            VoltageMv = voltageMv;
            if (ratedHours > 0) RatedHours = ratedHours;
            if (!string.IsNullOrEmpty(capacityLabel)) CapacityLabel = capacityLabel;

            if (online && pct >= 0 && pct <= 100)
            {
                Percent = pct;
                LastKnownPercent = pct;

                if (charging || full)
                {
                    DrainAnchorPercent = -1;
                    MeasuredHoursPerPct = -1;
                }
                else
                {
                    DateTime now = DateTime.UtcNow;
                    if (DrainAnchorPercent < 0 || pct > DrainAnchorPercent)
                    {
                        DrainAnchorPercent = pct;
                        DrainAnchorTime = now;
                    }
                    else
                    {
                        int drop = DrainAnchorPercent - pct;
                        double elapsedHours = (now - DrainAnchorTime).TotalHours;
                        if (drop >= 3 && elapsedHours >= 0.35)
                        {
                            double rate = elapsedHours / drop;
                            double ratedPerPct = RatedHours / 100.0;
                            if (rate >= ratedPerPct * 0.2 && rate <= ratedPerPct * 4.0)
                                MeasuredHoursPerPct = rate;
                        }
                    }
                }
            }
            else if (!online)
            {
                Percent = -1;
                Charging = false;
                Full = false;
            }
        }

        public double EstimateHoursLeft()
        {
            int p = DisplayPercent;
            if (p <= 0) return 0;
            double ratedRem = (p / 100.0) * RatedHours;
            if (MeasuredHoursPerPct > 0)
            {
                double measuredRem = p * MeasuredHoursPerPct;
                return 0.65 * measuredRem + 0.35 * ratedRem;
            }
            return ratedRem;
        }

        public string FormatHours()
        {
            int p = DisplayPercent;
            if (p < 0) return "--";
            if (Full) return "Full";
            double h = EstimateHoursLeft();
            if (h >= 10.0) return string.Format("~{0:0}h", Math.Round(h));
            if (h >= 1.0)
            {
                int hrs = (int)Math.Floor(h);
                int mins = (int)Math.Round((h - hrs) * 60.0);
                if (mins == 60) { hrs++; mins = 0; }
                return mins > 0 ? string.Format("~{0}h {1}m", hrs, mins) : string.Format("~{0}h", hrs);
            }
            return string.Format("~{0:0}m", Math.Max(5, Math.Round(h * 60.0)));
        }

        public string GetHealthText()
        {
            if (!Online) return LastKnownPercent >= 0 ? "Asleep / Off" : "Offline";
            if (Full) return "Full";
            if (Charging) return "Charging";
            if (Percent > 70) return "Optimal";
            if (Percent > 35) return "Good";
            if (Percent > 20) return "Fair";
            if (Percent > 10) return "Low";
            return "Critical";
        }

        public string BuildTooltip()
        {
            int p = DisplayPercent;
            string line1 = string.Format("{0} ({1})", Name, Online ? Transport : "Asleep");
            string line2;
            if (p < 0)
                line2 = "Battery: Not detected";
            else if (!Online)
                line2 = string.Format("Last: {0}%  |  {1} left", p, FormatHours());
            else if (Charging)
                line2 = string.Format("Battery: {0}%  |  Charging", p);
            else if (Full)
                line2 = string.Format("Battery: {0}%  |  Full", p);
            else
                line2 = string.Format("Battery: {0}%  |  {1} left", p, FormatHours());

            string line3 = VoltageMv > 0
                ? string.Format("Cap: {0} | {1:0.00}V", CapacityLabel, VoltageMv / 1000.0)
                : string.Format("Cap: {0}", CapacityLabel);

            string line4 = string.Format("Health: {0}", GetHealthText());

            string tip = line1 + "\n" + line2 + "\n" + line3 + "\n" + line4;
            if (tip.Length > 127) tip = tip.Substring(0, 127);
            return tip;
        }

        public string BuildMenuSummary()
        {
            int p = DisplayPercent;
            if (p < 0) return string.Format("{0}: Asleep", ShortName);
            string state = !Online ? "Asleep" : (Full ? "Full" : (Charging ? "Charging" : FormatHours() + " left"));
            string volt = (Online && VoltageMv > 0) ? string.Format(" · {0:0.00}V", VoltageMv / 1000.0) : "";
            return string.Format("{0}: {1}% ({2}{3})", ShortName, p, state, volt);
        }
    }

    internal static class DeviceReaders
    {
        private static readonly NativeWin32.DEVPROPKEY PKEY_IS_CONNECTED = new NativeWin32.DEVPROPKEY
        {
            fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"),
            pid = 15
        };

        private static readonly NativeWin32.DEVPROPKEY PKEY_BTH_BATTERY = new NativeWin32.DEVPROPKEY
        {
            fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
            pid = 2
        };

        private static readonly NativeWin32.DEVPROPKEY PKEY_FRIENDLY_NAME = new NativeWin32.DEVPROPKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        private sealed class BtDevice
        {
            public string Key;
            public string Name;
            public string InstanceId;
            public bool Connected;
            public int Battery;
            public bool IsBle;
        }

        /// <summary>
        /// Dynamically discovers ALL currently connected wireless peripherals (USB 2.4GHz Razer,
        /// Logitech HID++ BLE/LIGHTSPEED, HyperX wireless, ANY Bluetooth LE/Classic battery device,
        /// and XInput wireless controllers) and updates the tracked dictionary in place.
        /// Returns the set of hardware IDs that are currently present/active.
        /// </summary>
        public static HashSet<string> DiscoverAndPoll(Dictionary<string, PeripheralState> tracked)
        {
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hidPaths = EnumInterfaces(NativeWin32.GUID_DEVINTERFACE_HID);
            var btDevices = ScanAllBluetoothBatteryDevices();
            var claimedBtKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Dynamic Razer wireless HID devices (VID 0x1532, 90-byte feature report)
            ScanRazerHidDevices(tracked, present, hidPaths, btDevices, claimedBtKeys);

            // 2. Dynamic Logitech HID++ 2.0 devices (VID 0x046D, BLE / LIGHTSPEED / Bolt / USB)
            ScanLogitechHidDevices(tracked, present, hidPaths, btDevices, claimedBtKeys);

            // 3. Dynamic HyperX wireless headsets (VID 0x03F0 / 0x0951, UP=0xFF13, 0x66 protocol)
            ScanHyperXDevices(tracked, present, hidPaths);

            // 4. Sony PlayStation controllers (DualSense / DualSense Edge / DualShock 4 over USB & BT HID)
            ScanPlayStationControllers(tracked, present, hidPaths, btDevices, claimedBtKeys);

            // 5. SteelSeries wireless headsets (VID 0x1038, Arctis Nova 0xB0 & Classic Arctis 0x06/0x18)
            ScanSteelSeriesDevices(tracked, present, hidPaths);

            // 6. Corsair wireless peripherals (VID 0x1B1C, Void/HS70 0xC9/0x64 & Bragi/Slipstream 0x08/0x02/0x0F)
            ScanCorsairDevices(tracked, present, hidPaths);

            // 7. Universal Bluetooth LE & Classic battery devices (Xbox Controller, BT headsets,
            //    earbuds, BT mice, BT keyboards, styluses, anything reporting Windows BT battery!)
            bool hasBtController = false;
            foreach (var bt in btDevices)
            {
                if (claimedBtKeys.Contains(bt.Key)) continue;
                if (!bt.Connected || bt.Battery < 0 || bt.Battery > 100) continue;

                PeripheralKind kind = ClassifyKind(bt.Name);
                if (kind == PeripheralKind.Controller) hasBtController = true;

                string id = "ble:" + bt.Key;
                string cap; double hrs;
                GuessSpecs(bt.Name, kind, true, out cap, out hrs);

                var st = GetOrCreate(tracked, id, kind, bt.Name, MakeShortName(bt.Name, kind), false);
                st.ApplyReading(true, bt.Battery, false, false, bt.IsBle ? "BLE" : "Bluetooth", 0, hrs, cap);
                present.Add(id);
            }

            // 5. XInput wireless adapter fallback (for Xbox 2.4GHz USB dongle controllers when not on BLE)
            if (!hasBtController)
            {
                ScanXInputControllers(tracked, present);
            }

            return present;
        }

        private static PeripheralState GetOrCreate(Dictionary<string, PeripheralState> tracked, string id,
            PeripheralKind kind, string name, string shortName, bool isDongleBacked)
        {
            PeripheralState st;
            if (!tracked.TryGetValue(id, out st))
            {
                st = new PeripheralState
                {
                    Id = id,
                    TrayUid = ComputeStableUid(id),
                    Kind = kind,
                    Name = name,
                    ShortName = shortName,
                    IsDongleBacked = isDongleBacked
                };
                tracked[id] = st;
            }
            else
            {
                st.Kind = kind;
                if (!string.IsNullOrEmpty(name)) st.Name = name;
                if (!string.IsNullOrEmpty(shortName)) st.ShortName = shortName;
                st.IsDongleBacked = isDongleBacked;
            }
            return st;
        }

        // Preserve original uIDs (1, 2, 3) for the initial 3 peripherals so taskbar pin order stays intact,
        // and assign deterministic uIDs (100..65000) for all dynamically discovered devices.
        private static uint ComputeStableUid(string id)
        {
            if (id.Equals("razer:1532:00B9", StringComparison.OrdinalIgnoreCase)) return 1;
            if (id.Equals("logi:046D:B389", StringComparison.OrdinalIgnoreCase)) return 2;
            if (id.Equals("hyperx:03F0:0995", StringComparison.OrdinalIgnoreCase)) return 3;

            unchecked
            {
                uint hash = 2166136261u;
                for (int i = 0; i < id.Length; i++)
                {
                    hash ^= char.ToUpperInvariant(id[i]);
                    hash *= 16777619u;
                }
                return 100u + (hash % 60000u);
            }
        }

        private static PeripheralKind ClassifyKind(string name)
        {
            if (string.IsNullOrEmpty(name)) return PeripheralKind.Generic;
            string n = name.ToLowerInvariant();
            if (n.Contains("controller") || n.Contains("gamepad") || n.Contains("xbox") ||
                n.Contains("dualsense") || n.Contains("dualshock") || n.Contains("joy-con") || n.Contains("8bitdo"))
                return PeripheralKind.Controller;
            if (n.Contains("airpod") || n.Contains("buds") || n.Contains("earbud") || n.Contains("wf-"))
                return PeripheralKind.Earbuds;
            if (n.Contains("headset") || n.Contains("headphone") || n.Contains("cloud") ||
                n.Contains("arctis") || n.Contains("barracuda") || n.Contains("blackshark") ||
                n.Contains("wh-") || n.Contains("qc35") || n.Contains("qc45") || n.Contains("audio"))
                return PeripheralKind.Headset;
            if (n.Contains("keyboard") || n.Contains("tkl") || n.Contains("g515") || n.Contains("g915") ||
                n.Contains("keychron") || n.Contains("huntsman") || n.Contains("blackwidow") || n.Contains("mx keys"))
                return PeripheralKind.Keyboard;
            if (n.Contains("mouse") || n.Contains("basilisk") || n.Contains("bsk v3") ||
                n.Contains("viper") || n.Contains("deathadder") || n.Contains("superlight") ||
                n.Contains("g502") || n.Contains("g305") || n.Contains("mx master") || n.Contains("aerox"))
                return PeripheralKind.Mouse;
            return PeripheralKind.Generic;
        }

        private static string MakeShortName(string name, PeripheralKind kind)
        {
            string label = kind.ToString();
            if (string.IsNullOrEmpty(name)) return label;
            string clean = name.Replace("Wireless ", "").Replace("HyperSpeed", "HS").Trim();
            if (clean.Length > 24) clean = clean.Substring(0, 24).Trim();
            if (clean.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0) return clean;
            return label + " (" + clean + ")";
        }

        private static void GuessSpecs(string name, PeripheralKind kind, bool isBle, out string cap, out double hrs)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (n.Contains("basilisk v3 x") || n.Contains("bsk v3"))
            {
                cap = isBle ? "1x AA (2800 mAh / 535h BLE)" : "1x AA (2800 mAh / 285h)";
                hrs = isBle ? 535.0 : 285.0;
                return;
            }
            if (n.Contains("viper v3 pro"))
            {
                cap = "Li-Ion (~95h @ 1kHz)";
                hrs = 95.0;
                return;
            }
            if (n.Contains("superlight 2"))
            {
                cap = "Li-Ion (~95h)";
                hrs = 95.0;
                return;
            }
            if (n.Contains("g515"))
            {
                cap = "1500 mAh LiPo (~36h RGB)";
                hrs = 36.0;
                return;
            }
            if (n.Contains("cloud ii core") || n.Contains("cloud 2 core"))
            {
                cap = "1500 mAh (~80h)";
                hrs = 80.0;
                return;
            }
            if (n.Contains("xbox"))
            {
                cap = "2x AA (~2800 mAh / 40h)";
                hrs = 40.0;
                return;
            }
            if (n.Contains("dualsense edge"))
            {
                cap = "1050 mAh Li-Ion (~6h)";
                hrs = 6.0;
                return;
            }
            if (n.Contains("dualsense"))
            {
                cap = "1560 mAh Li-Ion (~12h)";
                hrs = 12.0;
                return;
            }
            if (n.Contains("dualshock"))
            {
                cap = "1000 mAh Li-Ion (~8h)";
                hrs = 8.0;
                return;
            }
            if (n.Contains("arctis nova"))
            {
                cap = "Li-Ion (~38h)";
                hrs = 38.0;
                return;
            }
            if (n.Contains("arctis"))
            {
                cap = "Li-Ion (~24h)";
                hrs = 24.0;
                return;
            }
            if (n.Contains("virtuoso") || n.Contains("hs80") || n.Contains("void"))
            {
                cap = "Li-Ion (~20h)";
                hrs = 20.0;
                return;
            }

            switch (kind)
            {
                case PeripheralKind.Mouse: cap = "Wireless Mouse (~70h)"; hrs = 70.0; break;
                case PeripheralKind.Keyboard: cap = "Wireless Keyboard (~40h)"; hrs = 40.0; break;
                case PeripheralKind.Headset: cap = "Wireless Headset (~35h)"; hrs = 35.0; break;
                case PeripheralKind.Controller: cap = "Wireless Controller (~30h)"; hrs = 30.0; break;
                case PeripheralKind.Earbuds: cap = "Wireless Earbuds (~7h)"; hrs = 7.0; break;
                default: cap = "Wireless Battery (~30h)"; hrs = 30.0; break;
            }
        }

        // -----------------------------------------------------------------
        // Universal Bluetooth (BLE GATT + Classic HFP) Battery Scanner
        // -----------------------------------------------------------------
        private static List<BtDevice> ScanAllBluetoothBatteryDevices()
        {
            var map = new Dictionary<string, BtDevice>(StringComparer.OrdinalIgnoreCase);

            // Pass A: BLE GATT Battery Service interfaces (instant)
            Guid bGuid = NativeWin32.GUID_BATT_SVC;
            IntPtr set = NativeWin32.SetupDiGetClassDevs(ref bGuid, IntPtr.Zero, IntPtr.Zero,
                NativeWin32.DIGCF_PRESENT | NativeWin32.DIGCF_DEVICEINTERFACE);
            if (set != new IntPtr(-1))
            {
                try
                {
                    var ifData = new NativeWin32.SP_DEVICE_INTERFACE_DATA
                    {
                        cbSize = Marshal.SizeOf(typeof(NativeWin32.SP_DEVICE_INTERFACE_DATA))
                    };
                    for (uint i = 0; NativeWin32.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref bGuid, i, ref ifData); i++)
                    {
                        uint req;
                        var devInfo = new NativeWin32.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(NativeWin32.SP_DEVINFO_DATA)) };
                        NativeWin32.SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out req, ref devInfo);
                        if (req == 0) continue;
                        IntPtr buf = Marshal.AllocHGlobal((int)req);
                        try
                        {
                            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                            NativeWin32.SetupDiGetDeviceInterfaceDetail(set, ref ifData, buf, req, out req, ref devInfo);
                        }
                        finally { Marshal.FreeHGlobal(buf); }

                        uint parentInst;
                        if (NativeWin32.CM_Get_Parent(out parentInst, devInfo.DevInst, 0) == 0)
                            TryAddBtDevNode(parentInst, true, map);
                    }
                }
                finally { NativeWin32.SetupDiDestroyDeviceInfoList(set); }
            }

            // Pass B: All Bluetooth class devnodes (catches Classic BT headphones/earbuds/speakers with HFP battery!)
            Guid clsGuid = NativeWin32.GUID_DEVCLASS_BLUETOOTH;
            IntPtr cSet = NativeWin32.SetupDiGetClassDevs(ref clsGuid, IntPtr.Zero, IntPtr.Zero, NativeWin32.DIGCF_PRESENT);
            if (cSet != new IntPtr(-1))
            {
                try
                {
                    var devInfo = new NativeWin32.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(NativeWin32.SP_DEVINFO_DATA)) };
                    for (uint i = 0; NativeWin32.SetupDiEnumDeviceInfo(cSet, i, ref devInfo); i++)
                    {
                        TryAddBtDevNode(devInfo.DevInst, false, map);
                    }
                }
                finally { NativeWin32.SetupDiDestroyDeviceInfoList(cSet); }
            }

            return new List<BtDevice>(map.Values);
        }

        private static void TryAddBtDevNode(uint devInst, bool isBleHint, Dictionary<string, BtDevice> map)
        {
            uint ptype, sz = 16;
            byte[] bb = new byte[16];
            var kBatt = PKEY_BTH_BATTERY;
            if (NativeWin32.CM_Get_DevNode_PropertyW(devInst, ref kBatt, out ptype, bb, ref sz, 0) != 0 || sz < 1)
                return;
            int batt = bb[0];
            if (batt > 100) return;

            char[] idBuf = new char[256];
            if (NativeWin32.CM_Get_Device_IDW(devInst, idBuf, (uint)idBuf.Length, 0) != 0) return;
            string instId = new string(idBuf).TrimEnd('\0');
            if (string.IsNullOrEmpty(instId)) return;

            // Normalize key by Bluetooth MAC if present so BLE + HFP entries for same headset deduplicate
            string key = ExtractBtKey(instId);
            if (map.ContainsKey(key)) return;

            sz = 256;
            byte[] nb = new byte[256];
            var kName = PKEY_FRIENDLY_NAME;
            string fname = "";
            if (NativeWin32.CM_Get_DevNode_PropertyW(devInst, ref kName, out ptype, nb, ref sz, 0) == 0 && sz >= 2)
                fname = Encoding.Unicode.GetString(nb, 0, (int)sz).TrimEnd('\0');
            if (string.IsNullOrEmpty(fname)) fname = "Bluetooth Device";

            sz = 16;
            byte[] cb = new byte[16];
            var kConn = PKEY_IS_CONNECTED;
            bool conn = NativeWin32.CM_Get_DevNode_PropertyW(devInst, ref kConn, out ptype, cb, ref sz, 0) == 0 && cb[0] != 0;

            bool isBle = isBleHint || instId.StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase);
            map[key] = new BtDevice
            {
                Key = key,
                Name = fname,
                InstanceId = instId,
                Connected = conn,
                Battery = batt,
                IsBle = isBle
            };
        }

        private static string ExtractBtKey(string instId)
        {
            string up = instId.ToUpperInvariant();
            int idx = up.IndexOf("DEV_");
            if (idx >= 0 && idx + 16 <= up.Length)
                return up.Substring(idx + 4, 12);
            // Classic BT: BTHENUM\DEV_XXXXXXXXXXXX\... or ...\7&...&000000000000_XXXXXXXXXXXX
            int lastAmp = up.LastIndexOf('&');
            if (lastAmp >= 0 && up.Length - lastAmp >= 13)
            {
                string tail = up.Substring(lastAmp + 1);
                int us = tail.IndexOf('_');
                if (us > 0) tail = tail.Substring(0, us);
                if (tail.Length >= 12) return tail.Substring(0, 12);
            }
            return up;
        }

        // -----------------------------------------------------------------
        // Dynamic Razer Wireless HID Scanner (any VID 0x1532 with 90B feature)
        // -----------------------------------------------------------------
        private static void ScanRazerHidDevices(Dictionary<string, PeripheralState> tracked, HashSet<string> present,
            List<string> hidPaths, List<BtDevice> btDevices, HashSet<string> claimedBtKeys)
        {
            // Check if Basilisk V3 X is currently active on BLE
            foreach (var bt in btDevices)
            {
                if (bt.Name.IndexOf("BSK V3", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    bt.Name.IndexOf("Basilisk", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    claimedBtKeys.Add(bt.Key);
                    if (bt.Connected && bt.Battery >= 0)
                    {
                        string id = "razer:1532:00B9";
                        string cap; double hrs;
                        GuessSpecs("Razer Basilisk V3 X HS", PeripheralKind.Mouse, true, out cap, out hrs);
                        var st = GetOrCreate(tracked, id, PeripheralKind.Mouse, "Razer Basilisk V3 X HS", "Mouse (Basilisk V3 X)", false);
                        st.ApplyReading(true, bt.Battery, false, false, "BLE", 0, hrs, cap);
                        present.Add(id);
                    }
                }
            }

            var seenPid = new HashSet<ushort>();
            foreach (var path in hidPaths)
            {
                string up = path.ToUpperInvariant();
                if (!up.Contains("VID_1532")) continue;

                using (var h = NativeWin32.CreateFile(path, 0,
                    NativeWin32.FILE_SHARE_READ | NativeWin32.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeWin32.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    var attr = new NativeWin32.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(NativeWin32.HIDD_ATTRIBUTES)) };
                    if (!NativeWin32.HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x1532) continue;
                    if (seenPid.Contains(attr.ProductID)) continue;

                    IntPtr ppd;
                    NativeWin32.HIDP_CAPS caps;
                    if (!NativeWin32.HidD_GetPreparsedData(h, out ppd)) continue;
                    NativeWin32.HidP_GetCaps(ppd, out caps);
                    NativeWin32.HidD_FreePreparsedData(ppd);
                    if (caps.FeatureReportByteLength < 90) continue;

                    seenPid.Add(attr.ProductID);
                    string id = string.Format("razer:{0:X4}:{1:X4}", attr.VendorID, attr.ProductID);
                    if (present.Contains(id)) continue; // Already active on BLE

                    string prod = ReadProductString(h);
                    if (string.IsNullOrEmpty(prod)) prod = "Razer Wireless Device";
                    string displayName = prod.Replace("HyperSpeed", "HS");
                    PeripheralKind kind = ClassifyKind(prod);
                    if (kind == PeripheralKind.Generic) kind = PeripheralKind.Mouse;

                    string cap; double hrs;
                    GuessSpecs(prod, kind, false, out cap, out hrs);

                    var st = GetOrCreate(tracked, id, kind, displayName, MakeShortName(prod, kind), true);
                    int featLen = caps.FeatureReportByteLength;
                    int off = featLen == 91 ? 1 : 0;

                    int pct = -1;
                    bool gotReply = false;
                    foreach (byte tx in new byte[] { 0x1F, 0x3F })
                    {
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            byte[] pkt = BuildRazerPacket(featLen, off, tx, 0x07, 0x80, 0x02);
                            if (!NativeWin32.HidD_SetFeature(h, pkt, (uint)pkt.Length)) continue;
                            for (int poll = 0; poll < 10; poll++)
                            {
                                Thread.Sleep(4);
                                byte[] r = new byte[featLen];
                                if (!NativeWin32.HidD_GetFeature(h, r, (uint)r.Length)) continue;
                                if (r[off + 6] == 0x07 && r[off + 7] == 0x80)
                                {
                                    byte status = r[off + 0];
                                    if (status == 0x02)
                                    {
                                        gotReply = true;
                                        if (r[off + 9] > 0)
                                            pct = Math.Min(100, (int)Math.Round(r[off + 9] * 100.0 / 255.0));
                                        goto doneRazer;
                                    }
                                    if (status == 0x04) { gotReply = true; goto doneRazer; }
                                }
                            }
                        }
                    }

                doneRazer:
                    if (pct >= 0)
                    {
                        bool charging = false;
                        // Query charging state (0x07/0x84) for rechargeable Razer devices
                        if (attr.ProductID != 0x00B9)
                        {
                            byte[] cpkt = BuildRazerPacket(featLen, off, 0x1F, 0x07, 0x84, 0x02);
                            if (NativeWin32.HidD_SetFeature(h, cpkt, (uint)cpkt.Length))
                            {
                                for (int poll = 0; poll < 8; poll++)
                                {
                                    Thread.Sleep(4);
                                    byte[] cr = new byte[featLen];
                                    if (NativeWin32.HidD_GetFeature(h, cr, (uint)cr.Length) &&
                                        cr[off + 0] == 0x02 && cr[off + 6] == 0x07 && cr[off + 7] == 0x84)
                                    {
                                        charging = cr[off + 9] != 0;
                                        break;
                                    }
                                }
                            }
                        }
                        st.ApplyReading(true, pct, charging, false, "2.4GHz", 0, hrs, cap);
                        present.Add(id);
                    }
                    else if (gotReply)
                    {
                        st.ApplyReading(false, -1, false, false, "2.4GHz", 0, hrs, cap);
                        present.Add(id);
                    }
                }
            }
        }

        private static byte[] BuildRazerPacket(int featLen, int off, byte tx, byte cls, byte cmd, byte dsz)
        {
            byte[] pkt = new byte[featLen];
            pkt[off + 0] = 0x00;
            pkt[off + 1] = tx;
            pkt[off + 5] = dsz;
            pkt[off + 6] = cls;
            pkt[off + 7] = cmd;
            byte crc = 0;
            for (int k = 2; k < 88; k++) crc ^= pkt[off + k];
            pkt[off + 88] = crc;
            return pkt;
        }

        // -----------------------------------------------------------------
        // Dynamic Logitech HID++ 2.0 Scanner (BLE / LIGHTSPEED / Bolt / USB)
        // -----------------------------------------------------------------
        private static void ScanLogitechHidDevices(Dictionary<string, PeripheralState> tracked, HashSet<string> present,
            List<string> hidPaths, List<BtDevice> btDevices, HashSet<string> claimedBtKeys)
        {
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDirectPid = new HashSet<ushort>();
            var seenLogiNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var path in hidPaths)
            {
                string up = path.ToUpperInvariant();
                if (!up.Contains("046D")) continue;

                using (var h = NativeWin32.CreateFile(path,
                    NativeWin32.GENERIC_READ | NativeWin32.GENERIC_WRITE,
                    NativeWin32.FILE_SHARE_READ | NativeWin32.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeWin32.OPEN_EXISTING, NativeWin32.FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    var attr = new NativeWin32.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(NativeWin32.HIDD_ATTRIBUTES)) };
                    if (!NativeWin32.HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x046D) continue;
                    if (seenDirectPid.Contains(attr.ProductID)) continue;

                    IntPtr ppd;
                    NativeWin32.HIDP_CAPS caps;
                    if (!NativeWin32.HidD_GetPreparsedData(h, out ppd)) continue;
                    NativeWin32.HidP_GetCaps(ppd, out caps);
                    NativeWin32.HidD_FreePreparsedData(ppd);

                    if (caps.OutputReportByteLength != 20 || caps.InputReportByteLength != 20) continue;
                    if (caps.UsagePage != 0xFF43 && caps.UsagePage != 0xFF00) continue;

                    bool isBle = up.Contains("00001812");

                    // 1) Try direct device index 0xFF first (BLE, wired USB, and single-device LIGHTSPEED).
                    //    If 0xFF reports a battery, DO NOT probe receiver sub-slots 0x01..0x06 on this handle
                    //    (direct USB/LIGHTSPEED devices echo responses for any devIdx, causing duplicates).
                    int directSoc; bool directChg, directFull;
                    if (TryQueryLogitechBattery(h, 0xFF, out directSoc, out directChg, out directFull))
                    {
                        seenDirectPid.Add(attr.ProductID);
                        string id = string.Format("logi:{0:X4}:{1:X4}", attr.VendorID, attr.ProductID);
                        if (!seenKeys.Contains(id))
                        {
                            string name = ResolveLogitechName(h, 0xFF, up, attr.ProductID, isBle, btDevices, claimedBtKeys);
                            if (seenLogiNames.Add(name))
                            {
                                seenKeys.Add(id);
                                PeripheralKind kind = ClassifyKind(name);
                                if (kind == PeripheralKind.Generic) kind = PeripheralKind.Keyboard;
                                string cap; double hrs;
                                GuessSpecs(name, kind, isBle, out cap, out hrs);

                                var st = GetOrCreate(tracked, id, kind, name, MakeShortName(name, kind), !isBle);
                                st.ApplyReading(true, directSoc, directChg, directFull, isBle ? "BLE" : "LIGHTSPEED", 0, hrs, cap);
                                present.Add(id);
                            }
                        }
                        continue;
                    }

                    if (isBle) continue;

                    // 2) Only if 0xFF had no battery (multi-device Bolt / Unifying / LIGHTSPEED receiver),
                    //    probe paired sub-device slots 0x01..0x06 and require exact devIdx echo match.
                    for (byte devIdx = 1; devIdx <= 6; devIdx++)
                    {
                        string id = string.Format("logi:{0:X4}:{1:X4}:{2}", attr.VendorID, attr.ProductID, devIdx);
                        if (seenKeys.Contains(id)) continue;

                        int soc; bool charging, full;
                        if (!TryQueryLogitechBattery(h, devIdx, out soc, out charging, out full)) continue;

                        string name = ResolveLogitechName(h, devIdx, up, attr.ProductID, false, btDevices, claimedBtKeys);
                        if (!seenLogiNames.Add(name)) continue;

                        seenKeys.Add(id);
                        PeripheralKind kind = ClassifyKind(name);
                        if (kind == PeripheralKind.Generic) kind = PeripheralKind.Mouse;
                        string cap; double hrs;
                        GuessSpecs(name, kind, false, out cap, out hrs);

                        var st = GetOrCreate(tracked, id, kind, name, MakeShortName(name, kind), true);
                        st.ApplyReading(true, soc, charging, full, "LIGHTSPEED", 0, hrs, cap);
                        present.Add(id);
                    }
                }
            }
        }

        private static bool TryQueryLogitechBattery(SafeFileHandle h, byte devIdx, out int soc, out bool charging, out bool full)
        {
            soc = -1; charging = false; full = false;

            // Feature 0x1004: Unified Battery
            byte[] req1 = new byte[20];
            req1[0] = 0x11; req1[1] = devIdx; req1[2] = 0x00; req1[3] = 0x0A; req1[4] = 0x10; req1[5] = 0x04;
            byte[] r1 = WriteReadOverlapped(h, req1, 20, 350);
            if (r1 != null && r1[0] == 0x11 && r1[1] == devIdx && r1[2] == 0x00 && r1[4] != 0)
            {
                byte fIdx = r1[4];
                byte[] req2 = new byte[20];
                req2[0] = 0x11; req2[1] = devIdx; req2[2] = fIdx; req2[3] = 0x1A;
                byte[] r2 = WriteReadOverlapped(h, req2, 20, 350);
                if (r2 != null && r2[0] == 0x11 && r2[1] == devIdx && r2[2] == fIdx && r2[4] <= 100)
                {
                    soc = r2[4];
                    byte cs = r2[6];
                    charging = (cs == 1 || cs == 2 || cs == 4);
                    full = (cs == 3);
                    return true;
                }
            }

            // Fallback Feature 0x1000: Battery Status (older HID++ 2.0 devices)
            byte[] reqB = new byte[20];
            reqB[0] = 0x11; reqB[1] = devIdx; reqB[2] = 0x00; reqB[3] = 0x0B; reqB[4] = 0x10; reqB[5] = 0x00;
            byte[] rb1 = WriteReadOverlapped(h, reqB, 20, 300);
            if (rb1 != null && rb1[0] == 0x11 && rb1[1] == devIdx && rb1[2] == 0x00 && rb1[4] != 0)
            {
                byte fIdx = rb1[4];
                byte[] reqB2 = new byte[20];
                reqB2[0] = 0x11; reqB2[1] = devIdx; reqB2[2] = fIdx; reqB2[3] = 0x0B;
                byte[] rb2 = WriteReadOverlapped(h, reqB2, 20, 300);
                if (rb2 != null && rb2[0] == 0x11 && rb2[1] == devIdx && rb2[2] == fIdx && rb2[4] <= 100)
                {
                    soc = rb2[4];
                    byte cs = rb2[6];
                    charging = (cs == 1 || cs == 2);
                    full = (cs == 3);
                    return true;
                }
            }

            return false;
        }

        private static string ResolveLogitechName(SafeFileHandle h, byte devIdx, string upperPath, ushort pid,
            bool isBle, List<BtDevice> btDevices, HashSet<string> claimedBtKeys)
        {
            if (isBle)
            {
                foreach (var bt in btDevices)
                {
                    if (upperPath.Contains(bt.Key))
                    {
                        claimedBtKeys.Add(bt.Key);
                        if (!string.IsNullOrEmpty(bt.Name))
                            return bt.Name.StartsWith("Logitech", StringComparison.OrdinalIgnoreCase) ? bt.Name : "Logitech " + bt.Name;
                        break;
                    }
                }
            }

            // Query HID++ 2.0 Feature 0x0005 (GetDeviceName) so multi-device receivers report exact device names
            string hidppName = TryQueryLogitechDeviceName(h, devIdx);
            if (!string.IsNullOrEmpty(hidppName))
                return hidppName.StartsWith("Logitech", StringComparison.OrdinalIgnoreCase) ? hidppName : "Logitech " + hidppName;

            string prod = ReadProductString(h);
            if (!string.IsNullOrEmpty(prod)) return prod;
            return pid == 0xB389 ? "Logitech G515 LS TKL" : "Logitech Wireless";
        }

        private static string TryQueryLogitechDeviceName(SafeFileHandle h, byte devIdx)
        {
            byte[] req = new byte[20];
            req[0] = 0x11; req[1] = devIdx; req[2] = 0x00; req[3] = 0x0C; req[4] = 0x00; req[5] = 0x05;
            byte[] r = WriteReadOverlapped(h, req, 20, 250);
            if (r == null || r[0] != 0x11 || r[1] != devIdx || r[2] != 0x00 || r[4] == 0) return null;

            byte fIdx = r[4];
            byte[] reqLen = new byte[20];
            reqLen[0] = 0x11; reqLen[1] = devIdx; reqLen[2] = fIdx; reqLen[3] = 0x0C; // func 0: getCount
            byte[] rLen = WriteReadOverlapped(h, reqLen, 20, 250);
            if (rLen == null || rLen[0] != 0x11 || rLen[1] != devIdx || rLen[2] != fIdx) return null;
            int totalLen = Math.Min(48, (int)rLen[4]);
            if (totalLen <= 0) return null;

            var sb = new StringBuilder(totalLen);
            for (int off = 0; off < totalLen; off += 16)
            {
                byte[] reqChunk = new byte[20];
                reqChunk[0] = 0x11; reqChunk[1] = devIdx; reqChunk[2] = fIdx; reqChunk[3] = 0x1C; // func 1: getName
                reqChunk[4] = (byte)off;
                byte[] rc = WriteReadOverlapped(h, reqChunk, 20, 250);
                if (rc == null || rc[0] != 0x11 || rc[1] != devIdx || rc[2] != fIdx) break;
                int take = Math.Min(16, totalLen - off);
                for (int k = 0; k < take; k++)
                {
                    byte ch = rc[4 + k];
                    if (ch == 0) break;
                    if (ch >= 32 && ch < 127) sb.Append((char)ch);
                }
            }
            return sb.ToString().Trim();
        }

        // -----------------------------------------------------------------
        // Dynamic HyperX Wireless Headset Scanner (VID 03F0 / 0951, UP=FF13)
        // -----------------------------------------------------------------
        private static void ScanHyperXDevices(Dictionary<string, PeripheralState> tracked, HashSet<string> present,
            List<string> hidPaths)
        {
            var seenPid = new HashSet<ushort>();
            foreach (var path in hidPaths)
            {
                string up = path.ToUpperInvariant();
                if (!(up.Contains("VID_03F0") || up.Contains("VID_0951"))) continue;

                using (var h = NativeWin32.CreateFile(path,
                    NativeWin32.GENERIC_READ | NativeWin32.GENERIC_WRITE,
                    NativeWin32.FILE_SHARE_READ | NativeWin32.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeWin32.OPEN_EXISTING, NativeWin32.FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    var attr = new NativeWin32.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(NativeWin32.HIDD_ATTRIBUTES)) };
                    if (!NativeWin32.HidD_GetAttributes(h, ref attr)) continue;
                    if (seenPid.Contains(attr.ProductID)) continue;

                    IntPtr ppd;
                    NativeWin32.HIDP_CAPS caps;
                    if (!NativeWin32.HidD_GetPreparsedData(h, out ppd)) continue;
                    NativeWin32.HidP_GetCaps(ppd, out caps);
                    NativeWin32.HidD_FreePreparsedData(ppd);

                    if (caps.UsagePage != 0xFF13 || caps.OutputReportByteLength < 2 || caps.InputReportByteLength < 5)
                        continue;

                    seenPid.Add(attr.ProductID);
                    string id = string.Format("hyperx:{0:X4}:{1:X4}", attr.VendorID, attr.ProductID);
                    string prod = ReadProductString(h);
                    if (string.IsNullOrEmpty(prod)) prod = "HyperX Wireless Headset";
                    string displayName = prod.Replace(" Wireless", "").Trim();
                    string cap; double hrs;
                    GuessSpecs(prod, PeripheralKind.Headset, false, out cap, out hrs);

                    var st = GetOrCreate(tracked, id, PeripheralKind.Headset, displayName, MakeShortName(prod, PeripheralKind.Headset), true);

                    byte[] pktConn = new byte[caps.OutputReportByteLength];
                    pktConn[0] = 0x66; pktConn[1] = 0x82;
                    byte[] rConn = WriteReadOverlapped(h, pktConn, caps.InputReportByteLength, 450);
                    if (rConn == null || rConn[0] != 0x66 || rConn[1] != 0x82 || rConn[2] == 0)
                    {
                        st.ApplyReading(false, -1, false, false, "2.4GHz", 0, hrs, cap);
                        present.Add(id);
                        continue;
                    }

                    byte[] pktBatt = new byte[caps.OutputReportByteLength];
                    pktBatt[0] = 0x66; pktBatt[1] = 0x89;
                    byte[] rBatt = WriteReadOverlapped(h, pktBatt, caps.InputReportByteLength, 450);
                    if (rBatt == null || rBatt[0] != 0x66 || rBatt[1] != 0x89 || rBatt[4] > 100)
                    {
                        st.ApplyReading(false, -1, false, false, "2.4GHz", 0, hrs, cap);
                        present.Add(id);
                        continue;
                    }

                    int mv = (rBatt[2] << 8) | rBatt[3];
                    int pct = rBatt[4];
                    bool charging = false, full = false;
                    byte[] pktChg = new byte[caps.OutputReportByteLength];
                    pktChg[0] = 0x66; pktChg[1] = 0x8A;
                    byte[] rChg = WriteReadOverlapped(h, pktChg, caps.InputReportByteLength, 450);
                    if (rChg != null && rChg[0] == 0x66 && rChg[1] == 0x8A)
                    {
                        charging = rChg[2] == 1;
                        full = rChg[2] == 2;
                    }

                    st.ApplyReading(true, pct, charging, full, "2.4GHz", mv, hrs, cap);
                    present.Add(id);
                }
            }
        }

        // -----------------------------------------------------------------
        // Sony PlayStation Controllers (VID 0x054C: DualSense & DualShock 4)
        // -----------------------------------------------------------------
        private static void ScanPlayStationControllers(Dictionary<string, PeripheralState> tracked, HashSet<string> present,
            List<string> hidPaths, List<BtDevice> btDevices, HashSet<string> claimedBtKeys)
        {
            var seenPid = new HashSet<ushort>();
            foreach (var path in hidPaths)
            {
                string up = path.ToUpperInvariant();
                if (!up.Contains("VID_054C") && !up.Contains("VID&02054C")) continue;

                using (var h = NativeWin32.CreateFile(path,
                    NativeWin32.GENERIC_READ,
                    NativeWin32.FILE_SHARE_READ | NativeWin32.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeWin32.OPEN_EXISTING, NativeWin32.FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    var attr = new NativeWin32.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(NativeWin32.HIDD_ATTRIBUTES)) };
                    if (!NativeWin32.HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x054C) continue;

                    bool isDs5 = (attr.ProductID == 0x0CE6 || attr.ProductID == 0x0DF2);
                    bool isDs4 = (attr.ProductID == 0x05C4 || attr.ProductID == 0x09CC || attr.ProductID == 0x0BA0);
                    if (!isDs5 && !isDs4) continue;
                    if (seenPid.Contains(attr.ProductID)) continue;

                    IntPtr ppd;
                    NativeWin32.HIDP_CAPS caps;
                    if (!NativeWin32.HidD_GetPreparsedData(h, out ppd)) continue;
                    NativeWin32.HidP_GetCaps(ppd, out caps);
                    NativeWin32.HidD_FreePreparsedData(ppd);
                    if (caps.InputReportByteLength < 31) continue;

                    byte[] r = ReadOnlyOverlapped(h, caps.InputReportByteLength, 350);
                    if (r == null) continue;

                    int pct = -1;
                    bool charging = false, full = false;
                    bool isBt = false;

                    if (isDs5)
                    {
                        byte battByte = 0;
                        bool valid = false;
                        if (r[0] == 0x01 && r.Length >= 54) { battByte = r[53]; valid = true; }
                        else if (r[0] == 0x31 && r.Length >= 55) { battByte = r[54]; valid = true; isBt = true; }

                        if (valid)
                        {
                            int raw = battByte & 0x0F;
                            int stCode = (battByte >> 4) & 0x0F;
                            if (stCode == 2) { full = true; pct = 100; }
                            else
                            {
                                charging = (stCode == 1);
                                pct = raw >= 10 ? 100 : Math.Min(100, raw * 10 + 5);
                            }
                        }
                    }
                    else
                    {
                        byte battByte = 0;
                        bool valid = false;
                        if (r[0] == 0x01 && r.Length >= 31) { battByte = r[30]; valid = true; }
                        else if (r[0] == 0x11 && r.Length >= 33) { battByte = r[32]; valid = true; isBt = true; }

                        if (valid)
                        {
                            bool cable = (battByte & 0x10) != 0;
                            int raw = battByte & 0x0F;
                            if (cable)
                            {
                                if (raw >= 11) { full = true; pct = 100; }
                                else { charging = true; pct = Math.Min(100, raw * 10); }
                            }
                            else
                            {
                                pct = raw >= 10 ? 100 : Math.Min(100, raw * 10 + 5);
                            }
                        }
                    }

                    if (pct < 0) continue;
                    seenPid.Add(attr.ProductID);

                    // Deduplicate against Windows BT entry if connected via Bluetooth
                    foreach (var bt in btDevices)
                    {
                        string bn = bt.Name.ToLowerInvariant();
                        if (bn.Contains("dualsense") || bn.Contains("dualshock") || bn.Contains("wireless controller"))
                            claimedBtKeys.Add(bt.Key);
                    }

                    string name = attr.ProductID == 0x0DF2 ? "DualSense Edge"
                                : isDs5 ? "Sony DualSense"
                                : "Sony DualShock 4";
                    string cap; double hrs;
                    GuessSpecs(name, PeripheralKind.Controller, isBt, out cap, out hrs);
                    string id = string.Format("sony:{0:X4}:{1:X4}", attr.VendorID, attr.ProductID);

                    var st = GetOrCreate(tracked, id, PeripheralKind.Controller, name, "Controller (" + name.Replace("Sony ", "") + ")", false);
                    st.ApplyReading(true, pct, charging, full, isBt ? "Bluetooth" : "USB", 0, hrs, cap);
                    present.Add(id);
                }
            }
        }

        // -----------------------------------------------------------------
        // SteelSeries Wireless Headsets (VID 0x1038: Arctis Nova & Classic)
        // -----------------------------------------------------------------
        private static void ScanSteelSeriesDevices(Dictionary<string, PeripheralState> tracked, HashSet<string> present,
            List<string> hidPaths)
        {
            var seenPid = new HashSet<ushort>();
            foreach (var path in hidPaths)
            {
                string up = path.ToUpperInvariant();
                if (!up.Contains("VID_1038")) continue;

                using (var h = NativeWin32.CreateFile(path,
                    NativeWin32.GENERIC_READ | NativeWin32.GENERIC_WRITE,
                    NativeWin32.FILE_SHARE_READ | NativeWin32.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeWin32.OPEN_EXISTING, NativeWin32.FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    var attr = new NativeWin32.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(NativeWin32.HIDD_ATTRIBUTES)) };
                    if (!NativeWin32.HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x1038) continue;
                    if (seenPid.Contains(attr.ProductID)) continue;

                    IntPtr ppd;
                    NativeWin32.HIDP_CAPS caps;
                    if (!NativeWin32.HidD_GetPreparsedData(h, out ppd)) continue;
                    NativeWin32.HidP_GetCaps(ppd, out caps);
                    NativeWin32.HidD_FreePreparsedData(ppd);
                    if (caps.UsagePage < 0xFF00 || caps.OutputReportByteLength < 8 || caps.InputReportByteLength < 8) continue;

                    bool gotProtocol = false, online = false, charging = false, full = false;
                    int pct = -1;

                    // Protocol A: Arctis Nova series ([0x00, 0xB0])
                    byte[] pktNova = new byte[caps.OutputReportByteLength];
                    pktNova[0] = 0x00; pktNova[1] = 0xB0;
                    byte[] rNova = WriteReadOverlapped(h, pktNova, caps.InputReportByteLength, 350);
                    if (rNova != null && (rNova[0] == 0xB0 || rNova[1] == 0xB0))
                    {
                        int off = rNova[0] == 0xB0 ? 0 : 1;
                        if (off + 3 < rNova.Length)
                        {
                            gotProtocol = true;
                            byte conn = rNova[off + 1];
                            byte raw = rNova[off + 2];
                            byte chg = rNova[off + 3];
                            if (conn != 0 || chg != 0)
                            {
                                online = true;
                                charging = (chg == 1);
                                full = (chg == 2);
                                pct = raw <= 4 ? raw * 25 : Math.Min(100, (int)raw);
                            }
                        }
                    }

                    // Protocol B: Classic Arctis 7 / 9 / 1 / Pro ([0x06, 0x18])
                    if (!gotProtocol)
                    {
                        byte[] pktOld = new byte[caps.OutputReportByteLength];
                        pktOld[0] = 0x06; pktOld[1] = 0x18;
                        byte[] rOld = WriteReadOverlapped(h, pktOld, caps.InputReportByteLength, 350);
                        if (rOld != null && rOld[0] == 0x06 && rOld[1] == 0x18)
                        {
                            gotProtocol = true;
                            if (rOld[2] > 0 && rOld[2] <= 100)
                            {
                                online = true;
                                pct = rOld[2];
                            }
                        }
                    }

                    if (!gotProtocol) continue;
                    seenPid.Add(attr.ProductID);

                    string prod = ReadProductString(h);
                    if (string.IsNullOrEmpty(prod)) prod = "SteelSeries Wireless";
                    PeripheralKind kind = ClassifyKind(prod);
                    if (kind == PeripheralKind.Generic) kind = PeripheralKind.Headset;
                    string cap; double hrs;
                    GuessSpecs(prod, kind, false, out cap, out hrs);
                    string id = string.Format("steelseries:{0:X4}:{1:X4}", attr.VendorID, attr.ProductID);

                    var st = GetOrCreate(tracked, id, kind, prod, MakeShortName(prod, kind), true);
                    st.ApplyReading(online, pct, charging, full, "2.4GHz", 0, hrs, cap);
                    present.Add(id);
                }
            }
        }

        // -----------------------------------------------------------------
        // Corsair Wireless Peripherals (VID 0x1B1C: Void/HS70 & Bragi/Slipstream)
        // -----------------------------------------------------------------
        private static void ScanCorsairDevices(Dictionary<string, PeripheralState> tracked, HashSet<string> present,
            List<string> hidPaths)
        {
            var seenPid = new HashSet<ushort>();
            foreach (var path in hidPaths)
            {
                string up = path.ToUpperInvariant();
                if (!up.Contains("VID_1B1C")) continue;

                using (var h = NativeWin32.CreateFile(path,
                    NativeWin32.GENERIC_READ | NativeWin32.GENERIC_WRITE,
                    NativeWin32.FILE_SHARE_READ | NativeWin32.FILE_SHARE_WRITE,
                    IntPtr.Zero, NativeWin32.OPEN_EXISTING, NativeWin32.FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    var attr = new NativeWin32.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(NativeWin32.HIDD_ATTRIBUTES)) };
                    if (!NativeWin32.HidD_GetAttributes(h, ref attr) || attr.VendorID != 0x1B1C) continue;
                    if (seenPid.Contains(attr.ProductID)) continue;

                    IntPtr ppd;
                    NativeWin32.HIDP_CAPS caps;
                    if (!NativeWin32.HidD_GetPreparsedData(h, out ppd)) continue;
                    NativeWin32.HidP_GetCaps(ppd, out caps);
                    NativeWin32.HidD_FreePreparsedData(ppd);
                    if (caps.UsagePage < 0xFF00 || caps.OutputReportByteLength < 4 || caps.InputReportByteLength < 5) continue;

                    bool gotProtocol = false, online = false, charging = false, full = false;
                    int pct = -1;

                    // Protocol A: Corsair Void / Void Pro / Void Elite / HS70 ([0xC9, 0x64])
                    byte[] pktVoid = new byte[caps.OutputReportByteLength];
                    pktVoid[0] = 0xC9; pktVoid[1] = 0x64;
                    byte[] rVoid = WriteReadOverlapped(h, pktVoid, caps.InputReportByteLength, 350);
                    if (rVoid != null && (rVoid[0] == 0x64 || (rVoid.Length > 5 && rVoid[1] == 0x64)))
                    {
                        int off = rVoid[0] == 0x64 ? 0 : 1;
                        if (off + 4 < rVoid.Length)
                        {
                            gotProtocol = true;
                            byte status = rVoid[off + 4];
                            int level = rVoid[off + 2] & 0x7F; // Bit 7 is mic-up mute flag
                            if (status != 0 && level <= 100)
                            {
                                online = true;
                                pct = level;
                                charging = (status == 4 || status == 5);
                                full = (charging && level >= 100);
                            }
                        }
                    }

                    // Protocol B: Corsair Bragi / Slipstream (Virtuoso, HS80, Dark Core: [0x08, 0x02, 0x0F])
                    if (!gotProtocol && caps.OutputReportByteLength >= 16 && caps.InputReportByteLength >= 8)
                    {
                        byte[] pktBragi = new byte[caps.OutputReportByteLength];
                        pktBragi[0] = 0x00; pktBragi[1] = 0x08; pktBragi[2] = 0x02; pktBragi[3] = 0x0F;
                        byte[] rBragi = WriteReadOverlapped(h, pktBragi, caps.InputReportByteLength, 350);
                        if (rBragi != null && rBragi.Length >= 6 && rBragi[1] == 0x02 && rBragi[2] == 0x00)
                        {
                            gotProtocol = true;
                            int permille = rBragi[4] | (rBragi[5] << 8);
                            if (permille > 0 && permille <= 1000)
                            {
                                online = true;
                                pct = Math.Min(100, permille / 10);
                                byte[] pktSt = new byte[caps.OutputReportByteLength];
                                pktSt[0] = 0x00; pktSt[1] = 0x08; pktSt[2] = 0x02; pktSt[3] = 0x10;
                                byte[] rSt = WriteReadOverlapped(h, pktSt, caps.InputReportByteLength, 300);
                                if (rSt != null && rSt.Length >= 5 && rSt[1] == 0x02 && rSt[2] == 0x00)
                                {
                                    charging = (rSt[4] == 2);
                                    full = (rSt[4] == 3);
                                }
                            }
                        }
                    }

                    if (!gotProtocol) continue;
                    seenPid.Add(attr.ProductID);

                    string prod = ReadProductString(h);
                    if (string.IsNullOrEmpty(prod)) prod = "Corsair Wireless";
                    PeripheralKind kind = ClassifyKind(prod);
                    if (kind == PeripheralKind.Generic) kind = PeripheralKind.Headset;
                    string cap; double hrs;
                    GuessSpecs(prod, kind, false, out cap, out hrs);
                    string id = string.Format("corsair:{0:X4}:{1:X4}", attr.VendorID, attr.ProductID);

                    var st = GetOrCreate(tracked, id, kind, prod, MakeShortName(prod, kind), true);
                    st.ApplyReading(online, pct, charging, full, "2.4GHz", 0, hrs, cap);
                    present.Add(id);
                }
            }
        }

        // -----------------------------------------------------------------
        // XInput Wireless Adapter Fallback (Xbox 2.4GHz Dongle Controllers)
        // -----------------------------------------------------------------
        private static void ScanXInputControllers(Dictionary<string, PeripheralState> tracked, HashSet<string> present)
        {
            for (uint slot = 0; slot < 4; slot++)
            {
                try
                {
                    NativeWin32.XINPUT_BATTERY_INFORMATION bi;
                    if (NativeWin32.XInputGetBatteryInformation(slot, NativeWin32.BATTERY_DEVTYPE_GAMEPAD, out bi) != 0)
                        continue;
                    if (bi.BatteryType == NativeWin32.BATTERY_TYPE_DISCONNECTED ||
                        bi.BatteryType == NativeWin32.BATTERY_TYPE_WIRED)
                        continue;

                    int pct;
                    switch (bi.BatteryLevel)
                    {
                        case 0: pct = 5; break;   // EMPTY
                        case 1: pct = 25; break;  // LOW
                        case 2: pct = 65; break;  // MEDIUM
                        default: pct = 100; break; // FULL
                    }

                    string id = "xinput:" + slot;
                    string name = slot == 0 ? "Xbox Wireless Controller" : "Xbox Controller #" + (slot + 1);
                    string cap = bi.BatteryType == NativeWin32.BATTERY_TYPE_NIMH
                        ? "NiMH Pack (~30h)"
                        : "2x AA (~2800 mAh / 40h)";
                    double hrs = bi.BatteryType == NativeWin32.BATTERY_TYPE_NIMH ? 30.0 : 40.0;

                    var st = GetOrCreate(tracked, id, PeripheralKind.Controller, name, "Controller (Xbox)", false);
                    st.ApplyReading(true, pct, false, false, "XInput", 0, hrs, cap);
                    present.Add(id);
                }
                catch { break; }
            }
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------
        private static string ReadProductString(SafeFileHandle h)
        {
            byte[] buf = new byte[256];
            if (NativeWin32.HidD_GetProductString(h, buf, (uint)buf.Length))
            {
                string s = Encoding.Unicode.GetString(buf);
                int z = s.IndexOf('\0');
                if (z >= 0) s = s.Substring(0, z);
                return s.Trim();
            }
            return "";
        }

        private static List<string> EnumInterfaces(Guid guid)
        {
            var list = new List<string>(32);
            IntPtr set = NativeWin32.SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero,
                NativeWin32.DIGCF_PRESENT | NativeWin32.DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) return list;
            try
            {
                var ifData = new NativeWin32.SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf(typeof(NativeWin32.SP_DEVICE_INTERFACE_DATA))
                };
                for (uint i = 0; NativeWin32.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref ifData); i++)
                {
                    uint req;
                    var devInfo = new NativeWin32.SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(NativeWin32.SP_DEVINFO_DATA)) };
                    NativeWin32.SetupDiGetDeviceInterfaceDetail(set, ref ifData, IntPtr.Zero, 0, out req, ref devInfo);
                    if (req == 0) continue;
                    IntPtr buf = Marshal.AllocHGlobal((int)req);
                    try
                    {
                        Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                        if (NativeWin32.SetupDiGetDeviceInterfaceDetail(set, ref ifData, buf, req, out req, ref devInfo))
                        {
                            string path = Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                            if (!string.IsNullOrEmpty(path)) list.Add(path);
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            finally { NativeWin32.SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

        private static byte[] ReadOnlyOverlapped(SafeFileHandle h, int inLen, int timeoutMs)
        {
            IntPtr rEvt = NativeWin32.CreateEvent(IntPtr.Zero, true, false, null);
            try
            {
                byte[] inBuf = new byte[inLen];
                var rOv = new NativeOverlapped { EventHandle = rEvt };
                uint read;
                if (!NativeWin32.ReadFile(h, inBuf, (uint)inBuf.Length, out read, ref rOv))
                {
                    if (Marshal.GetLastWin32Error() == 997 && NativeWin32.WaitForSingleObject(rEvt, (uint)timeoutMs) == 0)
                    {
                        NativeWin32.GetOverlappedResult(h, ref rOv, out read, false);
                        return inBuf;
                    }
                    NativeWin32.CancelIo(h);
                    return null;
                }
                return inBuf;
            }
            finally { NativeWin32.CloseHandle(rEvt); }
        }

        private static byte[] WriteReadOverlapped(SafeFileHandle h, byte[] outBuf, int inLen, int timeoutMs)
        {
            IntPtr wEvt = NativeWin32.CreateEvent(IntPtr.Zero, true, false, null);
            IntPtr rEvt = NativeWin32.CreateEvent(IntPtr.Zero, true, false, null);
            try
            {
                var wOv = new NativeOverlapped { EventHandle = wEvt };
                uint written;
                if (!NativeWin32.WriteFile(h, outBuf, (uint)outBuf.Length, out written, ref wOv))
                {
                    if (Marshal.GetLastWin32Error() == 997 && NativeWin32.WaitForSingleObject(wEvt, 400) == 0)
                        NativeWin32.GetOverlappedResult(h, ref wOv, out written, false);
                    else { NativeWin32.CancelIo(h); return null; }
                }

                byte[] inBuf = new byte[inLen];
                var rOv = new NativeOverlapped { EventHandle = rEvt };
                uint read;
                if (!NativeWin32.ReadFile(h, inBuf, (uint)inBuf.Length, out read, ref rOv))
                {
                    if (Marshal.GetLastWin32Error() == 997 && NativeWin32.WaitForSingleObject(rEvt, (uint)timeoutMs) == 0)
                    {
                        NativeWin32.GetOverlappedResult(h, ref rOv, out read, false);
                        return inBuf;
                    }
                    NativeWin32.CancelIo(h);
                    return null;
                }
                return inBuf;
            }
            finally
            {
                NativeWin32.CloseHandle(wEvt);
                NativeWin32.CloseHandle(rEvt);
            }
        }
    }
}
