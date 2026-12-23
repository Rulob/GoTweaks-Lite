using Shared.Data;
using System;
using System.Threading.Tasks;
using Xunit;

namespace Shared.Tests
{
    /// <summary>
    /// Regression tests for Property.SetValue(object) vs SetValue(object, long):
    /// - 1-arg local SetValue(val) must stamp DateTime.Now.Ticks so Quick Toggles and
    ///   eGPU hot-plug updates succeed after an initial sync/SetValueSilent.
    /// - 2-arg remote SetValue(val, 0) must still preserve updatedTime == 0 so Issue #79
    ///   zero-timestamp rejection blocks stale BatchGet snapshots from clobbering state.
    /// </summary>
    public class PropertySetValueTests
    {
        private sealed class FakeProperty : Property
        {
            public object? CurrentValue { get; private set; }
            public long LastUpdatedTime { get; private set; }
            public int NotifyCount { get; private set; }

            public FakeProperty(object initialValue)
            {
                CurrentValue = initialValue;
            }

            public void SeedSilent(object value)
            {
                CurrentValue = value;
                LastUpdatedTime = DateTime.Now.Ticks;
            }

            public override bool SetValue(object newValue, long updatedTime)
            {
                if (!PropertyUpdateArbiter.TryResolveTimestamp(LastUpdatedTime, updatedTime, out long resolved))
                    return false;

                LastUpdatedTime = resolved;
                CurrentValue = newValue;
                NotifyCount++;
                NotifyPropertyChanged(nameof(CurrentValue));
                return true;
            }

            public override bool SetValueSilent(object newValue, long updatedTime)
            {
                if (!PropertyUpdateArbiter.TryResolveTimestamp(LastUpdatedTime, updatedTime, out long resolved))
                    return false;

                LastUpdatedTime = resolved;
                CurrentValue = newValue;
                return true;
            }

            public override object GetValue() => CurrentValue!;
            public override Task Sync() => Task.CompletedTask;
        }

        [Fact]
        public void OneArgLocalSetValue_SucceedsAfterPriorNonZeroTimestamp()
        {
            var prop = new FakeProperty(false);
            prop.SeedSilent(false); // mirrors ProbeEgpuNow() / BatchSync setting a non-zero timestamp
            Assert.True(prop.LastUpdatedTime > 0);

            bool updated = prop.SetValue(true); // 1-arg local call (Quick Toggle / eGPU hot-plug)
            Assert.True(updated);
            Assert.Equal(true, prop.CurrentValue);
            Assert.Equal(1, prop.NotifyCount);

            // Second toggle back to false also succeeds
            Assert.True(prop.SetValue(false));
            Assert.Equal(false, prop.CurrentValue);
            Assert.Equal(2, prop.NotifyCount);
        }

        [Fact]
        public void TwoArgRemoteSetValueWithZeroTimestamp_RejectedWhenPriorTimestampExists()
        {
            var prop = new FakeProperty(false);
            prop.SeedSilent(true);

            // Issue #79: racing BatchGet snapshot carries UpdatedTime == 0 -> must be rejected
            bool updated = prop.SetValue(false, 0L);
            Assert.False(updated);
            Assert.Equal(true, prop.CurrentValue);
            Assert.Equal(0, prop.NotifyCount);
        }

        [Fact]
        public void TwoArgRemoteSetValueWithOlderTimestamp_IsRejected()
        {
            var prop = new FakeProperty(1);
            prop.SeedSilent(1);
            long older = prop.LastUpdatedTime - TimeSpan.TicksPerSecond;

            Assert.False(prop.SetValue(2, older));
            Assert.Equal(1, prop.CurrentValue);
        }
    }
}
