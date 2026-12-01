using System;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using static TBMini.L10n;

namespace TBMini
{
    // ---------------------------------------------------------------------------------------------
    // Performance mode = Lenovo ITS via the "Lenovo Dispatcher" service (LenovoProcessManagement).
    // Same call Lenovo's own PowerBattery.dll (IdeaNotebookAddin, used by 联想百应) makes:
    //   ControlService(LenovoProcessManagement, 0xA3 智能 / 0xA4 省电 / 0xA5 性能 / 0xAC 极客)
    // State: HKLM\...\LenovoProcessManagement\Performance\PowerSlider  ITS_CurrentSettingV (0/1/3/4)
    // The service DACL grants Interactive Users user-defined control, so no admin is needed.
    // ---------------------------------------------------------------------------------------------
    public enum PowerMode { Unknown = -1, Auto = 0, Saver = 1, Performance = 3, Geek = 4 }

    public enum ChargerKind { None, Weak, Slow, Full }

    /// USB-C PD charger class, as far as the dGPU is concerned. Lenovo's EC caps the dGPU on USB-C power by the charger's
    /// wattage (an NVIDIA D-level notify): about 15 W on 65 W or less, about 30 W on 100 W.
    public enum PdClass { Unknown, Upto65, Upto100 }

    /// LENOVO_OTHER_METHOD (root\WMI, admin). Only GetFeatureValue is used: on this BIOS its ASL just reads stored values
    /// (no EC writes). SetFeatureValue writes EC/MMIO and is deliberately not wrapped.
    public static class OtherMethod
    {
        public const uint CpuPl2 = 0x01010000, CpuPl1 = 0x01020000;   // the CPU power limits the EC programmed, in W

        public static uint? Get(uint id)
        {
            try
            {
                using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM LENOVO_OTHER_METHOD");
                foreach (ManagementObject o in s.Get())
                    using (o)
                    {
                        var p = o.GetMethodParameters("GetFeatureValue");
                        p["IDs"] = id;
                        using var r = o.InvokeMethod("GetFeatureValue", p, null);
                        uint v = r?["value"] == null ? 0u : Convert.ToUInt32(r["value"]);
                        return v == 0 || v > 500 ? (uint?)null : v;    // 0 = unsupported / not ready; anything huge is junk
                    }
            }
            catch { }
            return null;
        }
    }

    /// What powers the laptop:
    ///   None - battery.
    ///   Weak - a charger that cannot keep up: the battery discharges (3 W or more) while plugged in, e.g. a 45 W
    ///          charger under load. (Windows' PowerSupplyStatus.Inadequate / "slow charger" is not used: Windows sets it
    ///          for any charger below the laptop's rating, measured even while the battery charges at 30 W on 45 W.)
    ///          Latched until AC drops (every charger unplugged), the laptop
    ///          resumes, the barrel adapter is seen, or auto adjust is switched on again: Inadequate depends on load,
    ///          and switching to Saver would otherwise flip it straight back.
    ///   Slow - any USB-C PD charger (Lenovo's adapter type, see AdapterType). Windows calls these Adequate even though
    ///          it shows its "slow charger" toast for them.
    ///   Full - the full-power barrel adapter.
    public static class Charger
    {
        static readonly Type Pm = Type.GetType("Windows.System.Power.PowerManager, Windows.System.Power, ContentType=WindowsRuntime", false);
        static volatile bool _weak;          // the battery was seen draining since the charger was plugged in

        public static ChargerKind Current
        {
            get
            {
                if (SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) { _weak = false; return ChargerKind.None; }
                int adapter = AdapterType();
                if (adapter < 0 && _seenValid) return ChargerKind.Slow;        // Lenovo signal briefly unreadable: no Geek until known
                if (adapter == 0) { _weak = false; return ChargerKind.Full; }   // the barrel is never "weak", whatever the load
                if (adapter == 1) return ChargerKind.Weak;      // Lenovo: "not supported", too weak to run the laptop
                if (Draining()) _weak = true;
                if (_weak) return ChargerKind.Weak;
                return adapter > 0 ? ChargerKind.Slow : ChargerKind.Full;   // -1: no Lenovo signal, nothing says it is slow
            }
        }

        public static bool Limited(ChargerKind k) => k == ChargerKind.Weak || k == ChargerKind.Slow;

        const double DrainW = 3;            // below this a discharge reading is noise, not a charger falling behind
        const int SettleMs = 6000;          // right after a plug-in the battery can still report discharging
        static readonly object DrainGate = new object();
        static bool _drainCached, _drain;
        static int _drainTick, _plugTick = Environment.TickCount - SettleMs;

        /// Plugged in and the battery giving at least DrainW (cached for a second; ignored for SettleMs after a plug-in).
        static bool Draining()
        {
            if (unchecked(Environment.TickCount - _plugTick) < SettleMs) return false;
            lock (DrainGate)
            {
                int now = Environment.TickCount;
                if (_drainCached && unchecked(now - _drainTick) < 1000) return _drain;
                double w = Sensors.BatteryDrainW();
                _drain = !double.IsNaN(w) && w >= DrainW;
                _drainTick = now; _drainCached = true;
                return _drain;
            }
        }

        // GBMD (EnergyDrv IOCTL_BATTERY, input 0xFF) reports the EC's adapter type ADPI (EC 0xA3 bits 4-5):
        // 1 -> bit 0x8000, 2 -> bit 0x10000, 0 -> neither. Lenovo Vantage (PowerBattery.dll CAdapter::GetAdapterStatus,
        // switch on v & 0x18000) reads 0 as Full, 0x10000 as Limited, 0x8000 as None/NotSupported, both as unknown.
        // Measured on the ThinkBook 16p G6: 0 on the 300 W barrel adapter, 0x10000 on every USB-C PD charger
        // (45, 65 and 100 W alike). Bit 0x800000 is always set once the EC was read, so a reply without it
        // (EC not ready / mutex timeout) is not trusted.
        const uint GbmdAdapter1 = 0x8000, GbmdAdapter2 = 0x10000, GbmdEcRead = 0x800000;
        static readonly object AdapterGate = new object();
        static int _adapter = -1, _adapterTick, _lastGood = -1;
        static volatile bool _seenValid;      // EnergyDrv has answered on this machine (so -1 means "not known yet", not "no Lenovo")
        static bool _adapterCached;

        /// Lenovo adapter type: 0 = full-power adapter (or none), 2 = limited (any USB-C PD charger here),
        /// 1 = not supported (too weak), 3 = both bits (undefined, treated as limited), -1 = unknown.
        /// A failed read keeps the last good value. Cached for a second: the panel asks several times per refresh
        /// and each EC call takes ~20 ms.
        public static int AdapterType()
        {
            lock (AdapterGate)
            {
                int now = Environment.TickCount;
                if (_adapterCached && unchecked(now - _adapterTick) < 1000) return _adapter;
                int v = _lastGood;
                try
                {
                    uint r = EnergyDrv.Call(EnergyDrv.IOCTL_BATTERY, 0xFF);
                    if ((r & GbmdEcRead) != 0) { v = _lastGood = ((r & GbmdAdapter1) != 0 ? 1 : 0) | ((r & GbmdAdapter2) != 0 ? 2 : 0); _seenValid = true; }
                }
                catch { }
                _adapter = v; _adapterTick = now; _adapterCached = true;
                return v;
            }
        }

        /// Drops the cached adapter type so the next read goes to the EC (call when a charger event arrives).
        public static void Invalidate() { lock (AdapterGate) _adapterCached = false; lock (DrainGate) _drainCached = false; }

        /// AC was plugged or unplugged: a new charger starts un-latched.
        public static void PlugChanged()
        {
            Interlocked.Increment(ref _gen); _weak = false; _pd = 0; _plugTick = Environment.TickCount;
            lock (DrainGate) _drainCached = false;
            lock (AdapterGate) { _lastGood = -1; _adapterCached = false; }   // never fall back to the previous charger's type
        }

        static volatile int _pd;   // PdClass latched for the current plug-in (0 = not classified yet)
        static int _gen;           // bumped by PlugChanged: a classification that straddles a plug change is dropped

        /// Which USB-C class the charger is in. The PD contract itself is not readable, but the EC programs the CPU power
        /// limits per charger, measured on this ThinkBook (PL1/PL2 in W):
        ///   65 W PD: 30/45 in every mode;  100 W PD: 45/60 in Smart/Performance, 30/45 in Saver;  barrel: 125+/180+.
        /// So a stable PL2 of 55..90 means 100 W, in any mode it was read in. PL2 <= 50 means 65 W or less only outside
        /// Saver: in Saver a 100 W charger reads like that too. Then the dGPU's own cap decides if it is awake (the EC's
        /// D-level: about 15 W on 65 W or less, about 30 W on 100 W). Failing that, a charger Windows flags as not keeping
        /// up (Weak) counts as small: a 100 W one only falls behind with the dGPU busy, and then the dGPU is awake. Lenovo's
        /// "not supported" adapter type counts as small too. Without admin (no CPU limits) only the dGPU cap and Weak are
        /// used. Latched until the charger changes. Blocking (1-3 s): call off the UI thread.
        public static PdClass ClassifyPd()
        {
            if (_pd != 0) return (PdClass)_pd;
            int gen = Volatile.Read(ref _gen);
            if (SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) return PdClass.Unknown;
            int a = AdapterType();
            if (a <= 0) return PdClass.Unknown;                              // barrel adapter, unknown, or no Lenovo signal
            if (a == 1) return Latch(PdClass.Upto65, gen);
            if (Program.IsAdmin)
            {
                // two equal readings a second apart: the limits land ~1 s after a plug-in or a mode change (auto adjust may
                // be switching right now), so retry a couple of times before giving up
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    bool saverBefore = Its.Read() == PowerMode.Saver;
                    uint? first = OtherMethod.Get(OtherMethod.CpuPl2);
                    Thread.Sleep(1000);
                    uint? second = OtherMethod.Get(OtherMethod.CpuPl2);
                    if (first == null || second == null) break;
                    if (first != second) continue;
                    if (first >= 55 && first <= 90) return Latch(PdClass.Upto100, gen);   // only a 100 W charger gives this
                    if (first <= 50 && !saverBefore && Its.Read() != PowerMode.Saver) return Latch(PdClass.Upto65, gen);
                    if (first <= 50) break;                                   // Saver: 65 W and 100 W look the same
                    // anything else (e.g. barrel-level limits still in place right after a swap): read again
                }
            }
            int? cap = Sensors.DgpuPowerLimitW();
            if (cap is int w && w > 5)
            {
                if (w <= 20) return Latch(PdClass.Upto65, gen);
                if (w <= 40) return Latch(PdClass.Upto100, gen);
            }
            if (Current == ChargerKind.Weak) return Latch(PdClass.Upto65, gen);
            return PdClass.Unknown;
        }

        static PdClass Latch(PdClass c, int gen)
        {
            if (Volatile.Read(ref _gen) != gen || SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online) return PdClass.Unknown;
            _pd = (int)c;
            return c;
        }

        static void Hook(string evName, Action changed)
        {
            try
            {
                var ev = Pm?.GetEvent(evName);
                if (ev == null) return;
                var add = (Func<EventHandler<object>, System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>)Delegate.CreateDelegate(
                    typeof(Func<EventHandler<object>, System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>), ev.GetAddMethod());
                var remove = (Action<System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>)Delegate.CreateDelegate(
                    typeof(Action<System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>), ev.GetRemoveMethod());
                System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeMarshal.AddEventHandler(add, remove, new EventHandler<object>((o, e) => { Invalidate(); changed(); }));
            }
            catch { }
        }

        /// changed runs (on a thread-pool thread) when Windows reports a different power supply status. Event-driven:
        /// nothing polls in the background. (Lenovo's LENOVO_AC_PD_EVENT exists in WMI but has no provider here.)
        public static bool Subscribe(Action changed)
        {
            try
            {
                // the charger falling behind shows as the battery status changing (charging/idle -> discharging)
                Hook("BatteryStatusChanged", changed);
                var ev = Pm?.GetEvent("PowerSupplyStatusChanged");
                if (ev == null) return false;
                // WinRT events cannot be added through EventInfo.AddEventHandler; go through the runtime's WinRT helper
                var add = (Func<EventHandler<object>, System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>)Delegate.CreateDelegate(
                    typeof(Func<EventHandler<object>, System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>), ev.GetAddMethod());
                var remove = (Action<System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>)Delegate.CreateDelegate(
                    typeof(Action<System.Runtime.InteropServices.WindowsRuntime.EventRegistrationToken>), ev.GetRemoveMethod());
                System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeMarshal.AddEventHandler(add, remove, new EventHandler<object>((s, e) => { Invalidate(); changed(); }));
                return true;
            }
            catch { return false; }
        }
    }

    /// Windows' "Power mode" (Settings > Power) is stored separately for plugged in and on battery. Lenovo's dispatcher
    /// (Policy_FNSyncPowerMode = 1) syncs both ways: a Lenovo mode change writes the power mode of the source in use
    /// (Smart = Balanced, Saver = Best power efficiency, Performance = Best performance), and when the source changes
    /// Windows switches to the other source's stored power mode and the dispatcher follows it, so a plug or unplug
    /// changes the Lenovo mode by itself. Keeping both stored power modes equal leaves it nothing to follow.
    public static class WinPowerMode
    {
        [DllImport("powrprof.dll")] static extern uint PowerGetUserConfiguredACPowerMode(out Guid g);
        [DllImport("powrprof.dll")] static extern uint PowerGetUserConfiguredDCPowerMode(out Guid g);
        [DllImport("powrprof.dll")] static extern uint PowerSetUserConfiguredACPowerMode(ref Guid g);
        [DllImport("powrprof.dll")] static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid g);

        /// Copies the power mode stored for the source in use now to the other source (the stored value, not the effective
        /// one, so Energy Saver on battery is not copied into "plugged in"). True if it changed something. Windows 11 24H2+;
        /// does nothing on older builds.
        public static bool Unify()
        {
            try
            {
                bool onAc = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;
                if (PowerGetUserConfiguredACPowerMode(out Guid ac) != 0 || PowerGetUserConfiguredDCPowerMode(out Guid dc) != 0) return false;
                if (ac == dc) return false;
                Guid g = onAc ? ac : dc;
                return (onAc ? PowerSetUserConfiguredDCPowerMode(ref g) : PowerSetUserConfiguredACPowerMode(ref g)) == 0;
            }
            catch { return false; }   // EntryPointNotFoundException before 24H2
        }

        public static string Describe()
        {
            try
            {
                if (PowerGetUserConfiguredACPowerMode(out Guid ac) != 0 || PowerGetUserConfiguredDCPowerMode(out Guid dc) != 0) return "n/a";
                return "ac=" + Name(ac) + " dc=" + Name(dc);
            }
            catch { return "n/a"; }
        }

        static string Name(Guid g) =>
            g == Guid.Empty ? "balanced"
            : g == new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a") ? "best-efficiency"
            : g == new Guid("ded574b5-45a0-4f42-8737-46345c09c238") ? "best-performance"
            : g.ToString();
    }

    public static class Its
    {
        public const string ServiceName = "LenovoProcessManagement";
        const string SliderKey = @"SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";
        public static string SliderKeyPath => SliderKey;

        static int ReadInt(RegistryKey k, string name, int def = -1) => k?.GetValue(name) is int i ? i : def;

        static RegistryKey Open() =>
            RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(SliderKey);

        public static bool Supported
        {
            get { using var k = Open(); return k != null && ReadInt(k, "Version", 0) >= 0x2000; }
        }

        public static PowerMode Read()
        {
            using var k = Open();
            if (k == null) return PowerMode.Unknown;
            bool v2 = (ReadInt(k, "ITS_FN_Capability", 0) & 0x10) != 0;   // 0x10: Geek-aware -> ITS_CurrentSettingV
            int v = ReadInt(k, v2 ? "ITS_CurrentSettingV" : "ITS_CurrentSetting");
            if (v < 0) v = ReadInt(k, v2 ? "ITS_CurrentSetting" : "ITS_CurrentSettingV");
            return v switch
            {
                0 => PowerMode.Auto,
                1 => PowerMode.Saver,
                3 => PowerMode.Performance,
                4 => PowerMode.Geek,
                _ => PowerMode.Unknown,
            };
        }

        public static bool GeekSupported
        {
            get { using var k = Open(); return (ReadInt(k, "ITS_FN_Capability", 0) & 0x10) != 0; }
        }

        /// Dispatcher greys Geek out (bit 0x400 of ITS_SE_VantageSetting) when not on AC.
        public static bool GeekGreyed
        {
            get { using var k = Open(); int v = ReadInt(k, "ITS_SE_VantageSetting", 0); return ((v >> 10) & 1) == 1; }
        }

        public static bool OnAC => SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online;

        /// Geek needs the full-power adapter: not on battery, and not on a USB-C PD charger or one that cannot keep up.
        public static bool GeekAvailable => GeekSupported && OnAC && !GeekGreyed && !Charger.Limited(Charger.Current);

        public static string GeekUnavailableText() =>
            !GeekSupported ? T("这台机器不支持极客模式", "Geek mode is not supported on this machine")
            : Charger.Current == ChargerKind.Weak ? T("极客模式需要原装大功率适配器（当前充电器功率不足，接着电时电池曾在放电）", "Geek mode needs the full-power adapter (this charger couldn't keep up: the battery drained while plugged in)")
            : Charger.Current == ChargerKind.Slow ? T("极客模式需要原装大功率适配器（当前是 USB-C 慢速充电器）", "Geek mode needs the full-power adapter (a USB-C slow charger is connected)")
            : !OnAC ? T("极客模式只能在接电源时使用", "Geek mode is only available on AC power")
            : T("联想服务暂时禁用了极客模式", "Lenovo's service has Geek mode greyed out right now");

        public static string Name(PowerMode m) => m switch
        {
            PowerMode.Auto => T("智能", "Smart"),
            PowerMode.Saver => T("省电", "Saver"),
            PowerMode.Performance => T("性能", "Performance"),
            PowerMode.Geek => T("极客", "Geek"),
            _ => T("未知", "Unknown"),
        };

        public static void Set(PowerMode m)
        {
            int code = m switch
            {
                PowerMode.Auto => 0xA3,
                PowerMode.Saver => 0xA4,
                PowerMode.Performance => 0xA5,
                PowerMode.Geek => 0xAC,
                _ => throw new ArgumentOutOfRangeException(nameof(m)),
            };
            if (m == PowerMode.Geek && !GeekAvailable) throw new InvalidOperationException(GeekUnavailableText());

            using (var sc = new ServiceController(ServiceName))
            {
                if (sc.Status != ServiceControllerStatus.Running)
                    throw new InvalidOperationException(T("联想服务 LenovoProcessManagement 没有运行", "The Lenovo service LenovoProcessManagement is not running"));
                sc.ExecuteCommand(code);
            }
            for (int i = 0; i < 15; i++)
            {
                Thread.Sleep(200);
                if (Read() == m) return;
            }
            throw new System.TimeoutException(T($"命令已发送，但模式没有变成「{Name(m)}」（现在是「{Name(Read())}」）", $"Command sent, but the mode did not change to {Name(m)} (it is {Name(Read())})"));
        }
    }

    // ---------------------------------------------------------------------------------------------
    // GPU mode = BIOS setting GraphicsDevice (Lenovo_SetBiosSetting/Lenovo_SaveBiosSettings, reboot)
    //          + inside "Switchable Graphics": LENOVO_GAMEZONE_DATA.SetIGPUModeStatus (live, no reboot).
    // Same sequence as Lenovo's LenovoProductivitySystemAddin (WmiAgent.SetAdvancedGPUMode / SetGPUMode).
    // The RUNNING mux state comes from hardware (which GPU the internal panel hangs off), the STAGED one
    // from BIOS; they differ only while a change waits for a reboot. root\WMI needs admin.
    // ---------------------------------------------------------------------------------------------
    public enum GpuMode { Unknown, Hybrid, IgpuOnly, Auto, Discrete, Uma }

    public sealed class GpuSnapshot
    {
        public string Staged;        // BIOS GraphicsDevice right now (applies at next boot)
        public bool? PanelOnDgpu;    // hardware truth; null = internal panel not active (lid closed …)
        public string Running;       // BiosDiscrete / BiosSwitchable / BiosUma that the current boot runs
        public int Igpu = -1;        // 0/1/2 when running Switchable
        public GpuMode Mode = GpuMode.Unknown;
        public string Error;

        public bool RunningKnown => PanelOnDgpu != null;
        public bool PendingReboot => RunningKnown && Staged != null && Running != null && Gpu.Family(Staged) != Running;
    }

    public static class Gpu
    {
        const string NS = @"root\WMI";
        public const string BiosDiscrete = "Discrete Graphics";
        public const string BiosSwitchable = "Switchable Graphics";
        public const string BiosUma = "UMA Graphics";

        static ManagementObject First(string cls)
        {
            using var s = new ManagementObjectSearcher(NS, "SELECT * FROM " + cls);
            foreach (ManagementObject o in s.Get()) return o;
            return null;
        }

        static ManagementBaseObject Call(string cls, string method, Action<ManagementBaseObject> fill = null)
        {
            using var o = First(cls) ?? throw new NotSupportedException(cls + T(" 不存在", " not found"));
            ManagementBaseObject inp = null;
            if (fill != null) { inp = o.GetMethodParameters(method); fill(inp); }
            return o.InvokeMethod(method, inp, null);
        }

        internal static bool Eq(string a, string b) => string.Equals(a?.Trim(), b, StringComparison.OrdinalIgnoreCase);

        /// Normalises a BIOS value to BiosDiscrete / BiosUma / BiosSwitchable (null stays null).
        public static string Family(string bios) =>
            bios == null ? null
            : Eq(bios, BiosDiscrete) ? BiosDiscrete
            : Eq(bios, BiosUma) || Eq(bios, "Integrated Graphics") ? BiosUma
            : BiosSwitchable;

        /// e.g. "Discrete Graphics" / "Switchable Graphics" / "UMA Graphics", null if not found
        public static string BiosGraphics() => Bios.Get("GraphicsDevice");

        public static string[] BiosGraphicsSelections() => Bios.Selections("GraphicsDevice");

        public static bool IgpuSupported()
        {
            try { return Convert.ToInt32(Call("LENOVO_GAMEZONE_DATA", "IsSupportIGPUMode")["Data"]) > 0; }
            catch { return false; }
        }

        /// 0 = hybrid, 1 = iGPU only, 2 = auto
        public static int IgpuStatus() => Convert.ToInt32(Call("LENOVO_GAMEZONE_DATA", "GetIGPUModeStatus")["Data"]);

        public static string Name(GpuMode g) => g switch
        {
            GpuMode.Hybrid => T("混合", "Hybrid"),
            GpuMode.IgpuOnly => T("集显", "iGPU only"),
            GpuMode.Auto => T("自动", "Auto"),
            GpuMode.Discrete => T("独显直连", "dGPU direct"),
            GpuMode.Uma => T("纯集显(BIOS)", "UMA (BIOS)"),
            _ => T("未知", "Unknown"),
        };

        public static GpuMode SubMode(int igpu) => igpu switch
        {
            0 => GpuMode.Hybrid, 1 => GpuMode.IgpuOnly, 2 => GpuMode.Auto, _ => GpuMode.Unknown,
        };

        // ---- hardware truth: which adapter drives the internal (eDP) panel ----
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint dn, string id, int flags);
        [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out uint parent, uint dn, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_IDW(uint dn, char[] buf, int len, int flags);

        /// true = panel on NVIDIA (dGPU direct running), false = on Intel, null = no active internal panel / unknown.
        /// Works without admin.
        public static bool? InternalPanelOnDgpu()
        {
            try
            {
                using var s = new ManagementObjectSearcher(NS, "SELECT InstanceName, VideoOutputTechnology FROM WmiMonitorConnectionParams");
                foreach (ManagementObject o in s.Get())
                    using (o)
                    {
                        uint vot = Convert.ToUInt32(o["VideoOutputTechnology"]);
                        if (vot != 11 /*DP embedded*/ && vot != 0x80000000 /*internal*/ && vot != 6 /*LVDS*/ && vot != 13 /*UDI embedded*/) continue;
                        string inst = (o["InstanceName"] as string) ?? "";
                        int us = inst.LastIndexOf('_');
                        if (us > 0) inst = inst.Substring(0, us);
                        if (CM_Locate_DevNodeW(out uint dn, inst, 0) != 0 || CM_Get_Parent(out uint par, dn, 0) != 0) return null;
                        var buf = new char[400];
                        if (CM_Get_Device_IDW(par, buf, buf.Length, 0) != 0) return null;
                        string pid = new string(buf).TrimEnd('\0');
                        if (pid.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                        if (pid.IndexOf("VEN_8086", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                    }
            }
            catch { }
            return null;
        }

        public static GpuSnapshot Snapshot()
        {
            var s = new GpuSnapshot();
            s.PanelOnDgpu = InternalPanelOnDgpu();
            s.Staged = BiosGraphics();
            if (s.PanelOnDgpu == true) s.Running = BiosDiscrete;
            else if (s.PanelOnDgpu == false)
                s.Running = Family(s.Staged) == BiosUma && !DgpuPresent() ? BiosUma : BiosSwitchable;
            else s.Running = Family(s.Staged);

            if (s.Running == BiosSwitchable) { try { s.Igpu = IgpuStatus(); } catch { } }
            s.Mode = s.Running == BiosDiscrete ? GpuMode.Discrete
                   : s.Running == BiosUma ? GpuMode.Uma
                   : s.Running == BiosSwitchable ? SubMode(s.Igpu)
                   : GpuMode.Unknown;
            return s;
        }

        /// Live switch inside Switchable Graphics. Returns true if the read-back matches.
        public static bool SetIgpu(int mode)
        {
            if (mode < 0 || mode > 2) throw new ArgumentOutOfRangeException(nameof(mode));
            Call("LENOVO_GAMEZONE_DATA", "SetIGPUModeStatus", p => p["mode"] = (uint)mode);
            for (int i = 0; i < 10; i++)
            {
                if (IgpuStatus() == mode) return true;
                Thread.Sleep(300);
            }
            return false;
        }

        public static bool SupervisorPasswordSet() => Bios.SupervisorPasswordSet();

        /// Writes BIOS GraphicsDevice and saves. Takes effect after a reboot.
        public static void SetBios(string value) => Bios.Set("GraphicsDevice", value);

        public static bool DgpuPresent()
        {
            using var s = new ManagementObjectSearcher(@"root\cimv2",
                @"SELECT ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass='Display' AND PNPDeviceID LIKE 'PCI\\VEN_10DE%'");
            foreach (ManagementObject o in s.Get())
                using (o)
                    if (Convert.ToInt32(o["ConfigManagerErrorCode"]) == 0) return true;
            return false;
        }

        /// Tells the firmware whether the OS sees the dGPU (Lenovo add-in / LLT do this on device changes).
        public static void NotifyDgpu(bool present) =>
            Call("LENOVO_GAMEZONE_DATA", "NotifyDGPUStatus", p => p["status"] = present ? 1u : 0u);

        /// 1 = BitLocker protection on for the system drive, 0 = off, -1 unknown (needs admin)
        public static int SystemDriveBitLocker()
        {
            try
            {
                string sd = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
                using var s = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
                    $"SELECT ProtectionStatus FROM Win32_EncryptableVolume WHERE DriveLetter='{sd}'");
                foreach (ManagementObject o in s.Get()) using (o) return Convert.ToInt32(o["ProtectionStatus"]);
            }
            catch { }
            return -1;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Generic Lenovo BIOS settings over WMI (same calls Lenovo's add-ins use). Admin required.
    // ---------------------------------------------------------------------------------------------
    public static class Bios
    {
        const string NS = @"root\WMI";
        static readonly object Gate = new object();   // one BIOS transaction at a time

        static ManagementBaseObject Call(string cls, string method, Action<ManagementBaseObject> fill)
        {
            using var s = new ManagementObjectSearcher(NS, "SELECT * FROM " + cls);
            foreach (ManagementObject o in s.Get())
                using (o)
                {
                    var inp = o.GetMethodParameters(method);
                    fill(inp);
                    return o.InvokeMethod(method, inp, null);
                }
            throw new NotSupportedException(cls + T(" 不存在", " not found"));
        }

        /// Current value of a BIOS item (e.g. "FlipToStart" -> "Disable"), null if the item does not exist.
        public static string Get(string item)
        {
            string prefix = item + ",";
            using var s = new ManagementObjectSearcher(NS, "SELECT CurrentSetting FROM Lenovo_BiosSetting");
            foreach (ManagementObject o in s.Get())
                using (o)
                    if (o["CurrentSetting"] is string cs && cs.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string v = cs.Substring(prefix.Length);
                        int semi = v.IndexOf(';');
                        if (semi >= 0) v = v.Substring(0, semi);
                        return v.Trim();
                    }
            return null;
        }

        public static string[] Selections(string item)
        {
            var r = Call("Lenovo_GetBiosSelections", "GetBiosSelections", p => p["Item"] = item);
            return ((r["Selections"] as string) ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        }

        public static bool SupervisorPasswordSet()
        {
            using var s = new ManagementObjectSearcher(NS, "SELECT PasswordState FROM Lenovo_BiosPasswordSettings");
            foreach (ManagementObject o in s.Get()) using (o) return (Convert.ToUInt32(o["PasswordState"]) & 2) != 0;
            return false;
        }

        /// SetBiosSetting("item,value;") + SaveBiosSettings(";"), discard on save failure, verify by read-back.
        public static void Set(string item, string value)
        {
            lock (Gate)
            {
                if (SupervisorPasswordSet()) throw new InvalidOperationException(T("BIOS 设有管理员密码，请到 BIOS 设置里修改", "A BIOS supervisor password is set; change this in BIOS setup"));
                var sel = Selections(item);
                if (sel.Length > 0 && !sel.Any(x => Gpu.Eq(x, value)))
                    throw new InvalidOperationException(T($"BIOS 项 {item} 不支持「{value}」（可选：{string.Join(" / ", sel)}）", $"BIOS item {item} does not accept \"{value}\" (choices: {string.Join(" / ", sel)})"));

                var r = Call("Lenovo_SetBiosSetting", "SetBiosSetting", p => p["parameter"] = item + "," + value + ";");
                string ret = r["return"] as string;
                if (!Gpu.Eq(ret, "Success")) throw new InvalidOperationException(T($"SetBiosSetting({item}) 返回：{ret}", $"SetBiosSetting({item}) returned: {ret}"));
                var r2 = Call("Lenovo_SaveBiosSettings", "SaveBiosSettings", p => p["parameter"] = ";");
                string ret2 = r2["return"] as string;
                if (!Gpu.Eq(ret2, "Success"))
                {
                    string undo;
                    try
                    {
                        var d = Call("Lenovo_DiscardBiosSettings", "DiscardBiosSettings", p => p["parameter"] = ";");
                        undo = Gpu.Eq(d["return"] as string, "Success") ? T("已撤销本次修改", "change discarded") : T("撤销失败：", "discard failed: ") + d["return"];
                    }
                    catch (Exception ex) { undo = T("撤销失败：", "discard failed: ") + ex.Message; }
                    throw new InvalidOperationException(T("SaveBiosSettings 返回：", "SaveBiosSettings returned: ") + ret2 + T("（", " (") + undo + T("）", ")"));
                }
                string now = Get(item);
                if (!Gpu.Eq(now, value)) throw new InvalidOperationException(T($"写入后读回的是「{now}」，不是「{value}」", $"Read back \"{now}\" after writing, not \"{value}\""));
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // iGPU sub-mode to apply once a reboot into Switchable Graphics has happened (HKCU, expires in 3 days)
    // ---------------------------------------------------------------------------------------------
    public static class AfterBoot
    {
        const string Key = @"Software\TBMini";

        public static void Save(int igpu)
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            k.SetValue("AfterBootIgpu", igpu, RegistryValueKind.DWord);
            k.SetValue("AfterBootSaved", DateTime.UtcNow.ToFileTimeUtc(), RegistryValueKind.QWord);
        }

        /// -1 if nothing (or expired / invalid)
        public static int Load()
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            if (k?.GetValue("AfterBootIgpu") is not int igpu || k.GetValue("AfterBootSaved") is not long saved) return -1;
            if (igpu < 0 || igpu > 2) return -1;
            if (DateTime.UtcNow - DateTime.FromFileTimeUtc(saved) > TimeSpan.FromDays(3)) return -1;
            return igpu;
        }

        public static void Clear()
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key, true);
            if (k == null) return;
            k.DeleteValue("AfterBootIgpu", false);
            k.DeleteValue("AfterBootSaved", false);
        }
    }
}
