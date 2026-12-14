using System.Text.RegularExpressions;

namespace ResourceLab.StorageSmoke;

public sealed partial class StorageBoundaryGuard
{
    private readonly HashSet<string> _createdKeys = new(StringComparer.Ordinal);

    public string BasePrefix { get; }
    public bool WriteEnabled { get; }
    public bool DeleteEnabled { get; }

    public StorageBoundaryGuard(string basePrefix, bool writeEnabled = false, bool deleteEnabled = false)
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

    public string CreateScopedSmokeKey(string runId, string fileName)
    {
        ValidateSafeSegment(runId, nameof(runId));
        ValidateSafeSegment(fileName, nameof(fileName));

        var key = $"{BasePrefix}smoke/{runId}/{fileName}";
        return EnsureKeyInBoundary(key);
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

    public void TrackCreatedKey(string key)
    {
        EnsureWriteAllowed(key);
        _createdKeys.Add(key);
    }

    public void EnsureDeleteAllowed(string key)
    {
        EnsureKeyInBoundary(key);

        if (!DeleteEnabled)
        {
            throw new InvalidOperationException(
                $"Delete operation blocked for '{key}': DeleteEnabled is false.");
        }

        if (!_createdKeys.Contains(key))
        {
            throw new InvalidOperationException(
                $"Delete operation blocked for '{key}': key is not in this run's created-object inventory.");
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

    private static void ValidateSafeSegment(string segment, string paramName)
    {
        if (string.IsNullOrWhiteSpace(segment) ||
            segment.Contains("..", StringComparison.Ordinal) ||
            !SafeSegmentRegex().IsMatch(segment))
        {
            throw new ArgumentException(
                $"Segment '{segment}' must match [A-Za-z0-9._-]+ without '..'.", paramName);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeSegmentRegex();
}
