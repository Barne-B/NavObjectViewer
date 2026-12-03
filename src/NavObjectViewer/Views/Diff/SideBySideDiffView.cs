using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using NavObjectViewer.Core.Compare;

namespace NavObjectViewer.Views.Diff;

/// <summary>
/// Two synchronized read-only editors showing a <see cref="SideBySide"/> diff: aligned rows,
/// diff backgrounds, each side's real line numbers, a change bar in the gutter and
/// next/previous-difference navigation.
/// </summary>
public sealed class SideBySideDiffView : Grid
{
    public static readonly DependencyProperty DiffProperty = DependencyProperty.Register(
        nameof(Diff), typeof(SideBySide), typeof(SideBySideDiffView),
        new PropertyMetadata(null, (d, _) => ((SideBySideDiffView)d).Render()));

    private readonly Pane _left;
    private readonly Pane _right;
    private List<int> _hunks = [];
    private int _currentHunk = -1;
    private bool _syncing;
    private int _jumps;

    public SideBySideDiffView()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _left = new Pane(this, isLeft: true);
        _right = new Pane(this, isLeft: false);
        Children.Add(_left.Editor);
        var divider = new Border();
        divider.SetResourceReference(Border.BackgroundProperty, "Line");
        SetColumn(divider, 1);
        Children.Add(divider);
        SetColumn(_right.Editor, 2);
        Children.Add(_right.Editor);

        _left.Editor.TextArea.TextView.ScrollOffsetChanged += (_, _) => Sync(_left, _right);
        _right.Editor.TextArea.TextView.ScrollOffsetChanged += (_, _) => Sync(_right, _left);

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _currentHunk >= 0)
                Dispatcher.BeginInvoke(() => GoToHunk(_currentHunk), System.Windows.Threading.DispatcherPriority.Loaded);
        };

        ThemeManager.Changed += OnThemeChanged;
        Unloaded += (_, _) => ThemeManager.Changed -= OnThemeChanged;
    }

    public SideBySide? Diff
    {
        get => (SideBySide?)GetValue(DiffProperty);
        set => SetValue(DiffProperty, value);
    }

    /// <summary>Raised when the current hunk changes: (1-based index, total).</summary>
    public event Action<int, int>? HunkChanged;

    public int HunkCount => _hunks.Count;

    public void NextDifference() => GoToHunk(_currentHunk + 1);

    public void PreviousDifference() => GoToHunk(_currentHunk - 1);

    private void GoToHunk(int index)
    {
        if (_hunks.Count == 0)
            return;
        _currentHunk = Math.Clamp(index, 0, _hunks.Count - 1);
        int line = _hunks[_currentHunk] + 1;
        _left.Editor.TextArea.Caret.Line = line;
        _right.Editor.TextArea.Caret.Line = line;
        // scroll events arrive after layout with stale offsets, so pane sync pauses until the jump has settled
        _jumps++;
        ScrollBoth(line);
        Dispatcher.BeginInvoke(() => ScrollBoth(line), System.Windows.Threading.DispatcherPriority.ContextIdle);
        Dispatcher.BeginInvoke(() =>
        {
            ScrollBoth(line);
            _jumps--;
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        HunkChanged?.Invoke(_currentHunk + 1, _hunks.Count);
    }

    private void ScrollBoth(int line)
    {
        // both panes have the same line count, so one offset fits both
        double top = _left.Editor.TextArea.TextView.GetVisualTopByDocumentLine(line);
        double offset = Math.Max(0, top - _left.Editor.ViewportHeight / 3);
        _syncing = true;
        _left.Editor.ScrollToVerticalOffset(offset);
        _right.Editor.ScrollToVerticalOffset(offset);
        _syncing = false;
    }

    private void Render()
    {
        SideBySide? diff = Diff;
        IReadOnlyList<DiffLine> left = diff?.Left ?? [];
        IReadOnlyList<DiffLine> right = diff?.Right ?? [];

        _left.Show(left);
        _right.Show(right);

        _hunks = [];
        for (int i = 0; i < left.Count; i++)
        {
            bool changed = IsChange(left[i]) || IsChange(right[i]);
            bool prevChanged = i > 0 && (IsChange(left[i - 1]) || IsChange(right[i - 1]));
            if (changed && !prevChanged)
                _hunks.Add(i);
        }

        _currentHunk = -1;
        if (_hunks.Count > 0)
            Dispatcher.BeginInvoke(() => GoToHunk(0), System.Windows.Threading.DispatcherPriority.Loaded);
        else
            HunkChanged?.Invoke(0, 0);
    }

    private static bool IsChange(DiffLine l) => l.Change != LineChange.Unchanged;

    private void Sync(Pane from, Pane to)
    {
        if (_syncing || _jumps > 0)
            return;
        _syncing = true;
        to.Editor.ScrollToVerticalOffset(from.Editor.VerticalOffset);
        to.Editor.ScrollToHorizontalOffset(from.Editor.HorizontalOffset);
        _syncing = false;
    }

    private void OnThemeChanged()
    {
        _left.ApplyTheme();
        _right.ApplyTheme();
    }

    /// <summary>One side: editor, background renderer and line-number margin.</summary>
    private sealed class Pane
    {
        private readonly FrameworkElement _owner;
        private readonly bool _isLeft;
        private readonly DiffBackground _background;
        private readonly DiffNumberMargin _margin;
        private IReadOnlyList<DiffLine> _lines = [];

        public Pane(FrameworkElement owner, bool isLeft)
        {
            _owner = owner;
            _isLeft = isLeft;
            Editor = new TextEditor
            {
                IsReadOnly = true,
                ShowLineNumbers = false,
                WordWrap = false,
                FontSize = 12.5,
                Padding = new Thickness(6, 4, 6, 4),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                BorderThickness = new Thickness(0),
            };
            Editor.SetResourceReference(Control.FontFamilyProperty, "Font.Mono");
            Editor.SetResourceReference(Control.BackgroundProperty, "EditorBg");
            Editor.SetResourceReference(Control.ForegroundProperty, "EditorFg");
            Editor.Options.EnableHyperlinks = false;
            Editor.Options.EnableEmailHyperlinks = false;

            _background = new DiffBackground(this);
            _margin = new DiffNumberMargin(this);
            Editor.TextArea.TextView.BackgroundRenderers.Add(_background);
            Editor.TextArea.LeftMargins.Insert(0, _margin);
        }

        public TextEditor Editor { get; }
        public IReadOnlyList<DiffLine> Lines => _lines;
        public bool IsLeft => _isLeft;

        public Brush? Res(string key) => _owner.TryFindResource(key) as Brush;

        public void Show(IReadOnlyList<DiffLine> lines)
        {
            _lines = lines;
            var sb = new StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0)
                    sb.Append('\n');
                sb.Append(lines[i].Text);
            }
            string text = sb.ToString();
            Editor.SyntaxHighlighting = CalHighlighting.IsHeavy(text) ? null : CalHighlighting.Current;
            Editor.Text = text;
            _margin.InvalidateMeasure();
            _margin.InvalidateVisual();
            Editor.TextArea.TextView.Redraw();
        }

        public void ApplyTheme()
        {
            if (Editor.SyntaxHighlighting is not null)
                Editor.SyntaxHighlighting = CalHighlighting.Current;
            _margin.InvalidateVisual();
            Editor.TextArea.TextView.Redraw();
        }

        public Brush? BackgroundFor(LineChange change) => change switch
        {
            LineChange.Inserted => Res("DiffAddedBg"),
            LineChange.Deleted => Res("DiffRemovedBg"),
            LineChange.Modified => Res("DiffChangedBg"),
            LineChange.Imaginary => Res("DiffEmptyBg"),
            _ => null,
        };

        public Brush? BarFor(LineChange change) => change switch
        {
            LineChange.Inserted => Res("DiffAdded"),
            LineChange.Deleted => Res("DiffRemoved"),
            LineChange.Modified => Res("DiffChanged"),
            _ => null,
        };
    }

    private sealed class DiffBackground(Pane pane) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (pane.Lines.Count == 0)
                return;
            foreach (VisualLine vl in textView.VisualLines)
            {
                int row = vl.FirstDocumentLine.LineNumber - 1;
                if (row >= pane.Lines.Count || pane.BackgroundFor(pane.Lines[row].Change) is not { } brush)
                    continue;
                double y = vl.VisualTop - textView.ScrollOffset.Y;
                drawingContext.DrawRectangle(brush, null, new Rect(0, y, textView.ActualWidth, vl.Height));
            }
        }
    }

    /// <summary>Each side's own line numbers (blank for filler rows) plus a coloured change bar.</summary>
    private sealed class DiffNumberMargin(Pane pane) : AbstractMargin
    {
        private const double BarWidth = 3;

        protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
        {
            if (oldTextView is not null)
                oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
            base.OnTextViewChanged(oldTextView, newTextView);
            if (newTextView is not null)
                newTextView.VisualLinesChanged += OnVisualLinesChanged;
        }

        private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

        protected override Size MeasureOverride(Size availableSize)
        {
            int max = pane.Lines.Count == 0 ? 0 : pane.Lines.Max(l => l.Number ?? 0);
            return new Size(Text(max.ToString(CultureInfo.InvariantCulture), Brushes.Black).Width + 14 + BarWidth, 0);
        }

        protected override void OnRender(DrawingContext dc)
        {
            TextView? view = TextView;
            if (view is null || !view.VisualLinesValid)
                return;

            Brush fg = pane.Res("EditorLineNr") ?? Brushes.Gray;
            double width = RenderSize.Width;
            foreach (VisualLine vl in view.VisualLines)
            {
                int row = vl.FirstDocumentLine.LineNumber - 1;
                if (row >= pane.Lines.Count)
                    continue;
                DiffLine line = pane.Lines[row];
                double y = vl.VisualTop - view.ScrollOffset.Y;

                if (pane.BarFor(line.Change) is { } bar)
                    dc.DrawRectangle(bar, null, new Rect(width - BarWidth, y, BarWidth, vl.Height));

                if (line.Number is int n)
                {
                    FormattedText ft = Text(n.ToString(CultureInfo.InvariantCulture), fg);
                    dc.DrawText(ft, new Point(width - BarWidth - 8 - ft.Width, y + (vl.Height - ft.Height) / 2));
                }
            }
        }

        private FormattedText Text(string s, Brush brush)
            => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(pane.Editor.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                pane.Editor.FontSize * 0.92, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}
