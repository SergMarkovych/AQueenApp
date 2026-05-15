using AQueen.App.Engine.Deliberation;
using AQueen.Types.Contracts;
using AQueen.Types.Ids;

namespace AQueen.Tests.Engine
{
    // Builds the v1 IDE contract for dispatcher / handler tests by delegating to
    // the real Planner — one source of truth for the contract shape, so these
    // tests exercise exactly what the engine produces in production.
    internal static class ContractFactory
    {
        public static ExecutionContract IdeContract(string workingDir)
            => new Planner().Plan(
                "make the failing test pass without touching tests/**",
                workingDir,
                Ulid.New());
    }
}
