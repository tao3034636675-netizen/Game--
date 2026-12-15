using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FullThrottleGameMode.Core;
using FullThrottleGameMode.Native;

namespace FullThrottleGameMode;

public partial class MiniHudWindow : Window
{
    private static readonly SolidColorBrush Ps5PillBrush = CreateFrozenBrush(255, 56, 60);     // iOS 27 System Red
    private static readonly SolidColorBrush NormalPillBrush = CreateFrozenBrush(0, 136, 255);  // iOS 27 System Blue
    private static readonly SolidColorBrush HealthyGreenBrush = CreateFrozenBrush(48, 209, 88);// iOS 27 System Green
    private static readonly SolidColorBrush AlertRedBrush = CreateFrozenBrush(255, 89, 80);
    private static readonly Geometry GeoConsole = Geometry.Parse("M6 8.5H18C20.2 8.5 21.8 10.4 21.4 12.6L20.3 18C19.9 19.7 17.9 20.3 16.7 19.1L14.5 16.8H9.5L7.3 19.1C6.1 20.3 4.1 19.7 3.7 18L2.6 12.6C2.2 10.4 3.8 8.5 6 8.5ZM8.5 11.2V14.8M6.7 13H10.3M15.8 12A0.9 0.9 0 1 0 15.8 13.8A0.9 0.9 0 1 0 15.8 12ZM18.2 13.2A0.9 0.9 0 1 0 18.2 15A0.9 0.9 0 1 0 18.2 13.2Z");
    private static readonly Geometry GeoBolt = Geometry.Parse("M13 2L4 14H11.5L10.5 22L20 10H12.5L13 2Z");

    public MiniHudWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Native.MakeWindowClickThroughOverlay(hwnd);
            // Force software composition so HUD consumes 0.0 MB Dedicated GPU VRAM in 3A games!
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is HwndTarget target)
            {
                target.RenderMode = RenderMode.SoftwareOnly;
            }
            PositionTopCenter();
        };
        SizeChanged += (_, _) => PositionTopCenter();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public void ShowAnimated()
    {
        if (!IsVisible)
        {
            HudCapsule.Opacity = 0;
            HudSlide.Y = -14;
            Show();
            PositionTopCenter();

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            HudCapsule.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            HudSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-14, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        }
    }

    public void PositionTopCenter()
    {
        if (Left < -1000) return; // keep off-screen during headless QA render
        double screenW = SystemParameters.PrimaryScreenWidth;
        double w = ActualWidth > 10 ? ActualWidth : 620;
        Left = Math.Max(10, (screenW - w) / 2.0);
        Top = 6;
    }

    public void UpdateHud(string gameName, BoostMode mode, TelemetrySnapshot s)
    {
        bool isPs5 = mode == BoostMode.ExtremePs5;
        ModePill.Background = isPs5 ? Ps5PillBrush : NormalPillBrush;
        TxtHudMode.Text = isPs5 ? "PS5 极限" : "普通满血";
        if (isPs5)
        {
            HudIconPath.Data = GeoConsole;
            HudIconPath.Fill = System.Windows.Media.Brushes.Transparent;
            HudIconPath.Stroke = System.Windows.Media.Brushes.White;
            HudIconPath.StrokeThickness = 1.75;
        }
        else
        {
            HudIconPath.Data = GeoBolt;
            HudIconPath.Fill = System.Windows.Media.Brushes.White;
            HudIconPath.Stroke = System.Windows.Media.Brushes.Transparent;
            HudIconPath.StrokeThickness = 0;
        }

        string shortGame = string.IsNullOrWhiteSpace(gameName)
            ? "游戏护航"
            : (gameName.Length > 14 ? gameName[..14] : gameName);
        TxtHudGame.Text = shortGame;

        double pGhz = (s.CpuPeakPCoreMhz > 0 ? s.CpuPeakPCoreMhz : s.CpuAvgClockMhz) / 1000.0;
        TxtHudCpu.Text = $"P核 {pGhz:F2} GHz ({s.CpuTotalLoadPct:F0}%)";

        TxtHudGpu.Text = s.IsAmdAdlActive
            ? (s.GpuHotspotTempC > 0 ? $"GPU {s.GpuPowerW} W · 热点 {s.GpuHotspotTempC}°C" : $"GPU {s.GpuPowerW} W · {s.GpuEdgeTempC}°C")
            : $"GPU {s.GpuWin3DUtilPct:F0}%";

        TxtHudVram.Text = s.GpuVramTotalMb > 0
            ? $"显存 {s.GpuVramUsedMb / 1024.0:F1}/{s.GpuVramTotalMb / 1024.0:F0} GB"
            : "显存 --";

        TxtHudTimer.Text = $"{s.TimerResolutionMs:F2}ms";

        if (s.WheaRuntimeErrorCount == 0)
        {
            TxtHudWhea.Text = "WHEA 0";
            TxtHudWhea.Foreground = HealthyGreenBrush;
        }
        else
        {
            TxtHudWhea.Text = $"WHEA {s.WheaRuntimeErrorCount}";
            TxtHudWhea.Foreground = AlertRedBrush;
        }

        PositionTopCenter();
    }
}
