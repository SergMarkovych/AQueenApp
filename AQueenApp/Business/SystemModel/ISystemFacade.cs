using AQueen.Messages;

namespace AQueen.App.Business.SystemModel
{
    public interface ISystemFacade
    {
        // AB#822: the configured model gateway — primary provider, default model,
        // host and location, the fallback provider and the escalation delegate.
        // Read from the bound options; never carries a secret. AB#839: also when the host started.
        Result<SystemModelMessage> GetModel();

        // AB#857: the limits a run started now is sealed with (ContractBudgets and the
        // contract defaults, per mode), and per mode the median cost of the last
        // TypicalCostWindow finished runs that recorded one — omitted below
        // TypicalCostMinimumSample of them.
        Result<RunLimitsMessage> GetLimits();
    }
}
