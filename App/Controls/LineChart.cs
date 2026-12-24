using System.Globalization;
using System.Windows;
using System.Windows.Media;
using RigQueue.Core.Queue;

namespace RigQueue.Controls;

public sealed record ChartSeries(string Name, string Brush, IReadOnlyList<double> Values);

/// <summary>A scrolling time graph. Under the plot it can show which jobs were running, on the same time axis.</summary>
public sealed class LineChart : FrameworkElement
{
    const double RowHeight = 20;
    static readonly Typeface Face = new("Segoe UI Variable Text, Segoe UI");

    IReadOnlyList<DateTime> _times = [];
    IReadOnlyList<ChartSeries> _series = [];
    IReadOnlyList<JobSpan>? _jobs;
    DateTime _now = DateTime.Now;
    TimeSpan _span = TimeSpan.FromMinutes(1);
    double? _fixedMax;
    Func<double, string> _format = v => $"{v:0}";
    double? _hover;

    /// <summary>What to write at both ends of the time axis, when it doesn't end now.</summary>
    public (string From, string To)? Ends { get; set; }

    /// <summary>Small graphs have no labels, axis or hover.</summary>
    public bool Compact { get; set; }

    public LineChart()
    {
        ClipToBounds = true;
        MouseMove += (_, e) => { if (!Compact) { _hover = e.GetPosition(this).X; InvalidateVisual(); } };
        MouseLeave += (_, _) => { _hover = null; InvalidateVisual(); };
        Loaded += (_, _) => Theme.Changed += InvalidateVisual;
        Unloaded += (_, _) => Theme.Changed -= InvalidateVisual;
    }

    public void Show(IReadOnlyList<DateTime> times, TimeSpan span, IReadOnlyList<ChartSeries> series, double? max, Func<double, string> format, IReadOnlyList<JobSpan>? jobs = null)
    {
        (_times, _span, _series, _fixedMax, _format, _jobs) = (times, span, series, max, format, jobs);
        _now = times.Count > 0 ? times[^1] : DateTime.Now;
        InvalidateVisual();
    }

    static double NiceMax(double v)
    {
        if (v <= 1024) return 1024;
        // Steps of 1, 2 and 5, counted in 1024s because these are byte rates.
        var unit = Math.Pow(1024, Math.Floor(Math.Log(v, 1024)));
        foreach (var step in new double[] { 1, 2, 5, 10, 20, 50, 100, 200, 500, 1024 }) if (v / unit <= step) return step * unit;
        return v;
    }

    FormattedText Text(string s, double size, string brush, double maxWidth = 0)
    {
        var t = new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Face, size, Theme.Brush(brush), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (maxWidth > 0) { t.MaxTextWidth = maxWidth; t.MaxLineCount = 1; t.Trimming = TextTrimming.CharacterEllipsis; }
        return t;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 10 || h < 10) return;
        var round = Compact ? 3 : 6;
        dc.DrawRoundedRectangle(Theme.Brush("Chart"), null, new Rect(0, 0, w, h), round, round);

        var rows = _jobs is null ? [] : PackJobs();
        var jobArea = rows.Count == 0 ? 0 : rows.Count * RowHeight + 6;
        double top = Compact ? 2 : 24, bottom = h - (Compact ? 1 : 22) - jobArea, height = bottom - top;
        if (height < 8) return;
        var max = _fixedMax ?? NiceMax(_series.SelectMany(s => s.Values).DefaultIfEmpty(0).Max());
        double X(DateTime t) => w * (1 - (_now - t) / _span);
        double Y(double v) => bottom - height * Math.Clamp(v / max, 0, 1);

        if (!Compact) DrawAxes(dc, w, h, top, height, max);

        foreach (var s in _series)
        {
            var count = Math.Min(s.Values.Count, _times.Count);
            if (count < 2) continue;
            var color = Theme.Color(s.Brush);
            StreamGeometry line = new(), area = new();
            using (var l = line.Open())
            using (var a = area.Open())
            {
                Point P(int i) => new(X(_times[i]), Y(s.Values[i]));
                l.BeginFigure(P(0), false, false);
                a.BeginFigure(new Point(P(0).X, bottom), true, true);
                a.LineTo(P(0), false, false);
                for (var i = 1; i < count; i++) { l.LineTo(P(i), true, true); a.LineTo(P(i), false, false); }
                a.LineTo(new Point(P(count - 1).X, bottom), false, false);
            }
            dc.DrawGeometry(new SolidColorBrush(color) { Opacity = _series.Count > 1 ? 0.06 : 0.12 }, null, area);
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), Compact ? 1.25 : 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, line);
        }

        JobSpan? hoveredJob = null;
        for (var r = 0; r < rows.Count; r++)
            foreach (var job in rows[r])
            {
                double x1 = Math.Max(0, X(job.Start)), x2 = Math.Max(x1 + 3, Math.Min(w, X(job.End ?? _now)) - 1), y = bottom + 6 + r * RowHeight;
                var rect = new Rect(x1, y, x2 - x1, RowHeight - 3);
                dc.DrawRoundedRectangle(Theme.Brush("Block"), null, rect, 4, 4);
                var failed = job.State is JobState.Failed or JobState.TimedOut;
                if (rect.Width > 44) dc.DrawText(Text(failed ? $"{job.Name} (failed)" : job.Name, 11, "Ink", rect.Width - 12), new Point(x1 + 6, y + 1));
                if (_hover >= x1 && _hover <= x2) hoveredJob ??= job;
            }

        if (!Compact && _hover is { } hover && _times.Count > 0) DrawHover(dc, hover, w, top, bottom, X, Y, hoveredJob);
    }

    void DrawAxes(DrawingContext dc, double w, double h, double top, double height, double max)
    {
        var grid = new Pen(Theme.Brush("Grid"), 1);
        for (var i = 0; i <= 4; i++)
        {
            var y = Math.Round(top + height * i / 4) + 0.5;
            dc.DrawLine(grid, new Point(0, y), new Point(w, y));
        }
        dc.DrawText(Text(_format(max), 11, "InkDim"), new Point(8, 5));
        dc.DrawText(Text(Ends?.From ?? (_span.TotalMinutes > 1 ? $"{_span.TotalMinutes:0} minutes ago" : "1 minute ago"), 11, "InkDim"), new Point(8, h - 18));
        var now = Text(Ends?.To ?? "Now", 11, "InkDim");
        dc.DrawText(now, new Point(w - now.Width - 8, h - 18));
        if (_series.Count < 2) return; // one line is named by the heading above the graph
        var x = w - 8;
        foreach (var s in _series.Reverse())
        {
            var name = Text(s.Name, 11, "InkDim");
            x -= name.Width;
            dc.DrawText(name, new Point(x, 5));
            x -= 16;
            dc.DrawLine(new Pen(Theme.Brush(s.Brush), 2), new Point(x, 12), new Point(x + 11, 12));
            x -= 14;
        }
    }

    void DrawHover(DrawingContext dc, double hover, double w, double top, double bottom, Func<DateTime, double> X, Func<double, double> Y, JobSpan? job)
    {
        var nearest = 0;
        for (var i = 1; i < _times.Count; i++) if (Math.Abs(X(_times[i]) - hover) < Math.Abs(X(_times[nearest]) - hover)) nearest = i;
        var x = X(_times[nearest]);
        dc.DrawLine(new Pen(Theme.Brush("InkDim"), 1), new Point(x, top), new Point(x, bottom));
        var lines = new List<FormattedText> { Text(_times[nearest].ToString("T"), 11, "InkDim") };
        foreach (var s in _series)
        {
            if (nearest >= s.Values.Count) continue;
            dc.DrawEllipse(Theme.Brush(s.Brush), new Pen(Theme.Brush("Chart"), 2), new Point(x, Y(s.Values[nearest])), 5, 5);
            lines.Add(Text(_series.Count > 1 ? $"{s.Name} {_format(s.Values[nearest])}" : _format(s.Values[nearest]), 13, "Ink"));
        }
        if (job is not null) lines.Add(Text("Job: " + job.Name, 11, "Ink", 220));
        double tw = lines.Max(l => l.Width) + 20, th = lines.Sum(l => l.Height) + 12, tx = x + 12 + tw > w ? x - 12 - tw : x + 12;
        dc.DrawRoundedRectangle(Theme.Brush("Panel"), new Pen(Theme.Brush("Line"), 1), new Rect(tx, top + 6, tw, th), 4, 4);
        var y = top + 12;
        foreach (var l in lines) { dc.DrawText(l, new Point(tx + 10, y)); y += l.Height; }
    }

    /// <summary>Puts jobs that overlap on separate rows, at most three.</summary>
    List<List<JobSpan>> PackJobs()
    {
        var rows = new List<List<JobSpan>>();
        foreach (var job in _jobs!.Where(j => (j.End ?? _now) > _now - _span && j.Start <= _now).OrderBy(j => j.Start))
        {
            var row = rows.Find(r => (r[^1].End ?? DateTime.MaxValue) <= job.Start);
            if (row is not null) row.Add(job);
            else if (rows.Count < 3) rows.Add([job]);
        }
        return rows;
    }
}
