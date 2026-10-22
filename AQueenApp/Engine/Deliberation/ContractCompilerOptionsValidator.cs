using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0022 Phase 3: fails ContractCompiler options with the message
// ContractCompilerOptions.Validate builds, so a bad value stops the host at boot. Shadow is also
// refused when a fallback chain is configured: FallbackGateway's provider budgets and circuit
// breakers are host-wide, so shadow spend or shadow 5xx responses would drain a provider cap
// or open a breaker for real runs.
public sealed class ContractCompilerOptionsValidator(IOptions<GatewayResilienceOptions> resilience) : IValidateOptions<ContractCompilerOptions>
{
    public ValidateOptionsResult Validate(string name, ContractCompilerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var error = ContractCompilerOptions.Validate(options);
        if (error is null && options.Mode == ContractCompilerMode.Shadow && resilience?.Value?.FallbackChain is { Length: > 0 })
        {
            error = $"{ContractCompilerOptions.SectionName}:{nameof(ContractCompilerOptions.Mode)}=Shadow cannot run with "
                + $"{GatewayResilienceOptions.SectionName}:{nameof(GatewayResilienceOptions.FallbackChain)} configured: shadow calls "
                + "would share the chain's provider budgets and circuit breakers with real runs. Use Mode=Off, or remove the fallback chain.";
        }
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
