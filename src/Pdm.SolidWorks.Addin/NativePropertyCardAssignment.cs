using System;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks;

internal static class NativePropertyCardAssignment
{
    internal static void Apply(IModelDoc2 document, string path)
    {
        // Assign the native layout only. Existing file/configuration fields, expressions
        // and in-dialog edits are independent of the card and must remain untouched.
        var extension = document.Extension;
        var templateFileName = Path.GetFileName(path);
        extension.CustomPropertyBuilderTemplate[false] = templateFileName;
        if (!NativePropertyCardCatalog.Matches(path, extension.CustomPropertyBuilderTemplate[false]))
            throw new InvalidOperationException(Path.GetFileName(document.GetPathName()) + "未能应用所选属性卡，请检查自定义属性文件位置。");

        var saveErrors = 0;
        var saveWarnings = 0;
        var saved = document.Save3((int)swSaveAsOptions_e.swSaveAsOptions_Silent, ref saveErrors, ref saveWarnings);
        if (!saved || saveErrors != 0)
        {
            throw new IOException(string.Concat(Path.GetFileName(document.GetPathName()), "保存属性卡失败，错误码：", saveErrors, "，警告码：", saveWarnings));
        }
        if (!NativePropertyCardCatalog.Matches(path, document.Extension.CustomPropertyBuilderTemplate[false]))
            throw new InvalidOperationException(Path.GetFileName(document.GetPathName()) + "保存后未能核实所选属性卡，请重新读取。");
    }
}
