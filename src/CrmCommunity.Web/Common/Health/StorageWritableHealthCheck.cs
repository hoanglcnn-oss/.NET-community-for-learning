using CrmCommunity.Web.Common.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Common.Health;

public sealed class StorageWritableHealthCheck(
    IOptions<StorageOptions> options,
    IHostEnvironment env) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var configured = options.Value.RootPath;
            var root = Path.IsPathRooted(configured)
                ? configured
                : Path.Combine(env.ContentRootPath, configured);

            Directory.CreateDirectory(root);
            var probeFile = Path.Combine(root, $".health-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probeFile, "ok");
            File.Delete(probeFile);

            return Task.FromResult(HealthCheckResult.Healthy($"Storage root writable: {root}"));
        }
        catch (Exception ex)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy("Private storage root is not writable.", ex));
        }
    }
}
