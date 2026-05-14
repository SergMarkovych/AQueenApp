using AQueen.Messages;

namespace AQueen.App.Business.Sample
{
    public interface ISampleFacade
    {
        Task<Result<SampleMessage>> GetSample(Guid guid);
        Task<Result<SampleMessage>> GetSampleByCode(string code);
        Task<Result<SampleMessage>> UpsertSample(SampleMessage message);
        Task<Result> DeleteSample(Guid guid);
    }
}
