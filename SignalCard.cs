using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Rectangle = System.Windows.Shapes.Rectangle;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace DC07Pro.Wpf;

/// <summary>
/// The signal card, as in the Omarchy panel (0.1.43): the format in large type, a verdict pill,
/// and the path the music takes, player → Windows mixer (diamond) or Exclusive (ring) → DAC.
/// The path is in the accent colour while the bits are untouched and turns red from where they
/// change, with the reason under the middle node. Pulses flow along it while music plays,
/// faster at higher sample rates. Idle shows the same card dimmed, so the layout doesn't jump.
/// </summary>
internal sealed class SignalCard : Border
{
    private readonly TextBlock _rate = new() { FontSize = 22, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _depth = new() { FontSize = 12 };
    private readonly TextBlock _pill = new() { FontSize = 11, FontWeight = FontWeights.Bold };
    private readonly Border _pillBox = new() { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 2, 8, 2), VerticalAlignment = VerticalAlignment.Top };
    private readonly Line _lineIn = MakeLine(), _lineOut = MakeLine();
    private readonly Ellipse _source = MakeDot(), _sink = MakeDot();
    private readonly Rectangle _mixer = new() { Width = 10, Height = 10, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(45) };
    private readonly Ellipse _direct = new() { Width = 13, Height = 13, StrokeThickness = 2, Fill = Brushes.Transparent };
    private readonly TextBlock _sourceName = MakeLabel(), _middleName = MakeLabel(), _sinkName = MakeLabel();
    private readonly TextBlock _issue = new() { FontSize = 11, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _notes = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private bool _animating;
    private double _pulseSeconds;

    /// <summary>The name under the last node, e.g. "DC07 Pro".</summary>
    public string DacName { get; set; } = "DAC";

    public SignalCard()
    {
        SetResourceReference(StyleProperty, "Card");
        _depth.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _notes.SetResourceReference(StyleProperty, "SecondaryText");
        _issue.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        _direct.SetResourceReference(Shape.StrokeProperty, "Accent");
        _pillBox.Child = _pill;

        var title = new TextBlock { Text = "Signal", Margin = new Thickness(0, 0, 0, 4) };
        title.SetResourceReference(StyleProperty, "SectionTitle");
        var head = new DockPanel();
        DockPanel.SetDock(_pillBox, Dock.Right);
        head.Children.Add(_pillBox);
        var format = new StackPanel();
        format.Children.Add(title);
        format.Children.Add(_rate);
        format.Children.Add(_depth);
        head.Children.Add(format);

        // Nodes sit at the centres of three equal columns; the lines join those centres, so each
        // spans two of six half-columns behind them.
        var lines = new Grid { VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < 6; i++) lines.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(_lineIn, 1); Grid.SetColumnSpan(_lineIn, 2);
        Grid.SetColumn(_lineOut, 3); Grid.SetColumnSpan(_lineOut, 2);
        lines.Children.Add(_lineIn);
        lines.Children.Add(_lineOut);

        var nodes = ThreeColumns();
        var middle = new Grid();
        middle.Children.Add(_mixer);
        middle.Children.Add(_direct);
        Place(nodes, _source, 0); Place(nodes, middle, 1); Place(nodes, _sink, 2);
        foreach (FrameworkElement node in new FrameworkElement[] { _source, middle, _sink })
        {
            node.HorizontalAlignment = HorizontalAlignment.Center;
            node.VerticalAlignment = VerticalAlignment.Center;
        }

        var track = new Grid { Height = 18, Margin = new Thickness(0, 12, 0, 2) };
        track.Children.Add(lines);
        track.Children.Add(nodes);

        var names = ThreeColumns();
        Place(names, _sourceName, 0); Place(names, _middleName, 1); Place(names, _sinkName, 2);

        var stack = new StackPanel();
        stack.Children.Add(head);
        stack.Children.Add(track);
        stack.Children.Add(names);
        stack.Children.Add(_issue);
        stack.Children.Add(_notes);
        Child = stack;
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    /// <param name="playingApp">The app the Windows media session says is playing, named on the
    /// path in exclusive mode, where Windows doesn't say which app holds the DAC.</param>
    public void Show(SignalReport? report, string? playingApp)
    {
        if (report is null)
        {
            Visibility = Visibility.Collapsed;
            _animating = false;
            UpdateAnimation();
            return;
        }
        Visibility = Visibility.Visible;
        var mode = report.Mode;
        bool exclusive = mode == SignalMode.Exclusive;
        bool idle = mode is SignalMode.Idle or SignalMode.NotFound;
        Opacity = idle ? 0.55 : 1;

        // Format: "48 kHz" then "24-bit". Exclusive mode has no format Windows will tell us.
        var parts = (report.Format ?? "").Split(" · ");
        _rate.Text = exclusive ? "Exclusive" : mode == SignalMode.NotFound ? "Not found" : parts[0].Length > 0 ? parts[0] : "—";
        _depth.Text = exclusive ? "format chosen by the player"
            : mode == SignalMode.NotFound ? report.Headline
            : parts.Length > 1 ? parts[1] + (mode == SignalMode.Shared ? " · Windows mixer format" : " · shared-mode format")
            : "";

        _pill.Text = report.Verdict;
        _pillBox.Visibility = _pill.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        string pillKey = exclusive ? "Accent" : report.Altered || report.Apps.Count > 1 ? "Danger" : "Muted";
        _pill.SetResourceReference(TextBlock.ForegroundProperty, exclusive ? "AccentInk" : report.Altered || report.Apps.Count > 1 ? "DangerInk" : "Canvas");
        _pillBox.SetResourceReference(BackgroundProperty, pillKey);

        // Path colours: accent while the bits are untouched, red from the node that changes them.
        bool changed = mode == SignalMode.Shared && (report.Altered || report.Apps.Count > 1);
        string inKey = idle ? "Muted" : "Accent";
        string outKey = idle ? "Muted" : changed ? "Danger" : mode == SignalMode.Shared ? "Muted" : "Accent";
        _lineIn.SetResourceReference(Shape.StrokeProperty, inKey);
        _lineOut.SetResourceReference(Shape.StrokeProperty, outKey);
        _source.SetResourceReference(Shape.FillProperty, inKey);
        _sink.SetResourceReference(Shape.FillProperty, outKey);
        _mixer.SetResourceReference(Shape.FillProperty, changed ? "Danger" : idle ? "Muted" : "Text");
        _mixer.Visibility = exclusive ? Visibility.Collapsed : Visibility.Visible;
        _direct.Visibility = exclusive ? Visibility.Visible : Visibility.Collapsed;

        _sourceName.Text = mode == SignalMode.Shared ? string.Join(", ", report.Apps)
            : exclusive ? (string.IsNullOrEmpty(playingApp) ? "Player" : playingApp)
            : "Player";
        _middleName.Text = exclusive ? "Exclusive" : "Windows mixer";
        _sinkName.Text = DacName;
        _issue.Text = mode == SignalMode.Shared ? report.Issue ?? "" : "";
        _issue.SetResourceReference(TextBlock.ForegroundProperty, changed ? "Danger" : "Muted");
        _issue.Visibility = _issue.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _notes.Text = string.Join("\n", report.Notes);
        _notes.Visibility = report.Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Pulses while music plays: one dash cycle takes 0.6 s at 48 kHz, faster at higher rates.
        _animating = !idle;
        double rate = report.SampleRate is > 0 ? report.SampleRate.Value : exclusive ? 96000 : 48000;
        _pulseSeconds = Math.Clamp(0.6 * 48000 / rate, 0.15, 1.2);
        UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        foreach (var line in new[] { _lineIn, _lineOut })
        {
            if (_animating && IsVisible)
            {
                var pulse = new DoubleAnimation(0, -8, TimeSpan.FromSeconds(_pulseSeconds)) { RepeatBehavior = RepeatBehavior.Forever };
                line.BeginAnimation(Shape.StrokeDashOffsetProperty, pulse);
            }
            else
            {
                // Animations run only while the card is on screen and something plays.
                line.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            }
        }
    }

    private static Line MakeLine() => new()
    {
        X1 = 0,
        X2 = 1,
        Y1 = 0,
        Y2 = 0,
        Stretch = Stretch.Fill,
        StrokeThickness = 2,
        StrokeDashArray = [2, 2],
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Ellipse MakeDot() => new() { Width = 10, Height = 10 };

    private static TextBlock MakeLabel()
    {
        var label = new TextBlock { FontSize = 11, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return label;
    }

    private static Grid ThreeColumns()
    {
        var grid = new Grid();
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        return grid;
    }

    private static void Place(Grid grid, UIElement element, int column)
    {
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }
}
