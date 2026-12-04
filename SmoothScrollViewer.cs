using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace DC07Pro.Wpf;

public sealed class SmoothScrollViewer : ScrollViewer
{
    private const double WheelDeltaPerNotch = 120;
    private const double LineHeight = 16;
    private const double SettleDistance = 0.5;
    private readonly DispatcherTimer _scrollTimer;
    private double _offset;
    private double _target;
    private long _lastFrame;

    public SmoothScrollViewer()
    {
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _scrollTimer.Tick += AnimateScroll;
        Unloaded += (_, _) => _scrollTimer.Stop();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || ScrollableHeight <= 0) return;

        int lines = SystemParameters.WheelScrollLines;
        if (lines == 0) return;

        double distance = lines < 0 ? ViewportHeight : lines * LineHeight;
        double start = _scrollTimer.IsEnabled ? _target : VerticalOffset;
        double target = Math.Clamp(start - e.Delta / WheelDeltaPerNotch * distance, 0, ScrollableHeight);
        if (target == start) return;

        _target = target;
        e.Handled = true;
        if (_scrollTimer.IsEnabled) return;

        _offset = VerticalOffset;
        _lastFrame = Stopwatch.GetTimestamp();
        _scrollTimer.Start();
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        _scrollTimer.Stop();
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        _scrollTimer.Stop();
        base.OnPreviewKeyDown(e);
    }

    private void AnimateScroll(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
        _lastFrame = now;

        _target = Math.Clamp(_target, 0, ScrollableHeight);
        _offset += (_target - _offset) * (1 - Math.Exp(-elapsed / 42));
        if (Math.Abs(_target - _offset) < SettleDistance)
        {
            _offset = _target;
            _scrollTimer.Stop();
        }

        ScrollToVerticalOffset(_offset);
    }
}
