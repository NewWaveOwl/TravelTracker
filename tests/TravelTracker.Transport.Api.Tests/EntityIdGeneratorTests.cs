using TravelTracker.Transport.Data;
using TravelTracker.Transport.Domain.Models;

namespace TravelTracker.Transport.Api.Tests;

/**
 * Verifies the identity generator seeds once and never repeats an identity under concurrency.
 */
public sealed class EntityIdGeneratorTests
{
    /**
     * Issues identities from many threads at once.
     * @return Completion after checking uniqueness and a single seed read.
     */
    [Fact]
    public async Task NextAsync_ConcurrentCallsAreUniqueAndSeedOnce()
    {
        var seedReads = 0;

        Task<long> ReadSeed(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref seedReads);
            return Task.FromResult(41L);
        }

        var generator = new EntityIdGenerator(ReadSeed);
        var issued = await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(() => generator.NextAsync<TransportMode>().AsTask())));
        Assert.Equal(1000, issued.Distinct().Count());
        Assert.Equal(1000, issued.Select(entityId => entityId.PublicId).Distinct().Count());
        Assert.Equal(1, seedReads);
    }
}
