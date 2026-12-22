using System;
using System.Runtime.InteropServices;
using NLog;

namespace XboxGamingBarHelper.Performance
{
    /// <summary>
    /// Reads the whole-package power of the APU from Windows' own "Energy Meter" performance
    /// counters (the RAPL_Package0_PKG instance), through PDH. No driver is needed: Windows
    /// exposes the AMD RAPL package meter itself on the Legion Go 2 (checked on device
    /// 2026-11-27). Returns -1 when the counter is missing or reading fails, and gives up for
    /// good after repeated failures so a broken counter costs nothing per tick.
    /// </summary>
    internal sealed class EnergyMeterReader : IDisposable
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private const string CounterPath = @"\Energy Meter(RAPL_Package0_PKG)\Power";
        private const uint PDH_FMT_DOUBLE = 0x00000200;
        private const uint PDH_FMT_NOCAP100 = 0x00008000;
        private const uint PDH_CSTATUS_VALID_DATA = 0x00000000;
        private const uint PDH_CSTATUS_NEW_DATA = 0x00000001;
        private const int MaxFailures = 10;

        [StructLayout(LayoutKind.Explicit)]
        private struct PDH_FMT_COUNTERVALUE
        {
            [FieldOffset(0)] public uint CStatus;
            [FieldOffset(8)] public double doubleValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQueryW(string dataSource, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhAddEnglishCounterW(IntPtr query, string counterPath, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);

        private readonly object _lock = new object();
        private IntPtr query;
        private IntPtr counter;
        private volatile bool available;
        private int failures;
        private bool loggedFirst;

        public EnergyMeterReader()
        {
            try
            {
                uint r = PdhOpenQueryW(null, IntPtr.Zero, out query);
                if (r != 0)
                {
                    Logger.Info($"Energy Meter: PdhOpenQuery failed (0x{r:X8}); SoC power falls back to LHM");
                    return;
                }
                r = PdhAddEnglishCounterW(query, CounterPath, IntPtr.Zero, out counter);
                if (r != 0)
                {
                    Logger.Info($"Energy Meter: {CounterPath} not available (0x{r:X8}); SoC power falls back to LHM");
                    PdhCloseQuery(query);
                    query = IntPtr.Zero;
                    return;
                }
                PdhCollectQueryData(query); // prime it
                available = true;
                Logger.Info($"Energy Meter: reading SoC package power from {CounterPath}");
            }
            catch (Exception ex)
            {
                Logger.Info($"Energy Meter: unavailable ({ex.GetType().Name}: {ex.Message})");
                Dispose();
            }
        }

        public bool IsAvailable => available;

        /// <summary>
        /// Converts a raw Windows Energy Meter PDH counter reading (milliwatts) into watts.
        /// Returns -1 when the sample is non-positive, NaN/infinite, or out of plausible range.
        /// </summary>
        internal static float ConvertRawMilliwattsToWatts(double rawMilliwatts)
        {
            if (double.IsNaN(rawMilliwatts) || double.IsInfinity(rawMilliwatts) || rawMilliwatts <= 0)
                return -1f;

            double watts = rawMilliwatts / 1000.0;
            return watts > 0 && watts < 500.0 ? (float)watts : -1f;
        }

        /// <summary>Package power in watts, or -1 when unknown.</summary>
        public float ReadWatts()
        {
            lock (_lock)
            {
                if (!available || query == IntPtr.Zero)
                {
                    return -1f;
                }

                try
                {
                    if (PdhCollectQueryData(query) == 0 &&
                        PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, out _, out var v) == 0 &&
                        (v.CStatus == PDH_CSTATUS_VALID_DATA || v.CStatus == PDH_CSTATUS_NEW_DATA))
                    {
                        float watts = ConvertRawMilliwattsToWatts(v.doubleValue);
                        if (!loggedFirst && watts > 0)
                        {
                            loggedFirst = true;
                            Logger.Info($"Energy Meter: first reading raw={v.doubleValue:F0} mW -> {watts:F1} W");
                        }
                        failures = 0;
                        return watts;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"Energy Meter read threw: {ex.Message}");
                }

                if (++failures >= MaxFailures)
                {
                    Logger.Info("Energy Meter: stopped after repeated read failures; SoC power falls back to LHM");
                    DisposeLocked();
                }
                return -1f;
            }
        }

        private void DisposeLocked()
        {
            available = false;
            if (query != IntPtr.Zero)
            {
                try { PdhCloseQuery(query); } catch { }
                query = IntPtr.Zero;
                counter = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                DisposeLocked();
            }
        }
    }
}
