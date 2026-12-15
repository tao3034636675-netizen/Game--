using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace FullThrottleGameMode;

internal enum TrayVisualState
{
    Idle = 0,
    NormalBoost = 1,
    ExtremePs5 = 2
}

internal static class TrayIconGenerator
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon CreateStatusIcon(TrayVisualState state)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var (bgTop, bgBottom, rimColor) = state switch
        {
            TrayVisualState.ExtremePs5 => (
                Color.FromArgb(255, 56, 60),
                Color.FromArgb(215, 32, 37),
                Color.FromArgb(255, 204, 200)),
            TrayVisualState.NormalBoost => (
                Color.FromArgb(255, 141, 40),
                Color.FromArgb(224, 110, 12),
                Color.FromArgb(255, 226, 178)),
            _ => (
                Color.FromArgb(43, 166, 255),
                Color.FromArgb(0, 102, 214),
                Color.FromArgb(196, 224, 255))
        };

        using var path = CreateRoundedRect(2.5f, 2.5f, 27f, 27f, 8.5f);
        using var bgBrush = new LinearGradientBrush(new PointF(0, 2), new PointF(0, 30), bgTop, bgBottom);
        using var rimPen = new Pen(rimColor, 1.6f);
        g.FillPath(bgBrush, path);
        g.DrawPath(rimPen, path);

        if (state == TrayVisualState.ExtremePs5)
        {
            // Crisp console D-pad / turbine geometric emblem + precision bolt
            using var innerRing = new Pen(Color.FromArgb(110, 255, 255, 255), 1.4f);
            g.DrawEllipse(innerRing, 6.2f, 6.2f, 19.6f, 19.6f);
        }

        PointF[] bolt =
        {
            new(18.2f, 6.2f),
            new(10.2f, 16.8f),
            new(15.6f, 16.8f),
            new(13.8f, 25.8f),
            new(22.2f, 14.6f),
            new(16.8f, 14.6f)
        };
        using var boltBrush = new SolidBrush(Color.White);
        g.FillPolygon(boltBrush, bolt);

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var gp = new GraphicsPath();
        float d = r * 2f;
        gp.AddArc(x, y, d, d, 180, 90);
        gp.AddArc(x + w - d, y, d, d, 270, 90);
        gp.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        gp.AddArc(x, y + h - d, d, d, 90, 90);
        gp.CloseFigure();
        return gp;
    }
}
