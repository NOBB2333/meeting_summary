using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Isolated zero-rebuild GPU-rendered dual-track (System + Mic) studio audio meter.
/// Supports:
///   - <c>Track = "both"</c> (default): side-by-side SYS + MIC bars (e.g. GlobalRecordingDock)
///   - <c>Track = "sys"</c>: full-width System Output meter row ("输出 [====] -24 dB")
///   - <c>Track = "mic"</c>: full-width Microphone Input meter row ("输入 [====] -18 dB")
/// Paints smooth GPU bars + peak-hold tick via <see cref="DrawingSurfaceElement.InvalidatePaint()"/>
/// and updates dB readouts via fine-grained <see cref="Text.Bind"/> with ZERO <c>Build()</c> rebuilds!
/// </summary>
public sealed partial class DualAudioMeterLeaf : Component
{
    public RecordingEngine Engine { get; set; } = null!;
    public bool Compact { get; set; }
    public string Track { get; set; } = "both";

    protected override bool PropsEqual(Component other) => other is DualAudioMeterLeaf o
        && ReferenceEquals(Engine, o.Engine)
        && Compact == o.Compact
        && string.Equals(Track, o.Track, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (DualAudioMeterLeaf)other;
        Engine = o.Engine;
        Compact = o.Compact;
        Track = o.Track;
    }

    private readonly Ref<Element> _sysSurfaceRef = new();
    private readonly Ref<Element> _micSurfaceRef = new();
    private readonly State<string> _sysDb = new("静音");
    private readonly State<string> _micDb = new("静音");
    private float _sysSmooth;
    private float _micSmooth;
    private float _sysPeakHold;
    private float _micPeakHold;
    private int _tickCount;

    protected override void OnMount()
    {
        Engine.AudioLevelsSampled += OnLevelsSampled;
        OnLevelsSampled(Engine.CurrentSystemLevel, Engine.CurrentMicLevel);
    }

    protected override void OnUnmount()
    {
        Engine.AudioLevelsSampled -= OnLevelsSampled;
    }

    private void OnLevelsSampled(float sysNorm, float micNorm)
    {
        float sIn = Math.Clamp(float.IsFinite(sysNorm) ? sysNorm : 0f, 0f, 1f);
        float mIn = Math.Clamp(float.IsFinite(micNorm) ? micNorm : 0f, 0f, 1f);

        _sysSmooth = sIn >= _sysSmooth ? sIn : _sysSmooth * 0.76f + sIn * 0.24f;
        _micSmooth = mIn >= _micSmooth ? mIn : _micSmooth * 0.76f + mIn * 0.24f;
        if (_sysSmooth < 0.005f) _sysSmooth = 0f;
        if (_micSmooth < 0.005f) _micSmooth = 0f;

        _sysPeakHold = sIn >= _sysPeakHold ? sIn : Math.Max(0f, _sysPeakHold - 0.018f);
        _micPeakHold = mIn >= _micPeakHold ? mIn : Math.Max(0f, _micPeakHold - 0.018f);

        if (Track is "both" or "sys" && _sysSurfaceRef.Current is DrawingSurfaceElement sysDse)
            sysDse.InvalidatePaint();
        if (Track is "both" or "mic" && _micSurfaceRef.Current is DrawingSurfaceElement micDse)
            micDse.InvalidatePaint();

        if (!Compact && (++_tickCount % 2 == 0))
        {
            if (Track is "both" or "sys")
            {
                string sText = FormatDb(_sysSmooth);
                if (_sysDb.Peek() != sText) _sysDb.Value = sText;
            }
            if (Track is "both" or "mic")
            {
                string mText = FormatDb(_micSmooth);
                if (_micDb.Peek() != mText) _micDb.Value = mText;
            }
        }
    }

    private void DrawSysMeter(DrawingSurfacePaintContext ctx)
        => DrawMeterBar(ctx, _sysSmooth, _sysPeakHold, isMic: false);

    private void DrawMicMeter(DrawingSurfacePaintContext ctx)
        => DrawMeterBar(ctx, _micSmooth, _micPeakHold, isMic: true);

    private static void DrawMeterBar(DrawingSurfacePaintContext ctx, float level, float peakHold, bool isMic)
    {
        Rect box = ctx.ContentBox;
        if (box.Width <= 2 || box.Height <= 2) return;

        DrawingContext dc = ctx.DrawingContext;
        float radius = box.Height * 0.5f;

        // Track background
        var trackRect = new RoundRect(box, radius);
        dc.FillRoundRect(in trackRect, Color.FromRgba(128, 140, 160, 56));

        // Subtle studio segment ticks (25%, 50%, 75%)
        Color tickColor = Color.FromRgba(128, 140, 160, 40);
        for (int i = 1; i <= 3; i++)
        {
            float tx = box.Left + box.Width * (i * 0.25f);
            dc.FillRect(new Rect(tx, box.Top + 1f, 1f, Math.Max(1f, box.Height - 2f)), tickColor);
        }

        // Active level fill (emerald for system, cobalt for mic; shifts to amber >72% and crimson >90%)
        if (level > 0.01f)
        {
            float fillW = Math.Max(box.Height, box.Width * Math.Clamp(level, 0f, 1f));
            Color fillColor = level >= 0.90f
                ? Color.FromRgba(239, 68, 68, 245)
                : level >= 0.72f
                    ? Color.FromRgba(245, 158, 11, 240)
                    : isMic
                        ? Color.FromRgba(59, 130, 246, 235)
                        : Color.FromRgba(16, 185, 129, 235);
            var fillRect = new RoundRect(new Rect(box.Left, box.Top, Math.Min(box.Width, fillW), box.Height), radius);
            dc.FillRoundRect(in fillRect, fillColor);
        }

        // Peak-hold indicator needle
        if (peakHold > 0.03f)
        {
            float px = box.Left + Math.Clamp(peakHold, 0f, 1f) * Math.Max(0f, box.Width - 2.5f);
            Color peakColor = peakHold >= 0.90f
                ? Color.FromRgba(239, 68, 68, 255)
                : isMic
                    ? Color.FromRgba(96, 165, 250, 255)
                    : Color.FromRgba(52, 211, 153, 255);
            dc.FillRect(new Rect(px, box.Top, 2.5f, box.Height), peakColor);
        }
    }

    private static string FormatDb(float norm)
    {
        if (norm <= 0.015f) return "静音";
        double peak = norm * norm;
        double db = 20.0 * Math.Log10(Math.Max(peak, 0.0001));
        return $"{db:F0} dB";
    }

    protected override Node Build()
    {
        if (string.Equals(Track, "sys", StringComparison.OrdinalIgnoreCase))
        {
            Text readout = Text.Bind(() => _sysDb.Value);
            readout.Class = "oc-meter-readout";
            return new Div
            {
                Class = "oc-meter-row",
                Children =
                [
                    new Text("输出") { Class = "oc-meter-label" },
                    new DrawingSurface(DrawSysMeter) { Ref = _sysSurfaceRef, Class = "oc-meter-surface-full", ClipToBounds = true },
                    readout
                ]
            };
        }

        if (string.Equals(Track, "mic", StringComparison.OrdinalIgnoreCase))
        {
            Text readout = Text.Bind(() => _micDb.Value);
            readout.Class = "oc-meter-readout";
            return new Div
            {
                Class = "oc-meter-row",
                Children =
                [
                    new Text("输入") { Class = "oc-meter-label" },
                    new DrawingSurface(DrawMicMeter) { Ref = _micSurfaceRef, Class = "oc-meter-surface-full", ClipToBounds = true },
                    readout
                ]
            };
        }

        var sysChildren = new List<Node>
        {
            new Text("SYS") { Class = "oc-meter-label" },
            new DrawingSurface(DrawSysMeter) { Ref = _sysSurfaceRef, Class = "oc-meter-surface-compact", ClipToBounds = true }
        };
        if (!Compact)
        {
            Text readout = Text.Bind(() => _sysDb.Value);
            readout.Class = "oc-meter-readout";
            sysChildren.Add(readout);
        }

        var micChildren = new List<Node>
        {
            new Text("MIC") { Class = "oc-meter-label" },
            new DrawingSurface(DrawMicMeter) { Ref = _micSurfaceRef, Class = "oc-meter-surface-compact", ClipToBounds = true }
        };
        if (!Compact)
        {
            Text readout = Text.Bind(() => _micDb.Value);
            readout.Class = "oc-meter-readout";
            micChildren.Add(readout);
        }

        return new Div
        {
            Class = "oc-row",
            Children =
            [
                new Div { Class = "oc-meter-pair", Children = new NodeList(sysChildren) },
                new Div { Class = "oc-meter-pair", Children = new NodeList(micChildren) }
            ]
        };
    }
}
