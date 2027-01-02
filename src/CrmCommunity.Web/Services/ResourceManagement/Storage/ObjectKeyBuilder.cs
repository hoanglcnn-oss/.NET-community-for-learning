using System.Text.RegularExpressions;

namespace CrmCommunity.Web.Services.ResourceManagement.Storage;

public enum ResourceObjectType
{
    Images,
    Documents,
    Videos,
    Audios
}

public sealed partial class ObjectKeyBuilder
{
    private readonly ObjectStorageBoundaryGuard _guard;

    public ObjectKeyBuilder(ObjectStorageBoundaryGuard guard)
    {
        _guard = guard;
    }

    public string BuildKey(
        string ownerModule,
        string ownerScope,
        ResourceObjectType resourceType,
        string resourceId,
        string objectPath)
    {
        ValidateSegment(ownerModule, ModuleRegex(), nameof(ownerModule));
        ValidateSegment(ownerScope, IdRegex(), nameof(ownerScope));
        ValidateSegment(resourceId, IdRegex(), nameof(resourceId));
        var normalizedObjectPath = ValidateObjectPath(objectPath);

        var typeSegment = resourceType switch
        {
            ResourceObjectType.Images => "images",
            ResourceObjectType.Documents => "documents",
            ResourceObjectType.Videos => "videos",
            ResourceObjectType.Audios => "audios",
            _ => throw new ArgumentOutOfRangeException(nameof(resourceType), resourceType, "Unsupported resource type.")
        };

        var rawKey = $"{_guard.BasePrefix}{ownerModule}/{ownerScope}/{typeSegment}/{resourceId}/{normalizedObjectPath}";
        return _guard.EnsureKeyInBoundary(rawKey);
    }

    public string BuildResourcePrefix(
        string ownerModule,
        string ownerScope,
        ResourceObjectType resourceType,
        Guid resourceId)
    {
        if (resourceId == Guid.Empty)
        {
            throw new ArgumentException("resourceId must not be empty.", nameof(resourceId));
        }

        ValidateSegment(ownerModule, ModuleRegex(), nameof(ownerModule));
        ValidateSegment(ownerScope, IdRegex(), nameof(ownerScope));

        var typeSegment = resourceType switch
        {
            ResourceObjectType.Images => "images",
            ResourceObjectType.Documents => "documents",
            ResourceObjectType.Videos => "videos",
            ResourceObjectType.Audios => "audios",
            _ => throw new ArgumentOutOfRangeException(nameof(resourceType), resourceType, "Unsupported resource type.")
        };

        var rawPrefix = $"{_guard.BasePrefix}{ownerModule}/{ownerScope}/{typeSegment}/{resourceId:N}/";
        return _guard.EnsureListPrefix(rawPrefix);
    }

    private static void ValidateSegment(string value, Regex pattern, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || !pattern.IsMatch(value))
        {
            throw new ArgumentException($"Invalid {paramName} segment '{value}'.", paramName);
        }
    }

    private static string ValidateObjectPath(string objectPath)
    {
        if (string.IsNullOrWhiteSpace(objectPath))
        {
            throw new ArgumentException("objectPath must not be empty.", nameof(objectPath));
        }

        if (objectPath.StartsWith('/') || objectPath.EndsWith('/') ||
            objectPath.Contains('\\') || objectPath.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid objectPath '{objectPath}'.", nameof(objectPath));
        }

        var segments = objectPath.Split('/');
        foreach (var seg in segments)
        {
            if (seg == "." || seg == ".." || !ObjectPathSegmentRegex().IsMatch(seg))
            {
                throw new ArgumentException($"Invalid objectPath segment '{seg}' in '{objectPath}'.", nameof(objectPath));
            }
        }

        return objectPath;
    }

    [GeneratedRegex("^[a-z0-9_-]+$")]
    private static partial Regex ModuleRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex IdRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex ObjectPathSegmentRegex();
}
