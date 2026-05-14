using AQueen.Messages;

namespace AQueen.Helper
{
    public interface ISampleHelper
    {
        Task<SampleMessage> GetSample(Guid guid);
        Task<SampleMessage> GetSampleByCode(string code);
        Task<SampleMessage> UpsertSample(SampleMessage message);
        Task DeleteSample(Guid guid);
    }
}
