using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks;

internal static class PlmTitleBarIcon
{
    private static readonly Lazy<Icon> small = new Lazy<Icon>(LoadSmallIcon);
    internal static Icon Small => small.Value;

    private static Icon LoadSmallIcon()
    {
        using var stream = typeof(PlmTitleBarIcon).Assembly.GetManifestResourceStream("Upton.Pdm.SolidWorks.Assets.PlmMonochrome.png");
        if (stream == null) return null;
        try
        {
            using var artwork = new Bitmap(stream);
            var size = SystemInformation.SmallIconSize;
            var scale = Math.Min((double)size.Width / artwork.Width, (double)size.Height / artwork.Height);
            var fitted = new Size((int)Math.Round(artwork.Width * scale), (int)Math.Round(artwork.Height * scale));
            using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                var bounds = new Rectangle((size.Width - fitted.Width) / 2, (size.Height - fitted.Height) / 2, fitted.Width, fitted.Height);
                graphics.DrawImage(artwork, bounds);
            }
            var handle = bitmap.GetHicon();
            try
            {
                using var icon = Icon.FromHandle(handle);
                return (Icon)icon.Clone();
            }
            finally { DestroyIcon(handle); }
        }
        catch (Exception error) when (error is ArgumentException || error is ExternalException)
        {
            PluginDiagnosticLog.Record("窗口图标", error.ToString());
            return null;
        }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}
