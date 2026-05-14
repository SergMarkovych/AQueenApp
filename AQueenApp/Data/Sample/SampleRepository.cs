using AQueen.App.Types;
using Microsoft.EntityFrameworkCore;

namespace AQueen.App.Data
{
    public class SampleRepository(AQueenContext context) : ISampleRepository
    {
        public async Task<Sample> GetSample(Guid guid)
        {
            return await context.Sample.FirstOrDefaultAsync(x => x.Guid == guid).ConfigureAwait(false);
        }

        public async Task<Sample> GetSampleByCode(string code)
        {
            return await context.Sample.FirstOrDefaultAsync(x => x.Code == code).ConfigureAwait(false);
        }

        public async Task<List<Sample>> GetSamples()
        {
            return await context.Sample.ToListAsync().ConfigureAwait(false);
        }

        public async Task<Sample> InsertSample(Sample sample)
        {
            sample.Guid = sample.Guid.GetValueOrDefault() == System.Guid.Empty ? System.Guid.NewGuid() : sample.Guid;

            context.Sample.Add(sample);
            await context.SaveChangesAsync().ConfigureAwait(false);

            return sample;
        }

        public async Task<Sample> UpdateSample(Sample sample)
        {
            context.Entry(sample).State = EntityState.Modified;
            await context.SaveChangesAsync().ConfigureAwait(false);

            return sample;
        }

        public async Task<bool> DeleteSample(Guid guid)
        {
            var sample = await context.Sample.FirstOrDefaultAsync(x => x.Guid == guid).ConfigureAwait(false);
            if (sample == null)
            {
                return false;
            }

            context.Sample.Remove(sample);
            await context.SaveChangesAsync().ConfigureAwait(false);

            return true;
        }
    }
}
