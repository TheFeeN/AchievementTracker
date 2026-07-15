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
        if (value.Equals("Scarlett", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("Scarlet", StringComparison.OrdinalIgnoreCase))
            return "Console";
        if (value.Equals("WindowsOneCore", StringComparison.OrdinalIgnoreCase))
            return "PC";

        return value;
    }
}
