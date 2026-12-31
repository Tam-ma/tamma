using Medallion.Threading;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Several locks on one connection. Whoever takes a second lock while holding a first one needs two connections of the pool for locks at
/// once; when as many do that as there are connections, each waits for the others. With this each needs one.
/// </summary>
public interface ISharedConnectionLocks
{
    /// <summary>All of them, taken in this order, or none.</summary>
    ValueTask<IDistributedSynchronizationHandle> AcquireAllAsync(IReadOnlyList<string> names, TimeSpan timeout, CancellationToken cancellationToken);
}
