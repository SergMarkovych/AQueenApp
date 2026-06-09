using System;
using System.Collections.Generic;
using System.Linq;
using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Enums;

public sealed record ConsumerAudit(string Site, string Handling);

public static class EnumExhaustivenessGuard
{
    // WHY membership-freeze not source-scan: consumers with a catch-all (e.g. `!= Ok → continue`)
    // handle Error without naming it, so scanning consumer text can't distinguish a handled member
    // from a newly-added unhandled one. Freezing the audited member set forces re-review on any change.
    public static void VerifyAudited<TEnum>(
        IReadOnlyCollection<string> auditedMembers,
        IReadOnlyCollection<ConsumerAudit> consumers) where TEnum : struct, Enum
    {
        var actual = Enum.GetNames<TEnum>();
        var added = actual.Except(auditedMembers).ToArray();
        var removed = auditedMembers.Except(actual).ToArray();
        if (added.Length == 0 && removed.Length == 0)
        {
            return;
        }

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{typeof(TEnum).Name} membership changed since its consumers were audited.");
        if (added.Length > 0)
        {
            sb.AppendLine($"  NEW unaudited member(s): {string.Join(", ", added)} — re-review each consumer below, decide its handling, then add to auditedMembers.");
        }

        if (removed.Length > 0)
        {
            sb.AppendLine($"  REMOVED member(s): {string.Join(", ", removed)} — drop from auditedMembers.");
        }

        sb.AppendLine("  Consumer sites to re-audit:");
        foreach (var c in consumers)
        {
            sb.AppendLine($"    - {c.Site} :: {c.Handling}");
        }

        Assert.Fail(sb.ToString());
    }
}
