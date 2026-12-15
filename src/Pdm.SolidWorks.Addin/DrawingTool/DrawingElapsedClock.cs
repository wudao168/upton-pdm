using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace Upton.Pdm.SolidWorks.Drawing;

// 单件生成和检查可能长时间独占窗格 STA。只在已创建的专用控件上绘制秒数，
// 不泵消息、不跨线程设置控件属性，也不从计时回调访问 SOLIDWORKS。
internal sealed class DrawingElapsedClock : Control
{
    private readonly object paintGate = new();
    private readonly Stopwatch elapsed = new();
    private System.Threading.Timer timer;
    private Font clockFont;
    private Color background, foreground;
    private Rectangle area;
    private long lastSecond = -1;

    internal DrawingElapsedClock()
    {
        Visible = false;
        AccessibleName = "本批耗时";
        TabStop = false;
        AutoSize = true;
        Margin = Padding.Empty;
        Dock = DockStyle.Fill;
        SetStyle(ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
    }

    internal static string Duration(long ms) => ms < 1000 ? ms + "毫秒"
        : ms < 60000 ? (ms / 1000m).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "秒"
        : (ms / 60000) + "分" + (ms / 1000 % 60) + "秒";

    public override Size GetPreferredSize(Size proposedSize) =>
        TextRenderer.MeasureText("耗时 999分59秒", Font);

    internal void StartClock()
    {
        elapsed.Restart();
        Visible = true;
        EnablePainting();
        Refresh();
    }

    internal void StopClock()
    {
        DisablePainting();
        elapsed.Stop();
        Visible = false;
    }

    private void EnablePainting()
    {
        if (!elapsed.IsRunning || !Visible || !IsHandleCreated || timer != null) return;
        lock (paintGate)
        {
            area = ClientRectangle;
            foreground = ForeColor;
            background = BackColor;
            lastSecond = -1;
            clockFont = (Font)Font.Clone();
            timer = new System.Threading.Timer(Tick, clockFont, 1000, 1000);
        }
    }

    private void DisablePainting()
    {
        lock (paintGate)
        {
            timer?.Dispose();
            timer = null;
            clockFont?.Dispose();
            clockFont = null;
        }
    }

    private void Tick(object generation)
    {
        lock (paintGate)
        {
            // Dispose 前已排队的回调不能画到下一批或重建后的窗口。
            if (!ReferenceEquals(generation, clockFont) || lastSecond == elapsed.ElapsedMilliseconds / 1000) return;
            try
            {
                using var graphics = CreateGraphics();
                PaintTime(graphics);
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.ExternalException ||
                error is ArgumentException || error is InvalidOperationException)
            {
                // 显示设备切换时交给下一次正常重绘。
                lastSecond = -1;
            }
        }
    }

    private void PaintTime(Graphics graphics)
    {
        var seconds = elapsed.ElapsedMilliseconds / 1000;
        var text = "耗时 " + (seconds == 0 ? "0秒" : Duration(seconds * 1000));
        graphics.Clear(background);
        TextRenderer.DrawText(graphics, text, clockFont, area, foreground, background,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        lastSecond = seconds;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        lock (paintGate)
        {
            if (clockFont == null) return;
            area = ClientRectangle;
            PaintTime(e.Graphics);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) EnablePainting();
        else DisablePainting();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        EnablePainting();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        DisablePainting();
        base.OnHandleDestroyed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) DisablePainting();
        base.Dispose(disposing);
    }
}
