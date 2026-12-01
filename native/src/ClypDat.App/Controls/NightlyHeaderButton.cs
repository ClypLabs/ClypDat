using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using ClypDat.App.Services;

namespace ClypDat.App.Controls;

public enum NightlyButtonState { Idle, Checking, Available, Building, Ready }

/// <summary>
/// The header's Nightly button: checks for newer code, becomes a progress
/// ring with its icon turning while an update builds, then grows into
/// Restart to update once the build is ready.
/// </summary>
public sealed class NightlyHeaderButton : UserControl
{
    private const string RefreshIcon = "M17.65,6.35C16.2,4.9 14.21,4 12,4A8,8 0 0,0 4,12A8,8 0 0,0 12,20C15.73,20 18.84,17.45 19.73,14H17.65C16.83,16.33 14.61,18 12,18A6,6 0 0,1 6,12A6,6 0 0,1 12,6C13.66,6 15.14,6.69 16.22,7.78L13,11H20V4L17.65,6.35Z";
    // The round caps add half the stroke at each end; shortening the sweep by
    // them keeps the opening true to the progress instead of closing early.
    private const double CapDegrees = 12;
    private static readonly TimeSpan AnnounceFor = TimeSpan.FromSeconds(5);

    private readonly Button _button;
    private readonly Panel _ring;
    private readonly Arc _progress;
    private readonly PathIcon _icon;
    private readonly RotateTransform _spin = new();
    private readonly TextBlock _restartLabel;
    private readonly Popup _tagPopup;
    private readonly TextBlock _tagText;
    private readonly DispatcherTimer _announceTimer;
    private CancellationTokenSource? _spinning;
    private NightlyButtonState _state;
    private bool _announcing;
    private bool _hovered;

    public event Action? CheckRequested;
    public event Action? ShowRequested;
    public event Action? RestartRequested;

    public NightlyHeaderButton()
    {
        _progress = new Arc
        {
            Width = 26,
            Height = 26,
            StartAngle = -90,
            StrokeThickness = 2.5,
            StrokeLineCap = PenLineCap.Round,
            Stroke = AppThemeService.Brush("Semantic_A8CFFF", "#A8CFFF")
        };
        _ring = new Panel
        {
            IsVisible = false,
            Children =
            {
                new Ellipse { Width = 26, Height = 26, StrokeThickness = 2.5, Stroke = AppThemeService.Brush("Surface_2A3640", "#2A3640") },
                _progress
            }
        };
        _icon = new PathIcon
        {
            Data = Geometry.Parse(RefreshIcon),
            Width = 18,
            Height = 18,
            RenderTransform = _spin,
            RenderTransformOrigin = RelativePoint.Center
        };
        _restartLabel = new TextBlock
        {
            Text = "Restart to update",
            IsVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new Panel { Width = 26, Height = 26, Children = { _ring, _icon } },
                _restartLabel
            }
        };
        _icon.HorizontalAlignment = HorizontalAlignment.Center;
        _icon.VerticalAlignment = VerticalAlignment.Center;
        _button = new Button { Content = content };
        _button.Classes.Add("windowChromeButton");
        _button.Click += (_, _) =>
        {
            _hovered = false;
            UpdateTag();
            switch (_state)
            {
                case NightlyButtonState.Ready: RestartRequested?.Invoke(); break;
                case NightlyButtonState.Building or NightlyButtonState.Available: ShowRequested?.Invoke(); break;
                default: CheckRequested?.Invoke(); break;
            }
        };

        _tagText = new TextBlock { FontSize = 12, Foreground = AppThemeService.Brush("Text_F5F9FF", "#F5F9FF") };
        var tag = new Border
        {
            Background = AppThemeService.Brush("Surface_1D2A36", "#1D2A36"),
            BorderBrush = AppThemeService.Brush("Surface_2A3640", "#2A3640"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 4),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Child = _tagText
        };
        tag.PointerPressed += (_, _) =>
        {
            _hovered = false;
            UpdateTag();
            ShowRequested?.Invoke();
        };
        _tagPopup = new Popup
        {
            PlacementTarget = _button,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 6,
            IsLightDismissEnabled = false,
            Child = tag
        };

        _announceTimer = new DispatcherTimer { Interval = AnnounceFor };
        _announceTimer.Tick += (_, _) =>
        {
            _announceTimer.Stop();
            _announcing = false;
            UpdateTag();
        };

        PointerEntered += (_, _) => { _hovered = true; UpdateTag(); };
        PointerExited += (_, _) => { _hovered = false; UpdateTag(); };
        DetachedFromVisualTree += (_, _) =>
        {
            _tagPopup.IsOpen = false;
            StopSpin();
        };

        Content = new Panel { Children = { _button, _tagPopup } };
        Apply(NightlyButtonState.Idle, 0);
    }

    public void Update(NightlyButtonState state, double progress)
    {
        if (state == NightlyButtonState.Building && _state != NightlyButtonState.Building)
        {
            _announcing = true;
            _announceTimer.Stop();
            _announceTimer.Start();
        }
        Apply(state, progress);
    }

    private void Apply(NightlyButtonState state, double progress)
    {
        _state = state;
        var building = state == NightlyButtonState.Building;
        var ready = state == NightlyButtonState.Ready;
        var percent = (int)Math.Round(Math.Clamp(progress, 0, 1) * 100);

        _ring.IsVisible = building;
        _progress.SweepAngle = Math.Max(0, 360 * percent / 100.0 - CapDegrees);
        _icon.Width = _icon.Height = building ? 12 : 18;
        _restartLabel.IsVisible = ready;
        _button.Width = ready ? double.NaN : 46;
        _button.Padding = ready ? new Thickness(12, 0) : new Thickness(0);
        _button.IsEnabled = state != NightlyButtonState.Checking;
        _icon.Foreground = state switch
        {
            NightlyButtonState.Available => AppThemeService.Brush("Semantic_A8CFFF", "#A8CFFF"),
            NightlyButtonState.Ready => AppThemeService.Brush("Semantic_38D996", "#38D996"),
            _ => null
        };
        if (_icon.Foreground is null) _icon.ClearValue(PathIcon.ForegroundProperty);
        _restartLabel.Foreground = AppThemeService.Brush("Semantic_38D996", "#38D996");

        // The refresh icon alone does not say what it checks; while building,
        // the tag carries the words, and Ready shows its own label.
        ToolTip.SetTip(_button, state switch
        {
            NightlyButtonState.Idle => "Check for a newer Nightly",
            NightlyButtonState.Available => "A newer Nightly is available",
            _ => null
        });
        Avalonia.Automation.AutomationProperties.SetName(_button, state switch
        {
            NightlyButtonState.Ready => "Restart to update",
            NightlyButtonState.Building => $"Building Nightly update, {percent}%",
            NightlyButtonState.Available => "A newer Nightly is available",
            NightlyButtonState.Checking => "Checking for a newer Nightly",
            _ => "Check for a newer Nightly"
        });

        _tagText.Text = $"Building update · {percent}%";
        if (building || state == NightlyButtonState.Checking) StartSpin();
        else StopSpin();
        UpdateTag();
    }

    private void UpdateTag()
    {
        var show = _state == NightlyButtonState.Building && (_announcing || _hovered) && IsEffectivelyVisible;
        if (_tagPopup.IsOpen != show) _tagPopup.IsOpen = show;
    }

    private void StartSpin()
    {
        if (_spinning is not null) return;
        _spinning = new CancellationTokenSource();
        var animation = new Animation
        {
            Duration = TimeSpan.FromSeconds(1.2),
            IterationCount = IterationCount.Infinite,
            Easing = new LinearEasing(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(RotateTransform.AngleProperty, 0d) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(RotateTransform.AngleProperty, 360d) } }
            }
        };
        _ = animation.RunAsync(_spin, _spinning.Token);
    }

    private void StopSpin()
    {
        _spinning?.Cancel();
        _spinning?.Dispose();
        _spinning = null;
        _spin.Angle = 0;
    }
}
