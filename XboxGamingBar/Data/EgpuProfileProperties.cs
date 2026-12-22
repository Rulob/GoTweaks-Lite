using Shared.Enums;
using Windows.UI.Xaml.Controls;

namespace XboxGamingBar.Data
{
    /// <summary>
    /// Helper-pushed read-only flag: whether an external Thunderbolt/USB4 eGPU is connected.
    /// </summary>
    internal class EgpuConnectedProperty : WidgetProperty<bool>
    {
        public EgpuConnectedProperty() : base(false, null, Function.EgpuConnected)
        {
        }
    }

    /// <summary>
    /// Helper-pushed read-only string: friendly name of the detected eGPU adapter.
    /// </summary>
    internal class EgpuNameProperty : WidgetProperty<string>
    {
        public EgpuNameProperty() : base(string.Empty, null, Function.EgpuName)
        {
        }
    }

    /// <summary>
    /// Toggle binding for enabling/disabling the eGPU Global Profile override on the Profiles tab.
    /// </summary>
    internal class EgpuProfileEnabledProperty : WidgetToggleProperty
    {
        public EgpuProfileEnabledProperty(ToggleSwitch inUI, Page inOwner)
            : base(true, Function.EgpuProfileEnabled, inUI, inOwner)
        {
        }
    }
}
