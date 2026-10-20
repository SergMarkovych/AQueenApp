using AQueen.App.Business.Run;
using AQueen.Types.Configurations;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.Repair;

// AB#818: fails ReferenceTests options with the message ReferenceTestsOptions.Validate
// builds, which names the bad entry. The entry is configuration text, so it is
// escaped before it reaches the startup exception and its log line.
public sealed class ReferenceTestsOptionsValidator : IValidateOptions<ReferenceTestsOptions>
{
    public ValidateOptionsResult Validate(string name, ReferenceTestsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var error = ReferenceTestsOptions.Validate(options);
        return error is null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(LogText.Escape(error));
    }
}
