using System.Drawing;
using System.Windows.Forms;
using Upton.Pdm.ClientShared;

namespace Upton.Pdm.SolidWorks;

internal static class ArchiveCommandAppearance
{
    private static readonly Color Red = ColorTranslator.FromHtml(ClientActionColors.Red);
    private static readonly Color RedHover = ColorTranslator.FromHtml(ClientActionColors.RedHover);

    internal static void Apply(Button button, Color? active = null, Color? disabled = null, Color? activeForeground = null)
    {
        var background = active ?? Color.FromArgb(246, 247, 249);
        var foreground = activeForeground ?? (active.HasValue ? Color.White : Color.FromArgb(31, 49, 72));
        button.FlatStyle = FlatStyle.Flat;
        button.UseVisualStyleBackColor = false;
        button.FlatAppearance.BorderSize = 1;
        void Refresh()
        {
            var redClose = button.Enabled && button.Text == "关闭";
            button.BackColor = redClose ? Red : button.Enabled ? background : disabled ?? Color.FromArgb(242, 244, 247);
            button.ForeColor = redClose ? Color.White : button.Enabled ? foreground : Color.FromArgb(145, 155, 168);
            button.FlatAppearance.BorderColor = redClose || (button.Enabled && active.HasValue) ? button.BackColor : Color.FromArgb(205, 210, 217);
            button.FlatAppearance.MouseOverBackColor = redClose ? RedHover : button.BackColor;
            button.FlatAppearance.MouseDownBackColor = button.FlatAppearance.MouseOverBackColor;
        }
        button.EnabledChanged += (_, _) => Refresh();
        button.TextChanged += (_, _) => Refresh();
        Refresh();
    }
}
