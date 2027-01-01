using System;
using coppercli.Core.Util;

namespace coppercli.Tests
{
    /// <summary>
    /// Every number read from the machine goes through GrblNumber. A non-finite one would pass
    /// every comparison a run makes against it as false: an arrival never confirmed, or an
    /// infinite Z written into a height map.
    /// </summary>
    public class GrblNumberTests
    {
        [Theory]
        [InlineData("0.000", 0.0)]
        [InlineData("-12.345", -12.345)]
        [InlineData("250", 250.0)]
        [InlineData(".5", 0.5)]
        public void ANumberAsGrblWritesOne_IsRead(string text, double expected)
        {
            Assert.True(GrblNumber.TryParse(text, out double value));
            Assert.Equal(expected, value);
            Assert.Equal(expected, GrblNumber.Parse(text));
        }

        public static TheoryData<string> NotFromGrbl => new()
        {
            "NaN",
            "Infinity",
            "-Infinity",
            "1e5",
            "1,000",
            " 1",
            "",
            // Digits only, but too many for a double: it would read as infinity.
            "1" + new string('0', 400),
        };

        [Theory]
        [MemberData(nameof(NotFromGrbl))]
        public void AnythingElse_IsRefused(string text)
        {
            Assert.False(GrblNumber.TryParse(text, out _));
            Assert.Throws<FormatException>(() => GrblNumber.Parse(text));
        }

        [Theory]
        [InlineData("NaN,0,0")]
        [InlineData("0,Infinity,0")]
        public void APositionWithANonFiniteAxis_IsRefused(string text)
        {
            Assert.Throws<FormatException>(() => Vector3.Parse(text));
        }
    }
}
