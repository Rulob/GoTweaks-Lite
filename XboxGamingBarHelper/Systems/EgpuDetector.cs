using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;

namespace XboxGamingBarHelper.Systems
{
    /// <summary>
    /// Snapshot of a single Windows display adapter from Win32_VideoController.
    /// </summary>
    internal readonly struct GpuAdapterInfo
    {
        public string Name { get; }
        public string PnpDeviceId { get; }
        public string Compatibility { get; }
        public uint ConfigManagerErrorCode { get; }

        public GpuAdapterInfo(string name, string pnpDeviceId, string compatibility, uint configManagerErrorCode)
        {
            Name = name ?? string.Empty;
            PnpDeviceId = pnpDeviceId ?? string.Empty;
            Compatibility = compatibility ?? string.Empty;
            ConfigManagerErrorCode = configManagerErrorCode;
        }
    }

    /// <summary>
    /// Detects whether an external discrete GPU (NVIDIA, AMD Radeon RX, or Intel Arc over
    /// Thunderbolt/USB4) is currently connected alongside or instead of the Legion Go 2's
    /// integrated AMD Radeon APU.
    ///
    /// Hardware enumeration is isolated in <see cref="Probe"/>; all adapter filtering and
    /// classification lives in pure <see cref="ClassifyAdapters"/> so it is unit-testable.
    /// </summary>
    internal static class EgpuDetector
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private const string VendorAmd = "VEN_1002";
        private const string VendorNvidia = "VEN_10DE";
        private const string VendorIntel = "VEN_8086";

        private static readonly string[] VirtualAdapterMarkers =
        {
            "microsoft basic",
            "virtual display",
            "parsec",
            "iddsample",
            "indirect display",
            "remote desktop",
            "citrix",
            "vmware",
            "spacedesk",
            "sunshine",
            "apollo",
            "sudomaker",
            "luminoncore",
            "meta virtual",
            "oculus",
            "displaylink",
            "usb display",
        };

        // Matches desktop/external AMD discrete Radeon names (e.g., "AMD Radeon RX 7800 XT",
        // "AMD Radeon RX 9070 XT", "AMD Radeon RX 6800", "AMD Radeon PRO W7700", "Radeon VII").
        private static readonly Regex DiscreteAmdNameRegex = new Regex(
            @"\b(RX\s*[4-9]\d{2,3}|Radeon\s+PRO|Radeon\s+VII)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Matches known AMD integrated APU graphics names on handhelds (Ryzen Z1/Z2/7840U/8840U/HX370).
        private static readonly Regex IntegratedAmdNameRegex = new Regex(
            @"\b(740M|760M|780M|860M|880M|890M)\b|Radeon(\(TM\))?\s+Graphics\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Queries active Windows video controllers and returns whether an eGPU is connected
        /// along with its friendly adapter name.
        /// </summary>
        public static (bool Connected, string AdapterName) Probe()
        {
            var adapters = new List<GpuAdapterInfo>();
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, PNPDeviceID, AdapterCompatibility, ConfigManagerErrorCode FROM Win32_VideoController");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        string name = obj["Name"]?.ToString()?.Trim() ?? string.Empty;
                        string pnpId = obj["PNPDeviceID"]?.ToString()?.Trim() ?? string.Empty;
                        string compat = obj["AdapterCompatibility"]?.ToString()?.Trim() ?? string.Empty;
                        uint errCode = 0;
                        if (obj["ConfigManagerErrorCode"] != null)
                        {
                            try { errCode = Convert.ToUInt32(obj["ConfigManagerErrorCode"]); }
                            catch { errCode = 0; }
                        }
                        adapters.Add(new GpuAdapterInfo(name, pnpId, compat, errCode));
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"EgpuDetector.Probe WMI query failed: {ex.Message}");
                return (false, string.Empty);
            }

            return ClassifyAdapters(adapters);
        }

        /// <summary>
        /// Pure classification of display adapters on an AMD-APU handheld (Legion Go 2).
        /// </summary>
        internal static (bool Connected, string AdapterName) ClassifyAdapters(IEnumerable<GpuAdapterInfo> adapters)
        {
            if (adapters == null) return (false, string.Empty);

            var activePci = new List<GpuAdapterInfo>();
            foreach (var adapter in adapters)
            {
                // Ignore disabled / errored / ghost devices (e.g. code 22 disabled, code 45 unplugged)
                if (adapter.ConfigManagerErrorCode != 0)
                    continue;

                // Must be a real PCI/PCIe device (Thunderbolt/USB4 eGPUs enumerate on PCI\)
                if (string.IsNullOrWhiteSpace(adapter.PnpDeviceId) ||
                    !adapter.PnpDeviceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IsVirtualAdapter(adapter))
                    continue;

                activePci.Add(adapter);
            }

            if (activePci.Count == 0)
                return (false, string.Empty);

            // 1. Any active NVIDIA PCI GPU is always an external discrete GPU on an AMD handheld.
            var nvidia = activePci.FirstOrDefault(a => HasVendor(a, VendorNvidia));
            if (!string.IsNullOrEmpty(nvidia.PnpDeviceId))
                return (true, string.IsNullOrWhiteSpace(nvidia.Name) ? "NVIDIA eGPU" : nvidia.Name);

            // 2. Any active Intel Arc / discrete PCI GPU on an AMD handheld is an eGPU.
            var intel = activePci.FirstOrDefault(a => HasVendor(a, VendorIntel));
            if (!string.IsNullOrEmpty(intel.PnpDeviceId))
                return (true, string.IsNullOrWhiteSpace(intel.Name) ? "Intel eGPU" : intel.Name);

            // 3. AMD discrete eGPU alongside the integrated AMD APU (2+ active AMD PCI GPUs).
            var amdAdapters = activePci.Where(a => HasVendor(a, VendorAmd)).ToList();
            if (amdAdapters.Count >= 2)
            {
                // Prefer the adapter explicitly named like a discrete Radeon RX/PRO,
                // else the one that doesn't match integrated APU naming, else the second adapter.
                var discrete = amdAdapters.FirstOrDefault(a => DiscreteAmdNameRegex.IsMatch(a.Name));
                if (string.IsNullOrEmpty(discrete.PnpDeviceId))
                {
                    discrete = amdAdapters.FirstOrDefault(a => !IntegratedAmdNameRegex.IsMatch(a.Name));
                }
                if (string.IsNullOrEmpty(discrete.PnpDeviceId))
                {
                    discrete = amdAdapters[amdAdapters.Count - 1];
                }
                return (true, string.IsNullOrWhiteSpace(discrete.Name) ? "AMD eGPU" : discrete.Name);
            }

            // 4. Single active AMD PCI GPU, but its name clearly identifies a desktop/external
            // discrete Radeon (covers users who disabled the built-in iGPU in Device Manager).
            if (amdAdapters.Count == 1 &&
                DiscreteAmdNameRegex.IsMatch(amdAdapters[0].Name) &&
                !IntegratedAmdNameRegex.IsMatch(amdAdapters[0].Name))
            {
                return (true, amdAdapters[0].Name);
            }

            return (false, string.Empty);
        }

        private static bool HasVendor(GpuAdapterInfo adapter, string vendorToken) =>
            adapter.PnpDeviceId.IndexOf(vendorToken, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool IsVirtualAdapter(GpuAdapterInfo adapter)
        {
            string combined = $"{adapter.Name} {adapter.Compatibility}".ToLowerInvariant();
            foreach (var marker in VirtualAdapterMarkers)
            {
                if (combined.Contains(marker))
                    return true;
            }
            return false;
        }
    }
}
