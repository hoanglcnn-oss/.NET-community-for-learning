namespace CrmCommunity.Web.Options;

public sealed class LifecycleOptions
{
    public const string SectionName = "Lifecycle";

    public TimeSpan RecoveryPeriod { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan OrphanGracePeriod { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan FailedGracePeriod { get; set; } = TimeSpan.FromHours(1);
    public TimeSpan OrphanReverifyDelay { get; set; } = TimeSpan.FromSeconds(5);
    public int MaxDeleteRetries { get; set; } = 3;
    public int DeleteBatchSize { get; set; } = 20;

    /// <summary>
    /// Defense-in-depth gate alongside ObjectStorage:DeleteEnabled.
    /// Physical deletion remains disabled by default and GC runs strictly on-demand.
    /// </summary>
    public bool PhysicalDeleteEnabled { get; set; } = false;

    public void Validate()
    {
        if (RecoveryPeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(RecoveryPeriod), "RecoveryPeriod must be non-negative.");
        }

        if (OrphanGracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(OrphanGracePeriod), "OrphanGracePeriod must be non-negative.");
        }

        if (FailedGracePeriod < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(FailedGracePeriod), "FailedGracePeriod must be non-negative.");
        }

        if (OrphanReverifyDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(OrphanReverifyDelay), "OrphanReverifyDelay must be non-negative.");
        }

        if (MaxDeleteRetries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDeleteRetries), "MaxDeleteRetries must be at least 1.");
        }

        if (DeleteBatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(DeleteBatchSize), "DeleteBatchSize must be at least 1.");
        }
    }
}
