namespace OpenCap.App.Shell.Components;

/// <summary>Deterministic 6-speaker OKLCH pill class resolver preserving O(1) StyleSharing.</summary>
public static class SpeakerPalette
{
    public static string PillClass(string? speaker)
    {
        if (string.IsNullOrWhiteSpace(speaker)) return "oc-spk-pill oc-spk-0";
        uint hash = 2166136261u;
        foreach (char c in speaker.Trim())
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return (hash % 6) switch
        {
            0 => "oc-spk-pill oc-spk-0",
            1 => "oc-spk-pill oc-spk-1",
            2 => "oc-spk-pill oc-spk-2",
            3 => "oc-spk-pill oc-spk-3",
            4 => "oc-spk-pill oc-spk-4",
            _ => "oc-spk-pill oc-spk-5"
        };
    }
}
