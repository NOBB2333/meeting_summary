using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// GPU-rendered scrolling dual-track live waveform strip (SYS emerald-teal + MIC cobalt)
/// for the 64px Audio-Only telemetry bar. Repaints via <see cref="DrawingSurfaceElement.InvalidatePaint()"/>
/// with ZERO <c>Build()</c> rebuilds!
/// </summary>
public sealed partial class AudioTelemetryWaveformLeaf : Component
{
    private const int BarCapacity = 96;

    public RecordingEngine Engine { get; set; } = null!;
    public bool IsDark { get; set; }

    protected override bool PropsEqual(Component other) => other is AudioTelemetryWaveformLeaf o
        && ReferenceEquals(Engine, o.Engine)
        && IsDark == o.IsDark;

    protected override void AdoptProps(Component other)
    {
        var o = (AudioTelemetryWaveformLeaf)other;
        Engine = o.Engine;
        IsDark = o.IsDark;
    }

    private readonly Ref<Element> _surfaceRef = new();
    private readonly float[] _sysRing = new float[BarCapacity];
    private readonly float[] _micRing = new float[BarCapacity];
    private int _writeIndex;

    protected override void OnMount()
    {
        Engine.AudioLevelsSampled += OnLevelsSampled;
    }

    protected override void OnUnmount()
    {
        Engine.AudioLevelsSampled -= OnLevelsSampled;
    }

    private void OnLevelsSampled(float sysNorm, float micNorm)
    {
        _sysRing[_writeIndex] = Math.Clamp(sysNorm, 0f, 1f);
        _micRing[_writeIndex] = Math.Clamp(micNorm, 0f, 1f);
        _writeIndex = (_writeIndex + 1) % BarCapacity;
        if (_surfaceRef.Current is DrawingSurfaceElement dse)
            dse.InvalidatePaint();
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width <= 4 || box.Height <= 4) return;

        DrawingContext dc = ctx.DrawingContext;
        float midY = box.Top + box.Height * 0.5f;

        Color dividerColor = IsDark
            ? Color.FromRgba(148, 163, 184, 55)
            : Color.FromRgba(100, 116, 139, 50);
        Color sysColor = IsDark
            ? Color.FromRgba(52, 211, 153, 225)
            : Color.FromRgba(16, 163, 127, 220);
        Color micColor = IsDark
            ? Color.FromRgba(96, 165, 250, 225)
            : Color.FromRgba(37, 84, 217, 220);

        dc.FillRect(new Rect(box.Left, midY - 0.5f, box.Width, 1f), dividerColor);

        float slotW = box.Width / BarCapacity;
        float barW = Math.Max(1.5f, slotW - 1.5f);
        float maxHalfH = Math.Max(2f, box.Height * 0.44f);

        for (int i = 0; i < BarCapacity; i++)
        {
            int idx = (_writeIndex + i) % BarCapacity;
            float x = box.Left + i * slotW + (slotW - barW) * 0.5f;

            float sysH = Math.Max(1.5f, _sysRing[idx] * maxHalfH);
            var sysRect = new RoundRect(new Rect(x, midY - sysH - 1f, barW, sysH), 1f);
            dc.FillRoundRect(in sysRect, sysColor);

            float micH = Math.Max(1.5f, _micRing[idx] * maxHalfH);
            var micRect = new RoundRect(new Rect(x, midY + 1f, barW, micH), 1f);
            dc.FillRoundRect(in micRect, micColor);
        }
    }

    protected override Node Build()
    {
        return new DrawingSurface(OnDraw)
        {
            Ref = _surfaceRef,
            Class = "oc-telemetry-wave",
            ClipToBounds = true
        };
    }
}
