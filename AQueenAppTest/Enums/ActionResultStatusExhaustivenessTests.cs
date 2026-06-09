using AQueen.Types.Enums;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AQueen.Tests.Enums;

[TestClass]
public sealed class ActionResultStatusExhaustivenessTests
{
    [TestMethod]
    public void ActionResultStatus_MembershipMatchesAuditedConsumers()
    {
        EnumExhaustivenessGuard.VerifyAudited<ActionResultStatus>(
            auditedMembers: new[] { "Ok", "Error" },
            consumers: new ConsumerAudit[]
            {
                new("Engine/Persistence/LedgerDiffSnapshotter.cs (!= Ok -> continue)", "catch-all: non-Ok skipped"),
                new("Engine/Ants/Ide/IdeAnt.cs (== Ok gates)", "explicit Ok"),
                new("Engine/Ants/Ide/IdeAnt.cs (== Error ternary)", "explicit Error"),
            });
    }
}
