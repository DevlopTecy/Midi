using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Themes;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Controls;

internal static class SequencerThemePalette
{
    public static Color ResolveColor(string resourceKey, Color fallback)
    {
        if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush scb)
            return scb.Color;
        if (Application.Current?.TryFindResource(resourceKey) is Color c)
            return c;
        return fallback;
    }

    public static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Clamp(a.R + (b.R - a.R) * t, 0, 255),
        (byte)Math.Clamp(a.G + (b.G - a.G) * t, 0, 255),
        (byte)Math.Clamp(a.B + (b.B - a.B) * t, 0, 255));

    public static SolidColorBrush BrushOf(Color c)
    {
        var br = new SolidColorBrush(c);
        br.Freeze();
        return br;
    }

    public static Pen PenOf(Color c, double thickness)
    {
        var p = new Pen(BrushOf(c), thickness);
        p.Freeze();
        return p;
    }
}

public partial class MidiSequencerControl : UserControl
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(MidiSequencerViewModel),
            typeof(MidiSequencerControl),
            new PropertyMetadata(null, OnViewModelChanged));

    private MidiSequencerViewModel? _vm;
    private bool _hasCenteredInitially;
    private double? _preInspectPixelsPerBeat;
    private double? _preInspectRowHeight;
    private double _preInspectHOffset;
    private double _preInspectVOffset;
    private bool _isPanning;
    private Point _panLastPoint;

    public MidiSequencerControl()
    {
        InitializeComponent();
        RulerSurface.AttachOwner(this);
        KeyboardSurface.AttachOwner(this);
        GridSurface.AttachOwner(this);
        GridScroll.PreviewMouseDown += GridScroll_OnPreviewMouseDown;
        GridScroll.PreviewMouseMove += GridScroll_OnPreviewMouseMove;
        GridScroll.PreviewMouseUp += GridScroll_OnPreviewMouseUp;
        Loaded += (_, _) =>
        {
            ThemeService.ThemeChanged += OnThemeChanged;
            if (!_hasCenteredInitially)
            {
                _hasCenteredInitially = true;
                ScrollToC4();
            }
            RefreshDimensionsAndRedraw();
        };
        Unloaded += (_, _) => ThemeService.ThemeChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshDimensionsAndRedraw());
    }

    public MidiSequencerViewModel? ViewModel
    {
        get => (MidiSequencerViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    internal MidiSequencerViewModel? Vm => _vm;

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not MidiSequencerControl control)
            return;

        if (e.OldValue is MidiSequencerViewModel oldVm)
            control.DetachViewModel(oldVm);

        if (e.NewValue is MidiSequencerViewModel newVm)
            control.AttachViewModel(newVm);
    }

    private void AttachViewModel(MidiSequencerViewModel vm)
    {
        _vm = vm;
        vm.CanvasRedrawRequested += OnRedrawRequested;
        vm.ScrollToCenterRequested += ScrollToC4;
        vm.InspectOverviewToggled += OnInspectOverviewToggled;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        RefreshDimensionsAndRedraw();
    }

    private void DetachViewModel(MidiSequencerViewModel vm)
    {
        vm.CanvasRedrawRequested -= OnRedrawRequested;
        vm.ScrollToCenterRequested -= ScrollToC4;
        vm.InspectOverviewToggled -= OnInspectOverviewToggled;
        vm.PropertyChanged -= OnViewModelPropertyChanged;
        _vm = null;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MidiSequencerViewModel.PlayheadTick)
            or nameof(MidiSequencerViewModel.IsPlaying)
            or nameof(MidiSequencerViewModel.IsPlayingInGame)
            or nameof(MidiSequencerViewModel.IsAnyPlaying))
        {
            EnsurePlayheadVisibleIfAutoScroll();
            RulerSurface.InvalidateVisual();
            KeyboardSurface.InvalidateVisual();
            GridSurface.InvalidateVisual();
        }
        else if (e.PropertyName is nameof(MidiSequencerViewModel.PixelsPerBeat)
              or nameof(MidiSequencerViewModel.RowHeight)
              or nameof(MidiSequencerViewModel.IsFull88KeyRange))
        {
            RefreshDimensionsAndRedraw();
        }
    }

    private void OnRedrawRequested() => RefreshDimensionsAndRedraw();

    internal void RefreshDimensionsAndRedraw()
    {
        if (_vm is null)
            return;

        var totalRows = _vm.MaxMidiNote - _vm.MinMidiNote + 1;
        var minWidth = GridScroll.ViewportWidth > 0 ? GridScroll.ViewportWidth : 400;
        var gridWidth = Math.Max(minWidth, TickToX(_vm.Document.TotalGridTicks) + (_vm.IsInspectOverviewActive ? 8 : 40));
        var gridHeight = Math.Max(200, totalRows * _vm.RowHeight);

        GridSurface.Width = gridWidth;
        GridSurface.Height = gridHeight;

        RulerSurface.InvalidateVisual();
        KeyboardSurface.InvalidateVisual();
        GridSurface.InvalidateVisual();
    }

    private void OnInspectOverviewToggled(bool active)
    {
        if (_vm is null)
            return;

        if (active)
        {
            _preInspectPixelsPerBeat ??= _vm.PixelsPerBeat;
            _preInspectRowHeight ??= _vm.RowHeight;
            _preInspectHOffset = GridScroll.HorizontalOffset;
            _preInspectVOffset = GridScroll.VerticalOffset;

            List<SequencerNote> snapshot;
            lock (_vm.Document.Notes)
            {
                snapshot = _vm.Document.Notes.ToList();
            }

            var totalTicks = _vm.Document.TotalGridTicks;
            var minPitch = 60;
            var maxPitch = 72;
            if (snapshot.Count > 0)
            {
                var maxEnd = snapshot.Max(n => n.EndTick);
                totalTicks = Math.Max(_vm.Document.TicksPerMeasure, Math.Max(totalTicks, maxEnd));
                minPitch = snapshot.Min(n => n.MidiNote);
                maxPitch = snapshot.Max(n => n.MidiNote);
            }

            var viewW = GridScroll.ViewportWidth > 0
                ? GridScroll.ViewportWidth
                : Math.Max(400, ActualWidth - 88);
            var viewH = GridScroll.ViewportHeight > 0
                ? GridScroll.ViewportHeight
                : Math.Max(260, ActualHeight - 40);

            var fitPxPerBeat = Math.Clamp(
                (viewW - 14) * MidiSequenceDocument.DefaultPpqn / Math.Max(1.0, totalTicks),
                1.5,
                180.0);

            var pitchSpan = Math.Max(12, maxPitch - minPitch + 5);
            var fitRowH = snapshot.Count > 0
                ? Math.Clamp((viewH - 10) / pitchSpan, 8.0, 22.0)
                : _vm.RowHeight;

            _vm.RowHeight = fitRowH;
            _vm.PixelsPerBeat = fitPxPerBeat;

            var targetTopNote = Math.Min(_vm.MaxMidiNote, maxPitch + 2);
            var targetVOffset = snapshot.Count > 0
                ? Math.Max(0, (_vm.MaxMidiNote - targetTopNote) * _vm.RowHeight - 4)
                : GridScroll.VerticalOffset;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshDimensionsAndRedraw();
                GridScroll.ScrollToHorizontalOffset(0);
                GridScroll.ScrollToVerticalOffset(targetVOffset);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            var restorePx = _preInspectPixelsPerBeat ?? 128;
            var restoreRow = _preInspectRowHeight ?? 20;
            var restoreH = _preInspectHOffset;
            var restoreV = _preInspectVOffset;

            _preInspectPixelsPerBeat = null;
            _preInspectRowHeight = null;

            _vm.RowHeight = restoreRow;
            _vm.PixelsPerBeat = restorePx;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshDimensionsAndRedraw();
                GridScroll.ScrollToHorizontalOffset(Math.Max(0, restoreH));
                GridScroll.ScrollToVerticalOffset(Math.Max(0, restoreV));
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    internal void ScrollToC4()
    {
        if (_vm is null)
            return;

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (_vm is null || GridScroll.ViewportHeight <= 0)
                return;

            // Center around C4..G4 (MIDI 64).
            var targetRow = Math.Max(0, _vm.MaxMidiNote - 64);
            var targetY = Math.Max(0, targetRow * _vm.RowHeight - GridScroll.ViewportHeight * 0.45);
            GridScroll.ScrollToVerticalOffset(targetY);
        });
    }

    internal double TickToX(long tick) =>
        _vm is null ? 0 : tick * (_vm.PixelsPerBeat / MidiSequenceDocument.DefaultPpqn);

    internal long XToTick(double x) =>
        _vm is null ? 0 : Math.Max(0, (long)Math.Round(x / (_vm.PixelsPerBeat / MidiSequenceDocument.DefaultPpqn)));

    internal int YToMidiNote(double y)
    {
        if (_vm is null)
            return 60;
        var row = (int)Math.Floor(y / _vm.RowHeight);
        return Math.Clamp(_vm.MaxMidiNote - row, _vm.MinMidiNote, _vm.MaxMidiNote);
    }

    internal double MidiNoteToY(int midiNote) =>
        _vm is null ? 0 : (_vm.MaxMidiNote - midiNote) * _vm.RowHeight;

    private void EnsurePlayheadVisibleIfAutoScroll()
    {
        if (_vm is null || !_vm.IsAnyPlaying || !_vm.IsAutoScrollEnabled || GridScroll.ViewportWidth <= 0)
            return;

        var playX = TickToX(_vm.PlayheadTick);
        var viewLeft = GridScroll.HorizontalOffset;
        var viewWidth = GridScroll.ViewportWidth;

        if (playX < viewLeft || playX > viewLeft + viewWidth * 0.85)
        {
            var next = Math.Max(0, playX - viewWidth * 0.2);
            GridScroll.ScrollToHorizontalOffset(next);
        }
    }

    private void GridScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        RulerSurface.HorizontalOffset = GridScroll.HorizontalOffset;
        KeyboardSurface.VerticalOffset = GridScroll.VerticalOffset;
        RulerSurface.InvalidateVisual();
        KeyboardSurface.InvalidateVisual();
        GridSurface.InvalidateVisual();
    }

    private void GridScroll_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm is null)
            return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            _vm.IsInspectOverviewActive = false;
            var step = _vm.PixelsPerBeat < 24 ? 4 : _vm.PixelsPerBeat < 64 ? 10 : 18;
            _vm.PixelsPerBeat = Math.Clamp(_vm.PixelsPerBeat + (e.Delta > 0 ? step : -step), 1.5, 360);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            GridScroll.ScrollToHorizontalOffset(Math.Max(0, GridScroll.HorizontalOffset - e.Delta * 0.6));
            e.Handled = true;
        }
    }

    private void GridScroll_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var isPanTrigger = e.ChangedButton == MouseButton.Middle
            || (e.ChangedButton == MouseButton.Left && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt));
        if (!isPanTrigger)
            return;

        _isPanning = true;
        _panLastPoint = e.GetPosition(GridScroll);
        GridScroll.CaptureMouse();
        Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    private void GridScroll_OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
            return;

        var cur = e.GetPosition(GridScroll);
        var dx = cur.X - _panLastPoint.X;
        var dy = cur.Y - _panLastPoint.Y;
        _panLastPoint = cur;

        GridScroll.ScrollToHorizontalOffset(Math.Clamp(GridScroll.HorizontalOffset - dx, 0, Math.Max(0, GridScroll.ScrollableWidth)));
        GridScroll.ScrollToVerticalOffset(Math.Clamp(GridScroll.VerticalOffset - dy, 0, Math.Max(0, GridScroll.ScrollableHeight)));
        e.Handled = true;
    }

    private void GridScroll_OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning)
            return;

        _isPanning = false;
        if (GridScroll.IsMouseCaptured)
            GridScroll.ReleaseMouseCapture();
        ClearValue(CursorProperty);
        e.Handled = true;
    }
}

public sealed class SequencerRulerSurface : FrameworkElement
{
    private static readonly Brush RulerBg = CreateFrozenBrush(22, 24, 30);
    private static readonly Brush MeasureLineBrush = CreateFrozenBrush(78, 84, 98);
    private static readonly Brush BeatTickBrush = CreateFrozenBrush(48, 52, 62);
    private static readonly Brush TextBrush = CreateFrozenBrush(208, 206, 200);
    private static readonly Brush PlayheadBrush = CreateFrozenBrush(245, 165, 36);
    private static readonly Pen MeasurePen = CreateFrozenPen(MeasureLineBrush, 1);
    private static readonly Pen BeatPen = CreateFrozenPen(BeatTickBrush, 1);
    private static readonly Typeface LabelFace = new("Segoe UI Variable Text");

    private MidiSequencerControl? _owner;
    private bool _draggingPlayhead;

    public double HorizontalOffset { get; set; }

    internal void AttachOwner(MidiSequencerControl owner) => _owner = owner;

    protected override void OnRender(DrawingContext dc)
    {
        var bgCol = SequencerThemePalette.ResolveColor("Brush.BgElevated", Color.FromRgb(22, 24, 30));
        var borderCol = SequencerThemePalette.ResolveColor("Brush.Border", Color.FromRgb(56, 60, 74));
        var textCol = SequencerThemePalette.ResolveColor("Brush.TextPrimary", Color.FromRgb(220, 218, 212));
        var goldCol = SequencerThemePalette.ResolveColor("Brush.Gold", Color.FromRgb(245, 165, 36));
        var rulerBg = SequencerThemePalette.BrushOf(bgCol);
        var measurePen = SequencerThemePalette.PenOf(SequencerThemePalette.Blend(borderCol, textCol, 0.2), 1);
        var beatPen = SequencerThemePalette.PenOf(borderCol, 1);
        var textBrush = SequencerThemePalette.BrushOf(textCol);
        var playheadBrush = SequencerThemePalette.BrushOf(goldCol);

        dc.DrawRectangle(rulerBg, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_owner?.Vm is not { } vm || ActualWidth <= 0)
            return;

        var doc = vm.Document;
        var ticksPerMeasure = doc.TicksPerMeasure;
        var ticksPerBeat = doc.TicksPerBeat;
        var pxPerTick = vm.PixelsPerBeat / MidiSequenceDocument.DefaultPpqn;

        var startTick = Math.Max(0, (long)Math.Floor(HorizontalOffset / pxPerTick));
        var endTick = (long)Math.Ceiling((HorizontalOffset + ActualWidth) / pxPerTick);

        var firstMeasure = Math.Max(0, (int)(startTick / ticksPerMeasure));
        var lastMeasure = (int)(endTick / ticksPerMeasure) + 1;
        var pxPerMeasure = ticksPerMeasure * pxPerTick;
        var measureStep = pxPerMeasure <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(38.0 / pxPerMeasure));
        var showBeats = ticksPerBeat * pxPerTick >= 8;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (var m = firstMeasure; m <= lastMeasure; m++)
        {
            var mTick = m * ticksPerMeasure;
            var x = mTick * pxPerTick - HorizontalOffset;
            if (m % measureStep == 0 && x >= -20 && x <= ActualWidth + 20)
            {
                dc.DrawLine(measurePen, new Point(x, 0), new Point(x, ActualHeight));
                var ft = new FormattedText(
                    (m + 1).ToString(CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    LabelFace,
                    11,
                    textBrush,
                    dpi);
                dc.DrawText(ft, new Point(x + 5, 5));
            }
            else if (pxPerMeasure >= 10 && x >= -2 && x <= ActualWidth + 2)
            {
                dc.DrawLine(beatPen, new Point(x, ActualHeight - 10), new Point(x, ActualHeight));
            }

            if (showBeats)
            {
                for (var b = 1; b < doc.Numerator; b++)
                {
                    var bTick = mTick + b * ticksPerBeat;
                    var bx = bTick * pxPerTick - HorizontalOffset;
                    if (bx >= 0 && bx <= ActualWidth)
                        dc.DrawLine(beatPen, new Point(bx, ActualHeight - 7), new Point(bx, ActualHeight));
                }
            }
        }

        // Playhead marker on ruler.
        var playX = _owner.TickToX(vm.PlayheadTick) - HorizontalOffset;
        if (playX >= -8 && playX <= ActualWidth + 8)
        {
            var tri = new StreamGeometry();
            using (var ctx = tri.Open())
            {
                ctx.BeginFigure(new Point(playX - 6, ActualHeight - 9), true, true);
                ctx.LineTo(new Point(playX + 6, ActualHeight - 9), true, false);
                ctx.LineTo(new Point(playX, ActualHeight), true, false);
            }
            tri.Freeze();
            dc.DrawGeometry(playheadBrush, null, tri);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_owner?.Vm is not { } vm)
            return;
        _draggingPlayhead = true;
        CaptureMouse();
        SeekAtMouse(e.GetPosition(this).X, vm);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_draggingPlayhead && _owner?.Vm is { } vm)
            SeekAtMouse(e.GetPosition(this).X, vm);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_draggingPlayhead)
            return;
        _draggingPlayhead = false;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SeekAtMouse(double x, MidiSequencerViewModel vm)
    {
        var tick = _owner!.XToTick(x + HorizontalOffset);
        vm.SeekToTick(vm.QuantizeTick(tick));
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var p = new Pen(brush, thickness);
        p.Freeze();
        return p;
    }
}

public sealed class SequencerKeyboardSurface : FrameworkElement
{
    private static readonly Brush WhiteKeyFill = CreateFrozenBrush(238, 234, 224);
    private static readonly Brush WhiteKeyHover = CreateFrozenBrush(252, 236, 198);
    private static readonly Brush WhiteKeyActive = CreateFrozenBrush(245, 165, 36);
    private static readonly Brush BlackKeyFill = CreateFrozenBrush(22, 24, 30);
    private static readonly Brush BlackKeyHover = CreateFrozenBrush(48, 52, 64);
    private static readonly Brush BlackKeyActive = CreateFrozenBrush(212, 140, 32);
    private static readonly Brush DividerBrush = CreateFrozenBrush(56, 60, 72);
    private static readonly Brush WhiteLabelBrush = CreateFrozenBrush(36, 36, 40);
    private static readonly Brush BlackLabelBrush = CreateFrozenBrush(238, 236, 228);
    private static readonly Brush RangeDotBrush = CreateFrozenBrush(212, 175, 55);
    private static readonly Pen DividerPen = CreateFrozenPen(DividerBrush, 1);
    private static readonly Typeface KeyFont = new("Segoe UI Variable Text");

    private MidiSequencerControl? _owner;
    private int _hoverNote = -1;
    private int _pressedNote = -1;
    private bool _draggingKeys;

    public double VerticalOffset { get; set; }

    internal void AttachOwner(MidiSequencerControl owner) => _owner = owner;

    protected override void OnRender(DrawingContext dc)
    {
        if (_owner?.Vm is not { } vm || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var rowH = vm.RowHeight;
        var min = vm.MinMidiNote;
        var max = vm.MaxMidiNote;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var firstRow = Math.Max(0, (int)Math.Floor(VerticalOffset / rowH));
        var lastRow = Math.Min(max - min, (int)Math.Ceiling((VerticalOffset + ActualHeight) / rowH) + 1);
        var activePlayingNotes = vm.IsAnyPlaying ? vm.GetActivePlayingMidiNotes() : null;

        for (var row = firstRow; row <= lastRow; row++)
        {
            var midi = max - row;
            var y = row * rowH - VerticalOffset;
            var rect = new Rect(0, y, ActualWidth, rowH);
            var isBlack = IsSharpOrFlat(midi);

            Brush fill;
            if (midi == _pressedNote || (activePlayingNotes?.Contains(midi) ?? false))
                fill = isBlack ? BlackKeyActive : WhiteKeyActive;
            else if (midi == _hoverNote)
                fill = isBlack ? BlackKeyHover : WhiteKeyHover;
            else
                fill = isBlack ? BlackKeyFill : WhiteKeyFill;

            dc.DrawRectangle(fill, null, rect);
            dc.DrawLine(DividerPen, new Point(0, y + rowH), new Point(ActualWidth, y + rowH));

            if (vm.KeyGuide is SequencerKeyGuideMode.WhereWindsMeet36 or SequencerKeyGuideMode.FinalFantasyXiv37)
            {
                var inRange = vm.KeyGuide == SequencerKeyGuideMode.FinalFantasyXiv37
                    ? midi is >= 48 and <= 84
                    : midi is >= 48 and <= 83;
                if (inRange)
                    dc.DrawEllipse(RangeDotBrush, null, new Point(7, y + rowH * 0.5), 2.5, 2.5);
            }

            if (rowH >= 14)
            {
                var label = NoteNames.FromMidiNumber(midi);
                var ft = new FormattedText(
                    label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    KeyFont,
                    Math.Min(11, Math.Max(8.5, rowH - 8)),
                    isBlack ? BlackLabelBrush : WhiteLabelBrush,
                    dpi);
                dc.DrawText(ft, new Point(ActualWidth - ft.Width - 6, y + (rowH - ft.Height) * 0.5));
            }
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_owner?.Vm is not { } vm)
            return;

        _draggingKeys = true;
        CaptureMouse();
        var midi = _owner.YToMidiNote(e.GetPosition(this).Y + VerticalOffset);
        TriggerKeyAudition(vm, midi);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_owner?.Vm is not { } vm)
            return;

        var midi = _owner.YToMidiNote(e.GetPosition(this).Y + VerticalOffset);
        if (_hoverNote != midi)
        {
            _hoverNote = midi;
            InvalidateVisual();
        }

        if (_draggingKeys && midi != _pressedNote)
            TriggerKeyAudition(vm, midi);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_draggingKeys)
            return;
        _draggingKeys = false;
        _pressedNote = -1;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hoverNote = -1;
        if (!_draggingKeys)
            _pressedNote = -1;
        InvalidateVisual();
    }

    private void TriggerKeyAudition(MidiSequencerViewModel vm, int midi)
    {
        _pressedNote = midi;
        vm.AuditionPitch(midi);
        InvalidateVisual();
    }

    internal static bool IsSharpOrFlat(int midiNote) => (midiNote % 12) is 1 or 3 or 6 or 8 or 10;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var p = new Pen(brush, thickness);
        p.Freeze();
        return p;
    }
}

public sealed class SequencerGridSurface : FrameworkElement
{
    private enum DragMode
    {
        None,
        CreateStretch,
        MoveNotes,
        ResizeRight,
        MarqueeSelect,
        EraseSweep
    }

    private static readonly Brush RowLightBg = CreateFrozenBrush(34, 37, 45);
    private static readonly Brush RowDarkBg = CreateFrozenBrush(26, 29, 36);
    private static readonly Brush RowGuideTint = CreateFrozenBrush(45, 42, 33);
    private static readonly Brush RowBorderBrush = CreateFrozenBrush(46, 50, 60);
    private static readonly Brush MeasureLineBrush = CreateFrozenBrush(82, 88, 102);
    private static readonly Brush BeatLineBrush = CreateFrozenBrush(54, 58, 69);
    private static readonly Brush SnapLineBrush = CreateFrozenBrush(41, 44, 53);
    private static readonly Brush PlayheadBrush = CreateFrozenBrush(245, 165, 36);
    private static readonly Brush SelectionStroke = CreateFrozenBrush(255, 232, 166);
    private static readonly Brush MarqueeFill = new SolidColorBrush(Color.FromArgb(45, 245, 165, 36));
    private static readonly Pen RowBorderPen = CreateFrozenPen(RowBorderBrush, 0.75);
    private static readonly Pen MeasurePen = CreateFrozenPen(MeasureLineBrush, 1.25);
    private static readonly Pen BeatPen = CreateFrozenPen(BeatLineBrush, 1.0);
    private static readonly Pen SnapPen = CreateFrozenPen(SnapLineBrush, 0.75);
    private static readonly Pen PlayheadPen = CreateFrozenPen(PlayheadBrush, 2.0);
    private static readonly Pen SelectedNotePen = CreateFrozenPen(SelectionStroke, 2.0);
    private static readonly Pen NoteBorderPen = CreateFrozenPen(CreateFrozenBrush(16, 18, 22), 1.0);
    private static readonly Pen MarqueePen = CreateFrozenPen(PlayheadBrush, 1.25);
    private static readonly Typeface NoteFont = new("Segoe UI Variable Text");
    private static readonly Dictionary<string, (SolidColorBrush Fill, SolidColorBrush Text)> InstrumentBrushCache = new(StringComparer.OrdinalIgnoreCase);

    static SequencerGridSurface()
    {
        MarqueeFill.Freeze();
    }

    private MidiSequencerControl? _owner;
    private DragMode _dragMode;
    private Point _dragStartPoint;
    private long _dragAnchorTick;
    private int _dragAnchorMidi;
    private int _lastAuditionedMidi = -1;
    private bool _moveUndoRecorded;
    private Guid _activeNoteId;
    private long _initialDurationTicks;
    private List<(Guid Id, long OrigStart, int OrigMidi)> _dragMoveSnapshot = [];
    private Rect _marqueeRect;

    internal void AttachOwner(MidiSequencerControl owner) => _owner = owner;

    protected override void OnRender(DrawingContext dc)
    {
        if (_owner?.Vm is not { } vm || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var bgDeep = SequencerThemePalette.ResolveColor("Brush.BgDeep", Color.FromRgb(14, 15, 19));
        var cardBg = SequencerThemePalette.ResolveColor("Brush.CardBackground", Color.FromRgb(21, 23, 29));
        var elevBg = SequencerThemePalette.ResolveColor("Brush.BgElevated", Color.FromRgb(28, 31, 39));
        var borderCol = SequencerThemePalette.ResolveColor("Brush.Border", Color.FromRgb(48, 52, 64));
        var goldCol = SequencerThemePalette.ResolveColor("Brush.Gold", Color.FromRgb(245, 165, 36));
        var textCol = SequencerThemePalette.ResolveColor("Brush.TextPrimary", Color.FromRgb(236, 234, 228));

        var isLightTheme = (0.299 * bgDeep.R + 0.587 * bgDeep.G + 0.114 * bgDeep.B) > 140;
        var rowLightColor = isLightTheme
            ? SequencerThemePalette.Blend(cardBg, Color.FromRgb(255, 255, 255), 0.15)
            : SequencerThemePalette.Blend(cardBg, elevBg, 0.35);
        var rowDarkColor = isLightTheme
            ? SequencerThemePalette.Blend(bgDeep, borderCol, 0.25)
            : SequencerThemePalette.Blend(bgDeep, cardBg, 0.35);
        var rowGuideColor = SequencerThemePalette.Blend(rowLightColor, goldCol, 0.09);
        var activeRowColor = SequencerThemePalette.Blend(rowLightColor, goldCol, 0.16);
        var activeRowDarkColor = SequencerThemePalette.Blend(rowDarkColor, goldCol, 0.14);

        var rowLightBg = SequencerThemePalette.BrushOf(rowLightColor);
        var rowDarkBg = SequencerThemePalette.BrushOf(rowDarkColor);
        var rowGuideTint = SequencerThemePalette.BrushOf(rowGuideColor);
        var activeRowTint = SequencerThemePalette.BrushOf(activeRowColor);
        var activeRowDarkTint = SequencerThemePalette.BrushOf(activeRowDarkColor);
        var rowBorderPen = SequencerThemePalette.PenOf(SequencerThemePalette.Blend(borderCol, rowLightColor, 0.45), 0.75);
        var measurePen = SequencerThemePalette.PenOf(SequencerThemePalette.Blend(borderCol, textCol, 0.22), 1.25);
        var beatPen = SequencerThemePalette.PenOf(borderCol, 1.0);
        var snapPen = SequencerThemePalette.PenOf(SequencerThemePalette.Blend(borderCol, rowLightColor, 0.55), 0.75);
        var playheadPen = SequencerThemePalette.PenOf(goldCol, 2.0);
        var selectedNotePen = SequencerThemePalette.PenOf(goldCol, 2.0);
        var activeNoteColor = isLightTheme ? goldCol : Color.FromRgb(255, 240, 194);
        var activeNotePen = SequencerThemePalette.PenOf(activeNoteColor, 2.0);
        var activeNoteGlowBrush = new SolidColorBrush(Color.FromArgb(95, goldCol.R, goldCol.G, goldCol.B));
        activeNoteGlowBrush.Freeze();
        var activeNoteFlashBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255));
        activeNoteFlashBrush.Freeze();
        var noteBorderPen = SequencerThemePalette.PenOf(bgDeep, 1.0);
        var marqueeBrush = new SolidColorBrush(Color.FromArgb(45, goldCol.R, goldCol.G, goldCol.B));
        marqueeBrush.Freeze();
        var marqueePen = SequencerThemePalette.PenOf(goldCol, 1.25);

        var scroll = _owner.GridScroll;
        var viewLeft = scroll.HorizontalOffset;
        var viewRight = viewLeft + Math.Max(scroll.ViewportWidth, ActualWidth);
        var viewTop = scroll.VerticalOffset;
        var viewBottom = viewTop + Math.Max(scroll.ViewportHeight, ActualHeight);

        var rowH = vm.RowHeight;
        var min = vm.MinMidiNote;
        var max = vm.MaxMidiNote;
        var isAnyPlaying = vm.IsAnyPlaying;
        var playheadTick = vm.PlayheadTick;
        var activePlayingNotes = isAnyPlaying ? vm.GetActivePlayingMidiNotes() : null;

        // 1. Horizontal Pitch Rows
        var firstRow = Math.Max(0, (int)Math.Floor(viewTop / rowH));
        var lastRow = Math.Min(max - min, (int)Math.Ceiling(viewBottom / rowH));

        for (var row = firstRow; row <= lastRow; row++)
        {
            var midi = max - row;
            var y = row * rowH;
            var isBlack = SequencerKeyboardSurface.IsSharpOrFlat(midi);
            var isHighlighted = IsHighlightedByKeyGuide(midi, vm.KeyGuide);
            var isRowPlaying = activePlayingNotes?.Contains(midi) == true;
            var bg = isRowPlaying
                ? (isBlack ? activeRowDarkTint : activeRowTint)
                : (isBlack ? rowDarkBg : (isHighlighted ? rowGuideTint : rowLightBg));

            dc.DrawRectangle(bg, null, new Rect(viewLeft, y, viewRight - viewLeft, rowH));
            dc.DrawLine(rowBorderPen, new Point(viewLeft, y + rowH), new Point(viewRight, y + rowH));
        }

        // 2. Vertical Grid Lines (Measures, Beats, Snap)
        var doc = vm.Document;
        var pxPerTick = vm.PixelsPerBeat / MidiSequenceDocument.DefaultPpqn;
        var ticksPerMeasure = doc.TicksPerMeasure;
        var ticksPerBeat = doc.TicksPerBeat;
        var snapTicks = vm.SnapTicks >= 15 ? vm.SnapTicks : 120;

        var startTick = Math.Max(0, (long)Math.Floor(viewLeft / pxPerTick));
        var endTick = Math.Min(doc.TotalGridTicks, (long)Math.Ceiling(viewRight / pxPerTick));

        if (snapTicks * pxPerTick >= 6)
        {
            var firstSnap = (startTick / snapTicks) * snapTicks;
            for (var t = firstSnap; t <= endTick; t += snapTicks)
            {
                var x = t * pxPerTick;
                if (t % ticksPerMeasure == 0)
                    dc.DrawLine(measurePen, new Point(x, viewTop), new Point(x, viewBottom));
                else if (t % ticksPerBeat == 0)
                    dc.DrawLine(beatPen, new Point(x, viewTop), new Point(x, viewBottom));
                else
                    dc.DrawLine(snapPen, new Point(x, viewTop), new Point(x, viewBottom));
            }
        }
        else if (ticksPerBeat * pxPerTick >= 6)
        {
            var firstBeat = (startTick / ticksPerBeat) * ticksPerBeat;
            for (var t = firstBeat; t <= endTick; t += ticksPerBeat)
            {
                var x = t * pxPerTick;
                dc.DrawLine(t % ticksPerMeasure == 0 ? measurePen : beatPen, new Point(x, viewTop), new Point(x, viewBottom));
            }
        }
        else
        {
            var pxPerMeasure = ticksPerMeasure * pxPerTick;
            var measureStep = pxPerMeasure <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(16.0 / pxPerMeasure));
            var firstMeasure = Math.Max(0, (int)(startTick / ticksPerMeasure));
            var lastMeasure = (int)(endTick / ticksPerMeasure) + 1;
            for (var m = firstMeasure; m <= lastMeasure; m += measureStep)
            {
                var x = m * ticksPerMeasure * pxPerTick;
                dc.DrawLine(measurePen, new Point(x, viewTop), new Point(x, viewBottom));
            }
        }

        // 3. Notes
        List<SequencerNote> notes;
        lock (doc.Notes)
        {
            notes = doc.Notes.ToList();
        }

        var minNoteW = vm.PixelsPerBeat < 16 ? 2.5 : vm.PixelsPerBeat < 48 ? 4.0 : 8.0;
        var vPad = rowH < 12 ? 0.5 : 1.5;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var note in notes)
        {
            if (note.MidiNote < min || note.MidiNote > max)
                continue;

            var nx = note.StartTick * pxPerTick;
            var nw = Math.Max(minNoteW, note.DurationTicks * pxPerTick);
            var ny = (max - note.MidiNote) * rowH + vPad;
            var nh = Math.Max(4, rowH - vPad * 2);

            if (nx + nw < viewLeft || nx > viewRight || ny + nh < viewTop || ny > viewBottom)
                continue;

            var inst = SequencerInstrumentCatalog.FindById(note.InstrumentId);
            var (fill, labelBrush) = GetInstrumentBrushes(inst.ColorHex);
            var selected = vm.IsNoteSelected(note.Id);
            var isPlayingNow = isAnyPlaying
                && note.StartTick <= playheadTick
                && note.EndTick > playheadTick
                && vm.IsInstrumentAudible(note.InstrumentId);
            var rect = new Rect(nx, ny, nw, nh);
            var radius = Math.Min(4, Math.Min(nw, nh) * 0.35);

            if (isPlayingNow)
            {
                var glowRect = new Rect(nx - 2, ny - 1.5, nw + 4, nh + 3);
                dc.DrawRoundedRectangle(activeNoteGlowBrush, null, glowRect, radius + 1.5, radius + 1.5);
            }

            dc.DrawRoundedRectangle(
                fill,
                isPlayingNow ? activeNotePen : (selected ? selectedNotePen : (nw < 5 ? null : noteBorderPen)),
                rect,
                radius,
                radius);

            if (isPlayingNow)
                dc.DrawRoundedRectangle(activeNoteFlashBrush, null, rect, radius, radius);

            if (nw >= 26 && nh >= 13)
            {
                var label = NoteNames.FromMidiNumber(note.MidiNote);
                var ft = new FormattedText(
                    label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    NoteFont,
                    Math.Min(10.5, nh - 4),
                    labelBrush,
                    dpi);
                if (ft.Width + 6 <= nw)
                    dc.DrawText(ft, new Point(nx + 4, ny + (nh - ft.Height) * 0.5));
            }
        }

        // 4. Marquee Selection Box
        if (_dragMode == DragMode.MarqueeSelect && _marqueeRect.Width > 2 && _marqueeRect.Height > 2)
            dc.DrawRectangle(marqueeBrush, marqueePen, _marqueeRect);

        // 5. Playhead Line
        var playX = _owner.TickToX(vm.PlayheadTick);
        if (playX >= viewLeft - 2 && playX <= viewRight + 2)
            dc.DrawLine(playheadPen, new Point(playX, viewTop), new Point(playX, viewBottom));
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        if (_owner?.Vm is not { } vm)
            return;

        var pos = e.GetPosition(this);
        var hit = HitTestNote(pos);
        if (hit is not null)
        {
            vm.RemoveNote(hit.Note.Id);
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_owner?.Vm is not { } vm)
            return;

        _owner.Focus();
        var pos = e.GetPosition(this);
        _dragStartPoint = pos;
        _moveUndoRecorded = false;
        _lastAuditionedMidi = -1;

        var hit = HitTestNote(pos);

        if (vm.ActiveTool == SequencerTool.Erase)
        {
            _dragMode = DragMode.EraseSweep;
            CaptureMouse();
            if (hit is not null)
                vm.RemoveNote(hit.Note.Id);
            e.Handled = true;
            return;
        }

        if (hit is not null)
        {
            var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            if (hit.IsRightEdge && !ctrl)
            {
                vm.PushUndoSnapshot();
                _dragMode = DragMode.ResizeRight;
                _activeNoteId = hit.Note.Id;
                _initialDurationTicks = hit.Note.DurationTicks;
                _dragAnchorTick = _owner.XToTick(pos.X);
                CaptureMouse();
                e.Handled = true;
                return;
            }

            if (!vm.IsNoteSelected(hit.Note.Id))
                vm.SelectSingleNote(hit.Note.Id, ctrl);
            else if (ctrl)
            {
                vm.SelectSingleNote(hit.Note.Id, additive: true);
                e.Handled = true;
                return;
            }

            BeginMoveDrag(pos, vm);
            e.Handled = true;
            return;
        }

        if (vm.ActiveTool == SequencerTool.Select)
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                vm.ClearSelection();
            _dragMode = DragMode.MarqueeSelect;
            _marqueeRect = new Rect(pos, new Size(0, 0));
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Draw tool on empty cell: place note & allow stretching right while held!
        var startTick = vm.QuantizeTick(_owner.XToTick(pos.X));
        var midi = _owner.YToMidiNote(pos.Y);
        var defaultDur = Math.Max(60, vm.SnapTicks > 1 ? vm.SnapTicks : 240);
        var created = vm.AddNote(midi, startTick, defaultDur, selectNew: true, recordUndo: true);

        _dragMode = DragMode.CreateStretch;
        _activeNoteId = created.Id;
        _dragAnchorTick = startTick;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_owner?.Vm is not { } vm)
            return;

        var pos = e.GetPosition(this);

        if (_dragMode == DragMode.None)
        {
            var hit = HitTestNote(pos);
            Cursor = vm.ActiveTool == SequencerTool.Erase
                ? Cursors.No
                : hit is { IsRightEdge: true } ? Cursors.SizeWE : Cursors.Arrow;
            return;
        }

        switch (_dragMode)
        {
            case DragMode.CreateStretch:
            {
                var currentTick = vm.QuantizeTick(_owner.XToTick(pos.X));
                var minDur = Math.Max(60, vm.SnapTicks > 1 ? vm.SnapTicks : 120);
                var newDur = Math.Max(minDur, currentTick - _dragAnchorTick + minDur);
                vm.UpdateNoteDuration(_activeNoteId, newDur);
                break;
            }
            case DragMode.ResizeRight:
            {
                var deltaTick = _owner.XToTick(pos.X) - _dragAnchorTick;
                var rawDur = Math.Max(60, _initialDurationTicks + deltaTick);
                var snapped = vm.QuantizeDuration(rawDur);
                vm.UpdateNoteDuration(_activeNoteId, snapped);
                break;
            }
            case DragMode.MoveNotes:
            {
                var curTick = _owner.XToTick(pos.X);
                var deltaTick = curTick - _dragAnchorTick;
                if (vm.SnapTicks > 1)
                    deltaTick = (long)Math.Round(deltaTick / (double)vm.SnapTicks) * vm.SnapTicks;

                var curMidi = _owner.YToMidiNote(pos.Y);
                var deltaMidi = curMidi - _dragAnchorMidi;

                if (deltaTick != 0 || deltaMidi != 0)
                {
                    if (!_moveUndoRecorded)
                    {
                        vm.PushUndoSnapshot();
                        _moveUndoRecorded = true;
                    }

                    ApplyMoveFromSnapshot(vm, deltaMidi, deltaTick);
                    if (curMidi != _lastAuditionedMidi)
                    {
                        _lastAuditionedMidi = curMidi;
                        vm.AuditionPitch(curMidi);
                    }
                }
                break;
            }
            case DragMode.MarqueeSelect:
            {
                var x = Math.Min(_dragStartPoint.X, pos.X);
                var y = Math.Min(_dragStartPoint.Y, pos.Y);
                var w = Math.Abs(pos.X - _dragStartPoint.X);
                var h = Math.Abs(pos.Y - _dragStartPoint.Y);
                _marqueeRect = new Rect(x, y, w, h);
                UpdateSelectionFromMarquee(vm);
                InvalidateVisual();
                break;
            }
            case DragMode.EraseSweep:
            {
                var hit = HitTestNote(pos);
                if (hit is not null)
                    vm.RemoveNote(hit.Note.Id);
                break;
            }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragMode == DragMode.None)
            return;

        _dragMode = DragMode.None;
        _dragMoveSnapshot.Clear();
        _marqueeRect = Rect.Empty;
        ReleaseMouseCapture();
        _owner?.Vm?.NotifySequenceEdited();
        InvalidateVisual();
        e.Handled = true;
    }

    private void BeginMoveDrag(Point pos, MidiSequencerViewModel vm)
    {
        _dragMode = DragMode.MoveNotes;
        _dragAnchorTick = _owner!.XToTick(pos.X);
        _dragAnchorMidi = _owner.YToMidiNote(pos.Y);
        _dragMoveSnapshot.Clear();

        lock (vm.Document.Notes)
        {
            foreach (var n in vm.Document.Notes)
            {
                if (vm.IsNoteSelected(n.Id))
                    _dragMoveSnapshot.Add((n.Id, n.StartTick, n.MidiNote));
            }
        }

        CaptureMouse();
    }

    private void ApplyMoveFromSnapshot(MidiSequencerViewModel vm, int deltaMidi, long deltaTick)
    {
        if (_dragMoveSnapshot.Count == 0)
            return;

        var minStart = _dragMoveSnapshot.Min(s => s.OrigStart);
        if (minStart + deltaTick < 0)
            deltaTick = -minStart;

        var minMidi = _dragMoveSnapshot.Min(s => s.OrigMidi);
        var maxMidi = _dragMoveSnapshot.Max(s => s.OrigMidi);
        if (minMidi + deltaMidi < vm.MinMidiNote)
            deltaMidi = vm.MinMidiNote - minMidi;
        if (maxMidi + deltaMidi > vm.MaxMidiNote)
            deltaMidi = vm.MaxMidiNote - maxMidi;

        long maxEnd = 0;
        var map = _dragMoveSnapshot.ToDictionary(s => s.Id);
        lock (vm.Document.Notes)
        {
            foreach (var n in vm.Document.Notes)
            {
                if (!map.TryGetValue(n.Id, out var orig))
                    continue;
                n.StartTick = orig.OrigStart + deltaTick;
                n.MidiNote = orig.OrigMidi + deltaMidi;
                if (n.EndTick > maxEnd)
                    maxEnd = n.EndTick;
            }
        }

        vm.EnsureMeasureCapacity(maxEnd);
        InvalidateVisual();
    }

    private void UpdateSelectionFromMarquee(MidiSequencerViewModel vm)
    {
        var pxPerTick = vm.PixelsPerBeat / MidiSequenceDocument.DefaultPpqn;
        var rowH = vm.RowHeight;
        var max = vm.MaxMidiNote;

        var ids = new List<Guid>();
        lock (vm.Document.Notes)
        {
            foreach (var note in vm.Document.Notes)
            {
                var rect = new Rect(
                    note.StartTick * pxPerTick,
                    (max - note.MidiNote) * rowH + 1.5,
                    Math.Max(8, note.DurationTicks * pxPerTick),
                    Math.Max(8, rowH - 3));
                if (rect.IntersectsWith(_marqueeRect))
                    ids.Add(note.Id);
            }
        }

        vm.SetSelection(ids);
    }

    private NoteHit? HitTestNote(Point pos)
    {
        if (_owner?.Vm is not { } vm)
            return null;

        var pxPerTick = vm.PixelsPerBeat / MidiSequenceDocument.DefaultPpqn;
        var rowH = vm.RowHeight;
        var max = vm.MaxMidiNote;

        lock (vm.Document.Notes)
        {
            for (var i = vm.Document.Notes.Count - 1; i >= 0; i--)
            {
                var n = vm.Document.Notes[i];
                var x = n.StartTick * pxPerTick;
                var w = Math.Max(8, n.DurationTicks * pxPerTick);
                var y = (max - n.MidiNote) * rowH;

                if (pos.X >= x && pos.X <= x + w && pos.Y >= y && pos.Y <= y + rowH)
                {
                    var isEdge = w >= 12 && pos.X >= x + w - 7;
                    return new NoteHit(n, isEdge);
                }
            }
        }

        return null;
    }

    private static bool IsHighlightedByKeyGuide(int midiNote, SequencerKeyGuideMode guide)
    {
        var pc = ((midiNote % 12) + 12) % 12;
        return guide switch
        {
            SequencerKeyGuideMode.WhereWindsMeet36 => midiNote is >= 48 and <= 83,
            SequencerKeyGuideMode.FinalFantasyXiv37 => midiNote is >= 48 and <= 84,
            SequencerKeyGuideMode.CMajor => pc is 0 or 2 or 4 or 5 or 7 or 9 or 11,
            SequencerKeyGuideMode.AMinor => pc is 9 or 11 or 0 or 2 or 4 or 5 or 7,
            SequencerKeyGuideMode.Pentatonic => pc is 0 or 2 or 4 or 7 or 9,
            _ => false
        };
    }

    private static (SolidColorBrush Fill, SolidColorBrush Text) GetInstrumentBrushes(string hex)
    {
        if (InstrumentBrushCache.TryGetValue(hex, out var cached))
            return cached;

        Color color;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            color = Color.FromRgb(56, 189, 248);
        }

        var fill = new SolidColorBrush(color);
        fill.Freeze();

        var luminance = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
        var text = luminance > 158
            ? CreateFrozenBrush(16, 18, 22)
            : CreateFrozenBrush(248, 250, 252);

        cached = (fill, text);
        InstrumentBrushCache[hex] = cached;
        return cached;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Pen CreateFrozenPen(Brush brush, double thickness)
    {
        var p = new Pen(brush, thickness);
        p.Freeze();
        return p;
    }

    private sealed record NoteHit(SequencerNote Note, bool IsRightEdge);
}
