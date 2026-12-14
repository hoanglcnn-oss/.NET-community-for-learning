namespace CrmCommunity.Tests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class EnvFactAttribute : FactAttribute
{
    public EnvFactAttribute(params string[] requiredEnvVars)
    {
        var missing = requiredEnvVars
            .Where(name => !string.Equals(Environment.GetEnvironmentVariable(name), "1", StringComparison.Ordinal))
            .ToArray();

        if (missing.Length > 0)
        {
            Skip = $"Requires environment variable(s): {string.Join(", ", missing.Select(m => $"{m}=1"))}";
        }
    }
}
