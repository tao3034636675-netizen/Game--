using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FullThrottleGameMode.Core;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode;

public partial class ModeBannerWindow : Window
{
    private const string GeoConsole = "M6 8.5H18C20.2 8.5 21.8 10.4 21.4 12.6L20.3 18C19.9 19.7 17.9 20.3 16.7 19.1L14.5 16.8H9.5L7.3 19.1C6.1 20.3 4.1 19.7 3.7 18L2.6 12.6C2.2 10.4 3.8 8.5 6 8.5ZM8.5 11.2V14.8M6.7 13H10.3M15.8 12A0.9 0.9 0 1 0 15.8 13.8A0.9 0.9 0 1 0 15.8 12ZM18.2 13.2A0.9 0.9 0 1 0 18.2 15A0.9 0.9 0 1 0 18.2 13.2Z";
    private const string GeoBolt = "M13.5 2.5L4.8 13.8H11.5L10.3 21.5L19.2 10.2H12.5L13.5 2.5Z";
    private const string GeoCheck = "M20 6.5L9.2 17.3L4 12.1";

    private static ModeBannerWindow? _activeBanner;
    private readonly DispatcherTimer _dismissTimer;
    private bool _closingAnimated;

    public ModeBannerWindow()
    {
        InitializeComponent();
        _dismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3200) };
        _dismissTimer.Tick += (_, _) =>
        {
            _dismissTimer.Stop();
            AnimateOutAndClose();
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.MakeWindowClickThroughOverlay(hwnd);
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is HwndTarget target)
            {
                target.RenderMode = RenderMode.SoftwareOnly;
            }
            PositionTopCenter();
        };
        SizeChanged += (_, _) => PositionTopCenter();
    }

    public static ModeBannerWindow ShowTransition(BoostTransitionEventArgs args, bool holdForScreenshot = false, bool isPreview = false, string? recoveryWarning = null)
    {
        if (_activeBanner != null)
        {
            try { _activeBanner._dismissTimer.Stop(); _activeBanner.Close(); } catch { }
            _activeBanner = null;
        }

        var win = new ModeBannerWindow();
        _activeBanner = win;
        win.ConfigureContent(args, isPreview || holdForScreenshot, recoveryWarning);
        if (holdForScreenshot)
        {
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = -3200;
            win.Top = 60;
        }
        win.Show();
        if (!holdForScreenshot)
            win.PositionTopCenter();
        win.AnimateIn(holdForScreenshot);
        return win;
    }

    private void PositionTopCenter()
    {
        if (Left < -1000) return; // keep off-screen during headless QA render
        double screenW = SystemParameters.PrimaryScreenWidth;
        double w = ActualWidth > 20 ? ActualWidth : 520;
        Left = Math.Max(10, (screenW - w) / 2.0);
        Top = 4;
    }

    private void ConfigureContent(BoostTransitionEventArgs e, bool preview, string? recoveryWarning)
    {
        System.Windows.Media.Color accent;
        System.Windows.Media.Color halo;
        string geom;

        if (e.IsActivated)
        {
            bool isPs5 = e.Mode == BoostMode.ExtremePs5;
            accent = isPs5
                ? System.Windows.Media.Color.FromRgb(255, 56, 60)   // iOS 27 System Red
                : System.Windows.Media.Color.FromRgb(0, 136, 255);  // iOS 27 System Blue
            halo = isPs5
                ? System.Windows.Media.Color.FromArgb(72, 255, 56, 60)
                : System.Windows.Media.Color.FromArgb(72, 0, 136, 255);
            geom = isPs5 ? GeoConsole : GeoBolt;

            string gameLabel = string.IsNullOrWhiteSpace(e.GameName) ? "满血护航" : e.GameName;
            TxtBannerTitle.Text = isPs5
                ? $"PS5 极限主机模式已激活 · {gameLabel}"
                : $"普通满血模式已激活 · {gameLabel}";

            string freedPart = e.ReclaimedVramMb >= 25
                ? $"采样下降 {e.ReclaimedVramMb:F0} MB · "
                : "";
            string availPart = e.AvailableForGameGb > 1.0
                ? $"游戏可用 ~{e.AvailableForGameGb:F1} GB · "
                : "";
            string timerPart = e.TimerResolutionMs > 0 ? $"当前时钟 {e.TimerResolutionMs:F2}ms" : "时钟状态待确认";
            string ocPart = !string.IsNullOrWhiteSpace(e.GpuOcNote) ? $" · {e.GpuOcNote}" : "";
            TxtBannerSub.Text = $"{freedPart}{availPart}{timerPart}{ocPart}";

            TxtRightMetric.Text = isPs5
                ? (e.AvailableForGameGb > 1.0 ? $"可用 {e.AvailableForGameGb:F1}G" : "PS5 主机态")
                : "零杀冻结";
        }
        else
        {
            accent = System.Windows.Media.Color.FromRgb(48, 209, 88);   // iOS 27 System Green
            halo = System.Windows.Media.Color.FromArgb(72, 48, 209, 88);
            geom = GeoCheck;

            string gameLabel = string.IsNullOrWhiteSpace(e.GameName) ? "游戏会话" : e.GameName;
            TxtBannerTitle.Text = $"已退出 {gameLabel} · 已执行还原";
            TxtBannerSub.Text = !string.IsNullOrWhiteSpace(e.GpuOcNote)
                ? $"已恢复后台、桌面、时钟、电源，且{e.GpuOcNote}"
                : "已按记录恢复后台、桌面、时钟与电源，详情见运行日志";
            TxtRightMetric.Text = "还原已执行";
        }

        if (!string.IsNullOrWhiteSpace(recoveryWarning))
        {
            TxtBannerTitle.Text = "仍有项目待恢复 · 请查看主界面";
            TxtBannerSub.Text = recoveryWarning;
            TxtRightMetric.Text = "待恢复";
            accent = System.Windows.Media.Color.FromRgb(255, 146, 48); // iOS 27 System Orange
        }
        if (preview)
        {
            TxtBannerTitle.Text = e.IsActivated ? "动画演示 · 进入游戏模式" : "动画演示 · 退出游戏模式";
            TxtBannerSub.Text = "仅演示通知动画，未执行优化、清理或系统还原";
            TxtRightMetric.Text = "演示";
        }
        TxtBannerSub.ToolTip = TxtBannerSub.Text;
        var accentBrush = new SolidColorBrush(accent);
        accentBrush.Freeze();
        var haloBrush = new SolidColorBrush(halo);
        haloBrush.Freeze();

        IconBadge.Background = accentBrush;
        ProgressFill.Background = accentBrush;
        PulseHalo.Fill = haloBrush;
        BannerIconPath.Data = Geometry.Parse(geom);
    }

    private void AnimateIn(bool holdForScreenshot)
    {
        if (holdForScreenshot)
        {
            CapsuleRoot.Opacity = 1.0;
            CapsuleTranslate.Y = 0;
            CapsuleScale.ScaleX = 1.0;
            CapsuleScale.ScaleY = 1.0;
            BadgeScale.ScaleX = 1.0;
            BadgeScale.ScaleY = 1.0;
            HaloScale.ScaleX = 1.10;
            HaloScale.ScaleY = 1.10;
            ProgressScale.ScaleX = 0.74;
            UpdateLayout();
            return;
        }

        var springY = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 };
        var springScale = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 };
        var fastOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        CapsuleRoot.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = fastOut });
        CapsuleTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-52, 0, TimeSpan.FromMilliseconds(340)) { EasingFunction = springY });
        CapsuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.90, 1.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = springScale });
        CapsuleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.90, 1.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = springScale });

        BadgeScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = springScale });
        BadgeScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.72, 1.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = springScale });

        var pulse = new DoubleAnimation(0.88, 1.18, TimeSpan.FromMilliseconds(750))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        HaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
        HaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);

        ProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(3200)));
        _dismissTimer.Start();
    }

    private void AnimateOutAndClose()
    {
        if (_closingAnimated) return;
        _closingAnimated = true;

        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = easeIn };
        fadeOut.Completed += (_, _) =>
        {
            if (ReferenceEquals(_activeBanner, this))
                _activeBanner = null;
            try { Close(); } catch { }
        };

        CapsuleTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -44, TimeSpan.FromMilliseconds(230)) { EasingFunction = easeIn });
        CapsuleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(230)) { EasingFunction = easeIn });
        CapsuleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(230)) { EasingFunction = easeIn });
        CapsuleRoot.BeginAnimation(OpacityProperty, fadeOut);
    }
}
