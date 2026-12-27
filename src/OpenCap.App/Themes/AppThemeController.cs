using AwA.Arc;
using AwA.Arc.Themes.Corners;

namespace OpenCap.App.Shell;

/// <summary>Bridges OpenCap appearance, density, and motion preferences to AwA.Arc 0.3.10's OKLCH theme engine.</summary>
public static class AppThemeController
{
    public const string AccentHex = "#2554D9";
    public static event Action? ThemeChanged;

    public static void ConfigureStartup(ArcThemeBuilder theme, string? preference = null, string? density = null, string? motion = null)
        => theme
            .Appearance(ParseAppearance(preference))
            .Accent(AccentHex)
            .HalfCorners()
            .Compact(string.Equals(density, "compact", StringComparison.OrdinalIgnoreCase))
            .Motion(ParseMotion(motion));

    public static void Apply(string? preference, string? density = null, string? motion = null)
    {
        try
        {
            ArcAppearance appearance = ParseAppearance(preference);
            bool compact = string.Equals(density, "compact", StringComparison.OrdinalIgnoreCase);
            ArcMotionLevel motionLevel = ParseMotion(motion);
            ArcTheme.Apply(t => t
                .Appearance(appearance)
                .Accent(AccentHex)
                .HalfCorners()
                .Compact(compact)
                .Motion(motionLevel));
            ThemeChanged?.Invoke();
        }
        catch (InvalidOperationException)
        {
            // Headless unit tests without ArcTheme.Register() safely ignore theme updates.
        }
    }

    public static void ToggleCurrent() => Apply(IsCurrentlyDark() ? "light" : "dark");

    public static bool IsCurrentlyDark()
    {
        try
        {
            return ArcTheme.Current.Appearance == ArcAppearance.Dark;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static ArcAppearance ParseAppearance(string? theme) => theme?.Trim().ToLowerInvariant() switch
    {
        "dark" => ArcAppearance.Dark,
        "system" => AppHost.Platform?.Get<AwAUI.Platform.IAppearancePreference>()?.PrefersDark == true ? ArcAppearance.Dark : ArcAppearance.Light,
        _ => ArcAppearance.Light
    };

    public static ArcMotionLevel ParseMotion(string? motion) => motion?.Trim().ToLowerInvariant() switch
    {
        "reduced" => ArcMotionLevel.Reduced,
        "off" => ArcMotionLevel.Off,
        _ => AppHost.Platform?.Get<AwAUI.Platform.IReducedMotionPreference>()?.PrefersReducedMotion == true
            ? ArcMotionLevel.Reduced
            : ArcMotionLevel.Full
    };
}
