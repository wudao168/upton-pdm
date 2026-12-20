using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private int? documentChamferStyle;
    private int ReadChamferStyle()
    {
        if(documentChamferStyle.HasValue) return documentChamferStyle.Value;
        try
        {
            var style=document.Extension.GetUserPreferenceInteger(
                (int)swUserPreferenceIntegerValue_e.swDetailingChamferDimTextStyle,
                (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
            if(Enum.IsDefined(typeof(swDetailingChamferDimLeaderTextStyle_e),style))
                return (documentChamferStyle=style).Value;
        }
        catch(COMException ex) { PluginDiagnosticLog.Record("模板倒角样式",ex.ToString()); }
        return (documentChamferStyle=-1).Value;
    }
    private readonly Dictionary<ViewGeometry,List<DrawingDimensionLabel>> chamferObstacles = new();
    private ViewGeometry[] chamferViews = Array.Empty<ViewGeometry>();
    private readonly List<(string View,string Annotation,int Count,double Size)> groupedChamfers = new();

    internal static bool ReadChamfer(IDisplayDimension displayed, out double length, out double angle, DrawingReadback saved=null)
    {
        length = angle = 0;
        if((saved?.Kind(displayed)??(swDimensionType_e)displayed.Type2)!=swDimensionType_e.swChamferDimension) return false;
        if(saved!=null) return saved.TryChamferValues(displayed,out length,out angle);
        return displayed.GetDimension2(0)?.GetSystemChamferValues(ref length, ref angle)==true && length>0;
    }

    internal static bool Is45Degrees(double angle) => DrawingAnnotationRules.IsFortyFiveDegreeChamfer(angle);

    private bool NeedsChamferStyle(IDisplayDimension d)
    {
        if(d.Type2!=(int)swDimensionType_e.swChamferDimension) return false;
        var style=ReadChamferStyle();
        return style<0 || ReadChamfer(d,out _,out var angle,audit) && Is45Degrees(angle) && d.ChamferTextStyle!=style ||
            (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation a && !a.GetUseDocTextFormat(0);
    }

    private void CheckChamferTip(ViewGeometry g,IDisplayDimension d,IAnnotation a,double size,double angle,string sheet,List<string> findings)
    {
        var refs=audit.Attached(a);
        if(refs==null) return;
        var line=g.Lines.FirstOrDefault(edge=>refs.Contains(edge.Entity) &&
            DrawingAnnotationRules.ChamferProjection(edge.Dx/g.Scale,edge.Dy/g.Scale,(edge.Start[2]-edge.End[2])/g.Scale,size,angle));
        if(line.Entity==null) return;
        var tip=ChamferAnchor(line);
        var normal=DrawingAnnotationRules.ChamferNormal(line.End[0]-line.Start[0],line.End[1]-line.Start[1],
            tip.X-g.Bounds.X,tip.Y-g.Bounds.Y);
        if(DrawingDimensionLabel.Read(g.View,d,a) is DrawingDimensionLabel label && g.Bounds.Inset(g.Border).Intersects(label.Bounds,0))
            findings.Add(sheet+" · "+g.View.GetName2()+" · C09 倒角文字落入主体轮廓，请从外侧引出。");
        var path=NativeChamferRoute(d,a);
        if(!DrawingAnnotationRules.NormalChamferPath(normal.X,normal.Y,path))
            findings.Add(sheet+" · "+g.View.GetName2()+" · C08 未确认倒角引线沿外法向，请核对方向与避让空间。");
        if(DrawingAnnotationRules.CenteredChamferRoute(path,line.Start,line.End,g.Scale)) return;
        var reason=DrawingAnnotationRules.ChamferMidpointOffset(path,line.Start,line.End) is double offset
            ? "倒角箭尖偏离斜边中点 "+(offset*1000).ToString("0.###")+" mm"
            : "倒角箭头未能核实在斜边中部";
        findings.Add(sheet+" · "+g.View.GetName2()+" · C06 "+reason+"，请复核。");
    }

    private void ApplyChamfers(ViewGeometry[] views, ViewGeometry[] allowedViews, List<string> findings)
    {
        triedCones.Clear();
        var model = views[0].View.ReferencedDocument as IModelDoc2;
        var features = new Dictionary<string, IFeature>(StringComparer.OrdinalIgnoreCase);
        for (var feature = model?.FirstFeature() as IFeature; feature != null; feature = feature.GetNextFeature() as IFeature)
            if (feature.GetTypeName2() == "Chamfer") features[feature.Name] = feature;
        chamferViews = views; // 无倒角特征时仍需为实体轮廓标注避让其余视图。
        if (features.Count == 0) return;
        var featureNames = new HashSet<string>(features.Keys, StringComparer.OrdinalIgnoreCase);
        var visibleInView = allowedViews.ToDictionary(view => view, view => VisibleChamfers(view, featureNames));
        var finishedWalls=new HashSet<IFace2>();
        var completed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var geometry in allowedViews)
        {
            foreach (var dimension in geometry.OriginalDimensions)
            {
                if (!ReadChamfer(dimension, out var size, out var angle) || dimension.GetOverride() ||
                    !dimension.ShowDimensionValue || dimension.GetAnnotation() is not IAnnotation importedNote ||
                    importedNote.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden || importedNote.IsDangling()) continue;
                var owner = dimension.GetDimension2(0)?.GetFeatureOwner() as IFeature;
                if (owner == null || !visibleInView[geometry].Contains(owner.Name) || !IsVisibleChamferAttachment(geometry, dimension, owner.Name)) continue;
                if (dimension.GetAnnotation() is IAnnotation original &&
                    original.GetAttachedEntities3() is object[] attached)
                {
                    var diagonal = geometry.Lines.FirstOrDefault(line => attached.Contains(line.Entity) &&
                        DrawingAnnotationRules.SameChamfer(line.Dx/geometry.Scale,line.Dy/geometry.Scale,
                            (line.Start[2]-line.End[2])/geometry.Scale,size));
                    if (diagonal.Entity != null)
                    {
                        if(Is45Degrees(angle)) ApplyChamferQuantity(geometry,diagonal,dimension,size,findings);
                        if(ChamferWall(diagonal.Entity,owner.Name) is IFace2 wall) finishedWalls.Add(wall);
                        var scope=ChamferScope(diagonal.Entity);
                        if(retainedChamfers.Contains((geometry.View,scope.Plane,ChamferFamily(geometry,scope.Feature),Millimetres(size))))
                            foreach(var member in geometry.Lines.Where(l=>DrawingAnnotationRules.SameChamfer(
                                l.Dx/geometry.Scale,l.Dy/geometry.Scale,(l.Start[2]-l.End[2])/geometry.Scale,size) &&
                                SameChamferFamily(geometry,scope,l.Entity)))
                                if(ChamferWall(member.Entity,ChamferScope(member.Entity).Feature) is IFace2 other) finishedWalls.Add(other);
                        if (original.Visible != (int)swAnnotationVisibilityState_e.swAnnotationHidden)
                        {
                            var leader = ChamferLeader(geometry, diagonal, original);
                            if (leader.Valid && original.SetPosition2(leader.X, leader.Y, 0))
                            {
                                CenterChamferAttachment(geometry,diagonal,dimension,original);
                                RememberChamfer(geometry, dimension, original);
                            }
                        }
                    }
                }
                completed[owner.Name] = size;
            }

        }

        // C39～40 先收集所有投影，再比较同一加工面的可见角点。背面看到同一实体不另计。
        var candidates=from g in allowedViews
                       where g.Scale>0
                       from edge in g.Lines
                       where edge.Entity is IEdge && edge.Dx>EntityTolerance && edge.Dy>EntityTolerance &&
                            DrawingAnnotationRules.SameChamfer(edge.Dx/g.Scale,edge.Dy/g.Scale,
                                (edge.Start[2]-edge.End[2])/g.Scale,edge.Dx/g.Scale)
                       let scope=ChamferScope(edge.Entity)
                       where scope.Feature!=null && scope.Plane!=null && visibleInView[g].Contains(scope.Feature)
                       let wall=ChamferWall(edge.Entity,scope.Feature)
                       where wall!=null
                       let reference=ChamferReference(g.Lines,edge,g.Scale,g.Bounds.Inset(g.Border))
                       where reference.Entity!=null
                       select (G:g,Edge:edge,Reference:reference,Scope:scope,Wall:wall,Size:edge.Dx/g.Scale);
        var planar=candidates.ToArray();
        foreach(var group in planar.GroupBy(c=>(c.Scope.Plane,Family:ChamferFamily(c.G,c.Scope.Feature),Size:Millimetres(c.Size))))
        {
            stop.ThrowIfCancellationRequested();
            var available=group.Where(c=>!finishedWalls.Contains(c.Wall)).ToArray();
            if(available.Length==0) continue;
            var ranked=available.Select(c=>(Item:c,Leader:ChamferLeader(c.G,c.Edge)))
                .Where(c=>c.Leader.Valid).OrderBy(c=>c.Leader.Score);
            foreach(var trial in ranked)
            {
                var c=trial.Item;
                if(!MakeChamfer(c.G,c.Edge,c.Reference,c.Size,findings,trial.Leader)) continue;
                completed[c.Scope.Feature]=c.Size;
                finishedWalls.Add(c.Wall);
                if(retainedChamfers.Contains((c.G.View,c.Scope.Plane,group.Key.Family,group.Key.Size)))
                    foreach(var member in available.Where(m=>m.G==c.G))
                    {
                        finishedWalls.Add(member.Wall);
                        completed[member.Scope.Feature]=member.Size;
                    }
                break;
            }
            if(available.Any(c=>!finishedWalls.Contains(c.Wall)))
                findings.Add(available[0].G.View.GetName2()+" · C39 倒角「"+available[0].Scope.Feature+
                    "」部分角点或同面数量未核实，保留原有加工要求。");
        }

        foreach(var c in planar.Where(c=>finishedWalls.Contains(c.Wall))) completed[c.Scope.Feature]=c.Size;
        var imported = views.SelectMany(view => view.OriginalDimensions.Select(item => (View: view, Dimension: item,
            Owner: item.GetDimension2(0)?.GetFeatureOwner() as IFeature)))
            .Where(item => item.Owner != null && featureNames.Contains(item.Owner.Name) && !item.Dimension.GetOverride()).ToArray();
        var configuration = views[0].View.ReferencedConfiguration;
        // 先读取当前导入角度，避免原生试建改变选择状态后再解析下一组角度。
        var pending=featureNames.Except(completed.Keys,StringComparer.OrdinalIgnoreCase).Select(featureName=>
        {
            stop.ThrowIfCancellationRequested();
            var items = imported.Where(item => string.Equals(item.Owner.Name, featureName, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Dimension).ToArray();
            var angleDimension = items.FirstOrDefault(item => item.Type2 == (int)swDimensionType_e.swAngularDimension);
            var angle = angleDimension != null ? ReadValue(angleDimension) : ReadFeatureAngle(features[featureName], configuration);
            return (featureName,items,angleDimension,angle,late:DrawingAnnotationRules.DeferChamferPick(angle));
        }).OrderBy(item=>item.late);
        foreach(var (featureName,items,angleDimension,angle,late) in pending)
        {
            stop.ThrowIfCancellationRequested();
            if (late)
            {
                if(!CreateInclinedChamfer(allowedViews,features[featureName],configuration,items,angle,findings))
                    findings.Add("C41 倒角「"+featureName+"」请核对真形视图中的角度和轴向高度，保留现有分项与公差。");
                continue;
            }
            var plainDistances = items.Where(item => LinearChamferSize(item) &&
                item.GetAnnotation() is IAnnotation annotation && !annotation.IsDangling()).ToArray();
            var candidate = plainDistances.Length > 0 &&
                plainDistances.All(item => EquivalentValue(ReadValue(item), ReadValue(plainDistances[0])))
                ? plainDistances[0] : null;
            var eligible = allowedViews.Where(view => visibleInView[view].Contains(featureName)).ToArray();
            var candidateSize = candidate == null ? 0 : ReadValue(candidate);
            if(ReadChamferStyle()<0)
                findings.Add("SW12 倒角「"+featureName+"」未读到当前文档的倒角格式，请复核原生标注。");
            if(items.Any(i=>i.Type2!=(int)swDimensionType_e.swChamferDimension && !CanReplacePlainDimension(i)))
            {
                findings.Add("C05 倒角「"+featureName+"」含独立要求，已保留原标注，请核对。");
                continue;
            }
            if(candidateSize==0 && plainDistances.Length==0 && Is45Degrees(angle))
                candidateSize=ReadChamferLeg(features[featureName],configuration);
            if(candidateSize>0 && Is45Degrees(angle) &&
                (TrimmedPlanarLeader(eligible,featureName,candidateSize,findings) ||
                 ConeLeader(allowedViews,featureName,candidateSize,angle)))
            {
                completed[featureName]=candidateSize;
                continue;
            }
            var size=candidateSize>0 && Is45Degrees(angle) ? 0 :
                CreateCoaxialChamfer(allowedViews,featureName,candidateSize,findings);
            if(size>0) { completed[featureName]=size; continue; }
            // 可见端圆不意味着可见斜边。仅在完整同轴锥面与内孔壁同时核实后才尝试剖面。
            var sectionSize = TrySectionInternalChamfer(views, featureName, candidateSize);
            if(sectionSize>0) { completed[featureName]=sectionSize; continue; }
            if (eligible.Length == 0)
            {
                findings.Add("倒角「" + featureName + "」 · " + DrawingAnnotationRules.HiddenChamferFinding);
                continue;
            }

            findings.Add("C10/C11 倒角「"+featureName+"」未核实原生倒角尺寸，请核对斜边和参照边，保留原有设计尺寸。");
        }
        // 在最终视图上由 ReviewChamferLegs 逐个核实重复的角度和退距。
        // 特征名只用于安排创建顺序，不能证明该特征的所有加工面都已覆盖。
    }

    private static IFace2 ChamferWall(object edge,string feature) =>
        AdjacentFaces(edge).FirstOrDefault(f=>f.GetFeature() is IFeature owner && owner.Name==feature &&
            owner.GetTypeName2()=="Chamfer" && f.GetSurface() is ISurface s && s.IsPlane());

    private static ProjectedEdge ChamferReference(IEnumerable<ProjectedEdge> profile,ProjectedEdge edge,double scale,DrawingBounds body)
    {
        var adjacent=profile.Where(p=>p.Length>EntityTolerance && (p.Aligned(true) || p.Aligned(false)) && SharedChamferEnd(edge,p,scale)).ToArray();
        var shoulder=adjacent.FirstOrDefault(p=>p.Entity is IEdge && DrawingAnnotationRules.ExposedStepChamfer(
            edge.Start,edge.End,p.Start,p.End,body.Left,body.Bottom,body.Right,body.Top,scale));
        if(shoulder.Entity!=null) return shoulder;
        var original=adjacent.FirstOrDefault(p=>p.Length>edge.Length);
        if(original.Entity!=null || !(scale>0) || !DrawingAnnotationRules.SameChamfer(edge.Dx/scale,edge.Dy/scale,
            (edge.End[2]-edge.Start[2])/scale,edge.Dx/scale)) return original;
        bool Shared(double[] p,double[] q)=>Math.Abs(p[2]-q[2])<=DrawingAnnotationRules.StationTolerance*scale &&
            Math.Abs(p[0]-q[0])<=DrawingAnnotationRules.StationTolerance*scale &&
            Math.Abs(p[1]-q[1])<=DrawingAnnotationRules.StationTolerance*scale;
        return adjacent.Where(p=>p.Entity is IEdge && (Shared(edge.Start,p.Start) || Shared(edge.Start,p.End) ||
            Shared(edge.End,p.Start) || Shared(edge.End,p.End))).OrderByDescending(p=>p.Length).FirstOrDefault();
    }

    private double TrySectionInternalChamfer(ViewGeometry[] views, string feature, double knownSize)
    {
        foreach (var parent in views)
        {
            foreach (var opening in parent.Circles)
            {
                var faces = AdjacentFaces(opening.Entity).Where(face => face.GetSurface() is ISurface surface && surface.IsCone() &&
                    face.GetFeature() is IFeature owner && string.Equals(owner.Name, feature, StringComparison.OrdinalIgnoreCase));
                foreach (var cone in faces)
                {
                    var rims=CircleEdges(cone,false).Where(r=>SameAxis(opening.Axis,r.Circle))
                        .OrderBy(r=>r.Circle[6]).ToArray();
                    // C22 柱面的缝线或相交切口可把同一端圆拆成数条边，不能把不同端站混成一个圆。
                    var rings=rims.Where((r,i)=>!rims.Take(i).Any(p=>DrawingAnnotationRules.SameOpening(p.Circle,r.Circle))).ToArray();
                    if (rings.Length != 2) continue;
                    var inner = rings.OrderBy(ring => ring.Circle[6]).First();
                    var outer = rings.OrderByDescending(ring => ring.Circle[6]).First();
                    var radialSize = outer.Circle[6] - inner.Circle[6];
                    var axialSize = AxisDistance(outer.Circle, inner.Circle);
                    if (!EquivalentValue(opening.Diameter, outer.Circle[6] * 2) ||
                        !EquivalentValue(AxisDistance(outer.Circle, opening.Axis), 0) ||
                        radialSize <= EntityTolerance || !EquivalentValue(radialSize, axialSize) ||
                        knownSize > 0 && !EquivalentValue(knownSize, radialSize) ||
                        !rims.Where(r=>DrawingAnnotationRules.SameOpening(r.Circle,inner.Circle)).Any(r=>
                            AdjacentFaces(r.Edge).Any(face => IsInternalCylinder(face, inner.Circle, inner.Circle[6] * 2))))
                        continue;

                    bool Measure(ViewGeometry cut)
                    {
                        var matchCount = 0;
                        if(!AxialProjection(cut.View,opening.Axis,out var along,out _)) return false;
                        var projectedOuter = ProjectSectionRim(parent, cut, outer.Circle, outer.Circle[6],along);
                        var projectedInner = ProjectSectionRim(parent, cut, inner.Circle, inner.Circle[6],along);
                        foreach (var edge in cut.Lines.Where(line => line.Dx > EntityTolerance && line.Dy > EntityTolerance))
                        {
                            if (edge.Entity is not IEdge native) continue;
                            var openingVertex = SectionRimVertex(edge, native, outer.Circle, outer.Circle[6], projectedOuter);
                            var insideVertex = SectionRimVertex(edge, native, inner.Circle, inner.Circle[6], projectedInner);
                            if (!SectionEdgeJoinsRims(edge, projectedOuter, projectedInner) &&
                                (openingVertex == null || insideVertex == null || ReferenceEquals(openingVertex, insideVertex))) continue;
                            matchCount++;
                            foreach(var reference in cut.Lines.Where(line => line.Entity is IEdge &&
                                (line.Aligned(true) || line.Aligned(false)) && edge.Touches(line))
                                .OrderByDescending(line=>line.Length).Take(2))
                                if(MakeChamfer(cut,edge,reference,radialSize)) return true;
                        }
                        PluginDiagnosticLog.Record("工程图局部剖视", cut.View.GetName2() +
                            " · 核实倒角斜边 " + matchCount + " 条 · 预期孔口 " + string.Join(" / ", projectedOuter.Select(SectionPointLog)) +
                            "，孔底 " + string.Join(" / ", projectedInner.Select(SectionPointLog)) +
                            "，剖面斜边 " + string.Join(" / ", cut.Lines.Where(line => line.Dx > EntityTolerance && line.Dy > EntityTolerance)
                                  .Take(4).Select(line => SectionPointLog(line.Start) + "→" + SectionPointLog(line.End))));
                        return false;
                    }
                    // P03 同轴回转件有台肩且投影轮廓对称时，可沿轴保留一半外形。
                    var hub=FindMainCircle(parent);
                    var axial=hub.HasValue && ExteriorCylinderRim(hub.Value) && SameAxis(hub.Value.Axis,opening.Axis);
                    var symmetric=axial && parent.Circles.All(c=>SameAxis(c.Axis,opening.Axis)) &&
                        parent.Lines.Count==0 && parent.Arcs.Count==0 && !parent.HasUnverifiedCurves &&
                        RevolvedOnly(parent.View,opening.Axis,allowFillets:true);
                    var kind=DrawingAnnotationRules.SelectCut(false,longitudinal:axial,symmetricExterior:symmetric,local:true);
                    if((kind==DrawingAnnotationRules.CutKind.Half && TryInPlace(parent,opening,inner.Circle,views,Measure,true)) ||
                        TryInPlace(parent,opening,inner.Circle,views,Measure) ||
                        TryPartialSection(parent,opening,Measure,longitudinal:axial)) return radialSize;
                }
            }
        }
        return 0;
    }

    private static bool ChamferParameters(IFeature owner,string config,out double height,out double angle,
        IModelDoc2 model=null)
    {
        height=angle=0;
        if(string.IsNullOrWhiteSpace(config)) return false;
        for(var d=owner.GetFirstDisplayDimension() as IDisplayDimension;d!=null;
            d=owner.GetNextDisplayDimension(d) as IDisplayDimension)
        {
            // 复开时只由当前模型及限定名称查参数，不解引用图纸显示尺寸的旧代理。
            var key=(d.GetNameForSelection()??"").Split('@');
            var parameter=model==null?d.GetDimension2(0):key.Length>=2 && key[1]==owner.Name?
                model.Parameter(key[0]+"@"+key[1]) as IDimension:null;
            if(parameter is not IDimension p || p.Tolerance?.Type!=0 || p.IsDesignTableDimension() ||
                DrawingAnnotationRules.PreserveChainControl(p.Name) ||
                p.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{config})
                    is not double[] {Length:1} values) return false;
            if(d.Type2==(int)swDimensionType_e.swAngularDimension && angle==0) angle=values[0];
            else if(height==0 && d.Type2==(int)swDimensionType_e.swLinearDimension) height=values[0];
            else return false;
        }
        return height>0 && angle>0 && angle<Math.PI/2;
    }

    private bool ReadChamferFeature(IView view,string feature,out double height,out double angle,IFeature owner=null)
    {
        height=angle=0;
        if(string.IsNullOrEmpty(feature) || view.ReferencedDocument is not IPartDoc part ||
            part is not IModelDoc2 model || view.ReferencedConfiguration is not {Length:>0} config) return false;
        if(audit==null)
            return (owner ?? part.FeatureByName(feature) as IFeature) is IFeature native &&
                ChamferParameters(native,config,out height,out angle,model);
        var path=model.GetPathName();
        if(string.IsNullOrEmpty(path)) return false;
        var key=(path.ToUpperInvariant(),config,feature);
        if(audit.ChamferFeatureValues.TryGetValue(key,out var captured))
        {
            (height,angle)=captured;
            return height>0 && angle>0;
        }
        if(audit.IsReopenedDraft)
        {
            audit.UnreadChamferFeatures.Add(key);
            return false;
        }
        var verified=(owner ?? part.FeatureByName(feature) as IFeature) is IFeature current &&
            ChamferParameters(current,config,out height,out angle,model);
        audit.ChamferFeatureValues[key]=verified?(height,angle):(0d,0d);
        return verified;
    }

    private string CurvedFeatureText(IFeature owner,IView view) =>
        ReadChamferFeature(view,owner.Name,out var height,out var angle,owner)
            ? DrawingAnnotationRules.CurvedChamfer(height,angle) : "";

    // C41 仅从当前配置读取受控距离。平面真形使用常规实体选择，禁止转入交互式锥面拾取。
    private bool CreateInclinedChamfer(ViewGeometry[] views,IFeature owner,string config,
        IDisplayDimension[] originals,double angle,List<string> findings)
    {
        if(string.IsNullOrWhiteSpace(config) || !(angle>0 && angle<Math.PI/2) ||
            originals.Any(d=>!CanReplacePlainDimension(d))) return false;
        if(!ChamferParameters(owner,config,out var height,out var actual) || Math.Abs(actual-angle)>1e-5) return false;
        var name=owner.Name;
        var candidates=from g in views
                       where g.Scale>0 && g.View.ReferencedConfiguration==config
                       from edge in g.Lines
                       where edge.Entity is IEdge && edge.Dx>EntityTolerance && edge.Dy>EntityTolerance &&
                           ChamferWall(edge.Entity,name)!=null
                       from reference in g.Lines
                       where reference.Entity is IEdge && reference.Length>EntityTolerance &&
                            (reference.Aligned(true) || reference.Aligned(false)) &&
                            SharedChamferEnd(edge,reference,g.Scale) &&
                            DrawingAnnotationRules.ChamferIncline(edge.Dx/g.Scale,edge.Dy/g.Scale,
                                (edge.Start[2]-edge.End[2])/g.Scale,height,angle,reference.Aligned(true))
                       let leader=ChamferLeader(g,edge)
                       where leader.Valid
                       orderby leader.Score
                       select (g,edge,reference,leader);
        var made=false;
        var handled=new HashSet<IFace2>();
        foreach(var c in candidates)
        {
            var wall=ChamferWall(c.edge.Entity,name);
            if(wall==null || handled.Contains(wall)) continue;
            if(!MakeChamfer(c.g,c.edge,c.reference,height,findings,c.leader,expectedAngle:angle)) continue;
            handled.Add(wall);
            made=true;
        }
        return made;
    }

    private static bool SharedChamferEnd(ProjectedEdge edge,ProjectedEdge other,double scale)
    {
        var tol=DrawingAnnotationRules.StationTolerance*scale;
        bool Same(double[] a,double[] b)=>a.Length>=3 && b.Length>=3 &&
            Math.Abs(a[0]-b[0])<=tol && Math.Abs(a[1]-b[1])<=tol && Math.Abs(a[2]-b[2])<=tol;
        return Math.Abs(other.Start[2]-other.End[2])<=tol &&
            (Same(edge.Start,other.Start) || Same(edge.Start,other.End) ||
             Same(edge.End,other.Start) || Same(edge.End,other.End));
    }

    // 圆锥倒角沿轴向投影时，斜边是轮廓线。两端圆边只用于核对尺寸，不能用跨圆心的线性尺寸代替引线。
    private double CreateCoaxialChamfer(ViewGeometry[] views, string feature,
        double candidateSize,List<string> findings)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { feature };
        foreach (var geometry in views)
        {
            var rims=geometry.Rims.Concat(geometry.EndArcs).Where(r=>ChamferOwner(r.Entity,known)!=null).ToArray();
            for(int i=0;i<rims.Length;i++)
            for(int j=i+1;j<rims.Length;j++)
            {
                var a=rims[i];
                var b=rims[j];
                var size=Math.Abs(a.Diameter-b.Diameter)/2;
                if(size<=EntityTolerance || !SameAxis(a.Axis,b.Axis) || candidateSize>0 && !EquivalentValue(size,candidateSize) ||
                    !Is45Degrees(Math.Atan2(size,AxisDistance(a.Axis,b.Axis))) ||
                    !AdjacentFaces(a.Entity).Intersect(AdjacentFaces(b.Entity)).Any(f=>
                        f.GetSurface() is ISurface cone && cone.IsCone() && f.GetFeature() is IFeature owner && owner.Name==feature)) continue;
                if(ConeLeader(views,feature,size,Math.PI/4)) return size;
                return 0;
            }
        }
        return 0;
    }

    private void CenterChamferAttachment(ViewGeometry g,ProjectedEdge edge,IDisplayDimension d,IAnnotation a)
    {
        try
        {
            if(d.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=1 ||
                data.GetArrowHeadAtIndex2(0) is not double[] p || p.Length<2) return;
            var tip=ChamferAnchor(edge);
            if(!DrawingAnnotationRules.CenteredChamferTip(DrawingAnnotationRules.TipFraction(p[0],p[1],edge.Start,edge.End)) &&
                a.SetLeaderAttachmentPointAtIndex(0,tip.X,tip.Y,0) &&
                (a.IsDangling() || a.GetAttachedEntities3() is not object[] refs || !refs.Contains(edge.Entity)))
            {
                a.SetLeaderAttachmentPointAtIndex(0,p[0],p[1],0);
                return;
            }
            var normal=DrawingAnnotationRules.ChamferNormal(edge.End[0]-edge.Start[0],edge.End[1]-edge.Start[1],
                tip.X-g.Bounds.X,tip.Y-g.Bounds.Y);
            if(NativeChamferRoute(d,a) is not double[] path ||
                !DrawingAnnotationRules.CenteredChamferRoute(path,edge.Start,edge.End,g.Scale) ||
                a.GetPosition() is not double[] old || old.Length<3 ||
                a.GetAttachedEntities3() is not object[] saved || saved.Length!=2 ||
                DrawingDimensionLabel.Read(g.View,d,a) is not DrawingDimensionLabel label ||
                !chamferObstacles.TryGetValue(g,out var obstacles)) return;
            // 原生倒角可能没有公开引线点列。用显示数据量出文字基点至折点的偏移。
            var k=path.Length-6;
            var sites=from site in DrawingAnnotationRules.ChamferClearancePositions(old[0],old[1],tip.X,tip.Y,
                    normal.X,normal.Y,label.Bounds.Width,pitch.Step,path).Take(7)
                let ink=label.Bounds.Offset(site.X-old[0],site.Y-old[1])
                where page.Contains(ink,0) && !title.Intersects(ink,0) &&
                    !chamferViews.Any(v=>v.Bounds.Inset(v.Border).Intersects(ink,0))
                let cost=obstacles.Where(o=>o.Annotation!=a).Sum(o=>o.RouteInterference(tip.X,tip.Y,
                    site.X-Math.Sign(normal.X)*Math.Abs(old[0]-path[k]),site.Y-old[1]+path[k+1],ink))
                orderby cost, DrawingDimensionLabel.ChamferNeighbours(obstacles,a,ink,pitch.Step)
                select site;
            var accepted=false;
            try
            {
                foreach(var site in sites)
                {
                    if(!a.SetPosition2(site.X,site.Y,old[2]) || a.IsDangling() ||
                        a.GetAttachedEntities3() is not object[] actual || actual.Length!=saved.Length || !saved.All(actual.Contains) ||
                        NativeChamferRoute(d,a) is not double[] moved ||
                        !DrawingAnnotationRules.NormalChamferPath(normal.X,normal.Y,moved) ||
                        !DrawingAnnotationRules.CenteredChamferRoute(moved,edge.Start,edge.End,g.Scale)) continue;
                    accepted=true;
                    break;
                }
            }
            finally { if(!accepted) a.SetPosition2(old[0],old[1],old[2]); }
        }
        catch(COMException error) { RecordNativeAnnotation("倒角中点",g.View,error); }
    }


    internal DrawingIndependentSession ChamferSession { get; set; }

    // 对应 SW Commands 类型库 swCommands_ChamferDimension、swCommands_PmOK/PmCancel
    // 和 swMouse_MouseMove/Click。只操作当前新草稿的 IModelView，不发送桌面输入。
    private IDisplayDimension CommandChamfer(ViewGeometry g,ProjectedEdge edge,ProjectedEdge reference)
    {
        if(ChamferSession==null || audit!=null) return null;
        // 不让两个专用进程同时进入 SW 的交互放置阶段。超时仍有非交互路径。
        using var gate=new System.Threading.Mutex(false,@"Local\UPLM.DrawingChamferCommand");
        try
        {
            if(!gate.WaitOne(TimeSpan.FromSeconds(12)))
            {
                PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 其他出图会话正在放置倒角");
                return null;
            }
        }
        catch(System.Threading.AbandonedMutexException) { }
        try { return PlaceCommandChamfer(g,edge,reference,true); }
        finally { gate.ReleaseMutex(); }
    }

    private IDisplayDimension PlaceCommandChamfer(ViewGeometry g,ProjectedEdge edge,ProjectedEdge reference,bool retry)
    {
        const int chamfer=366,accept=-2,cancel=-1,move=1,click=512;
        var app=ChamferSession?.Application;
        if(app==null || audit!=null || g.View.ReferencedDocument is not IPartDoc ||
            edge.Entity is not IEdge first || reference.Entity is not IEdge second ||
            g.View.Type is (int)swDrawingViewTypes_e.swDrawingSectionView or (int)swDrawingViewTypes_e.swDrawingDetailView
                or (int)swDrawingViewTypes_e.swDrawingAuxiliaryView ||
            DrawingAnnotationRules.ChamferLeadPick(edge.Start,edge.End,reference.Start,reference.End,g.Scale) is not { } lead ||
            document.ActiveView is not IModelView canvas || canvas.GetMouse() is not IMouse mouse ||
            !ReferenceEquals(app.IActiveDoc2,document)) return null;
        var body=g.Bounds.Inset(g.Border);
        var step=DrawingAnnotationRules.ExposedStepChamfer(edge.Start,edge.End,reference.Start,reference.End,
            body.Left,body.Bottom,body.Right,body.Top,g.Scale);
        if(!step && !DrawingAnnotationRules.ExternalChamferCorner(edge.Start,edge.End,body.Left,body.Bottom,body.Right,body.Top,g.Scale))
        {
            PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 非外轮廓角");
            return null;
        }
        // 必须是 B-rep 中的同一个顶点，排除两实体投影相邻、不同深度、同位置的断边。
        var start=second.GetStartVertex();
        var end=second.GetEndVertex();
        bool Shared(object v)=>v is IVertex && (ReferenceEquals(v,start) || ReferenceEquals(v,end));
        if(Shared(first.GetStartVertex())==Shared(first.GetEndVertex()))
        {
            PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 无唯一公共顶点");
            return null;
        }
        var mid=ChamferAnchor(edge);
        var n=DrawingAnnotationRules.ChamferNormal(edge.End[0]-edge.Start[0],edge.End[1]-edge.Start[1],
            mid.X-g.Bounds.X,mid.Y-g.Bounds.Y);
        var radius=edge.Dx*6;
        var length=Math.Min(radius*.65,pitch.Step);
        var mgr=(ISelectionMgr)document.SelectionManager;
        var dr=(IDrawingDoc)document;
        var prior=new HashSet<string>(Dimensions(g.View).Select(d=>d.GetNameForSelection()),StringComparer.Ordinal);
        var countBefore=g.View.GetDisplayDimensionCount();
        var scale=canvas.Scale2;
        var origin=canvas.Translation3;
        var redraw=canvas.EnableGraphicsUpdate;
        var active=false;
        var finished=false;
        IDisposable picking=null;
        void Guard()
        {
            if(!ReferenceEquals(app.IActiveDoc2,document) || !ReferenceEquals(document.ActiveView,canvas))
                throw new DrawingToolException("当前工程图或窗口已变化，已停止本次倒角标注。");
        }
        bool Pick(double x,double y)
        {
            Guard();
            if(!mouse.MoveXYZ(x,y,0,move)) return false;
            // 等待本视图完成预览刷新。鼠标接口成功只说明输入已送出。
            document.GraphicsRedraw2();
            Guard();
            if(mgr.GetSelectedObjectCount2(-1)!=2 || !Selected(1,edge.Entity) || !Selected(2,reference.Entity) ||
                !mouse.MoveXYZ(x,y,0,click)) return false;
            var count=g.View.GetDisplayDimensionCount();
            if(count==countBefore)
            {
                document.GraphicsRedraw2();
                Guard();
                count=g.View.GetDisplayDimensionCount();
            }
            PluginDiagnosticLog.Record("C19 放置回读",g.View.GetName2()+" · "+countBefore+" → "+count);
            return true;
        }
        bool PickEdge(double x,double y,bool append)
        {
            Guard();
            return document.Extension.SelectByID2("","EDGE",x,y,0,append,0,null,0);
        }
        bool Probe(double x,double y,object expected)
        {
            try
            {
                // 普通鼠标点选可能只激活视图。按图纸坐标拾取真实边，另外排除该位置的文字和线段。
                var gap=edge.Dx*.02;
                var area=new DrawingBounds(x-gap,y-gap,x+gap,y+gap);
                if(!chamferObstacles.TryGetValue(g,out var obstacles) || obstacles.Any(o=>o.BlocksPick(area)) ||
                    chamferViews.Any(v=>v.View!=g.View && v.Bounds.Intersects(area,0))) return false;
                var z=Math.Max(0,edge.Start[2])+radius;
                var ext=document.Extension;
                if(!ext.SelectByRay(x,y,z,0,0,-1,gap,(int)swSelectType_e.swSelEDGES,false,0,0)
                    && !ext.SelectByID2("","EDGE",x,y,0,false,0,null,0)) return false;
                return mgr.GetSelectedObjectCount2(-1)==1 && Selected(1,expected);
            }
            catch(COMException ex)
            {
                RecordNativeAnnotation("倒角选点预检",g.View,ex);
                return false;
            }
            finally { document.ClearSelection2(true); }
        }
        bool Selected(int i,object expected)=>ReferenceEquals(mgr.GetSelectedObject6(i,-1),expected) &&
            ReferenceEquals(mgr.GetSelectedObjectsDrawingView2(i,-1),g.View);
        try
        {
            stop.ThrowIfCancellationRequested();
            if(!redraw) canvas.EnableGraphicsUpdate=true;
            if(!dr.ActivateView(g.View.GetName2())) return null;
            document.ClearSelection2(true);
            Guard();
            picking=ChamferSession.BeginPick(document);
            if(picking==null)
            {
                PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 无法核实独立窗口或有活动弹窗");
                return null;
            }
            document.SetPickMode();
            if(!dr.ActivateView(g.View.GetName2())) return null;
            document.ClearSelection2(true);
            document.ViewZoomTo2(mid.X-radius,mid.Y-radius,0,mid.X+radius,mid.Y+radius,0);
            Guard();
            stop.ThrowIfCancellationRequested();
            document.GraphicsRedraw2();
            if(!dr.ActivateView(g.View.GetName2()) ||
                !Probe(mid.X,mid.Y,edge.Entity) || !Probe(lead.X,lead.Y,reference.Entity))
            {
                PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 放大后试选未命中两条指定边");
                return null;
            }
            active=app.RunCommand(chamfer,"");
            var diagonal=active && PickEdge(mid.X,mid.Y,false) && mgr.GetSelectedObjectCount2(-1)==1 &&
                Selected(1,edge.Entity);
            var adjacent=diagonal && PickEdge(lead.X,lead.Y,true) && mgr.GetSelectedObjectCount2(-1)==2 &&
                Selected(1,edge.Entity) && Selected(2,reference.Entity);
            if(diagonal && mgr.GetSelectionPoint2(1,-1) is double[] at)
                PluginDiagnosticLog.Record("C19 中点",g.View.GetName2()+" · 台阶 "+step+" · "+mid.X+","+mid.Y+
                    " · 回读 "+at[0]+","+at[1]+" · 邻边 "+adjacent);
            if(adjacent && Pick(mid.X+n.X*length,mid.Y+n.Y*length))
            {
                Guard();
                if(!app.RunCommand(accept,"")) throw new DrawingToolException("原生倒角命令未能结束，请检查当前草稿。");
                active=false;
                finished=true;
            }
            else PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 命令 "+active+" · 斜边 "+
                diagonal+" · 邻边 "+adjacent+" · 选择数 "+mgr.GetSelectedObjectCount2(-1));
        }
        finally
        {
            try
            {
                Guard();
                if(active && !app.RunCommand(cancel,"")) throw new DrawingToolException("原生倒角命令未能取消，已停止本次出图。");
                document.SetPickMode();
                document.ClearSelection2(true);
            }
            finally
            {
                picking?.Dispose();
                canvas.Scale2=scale;
                canvas.Translation3=origin;
                canvas.EnableGraphicsUpdate=redraw;
            }
        }
        var current=Dimensions(g.View).ToArray();
        var added=current.Where(d=>!prior.Contains(d.GetNameForSelection())).ToArray();
        if(retry && finished && added.Length==0 && prior.SetEquals(current.Select(d=>d.GetNameForSelection())) &&
            ChamferSession.CanPick(document))
        {
            PluginDiagnosticLog.Record("C19 放置重试",g.View.GetName2()+" · 两边已核实，未产生尺寸");
            return PlaceCommandChamfer(g,edge,reference,false);
        }
        if(added.Length==0)
        {
            PluginDiagnosticLog.Record("C19 非交互",g.View.GetName2()+" · 未生成原生倒角");
            return null;
        }
        if(added.Length!=1 || added[0].Type2!=(int)swDimensionType_e.swChamferDimension ||
            added[0].GetAnnotation() is not IAnnotation a || a.GetAttachedEntities3() is not object[] refs ||
            refs.Length!=2 || !refs.Contains(edge.Entity) || !refs.Contains(reference.Entity))
            throw new DrawingToolException("未核实原生倒角的斜边与邻边，已停止保存该草稿。");
        PluginDiagnosticLog.Record("C06 原生命令",added[0].GetNameForSelection());
        return added[0];
    }


    private bool SelectChamferMidpoint(ViewGeometry g,ProjectedEdge line)
    {
        if(line.Entity is IEntity entity)
        {
            var tip=ChamferAnchor(line);
            var select=(SelectData)((ISelectionMgr)document.SelectionManager).CreateSelectData();
            select.View=(View)g.View;
            select.X=tip.X;
            select.Y=tip.Y;
            if(entity.Select4(false,select))
            {
                // 选取实体后再核对选点，避免原生倒角尺寸沿用实体默认的近端选点。
                try
                {
                    var selections=(ISelectionMgr)document.SelectionManager;
                    if(selections.GetSelectedObjectCount2(-1)==1)
                        selections.SetSelectionPoint2(1,-1,tip.X,tip.Y,0);
                }
                catch(COMException error) { RecordNativeAnnotation("倒角选点",g.View,error); }
                return true;
            }
        }
        return line.Entity is not IFace2 && SelectInView(g.View,line.Entity,false);
    }

    // C09 排版后从当前折点重算外法线位置，保留原生倒角、箭头样式和加工范围。
    private static double[] NativeChamferRoute(IDisplayDimension d,IAnnotation a) =>
        NativeChamferRoute(d,a,out _);

    internal static double[] NativeChamferRoute(IDisplayDimension d,IAnnotation a,out double arrowWidth)
    {
        arrowWidth=0;
        if(d.GetDisplayData() is not IDisplayData data || data.GetArrowHeadCount()!=1 ||
            data.GetArrowHeadAtIndex2(0) is not double[] tip || tip.Length<2) return null;
        arrowWidth=DrawingAnnotationRules.ChamferArrowWidth(tip);
        if(a.GetLeaderCount()==1 && a.GetLeaderPointsAtIndex(0) is double[] path && path.Length>=6 && path.Length%3==0)
        {
            if(Close(path[path.Length-3],tip[0]) && Close(path[path.Length-2],tip[1])) return path;
            if(Close(path[0],tip[0]) && Close(path[1],tip[1]))
                return Enumerable.Range(0,path.Length/3).Reverse().SelectMany(k=>path.Skip(3*k).Take(3)).ToArray();
        }
        // 某些原生倒角没有提供引线点列，改读实际绘制的箭尖相邻线段。
        foreach(var l in DisplaySegments(data).Where(l=>l.Length>=6))
        {
            int i=l.Length-6;
            if(Close(l[i],tip[0]) && Close(l[i+1],tip[1]))
                return new[]{l[i+3],l[i+4],0d,tip[0],tip[1],0d};
            if(Close(l[i+3],tip[0]) && Close(l[i+4],tip[1]))
                return new[]{l[i],l[i+1],0d,tip[0],tip[1],0d};
        }
        return null;
    }

    private readonly HashSet<string> finalChamferNames=new(StringComparer.Ordinal);

    // C21 全部重建后只对已证实的原生从动倒角重试落点，持久性仍以复开为准。
    internal void FinishChamferTips(IDrawingDoc drawing,List<string> findings)
    {
        if(finalChamferNames.Count==0) return;
        foreach(var view in ((object[])drawing.GetViews()).OfType<object[]>().SelectMany(page=>page.OfType<IView>()))
        {
            if(view.ReferencedDocument is not IPartDoc) continue;
            foreach(var d in Dimensions(view))
            {
                if(d.Type2!=(int)swDimensionType_e.swChamferDimension || !finalChamferNames.Contains(d.GetNameForSelection())) continue;
                try
                {
                    if(!RebuiltChamferTip(view,d,findings))
                        findings.Add(view.GetName2()+" · C06 未能确认斜边中点，保留原生倒角，请核对。");
                }
                catch(COMException ex)
                {
                    RecordNativeAnnotation("倒角参考点",view,ex);
                    findings.Add(view.GetName2()+" · C06 未能读取倒角参考点，请复核。");
                }
            }
        }
    }

    private bool RebuiltChamferTip(IView view,IDisplayDimension d,List<string> findings)
    {
        if(DrawingAnnotationRules.ReadbackKey(d.GetNameForSelection(),view.GetName2(),out var model)==null || model ||
            d.GetOverride() || d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
            a.GetAttachedEntities3() is not object[] refs || refs.Length!=2 ||
            view.ModelToViewTransform?.ArrayData is not double[] matrix ||
            d.GetDimension2(0) is not IDimension parameter || !parameter.IsReference() ||
            !ReadChamfer(d,out var size,out var angle) ||
            NativeChamferRoute(d,a) is not double[] path) return false;
        var scale=view.ScaleDecimal;
        foreach(var e in refs.OfType<IEdge>())
        {
            if(e.GetCurve() is not ICurve curve || !curve.IsLine()) continue;
            var range=e.GetCurveParams3();
            if(range?.StartPoint is not double[] p || range.EndPoint is not double[] q ||
                DrawingAnnotationRules.ProjectPoint(p,matrix) is not double[] from ||
                DrawingAnnotationRules.ProjectPoint(q,matrix) is not double[] to ||
                !DrawingAnnotationRules.ChamferProjection(Math.Abs(to[0]-from[0])/scale,Math.Abs(to[1]-from[1])/scale,
                    (to[2]-from[2])/scale,size,angle)) continue;
            if(!DrawingAnnotationRules.CenteredChamferRoute(path,from,to,scale) &&
                a.GetLeaderCount()==1 && path.Length>=6)
            {
                var tip=path.Length-3;
                var accepted=false;
                if(a.SetLeaderAttachmentPointAtIndex(0,(from[0]+to[0])/2,(from[1]+to[1])/2,0))
                {
                    try
                    {
                        if(!a.IsDangling() && a.GetAttachedEntities3() is object[] current &&
                            current.Length==refs.Length && refs.All(current.Contains) &&
                            NativeChamferRoute(d,a) is double[] moved &&
                            DrawingAnnotationRules.CenteredChamferRoute(moved,from,to,scale) &&
                            ReadChamfer(d,out var actual,out var degrees) && Is45Degrees(degrees) && EquivalentValue(actual,size))
                        {
                            path=moved;
                            accepted=true;
                        }
                    }
                    finally
                    {
                        if(!accepted && !a.SetLeaderAttachmentPointAtIndex(0,path[tip],path[tip+1],0))
                            findings.Add(view.GetName2()+" · C21 原生倒角箭头位置未能恢复，请核对。");
                    }
                }
                PluginDiagnosticLog.Record("C21 重建落点",view.GetName2()+" · "+d.GetNameForSelection()+" · "+accepted);
            }
            var body=DrawingBounds.Read(view).Inset(viewBorder);
            var normal=DrawingAnnotationRules.ChamferNormal(to[0]-from[0],to[1]-from[1],
                (from[0]+to[0])/2-body.X,(from[1]+to[1])/2-body.Y);
            if(!DrawingAnnotationRules.NormalChamferPath(normal.X,normal.Y,path))
                findings.Add(view.GetName2()+" · C08 强制重建后倒角引线未沿外法向，请复核。");
            return DrawingAnnotationRules.CenteredChamferRoute(path,from,to,scale);
        }
        return false;
    }

    private void ClearNativeChamfers(IReadOnlyDictionary<IView,DrawingBounds> bodies,List<DrawingDimensionLabel> labels,List<string> findings)
    {
        for(int i=0;i<labels.Count;i++)
        {
            var label=labels[i];
            var d=label.NativeChamfer;
            if(d==null || !bodies.TryGetValue(label.View,out var body) || !body.Valid) continue;
            var a=label.Annotation;
            try
            {
                if(a.IsDangling() || NativeChamferRoute(d,a,out var arrowWidth) is not double[] path ||
                    path.Length<6 || path.Length%3!=0 || a.GetAttachedEntities3() is not object[] refs ||
                    !ReadChamfer(d,out var size,out var angle)) continue;
                var tip=path.Length-3;
                var tx=path[tip];
                var ty=path[tip+1];
                var transform=label.View.ModelToViewTransform;
                var scale=label.View.ScaleDecimal;
                if(transform==null || scale<=0 || label.View.ReferencedDocument is not IPartDoc) continue;
                foreach(var e in refs.OfType<IEdge>())
                {
                    if(e.GetCurve() is not ICurve c || !c.IsLine()) continue;
                    var range=e.GetCurveParams3();
                    var from=Project(range?.StartPoint as double[],null,transform);
                    var to=Project(range?.EndPoint as double[],null,transform);
                    if(from==null || to==null || !DrawingAnnotationRules.ChamferProjection(Math.Abs(to[0]-from[0])/scale,
                        Math.Abs(to[1]-from[1])/scale,(to[2]-from[2])/scale,size,angle)) continue;
                    finalChamferNames.Add(d.GetNameForSelection());
                    // 错向时 SW 可能把原箭头吸向顶点。以原生引用的斜边中点规划目标，再从实际箭头复核。
                    tx=(from[0]+to[0])/2;
                    ty=(from[1]+to[1])/2;
                    var n=DrawingAnnotationRules.ChamferNormal(to[0]-from[0],to[1]-from[1],tx-body.X,ty-body.Y);
                    var outside=!body.Intersects(label.Bounds,0) && DrawingAnnotationRules.ExternalChamferPath(n.X,n.Y,path);
                    var normal=outside && DrawingAnnotationRules.NormalChamferPath(n.X,n.Y,path);
                    var safe=normal && !labels.Any(peer=>peer.Annotation!=a && label.ChamferContact(peer,body));
                    var near=DrawingDimensionLabel.ChamferNeighbours(labels,a,label.Bounds,pitch.Step);
                    if(safe && near<2) break;
                    var pos=label.Position;
                    var accepted=false;
                    try
                    {
                        foreach(var site in label.ChamferSites(labels,bodies.Values.ToArray(),page,title,
                            tx,ty,n.X,n.Y,pitch.Step,path,arrowWidth))
                        {
                            if(safe && !DrawingAnnotationRules.ChamferCrowded(near,site.Near)) continue;
                            if(!a.SetPosition2(site.X,site.Y,pos[2]) || a.IsDangling() ||
                                a.GetAttachedEntities3() is not object[] now || now.Length!=refs.Length || !refs.All(now.Contains) ||
                                NativeChamferRoute(d,a) is not double[] next || !DrawingAnnotationRules.ExternalChamferPath(n.X,n.Y,next) ||
                                !DrawingAnnotationRules.NormalChamferPath(n.X,n.Y,next) ||
                                !DrawingAnnotationRules.CanMoveChamferText(path,next,from,to,scale) ||
                                DrawingDimensionLabel.Read(label.View,d,a) is not DrawingDimensionLabel moved ||
                                !page.Contains(moved.Bounds,0) || title.Intersects(moved.Bounds,0) ||
                                safe && (!DrawingAnnotationRules.ChamferCrowded(near,
                                    DrawingDimensionLabel.ChamferNeighbours(labels,a,moved.Bounds,pitch.Step)) ||
                                    !DrawingAnnotationRules.CenteredChamferRoute(next,from,to,scale)) ||
                                bodies.Values.Any(b=>b.Intersects(moved.Bounds,0)) ||
                                labels.Any(peer=>peer.Annotation!=a && moved.ChamferContact(peer,body))) continue;
                            labels[i]=moved;
                            accepted=true;
                            break;
                        }
                    }
                    finally { if(!accepted) a.SetPosition2(pos[0],pos[1],pos[2]); }
                    if(!accepted && !outside) findings.Add(label.View.GetName2()+" · C09 外倒角暂无安全外引位置，请核对引线及净空。");
                    break;
                }
            }
            catch(COMException ex) { RecordNativeAnnotation("倒角外引",label.View,ex); findings.Add("C09 请核对倒角是否向外引出。"); }
        }
    }

    internal void VerifyLinkedChamfers(DrawingReadback saved,List<string> findings)
    {
        foreach (var group in groupedChamfers)
        {
            var prefix = DrawingAnnotationRules.ChamferPrefix(group.Count);
            var count = saved.Views.Where(v => v.GetName2() == group.View).SelectMany(saved.Dimensions)
                .Count(d =>
                {
                    if(string.IsNullOrEmpty(group.Annotation) || saved.Annotation(d) is not IAnnotation a ||
                        a.GetName()!=group.Annotation || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return false;
                    if(saved.Dangling(a)) throw new DrawingToolException(group.View+" · 合注倒角已失联，本件未提交。");
                    if(a.GetAttachedEntityCount3()<=0 || !ReadChamfer(d,out var value,out var angle,saved)) return false;
                    var matches=DrawingAnnotationRules.MatchesChamfer(value,angle,group.Size);
                    if(!matches && value>0 && angle>0)
                        throw new DrawingToolException(group.View+" · 合注倒角复开后尺寸或角度不符，本件未提交。");
                    return matches && saved.Prefix(d)==prefix;
                });
            if (count != 1) findings.Add(group.View+" · 同面倒角数量或尺寸关联待核对。");
        }
    }

    // 角度可能是唯一导入的尺寸。长度必须属于同一配置下唯一、无独立公差的倒角参数。
    private static double ReadChamferLeg(IFeature feature,string config)
    {
        if(string.IsNullOrWhiteSpace(config)) return 0;
        double size=0;
        for(var d=feature.GetFirstDisplayDimension() as IDisplayDimension; d!=null;
            d=feature.GetNextDisplayDimension(d) as IDisplayDimension)
        {
            if(d.GetDimension2(0) is not IDimension p || p.Tolerance?.Type!=0 ||
               p.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration,new[]{config})
                   is not double[] {Length:1} values) return 0;
            if(d.Type2==(int)swDimensionType_e.swAngularDimension && Is45Degrees(values[0])) continue;
            if(size>0 || !LinearChamferSize(d) || !(values[0]>0)) return 0;
            size=values[0];
        }
        return size;
    }

    private bool TrimmedPlanarLeader(ViewGeometry[] views,string feature,double full,List<string> findings)
    {
        var known=new HashSet<string>(StringComparer.OrdinalIgnoreCase){feature};
        foreach(var g in views)
        foreach(var line in g.Lines.Where(e=>DrawingAnnotationRules.TrimmedChamfer(e.Dx/g.Scale,e.Dy/g.Scale,
            (e.End[2]-e.Start[2])/g.Scale,full) && ChamferOwner(e.Entity,known)==feature))
        {
            // 只用同平面、正交于坐标轴的实际邻边。相切圆角切短斜边时，延长线交点必须仍在原两腿范围内。
            bool Supports(ProjectedEdge r)
            {
                if(r.Entity is not IEdge || r.Length<=EntityTolerance ||
                    Math.Abs(r.Start[2]-line.Start[2])>DrawingAnnotationRules.StationTolerance*g.Scale ||
                    Math.Abs(r.End[2]-line.Start[2])>DrawingAnnotationRules.StationTolerance*g.Scale ||
                    !(r.Aligned(true) || r.Aligned(false))) return false;
                var i=r.Aligned(true)?1:0;
                var t=(r.Start[i]-line.Start[i])/(line.End[i]-line.Start[i]);
                return (t<=1e-5 || t>=1-1e-5) && Math.Max(Math.Abs(t),Math.Abs(1-t))*line.Dx<=
                    (full+DrawingAnnotationRules.StationTolerance)*g.Scale &&
                    AdjacentFaces(line.Entity).Intersect(AdjacentFaces(r.Entity)).Any(f=>f.GetSurface() is ISurface p && p.IsPlane());
            }
            foreach(var r in g.Lines.Where(Supports).OrderByDescending(p=>line.Touches(p)).Take(2))
                if(MakeChamfer(g,line,r,full,findings)) return true;
        }
        return false;
    }

    private static double ReadFeatureAngle(IFeature feature, string configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration)) return double.NaN;
        for (var displayed = feature.GetFirstDisplayDimension() as IDisplayDimension; displayed != null;
            displayed = feature.GetNextDisplayDimension(displayed) as IDisplayDimension)
            if (displayed.Type2 == (int)swDimensionType_e.swAngularDimension
                && displayed.GetDimension2(0)?.GetSystemValue3((int)swInConfigurationOpts_e.swSpecifyConfiguration,
                    new[] { configuration }) is double[] values && values.Length == 1)
                return values[0];
        return double.NaN;
    }

    private static bool LinearChamferSize(IDisplayDimension item)
    {
        var type = (swDimensionType_e)item.Type2;
        return (type == swDimensionType_e.swLinearDimension || type == swDimensionType_e.swHorLinearDimension ||
            type == swDimensionType_e.swVertLinearDimension) && item.ShowDimensionValue && ReadValue(item) > 0
            && string.IsNullOrEmpty(item.GetText(TextPrefix))
            && string.IsNullOrEmpty(item.GetText((int)swDimensionTextParts_e.swDimensionTextSuffix));
    }

    private static HashSet<string> VisibleChamfers(ViewGeometry geometry, HashSet<string> features)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var edge in geometry.Lines)
        {
            if (edge.Dx <= EntityTolerance || edge.Dy <= EntityTolerance) continue;
            var owner = ChamferOwner(edge.Entity, features);
            if (owner != null) result.Add(owner);
        }

        var profiles = geometry.Rims.Select(rim => ChamferOwner(rim.Entity, features)).Where(owner => owner != null)
            .GroupBy(owner => owner, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (profiles.Count == 0) return result;
        foreach (var component in (geometry.View.GetVisibleComponents() as object[] ?? Array.Empty<object>()).OfType<Component2>())
        {
            var visible = geometry.View.GetVisibleEntities2(component, (int)swViewEntityType_e.swViewEntityType_Face) as object[];
            foreach (var face in (visible ?? Array.Empty<object>()).OfType<IFace2>())
            {
                if (face.GetSurface() is ISurface surface && surface.IsCone() &&
                    face.GetFeature() is IFeature feature && profiles.Contains(feature.Name))
                    result.Add(feature.Name);
            }
        }
        return result;
    }

    private static bool IsVisibleChamferAttachment(ViewGeometry geometry, IDisplayDimension dimension, string feature)
    {
        if (dimension.GetAnnotation() is not IAnnotation annotation || annotation.IsDangling() ||
            annotation.GetAttachedEntities3() is not object[] attached) return false;
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { feature };
        return attached.Any(entity => entity is ISilhouetteEdge silhouette && silhouette.GetFace() is IFace2 face &&
            face.GetFeature() is IFeature own && own.Name==feature || geometry.Lines.Any(edge => ReferenceEquals(edge.Entity, entity) &&
            edge.Dx > EntityTolerance && edge.Dy > EntityTolerance && ChamferOwner(edge.Entity, known) != null));
    }

    private static string ChamferOwner(object entity, HashSet<string> known)
    {
        var faces = (entity as IEdge)?.GetTwoAdjacentFaces2() as object[];
        foreach (var face in (faces ?? Array.Empty<object>()).OfType<IFace2>())
            if (face.GetFeature() is IFeature feature && known.Contains(feature.Name)) return feature.Name;
        return null;
    }

    private static (IFace2 Plane,string Feature) ChamferScope(object edge)
    {
        IFace2 plane = null;
        string feature = null;
        foreach (var face in AdjacentFaces(edge))
        {
            if (face.GetFeature() is IFeature f && f.GetTypeName2() == "Chamfer") feature = f.Name;
            else if (face.GetSurface() is ISurface s && s.IsPlane()) plane = face;
        }
        return (plane,feature);
    }

    // HS18 只从实际斜边相邻的倒角面出发。相邻平面必须有整个闭环由同一等距特征加工。
    // 圆柱口/锥口也可能只有一条完整圆边。不能按可见线段数折算倒角数量。
    private static bool ContinuousRim(object edge,string feature)
    {
        foreach (var bevel in AdjacentFaces(edge))
        {
            if (bevel.GetFeature() is not IFeature owner || owner.Name!=feature || owner.GetTypeName2()!="Chamfer" ||
                owner.GetDefinition() is not IChamferFeatureData2 spec) continue;
            var uniform = spec.Type == (int)swChamferType_e.swChamferEqualDistance ||
                spec.Type == (int)swChamferType_e.swChamferAngleDistance && Is45Degrees(spec.EdgeChamferAngle) ||
                spec.Type == (int)swChamferType_e.swChamferDistanceDistance && spec.EqualDistance;
            if (!uniform) continue;
            foreach (var boundary in (bevel.GetEdges() as object[] ?? Array.Empty<object>()).OfType<IEdge>())
            foreach (var face in AdjacentFaces(boundary))
            {
                if (face.GetFeature() is IFeature ownerFace && ownerFace.Name==feature ||
                    face.GetSurface() is not ISurface surface || !surface.IsPlane()) continue;
                foreach (var loop in (face.GetLoops() as object[] ?? Array.Empty<object>()).OfType<ILoop2>())
                {
                    if (loop.GetEdges() is not object[] edges || edges.Length==0 || edges.Length>EntityLimit ||
                        !edges.Contains(boundary) || edges.Length!=loop.GetEdgeCount()) continue;
                    if (edges.All(e=>AdjacentFaces(e).Any(f=>f.GetFeature() is IFeature other &&
                        other.GetTypeName2()=="Chamfer" && other.Name==feature))) return true;
                }
            }
        }
        return false;
    }

    private static bool PerimeterInstruction(object edge,IDisplayDimension dimension,string text,
        string label,List<string> findings,bool writing)
    {
        var owner = AdjacentFaces(edge).Select(face=>face.GetFeature()).OfType<IFeature>()
            .FirstOrDefault(feature=>feature.GetTypeName2()=="Chamfer");
        var explicitText=DrawingAnnotationRules.PerimeterText(text);
        if (!explicitText && !DrawingAnnotationRules.PerimeterText(owner?.Name)) return false;
        var instruction=explicitText ? text : owner.Name;
        if (owner==null || DrawingAnnotationRules.HasCornerCount(text) ||
            !DrawingAnnotationRules.CanExpressPerimeter(instruction,ContinuousRim(edge,owner.Name),true,true,true))
            findings.Add(label+" · HS18 沿周倒角的闭合范围或离散数量待核实，保留原标注。");
        else if (!explicitText)
        {
            if (writing && string.IsNullOrWhiteSpace(dimension.GetText(TextPrefix)) &&
                string.IsNullOrWhiteSpace(dimension.GetText(TextSuffix)))
                dimension.SetText(TextPrefix,"沿周倒角 ");
            if (!DrawingAnnotationRules.PerimeterText(dimension.GetText(TextPrefix)))
                findings.Add(label+" · HS18 请核对倒角是否需注明沿周范围。");
        }
        return true;
    }

    private readonly Dictionary<(IView,string),string> chamferFamilies=new();

    // 同面跨特征合并须核实相同配置、距离和角度，任何独立要求均保留原特征范围。
    private string ChamferFamily(ViewGeometry g,string feature)
    {
        if(feature==null) return null;
        var key=(g.View,feature);
        if(chamferFamilies.TryGetValue(key,out var known)) return known;
        chamferFamilies[key]=feature;
        try
        {
            if(DrawingAnnotationRules.PerimeterText(feature) || DrawingAnnotationRules.PreserveChainControl(feature) ||
                !ReadChamferFeature(g.View,feature,out var height,out var angle) ||
                !Is45Degrees(angle)) return feature;
            foreach(var d in g.OriginalDimensions)
            {
                var name=audit?.SelectionName(d)??d.GetNameForSelection();
                if(name==null || name.IndexOf("@"+feature+"@",StringComparison.OrdinalIgnoreCase)<0) continue;
                if(d.ShowParenthesis || d.IsLinked || (audit?.Overridden(d)??d.GetOverride()) ||
                    DrawingAnnotationRules.PreserveChainControl(name) || !d.ShowDimensionValue ||
                    !string.IsNullOrEmpty(audit?.Suffix(d)??d.GetText(TextSuffix)) ||
                    !string.IsNullOrEmpty(d.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutAbove)) ||
                    !string.IsNullOrEmpty(d.GetText((int)swDimensionTextParts_e.swDimensionTextCalloutBelow))) return feature;
                var prefix=audit?.Prefix(d)??d.GetText(TextPrefix);
                if(!string.IsNullOrWhiteSpace(prefix) && !DrawingAnnotationRules.HasCornerCount(prefix)) return feature;
            }
            return chamferFamilies[key]="@45/"+height.ToString("R",System.Globalization.CultureInfo.InvariantCulture);
        }
        catch(COMException e) when(!DrawingAnnotationRules.IsDraftDisconnect(e.ErrorCode))
        { RecordNativeAnnotation("倒角加工范围",g.View,e); return feature; }
    }

    private bool SameChamferFamily(ViewGeometry g,(IFace2 Plane,string Feature) scope,object entity)
    {
        var other=ChamferScope(entity);
        return scope.Plane!=null && ReferenceEquals(scope.Plane,other.Plane) &&
            ChamferFamily(g,scope.Feature)==ChamferFamily(g,other.Feature);
    }

    private int ChamferPositions(ViewGeometry g,IEnumerable<ProjectedEdge> lines,double scale,double size,
        (IFace2 Plane,string Feature) scope)
    {
        var positions = new HashSet<(double X,double Y)>();
        var unit = DrawingAnnotationRules.StationTolerance*scale;
        foreach (var line in lines)
        {
            if (!DrawingAnnotationRules.SameChamfer(line.Dx/scale,line.Dy/scale,(line.Start[2]-line.End[2])/scale,size)) continue;
            if(!SameChamferFamily(g,scope,line.Entity)) continue;
            positions.Add((Math.Round((line.Start[0]+line.End[0])/(2*unit)),Math.Round((line.Start[1]+line.End[1])/(2*unit))));
        }
        return positions.Count;
    }

    // 只读打开时可见边集可能为空，从原生倒角附着的实际加工平面反查同一特征。
    private void CheckChamferGroups(ViewGeometry geometry,string label,List<string> findings)
    {
        var seen = new HashSet<(IFace2,string,string)>();
        foreach (var dim in geometry.OriginalDimensions)
        {
            if (audit.Kind(dim) != swDimensionType_e.swChamferDimension || !ReadChamfer(dim,out var a,out var b,audit) ||
                audit.Annotation(dim) is not IAnnotation an || audit.Dangling(an) || audit.Overridden(dim) ||
                !dim.ShowDimensionValue || an.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
                audit.Attached(an) is not object[] attached) continue;
            var scale = geometry.Scale;
            if (!(scale>0) || geometry.View.ModelToViewTransform is not MathTransform transform) continue;
            foreach (var edge in attached.OfType<IEdge>())
            {
                var scope = ChamferScope(edge);
                if (DrawingAnnotationRules.PerimeterText(CheckedText(dim)) ||
                    DrawingAnnotationRules.PerimeterText(scope.Feature))
                {
                    if (!AdjacentFaces(edge).Any(face=>face.GetFeature() is IFeature f && f.GetTypeName2()=="Chamfer")) continue;
                    PerimeterInstruction(edge,dim,CheckedText(dim),label,findings,false);
                    break;
                }
                if (scope.Plane == null || scope.Feature == null) continue;
                var edges = scope.Plane.GetEdges() as object[] ?? Array.Empty<object>();
                if (edges.Length > EntityLimit) continue;
                var measured = new ViewGeometry(geometry.View,viewBorder,Array.Empty<IDisplayDimension>());
                foreach (var other in edges.OfType<IEdge>())
                    if (other.GetCurve() is ICurve curve && curve.IsLine())
                        AddProjectedEdge(measured,other,null,transform);
                var source = measured.Lines.FirstOrDefault(line=>ReferenceEquals(line.Entity,edge));
                if (source.Entity == null) continue;
                var size = source.Dx/scale;
                if (!DrawingAnnotationRules.SameChamfer(size,source.Dy/scale,(source.Start[2]-source.End[2])/scale,size) ||
                    !DrawingAnnotationRules.MatchesChamfer(a,b,size)) continue;
                var count = ChamferPositions(geometry,measured.Lines,scale,size,scope);
                if (!seen.Add((scope.Plane,ChamferFamily(geometry,scope.Feature),Millimetres(size))))
                    findings.Add(label+" · C39 同面同加工要求的倒角重复标注，请核对独立公差后合并。");
                if (count>1 && audit.Prefix(dim)!=DrawingAnnotationRules.ChamferPrefix(count))
                    findings.Add(label+" · 同面等边倒角共 "+count+" 处，请核对倒角数量前缀。");
                break;
            }
        }
    }

    private void ApplyChamferQuantity(ViewGeometry geometry,ProjectedEdge source,IDisplayDimension dimension,
        double size,List<string> findings)
    {
        var scale = geometry.Scale;
        var scope = ChamferScope(source.Entity);
        if (scale <= 0 || dimension.GetOverride() ||
            dimension.GetDimension2(0)?.Tolerance?.Type > 0 || dimension.GetAnnotation() is not IAnnotation annotation ||
            annotation.IsDangling() || annotation.GetAttachedEntityCount3() == 0) return;
        var text=(dimension.GetText(TextPrefix)??"")+" "+(dimension.GetText(TextSuffix)??"");
        if (PerimeterInstruction(source.Entity,dimension,text,geometry.View.GetName2(),findings,true)) return;
        if (scope.Plane == null || scope.Feature == null) return;
        var count = ChamferPositions(geometry,geometry.Lines,scale,size,scope);
        if (count < 2) return;
        var name = geometry.View.GetName2();
        var key = (geometry.View,scope.Plane,ChamferFamily(geometry,scope.Feature),Millimetres(size));
        if (retainedChamfers.Contains(key))
        {
            if (CanReplacePlainDimension(dimension)) HideDimension(dimension);
            return;
        }
        var prefix = DrawingAnnotationRules.ChamferPrefix(count);
        var previous = dimension.GetText(TextPrefix) ?? "";
        if (previous.Length != 0 && previous != prefix) return;
        if (previous != prefix) dimension.SetText(TextPrefix,prefix);
        if (dimension.GetText(TextPrefix) != prefix)
        {
            findings.Add(name+" · 未能写入倒角数量，请核对同面倒角。");
            return;
        }
        retainedChamfers.Add(key);
        groupedChamfers.Add((name,annotation.GetName(),count,size));
        PluginDiagnosticLog.Record("工程图同面倒角",name+" · "+scope.Feature+" · "+prefix+"C"+Millimetres(size));
    }

    private readonly HashSet<(IView,IFace2,string,string)> retainedChamfers = new();

    private static Anchor ChamferAnchor(ProjectedEdge edge) =>
        new Anchor(edge.Entity,(edge.Start[0]+edge.End[0])/2,(edge.Start[1]+edge.End[1])/2);

    private static DrawingDimensionLabel ReadChamferObstacle(ViewGeometry geometry,IDisplayDimension dimension,
        IAnnotation annotation = null)
    {
        try { return DrawingDimensionLabel.Read(geometry.View,dimension,annotation ?? (dimension.GetAnnotation() as IAnnotation)); }
        catch (COMException error) { RecordNativeAnnotation("倒角引线避让",geometry.View,error); return null; }
    }

    private void RememberChamfer(ViewGeometry geometry, IDisplayDimension dimension, IAnnotation annotation)
    {
        if (!chamferObstacles.TryGetValue(geometry,out var obstacles)) return;
        obstacles.RemoveAll(item => ReferenceEquals(item.Annotation,annotation));
        if (ReadChamferObstacle(geometry,dimension,annotation) is DrawingDimensionLabel label)
            obstacles.Add(label);
    }

    // 只在首次遇到倒角时读取本视图的尺寸线和文字。候选斜边和延长距离的比较不再访问 COM。
    private (bool Valid,double X,double Y,double Score) ChamferLeader(ViewGeometry geometry,ProjectedEdge edge,
        IAnnotation moving = null)
    {
        var start = ChamferAnchor(edge);
        var bounds = geometry.Bounds;
        var normal = DrawingAnnotationRules.ChamferNormal(edge.End[0]-edge.Start[0],edge.End[1]-edge.Start[1],
            start.X-bounds.X,start.Y-bounds.Y);
        if (normal.X == 0 && normal.Y == 0) return default;
        if (!chamferObstacles.TryGetValue(geometry,out var obstacles))
        {
            obstacles = geometry.OriginalDimensions.Select(d => ReadChamferObstacle(geometry,d))
                .Where(label => label != null).ToList();
            chamferObstacles.Add(geometry,obstacles);
        }

        static double Exit(double origin,double direction,double low,double high) => direction == 0
            ? double.PositiveInfinity : ((direction > 0 ? high + Offset : low - Offset) - origin)/direction;
        (bool Valid,double X,double Y,double Score) best = default;
        void Consider(double dx,double dy,double penalty)
        {
            var distance = Math.Max(Offset,Math.Min(Exit(start.X,dx,bounds.Left,bounds.Right),
                Exit(start.Y,dy,bounds.Bottom,bounds.Top)));
            for (var step = 0; step < 4; step++)
            {
                var length = distance + step*Offset;
                var x = start.X + length*dx;
                var y = start.Y + length*dy;
                var text = new DrawingBounds(x-Offset,y-Offset/2,x+Offset,y+Offset/2);
                if (!CanPlace(x,y) || !page.Contains(text,0) || title.Intersects(text,0) ||
                    chamferViews.Any(other => other != geometry && other.Bounds.Intersects(text,0))) continue;
                var score = obstacles.Where(item => !ReferenceEquals(item.Annotation,moving))
                    .Sum(item => item.RouteInterference(start.X,start.Y,x,y,text));
                var near=DrawingDimensionLabel.ChamferNeighbours(obstacles,moving,text,pitch.Step);
                var cost=DrawingAnnotationRules.ChamferSiteCost(score,near,length,pitch.Step)+penalty+
                    (DrawingAnnotationRules.SlopedLeader(dx,dy)?0:4);
                if(!best.Valid || cost<best.Score) best=(true,x,y,cost);
                if(score==0 && near==0) break;
            }
        }
        Consider(normal.X,normal.Y,0);
        // 法向出框或压字才试同侧的偏转方向，锚点仍在原斜边。
        if (!best.Valid || best.Score >= 4)
        {
            Consider(normal.X*0.8-normal.Y*0.6,normal.Y*0.8+normal.X*0.6,2);
            Consider(normal.X*0.8+normal.Y*0.6,normal.Y*0.8-normal.X*0.6,2);
        }
        return best;
    }

    private bool MakeChamfer(ViewGeometry geometry, ProjectedEdge edge, ProjectedEdge reference, double expected,
        List<string> findings = null, (bool Valid,double X,double Y,double Score) leader = default,bool selected=false,double expectedAngle=Math.PI/4)
    {
        var view = geometry.View;
        if (!leader.Valid) leader = ChamferLeader(geometry,edge);
        if (!leader.Valid) return false;
        var x = leader.X;
        var y = leader.Y;
        if(!selected) document.ClearSelection2(true);
        try
        {
            var dimension=selected || !Is45Degrees(expectedAngle) ? null : CommandChamfer(geometry,edge,reference);
            if(dimension==null)
            {
                if((!selected && !SelectChamferMidpoint(geometry,edge)) || !view.SelectEntity(reference.Entity,true) ||
                    document.SelectionManager is not ISelectionMgr mgr || mgr.GetSelectedObjectCount2(-1)!=2 ||
                    !ReferenceEquals(mgr.GetSelectedObject6(2,-1),reference.Entity) ||
                    !ReferenceEquals(mgr.GetSelectedObjectsDrawingView2(2,-1),view)) return false;
                // 第二个实体被选中时 SW 可能重置前一个选点。两项都在选择集中后再次指定中点。
                if(!selected && edge.Entity is IEdge && ReferenceEquals(mgr.GetSelectedObject6(1,-1),edge.Entity))
                {
                    var point=ChamferAnchor(edge);
                    mgr.SetSelectionPoint2(1,-1,point.X,point.Y,0);
                }
                dimension=((IDrawingDoc)document).AddChamferDim(x,y,0) as IDisplayDimension;
            }
            if (dimension == null) return false;
            var annotation = dimension.GetAnnotation() as IAnnotation;
            if (annotation != null && !annotation.IsDangling() && ReadChamfer(dimension, out var value, out var angle) &&
                dimension.ShowDimensionValue && !dimension.GetOverride() &&
                annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                annotation.GetAttachedEntityCount3()>0 && EquivalentValue(value,expected) && Math.Abs(angle-expectedAngle)<1e-5 &&
                (selected || edge.Entity is not IEdge || annotation.GetAttachedEntities3() is object[] actual &&
                    actual.Contains(edge.Entity) && (actual.Length==1 || actual.Contains(reference.Entity))))
            {
                if (Is45Degrees(angle) && ReadChamferStyle()>=0 && dimension.ChamferTextStyle!=ReadChamferStyle())
                    dimension.ChamferTextStyle=ReadChamferStyle();
                if (findings != null && Is45Degrees(angle)) ApplyChamferQuantity(geometry,edge,dimension,value,findings);
                if(!selected) CenterChamferAttachment(geometry,edge,dimension,annotation);
                RememberChamfer(geometry,dimension,annotation);
                return true;
            }
            document.ClearSelection2(true);
            if (annotation == null || !annotation.Select3(false, null) || !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("未能安全撤除未通过核对的倒角标注，草稿未保存。");
            return false;
        }
        catch (COMException error) { RecordNativeAnnotation("倒角", view, error); return false; }
        finally { document.ClearSelection2(true); }
    }
}
