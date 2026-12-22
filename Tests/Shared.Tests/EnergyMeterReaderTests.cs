using XboxGamingBarHelper.Performance;
using Xunit;

namespace Shared.Tests
{
    public class EnergyMeterReaderTests
    {
        [Theory]
        [InlineData(17500.0, 17.5f)]
        [InlineData(450.0, 0.45f)]   // Previously spiked to 450W due to <500 threshold cliff
        [InlineData(120.0, 0.12f)]
        [InlineData(35000.0, 35.0f)]
        public void ConvertRawMilliwattsToWatts_ValidMilliwatts(double rawMw, float expectedW)
        {
            Assert.Equal(expectedW, EnergyMeterReader.ConvertRawMilliwattsToWatts(rawMw), precision: 3);
        }

        [Theory]
        [InlineData(0.0)]
        [InlineData(-500.0)]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        [InlineData(500000.0)]
        public void ConvertRawMilliwattsToWatts_InvalidValuesReturnMinusOne(double rawMw)
        {
            Assert.Equal(-1f, EnergyMeterReader.ConvertRawMilliwattsToWatts(rawMw));
        }
    }
}
