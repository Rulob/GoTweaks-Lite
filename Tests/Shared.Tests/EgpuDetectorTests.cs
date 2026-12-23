using XboxGamingBarHelper.Systems;
using Xunit;

namespace Shared.Tests
{
    public class EgpuDetectorTests
    {
        private static readonly GpuAdapterInfo LegionGo2Igpu = new GpuAdapterInfo(
            "AMD Radeon(TM) 890M Graphics",
            @"PCI\VEN_1002&DEV_150E&SUBSYS_380117AA&REV_C1\4&12345678&0&0041",
            "Advanced Micro Devices, Inc.",
            0);

        [Fact]
        public void SoloIntegratedAmdApu_IsNotEgpu()
        {
            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { LegionGo2Igpu });
            Assert.False(connected);
            Assert.Equal(string.Empty, name);
        }

        [Fact]
        public void NvidiaEgpuAlongsideAmdApu_IsDetected()
        {
            var rtx = new GpuAdapterInfo(
                "NVIDIA GeForce RTX 4070",
                @"PCI\VEN_10DE&DEV_2786&SUBSYS_123410DE&REV_A1\6&abcdef&0&0000",
                "NVIDIA",
                0);

            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { LegionGo2Igpu, rtx });
            Assert.True(connected);
            Assert.Equal("NVIDIA GeForce RTX 4070", name);
        }

        [Fact]
        public void IntelArcEgpuAlongsideAmdApu_IsDetected()
        {
            var arc = new GpuAdapterInfo(
                "Intel(R) Arc(TM) B580 Graphics",
                @"PCI\VEN_8086&DEV_E20B&SUBSYS_00008086&REV_00\6&111111&0&0000",
                "Intel Corporation",
                0);

            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { LegionGo2Igpu, arc });
            Assert.True(connected);
            Assert.Equal("Intel(R) Arc(TM) B580 Graphics", name);
        }

        [Fact]
        public void AmdDiscreteRxEgpuAlongsideAmdApu_PicksDiscreteAdapter()
        {
            var rx = new GpuAdapterInfo(
                "AMD Radeon RX 7800 XT",
                @"PCI\VEN_1002&DEV_747E&SUBSYS_00001002&REV_C8\6&999999&0&0000",
                "Advanced Micro Devices, Inc.",
                0);

            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { LegionGo2Igpu, rx });
            Assert.True(connected);
            Assert.Equal("AMD Radeon RX 7800 XT", name);
        }

        [Fact]
        public void SingleDiscreteAmdRxWithDisabledIgpu_IsDetected()
        {
            var disabledIgpu = new GpuAdapterInfo(
                LegionGo2Igpu.Name,
                LegionGo2Igpu.PnpDeviceId,
                LegionGo2Igpu.Compatibility,
                22); // disabled in Device Manager
            var rx = new GpuAdapterInfo(
                "AMD Radeon RX 9070 XT",
                @"PCI\VEN_1002&DEV_7550&SUBSYS_00001002&REV_C0\6&999999&0&0000",
                "Advanced Micro Devices, Inc.",
                0);

            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { disabledIgpu, rx });
            Assert.True(connected);
            Assert.Equal("AMD Radeon RX 9070 XT", name);
        }

        [Fact]
        public void MobileAmdRxEgpuWithDisabledIgpu_IsDetected()
        {
            var disabledIgpu = new GpuAdapterInfo(
                LegionGo2Igpu.Name,
                LegionGo2Igpu.PnpDeviceId,
                LegionGo2Igpu.Compatibility,
                22);
            var rxMobile = new GpuAdapterInfo(
                "AMD Radeon RX 7600M XT",
                @"PCI\VEN_1002&DEV_7480&SUBSYS_00001002&REV_C0\6&999999&0&0000",
                "Advanced Micro Devices, Inc.",
                0);

            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { disabledIgpu, rxMobile });
            Assert.True(connected);
            Assert.Equal("AMD Radeon RX 7600M XT", name);
        }

        [Fact]
        public void LegionGo2WithRtx4070SuperOverThunderbolt_IsDetected()
        {
            var rtx4070Super = new GpuAdapterInfo(
                "NVIDIA GeForce RTX 4070 SUPER",
                @"PCI\VEN_10DE&DEV_2783&SUBSYS_1423196E&REV_A1\6&1EFEE8DA&0&00080009",
                "NVIDIA",
                0);
            var igpu = new GpuAdapterInfo(
                "AMD Radeon(TM) 890M Graphics",
                @"PCI\VEN_1002&DEV_150E&SUBSYS_381C17AA&REV_C5\4&85C8329&0&0041",
                "Advanced Micro Devices, Inc.",
                0);

            var (connected, name) = EgpuDetector.ClassifyAdapters(new[] { rtx4070Super, igpu });
            Assert.True(connected);
            Assert.Equal("NVIDIA GeForce RTX 4070 SUPER", name);
        }

        [Fact]
        public void UnpluggedOrDisabledEgpu_AndVirtualAdapters_AreIgnored()
        {
            var unpluggedNvidia = new GpuAdapterInfo(
                "NVIDIA GeForce RTX 4070",
                @"PCI\VEN_10DE&DEV_2786&SUBSYS_123410DE&REV_A1\6&abcdef&0&0000",
                "NVIDIA",
                45); // disconnected
            var virtualDisplay = new GpuAdapterInfo(
                "Parsec Virtual Display Adapter",
                @"ROOT\DISPLAY\0000",
                "Parsec",
                0);
            var basicRender = new GpuAdapterInfo(
                "Microsoft Basic Display Adapter",
                @"PCI\VEN_10DE&DEV_0000\1",
                "Microsoft",
                0);

            var (connected, _) = EgpuDetector.ClassifyAdapters(new[] { LegionGo2Igpu, unpluggedNvidia, virtualDisplay, basicRender });
            Assert.False(connected);
        }
    }
}
