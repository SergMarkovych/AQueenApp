using System.Text.Json;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Types
{
    [TestClass]
    public class UlidTests
    {
        [TestMethod]
        public void New_ProducesTwentySixCharCrockfordString()
        {
            var u = Ulid.New();

            Assert.AreEqual(Ulid.Length, u.Value.Length);
            const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
            foreach (var c in u.Value)
            {
                StringAssert.Contains(alphabet, c.ToString());
            }
        }

        [TestMethod]
        public void New_TwoCallsProduceDifferentValues()
        {
            var a = Ulid.New();
            var b = Ulid.New();
            Assert.AreNotEqual(a, b);
        }

        [TestMethod]
        public void New_TimestampPrefixIsMonotonicAcrossMilliseconds()
        {
            var earlier = Ulid.New(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000));
            var later = Ulid.New(DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_001_000));

            // First 10 chars encode the timestamp; later timestamp must sort after earlier.
            Assert.IsTrue(
                string.CompareOrdinal(earlier.Value[..10], later.Value[..10]) < 0,
                $"Expected {earlier.Value[..10]} < {later.Value[..10]}");
        }

        [TestMethod]
        [DataRow("01HV0M5W2K7Z3PXY7ZB9C0NTR1")]    // 26 valid chars
        [DataRow("00000000000000000000000000")]    // all-zero edge case
        public void Parse_AcceptsValidCrockford(string s)
        {
            var u = Ulid.Parse(s);
            Assert.AreEqual(s, u.Value);
        }

        [TestMethod]
        public void Parse_NormalizesLowercaseToUppercase()
        {
            var u = Ulid.Parse("01hv0m5w2k7z3pxy7zb9c0ntr1");
            Assert.AreEqual("01HV0M5W2K7Z3PXY7ZB9C0NTR1", u.Value);
        }

        [TestMethod]
        // Each string is 26 valid chars except for one forbidden char at position 25
        // (the last), so the parser must hit the right offending character.
        [DataRow("01HV0M5W2K7Z3PXY7ZB9C0NTRO", 'O')]
        [DataRow("01HV0M5W2K7Z3PXY7ZB9C0NTRU", 'U')]
        [DataRow("01HV0M5W2K7Z3PXY7ZB9C0NTRI", 'I')]
        [DataRow("01HV0M5W2K7Z3PXY7ZB9C0NTRL", 'L')]
        public void Parse_RejectsForbiddenCrockfordChars(string s, char forbidden)
        {
            var ex = Assert.ThrowsExactly<FormatException>(() => Ulid.Parse(s));
            StringAssert.Contains(ex.Message, $"'{forbidden}'");
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("01HV0M5W2K")]                            // too short
        [DataRow("01HV0M5W2K7Z3PXY7ZB9C0NTR1EXTRA")]       // too long
        public void Parse_RejectsWrongLength(string s)
        {
            Assert.ThrowsExactly<FormatException>(() => Ulid.Parse(s));
        }

        [TestMethod]
        public void Parse_RejectsNull()
        {
            Assert.ThrowsExactly<ArgumentNullException>(() => Ulid.Parse(null));
        }

        [TestMethod]
        public void JsonRoundTrip_PreservesValue()
        {
            var original = Ulid.New();
            var json = JsonSerializer.Serialize(original, AQueenJson.Options);
            var roundTripped = JsonSerializer.Deserialize<Ulid>(json, AQueenJson.Options);

            Assert.AreEqual(original, roundTripped);
            Assert.AreEqual($"\"{original.Value}\"", json);
        }

        [TestMethod]
        [DataRow("\"01HV0M5W2K\"")]                          // too short
        [DataRow("\"01HV0M5W2K7Z3PXY7ZB9C0NTR1EXTRA\"")]     // too long
        [DataRow("\"01HV0M5W2K7Z3PXY7ZB9C0NTRI\"")]          // forbidden Crockford char I
        [DataRow("\"01HV0M5W2K7Z3PXY7ZB9C0NTRL\"")]          // forbidden Crockford char L
        [DataRow("\"01HV0M5W2K7Z3PXY7ZB9C0NTRO\"")]          // forbidden Crockford char O
        [DataRow("\"01HV0M5W2K7Z3PXY7ZB9C0NTRU\"")]          // forbidden Crockford char U
        public void JsonRead_MalformedUlid_ThrowsJsonException_PreservingFormatExceptionCause(string json)
        {
            var ex = Assert.ThrowsExactly<JsonException>(
                () => JsonSerializer.Deserialize<Ulid>(json, AQueenJson.Options));

            Assert.IsInstanceOfType<FormatException>(ex.InnerException);
        }

        [TestMethod]
        public void JsonRead_MalformedUlidField_InEnclosingPayload_ThrowsJsonException()
        {
            var payload = JsonSerializer
                .Serialize(new ActivityJournalEntry(Ulid.Parse("01HV0M5W2K7Z3PXY7ZB9C0NTR1"), 1, "model", "{}", DateTimeOffset.UnixEpoch), AQueenJson.Options)
                .Replace("01HV0M5W2K7Z3PXY7ZB9C0NTR1", "01HV0M5W2K7Z3PXY7ZB9C0NTRI");

            var ex = Assert.ThrowsExactly<JsonException>(
                () => JsonSerializer.Deserialize<ActivityJournalEntry>(payload, AQueenJson.Options));

            Assert.IsInstanceOfType<FormatException>(ex.InnerException);
        }

        [TestMethod]
        [DataRow("123")]                                     // number
        [DataRow("{\"nested\":1}")]                          // object
        [DataRow("[\"01HV0M5W2K7Z3PXY7ZB9C0NTR1\"]")]        // array
        public void JsonRead_NonStringUlidToken_InEnclosingPayload_ThrowsJsonException(string idToken)
        {
            var payload = JsonSerializer
                .Serialize(new ActivityJournalEntry(Ulid.Parse("01HV0M5W2K7Z3PXY7ZB9C0NTR1"), 1, "model", "{}", DateTimeOffset.UnixEpoch), AQueenJson.Options)
                .Replace("\"01HV0M5W2K7Z3PXY7ZB9C0NTR1\"", idToken);

            Assert.ThrowsExactly<JsonException>(
                () => JsonSerializer.Deserialize<ActivityJournalEntry>(payload, AQueenJson.Options));
        }

        [TestMethod]
        public void ConverterRead_NonStringToken_InvokedDirectly_ThrowsJsonException()
        {
            // JsonSerializer re-wraps the reader's InvalidOperationException as JsonException
            // on its own, so only a direct Read call observes the converter's own guard.
            Assert.ThrowsExactly<JsonException>(() =>
            {
                var reader = new Utf8JsonReader("123"u8);
                reader.Read();
                _ = new UlidJsonConverter().Read(ref reader, typeof(Ulid), AQueenJson.Options);
            });
        }

        [TestMethod]
        public void Empty_IsTwentySixZeroes()
        {
            Assert.AreEqual(new string('0', Ulid.Length), Ulid.Empty.Value);
        }
    }
}
