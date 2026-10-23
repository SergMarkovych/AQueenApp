using AQueen.Messages;

namespace AQueen.App.Business.SystemModel
{
    public interface ISystemFacade
    {
        // AB#822: the configured model gateway — primary provider, default model,
        // host and location, the fallback provider and the escalation delegate.
        // Read from the bound options; never carries a secret. AB#839: also when the host started.
        Result<SystemModelMessage> GetModel();
    }
}
