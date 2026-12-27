using AwAUI;
using AwAUI.Graphics;
using AwAUI.Media;
using AwAUI.UI;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Interactive GPU waveform timeline displaying real <c>FfmpegCli.ExtractWaveformAsync</c> PCM peaks,
/// deleted/cut segment bands, A-B loop region highlight, live playhead synced to <see cref="MediaController"/>
/// with ZERO parent rebuilds, and pointer-captured click/drag seeking.
/// </summary>
public sealed partial class InteractiveWaveformLeaf : Component
{
    public MediaController? Media { get; set; }
    public float[] Peaks { get; set; } = [];
    public double DurationSeconds { get; set; }
    public IReadOnlyList<(long StartMs, long EndMs)> DeletedRanges { get; set; } = [];
    public double? LoopStartSeconds { get; set; }
    public double? LoopEndSeconds { get; set; }
    public bool IsDark { get; set; }
    public int Revision { get; set; }
    public Action<double>? OnSeek { get; set; }

    protected override bool PropsEqual(Component other) => other is InteractiveWaveformLeaf o
        && ReferenceEquals(Media, o.Media)
        && ReferenceEquals(Peaks, o.Peaks)
        && DurationSeconds == o.DurationSeconds
        && ReferenceEquals(DeletedRanges, o.DeletedRanges)
        && LoopStartSeconds == o.LoopStartSeconds
        && LoopEndSeconds == o.LoopEndSeconds
        && IsDark == o.IsDark
        && Revision == o.Revision;

    protected override void AdoptProps(Component other)
    {
        var o = (InteractiveWaveformLeaf)other;
        Media = o.Media;
        Peaks = o.Peaks;
        DurationSeconds = o.DurationSeconds;
        DeletedRanges = o.DeletedRanges;
        LoopStartSeconds = o.LoopStartSeconds;
        LoopEndSeconds = o.LoopEndSeconds;
        IsDark = o.IsDark;
        Revision = o.Revision;
        OnSeek = o.OnSeek;
        SyncSubscription();
    }

    private readonly Ref<Element> _surfaceRef = new();
    private MediaController? _subscribedMedia;
    private double _positionSeconds;
    private bool _dragging;

    protected override void OnMount() => SyncSubscription();

    protected override void OnUnmount()
    {
        if (_subscribedMedia is not null)
        {
            _subscribedMedia.PositionChanged -= OnMediaPositionChanged;
            _subscribedMedia = null;
        }
    }

    private void SyncSubscription()
    {
        if (ReferenceEquals(_subscribedMedia, Media)) return;
        if (_subscribedMedia is not null)
            _subscribedMedia.PositionChanged -= OnMediaPositionChanged;
        _subscribedMedia = Media;
        if (_subscribedMedia is not null)
        {
            _positionSeconds = _subscribedMedia.Position.TotalSeconds;
            _subscribedMedia.PositionChanged += OnMediaPositionChanged;
        }
    }

    private void OnMediaPositionChanged(MediaPositionChangedEventArgs e)
    {
        if (_dragging) return;
        _positionSeconds = e.Position.TotalSeconds;
        UiDispatcher.Post(() =>
        {
            if (_surfaceRef.Current is DrawingSurfaceElement dse)
                dse.InvalidatePaint();
        });
    }

    private void SeekFromPointer(PointerEvent e)
    {
        if (_surfaceRef.Current is not { } el) return;
        double dur = EffectiveDurationSeconds();
        if (dur <= 0.05) return;

        Rect bounds = el.GetBoundingClientRect();
        if (bounds.Width <= 2f) return;

        double ratio = Math.Clamp((e.Position.X - bounds.Left) / bounds.Width, 0.0, 1.0);
        double targetSec = ratio * dur;
        _positionSeconds = targetSec;
        if (el is DrawingSurfaceElement dse) dse.InvalidatePaint();
        OnSeek?.Invoke(targetSec);
    }

    private double EffectiveDurationSeconds()
    {
        double mediaDur = Media?.Duration.TotalSeconds ?? 0;
        return Math.Max(mediaDur, DurationSeconds);
    }

    private void OnDraw(DrawingSurfacePaintContext ctx)
    {
        Rect box = ctx.ContentBox;
        if (box.Width <= 4 || box.Height <= 4) return;

        DrawingContext dc = ctx.DrawingContext;
        double dur = EffectiveDurationSeconds();
        double posRatio = dur > 0.05 ? Math.Clamp(_positionSeconds / dur, 0.0, 1.0) : 0.0;

        // 1. Deleted / text-cut shaded bands
        if (dur > 0.05 && DeletedRanges.Count > 0)
        {
            Color cutBand = IsDark
                ? Color.FromRgba(239, 68, 68, 52)
                : Color.FromRgba(220, 38, 38, 38);
            foreach ((long sMs, long eMs) in DeletedRanges)
            {
                float x0 = box.Left + (float)Math.Clamp(sMs / 1000.0 / dur, 0, 1) * box.Width;
                float x1 = box.Left + (float)Math.Clamp(eMs / 1000.0 / dur, 0, 1) * box.Width;
                if (x1 > x0 + 0.5f)
                    dc.FillRect(new Rect(x0, box.Top, x1 - x0, box.Height), cutBand);
            }
        }

        // 2. A-B loop highlight region
        if (dur > 0.05 && LoopStartSeconds is { } ls && LoopEndSeconds is { } le && le > ls)
        {
            float lx0 = box.Left + (float)Math.Clamp(ls / dur, 0, 1) * box.Width;
            float lx1 = box.Left + (float)Math.Clamp(le / dur, 0, 1) * box.Width;
            Color loopFill = IsDark
                ? Color.FromRgba(56, 189, 248, 42)
                : Color.FromRgba(37, 84, 217, 32);
            dc.FillRect(new Rect(lx0, box.Top, Math.Max(2f, lx1 - lx0), box.Height), loopFill);
        }

        // 3. Waveform bars (played accent vs unplayed neutral)
        Color playedColor = IsDark
            ? Color.FromRgba(96, 165, 250, 235)
            : Color.FromRgba(37, 84, 217, 225);
        Color unplayedColor = IsDark
            ? Color.FromRgba(148, 163, 184, 110)
            : Color.FromRgba(148, 163, 184, 145);

        float[] peaks = Peaks;
        if (peaks.Length > 0)
        {
            int count = peaks.Length;
            float slotW = box.Width / count;
            float barW = Math.Max(1.5f, slotW - 1.2f);
            float midY = box.Top + box.Height * 0.5f;
            float maxH = Math.Max(4f, box.Height - 8f);

            for (int i = 0; i < count; i++)
            {
                float normX = (i + 0.5f) / count;
                float h = Math.Max(2.5f, Math.Clamp(peaks[i], 0f, 1f) * maxH);
                float x = box.Left + i * slotW + (slotW - barW) * 0.5f;
                var rr = new RoundRect(new Rect(x, midY - h * 0.5f, barW, h), 1f);
                dc.FillRoundRect(in rr, normX <= posRatio ? playedColor : unplayedColor);
            }
        }
        else
        {
            // Clean hairline track while peaks load or if FFmpeg is unavailable
            float midY = box.Top + box.Height * 0.5f;
            dc.FillRect(new Rect(box.Left + 4, midY - 1.5f, Math.Max(0, box.Width - 8), 3f), unplayedColor);
            if (posRatio > 0)
                dc.FillRect(new Rect(box.Left + 4, midY - 1.5f, (float)((box.Width - 8) * posRatio), 3f), playedColor);
        }

        // 4. Playhead needle
        float px = box.Left + (float)(posRatio * box.Width);
        Color needleColor = IsDark
            ? Color.FromRgba(248, 113, 113, 255)
            : Color.FromRgba(220, 38, 38, 245);
        dc.FillRect(new Rect(Math.Clamp(px - 1f, box.Left, box.Right - 2f), box.Top, 2f, box.Height), needleColor);
    }

    protected override Node Build()
    {
        SyncSubscription();
        return new DrawingSurface(OnDraw)
        {
            Ref = _surfaceRef,
            Class = "oc-waveform-canvas",
            ClipToBounds = true,
            PaintVersion = Revision ^ Peaks.Length ^ DeletedRanges.Count,
            OnPointerDown = e =>
            {
                if (_surfaceRef.Current is { } el)
                {
                    _dragging = true;
                    el.SetPointerCapture(e.PointerId);
                    SeekFromPointer(e);
                }
            },
            OnPointerMove = e =>
            {
                if (_dragging) SeekFromPointer(e);
            },
            OnPointerUp = e =>
            {
                if (_dragging)
                {
                    _dragging = false;
                    _surfaceRef.Current?.ReleasePointerCapture(e.PointerId);
                    SeekFromPointer(e);
                }
            },
            OnPointerCancel = e =>
            {
                _dragging = false;
                _surfaceRef.Current?.ReleasePointerCapture(e.PointerId);
            }
        };
    }
}
