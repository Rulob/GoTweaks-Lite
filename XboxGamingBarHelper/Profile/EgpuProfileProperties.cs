using Shared.Enums;
using XboxGamingBarHelper.Core;
using XboxGamingBarHelper.Settings;

namespace XboxGamingBarHelper.Profile
{
    /// <summary>
    /// Read-only status: whether an external Thunderbolt/USB4 discrete GPU is currently connected.
    /// </summary>
    internal class EgpuConnectedProperty : HelperProperty<bool, ProfileManager>
    {
        public EgpuConnectedProperty(ProfileManager inManager)
            : base(false, null, Function.EgpuConnected, inManager)
        {
        }
    }

    /// <summary>
    /// Read-only status: friendly name of the currently detected eGPU (or empty when disconnected).
    /// </summary>
    internal class EgpuNameProperty : HelperProperty<string, ProfileManager>
    {
        public EgpuNameProperty(ProfileManager inManager)
            : base(string.Empty, null, Function.EgpuName, inManager)
        {
        }
    }

    /// <summary>
    /// User toggle (default true): when an eGPU is connected, activate the dedicated eGPU Global
    /// Profile and override all undocked profiles (including per-game profiles).
    /// </summary>
    internal class EgpuProfileEnabledProperty : HelperProperty<bool, ProfileManager>
    {
        private const string SettingsKey = "EgpuProfileOverrideEnabled";

        public EgpuProfileEnabledProperty(ProfileManager inManager)
            : base(LoadInitialValue(), null, Function.EgpuProfileEnabled, inManager)
        {
        }

        private static bool LoadInitialValue()
        {
            if (LocalSettingsHelper.TryGetValue<bool>(SettingsKey, out bool saved))
                return saved;
            return true;
        }

        protected override void NotifyPropertyChanged(string propertyName = "")
        {
            LocalSettingsHelper.SetValue(SettingsKey, Value);
            base.NotifyPropertyChanged(propertyName);
        }
    }
}
