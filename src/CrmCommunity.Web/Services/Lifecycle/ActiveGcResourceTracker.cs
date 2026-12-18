using System.Collections.Concurrent;

namespace CrmCommunity.Web.Services.Lifecycle;

/// <summary>
/// 1-node PoC in-process lease tracker preventing concurrent GC or retry
/// executions from overlapping on the same ResourceId.
/// </summary>
public sealed class ActiveGcResourceTracker
{
    private readonly ConcurrentDictionary<Guid, Guid> _activeResources = new();

    public bool TryAcquire(Guid resourceId, out Guid leaseToken)
    {
        if (resourceId == Guid.Empty)
        {
            leaseToken = Guid.Empty;
            return false;
        }

        var token = Guid.NewGuid();
        if (_activeResources.TryAdd(resourceId, token))
        {
            leaseToken = token;
            return true;
        }

        leaseToken = Guid.Empty;
        return false;
    }

    public void Release(Guid resourceId, Guid leaseToken)
    {
        if (resourceId == Guid.Empty || leaseToken == Guid.Empty)
        {
            return;
        }

        _activeResources.TryRemove(new KeyValuePair<Guid, Guid>(resourceId, leaseToken));
    }

    public bool IsActive(Guid resourceId) => _activeResources.ContainsKey(resourceId);
}
