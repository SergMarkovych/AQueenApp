using AQueen.App.Types;

namespace AQueen.App.Data
{
    public interface ISampleRepository
    {
        Task<Sample> GetSample(Guid guid);
        Task<Sample> GetSampleByCode(string code);
        Task<List<Sample>> GetSamples();
        Task<Sample> InsertSample(Sample sample);
        Task<Sample> UpdateSample(Sample sample);
        Task<bool> DeleteSample(Guid guid);
    }
}
