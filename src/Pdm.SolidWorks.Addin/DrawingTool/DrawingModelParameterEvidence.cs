using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using FeatureKey = System.ValueTuple<string,string,string,int>;

namespace Upton.Pdm.SolidWorks.Drawing;

// 仅在同一张新图保存与复开之间传递标量和持久引用标识。禁止保存显示尺寸、特征等 COM 代理。
internal sealed class DrawingFeatureEvidence
{
    internal readonly Dictionary<FeatureKey,(string Name,double Value,bool Gauge)[]> Controls=new();
    internal readonly Dictionary<(FeatureKey,bool,string,string),double[]> DesignValues=new();
    internal readonly Dictionary<FeatureKey,bool> ProtectedFeatures=new();

    internal static bool Identify(IView view,IFeature feature,out FeatureKey key)
    {
        key=default;
        if(view?.ReferencedDocument is not IModelDoc2 model || feature==null) return false;
        var path=model.GetPathName();
        var config=view.ReferencedConfiguration;
        var name=feature.Name;
        if(string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
            string.IsNullOrWhiteSpace(config) || string.IsNullOrWhiteSpace(name)) return false;
        key=(path.ToUpperInvariant(),config,name,feature.GetID());
        return true;
    }

    // SW 2022 复开后从特征的显示尺寸取 GetDimension2 可能直接终止进程。
    // 新图和历史图均从当前模型按限定名称取参数，缺失时不退回显示对象。
    internal static IDimension Parameter(IModelDoc2 model,IFeature owner,IDisplayDimension display)
    {
        var key=DrawingAnnotationRules.FeatureParameterKey(display.GetNameForSelection(),owner.Name);
        return key==null ? null : model?.Parameter(key) as IDimension;
    }

    internal static double Value(IDimension parameter,string config) =>
        !string.IsNullOrWhiteSpace(config) && parameter?.GetSystemValue3(
            (int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{config}) is double[] {Length:1} values
            ? values[0] : double.NaN;
}
