using Shared.Enums;
using XboxGamingBarHelper.Core;
using XboxGamingBarHelper.Settings;

namespace XboxGamingBarHelper.RTSS
{
    internal class OSDConfigProperty : HelperProperty<string, RTSSManager>
    {
        // The widget's last overlay layout (columns, items, order, colours, ...). Saved so the
        // overlay keeps it after a reboot, before Game Bar has opened and sent it again.
        private const string SettingsKey = "OSDConfig_Last";

        public OSDConfigProperty(RTSSManager inManager) : base("", null, Function.OSDConfig, inManager)
        {
        }

        public override bool SetValue(object newValue, long updatedTime = 0)
        {
            string previous = Value;
            var result = base.SetValue(newValue, updatedTime);
            if (result && manager != null && newValue is string configString)
            {
                if (!string.Equals(previous, configString, System.StringComparison.Ordinal))
                {
                    manager.ParseOSDConfig(configString);
                    if (!string.IsNullOrEmpty(configString))
                    {
                        LocalSettingsHelper.SetValue(SettingsKey, configString);
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Applies the saved layout at startup. The property value itself stays empty, so the
        /// widget's first push is still taken as a change and applied.
        /// </summary>
        public void RestoreSaved()
        {
            if (manager != null &&
                LocalSettingsHelper.TryGetValue<string>(SettingsKey, out var saved) &&
                !string.IsNullOrEmpty(saved))
            {
                Logger.Info("Restoring the saved overlay layout");
                manager.ParseOSDConfig(saved);
            }
        }
    }
}
