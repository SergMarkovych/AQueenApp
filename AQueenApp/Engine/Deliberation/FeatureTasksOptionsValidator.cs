using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Deliberation;

// ADR-0025 D8: fails FeatureTasks options with the message FeatureTasksOptions.Validate builds, so
// the flag turned on without the Live compiler stops the host at boot. With the flag off the
// compiler options are not read, so their own validation failure is reported once, by them.
public sealed class FeatureTasksOptionsValidator(IOptions<ContractCompilerOptions> compiler) : IValidateOptions<FeatureTasksOptions>
{
    public ValidateOptionsResult Validate(string name, FeatureTasksOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var error = FeatureTasksOptions.Validate(options, compiler.Value.Mode);
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
    }
}
