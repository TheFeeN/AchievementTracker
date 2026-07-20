using System.Reflection;

namespace AchievementTracker.Core.Services;

/// <summary>
/// Shared User-Agent value for every outbound client (audit L-02): a stable product token
/// with the running application's version, derived rather than hard-coded so it cannot
/// drift from the real version, and never carrying account data.
/// </summary>
public static class AppUserAgent
{
    public static string Value { get; } = Build();

    private static string Build()
    {
        var version = (Assembly.GetEntryAssembly() ?? typeof(AppUserAgent).Assembly)
            .GetName().Version;
        var text = version is null
            ? "0.0"
            : version.Build < 0
                ? $"{version.Major}.{version.Minor}"
                : $"{version.Major}.{version.Minor}.{version.Build}";
        return $"AchievementTracker/{text}";
    }
}
