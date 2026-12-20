using System;
using System.Collections.Generic;
using System.Linq;
using SolidWorks.Interop.sldworks;
using Upton.Pdm.Domain;

namespace Upton.Pdm.SolidWorks.Drawing;

// 从原生图页读纸幅，保持图页顺序。不激活图页、不修改图纸或应用级导出选项。
internal static class DrawingDeliveryNative
{
    internal static DrawingDeliverySheet[] ReadSheets(IDrawingDoc drawing)
    {
        var names=(drawing.GetSheetNames() as Array)?.OfType<string>().ToArray();
        if(names==null || names.Length==0 || names.Length!=drawing.GetSheetCount() ||
            names.Any(string.IsNullOrWhiteSpace) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length)
            return Array.Empty<DrawingDeliverySheet>();

        var result=new List<DrawingDeliverySheet>(names.Length);
        foreach(var name in names)
        {
            if(drawing.Sheet[name] is not ISheet sheet) return Array.Empty<DrawingDeliverySheet>();
            double width=0,height=0;
            sheet.GetSize(ref width,ref height);
            if(!(width>0 && height>0) || double.IsInfinity(width) || double.IsInfinity(height))
                return Array.Empty<DrawingDeliverySheet>();
            result.Add(new DrawingDeliverySheet{Name=name,WidthMm=width*1000,HeightMm=height*1000});
        }
        return result.ToArray();
    }
}
