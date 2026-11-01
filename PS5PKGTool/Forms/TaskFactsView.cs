using DarkUI.Config;

namespace PS5PKGTool.Forms;

/// <summary>One labelled fact in a <see cref="TaskFactsView"/>.</summary>
/// <param name="Label">Short dimmed label, e.g. "Source".</param>
/// <param name="Value">The value shown after the label.</param>
/// <param name="OpenPath">When set, the value is a link that opens this file or folder.</param>
/// <param name="Tooltip">Optional hover text; paths default to the full path.</param>
internal sealed record TaskFact(string Label, string Value, string? OpenPath = null, string? Tooltip = null);

/// <summary>
/// The task's fixed facts laid out as two columns of "Label  value" rows, for example
/// <code>
/// Source     M:\PS5\Dumps\Bendy [PPSA27616]          Task      Build package · dump folder → FPKG
/// Output     M:\PS5\Dumps\Bendy [PPSA27616].pkg      Builder   LibProsperoPkg 1.2.0
/// Working    M:\temp                                 Started   00:14:52 · attempt 3
/// </code>
/// Long paths are shortened in the middle so the file name stays visible; the full value is in the
/// tooltip. Values with an <see cref="TaskFact.OpenPath"/> are underlined on hover and raise
/// <see cref="OpenRequested"/> when clicked. Colors come from the theme at paint time.
/// </summary>
internal sealed class TaskFactsView : Control
{
    private const int RowHeight = 18;
    private const int LabelGap = 10;
    private const int ColumnGap = 24;
    private const TextFormatFlags MeasureFlags =
        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

    private IReadOnlyList<TaskFact> _left = [];
    private IReadOnlyList<TaskFact> _right = [];
    private readonly List<(Rectangle Bounds, TaskFact Fact)> _hits = [];
    private readonly ToolTip _toolTip = new() { InitialDelay = 400, ReshowDelay = 100 };
    private TaskFact? _hover;
    private TaskFact? _tipFact;
    private Font? _underlineFont;

    public TaskFactsView()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
    }

    /// <summary>Raised with <see cref="TaskFact.OpenPath"/> when a linked value is clicked.</summary>
    public event EventHandler<string>? OpenRequested;

    /// <summary>The height needed to show <paramref name="rows"/> fact rows.</summary>
    public static int HeightFor(int rows) => rows * RowHeight;

    public void SetFacts(IReadOnlyList<TaskFact> left, IReadOnlyList<TaskFact> right)
    {
        if (left.SequenceEqual(_left) && right.SequenceEqual(_right)) return;
        _left = left.ToArray();
        _right = right.ToArray();
        _hover = null;
        _tipFact = null;
        AccessibleDescription = string.Join("; ", _left.Concat(_right).Select(f => f.Label + ": " + f.Value));
        Invalidate();
    }

    public void Clear() => SetFacts([], []);

    private Font UnderlineFont => _underlineFont ??= new Font(Font, FontStyle.Underline);

    protected override void OnFontChanged(EventArgs e)
    {
        _underlineFont?.Dispose();
        _underlineFont = null;
        base.OnFontChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _underlineFont?.Dispose();
            _toolTip.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Color back = Parent?.BackColor ?? BackColor;
        using (var brush = new SolidBrush(back)) e.Graphics.FillRectangle(brush, ClientRectangle);
        _hits.Clear();
        if (_left.Count == 0 && _right.Count == 0) return;

        Color text = Colors.LightText;
        Color dim = Color.FromArgb(
            (text.R + back.R) / 2, (text.G + back.G) / 2, (text.B + back.B) / 2);

        // Left column gets 55% (paths), right column the rest; a lone column takes the full width.
        int width = ClientSize.Width;
        int leftWidth = _right.Count == 0 ? width : (int)(width * 0.55);
        PaintColumn(e.Graphics, _left, 0, leftWidth - ColumnGap, text, dim);
        if (_right.Count > 0) PaintColumn(e.Graphics, _right, leftWidth, width - leftWidth, text, dim);
    }

    private void PaintColumn(Graphics graphics, IReadOnlyList<TaskFact> facts, int x, int width,
        Color text, Color dim)
    {
        if (facts.Count == 0 || width <= 0) return;
        int labelWidth = facts.Max(f => TextRenderer.MeasureText(graphics, f.Label, Font, Size.Empty, MeasureFlags).Width);
        int valueX = x + labelWidth + LabelGap;
        int valueWidth = Math.Max(0, x + width - valueX);

        for (int i = 0; i < facts.Count; i++)
        {
            TaskFact fact = facts[i];
            int y = i * RowHeight;
            if (y + RowHeight > ClientSize.Height + 2) break;
            var labelBounds = new Rectangle(x, y, labelWidth, RowHeight);
            TextRenderer.DrawText(graphics, fact.Label, Font, labelBounds, dim,
                MeasureFlags | TextFormatFlags.VerticalCenter);

            bool link = fact.OpenPath is not null;
            bool hovered = link && ReferenceEquals(fact, _hover);
            TextFormatFlags flags = MeasureFlags | TextFormatFlags.VerticalCenter |
                (link ? TextFormatFlags.PathEllipsis : TextFormatFlags.EndEllipsis);
            Font font = hovered ? UnderlineFont : Font;
            var valueBounds = new Rectangle(valueX, y, valueWidth, RowHeight);
            TextRenderer.DrawText(graphics, fact.Value, font, valueBounds, text, flags);

            int drawn = Math.Min(valueWidth,
                TextRenderer.MeasureText(graphics, fact.Value, font, Size.Empty, MeasureFlags).Width);
            _hits.Add((new Rectangle(valueX, y, Math.Max(drawn, 1), RowHeight), fact));
        }
    }

    private TaskFact? FactAt(Point point)
    {
        foreach ((Rectangle bounds, TaskFact fact) in _hits)
            if (bounds.Contains(point)) return fact;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        TaskFact? fact = FactAt(e.Location);
        TaskFact? linked = fact?.OpenPath is not null ? fact : null;
        Cursor = linked is not null ? Cursors.Hand : Cursors.Default;
        if (!ReferenceEquals(linked, _hover))
        {
            _hover = linked;
            Invalidate();
        }
        if (!ReferenceEquals(fact, _tipFact))
        {
            _tipFact = fact;
            string tip = fact is null ? string.Empty
                : fact.Tooltip ?? (fact.OpenPath is not null ? fact.Value + "\nClick to open in Explorer" : fact.Value);
            _toolTip.SetToolTip(this, tip);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover is not null)
        {
            _hover = null;
            Invalidate();
        }
        Cursor = Cursors.Default;
        _tipFact = null;
        _toolTip.SetToolTip(this, string.Empty);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && FactAt(e.Location) is { OpenPath: { } path })
            OpenRequested?.Invoke(this, path);
    }
}
