namespace CrmCommunity.Web.Features.Likes;

public sealed record ReactionDefinition(string Key, string Emoji, string Label);

public sealed record ReactionSummaryViewModel(
    int TotalCount,
    string? MyReaction,
    IReadOnlyDictionary<string, int> CountsByType)
{
    public static readonly ReactionSummaryViewModel Empty =
        new(0, null, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

    public IReadOnlyList<ReactionDefinition> GetTopDefinitions(int max = 3)
    {
        if (TotalCount <= 0 || CountsByType.Count == 0)
        {
            return [];
        }

        return ReactionCatalog.All
            .Where(def => CountsByType.TryGetValue(def.Key, out var count) && count > 0)
            .OrderByDescending(def => CountsByType[def.Key])
            .Take(max)
            .ToList();
    }
}

public sealed record ReactionBarPartialModel(
    string ActionUrl,
    string ReturnUrl,
    ReactionSummaryViewModel Summary,
    bool Compact = false);

public static class ReactionCatalog
{
    public const string DefaultKey = "Like";

    public static readonly IReadOnlyList<ReactionDefinition> All =
    [
        new("Like", "👍", "Thích"),
        new("Love", "❤️", "Yêu thích"),
        new("Haha", "😂", "Haha"),
        new("Wow", "😮", "Ngạc nhiên"),
        new("Sad", "😢", "Buồn"),
        new("Angry", "😠", "Phẫn nộ")
    ];

    private static readonly Dictionary<string, ReactionDefinition> ByKey =
        All.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);

    public static bool TryNormalize(string? raw, out string canonical)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            canonical = DefaultKey;
            return true;
        }

        if (ByKey.TryGetValue(raw.Trim(), out var def))
        {
            canonical = def.Key;
            return true;
        }

        canonical = string.Empty;
        return false;
    }

    public static ReactionDefinition FindOrDefault(string? key)
    {
        if (!string.IsNullOrWhiteSpace(key) && ByKey.TryGetValue(key.Trim(), out var def))
        {
            return def;
        }

        return All[0];
    }
}
