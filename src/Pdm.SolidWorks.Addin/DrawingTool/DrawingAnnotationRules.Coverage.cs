#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks.Drawing;

// 不跨文档保留原生引用。缺失必须有可辨认的几何和完整的候选集，读取异常只产生待核实项。
internal sealed class DrawingCoverage
{
    private readonly Dictionary<string,bool?> items = new(StringComparer.Ordinal);
    internal void Set(string name,bool? covered) => items[name]=covered;
    internal string[] Missing => items.Where(x=>x.Value==false).Select(x=>x.Key).ToArray();
    internal string[] Details() => items.OrderBy(p=>p.Value==false?0:p.Value==null?1:2)
        .Select(p=>(p.Value==true?"已覆盖":p.Value==false?"确认缺失":"待核实")+" · "+p.Key).ToArray();
    // 复开缺少原先已经确认缺失的条目时，不以证据丢失推断已经补齐。
    internal void Reconcile(string[] missingBeforeSave)
    {
        foreach(var key in missingBeforeSave)
            if(!items.TryGetValue(key,out var value) || !value.HasValue) Set(key,false);
    }

    internal void Finish(List<string> findings)
    {
        foreach(var key in Missing) findings.Add("尺寸不完整 · "+key);
        var pending=items.Count(p=>!p.Value.HasValue);
        if(pending>0) findings.Add("必标清单有 "+pending+" 项待核实，请查看尺寸明细。");
    }
}
