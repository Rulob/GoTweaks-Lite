using System;
using XboxGamingBarHelper.AutoTDP;
using Xunit;

namespace Shared.Tests
{
    public class AutoTDPDescentGovernorTests
    {
        private static readonly DateTime T0 = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void ClearlyAbove_AtLowWattage_StepsDownInsteadOfStalling()
        {
            var gov = new AutoTDPDescentGovernor();
            // 8W at 68 FPS (target 60): Ceiling(8 * 60 / 68.0) == 8, must still step down to 7W.
            for (int i = 0; i <= 12; i++)
            {
                gov.Observe(T0.AddMilliseconds(i * 250), fps: 68, target: 60, hitch: false, packageWatts: -1);
            }

            int next = gov.Next(T0.AddSeconds(3), current: 8, min: 5, fps: 68, target: 60, gpuPercent: 70);
            Assert.Equal(7, next);
        }

        [Fact]
        public void SteadyTarget_WaitsSteadySeconds_ThenStepsDownOneWatt()
        {
            var gov = new AutoTDPDescentGovernor();
            gov.Observe(T0, fps: 60, target: 60, hitch: false, packageWatts: -1);

            // Too early (2s < 4s steady wait)
            gov.Observe(T0.AddSeconds(2), fps: 60, target: 60, hitch: false, packageWatts: -1);
            Assert.Equal(20, gov.Next(T0.AddSeconds(2), current: 20, min: 5, fps: 60, target: 60, gpuPercent: 75));

            // After 4s steady
            gov.Observe(T0.AddSeconds(4.5), fps: 60, target: 60, hitch: false, packageWatts: -1);
            Assert.Equal(19, gov.Next(T0.AddSeconds(4.5), current: 20, min: 5, fps: 60, target: 60, gpuPercent: 75));
        }

        [Fact]
        public void BusyGpu_HoldsForThirtySecondsBeforeLowering()
        {
            var gov = new AutoTDPDescentGovernor();
            gov.Observe(T0, fps: 60, target: 60, hitch: false, packageWatts: -1);
            gov.Observe(T0.AddSeconds(10), fps: 60, target: 60, hitch: false, packageWatts: -1);

            Assert.Equal(20, gov.Next(T0.AddSeconds(10), current: 20, min: 5, fps: 60, target: 60, gpuPercent: 98));
            Assert.Equal(19, gov.Next(T0.AddSeconds(31), current: 20, min: 5, fps: 60, target: 60, gpuPercent: 98));
        }

        [Fact]
        public void OnIncrease_BlamedDip_SetsFloorAndOnlyDoublesForRepeatAtSameOrLowerWattage()
        {
            var gov = new AutoTDPDescentGovernor();
            gov.Observe(T0, fps: 60, target: 60, hitch: false, packageWatts: -1);

            // Step down 18 -> 17, then dip -> floor becomes 18 for 45s.
            gov.OnDecrease(T0.AddSeconds(5), from: 18);
            gov.Observe(T0.AddSeconds(6), fps: 50, target: 60, hitch: false, packageWatts: -1);
            gov.Observe(T0.AddSeconds(6.6), fps: 50, target: 60, hitch: false, packageWatts: -1);
            Assert.True(gov.ShouldUndo(T0.AddSeconds(6.6)));

            int restored = gov.OnIncrease(T0.AddSeconds(6.6), from: 17, to: 17);
            Assert.Equal(18, restored);
            Assert.Equal(18, gov.Floor(T0.AddSeconds(50)));
            Assert.Equal(0, gov.Floor(T0.AddSeconds(53))); // expired after 45s (6.6 + 45 = 51.6)

            // Retry at 18 -> 17 right after expiry -> should double floor hold to 90s.
            gov.OnDecrease(T0.AddSeconds(55), from: 18);
            int restoredAgain = gov.OnIncrease(T0.AddSeconds(57), from: 17, to: 17);
            Assert.Equal(18, restoredAgain);
            Assert.Equal(18, gov.Floor(T0.AddSeconds(140))); // still active well past 45s

            // First-time dip at an unrelated higher wattage (24 -> 23) while 18W floor hadn't expired:
            // should start fresh at 45s instead of doubling to 180s.
            gov.OnDecrease(T0.AddSeconds(70), from: 24);
            int restoredHigher = gov.OnIncrease(T0.AddSeconds(72), from: 23, to: 23);
            Assert.Equal(24, restoredHigher);
            Assert.Equal(24, gov.Floor(T0.AddSeconds(110))); // inside 45s (72 + 45 = 117)
            Assert.Equal(0, gov.Floor(T0.AddSeconds(120)));  // expired after 45s, not 180s
        }

        [Fact]
        public void SlackPackageDraw_DropsUnusedHeadroom()
        {
            var gov = new AutoTDPDescentGovernor();
            // Feed 10 samples (~2.5s) of 14W package power while limit is 25W.
            for (int i = 0; i < 10; i++)
            {
                gov.Observe(T0.AddMilliseconds(i * 500), fps: 60, target: 60, hitch: false, packageWatts: 14.0);
            }

            // At 4.5s, peakDraw=14 <= 25 - 3 -> drops by up to SlackMaxStep (4W) -> 21W.
            int next = gov.Next(T0.AddSeconds(4.5), current: 25, min: 5, fps: 60, target: 60, gpuPercent: 70);
            Assert.Equal(21, next);
        }
    }
}
