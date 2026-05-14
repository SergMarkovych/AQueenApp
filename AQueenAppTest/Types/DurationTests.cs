using System.Text.Json;
using AQueen.Types.Serialization;
using AQueen.Types.Time;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class DurationTests
    {
        [TestMethod]
        [DataRow("PT5M", 0, 5, 0)]
        [DataRow("PT0S", 0, 0, 0)]
        [DataRow("PT1H30M", 1, 30, 0)]
        [DataRow("PT0.500S", 0, 0, 0)]   // 500 ms -> seconds=0 (fractional surfaces via TotalSeconds)
        public void Parse_AcceptsIso8601Durations(string iso, int hours, int minutes, int seconds)
        {
            var d = Duration.Parse(iso);
            Assert.AreEqual(hours, d.Value.Hours);
            Assert.AreEqual(minutes, d.Value.Minutes);
            Assert.AreEqual(seconds, d.Value.Seconds);
        }

        [TestMethod]
        public void Parse_500MsHasCorrectTotalMilliseconds()
        {
            var d = Duration.Parse("PT0.500S");
            Assert.AreEqual(500, d.Value.TotalMilliseconds);
        }

        [TestMethod]
        public void ToString_EmitsIso8601()
        {
            var d = new Duration(TimeSpan.FromMinutes(5));
            Assert.AreEqual("PT5M", d.ToString());
        }

        [TestMethod]
        public void JsonRoundTrip_PreservesValue()
        {
            var original = new Duration(TimeSpan.FromMinutes(5));
            var json = JsonSerializer.Serialize(original, AQueenJson.Options);

            Assert.AreEqual("\"PT5M\"", json);

            var roundTripped = JsonSerializer.Deserialize<Duration>(json, AQueenJson.Options);
            Assert.AreEqual(original, roundTripped);
        }
    }
}
