namespace AchievementTracker.Core.Xbox;

/// <summary>
/// Converts OpenXBL device identifiers into owner-facing presence labels without
/// changing the normalized API model or discarding unknown future values.
/// </summary>
public static class XboxPresenceDeviceLabel
{
    public static string? Format(string? deviceType)
    {
        if (string.IsNullOrWhiteSpace(deviceType)) return null;

        var value = deviceType.Trim();
        // "Scarlett" is the Series-generation codename. The owner (25 July 2026)
        // chose the concrete "Xbox Series X" over the earlier generic "Console":
        // other consoles already read literally (an Xbox 360 reports "Xbox360"),
        // and the one Scarlett-class device on this account is his Series X.
        if (value.Equals("Scarlett", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Scarlet", StringComparison.OrdinalIgnoreCase))
            return "Xbox Series X";
        if (value.Equals("WindowsOneCore", StringComparison.OrdinalIgnoreCase))
            return "PC";

        return value;
    }
}
