using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

internal static partial class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static void PropertyCardButtonChecks(Form host)
    {
        var oldCard = Card("原卡", "型号");
        var newCard = Card("新卡", "型号", "规格");
        var visible = Item("当前零件", oldCard);
        var unread = Item("当前待读", oldCard);
        var hidden = Item("另外零件", oldCard);
        Call(unread, "SetUnreadProperties", (object)new[] { "型号" });
        Call(hidden, "SetPropertyValue", "型号", "隐藏草稿");
        var items = Array.CreateInstance(Type("BatchPropertyEditItem"), 3);
        items.SetValue(visible, 0);
        items.SetValue(unread, 1);
        items.SetValue(hidden, 2);
        var calls = new List<object[]>();
        Func<IEnumerable, bool, Action<string, int, int>, string> execute = (selection, cards, progress) =>
        {
            Require(cards, "设置按钮误触发了批量写入");
            calls.Add(selection.Cast<object>().ToArray());
            return "已完成";
        };
        using var dialog = (Form)New("BatchPropertyEditDialog", items, Array.CreateInstance(Type("PropertyWritebackPreviewItem"), 0),
            0, Enum.Parse(Type("PropertyOperationMode"), "BatchEdit"), null, null, null, execute, null, null, null, null, host.Handle);
        dialog.Show(host);
        Application.DoEvents();
        var button = (Button)Field(dialog, "setPropertyCard");
        var row = (TableLayoutPanel)button.Parent;
        Require(row.GetColumn(button) == 4 && row.GetControlFromPosition(5, 0).Text == "读取属性卡" && button.Enabled,
            "设置属性卡应能在类型下拉框后直接点击");
        IEnumerable<Control> Controls(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Controls(c)));
        Require(Controls(dialog).Count(c => c.Text == "设置属性卡") == 1 && !Controls(dialog).Any(c => c.Text == "确认属性卡"),
            "属性卡按钮重复或仍有旧确认入口");
        var selector = (ComboBox)row.GetControlFromPosition(2, 0);
        selector.Items.Add(newCard);
        selector.SelectedItem = newCard;
        ((TextBox)Field(dialog, "itemFilterText")).Text = "当前";
        Call(dialog, "ApplyItemFilter");
        Require(((DataGridView)Field(dialog, "grid")).RowCount == 2, "属性卡回归的筛选范围错误");

        void ClickWithAnswer(DialogResult answer)
        {
            bool answered = false;
            using var timer = new System.Windows.Forms.Timer { Interval = 30 };
            timer.Tick += (_, __) =>
            {
                var prompt = FindWindow("#32770", "确认清理旧属性卡字段");
                if (prompt == IntPtr.Zero || GetWindow(prompt, 4) != dialog.Handle) return;
                answered = PostMessage(prompt, 0x111, new IntPtr((int)answer), IntPtr.Zero);
                timer.Stop();
            };
            timer.Start();
            button.PerformClick();
            Require(answered, "未显示所属属性窗口的旧字段清理确认");
        }
        ClickWithAnswer(DialogResult.No);
        Require(calls.Count == 0 && !(bool)Get(visible, "HasChanges"), "取消设置后仍修改了属性卡草稿");
        ClickWithAnswer(DialogResult.Yes);
        Require(calls.Count == 1 && calls[0].SequenceEqual(new[] { visible }) && (string)Get(visible, "PropertyCard") == "新卡.prtprp"
            && (bool)Get(hidden, "HasChanges") && !(bool)Get(unread, "HasChanges"), "属性卡设置范围或字段保护错误");
        Console.WriteLine("PASS: 属性卡原位单按钮、取消无改动、筛选范围、未读字段保护及旧字段清理确认。");
    }
}
