using System.Windows;
using System.Windows.Controls;

namespace DC07Pro.Wpf;

/// <summary>
/// A slider whose accent fill grows from its centre value instead of from the left, for the
/// channel balance: empty at center, growing left towards L10 or right towards R10.
/// Uses the "CenterFillSlider" template, which has a PART_CenterFill border over the track.
/// </summary>
internal sealed class CenterFillSlider : Slider
{
    public static readonly DependencyProperty CenterProperty = DependencyProperty.Register(
        nameof(Center), typeof(double), typeof(CenterFillSlider),
        new FrameworkPropertyMetadata(10.0, (d, _) => ((CenterFillSlider)d).UpdateFill()));

    private FrameworkElement? _fill;
    private const double ThumbWidth = 20; // Matches the Thumb in the CenterFillSlider template.

    public CenterFillSlider()
    {
        SetResourceReference(StyleProperty, "CenterFillSlider");
        SizeChanged += (_, _) => UpdateFill();
    }

    /// <summary>The value the fill starts from (10, center, for the DC07 Pro balance).</summary>
    public double Center
    {
        get => (double)GetValue(CenterProperty);
        set => SetValue(CenterProperty, value);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _fill = GetTemplateChild("PART_CenterFill") as FrameworkElement;
        UpdateFill();
    }

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        UpdateFill();
    }

    private void UpdateFill()
    {
        if (_fill is null || Maximum <= Minimum || ActualWidth <= ThumbWidth) return;
        // The thumb's centre travels from ThumbWidth/2 to ActualWidth - ThumbWidth/2.
        double travel = ActualWidth - ThumbWidth;
        double X(double v) => ThumbWidth / 2 + travel * (Math.Clamp(v, Minimum, Maximum) - Minimum) / (Maximum - Minimum);
        double from = X(Center), to = X(Value);
        _fill.Margin = new Thickness(Math.Min(from, to), 0, 0, 0);
        _fill.Width = Math.Abs(to - from);
    }
}
