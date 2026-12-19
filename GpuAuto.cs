using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TBMini
{
    /// Auto adjust's GPU switching on charger changes, as a small state machine. Decide is pure (no I/O), so the whole
    /// table can be printed and checked.
    ///
    /// Why: Lenovo's EC caps the dGPU on USB-C power (about 15 W on 65 W or less, slower than the iGPU; about 30 W on
    /// 100 W). The user's rules:
    ///   - connecting a 65 W-or-less charger in Hybrid (or Auto): go to iGPU only;
    ///   - connecting a 100 W or the full-power (barrel) charger in iGPU only: go to Hybrid, whoever chose iGPU only;
    ///   - each of those is TBMini's override and is undone when its reason goes away (battery, or the opposite kind of
    ///     charger), back to what the user had.
    ///
    /// State (persisted): None = the GPU mode is the user's; ToIgpuFrom* = TBMini went to iGPU only for a small charger
    /// (and what the user had); ToHybrid = TBMini went to Hybrid for a strong charger (the user had iGPU only).
    ///
    ///                   | Small charger         | Strong charger        | Battery               | Unknown USB-C
    ///   None (Connect)  | Hybrid/Auto -> iGPU,  | iGPU -> Hybrid,       | -                     | -
    ///                   | state ToIgpuFrom*     | state ToHybrid        |                       |
    ///   ToIgpuFrom*     | keep                  | -> what the user had  | -> what the user had  | keep
    ///   ToHybrid        | -> iGPU, None         | keep                  | -> iGPU, None         | keep
    ///
    /// Plus: if the GPU is no longer where TBMini put it, the user (or Lenovo's software) changed it, so the state is
    /// None. With auto adjust off nothing happens and the state is None (turning it off clears it: TBMini owes nothing).
    /// Only connecting a charger starts an override; undoing one happens on any event (also resume / startup). TBMini's
    /// first start in a Windows logon (each power-on, or signing in again) counts as connecting the charger that is
    /// plugged in, since it was connected while TBMini could not see it; TBMini restarting within the logon (e.g. after
    /// an update) is a Recheck, so a GPU mode picked on that charger stays. Unknown
    /// GPU mode, dGPU direct (needs a restart) or an unknown charger class: no switch. If a switch fails the caller keeps
    /// the old state, so the next event tries again.
    static class GpuAuto
    {
        /// Connect = a charger was connected (plug-in, or a swap that kept AC on); Battery = AC was removed;
        /// Recheck = resume, or TBMini restarted within the same logon (only undoes TBMini's overrides, never starts one).
        public enum Ev { Connect, Battery, Recheck }

        /// Small = USB-C 65 W or less; Strong = USB-C 100 W or the barrel adapter; Unknown = USB-C of unknown class.
        public enum Chg { Battery, Small, Strong, Unknown }

        public enum St { None = 0, ToIgpuFromHybrid = 0x10, ToIgpuFromAuto = 0x12, ToHybrid = 0x20 }

        public struct Decision
        {
            public int? Target;   // iGPU sub-mode to switch to (0 Hybrid, 1 iGPU only, 2 Auto), or null for no switch
            public St Next;       // state once the switch succeeded (or right away when there is no switch)
        }

        public static Decision Decide(Ev ev, Chg chg, GpuMode mode, St st, bool auto)
        {
            if (!auto) return new Decision { Next = St.None };                // auto adjust off: TBMini owes nothing
            bool known = mode == GpuMode.Hybrid || mode == GpuMode.Auto || mode == GpuMode.IgpuOnly || mode == GpuMode.Discrete;
            if (!known) return new Decision { Next = st };                    // cannot see the mode: change nothing

            // no longer where TBMini put it: the user changed it, TBMini owes nothing
            if ((st == St.ToIgpuFromHybrid || st == St.ToIgpuFromAuto) && mode != GpuMode.IgpuOnly) st = St.None;
            if (st == St.ToHybrid && mode != GpuMode.Hybrid) st = St.None;

            switch (st)
            {
                case St.ToIgpuFromHybrid:
                case St.ToIgpuFromAuto:
                    if (chg == Chg.Battery || chg == Chg.Strong)
                        return new Decision { Target = st == St.ToIgpuFromAuto ? 2 : 0, Next = St.None };
                    return new Decision { Next = st };

                case St.ToHybrid:
                    if (chg == Chg.Battery || chg == Chg.Small) return new Decision { Target = 1, Next = St.None };
                    return new Decision { Next = st };

                default:
                    if (ev != Ev.Connect) return new Decision { Next = St.None };
                    if (chg == Chg.Small && (mode == GpuMode.Hybrid || mode == GpuMode.Auto))
                        return new Decision { Target = 1, Next = mode == GpuMode.Auto ? St.ToIgpuFromAuto : St.ToIgpuFromHybrid };
                    if (chg == Chg.Strong && mode == GpuMode.IgpuOnly) return new Decision { Target = 0, Next = St.ToHybrid };
                    return new Decision { Next = St.None };
            }
        }

        const string Key = @"HKEY_CURRENT_USER\Software\TBMini";

        public static St Load() => Registry.GetValue(Key, "AutoGpu", 0) is int v && (v == 0x10 || v == 0x12 || v == 0x20) ? (St)v : St.None;

        public static void Save(St st)
        {
            try
            {
                if (st != St.None) Registry.SetValue(Key, "AutoGpu", (int)st, RegistryValueKind.DWord);
                else using (var k = Registry.CurrentUser.OpenSubKey(@"Software\TBMini", true)) k?.DeleteValue("AutoGpu", false);
            }
            catch { }
        }

        /// True on TBMini's first start in this Windows logon (a power-on or a new sign-in); false when TBMini restarts
        /// within the same logon, or when the logon time cannot be read (then startup stays a Recheck).
        public static bool FirstStartThisLogon()
        {
            long logon = LogonTime();
            if (logon <= 0) return false;
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(@"Software\TBMini");
                if (k.GetValue("LogonSeen") is long seen && seen == logon) return false;
                k.SetValue("LogonSeen", logon, RegistryValueKind.QWord);
                return true;
            }
            catch { return false; }
        }

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
        static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WtsInfo   // WTSINFOW
        {
            public int State, SessionId, InBytes, OutBytes, InFrames, OutFrames, InCompressed, OutCompressed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string WinStation;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
            public long Connect, Disconnect, LastInput, Logon, Current;
        }

        /// When this Windows session was logged on (FILETIME, UTC), or 0 if unknown.
        internal static long LogonTime()
        {
            try
            {
                // WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION, WTSSessionInfo
                if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, 24, out IntPtr p, out int n) || p == IntPtr.Zero) return 0;
                try { return n >= Marshal.SizeOf(typeof(WtsInfo)) ? ((WtsInfo)Marshal.PtrToStructure(p, typeof(WtsInfo))).Logon : 0; }
                finally { WTSFreeMemory(p); }
            }
            catch { return 0; }
        }
    }
}
