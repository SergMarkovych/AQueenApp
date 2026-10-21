using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 3: fails ContractCompiler options with the message
// ContractCompilerOptions.Validate builds, so Mode=Live names Phase 4 at boot.
public sealed class ContractCompilerOptionsValidator : IValidateOptions<ContractCompilerOptions>
{
    public ValidateOptionsResult Validate(string name, ContractCompilerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var error = ContractCompilerOptions.Validate(options);
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
