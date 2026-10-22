using System.Text.Json;
using AQueen.Types.Enums;

namespace AQueen.App.Engine.Exceptions;

// ADR-0022 §1 (Live): the compiler refused the intent. The run ends Failed and no Ant runs.
// RunExecutionService records Message as the run's error, so it leads with the
// machine-readable reason code: "compile_refused:<reason_code>: <detail>".
public sealed class ContractRefusedException : Exception
{
    public const string ReasonPrefix = "compile_refused:";

    public ContractRefusedException(CompileRefusalCode code, string detail)
        : base($"{ReasonPrefix}{WireName(code)}: {detail}")
    {
        Code = code;
        Detail = detail ?? string.Empty;
    }

    public CompileRefusalCode Code { get; }

    public string Detail { get; }

    public static string WireName(CompileRefusalCode code) => JsonNamingPolicy.SnakeCaseLower.ConvertName(code.ToString());
}
