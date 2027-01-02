using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    // 在新工程图中从实际图档解析原生参数。尺寸显示对象不再直接解引用到参数。
    // 视图绑定只在当前草稿有效。模型参数按明确的名称、图档及配置读取。
    internal sealed class DraftDimensionAccess : IDisposable
    {
        [ThreadStatic] internal static DraftDimensionAccess Current;
        private readonly DraftDimensionAccess previous;
        private readonly IModelDoc2 drawing;
        private readonly Dictionary<IDisplayDimension,IView> views=new();
        private readonly Dictionary<string,IView> namedViews=new(StringComparer.Ordinal);
        private readonly Dictionary<(IModelDoc2 Model,string Config,string Key),IDimension> modelParameters=new();
        private readonly HashSet<string> reported=new(StringComparer.Ordinal);
        // 只在当前工程图内按已核实组员记录纸面方向。原生通用坐标类型本身不说明测量轴。
        internal readonly Dictionary<(IView View,string Key),swDimensionType_e> OrdinateAxes=new();
        internal swDimensionType_e OrdinateAxis(IView view,IDisplayDimension dimension) =>
            OrdinateAxes.TryGetValue((view,OrdinateIdentity(dimension)),out var kind)
                ?kind:swDimensionType_e.swOrdinateDimension;
        private bool disposed;

        internal DraftDimensionAccess(IModelDoc2 drawing)
        {
            this.drawing=drawing;
            previous=Current;
            Current=this;
        }

        internal void Register(IDisplayDimension dimension,IView view)
        {
            if(dimension==null || view==null) return;
            views[dimension]=view;
        }

        private IView FindView(IDisplayDimension dimension,string name)
        {
            if(views.TryGetValue(dimension,out var view)) return view;
            if(namedViews.TryGetValue(name,out view)) return view;
            // 新建尺寸可在枚举前被引用。只接受当前草稿中能唯一找到的视图。
            var pages=((IDrawingDoc)drawing).GetViews() as object[];
            if(pages==null) return null;
            namedViews.Clear();
            var repeated=new HashSet<string>(StringComparer.Ordinal);
            foreach(var entry in pages)
            {
                if(entry is not object[] group) continue;
                for(int i=1;i<group.Length;i++)
                {
                    if(group[i] is not IView candidate) continue;
                    var candidateName=candidate.GetName2();
                    if(string.IsNullOrWhiteSpace(candidateName) || repeated.Contains(candidateName)) continue;
                    if(namedViews.ContainsKey(candidateName))
                    {
                        namedViews.Remove(candidateName);
                        repeated.Add(candidateName);
                    }
                    else namedViews.Add(candidateName,candidate);
                }
            }
            return namedViews.TryGetValue(name,out view)?view:null;
        }

        internal IDimension Parameter(IDisplayDimension display,out string configuration)
        {
            configuration=null;
            if(disposed || display==null) return null;
            string selection=null;
            try
            {
                selection=display.GetNameForSelection();
                if(string.IsNullOrWhiteSpace(selection) || display.GetAnnotation() is not IAnnotation annotation ||
                    annotation.IsDangling()) return null;
                var last=selection.LastIndexOf('@');
                if(last<=0 || last==selection.Length-1) return null;
                var viewName=selection.Substring(last+1);
                var key=Rules.ReadbackKey(selection,viewName,out var model);
                if(key==null) return null;
                if(!model)
                {
                    // 原生图纸参数名包含所属视图。重排或修正界线后重新读值。
                    return drawing.Parameter(key) as IDimension;
                }
                var view=FindView(display,viewName);
                if(view==null || !string.Equals(view.GetName2(),viewName,StringComparison.Ordinal) ||
                    view.ReferencedDocument is not IModelDoc2 source) return null;
                configuration=view.ReferencedConfiguration;
                if(string.IsNullOrWhiteSpace(configuration) || !Path.IsPathRooted(source.GetPathName()??"")) return null;
                // 总装和子件可能有相同参数名。装配体每次核实完整所属名称，避免复用其他实例的证据。
                if(source is IAssemblyDoc)
                    return AssemblyParameter(source,view,display,out var assemblyParameter)?assemblyParameter:null;
                var identity=(source,configuration,key);
                if(modelParameters.TryGetValue(identity,out var value)) return value;
                if(source is not IPartDoc || DisplayFeature(view,display) is not IFeature ||
                    source.Parameter(key) is not IDimension parameter) return null;
                return modelParameters[identity]=parameter;
            }
            catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
            {
                if(reported.Add(selection??"")) PluginDiagnosticLog.Record("出图尺寸参数",selection+" · "+error.Message);
                return null;
            }
        }

        internal double Value(IDisplayDimension display)
        {
            try
            {
                if(display!=null && IsOrdinate(display))
                {
                    if(display.GetAnnotation() is not IAnnotation note || note.IsDangling() || display.GetOverride() ||
                        note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return double.NaN;
                    var units=display.GetUseDocUnits()?drawing.GetUserPreferenceIntegerValue(
                        (int)swUserPreferenceIntegerValue_e.swUnitsLinear):display.GetUnits();
                    return DrawingReadback.ReadOrdinateDisplay(display,units,out _);
                }
                var parameter=Parameter(display,out var config);
                return config==null?parameter?.SystemValue??double.NaN:DrawingFeatureEvidence.Value(parameter,config);
            }
            catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
            {
                PluginDiagnosticLog.Record("出图尺寸读数",error.Message);
                return double.NaN;
            }
        }

        public void Dispose()
        {
            if(disposed) return;
            disposed=true;
            views.Clear();
            namedViews.Clear();
            modelParameters.Clear();
            OrdinateAxes.Clear();
            Current=previous;
        }
    }

    internal static IDimension DimensionParameter(IDisplayDimension displayed) =>
        ReopenedDimensionScope.Current is DrawingReadback saved ? saved.Parameter(displayed) :
        DraftDimensionAccess.Current?.Parameter(displayed,out _);
}
