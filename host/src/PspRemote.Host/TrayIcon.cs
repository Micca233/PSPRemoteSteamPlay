using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace PspRemote.Host;

/// <summary>The tray icon is drawn in code, so the exe needs no binary asset.</summary>
internal static class TrayIcon
{
    /// <param name="connected">Green badge while a PSP is connected, blue when idle.</param>
    public static Icon Create(bool connected)
    {
        using var bitmap = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var body = new SolidBrush(connected ? Color.FromArgb(46, 160, 67) : Color.FromArgb(27, 99, 191));
            using var path = new GraphicsPath();
            const int R = 8;
            path.AddArc(1, 5, R, R, 180, 90);
            path.AddArc(31 - R, 5, R, R, 270, 90);
            path.AddArc(31 - R, 27 - R, R, R, 0, 90);
            path.AddArc(1, 27 - R, R, R, 90, 90);
            path.CloseFigure();
            g.FillPath(body, path);
            g.FillRectangle(Brushes.White, 9, 10, 14, 9); // the PSP screen
            g.FillEllipse(Brushes.White, 3, 12, 4, 4);
            g.FillEllipse(Brushes.White, 25, 12, 4, 4);
        }
        IntPtr handle = bitmap.GetHicon();
        try
        {
            // Clone owns its own copy, so the GDI handle can be released right away.
            using Icon temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
