using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules=Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingMirrorBatch
{
    private readonly Dictionary<string,Part> finished=new(StringComparer.OrdinalIgnoreCase);

    private static bool Stable(Part item)
    {
        if(!item.Stable) return false;
        try
        {
            var info=new FileInfo(item.Path);
            return info.Exists && info.Length==item.Length && info.LastWriteTimeUtc.Ticks==item.Stamp;
        }
        catch(IOException) { return false; }
        catch(UnauthorizedAccessException) { return false; }
    }

    // 只登记本批已完成图纸的实际视图。失败、取消、临时重试和未保存模型均不提供布局依据。
    internal void Remember(Part item)
    {
        if(item!=null && item.Single && string.IsNullOrWhiteSpace(item.Issue) && item.Front!=0 && item.Up!=0 && item.Scale>0 && Stable(item))
            finished[item.Path]=item;
    }

    private static int Flip(int direction,int axis)=>Math.Abs(direction)==axis?-direction:direction;

    // 面法向与台阶站位同时反射。中心位置以实体外接范围为准，平移原点不改变比较结果。
    private static bool Correspond(Part source,Part target,int axis)
    {
        var first=source.Ports;
        var other=target.Ports;
        if(first.Length!=other.Length || source.Steps.Length!=target.Steps.Length ||
            first.Length==0 && source.Steps.Length==0) return false;
        var steps=source.Steps.Select(s=>(s.Axis,Normal:Flip(s.Normal,axis),
            Level:Math.Abs(s.Normal)==axis?-s.Level:s.Level))
            .OrderBy(s=>s.Axis).ThenBy(s=>s.Normal).ThenBy(s=>s.Level);
        var actual=target.Steps.OrderBy(s=>s.Axis).ThenBy(s=>s.Normal).ThenBy(s=>s.Level);
        if(!steps.Zip(actual,(a,b)=>a.Axis==b.Axis && a.Normal==b.Normal &&
            Math.Abs(a.Level-b.Level)<=Rules.StationTolerance).All(s=>s)) return false;
        if(first.Length==0) return true;
        if(first.Concat(other).Any(p=>p.P==null || p.P.Length<4)) return false;

        // 只搜索跨度最大的方向上相邻的公差区间，逐孔核对三向坐标、孔径与入口。
        var k=Enumerable.Range(0,3).OrderByDescending(i=>other.Max(p=>p.P[i])-other.Min(p=>p.P[i])).First();
        long Bin(double x)=>(long)Math.Floor(x/Rules.StationTolerance);
        var pool=other.ToLookup(p=>(p.Face,Bin(p.P[k])));
        var used=new HashSet<Port>();
        foreach(var a in first)
        {
            var face=Flip(a.Face,axis);
            var bin=Bin(k+1==axis?-a.P[k]:a.P[k]);
            Port match=null;
            for(int j=-1;j<=1;j++)
            foreach(var b in pool[(face,bin+j)])
            {
                if(b.Recess!=a.Recess || b.Special!=a.Special || b.Requirement!=a.Requirement ||
                    Math.Abs(b.Depth-a.Depth)>Rules.StationTolerance ||
                    !Enumerable.Range(0,4).All(i=>Math.Abs((i+1==axis?-a.P[i]:a.P[i])-b.P[i])<=Rules.StationTolerance)) continue;
                if(match!=null) return false;
                match=b;
            }
            if(match==null || !used.Add(match)) return false;
        }
        return true;
    }

    internal void Prepare(IModelDoc2 model,Rules.MainOrientation plan,double width,double height,
        DrawingParameterProperties properties,double[] center)
    {
        var part=plan.PairPart=new Part{Path=plan.SourcePath,Config=plan.Configuration,Single=plan.SingleBody,
            Size=plan.PairSpan(),Steps=plan.PairSteps(center),FaceCount=plan.FaceCount,Ports=plan.PairPorts(),Width=width,Height=height};
        if(model is not IPartDoc native || string.IsNullOrWhiteSpace(part.Path)) return;
        try
        {
            var file=new FileInfo(part.Path);
            if(file.Exists && !model.GetSaveFlag())
            {
                part.Length=file.Length;
                part.Stamp=file.LastWriteTimeUtc.Ticks;
                part.Stable=true;
            }
            properties??=new DrawingParameterProperties();
            var sources=new[]{part.Config,""}.Distinct().Select(scope=>
                (Scope:scope,Props:model.Extension.CustomPropertyManager[scope])).ToArray();
            string Read(params string[] keys)
            {
                foreach(var s in sources)
                {
                    if(s.Props==null) continue;
                    var names=properties.Names(s.Props,s.Scope);
                    foreach(var key in keys)
                    {
                        var match=names.FirstOrDefault(n=>string.Equals(n,key,StringComparison.OrdinalIgnoreCase));
                        if(match==null) continue;
                        var value=properties.Value(s.Props,s.Scope,match);
                        return value.IndexOfAny(new[]{'$','@','='})<0?value:"";
                    }
                }
                return "";
            }
            var hands=Rules.HandFields.Select(k=>Read(k)).Where(v=>v!="").Select(Rules.HandLabel).Distinct().ToArray();
            var groups=new[]{"左右件组号","镜像组号"}.Select(k=>Read(k)).Where(v=>v!="").Distinct().ToArray();
            if(hands.Length>1 || hands.Contains("") || groups.Length>1)
            {
                part.Issue="MR03 左右属性或组号存在冲突或含义不明，请核对原始设计。";
                return;
            }
            part.Hand=hands.FirstOrDefault()??"";
            part.Group=groups.FirstOrDefault()??"";
            if(native.IsMirrored())
            {
                var refs=(model.FeatureManager.GetFeatures(true) as object[]??Array.Empty<object>()).OfType<IFeature>()
                    .Where(f=>f.GetTypeName2()=="MirrorStock" && !f.IsSuppressed())
                    .Select(f=>(f.GetDefinition() as IMirrorPartFeatureData)?.PathName)
                    .Where(p=>!string.IsNullOrWhiteSpace(p) && Path.IsPathRooted(p) && DrawingToolProtocol.IsPart(p) &&
                        !DrawingEngine.SamePath(p,part.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                if(refs.Length==1) part.MirrorSource=refs[0];
                else if(part.Group=="") part.Issue+=" MR02 镜像源引用不唯一或已断开，请按当前实体独立核对。";
            }
            if(!part.Stable) return;
            var peers=finished.Values.Where(p=>!DrawingEngine.SamePath(p.Path,part.Path) &&
                (part.MirrorSource.Length>0 && DrawingEngine.SamePath(part.MirrorSource,p.Path) ||
                 p.MirrorSource.Length>0 && DrawingEngine.SamePath(p.MirrorSource,part.Path) ||
                 part.Group.Length>0 && part.Group==p.Group && part.Hand!="" && p.Hand!="")).Where(Stable).Take(2).ToArray();
            if(peers.Length==0) return;
            if(peers.Length!=1) { part.Issue+=" MR02 对应件不唯一，保留独立排版。";return; }
            var peer=peers[0];
            part.Peer=Path.GetFileName(peer.Path);
            part.PeerPath=peer.Path;
            if(part.Hand!="" && part.Hand==peer.Hand)
            { part.Issue+=" MR03 两件的左右属性相同，请核对设计标识。";return; }
            if(!part.Single || !peer.Single || part.FaceCount!=peer.FaceCount ||
                part.Size.Zip(peer.Size,(x,y)=>Math.Abs(x-y)).Any(d=>d>Rules.StationTolerance))
            { part.Issue+=" MR12 实体数量、加工面或外形范围不同，请核对独有特征。";return; }
            var axes=new[]{1,2,3}.Where(i=>Correspond(peer,part,i)).ToArray();
            if(axes.Length!=1)
            {
                part.Issue+=axes.Length==0 && (part.Ports.Length>0 || peer.Ports.Length>0)?
                    " MR09/10 孔口、位置或台肩不完全对应，请核对各自加工方向及深度。":
                    " MR02 暂不能唯一确认镜像方向，按各自基准排版。";
                return;
            }
            part.WantedLayout=peer.Layout;
            part.Axis=plan.PairAxis=axes[0];
            part.WantedFace=plan.PairFace=Flip(peer.Front,part.Axis);
            part.WantedUp=plan.PairUp=Flip(peer.Up,part.Axis);
            part.WantedViews=peer.Projections.Select(d=>Flip(d,part.Axis)).Select(Math.Abs).OrderBy(i=>i).ToArray();
            part.PeerWidth=peer.Width;
            part.PeerHeight=peer.Height;
            part.PeerScale=peer.Scale;
            if(Math.Abs(width-peer.Width)<1e-6 && Math.Abs(height-peer.Height)<1e-6) plan.PairScale=peer.Scale;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException ||
            ex is COMException error && !Rules.IsDraftDisconnect(error.ErrorCode))
        {
            part.Stable=false;
            part.Issue="MR02 对应信息读取不全，保留独立出图，请核对来源。";
            PluginDiagnosticLog.Record("左右件依据",ex.ToString());
        }
    }

    internal void Review(Part part,DrawingReadback page,IView front,List<string> findings)
    {
        if(part==null || front==null) return;
        void Warn(string message)
        {
            var key=System.IO.Path.GetFileName(part.Path)+" · "+message;
            if(!findings.Contains(key)) findings.Add(key);
            page.Coverage.Set(key,null);
        }
        try
        {
            if(!string.IsNullOrWhiteSpace(part.Issue)) Warn(part.Issue.Trim());
            if(front.ReferencedDocument is not IModelDoc2 model || !DrawingEngine.SamePath(model.GetPathName(),part.Path) ||
                !string.Equals(front.ReferencedConfiguration,part.Config,StringComparison.OrdinalIgnoreCase))
            { part.Stable=false; Warn("MR01 引用零件或配置无法核实。");return; }
            var matrix=front.ModelToViewTransform?.ArrayData as double[];
            part.Front=Rules.ViewAxis(matrix,2);
            part.Up=Rules.ViewAxis(matrix,1);
            part.Scale=page.Scale(front);
            var sheet=page.Pages.FirstOrDefault(s=>s.Skip(1).Contains(front));
            if(sheet==null) { part.Stable=false; Warn("MR05 不能核实主视图所在页，请核对视图组合。");return; }
            var views=sheet.Skip(1).OfType<IView>().Where(v=>Equals(v.ReferencedDocument,model) &&
                string.Equals(v.ReferencedConfiguration,part.Config,StringComparison.OrdinalIgnoreCase) &&
                !page.UnverifiedDerived.Contains(v) && !v.IsFlatPatternView() && v.GetDetail()==null &&
                v.GetSection()==null && !DrawingDimensioner.Auxiliary(v) && !DrawingSheetLayout.Isometric(v)).ToArray();
            part.Projections=views.Select(v=>Rules.ViewAxis(v.ModelToViewTransform?.ArrayData as double[],2))
                .Where(d=>d!=0).ToArray();
            part.Layout=page.Dimensions(front).Where(d=>page.Annotation(d) is IAnnotation note &&
                note.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden && !page.Dangling(note) && !page.Overridden(d))
                .Select(d=>(int)page.Kind(d)).OrderBy(i=>i).ToArray();
            if(part.Axis==0) return;
            if(!Stable(part) || !finished.TryGetValue(part.PeerPath,out var peer) || !Stable(peer))
            {
                Warn("MR16 出图期间模型文件状态有变化，请重新核对本件及对应件。");
                return;
            }
            if(part.Front!=part.WantedFace || part.Up!=part.WantedUp)
                Warn("MR04 与 "+part.Peer+" 的对应观察方向不同，请核对工作姿态和加工面。");
            if(!part.Projections.Select(Math.Abs).OrderBy(i=>i).SequenceEqual(part.WantedViews))
                Warn("MR05 对应件的标准投影组合不同，请检查独有结构和视图依赖。");
            if(Math.Abs(part.Width-part.PeerWidth)>1e-6 || Math.Abs(part.Height-part.PeerHeight)>1e-6 ||
                Math.Abs(part.Scale-part.PeerScale)>1e-7)
                Warn("MR06 对应件的图幅或比例不同，请按各自标注净空核对。");
            // MR14 比对实际轴测的观察方向和孔口法向，仅作复核，不移动已有视图。
            var offset=part.Ports.Where(p=>p.P!=null && p.P.Length>=3 && Math.Abs(p.Face) is >=1 and <=3 &&
                Math.Abs(p.P[part.Axis-1])>Rules.StationTolerance).ToArray();
            if(offset.Length>0)
            foreach(var iso in sheet.Skip(1).OfType<IView>().Where(DrawingSheetLayout.Isometric))
            {
                if(!Equals(iso.ReferencedDocument,model) || iso.ReferencedConfiguration!=part.Config) continue;
                if(iso.ModelToViewTransform?.ArrayData is not double[] projection || !Rules.IsIsometric(projection) ||
                    !offset.Any(p=>p.Face*projection[(Math.Abs(p.Face)-1)*3+2]>0 &&
                        p.P[part.Axis-1]*projection[(part.Axis-1)*3+2]>0))
                    Warn("MR14 轴测图「"+iso.GetName2()+"」未能核实偏置孔口的观察方向，请结合安装姿态检查。");
            }
            if(!part.Layout.SequenceEqual(part.WantedLayout))
                Warn("MR08 主视图尺寸类型或数量与对应件不同，请核对独立控制和标注分配。");
            page.Coverage.Set("MR16 "+part.Peer+" 对应外形与已识别孔口位置",true);
        }
        catch(COMException ex) when(!Rules.IsDraftDisconnect(ex.ErrorCode))
        {
            part.Stable=false;
            PluginDiagnosticLog.Record("镜像件复核",ex.ToString());
            Warn("MR16 图面引用读取不完整，请核对当前件独有的加工尺寸。");
        }
    }
}
