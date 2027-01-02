using CrmCommunity.Web.Options;
using Microsoft.Extensions.Options;

namespace CrmCommunity.Web.Services.ResourceManagement.Storage;

public sealed class ObjectStorageBoundaryGuard
{
    public string BasePrefix { get; }
    public bool WriteEnabled { get; }
    public bool DeleteEnabled { get; }

    public ObjectStorageBoundaryGuard(IOptions<ObjectStorageOptions> options)
        : this(options.Value.BasePrefix, options.Value.WriteEnabled, options.Value.DeleteEnabled)
    {
    }

    public ObjectStorageBoundaryGuard(string basePrefix, bool writeEnabled = false, bool deleteEnabled = false)
    {
        ValidateBasePrefix(basePrefix);
        BasePrefix = basePrefix;
        WriteEnabled = writeEnabled;
        DeleteEnabled = deleteEnabled;
    }

    public string EnsureKeyInBoundary(string key)
    {
        ValidateKeySyntax(key, allowTrailingSlash: false);

        if (!key.StartsWith(BasePrefix, StringComparison.Ordinal) || key.Length <= BasePrefix.Length)
        {
            throw new InvalidOperationException(
                $"Key '{key}' is outside the allowed BasePrefix '{BasePrefix}'.");
        }

        return key;
    }

    public string EnsureListPrefix(string prefix)
    {
        ValidateKeySyntax(prefix, allowTrailingSlash: true);

        if (!prefix.StartsWith(BasePrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"List prefix '{prefix}' is outside the allowed BasePrefix '{BasePrefix}'.");
        }

        return prefix;
    }

    public void EnsureWriteAllowed(string key)
    {
        EnsureKeyInBoundary(key);

        if (!WriteEnabled)
        {
            throw new InvalidOperationException(
                $"Write operation blocked for '{key}': WriteEnabled is false.");
        }
    }

    public void EnsureDeleteAllowed(string key)
    {
        EnsureKeyInBoundary(key);

        if (!DeleteEnabled)
        {
            throw new InvalidOperationException(
                $"Delete operation blocked for '{key}': DeleteEnabled is false.");
        }
    }

    private static void ValidateBasePrefix(string basePrefix)
    {
        if (string.IsNullOrWhiteSpace(basePrefix))
        {
            throw new ArgumentException("BasePrefix must not be empty or whitespace.", nameof(basePrefix));
        }

        if (!basePrefix.EndsWith('/'))
        {
            throw new ArgumentException("BasePrefix must end with '/'.", nameof(basePrefix));
        }

        ValidateKeySyntax(basePrefix, allowTrailingSlash: true);
    }

    private static void ValidateKeySyntax(string value, bool allowTrailingSlash)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Object key or prefix must not be empty or whitespace.");
        }

        if (value.StartsWith('/'))
        {
            throw new ArgumentException($"Object key or prefix '{value}' must not start with '/'.");
        }

        if (!allowTrailingSlash && value.EndsWith('/'))
        {
            throw new ArgumentException($"Object key '{value}' must not end with '/'.");
        }

        if (value.Contains('\\') || value.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Object key or prefix '{value}' contains invalid path separators.");
        }

        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                throw new ArgumentException($"Object key or prefix '{value}' contains whitespace or control characters.");
            }
        }

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (segment == "." || segment == "..")
            {
                throw new ArgumentException($"Object key or prefix '{value}' contains path traversal segment '{segment}'.");
            }
        }
    }
}
