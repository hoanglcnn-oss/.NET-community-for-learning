using System.Collections.Concurrent;

namespace CrmCommunity.Web.Services.Processing.AudioVideo.Video;

public sealed class ActiveVideoJobTracker
{
    private readonly ConcurrentDictionary<Guid, int> _activeJobs = new();

    public void Register(Guid jobId, int attemptNumber)
    {
        _activeJobs[jobId] = attemptNumber;
    }

    public void Unregister(Guid jobId, int attemptNumber)
    {
        _activeJobs.TryRemove(new KeyValuePair<Guid, int>(jobId, attemptNumber));
    }

    public IReadOnlyCollection<Guid> GetActiveJobIds() => _activeJobs.Keys.ToArray();
}
