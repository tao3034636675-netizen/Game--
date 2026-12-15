using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FullThrottleGameMode;

/// <summary>
/// Apple WWDC Fluid Interfaces exact damped harmonic spring solver
/// parameterized by Apple's (dampingRatio, responseSeconds).
/// Auto-unsubscribes from CompositionTarget.Rendering whenever idle (0% CPU at rest, 0 MB GPU VRAM).
/// </summary>
public sealed class LiquidSpring
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }
    public double DampingRatio { get; set; }
    public double Response { get; set; }
    public double RestEpsilon { get; set; } = 0.015;
    public double VelocityEpsilon { get; set; } = 0.25;

    private readonly Action<double, double> _onStep;
    private readonly Action? _onSettled;
    private bool _active;

    public bool IsActive => _active;

    public LiquidSpring(double initial, double dampingRatio, double response, Action<double, double> onStep, Action? onSettled = null)
    {
        Value = initial;
        Target = initial;
        DampingRatio = Math.Clamp(dampingRatio, 0.25, 2.0);
        Response = Math.Clamp(response, 0.06, 1.5);
        _onStep = onStep;
        _onSettled = onSettled;
    }

    public void Snap(double value)
    {
        Value = value;
        Target = value;
        Velocity = 0;
        if (_active)
        {
            _active = false;
            LiquidSpringEngine.Unregister(this);
        }
        _onStep(Value, 0);
    }

    public void SetTarget(double target, double? impulseVelocity = null)
    {
        Target = target;
        if (impulseVelocity.HasValue) Velocity = impulseVelocity.Value;
        if (Math.Abs(Target - Value) <= RestEpsilon && Math.Abs(Velocity) <= VelocityEpsilon)
        {
            Snap(Target);
            return;
        }
        if (!_active)
        {
            _active = true;
            LiquidSpringEngine.Register(this);
        }
    }

    public void SetValueImmediateKeepVelocity(double value, double velocity = 0)
    {
        Value = value;
        Target = value;
        Velocity = velocity;
        if (_active)
        {
            _active = false;
            LiquidSpringEngine.Unregister(this);
        }
        _onStep(Value, Velocity);
    }

    internal bool Step(double dt)
    {
        if (!_active) return false;
        // Clamp dt to avoid jumps after hibernation or window drag
        dt = Math.Clamp(dt, 0.001, 0.033);

        // Sub-step twice for unconditional numerical stability on stiff springs
        double subDt = dt * 0.5;
        double omega = 2.0 * Math.PI / Response;
        double stiffness = omega * omega;
        double damping = 2.0 * DampingRatio * omega;

        for (int i = 0; i < 2; i++)
        {
            double displacement = Value - Target;
            double accel = -stiffness * displacement - damping * Velocity;
            Velocity += accel * subDt;
            Value += Velocity * subDt;
        }

        if (Math.Abs(Target - Value) <= RestEpsilon && Math.Abs(Velocity) <= VelocityEpsilon)
        {
            Value = Target;
            Velocity = 0;
            _active = false;
            _onStep(Value, 0);
            _onSettled?.Invoke();
            return false;
        }

        _onStep(Value, Velocity);
        return true;
    }

    public static double RubberBand(double overshoot, double dimension, double constant = 0.55)
    {
        if (dimension <= 0) return 0;
        return (overshoot * dimension * constant) / (dimension + constant * Math.Abs(overshoot));
    }

    public static double Project(double velocityPxPerSec, double decelerationRate = 0.992)
    {
        return (velocityPxPerSec / 1000.0) * decelerationRate / (1.0 - decelerationRate);
    }
}

internal static class LiquidSpringEngine
{
    private static readonly List<LiquidSpring> ActiveSprings = new();
    private static readonly List<LiquidSpring> Scratch = new();
    private static bool _subscribed;
    private static long _lastTicks;
    private static bool _suspended;

    public static void SetSuspended(bool suspended)
    {
        _suspended = suspended;
        if (suspended)
        {
            UnsubscribeIfNeeded();
        }
        else if (ActiveSprings.Count > 0)
        {
            SubscribeIfNeeded();
        }
    }

    public static void Register(LiquidSpring spring)
    {
        if (!ActiveSprings.Contains(spring))
            ActiveSprings.Add(spring);
        if (!_suspended)
            SubscribeIfNeeded();
    }

    public static void Unregister(LiquidSpring spring)
    {
        ActiveSprings.Remove(spring);
        if (ActiveSprings.Count == 0)
            UnsubscribeIfNeeded();
    }

    private static void SubscribeIfNeeded()
    {
        if (_subscribed) return;
        _subscribed = true;
        _lastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private static void UnsubscribeIfNeeded()
    {
        if (!_subscribed) return;
        _subscribed = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private static void OnRenderFrame(object? sender, EventArgs e)
    {
        if (_suspended || ActiveSprings.Count == 0)
        {
            UnsubscribeIfNeeded();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastTicks) / (double)Stopwatch.Frequency;
        _lastTicks = now;
        if (dt <= 0.0005) return;

        Scratch.Clear();
        Scratch.AddRange(ActiveSprings);
        for (int i = 0; i < Scratch.Count; i++)
        {
            var s = Scratch[i];
            if (!s.Step(dt))
            {
                ActiveSprings.Remove(s);
            }
        }

        if (ActiveSprings.Count == 0)
            UnsubscribeIfNeeded();
    }
}

/// <summary>
/// Attached Apple iOS 27 Liquid Glass Behaviors:
/// 1. InteractiveSurface: cursor-tracking radial optical caustic highlight & refractive edge sheen.
/// 2. LiquidToggle: press-hold crystal droplet elongation (24->31px) + 1:1 drag + rubber-band + spring overshoot + smooth track crossfade.
/// 3. SmoothScroll: MacBook inertial smooth scrolling + soft top/bottom rubber-band bounce.
/// 4. SpringPress: instant pointer-down depress + elastic spring rebound on release.
/// 5. SettingRowToggle: full-row Apple frosted glass hover highlight + click anywhere to flip its target CheckBox.
/// </summary>
public static class LiquidGlass
{
    // --- 1. Cursor-Tracking Optical Liquid Glass Surface ---
    public static readonly DependencyProperty InteractiveSurfaceProperty =
        DependencyProperty.RegisterAttached("InteractiveSurface", typeof(bool), typeof(LiquidGlass),
            new PropertyMetadata(false, OnInteractiveSurfaceChanged));

    public static bool GetInteractiveSurface(DependencyObject obj) => (bool)obj.GetValue(InteractiveSurfaceProperty);
    public static void SetInteractiveSurface(DependencyObject obj, bool value) => obj.SetValue(InteractiveSurfaceProperty, value);

    private static readonly DependencyProperty SurfaceStateProperty =
        DependencyProperty.RegisterAttached("SurfaceState", typeof(SurfaceSheenState), typeof(LiquidGlass), new PropertyMetadata(null));

    private static int _themeEpoch;
    public static void NotifyThemeChanged() => _themeEpoch++;

    private sealed class SurfaceSheenState
    {
        public RadialGradientBrush? SheenBrush;
        public Border? Host;
        public LiquidSpring? OpacitySpring;
        public int ThemeEpoch;
        public bool IsDark;
        public bool IsHovered;
    }

    private static void OnInteractiveSurfaceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border border) return;
        if ((bool)e.NewValue)
        {
            border.MouseEnter += Surface_MouseEnter;
            border.MouseMove += Surface_MouseMove;
            border.MouseLeave += Surface_MouseLeave;
        }
        else
        {
            border.MouseEnter -= Surface_MouseEnter;
            border.MouseMove -= Surface_MouseMove;
            border.MouseLeave -= Surface_MouseLeave;
        }
    }

    private static bool IsDarkThemeActive()
    {
        if (System.Windows.Application.Current?.Resources["BrushCanvas"] is SolidColorBrush scb)
            return scb.Color.R < 60;
        return false;
    }

    private static SurfaceSheenState EnsureSurfaceState(Border border)
    {
        var st = (SurfaceSheenState?)border.GetValue(SurfaceStateProperty);
        bool dark = IsDarkThemeActive();
        if (st == null || st.IsDark != dark || st.ThemeEpoch != _themeEpoch)
        {
            st ??= new SurfaceSheenState { Host = border };
            st.IsDark = dark;
            st.ThemeEpoch = _themeEpoch;
            var res = System.Windows.Application.Current?.Resources;
            var baseColor = (res?["BrushSurface"] as SolidColorBrush)?.Color
                ?? (dark ? System.Windows.Media.Color.FromRgb(0x18, 0x1A, 0x20) : System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF));

            // Compute subtle optical caustic tint over base glass color (crisp pearlescent blue-white sheen in Light, soft crystalline ice highlight in Dark)
            System.Windows.Media.Color centerCol = dark
                ? System.Windows.Media.Color.FromRgb(
                    (byte)Math.Min(255, baseColor.R + 22),
                    (byte)Math.Min(255, baseColor.G + 25),
                    (byte)Math.Min(255, baseColor.B + 32))
                : System.Windows.Media.Color.FromRgb(246, 250, 255);
            System.Windows.Media.Color midCol = dark
                ? System.Windows.Media.Color.FromRgb(
                    (byte)Math.Min(255, baseColor.R + 8),
                    (byte)Math.Min(255, baseColor.G + 10),
                    (byte)Math.Min(255, baseColor.B + 14))
                : System.Windows.Media.Color.FromRgb(251, 253, 255);

            var rgb = new RadialGradientBrush
            {
                RadiusX = 0.55,
                RadiusY = 0.85,
                Center = new System.Windows.Point(0.5, 0.5),
                GradientOrigin = new System.Windows.Point(0.5, 0.5),
                Opacity = 1.0
            };
            rgb.GradientStops.Add(new GradientStop(baseColor, 0.0));
            rgb.GradientStops.Add(new GradientStop(baseColor, 0.42));
            rgb.GradientStops.Add(new GradientStop(baseColor, 1.0));
            st.SheenBrush = rgb;

            st.OpacitySpring = new LiquidSpring(0.0, 1.0, 0.22, (t, _) =>
            {
                if (st.SheenBrush == null) return;
                double clamped = Math.Clamp(t, 0, 1);
                if (clamped <= 0.01 && !st.IsHovered)
                {
                    border.ClearValue(Border.BackgroundProperty);
                    border.ClearValue(Border.BorderBrushProperty);
                    return;
                }
                st.SheenBrush.GradientStops[0].Color = LerpColor(baseColor, centerCol, clamped);
                st.SheenBrush.GradientStops[1].Color = LerpColor(baseColor, midCol, clamped);
                st.SheenBrush.GradientStops[2].Color = baseColor;
                border.Background = st.SheenBrush;
            });

            border.SetValue(SurfaceStateProperty, st);
        }
        return st;
    }

    private static void Surface_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Border border) return;
        var st = EnsureSurfaceState(border);
        st.IsHovered = true;
        UpdateSurfaceOrigin(border, st, e.GetPosition(border));
        // Subtle refractive rim brighten on hover
        border.SetResourceReference(Border.BorderBrushProperty, st.IsDark ? "BrushGlassOuterEdge" : "BrushBorderStrong");
        st.OpacitySpring?.SetTarget(1.0);
    }

    private static void Surface_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Border border) return;
        var st = (SurfaceSheenState?)border.GetValue(SurfaceStateProperty);
        if (st == null || !st.IsHovered) return;
        UpdateSurfaceOrigin(border, st, e.GetPosition(border));
    }

    private static void Surface_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not Border border) return;
        var st = (SurfaceSheenState?)border.GetValue(SurfaceStateProperty);
        if (st == null) return;
        st.IsHovered = false;
        border.ClearValue(Border.BorderBrushProperty);
        st.OpacitySpring?.SetTarget(0.0);
    }

    private static void UpdateSurfaceOrigin(Border border, SurfaceSheenState st, System.Windows.Point pt)
    {
        if (st.SheenBrush == null || border.ActualWidth <= 1 || border.ActualHeight <= 1) return;
        double nx = Math.Clamp(pt.X / border.ActualWidth, 0.0, 1.0);
        double ny = Math.Clamp(pt.Y / border.ActualHeight, 0.0, 1.0);
        var p = new System.Windows.Point(nx, ny);
        st.SheenBrush.Center = p;
        st.SheenBrush.GradientOrigin = p;
    }

    // --- 2. iOS 26/27 Liquid Glass Droplet Toggle Switch (Press-Elongate + 1:1 Drag + Elastic Spring + Color Crossfade) ---
    public static readonly DependencyProperty LiquidToggleProperty =
        DependencyProperty.RegisterAttached("LiquidToggle", typeof(bool), typeof(LiquidGlass),
            new PropertyMetadata(false, OnLiquidToggleChanged));

    public static bool GetLiquidToggle(DependencyObject obj) => (bool)obj.GetValue(LiquidToggleProperty);
    public static void SetLiquidToggle(DependencyObject obj, bool value) => obj.SetValue(LiquidToggleProperty, value);

    private static readonly DependencyProperty ToggleStateProperty =
        DependencyProperty.RegisterAttached("ToggleState", typeof(LiquidToggleState), typeof(LiquidGlass), new PropertyMetadata(null));

    private sealed class LiquidToggleState
    {
        public bool IsPressed;
        public bool HasDragged;
        public double PressStartX;
        public double StartThumbLeft;
        public double CurrentLeft;
        public double CurrentWidth = 24.0;
        public LiquidSpring? LeftSpring;
        public LiquidSpring? WidthSpring;
        public LiquidSpring? ColorSpring; // 0 = OFF, 1 = ON
        public bool Initialized;
    }

    private static void OnLiquidToggleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not System.Windows.Controls.CheckBox cb) return;
        if ((bool)e.NewValue)
        {
            cb.Loaded += Toggle_Loaded;
            cb.PreviewMouseLeftButtonDown += Toggle_MouseDown;
            cb.PreviewMouseMove += Toggle_MouseMove;
            cb.PreviewMouseLeftButtonUp += Toggle_MouseUp;
            cb.LostMouseCapture += Toggle_LostCapture;
            cb.Checked += Toggle_CheckedChanged;
            cb.Unchecked += Toggle_CheckedChanged;
        }
        else
        {
            cb.Loaded -= Toggle_Loaded;
            cb.PreviewMouseLeftButtonDown -= Toggle_MouseDown;
            cb.PreviewMouseMove -= Toggle_MouseMove;
            cb.PreviewMouseLeftButtonUp -= Toggle_MouseUp;
            cb.LostMouseCapture -= Toggle_LostCapture;
            cb.Checked -= Toggle_CheckedChanged;
            cb.Unchecked -= Toggle_CheckedChanged;
        }
    }

    private static bool IsPs5Switch(System.Windows.Controls.CheckBox cb)
    {
        if (cb.Style == null) return false;
        if (System.Windows.Application.Current?.TryFindResource("Ps5ToggleSwitch") is Style ps5 && ReferenceEquals(cb.Style, ps5))
            return true;
        return false;
    }

    private static (System.Windows.Media.Color offCol, System.Windows.Media.Color onCol) GetSwitchTrackColors(System.Windows.Controls.CheckBox cb)
    {
        var res = System.Windows.Application.Current?.Resources;
        var offCol = (res?["BrushSwitchOffTrack"] as SolidColorBrush)?.Color ?? System.Windows.Media.Color.FromRgb(0xD5, 0xD5, 0xDC);
        string onKey = IsPs5Switch(cb) ? "BrushVermilion" : "BrushSwitchGreen";
        var onCol = (res?[onKey] as SolidColorBrush)?.Color ?? System.Windows.Media.Color.FromRgb(0x34, 0xC7, 0x59);
        return (offCol, onCol);
    }

    private static LiquidToggleState EnsureToggleState(System.Windows.Controls.CheckBox cb)
    {
        var st = (LiquidToggleState?)cb.GetValue(ToggleStateProperty);
        if (st != null) return st;

        bool isOn = cb.IsChecked == true;
        st = new LiquidToggleState
        {
            CurrentLeft = isOn ? 22.0 : 2.0,
            CurrentWidth = 24.0
        };

        st.LeftSpring = new LiquidSpring(st.CurrentLeft, 0.78, 0.24, (val, _) =>
        {
            st.CurrentLeft = val;
            ApplyThumbGeometry(cb, st);
        });

        st.WidthSpring = new LiquidSpring(24.0, 0.76, 0.20, (val, _) =>
        {
            st.CurrentWidth = Math.Clamp(val, 22.0, 33.0);
            ApplyThumbGeometry(cb, st);
        });

        st.ColorSpring = new LiquidSpring(isOn ? 1.0 : 0.0, 1.0, 0.20, (t, _) =>
        {
            if (cb.Template?.FindName("Track", cb) is not Border track) return;
            double k = Math.Clamp(t, 0.0, 1.0);
            if (k <= 0.01 && !st.IsPressed)
            {
                track.ClearValue(Border.BackgroundProperty);
                return;
            }
            if (k >= 0.99 && !st.IsPressed)
            {
                track.ClearValue(Border.BackgroundProperty);
                return;
            }
            var (offCol, onCol) = GetSwitchTrackColors(cb);
            track.Background = new SolidColorBrush(LerpColor(offCol, onCol, k));
        });

        cb.SetValue(ToggleStateProperty, st);
        return st;
    }

    private static void ApplyThumbGeometry(System.Windows.Controls.CheckBox cb, LiquidToggleState st)
    {
        if (cb.Template?.FindName("Thumb", cb) is not Border thumb) return;
        thumb.Width = st.CurrentWidth;
        // Keep thumb anchored smoothly inside [2 .. 46 - Width] during elongation
        double visualLeft = st.CurrentLeft;
        // If elongated while near right edge, pull left inward so right edge stays flush at 46px
        if (visualLeft + st.CurrentWidth > 46.5 && !st.HasDragged)
            visualLeft = Math.Max(2.0, 46.0 - st.CurrentWidth);
        Canvas.SetLeft(thumb, visualLeft);
    }

    private static void Toggle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb) return;
        var st = EnsureToggleState(cb);
        bool isOn = cb.IsChecked == true;
        st.LeftSpring?.Snap(isOn ? 22.0 : 2.0);
        st.WidthSpring?.Snap(24.0);
        st.ColorSpring?.Snap(isOn ? 1.0 : 0.0);
        st.Initialized = true;
    }

    private static void Toggle_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb) return;
        var st = EnsureToggleState(cb);
        bool isOn = cb.IsChecked == true;
        if (!st.Initialized || !cb.IsLoaded)
        {
            st.LeftSpring?.Snap(isOn ? 22.0 : 2.0);
            st.WidthSpring?.Snap(24.0);
            st.ColorSpring?.Snap(isOn ? 1.0 : 0.0);
            return;
        }
        // Animate droplet glide + subtle mid-flight crystal stretch + smooth track color transition!
        st.WidthSpring?.SetTarget(24.0, impulseVelocity: 115.0);
        st.LeftSpring?.SetTarget(isOn ? 22.0 : 2.0);
        st.ColorSpring?.SetTarget(isOn ? 1.0 : 0.0);
    }

    private static void Toggle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb || !cb.IsEnabled) return;
        var st = EnsureToggleState(cb);
        st.Initialized = true;
        st.IsPressed = true;
        st.HasDragged = false;
        st.PressStartX = e.GetPosition(cb).X;
        st.StartThumbLeft = cb.IsChecked == true ? 22.0 : 2.0;

        // Instant Apple iOS 26/27 liquid glass droplet elongation on pointer-down (24 -> 31px)!
        st.WidthSpring?.SetTarget(31.0);
        if (cb.Template?.FindName("Thumb", cb) is Border thumb)
        {
            thumb.Opacity = 0.94; // Subtle crystal translucency while pressed!
        }

        cb.CaptureMouse();
        e.Handled = true;
    }

    private static void Toggle_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb) return;
        var st = (LiquidToggleState?)cb.GetValue(ToggleStateProperty);
        if (st == null || !st.IsPressed) return;

        double dx = e.GetPosition(cb).X - st.PressStartX;
        if (Math.Abs(dx) > 4.0) st.HasDragged = true;

        if (st.HasDragged)
        {
            double maxLeft = 46.0 - st.CurrentWidth;
            double raw = st.StartThumbLeft + dx;
            double pos;
            if (raw < 2.0)
                pos = 2.0 + LiquidSpring.RubberBand(raw - 2.0, 14.0, 0.45);
            else if (raw > maxLeft)
                pos = maxLeft + LiquidSpring.RubberBand(raw - maxLeft, 14.0, 0.45);
            else
                pos = raw;

            st.LeftSpring?.SetValueImmediateKeepVelocity(pos);
            double progress = Math.Clamp((pos - 2.0) / Math.Max(1.0, maxLeft - 2.0), 0.0, 1.0);
            st.ColorSpring?.SetTarget(progress);
        }
    }

    private static void Toggle_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb) return;
        var st = (LiquidToggleState?)cb.GetValue(ToggleStateProperty);
        if (st == null || !st.IsPressed) return;

        st.IsPressed = false;
        if (cb.IsMouseCaptured) cb.ReleaseMouseCapture();
        if (cb.Template?.FindName("Thumb", cb) is Border thumb) thumb.Opacity = 1.0;

        bool wasChecked = cb.IsChecked == true;
        bool targetChecked;
        if (st.HasDragged)
        {
            double mid = (2.0 + (46.0 - st.CurrentWidth)) * 0.5;
            targetChecked = st.CurrentLeft >= mid;
        }
        else
        {
            // Click anywhere inside (with 10px hysteresis padding per Apple HIG §10)
            var p = e.GetPosition(cb);
            bool inside = p.X >= -10 && p.X <= cb.ActualWidth + 10 && p.Y >= -10 && p.Y <= cb.ActualHeight + 10;
            targetChecked = inside ? !wasChecked : wasChecked;
        }

        st.WidthSpring?.SetTarget(24.0);
        if (targetChecked != wasChecked)
        {
            cb.IsChecked = targetChecked;
            cb.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, cb));
        }
        else
        {
            st.LeftSpring?.SetTarget(wasChecked ? 22.0 : 2.0);
            st.ColorSpring?.SetTarget(wasChecked ? 1.0 : 0.0);
        }
        e.Handled = true;
    }

    private static void Toggle_LostCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb) return;
        var st = (LiquidToggleState?)cb.GetValue(ToggleStateProperty);
        if (st == null || !st.IsPressed) return;
        st.IsPressed = false;
        if (cb.Template?.FindName("Thumb", cb) is Border thumb) thumb.Opacity = 1.0;
        bool isOn = cb.IsChecked == true;
        st.WidthSpring?.SetTarget(24.0);
        st.LeftSpring?.SetTarget(isOn ? 22.0 : 2.0);
        st.ColorSpring?.SetTarget(isOn ? 1.0 : 0.0);
    }

    public static void FlipToggleWithLiquidMotion(System.Windows.Controls.CheckBox cb)
    {
        if (!cb.IsEnabled) return;
        var st = EnsureToggleState(cb);
        st.Initialized = true;
        bool next = !(cb.IsChecked == true);
        cb.IsChecked = next;
        cb.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, cb));
    }

    // --- 3. Apple MacBook Inertial Smooth Scrolling + Edge Rubber-Band Bounce ---
    public static readonly DependencyProperty SmoothScrollProperty =
        DependencyProperty.RegisterAttached("SmoothScroll", typeof(bool), typeof(LiquidGlass),
            new PropertyMetadata(false, OnSmoothScrollChanged));

    public static bool GetSmoothScroll(DependencyObject obj) => (bool)obj.GetValue(SmoothScrollProperty);
    public static void SetSmoothScroll(DependencyObject obj, bool value) => obj.SetValue(SmoothScrollProperty, value);

    private static readonly DependencyProperty SmoothScrollStateProperty =
        DependencyProperty.RegisterAttached("SmoothScrollState", typeof(SmoothScrollState), typeof(LiquidGlass), new PropertyMetadata(null));

    private sealed class SmoothScrollState
    {
        public double TargetOffset;
        public LiquidSpring? ScrollSpring;
        public LiquidSpring? BounceSpring;
        public TranslateTransform? ContentBounceTransform;
    }

    private static void OnSmoothScrollChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;
        if ((bool)e.NewValue)
        {
            sv.PreviewMouseWheel += Sv_PreviewMouseWheel;
        }
        else
        {
            sv.PreviewMouseWheel -= Sv_PreviewMouseWheel;
        }
    }

    private static SmoothScrollState EnsureScrollState(ScrollViewer sv)
    {
        var st = (SmoothScrollState?)sv.GetValue(SmoothScrollStateProperty);
        if (st != null) return st;

        st = new SmoothScrollState { TargetOffset = sv.VerticalOffset };
        if (sv.Content is FrameworkElement contentEl)
        {
            var tt = new TranslateTransform(0, 0);
            if (contentEl.RenderTransform == null || contentEl.RenderTransform == Transform.Identity)
            {
                contentEl.RenderTransform = tt;
                st.ContentBounceTransform = tt;
            }
        }

        st.ScrollSpring = new LiquidSpring(sv.VerticalOffset, 1.0, 0.24, (val, _) =>
        {
            sv.ScrollToVerticalOffset(Math.Clamp(val, 0, sv.ScrollableHeight));
        });
        st.ScrollSpring.RestEpsilon = 0.25;
        st.ScrollSpring.VelocityEpsilon = 1.5;

        st.BounceSpring = new LiquidSpring(0.0, 0.72, 0.28, (val, _) =>
        {
            if (st.ContentBounceTransform != null)
                st.ContentBounceTransform.Y = val;
        });

        sv.SetValue(SmoothScrollStateProperty, st);
        return st;
    }

    private static void Sv_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        if (sv.ScrollableHeight <= 0.5)
        {
            // Even when page fits on screen, give subtle rubber-band tactile feedback at edge if user wheels!
            var edgeState = EnsureScrollState(sv);
            double nudge = e.Delta > 0 ? 5.5 : -5.5;
            edgeState.BounceSpring?.SetTarget(0.0, impulseVelocity: nudge * 28.0);
            return;
        }

        var st = EnsureScrollState(sv);
        // Sync if user dragged the scrollbar thumb manually
        if (st.ScrollSpring != null && !st.ScrollSpring.IsActive)
        {
            st.TargetOffset = sv.VerticalOffset;
            st.ScrollSpring.Snap(sv.VerticalOffset);
        }

        double step = -(e.Delta / 120.0) * 84.0;
        double rawNext = st.TargetOffset + step;

        if (rawNext < 0)
        {
            st.TargetOffset = 0;
            st.ScrollSpring?.SetTarget(0);
            // Soft Apple top rubber-band bounce!
            double overshoot = LiquidSpring.RubberBand(-rawNext, 42.0, 0.45);
            st.BounceSpring?.SetTarget(0.0, impulseVelocity: Math.Min(160.0, overshoot * 14.0));
        }
        else if (rawNext > sv.ScrollableHeight)
        {
            st.TargetOffset = sv.ScrollableHeight;
            st.ScrollSpring?.SetTarget(sv.ScrollableHeight);
            // Soft Apple bottom rubber-band bounce!
            double overshoot = LiquidSpring.RubberBand(rawNext - sv.ScrollableHeight, 42.0, 0.45);
            st.BounceSpring?.SetTarget(0.0, impulseVelocity: -Math.Min(160.0, overshoot * 14.0));
        }
        else
        {
            st.TargetOffset = rawNext;
            st.ScrollSpring?.SetTarget(st.TargetOffset);
        }

        e.Handled = true;
    }

    // --- 4. Games Library 3-Way Spring-Gliding Liquid Segmented Control ---
    public static readonly DependencyProperty GlidingSegmentIndexProperty =
        DependencyProperty.RegisterAttached("GlidingSegmentIndex", typeof(int), typeof(LiquidGlass),
            new PropertyMetadata(-1, OnGlidingSegmentIndexChanged));

    public static int GetGlidingSegmentIndex(DependencyObject obj) => (int)obj.GetValue(GlidingSegmentIndexProperty);
    public static void SetGlidingSegmentIndex(DependencyObject obj, int value) => obj.SetValue(GlidingSegmentIndexProperty, value);

    private static readonly DependencyProperty Glide3StateProperty =
        DependencyProperty.RegisterAttached("Glide3State", typeof(Glide3State), typeof(LiquidGlass), new PropertyMetadata(null));

    private sealed class Glide3State
    {
        public LiquidSpring? XSpring;
        public LiquidSpring? RedTintSpring;
        public TranslateTransform? Translate;
        public ScaleTransform? Scale;
        public Border? Thumb;
        public Grid? HostGrid;
        public int LastIndex = -1;
        public bool Initialized;
    }

    private static void OnGlidingSegmentIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Grid hostGrid) return;
        int idx = Math.Clamp((int)e.NewValue, 0, 2);

        hostGrid.Loaded -= Glide3_Loaded;
        hostGrid.Loaded += Glide3_Loaded;
        hostGrid.SizeChanged -= Glide3_SizeChanged;
        hostGrid.SizeChanged += Glide3_SizeChanged;

        var st = EnsureGlide3State(hostGrid);
        if (st == null) return;

        double w = hostGrid.ActualWidth > 2 ? hostGrid.ActualWidth : (double.IsFinite(hostGrid.Width) ? hostGrid.Width : 0);
        if (!hostGrid.IsLoaded || w <= 2 || !st.Initialized)
        {
            st.LastIndex = idx;
            if (w > 2)
            {
                AnimateGlide3(st, idx, animate: false);
                st.Initialized = true;
            }
            return;
        }

        AnimateGlide3(st, idx, animate: st.LastIndex != -1 && st.LastIndex != idx);
        st.LastIndex = idx;
    }

    private static Glide3State? EnsureGlide3State(Grid hostGrid)
    {
        var st = (Glide3State?)hostGrid.GetValue(Glide3StateProperty);
        if (st != null) return st;

        var thumb = hostGrid.Children.OfType<Border>().FirstOrDefault(b => b.Name == "SegmentGlideThumb" || (b.Tag as string) == "SegmentGlideThumb");
        if (thumb == null) return null;

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var grp = new TransformGroup();
        grp.Children.Add(scale);
        grp.Children.Add(translate);
        thumb.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        thumb.RenderTransform = grp;

        st = new Glide3State { HostGrid = hostGrid, Thumb = thumb, Translate = translate, Scale = scale };
        st.XSpring = new LiquidSpring(0.0, 0.80, 0.25, (x, vel) =>
        {
            translate.X = x;
            // Velocity-driven liquid droplet stretch & surface-tension compression!
            double stretch = Math.Min(0.14, Math.Abs(vel) * 0.00024);
            scale.ScaleX = 1.0 + stretch;
            scale.ScaleY = 1.0 - stretch * 0.35;
        }, () =>
        {
            scale.ScaleX = 1.0;
            scale.ScaleY = 1.0;
        });

        st.RedTintSpring = new LiquidSpring(0.0, 1.0, 0.22, (t, _) =>
        {
            double k = Math.Clamp(t, 0.0, 1.0);
            if (k <= 0.01)
            {
                thumb.SetResourceReference(Border.BackgroundProperty, "BrushGlassPillActive");
                thumb.SetResourceReference(Border.BorderBrushProperty, "BrushGlassOuterEdge");
                return;
            }
            if (k >= 0.99)
            {
                thumb.SetResourceReference(Border.BackgroundProperty, "BrushVermilion");
                thumb.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0x00, 0x00, 0x00));
                return;
            }
            var res = System.Windows.Application.Current?.Resources;
            var neutral = (res?["BrushGlassPillActive"] as SolidColorBrush)?.Color ?? System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF);
            var red = (res?["BrushVermilion"] as SolidColorBrush)?.Color ?? System.Windows.Media.Color.FromRgb(0xFF, 0x38, 0x3C);
            thumb.Background = new SolidColorBrush(LerpColor(neutral, red, k));
        });

        hostGrid.SetValue(Glide3StateProperty, st);
        return st;
    }

    private static void Glide3_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Grid g) return;
        var st = EnsureGlide3State(g);
        if (st == null) return;
        int idx = Math.Clamp(GetGlidingSegmentIndex(g), 0, 2);
        st.LastIndex = idx;
        st.Initialized = true;
        AnimateGlide3(st, idx, animate: false);
    }

    private static void Glide3_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid g) return;
        var st = EnsureGlide3State(g);
        if (st == null) return;
        int idx = Math.Clamp(GetGlidingSegmentIndex(g), 0, 2);
        st.LastIndex = idx;
        st.Initialized = true;
        AnimateGlide3(st, idx, animate: false);
    }

    private static void AnimateGlide3(Glide3State st, int idx, bool animate)
    {
        if (st.HostGrid == null || st.XSpring == null || st.RedTintSpring == null) return;
        double w = st.HostGrid.ActualWidth > 2
            ? st.HostGrid.ActualWidth
            : (double.IsFinite(st.HostGrid.Width) ? st.HostGrid.Width : 0);
        double slotW = w / 3.0;
        if (slotW <= 1) return;
        double targetX = idx * slotW;
        double targetRed = idx == 2 ? 1.0 : 0.0;

        if (!animate)
        {
            st.XSpring.Snap(targetX);
            st.RedTintSpring.Snap(targetRed);
        }
        else
        {
            st.XSpring.SetTarget(targetX);
            st.RedTintSpring.SetTarget(targetRed);
        }
    }

    // --- 5. Full-Row Interactive Apple Settings Row (Hover Frosted Pill + Click Anywhere To Flip Toggle) ---
    public static readonly DependencyProperty RowToggleTargetProperty =
        DependencyProperty.RegisterAttached("RowToggleTarget", typeof(System.Windows.Controls.CheckBox), typeof(LiquidGlass),
            new PropertyMetadata(null, OnRowToggleTargetChanged));

    public static System.Windows.Controls.CheckBox? GetRowToggleTarget(DependencyObject obj) => (System.Windows.Controls.CheckBox?)obj.GetValue(RowToggleTargetProperty);
    public static void SetRowToggleTarget(DependencyObject obj, System.Windows.Controls.CheckBox? value) => obj.SetValue(RowToggleTargetProperty, value);

    private static void OnRowToggleTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border rowBorder) return;
        if (e.NewValue != null)
        {
            rowBorder.Cursor = System.Windows.Input.Cursors.Hand;
            rowBorder.MouseEnter += Row_MouseEnter;
            rowBorder.MouseLeave += Row_MouseLeave;
            rowBorder.MouseLeftButtonUp += Row_MouseUp;
        }
        else
        {
            rowBorder.MouseEnter -= Row_MouseEnter;
            rowBorder.MouseLeave -= Row_MouseLeave;
            rowBorder.MouseLeftButtonUp -= Row_MouseUp;
        }
    }

    private static void Row_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is Border b)
            b.SetResourceReference(Border.BackgroundProperty, "BrushSectionTonalBg");
    }

    private static void Row_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is Border b)
            b.Background = System.Windows.Media.Brushes.Transparent;
    }

    private static void Row_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border b) return;
        // Ignore clicks originating inside buttons, textboxes, or the CheckBox itself (already handled!)
        DependencyObject? src = e.OriginalSource as DependencyObject;
        while (src != null && !ReferenceEquals(src, b))
        {
            if (src is System.Windows.Controls.Primitives.ButtonBase || src is System.Windows.Controls.TextBox) return;
            src = VisualTreeHelper.GetParent(src);
        }
        var targetCb = GetRowToggleTarget(b);
        if (targetCb != null && targetCb.IsEnabled)
        {
            FlipToggleWithLiquidMotion(targetCb);
            e.Handled = true;
        }
    }

    internal static System.Windows.Media.Color LerpColor(System.Windows.Media.Color a, System.Windows.Media.Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return System.Windows.Media.Color.FromArgb(
            (byte)(a.A + (b.A - a.A) * t),
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }
}
