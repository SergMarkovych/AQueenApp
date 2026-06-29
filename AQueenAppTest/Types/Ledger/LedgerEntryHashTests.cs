using System.Text.Json;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using AQueen.Tests.Engine;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueenAppTest.Types.Ledger;

// AB#560: a stamped ledger entry hash verifies, detects tampering, survives a
// JSON round-trip, and treats a pre-AB#560 (unstamped) entry as unverifiable.
[TestClass]
public class LedgerEntryHashTests
{
    [TestMethod]
    public void Stamp_ProducesHash_ThatVerifies()
    {
        var stamped = LedgerEntryHash.Stamp(CriticTestBuilders.EditFileLedgerEntry("src/A.cs"));

        Assert.IsNotNull(stamped.ContentHash);
        Assert.IsTrue(LedgerEntryHash.Verify(stamped));
    }

    [TestMethod]
    public void Tampering_WithAStampedEntry_FailsVerification()
    {
        var stamped = LedgerEntryHash.Stamp(CriticTestBuilders.EditFileLedgerEntry("src/A.cs"));

        var tampered = stamped with { Confidence = stamped.Confidence - 0.25m };

        Assert.IsFalse(LedgerEntryHash.Verify(tampered));
    }

    [TestMethod]
    public void UnstampedEntry_IsUnverifiable_AndHashIsNull()
    {
        var raw = CriticTestBuilders.EditFileLedgerEntry("src/A.cs");

        Assert.IsNull(raw.ContentHash);
        Assert.IsFalse(LedgerEntryHash.Verify(raw));
    }

    [TestMethod]
    public void StampedEntry_SurvivesJsonRoundTrip_AndStillVerifies()
    {
        var stamped = LedgerEntryHash.Stamp(CriticTestBuilders.EditFileLedgerEntry("src/A.cs"));

        var json = JsonSerializer.Serialize(stamped, AQueenJson.Options);
        var roundTripped = JsonSerializer.Deserialize<ExecutionLedgerEntry>(json, AQueenJson.Options);

        Assert.IsNotNull(roundTripped);
        Assert.AreEqual(stamped.ContentHash, roundTripped.ContentHash);
        Assert.IsTrue(LedgerEntryHash.Verify(roundTripped));
    }
}
