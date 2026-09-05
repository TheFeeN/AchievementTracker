using System.Text.Json;
using AchievementTracker.Core.Services;

namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Picks a title's artwork out of OpenXBL's <c>marketplace/title/{titleId}</c> answer, which
/// is the Microsoft Store display-catalog product (probe of 5 September 2026: one product,
/// <c>LocalizedProperties[].Images[]</c> with an <c>ImagePurpose</c> of BoxArt, Poster,
/// TitledHeroArt, SuperHeroArt, Logo, BrandedKeyArt, FeaturePromotionalSquareArt or
/// Screenshot, and PROTOCOL-RELATIVE <c>Uri</c> values on store-images.s-microsoft.com).
/// </summary>
/// <remarks>
/// BoxArt first because that is the square tile the title-history walk itself hands out
/// (the owner's existing rows carry the same image family), so a row filled from here looks
/// like every other row and the next Sync's own image replaces it without a visible change.
/// Every candidate crosses <see cref="IconUrlPolicy"/>, the one boundary all images cross.
/// </remarks>
public static class XboxTitleArt
{
    public static readonly IReadOnlyList<string> PurposePriority =
        ["BoxArt", "Poster", "TitledHeroArt", "Logo"];

    /// <summary>The best usable image URL in an unwrapped catalogue answer, or null.</summary>
    public static string? Pick(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object
            || !content.TryGetProperty("Products", out var products)
            || products.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var product in products.EnumerateArray())
        {
            if (!product.TryGetProperty("LocalizedProperties", out var locals)
                || locals.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var local in locals.EnumerateArray())
            {
                if (!local.TryGetProperty("Images", out var images)
                    || images.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (var purpose in PurposePriority)
                {
                    foreach (var image in images.EnumerateArray())
                    {
                        if (image.TryGetProperty("ImagePurpose", out var kind)
                            && kind.ValueKind == JsonValueKind.String
                            && string.Equals(kind.GetString(), purpose, StringComparison.OrdinalIgnoreCase)
                            && image.TryGetProperty("Uri", out var uri)
                            && uri.ValueKind == JsonValueKind.String
                            && Normalize(uri.GetString()) is { } url)
                        {
                            return url;
                        }
                    }
                }
            }
        }
        return null;
    }

    /// <summary>
    /// A catalogue <c>Uri</c> as the app may display it: <c>//host/path</c> becomes
    /// <c>https://host/path</c>, then the display-URI policy decides (host allow-list,
    /// TLS sibling mapping). Null for anything the policy refuses.
    /// </summary>
    public static string? Normalize(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        var candidate = uri.StartsWith("//", StringComparison.Ordinal) ? "https:" + uri : uri;
        return IconUrlPolicy.TryCreateDisplayUri(candidate)?.ToString();
    }
}
