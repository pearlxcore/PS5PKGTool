using DarkUI.Config;

namespace PS5PKGTool.Forms;

/// <summary>State of one step in a <see cref="TaskStepStrip"/>.</summary>
internal enum TaskStepState
{
    Pending,
    Current,
    Done,
    Failed,
    Stopped
}

/// <summary>
/// A one-line, owner-drawn list of a task's steps, for example
/// "✓ Read source  ›  ● Inner image  ›  ○ NAPS  ›  ○ Outer PFS". Finished steps get a check,
/// the active step is bold, and the step a task failed or was cancelled at is marked. When the
/// full list does not fit, it collapses to "Step 2 of 6  ›  ● Inner image  ›  next: NAPS".
/// Colors are read from the theme at paint time so the strip follows theme changes.
/// </summary>
internal sealed class TaskStepStrip : Control
{
    private static readonly Color DoneGlyph = Color.FromArgb(120, 200, 130);
    private static readonly Color CurrentGlyph = Color.FromArgb(110, 170, 235);
    private static readonly Color FailedColor = Color.FromArgb(240, 110, 110);
    private static readonly Color StoppedColor = Color.FromArgb(230, 180, 80);
    private const string Separator = "  ›  ";

    private IReadOnlyList<string> _steps = [];
    private int _index = -1;
    private TaskStepState _indexState = TaskStepState.Current;
    private Font? _boldFont;

    public TaskStepStrip()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    /// <summary>
    /// Shows <paramref name="steps"/> with every step before <paramref name="index"/> done, the step
    /// at <paramref name="index"/> in <paramref name="state"/>, and the rest pending. An index at or
    /// past the end marks every step done; a negative index marks every step pending.
    /// </summary>
    public void SetSteps(IReadOnlyList<string> steps, int index, TaskStepState state)
    {
        bool same = index == _index && state == _indexState && steps.Count == _steps.Count &&
                    steps.SequenceEqual(_steps, StringComparer.Ordinal);
        if (same) return;
        _steps = steps.ToArray();
        _index = index;
        _indexState = state;
        AccessibleDescription = string.Join(", ", _steps.Select((name, i) => $"{name}: {StateOf(i)}"));
        Invalidate();
    }

    public void Clear() => SetSteps([], -1, TaskStepState.Pending);

    private TaskStepState StateOf(int i) =>
        _index >= _steps.Count ? TaskStepState.Done
        : i < _index ? TaskStepState.Done
        : i == _index ? _indexState
        : TaskStepState.Pending;

    protected override void OnFontChanged(EventArgs e)
    {
        _boldFont?.Dispose();
        _boldFont = null;
        base.OnFontChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _boldFont?.Dispose();
        base.Dispose(disposing);
    }

    private Font BoldFont => _boldFont ??= new Font(Font, FontStyle.Bold);

    protected override void OnPaint(PaintEventArgs e)
    {
        Color back = Parent?.BackColor ?? BackColor;
        using (var brush = new SolidBrush(back)) e.Graphics.FillRectangle(brush, ClientRectangle);
        if (_steps.Count == 0) return;

        Color text = Colors.LightText;
        Color dim = Blend(text, back, 0.45);
        var segments = BuildSegments(text, dim);
        if (Measure(e.Graphics, segments) > ClientSize.Width - 4)
            segments = BuildCompactSegments(text, dim);

        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        int x = 0;
        foreach (Segment segment in segments)
        {
            Font font = segment.Bold ? BoldFont : Font;
            Size size = TextRenderer.MeasureText(e.Graphics, segment.Text, font, Size.Empty, flags);
            var bounds = new Rectangle(x, 0, Math.Max(0, ClientSize.Width - x), ClientSize.Height);
            TextRenderer.DrawText(e.Graphics, segment.Text, font, bounds, segment.Color,
                flags | TextFormatFlags.EndEllipsis);
            x += size.Width;
            if (x >= ClientSize.Width) break;
        }
    }

    private List<Segment> BuildSegments(Color text, Color dim)
    {
        var segments = new List<Segment>();
        for (int i = 0; i < _steps.Count; i++)
        {
            if (i > 0) segments.Add(new Segment(Separator, dim, false));
            AddStep(segments, i, _steps[i], text, dim);
        }
        return segments;
    }

    /// <summary>"Step 2 of 6  ›  ● Inner image  ›  next: NAPS" when the full list does not fit.</summary>
    private List<Segment> BuildCompactSegments(Color text, Color dim)
    {
        var segments = new List<Segment>();
        if (_index >= _steps.Count)
        {
            segments.Add(new Segment("✓ ", DoneGlyph, false));
            segments.Add(new Segment($"All {_steps.Count} steps done", text, false));
            return segments;
        }
        int focus = Math.Max(0, _index);
        segments.Add(new Segment($"Step {focus + 1} of {_steps.Count}", dim, false));
        segments.Add(new Segment(Separator, dim, false));
        AddStep(segments, focus, _steps[focus], text, dim);
        if (focus + 1 < _steps.Count && StateOf(focus) is TaskStepState.Current or TaskStepState.Pending)
        {
            segments.Add(new Segment(Separator, dim, false));
            segments.Add(new Segment("next: " + _steps[focus + 1], dim, false));
        }
        return segments;
    }

    private void AddStep(List<Segment> segments, int i, string name, Color text, Color dim)
    {
        switch (StateOf(i))
        {
            case TaskStepState.Done:
                segments.Add(new Segment("✓ ", DoneGlyph, false));
                segments.Add(new Segment(name, text, false));
                break;
            case TaskStepState.Current:
                segments.Add(new Segment("● ", CurrentGlyph, false));
                segments.Add(new Segment(name, text, true));
                break;
            case TaskStepState.Failed:
                segments.Add(new Segment("✕ ", FailedColor, false));
                segments.Add(new Segment(name, FailedColor, true));
                break;
            case TaskStepState.Stopped:
                segments.Add(new Segment("■ ", StoppedColor, false));
                segments.Add(new Segment(name, StoppedColor, true));
                break;
            default:
                segments.Add(new Segment("○ ", dim, false));
                segments.Add(new Segment(name, dim, false));
                break;
        }
    }

    private int Measure(Graphics graphics, List<Segment> segments)
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        int width = 0;
        foreach (Segment segment in segments)
            width += TextRenderer.MeasureText(graphics, segment.Text, segment.Bold ? BoldFont : Font, Size.Empty, flags).Width;
        return width;
    }

    private static Color Blend(Color from, Color to, double amount) => Color.FromArgb(
        (int)Math.Round(from.R + (to.R - from.R) * amount),
        (int)Math.Round(from.G + (to.G - from.G) * amount),
        (int)Math.Round(from.B + (to.B - from.B) * amount));

    private readonly record struct Segment(string Text, Color Color, bool Bold);
}
