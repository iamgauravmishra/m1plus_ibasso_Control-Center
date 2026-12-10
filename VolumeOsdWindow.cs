using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace DC07Pro.Wpf;

internal sealed class VolumeOsdWindow : Window
{
    private readonly TextBlock _device = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(MediaColor.FromRgb(238, 243, 244)) };
    private readonly TextBlock _value = new() { FontSize = 34, FontWeight = FontWeights.Bold, Foreground = MediaBrushes.White };
    private readonly TextBlock _direction = new() { FontSize = 12, Foreground = new SolidColorBrush(MediaColor.FromRgb(145, 223, 208)), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _fill = new() { Height = 7, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(MediaColor.FromRgb(145, 223, 208)), HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromMilliseconds(1250) };
    public VolumeOsdWindow()
    {
        Width = 310; Height = 126; WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = MediaBrushes.Transparent;
        ShowInTaskbar = false; Topmost = true; ShowActivated = false; ResizeMode = ResizeMode.NoResize;
        var panel = new Border { CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(MediaColor.FromRgb(55, 67, 75)), Background = new SolidColorBrush(MediaColor.FromArgb(248, 25, 30, 35)), Padding = new Thickness(18) };
        var stack = new StackPanel();
        var head = new DockPanel(); DockPanel.SetDock(_direction, Dock.Right); head.Children.Add(_direction); head.Children.Add(new TextBlock { Text = "VOLUME", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(MediaColor.FromRgb(145, 223, 208)) });
        stack.Children.Add(head); stack.Children.Add(_device); stack.Children.Add(_value);
        var track = new Border { Height = 7, Background = new SolidColorBrush(MediaColor.FromRgb(55, 67, 75)), CornerRadius = new CornerRadius(4), Child = _fill, Margin = new Thickness(0, 5, 0, 0) }; stack.Children.Add(track); panel.Child = stack; Content = panel;
        _hide.Tick += (_, _) => { _hide.Stop(); Hide(); };
    }
    public void Show(string device, int value, int max, bool up)
    {
        _device.Text = device; _value.Text = $"{value} / {max}"; _direction.Text = up ? "+" : "−";
        _fill.Width = 270.0 * value / Math.Max(1, max);
        var area = SystemParameters.WorkArea; Left = area.Right - Width - 28; Top = area.Bottom - Height - 28;
        if (!IsVisible) Show(); _hide.Stop(); _hide.Start();
    }
}
