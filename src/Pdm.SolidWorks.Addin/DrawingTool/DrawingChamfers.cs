using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using Rules = Upton.Pdm.SolidWorks.Drawing.DrawingAnnotationRules;

namespace Upton.Pdm.SolidWorks.Drawing;

internal sealed partial class DrawingDimensioner
{
    private const int EqualChamferStyle=(int)swDetailingChamferDimLeaderTextStyle_e.swDetailChamferDimCDist;
    private const int ChamferStylePreference=(int)swUserPreferenceIntegerValue_e.swDetailingChamferDimTextStyle;
    private const int ChamferStyleOption=(int)swUserPreferenceOption_e.swDetailingNoOptionSpecified;

    internal static bool ApplyChamferDocumentConvention(IModelDoc2 drawing)
    {
        var ext=drawing.Extension;
        return ext.GetUserPreferenceInteger(ChamferStylePreference,ChamferStyleOption)==EqualChamferStyle ||
            ext.SetUserPreferenceInteger(ChamferStylePreference,ChamferStyleOption,EqualChamferStyle) &&
            ext.GetUserPreferenceInteger(ChamferStylePreference,ChamferStyleOption)==EqualChamferStyle;
    }

    private int? documentChamferStyle;
    private int ReadChamferStyle()
    {
        if(documentChamferStyle.HasValue) return documentChamferStyle.Value;
        try
        {
            var style=document.Extension.GetUserPreferenceInteger(ChamferStylePreference,ChamferStyleOption);
            if(Enum.IsDefined(typeof(swDetailingChamferDimLeaderTextStyle_e),style))
                return (documentChamferStyle=style).Value;
        }
        catch(COMException ex) { PluginDiagnosticLog.Record("模板倒角样式",ex.ToString()); }
        return (documentChamferStyle=-1).Value;
    }
    private readonly Dictionary<ViewGeometry,List<DrawingDimensionLabel>> chamferObstacles = new();
    private ViewGeometry[] chamferViews = Array.Empty<ViewGeometry>();
    private readonly List<(string View,string Annotation,int Count,double Size)> groupedChamfers = new();
    private readonly Dictionary<IAnnotation,(string View,string Parameter,string Feature)> replaceableChamferParameters=new();
    private (string View,string Parameter,string Feature)[] savedChamferSources;

    internal static bool ReadChamfer(IDisplayDimension displayed, out double length, out double angle, DrawingReadback saved=null)
    {
        length = angle = 0;
        if((saved?.Kind(displayed)??(swDimensionType_e)displayed.Type2)!=swDimensionType_e.swChamferDimension) return false;
        if(saved!=null) return saved.TryChamferValues(displayed,out length,out angle);
        return DimensionParameter(displayed)?.GetSystemChamferValues(ref length, ref angle)==true && length>0;
    }

    internal static bool Is45Degrees(double angle) => DrawingAnnotationRules.IsFortyFiveDegreeChamfer(angle);

    private bool NeedsChamferStyle(IDisplayDimension d)
    {
        if((audit?.Kind(d)??(swDimensionType_e)d.Type2)!=swDimensionType_e.swChamferDimension) return false;
        return ReadChamfer(d,out _,out var angle,audit) && Is45Degrees(angle) && d.ChamferTextStyle!=EqualChamferStyle ||
            (audit?.Annotation(d)??d.GetAnnotation() as IAnnotation) is IAnnotation a && !a.GetUseDocTextFormat(0);
    }

    private static bool FormatChamfer(IDisplayDimension dimension,double angle)
    {
        try
        {
            var style=dimension.ChamferTextStyle;
            var equal=Is45Degrees(angle);
            var expected=equal?EqualChamferStyle:style==EqualChamferStyle
                ? (int)swDetailingChamferDimLeaderTextStyle_e.swDetailChamferDimDistAng:style;
            if(style==expected) return true;
            dimension.ChamferTextStyle=expected;
            return dimension.ChamferTextStyle==expected;
        }
        catch(COMException ex) when(!DrawingAnnotationRules.IsDraftDisconnect(ex.ErrorCode))
        {
            PluginDiagnosticLog.Record("原生倒角格式",ex.ToString());
            return false;
        }
    }

    private void CheckChamferTip(ViewGeometry g,IDisplayDimension d,IAnnotation a,double size,double angle,
        (IView View,DrawingBounds Body)[] outlines,string sheet,List<string> findings)
    {
        var refs=audit.Attached(a);
        if(refs==null) return;
        var path=NativeChamferRoute(d,a);
        var line=g.Lines.FirstOrDefault(edge=>refs.Contains(edge.Entity) &&
            DrawingAnnotationRules.ChamferProjection(edge.Dx/g.Scale,edge.Dy/g.Scale,(edge.Start[2]-edge.End[2])/g.Scale,size,angle));
        (double X,double Y) normal;
        if(line.Entity!=null) normal=BevelNormal(g.View,line.Entity,line.Start,line.End,g.Bounds);
        else
        {
            var cones=ConicalChamferProof(g.View,d,refs,path,size,angle).Where(p=>p.Start!=null).Take(2).ToArray();
            if(cones.Length!=1)
            {
                findings.Add(sheet+" · "+g.View.GetName2()+" · C06 未核实倒角箭头所指的可见实线斜边。");
                return;
            }
            var cone=cones[0];
            line=new ProjectedEdge(cone.Face,cone.Start,cone.End);
            normal=cone.Normal;
        }
        var body=g.Bounds.Inset(g.Border);
        var others=outlines.Where(o=>!Equals(o.View,g.View)).Select(o=>o.Body).Concat(TableClearance).ToArray();
        var failure=ChamferClearanceFailure(path,line,normal,body,others,
            DrawingDimensionLabel.Read(g.View,d,a));
        if(failure!=null) findings.Add(sheet+" · "+g.View.GetName2()+" · C08/C09 "+failure);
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
        var configuration = views[0].View.ReferencedConfiguration;
        var imported = views.SelectMany(view => view.OriginalDimensions.Select(item => (View: view, Dimension: item,
            Owner: DimensionParameter(item)?.GetFeatureOwner() as IFeature)))
            .Where(item => item.Owner != null && featureNames.Contains(item.Owner.Name) && !item.Dimension.GetOverride()).ToArray();
        var spec=new Dictionary<string,(double Leg,double Angle)>(StringComparer.OrdinalIgnoreCase);
        (double Leg,double Angle) Specification(string name)
        {
            if(!spec.TryGetValue(name,out var current))
                spec[name]=current=ReadChamferSpecification(model,features[name],configuration);
            return current;
        }
        foreach(var group in imported.GroupBy(item=>item.Owner.Name,StringComparer.OrdinalIgnoreCase))
        {
            var (leg,angle)=Specification(group.Key);
            if(!Is45Degrees(angle)) continue;
            foreach(var item in group)
            {
                var d=item.Dimension;
                var kind=item.View.SheetKind(d);
                if(d.GetAnnotation() is not IAnnotation note || note.IsDangling() || !CanReplacePlainDimension(d)) continue;
                if(kind==swDimensionType_e.swAngularDimension?Is45Degrees(ReadValue(d)):
                    leg>0 && LinearChamferType(kind) && EquivalentValue(ReadValue(d),leg))
                    replaceableChamferParameters[note]=(item.View.View.GetName2(),d.GetNameForSelection(),group.Key);
            }
        }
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
                var owner = DimensionParameter(dimension)?.GetFeatureOwner() as IFeature;
                if (owner == null || !visibleInView[geometry].Contains(owner.Name) || !IsVisibleChamferAttachment(geometry, dimension, owner.Name)) continue;
                if(!FormatChamfer(dimension,angle)) continue;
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
                        if(retainedChamfers.Contains((geometry.View,GroupPlane(geometry,scope),ChamferGroup(geometry,scope),Millimetres(size))))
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
                       let references=ChamferReferences(g.Lines,edge,g.Scale,g.Bounds.Inset(g.Border))
                       where references.Length!=0
                       select (G:g,Edge:edge,References:references,Scope:scope,Wall:wall,Size:edge.Dx/g.Scale);
        var planar=candidates.GroupBy(c=>(c.G,c.Edge.Entity)).Select(c=>c.First()).ToArray();
        foreach(var group in planar.GroupBy(c=>(Plane:GroupPlane(c.G,c.Scope),Family:ChamferGroup(c.G,c.Scope),Size:Millimetres(c.Size))))
        {
            stop.ThrowIfCancellationRequested();
            var available=group.Where(c=>!finishedWalls.Contains(c.Wall)).ToArray();
            if(available.Length==0) continue;
            var counts=available.GroupBy(c=>c.G).ToDictionary(view=>view.Key,view=>
            {
                var c=view.First();
                return ChamferPositions(c.G,c.G.Scale,c.Size,c.Scope);
            });
            var ranked=available.Select(c=>(Item:c,Leader:ChamferLeader(c.G,c.Edge,strict:true,allowLayoutRepair:true),
                    Count:counts[c.G]))
                .Where(c=>c.Leader.Valid)
                .OrderBy(c=>c.Leader.Score>=PendingChamferLayout)
                .ThenByDescending(c=>c.Count).ThenBy(c=>c.Leader.Score)
                .ThenByDescending(c=>c.Item.G==views[0]).ToArray();
            // 原生引线可能与预排不同。先在同组的不同可见斜边和视图尝试，再换备用参照边。
            foreach(var attempt in ranked.SelectMany(trial=>trial.Item.References.Select((edge,index)=>(trial,edge,index)))
                .OrderBy(next=>next.trial.Leader.Score>=PendingChamferLayout).ThenBy(next=>next.index))
            {
                stop.ThrowIfCancellationRequested();
                var trial=attempt.trial;
                var c=trial.Item;
                if(finishedWalls.Contains(c.Wall)) continue;
                if(!MakeChamfer(c.G,c.Edge,attempt.edge,c.Size,findings,trial.Leader,externalGroup:true)) continue;
                if(trial.Leader.Score>=PendingChamferLayout)
                    PluginDiagnosticLog.Record("C39 倒角待排",c.G.View.GetName2()+" · "+c.Scope.Feature+" · 实边与读数已核实，交由排版避让邻近标注。");
                completed[c.Scope.Feature]=c.Size;
                finishedWalls.Add(c.Wall);
                if(retainedChamfers.Contains((c.G.View,group.Key.Plane,group.Key.Family,group.Key.Size)))
                    foreach(var member in available.Where(m=>m.G==c.G))
                    {
                        finishedWalls.Add(member.Wall);
                        completed[member.Scope.Feature]=member.Size;
                    }
            }
            // 原生候选用尽后只为完整且尚未表达的等边加工组补一条实边引线。
            foreach(var trial in ranked)
            {
                var c=trial.Item;
                if(finishedWalls.Contains(c.Wall) || c.Edge.Entity is not IEdge edge) continue;
                stop.ThrowIfCancellationRequested();
                try
                {
                    var fallback=PlanarLeaderGroup(c.G,edge);
                    if(fallback==null || !EquivalentValue(fallback.Leg,c.Size) || fallback.Faces.Any(finishedWalls.Contains) ||
                        !fallback.Faces.All(f=>available.Any(m=>Equals(m.Wall,f) &&
                            features.ContainsKey(m.Scope.Feature) && Is45Degrees(Specification(m.Scope.Feature).Angle) &&
                            EquivalentValue(Specification(m.Scope.Feature).Leg,c.Size) &&
                            !imported.Any(i=>i.Owner.Name==m.Scope.Feature && !CanReplacePlainDimension(i.Dimension))))) continue;
                    var plan=ChamferLeader(c.G,c.Edge,strict:true);
                    var at=ChamferAnchor(c.Edge);
                    if(!plan.Valid || !InsertVerifiedHoleNote(c.G,new Anchor(edge,at.X,at.Y),fallback.Text,
                        plan.X,plan.Y,exactAttachment:true,chamfer:true)) continue;
                    expectedChamferLeaders[(c.G.View.GetName2(),c.G.View.ReferencedConfiguration,c.Scope.Feature,fallback.Text)]=
                        (c.G.View.GetReferencedModelName(),null,fallback.LineId);
                    finishedWalls.UnionWith(fallback.Faces);
                    PluginDiagnosticLog.Record("C39 斜边关联补标",c.G.View.GetName2()+" · "+c.Scope.Feature+" · "+fallback.Text);
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
                { RecordNativeAnnotation("倒角实边补标",c.G.View,error); }
            }
            if(available.Any(c=>!finishedWalls.Contains(c.Wall)))
                findings.Add(available[0].G.View.GetName2()+" · C39 倒角「"+available[0].Scope.Feature+
                    "」"+(ranked.Length==0?"同组可见斜边均无可核实的向外排版位置":"候选斜边重试后，部分角点或同面数量仍未核实")+
                    "，保留原有加工要求。");
        }

        foreach(var c in planar.Where(c=>finishedWalls.Contains(c.Wall))) completed[c.Scope.Feature]=c.Size;
        // 先读取当前导入角度，避免原生试建改变选择状态后再解析下一组角度。
        var pending=featureNames.Except(completed.Keys,StringComparer.OrdinalIgnoreCase).Select(featureName=>
        {
            stop.ThrowIfCancellationRequested();
            var items = imported.Where(item => string.Equals(item.Owner.Name, featureName, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Dimension).ToArray();
            var angleDimension = items.FirstOrDefault(item => item.Type2 == (int)swDimensionType_e.swAngularDimension);
            var angle = spec.TryGetValue(featureName,out var known) && Is45Degrees(known.Angle)?known.Angle:
                angleDimension != null ? ReadValue(angleDimension) : Specification(featureName).Angle;
            return (featureName,items,angleDimension,angle,late:DrawingAnnotationRules.DeferChamferPick(angle));
        }).OrderBy(item=>item.late);
        foreach(var (featureName,items,angleDimension,angle,late) in pending)
        {
            stop.ThrowIfCancellationRequested();
            if (late)
            {
                if(!CreateInclinedChamfer(allowedViews,model,features[featureName],configuration,items,angle,findings))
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
                candidateSize=Specification(featureName).Leg;
            if(candidateSize>0 && Is45Degrees(angle))
            {
                var planarLeader=TrimmedPlanarLeader(eligible,featureName,candidateSize,findings);
                if(planarLeader || ConeLeader(allowedViews,featureName,candidateSize,angle))
                {
                    if(!planarLeader)
                    {
                        var proof=generatedConeChamfers.FirstOrDefault(p=>p.Value.Feature==featureName && p.Value.WholeFeature);
                        if(proof.Value!=null)
                        {
                            HideCoveredConeParameters(items,candidateSize);
                            requiredConeChamfers[proof.Key]=candidateSize;
                        }
                    }
                    completed[featureName]=candidateSize;
                    continue;
                }
            }
            var size=CreateCoaxialChamfer(allowedViews,featureName,candidateSize,findings);
            if(size>0) { completed[featureName]=size; continue; }
            if(Is45Degrees(angle) && candidateSize>0 &&
                ReuseSectionForExternalChamfer(views,features[featureName],candidateSize))
            {
                HideCoveredConeParameters(items,candidateSize);
                completed[featureName]=candidateSize;
                continue;
            }
            // 可见端圆不意味着可见斜边。仅在完整同轴锥面与内孔壁同时核实后才尝试剖面。
            var sectionSize = TrySectionInternalChamfer(views, featureName, candidateSize);
            if(sectionSize>0) { completed[featureName]=sectionSize; continue; }
            var rimLeg=Specification(featureName).Leg;
            if(Is45Degrees(angle) && rimLeg>0 &&
                TryRimChamfer(allowedViews,features[featureName],rimLeg,findings))
            {
                HideCoveredConeParameters(items,rimLeg);
                completed[featureName]=rimLeg;
                continue;
            }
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

    private bool ReuseSectionForExternalChamfer(ViewGeometry[] views,IFeature feature,double leg)
    {
        if(document is not IDrawingDoc draft) return false;
        // 出图视图由零件结构决定。外倒角只可复用已为其他加工要求建立的过轴剖视。
        var active=SheetModelViews(draft)
            .Select(v=>(View:v,Section:v.GetSection() as IDrSection)).Where(v=>v.Section!=null).ToArray();
        if(active.Length==0) return false;
        if(feature.GetFaces() is not object[] {Length:1} faces || faces[0] is not IFace2 bevel ||
            !ConeFeature(bevel) || bevel.FaceInSurfaceSense()) return false;
        var profile=ConeFaceRims(bevel);
        if(profile.Small==null ||
            !Rules.ConeLegMatches(profile.Large[6]-profile.Small[6],AxisDistance(profile.Small,profile.Large),Math.PI/4,leg))
            return false;
        if(!profile.Whole) return false;
        foreach(var parent in views.Where(g=>g.View.GetSection()==null && g.View.GetDetail()==null))
        {
            stop.ThrowIfCancellationRequested();
            if(parent.View.ModelToViewTransform?.ArrayData is not double[] m ||
                !Rules.TrueShape(profile.Small[3]*m[2]+profile.Small[4]*m[5]+profile.Small[5]*m[8])) continue;
            var name=feature.Name;
            bool Measure(ViewGeometry cut)
            {
                if(!DrawingDerivedViews.SameSource(cut.View,parent.View) ||
                    !AxialProjection(cut.View,profile.Small,out var along,out _) ||
                    cut.View.ModelToViewTransform?.ArrayData is not double[] frame ||
                    Rules.ProjectPoint(profile.Small,frame) is not double[] p ||
                    Rules.ProjectPoint(profile.Large,frame) is not double[] q) return false;
                foreach(var side in new[]{-1,1})
                {
                    if(!Rules.ConeSideProjection(p,q,profile.Small[6],profile.Large[6],cut.Scale,side,EntityTolerance,
                        out var start,out var end)) continue;
                    foreach(var edge in cut.Lines.Where(e=>e.Entity is IEdge &&
                        Rules.SameSegment(start,end,e.Start,e.End,Rules.StationTolerance*cut.Scale)))
                    foreach(var reference in cut.Lines.Where(e=>e.Entity is IEdge && e.Aligned(along) &&
                        SharedChamferEnd(edge,e,cut.Scale)).OrderByDescending(e=>e.Length).Take(2))
                    {
                        var leader=ChamferLeader(cut,edge);
                        if(!leader.Valid) continue;
                        if(MakeChamfer(cut,edge,reference,leg,leader:leader,accepted:d=>
                        {
                            var id=(cut.View.GetName2(),d.GetNameForSelection());
                            generatedConeChamfers[id]=new ConeSelection(name,profile.Small,profile.Large,side,false,true);
                            requiredConeChamfers[id]=leg;
                        })) return true;
                    }
                }
                return false;
            }
            foreach(var cut in active.Where(v=>DrawingDerivedViews.SameSource(v.View,parent.View) &&
                CutPasses(parent.View,v.Section,profile.Small)))
                if(Measure(ReadGeometry(cut.View,true,partCoordinates:true))) return true;
        }
        return false;
    }

    private static IFace2 ChamferWall(object edge,string feature) =>
        AdjacentFaces(edge).FirstOrDefault(f=>f.GetFeature() is IFeature owner && owner.Name==feature &&
            owner.GetTypeName2()=="Chamfer" && f.GetSurface() is ISurface s && s.IsPlane());

    private static ProjectedEdge[] ChamferReferences(IEnumerable<ProjectedEdge> profile,ProjectedEdge edge,double scale,DrawingBounds body)
    {
        return profile.Where(p=>p.Entity is IEdge && p.Length>EntityTolerance &&
                (p.Aligned(true) || p.Aligned(false)) && SharedChamferEnd(edge,p,scale))
            .OrderByDescending(p=>DrawingAnnotationRules.ExposedStepChamfer(
                edge.Start,edge.End,p.Start,p.End,body.Left,body.Bottom,body.Right,body.Top,scale))
            .ThenByDescending(p=>p.Length).GroupBy(p=>p.Entity).Select(p=>p.First()).Take(2).ToArray();
    }

    private double TrySectionInternalChamfer(ViewGeometry[] views, string feature, double knownSize)
    {
        foreach (var parent in views)
        {
            foreach (var opening in parent.Circles)
            {
                var faces = AdjacentFaces(opening.Entity).Where(face => face.GetSurface() is ISurface surface && surface.IsCone() &&
                    face.FaceInSurfaceSense() &&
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
        IModelDoc2 model)
    {
        height=angle=0;
        if(string.IsNullOrWhiteSpace(config)) return false;
        for(var d=owner.GetFirstDisplayDimension() as IDisplayDimension;d!=null;
            d=owner.GetNextDisplayDimension(d) as IDisplayDimension)
        {
            var parameter=DrawingFeatureEvidence.Parameter(model,owner,d);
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
    private bool CreateInclinedChamfer(ViewGeometry[] views,IModelDoc2 model,IFeature owner,string config,
        IDisplayDimension[] originals,double angle,List<string> findings)
    {
        if(string.IsNullOrWhiteSpace(config) || !(angle>0 && angle<Math.PI/2) ||
            originals.Any(d=>!CanReplacePlainDimension(d))) return false;
        if(!ChamferParameters(owner,config,out var height,out var actual,model) || Math.Abs(actual-angle)>1e-5) return false;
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
            if((!TipOnBevel(d,null,edge,g.Scale) || !DrawingAnnotationRules.CenteredChamferTip(DrawingAnnotationRules.TipFraction(p[0],p[1],edge.Start,edge.End))) &&
                a.SetLeaderAttachmentPointAtIndex(0,tip.X,tip.Y,0) &&
                (a.IsDangling() || a.GetAttachedEntities3() is not object[] refs || !refs.Contains(edge.Entity)))
            {
                a.SetLeaderAttachmentPointAtIndex(0,p[0],p[1],0);
                return;
            }
            var normal=BevelNormal(g.View,edge.Entity,edge.Start,edge.End,g.Bounds);
            if(NativeChamferRoute(d,a) is not double[] path ||
                !DrawingAnnotationRules.CenteredChamferRoute(path,edge.Start,edge.End,g.Scale) ||
                a.GetPosition() is not double[] old || old.Length<3 ||
                a.GetAttachedEntities3() is not object[] saved || !saved.Contains(edge.Entity) ||
                DrawingDimensionLabel.Read(g.View,d,a) is not DrawingDimensionLabel label ||
                !chamferObstacles.TryGetValue(g,out var obstacles)) return;
            var body=g.Bounds.Inset(g.Border);
            if(DrawingAnnotationRules.NormalChamferPath(normal.X,normal.Y,path) &&
                ChamferRouteClear(path,body,edge.Start,edge.End) && !body.Intersects(label.Bounds,0) &&
                !obstacles.Any(peer=>peer.Annotation!=a && label.ChamferContact(peer,body))) return;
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
                        !ChamferRouteClear(moved,g.Bounds.Inset(g.Border),edge.Start,edge.End) ||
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

    private bool SelectChamferMidpoint(ViewGeometry g,ProjectedEdge line)
    {
        if(line.Entity is IEntity entity)
        {
            var tip=ChamferAnchor(line);
            var manager=(ISelectionMgr)document.SelectionManager;
            // 用实际图页中点命中斜边，同时回读视图和实体；重影时改用按实体选择。
            if(line.Entity is IEdge && document.Extension.SelectByID2("","EDGE",tip.X,tip.Y,0,false,0,null,0))
            {
                if(Equals(manager.GetSelectedObjectsDrawingView2(1,-1),g.View) &&
                    Equals(manager.GetSelectedObject6(1,-1),line.Entity)) return true;
                document.ClearSelection2(true);
            }
            var select=(SelectData)manager.CreateSelectData();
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
            // 重建、复开时可能返回反序路径或重复的箭尖点。实际箭尖唯一匹配时才定向。
            bool first=Close(path[0],tip[0]) && Close(path[1],tip[1]);
            bool last=Close(path[path.Length-3],tip[0]) && Close(path[path.Length-2],tip[1]);
            if(first!=last)
            {
                if(first) path=Enumerable.Range(0,path.Length/3).Reverse().SelectMany(k=>path.Skip(3*k).Take(3)).ToArray();
                int i=path.Length-3;
                while(i>=3 && Math.Abs(path[i]-path[i-3])<=Rules.StationTolerance &&
                    Math.Abs(path[i+1]-path[i-2])<=Rules.StationTolerance) i-=3;
                if(i>=3) return i==path.Length-3 ? path : path.Take(i).Concat(path.Skip(path.Length-3)).ToArray();
            }
        }
        // 某些原生倒角没有公开点列，沿实际显示线段从箭尖回读折点和文字肩。
        var segments=DisplaySegments(data).Where(l=>l.Length>=6).ToArray();
        foreach(var l in segments)
        {
            int i=l.Length-6;
            var elbow=Close(l[i],tip[0]) && Close(l[i+1],tip[1])?i+3:
                Close(l[i+3],tip[0]) && Close(l[i+4],tip[1])?i:-1;
            if(elbow<0) continue;
            var x=l[elbow];
            var y=l[elbow+1];
            if(Close(x,tip[0]) && Close(y,tip[1])) continue;
            var shoulders=(from line in segments
                           where line!=l && Close(line[1],y) && Close(line[4],y)
                           let other=Close(line[0],x)?line[3]:Close(line[3],x)?line[0]:x
                           where !Close(other,x)
                           select other).Distinct().Take(2).ToArray();
            return shoulders.Length==1?new[]{shoulders[0],y,0d,x,y,0d,tip[0],tip[1],0d}:
                new[]{x,y,0d,tip[0],tip[1],0d};
        }
        return null;
    }

    // C21 重建后复核已关联的原生倒角。模型尺寸也可以只调整引线位置。
    internal void FinishChamferTips(IDrawingDoc drawing,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        var canvas=document.ActiveView as IModelView;
        var refresh=(generatedConeChamfers.Count>0 || labels.Any(l=>l.NativeChamfer!=null)) &&
            canvas!=null && !canvas.EnableGraphicsUpdate;
        try
        {
            // 排版期间停用屏幕更新。剪影的原生折点和箭尖须在最终投影重新绘制后读取。
            if(refresh)
            {
                canvas.EnableGraphicsUpdate=true;
                document.GraphicsRedraw2();
            }
            FinishRebuiltChamfers(drawing,labels,findings);
        }
        finally
        {
            if(refresh) canvas.EnableGraphicsUpdate=false;
        }
    }

    private void FinishRebuiltChamfers(IDrawingDoc drawing,IReadOnlyList<DrawingDimensionLabel> labels,List<string> findings)
    {
        var reviewed=new List<ViewGeometry>();
        var hasChamfers=false;
        foreach(var view in ((object[])drawing.GetViews()).OfType<object[]>().SelectMany(page=>page.OfType<IView>()))
        {
            if(view.ReferencedDocument is not IPartDoc) continue;
            if(layoutGeometry.TryGetValue(view,out var shape) && shape!=null) reviewed.Add(shape);
            foreach(var d in Dimensions(view))
            {
                if(d.Type2!=(int)swDimensionType_e.swChamferDimension || d.GetAnnotation() is not IAnnotation a ||
                    a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
                hasChamfers=true;
                try
                {
                    if(!RebuiltChamferTip(view,d,labels,findings))
                        findings.Add(view.GetName2()+" · C06 未能确认斜边中点，保留原生倒角，请核对。");
                }
                catch(COMException ex)
                {
                    RecordNativeAnnotation("倒角参考点",view,ex);
                    findings.Add(view.GetName2()+" · C06 未能读取倒角参考点，请复核。");
                }
            }
        }
        // 投影避让及强制重建后原缓存坐标已失效，按当前变换重取几何再查重。
        if((hasChamfers || expectedChamferLeaders.Count>0) && reviewed.Count>0)
        {
            try
            {
                // 仅取当前可见边。ReviewChamferLegs 自行枚举标注，不重复导入模型尺寸及全图顶点。
                var current=reviewed.Select(g=>ReadGeometry(g.View,true,tableOnly:true)).ToArray();
                ArrangeChamferLeaders(current,labels,findings);
                ReviewChamferLegs(current,findings);
            }
            catch(COMException error) when(!DrawingAnnotationRules.IsDraftDisconnect(error.ErrorCode))
            {
                PluginDiagnosticLog.Record("倒角重建复查",error.ToString());
                findings.Add("C40 重建后无法核实全部倒角，保留未确认的尺寸。");
            }
        }
    }

    private bool RebuiltChamferTip(IView view,IDisplayDimension d,IReadOnlyList<DrawingDimensionLabel> labels,
        List<string> findings)
    {
        if(d.GetOverride() || !d.ShowDimensionValue || d.GetAnnotation() is not IAnnotation a || a.IsDangling() ||
            a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            a.GetAttachedEntities3() is not object[] refs || refs.Length<1 ||
            view.ModelToViewTransform?.ArrayData is not double[] matrix ||
            !ReadChamfer(d,out var size,out var angle) ||
            NativeChamferRoute(d,a) is not double[] path) return false;
        var scale=view.ScaleDecimal;
        var body=DrawingBounds.Read(view).Inset(viewBorder);
        bool Finish(double[] from,double[] to,(double X,double Y) normal,Func<object[],bool> sameAttachments=null)
        {
            var label=DrawingDimensionLabel.Read(view,d,a);
            var outward=label!=null && !body.Intersects(label.Bounds,0) &&
                DrawingAnnotationRules.BevelTextSide((from[0]+to[0])/2,(from[1]+to[1])/2,
                    normal.X,normal.Y,label.Bounds.X,label.Bounds.Y) &&
                DrawingAnnotationRules.NormalChamferPath(normal.X,normal.Y,path) && ChamferRouteClear(path,body,from,to) &&
                (labels==null || !labels.Any(peer=>peer.Annotation!=a && label.ChamferContact(peer,body)));
            if(Is45Degrees(angle) && !outward && label!=null &&
                CorrectRebuiltChamferRoute(view,d,a,refs,from,to,normal,scale,body,label,labels,path,sameAttachments) is double[] corrected)
            {
                path=corrected;
                outward=true;
            }
            if(!outward)
                findings.Add(view.GetName2()+" · C08 强制重建后倒角引线未沿外法向，请复核。");
            return DrawingAnnotationRules.CenteredChamferRoute(path,from,to,scale);
        }
        foreach(var e in refs.OfType<IEdge>())
        {
            if(e.GetCurve() is not ICurve curve || !curve.IsLine()) continue;
            var range=e.GetCurveParams3();
            if(range?.StartPoint is not double[] p || range.EndPoint is not double[] q ||
                DrawingAnnotationRules.ProjectPoint(p,matrix) is not double[] from ||
                DrawingAnnotationRules.ProjectPoint(q,matrix) is not double[] to ||
                !DrawingAnnotationRules.ChamferProjection(Math.Abs(to[0]-from[0])/scale,Math.Abs(to[1]-from[1])/scale,
                    (to[2]-from[2])/scale,size,angle)) continue;
            if(DrawingAnnotationRules.ReadbackKey(d.GetNameForSelection(),view.GetName2(),out var model)!=null &&
                !model && DimensionParameter(d) is IDimension parameter && parameter.IsReference() &&
                !DrawingAnnotationRules.CenteredChamferRoute(path,from,to,scale) &&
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
            return Finish(from,to,BevelNormal(view,e,from,to,body));
        }
        if(generatedConeChamfers.TryGetValue((view.GetName2(),d.GetNameForSelection()),out var picked) &&
            Rules.ProjectPoint(picked.Small,matrix) is double[] first &&
            Rules.ProjectPoint(picked.Large,matrix) is double[] last &&
            Rules.ConeSideProjection(first,last,picked.Small[6],picked.Large[6],scale,picked.Side,EntityTolerance,
                out var sideStart,out var sideEnd) && Rules.CanMoveChamferText(path,path,sideStart,sideEnd,scale))
        {
            bool SamePickedAttachments(object[] current) => refs.All(reference=>current.Contains(reference) ||
                SameConeFace(ChamferSilhouetteFace(reference),picked) &&
                current.Any(next=>SameConeFace(ChamferSilhouetteFace(next),picked)));
            return Finish(sideStart,sideEnd,ConeNormal(picked.Inner,sideStart,sideEnd,first,last),SamePickedAttachments);
        }
        var cones=ConicalChamferProof(view,d,refs,path,size,angle).Where(p=>p.Start!=null).Take(2).ToArray();
        if(cones.Length!=1) return false;
        var cone=cones[0];
        bool SameCone(IFace2 face)
        {
            if(Equals(face,cone.Face)) return true;
            if(face?.GetFeature() is not IFeature source || cone.Face.GetFeature() is not IFeature owner ||
                source.Name!=owner.Name || source.GetTypeName2()!="Chamfer") return false;
            var ends=MeasuredChamferRims(face);
            return ends.Length>0 && Rules.SameOpening(ends[0].Circle,cone.Rims[0].Circle) &&
                Rules.SameOpening(ends[ends.Length-1].Circle,cone.Rims[cone.Rims.Length-1].Circle);
        }
        bool SameAttachments(object[] current) => refs.All(reference=>current.Contains(reference) ||
            reference is ISilhouetteEdge before && SameCone(before.GetFace() as IFace2) &&
            current.OfType<ISilhouetteEdge>().Any(after=>SameCone(after.GetFace() as IFace2)));
        return Finish(cone.Start,cone.End,cone.Normal,SameAttachments);
    }

    private double[] CorrectRebuiltChamferRoute(IView view,IDisplayDimension d,IAnnotation note,object[] refs,
        double[] from,double[] to,(double X,double Y) normal,double scale,DrawingBounds body,
        DrawingDimensionLabel label,IReadOnlyList<DrawingDimensionLabel> labels,double[] path,
        Func<object[],bool> sameAttachments=null)
    {
        if(note.GetPosition() is not double[] {Length:>=3} original) return null;
        var outlines=layoutGeometry.Keys.Where(peer=>!Equals(peer,view))
            .Select(peer=>DrawingBounds.Read(peer).Inset(viewBorder)).ToArray();
        var midX=(from[0]+to[0])/2;
        var midY=(from[1]+to[1])/2;
        var end=path.Length-3;
        var shoulder=Math.Abs(original[0]-path[end-3]);
        var rise=original[1]-path[end-2];
        var oldLeader=d.GetBrokenLeader2();
        var useDocLeader=d.GetUseDocBrokenLeader();
        const int horizontalLeader=(int)swDisplayDimensionLeaderText_e.swBrokenLeaderHorizontalText;
        var canvas=document.ActiveView as IModelView;
        var enable=canvas!=null && !canvas.EnableGraphicsUpdate;
        var success=false;
        bool Move(double x,double y,out double[] route)
        {
            route=null;
            if(!CanPlace(x,y) || !note.SetPosition2(x,y,original[2])) return false;
            document.GraphicsRedraw2();
            if(note.IsDangling() || note.GetAttachedEntities3() is not object[] current ||
                current.Length!=refs.Length || !(sameAttachments?.Invoke(current)??refs.All(current.Contains)) ||
                NativeChamferRoute(d,note) is not double[] moved ||
                !DrawingAnnotationRules.CanMoveChamferText(path,moved,from,to,scale)) return false;
            route=moved;
            return true;
        }
        bool Accept(double[] route)
        {
            if(!DrawingAnnotationRules.NormalChamferPath(normal.X,normal.Y,route) ||
                !ChamferRouteClear(route,body,from,to) ||
                DrawingDimensionLabel.Read(view,d,note) is not DrawingDimensionLabel moved) return false;
            var ink=moved.Bounds;
            return DrawingAnnotationRules.BevelTextSide(midX,midY,normal.X,normal.Y,ink.X,ink.Y) &&
                page.Contains(ink,0) && !title.Intersects(ink,0) && !body.Intersects(ink,0) &&
                !outlines.Any(b=>b.Intersects(ink,0) || !ChamferRouteClear(route,b)) &&
                (labels==null || !labels.Any(peer=>peer.Annotation!=note && moved.ChamferContact(peer,body)));
        }
        try
        {
            if(enable) canvas.EnableGraphicsUpdate=true;
            foreach(var useHorizontal in new[]{false,true})
            {
                // 先沿用当前引线形式。需要时用带水平文字肩的原生折线重新求末段方向。
                if(useHorizontal)
                {
                    if(!useDocLeader && oldLeader==horizontalLeader) break;
                    d.SetBrokenLeader2(false,horizontalLeader);
                }
                foreach(var reach in new[]{pitch.First,pitch.Step,2*pitch.Step,3*pitch.Step,pitch.Step/2}.Distinct())
                {
                    stop.ThrowIfCancellationRequested();
                    if(!Move(path[end]+normal.X*reach+Math.Sign(normal.X)*shoulder,
                        path[end+1]+normal.Y*reach+rise,out var moved)) continue;
                    if(!Accept(moved))
                    {
                        // 换侧后重新读取折点、文字基点与箭尖，用实际偏移对准外法线。
                        var tip=moved.Length-3;
                        if(note.GetPosition() is not double[] {Length:>=3} at ||
                            !Move(at[0]-moved[tip-3]+moved[tip]+normal.X*reach,
                                at[1]-moved[tip-2]+moved[tip+1]+normal.Y*reach,out moved) || !Accept(moved))
                            continue;
                    }
                    success=true;
                    PluginDiagnosticLog.Record("C08 倒角垂直引出",view.GetName2()+" · "+d.GetNameForSelection());
                    return moved;
                }
            }
            return null;
        }
        finally
        {
            if(!success)
            {
                d.SetBrokenLeader2(useDocLeader,oldLeader);
                note.SetPosition2(original[0],original[1],original[2]);
            }
            if(enable) canvas.EnableGraphicsUpdate=false;
        }
    }

    private static bool ChamferRouteClear(double[] path,DrawingBounds body,double[] from=null,double[] to=null)
    {
        if(path==null || path.Length<6 || path.Length%3!=0) return false;
        if(!body.Valid) return true;
        var last=path.Length-3;
        for(int i=0;i<last;i+=3)
        {
            var x=path[i+3];
            var y=path[i+4];
            if(i+3==last && from!=null && to!=null)
            {
                // Exclude the short attachment area where the true bevel is inside the rectangular view bounds.
                var dx=path[i]-x;
                var dy=path[i+1]-y;
                var length=Math.Sqrt(dx*dx+dy*dy);
                var bx=from[0]-to[0];
                var by=from[1]-to[1];
                var departure=Math.Sqrt(bx*bx+by*by)+DrawingAnnotationRules.ContactTolerance;
                if(length<=departure) continue;
                x+=dx*departure/length;
                y+=dy*departure/length;
            }
            if(new DrawingDimensionLabel.Segment(path[i],path[i+1],x,y).Crosses(body)) return false;
        }
        return true;
    }

    private void ClearNativeChamfers(IReadOnlyDictionary<IView,DrawingBounds> bodies,List<DrawingDimensionLabel> labels,List<string> findings)
    {
        var table=TableClearance;
        var obstacles=bodies.Values.Concat(table).ToArray();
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
                    // 错向时 SW 可能把原箭头吸向顶点。以原生引用的斜边中点规划目标，再从实际箭头复核。
                    tx=(from[0]+to[0])/2;
                    ty=(from[1]+to[1])/2;
                    var n=BevelNormal(label.View,e,from,to,body);
                    // 斜边在左上时文字也应在箭尖左上，不能跨越孔口后折回。
                    bool OnSide(DrawingBounds ink)=>DrawingAnnotationRules.BevelTextSide(tx,ty,n.X,n.Y,ink.X,ink.Y);
                    bool Clear(double[] route)=>ChamferRouteClear(route,body,from,to) &&
                        bodies.All(peer=>peer.Key==label.View || ChamferRouteClear(route,peer.Value)) &&
                        table.All(box=>ChamferRouteClear(route,box));
                    var outside=OnSide(label.Bounds) && !obstacles.Any(box=>box.Intersects(label.Bounds,0)) &&
                        DrawingAnnotationRules.ExternalChamferPath(n.X,n.Y,path) && Clear(path);
                    var normal=outside && DrawingAnnotationRules.NormalChamferPath(n.X,n.Y,path);
                    var safe=normal && !labels.Any(peer=>peer.Annotation!=a && label.ChamferContact(peer,body));
                    if(safe) break;
                    var pos=label.Position;
                    var accepted=false;
                    try
                    {
                        foreach(var site in label.ChamferSites(labels,obstacles,page,title,
                            tx,ty,n.X,n.Y,pitch.Step,path,arrowWidth))
                        {
                            if(!a.SetPosition2(site.X,site.Y,pos[2]) || a.IsDangling() ||
                                a.GetAttachedEntities3() is not object[] now || now.Length!=refs.Length || !refs.All(now.Contains) ||
                                NativeChamferRoute(d,a) is not double[] next || !DrawingAnnotationRules.ExternalChamferPath(n.X,n.Y,next) ||
                                !DrawingAnnotationRules.NormalChamferPath(n.X,n.Y,next) ||
                                !Clear(next) ||
                                !DrawingAnnotationRules.CanMoveChamferText(path,next,from,to,scale) ||
                                DrawingDimensionLabel.Read(label.View,d,a) is not DrawingDimensionLabel moved ||
                                !OnSide(moved.Bounds) || !page.Contains(moved.Bounds,0) || title.Intersects(moved.Bounds,0) ||
                                obstacles.Any(b=>b.Intersects(moved.Bounds,0)) ||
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
        VerifyChamferLeaders(saved,findings);
        var sources=savedChamferSources ?? replaceableChamferParameters.Values.ToArray();
        var split=(from originals in sources.Where(f=>!string.IsNullOrEmpty(f.Parameter)).ToLookup(f=>f.View)
                   from view in saved.Views.Where(v=>saved.ViewName(v)==originals.Key)
                   from d in saved.Dimensions(view)
                   where saved.Annotation(d) is IAnnotation a && a.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden
                   let name=saved.SelectionName(d)
                   from source in originals
                   where source.Parameter==name
                   select source.Feature).Distinct().ToArray();
        if(split.Length>0)
            findings.Add("复开后仍可见等边倒角分项（"+string.Join("、",split)+"），请人工核对并改为原生 C 标注。");
        if(requiredConeChamfers.Count>0)
        {
            var views=saved.Views.ToLookup(v=>v.GetName2(),StringComparer.Ordinal);
            var unresolved=new HashSet<string>(StringComparer.Ordinal);
            foreach(var entry in requiredConeChamfers)
            {
                var (name,selection)=entry.Key;
                var cone=generatedConeChamfers[entry.Key];
                try
                {
                    var matches=(from view in views[name]
                                 from d in saved.Dimensions(view)
                                 where ReopenedConeChamfer(saved,view,d,selection,cone,entry.Value)
                                 select d).Take(2).ToArray();
                    if(matches.Length==1)
                    {
                        saved.SupplyReopenedConeValue(matches[0],entry.Value);
                        PluginDiagnosticLog.Record("C42 回转倒角复开",name+" · "+cone.Feature+" · 原生 C 标注已核实");
                        continue;
                    }
                }
                catch(COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
                {
                    PluginDiagnosticLog.Record("C42 回转倒角复开",name+" · "+cone.Feature+" · "+error);
                }
                unresolved.Add(cone.Feature);
            }
            if(unresolved.Count>0) findings.Add("复开后未核实原生 C 倒角（"+
                string.Join("、",unresolved)+"），请人工核对或补标。");
        }
        foreach (var group in groupedChamfers)
        {
            var prefix = DrawingAnnotationRules.ChamferPrefix(group.Count);
            var count = saved.Views.Where(v => v.GetName2() == group.View).SelectMany(saved.Dimensions)
                .Count(d =>
                {
                    if(string.IsNullOrEmpty(group.Annotation) || saved.Annotation(d) is not IAnnotation a ||
                        a.GetName()!=group.Annotation || a.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) return false;
                    if(saved.Dangling(a)) throw new DrawingAnnotationFallback(group.View+" · 合注倒角已失联。");
                    if(a.GetAttachedEntityCount3()<=0 || !ReadChamfer(d,out var value,out var angle,saved)) return false;
                    var matches=DrawingAnnotationRules.MatchesChamfer(value,angle,group.Size);
                    if(!matches && value>0 && angle>0)
                        throw new DrawingAnnotationFallback(group.View+" · 合注倒角复开后尺寸或角度不符。");
                    return matches && saved.Prefix(d)==prefix;
                });
            if (count != 1) findings.Add(group.View+" · 同面倒角数量或尺寸关联待核对。");
        }
    }

    internal void ReviewSplitEqualChamfers(List<string> findings)
    {
        var incomplete=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in replaceableChamferParameters)
        {
            stop.ThrowIfCancellationRequested();
            if(p.Key.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden) continue;
            incomplete.Add(p.Value.Feature);
            // 已由真实倒角承接的项在 ReviewChamferLegs 处理。未承接时不得仅因样式而撤掉。
        }
        if(incomplete.Count>0)
            findings.Add("等边倒角（"+string.Join("、",incomplete)+"）保留原有分项，请核对原生 C 标注与缺项。");
    }

    private bool ReopenedConeChamfer(DrawingReadback saved,IView view,IDisplayDimension d,string selection,
        ConeSelection cone,double leg)
    {
        if(saved.Kind(d)!=swDimensionType_e.swChamferDimension || saved.Annotation(d) is not IAnnotation note ||
            saved.Dangling(note) || note.Visible==(int)swAnnotationVisibilityState_e.swAnnotationHidden ||
            saved.Overridden(d) || !d.ShowDimensionValue || d.ChamferTextStyle!=EqualChamferStyle ||
            !string.IsNullOrWhiteSpace(saved.Prefix(d))) return false;
        var refs=saved.Attached(note);
        if(refs.Length==0) return false;
        if(saved.SelectionName(d)==selection && ReadChamfer(d,out var value,out var angle,saved) &&
            Rules.MatchesChamfer(value,angle,leg)) return true;

        // 复开时 SW 可能把母线引用重新包装成端圆。按加工面、两端圆及实际引线核对，避免对临时 COM 对象求值。
        var route=NativeChamferRoute(d,note);
        var faces=ConicalChamferProof(view,d,refs,route,leg,Math.PI/4,useCreationEvidence:false)
            .Any(p=>SameConeFace(p.Face,cone));
        if(!faces && !MatchesReopenedChamferSection(view,refs,route,cone)) return false;
        var text=(saved.FullTexts.TryGetValue(d,out var drawn)?drawn:DisplayText(d))?.TrimStart();
        if(string.IsNullOrEmpty(text) || text[0]!='C') return false;
        var reading=Rules.SimpleReading.Match(text.Substring(1));
        var unit=Rules.MetresPerUnit(saved.LengthUnit(d));
        if(!reading.Success || reading.Groups["symbol"].Success || reading.Groups["alt"].Success ||
            !(unit>0) || Rules.PrintedUnit(reading.Groups["unit"].Value,unit)!=unit) return false;
        var token=reading.Groups["main"].Value;
        var printed=Rules.ReadingNumber(token)*unit;
        var truncate=saved.NumberSetting(swUserPreferenceIntegerValue_e.swUnitsDecimalRounding)==
            (int)swUnitsDecimalRounding_e.swUnitsDecimalRounding_Truncate;
        var step=unit*Math.Pow(10,-Rules.FractionDigits(token));
        var error=leg-printed;
        return printed>0 && (truncate?error>=-1e-10 && error<=step+1e-10:Math.Abs(error)<=step*.5+1e-10);
    }

    private bool MatchesReopenedChamferSection(IView view,object[] refs,double[] route,ConeSelection cone)
    {
        if(view.GetSection() is not IDrSection cut || cut.GetView() is not IView parent ||
            !DrawingDerivedViews.SameSource(view,parent) || !CutPasses(parent,cut,cone.Small) ||
            view.ModelToViewTransform?.ArrayData is not double[] frame ||
            Rules.ProjectPoint(cone.Small,frame) is not double[] p || Rules.ProjectPoint(cone.Large,frame) is not double[] q ||
            !Rules.ConeSideProjection(p,q,cone.Small[6],cone.Large[6],view.ScaleDecimal,cone.Side,EntityTolerance,
                out var start,out var end) || !Rules.ChamferTipOnEdge(route,start,end,view.ScaleDecimal)) return false;
        foreach(var edge in refs.OfType<IEdge>())
        {
            if(edge.GetCurve() is not ICurve curve || !curve.IsLine() || edge.GetCurveParams3() is not { } range ||
                range.StartPoint is not double[] a || range.EndPoint is not double[] b ||
                Rules.ProjectPoint(a,frame) is not double[] first || Rules.ProjectPoint(b,frame) is not double[] last) continue;
            if(Rules.SameSegment(start,end,first,last,Rules.StationTolerance*view.ScaleDecimal)) return true;
        }
        return false;
    }

    // 角度可能是唯一导入的尺寸。长度必须属于同一配置下唯一、无独立公差的倒角参数。
    private (double Leg,double Angle) ReadChamferSpecification(IModelDoc2 model,IFeature feature,string config)
    {
        if(string.IsNullOrWhiteSpace(config)) return (0,double.NaN);
        double size=0,angle=double.NaN;
        var unambiguous=true;
        var remaining=EntityLimit;
        for(var d=feature.GetFirstDisplayDimension() as IDisplayDimension; d!=null;
            d=feature.GetNextDisplayDimension(d) as IDisplayDimension)
        {
            stop.ThrowIfCancellationRequested();
            if(--remaining<0) return (0,double.NaN);
            var p=DrawingFeatureEvidence.Parameter(model,feature,d);
            var value=DrawingFeatureEvidence.Value(p,config);
            var kind=(swDimensionType_e)d.Type2;
            if(kind==swDimensionType_e.swAngularDimension && double.IsNaN(angle)) angle=value;
            if(p?.Tolerance?.Type!=0 || double.IsNaN(value)) unambiguous=false;
            if(kind==swDimensionType_e.swAngularDimension && Is45Degrees(value)) continue;
            if(size>0 || !LinearChamferType(kind) || !d.ShowDimensionValue || !(value>0) ||
                !string.IsNullOrEmpty(d.GetText(TextPrefix)) || !string.IsNullOrEmpty(d.GetText(TextSuffix)))
                unambiguous=false;
            size=value;
        }
        return (unambiguous?size:0,angle);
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

    private static bool LinearChamferType(swDimensionType_e type) =>
        type is swDimensionType_e.swLinearDimension or swDimensionType_e.swHorLinearDimension or swDimensionType_e.swVertLinearDimension;

    // 仅在构造新图时读取显示尺寸的原生参数。复开核对使用 DrawingReadback。
    private static bool LinearChamferSize(IDisplayDimension item)
    {
        return LinearChamferType((swDimensionType_e)item.Type2) && item.ShowDimensionValue && ReadValue(item) > 0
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

    private static (double X,double Y) BevelNormal(IView view,object edge,double[] a,double[] b,DrawingBounds body)
    {
        if(edge is OutlinePick {Cone: { } cone} &&
            view.ModelToViewTransform?.ArrayData is double[] transform &&
            Rules.ProjectPoint(cone.Small,transform) is double[] first &&
            Rules.ProjectPoint(cone.Large,transform) is double[] last)
            return ConeNormal(cone.Inner,a,b,first,last);
        var x=(a[0]+b[0])/2-body.X;
        var y=(a[1]+b[1])/2-body.Y;
        if(edge is IEdge && ChamferScope(edge).Feature is string feature &&
            ChamferWall(edge,feature)?.Normal is double[] normal && normal.Length>=3 &&
            view.ModelToViewTransform?.ArrayData is double[] m && m.Length>=9)
        {
            var nx=normal[0]*m[0]+normal[1]*m[3]+normal[2]*m[6];
            var ny=normal[0]*m[1]+normal[1]*m[4]+normal[2]*m[7];
            if(nx*nx+ny*ny>.99) (x,y)=(nx,ny);
        }
        return DrawingAnnotationRules.ChamferNormal(b[0]-a[0],b[1]-a[1],x,y);
    }

    private static (IFace2 Plane,string Feature,object Edge) ChamferScope(object edge)
    {
        IFace2 plane = null;
        string feature = null;
        foreach (var face in AdjacentFaces(edge))
        {
            if (face.GetFeature() is IFeature f && f.GetTypeName2() == "Chamfer") feature = f.Name;
            else if (face.GetSurface() is ISurface s && s.IsPlane()) plane = face;
        }
        // 直边与圆头相切处的真实斜边可能同时属于平直和锥形倒角面。
        if(plane==null && feature!=null && edge is IEdge e && e.GetCurve() is ICurve c && c.IsLine())
            plane=AdjacentFaces(e).FirstOrDefault(f=>f.GetSurface() is ISurface s && s.IsPlane() &&
                f.GetFeature() is IFeature owner && owner.Name==feature);
        return (plane,feature,edge);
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
                // ReadChamferFeature 已在保存前核实特征公差。复开只认同模型、配置和特征的凭据，
                // 检查当前图面独立公差与检验标记，不因缺少参数回退到显示对象。
                if(d.ShowParenthesis || d.IsLinked || (audit?.Overridden(d)??d.GetOverride()) ||
                    (audit==null ? DimensionParameter(d)?.Tolerance?.Type!=0 : audit.HasDisplayControl(d)) ||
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

    private sealed class OuterCircuit
    {
        internal IFace2 Cap,Group;
        internal double[] Normal;
        internal double[][] Points;
        internal IFace2[] Walls;
        internal string Family;
    }
    private readonly Dictionary<(IView,object),OuterCircuit> outerCircuits=new();
    // 整圈只沿闭合外环追溯。两端必须为同一实体、反平行端面和沿法向平移后逐点吻合的轮廓。
    private OuterCircuit OuterBevel(ViewGeometry g,(IFace2 Plane,string Feature,object Edge) scope)
    {
        var key=(g.View,scope.Edge);
        if(scope.Feature==null || scope.Edge==null) return null;
        if(outerCircuits.TryGetValue(key,out var saved)) return saved;
        outerCircuits[key]=null;
        var family=ChamferFamily(g,scope.Feature);
        if(!family.StartsWith("@45/",StringComparison.Ordinal)) return null;
        foreach(var bevel in AdjacentFaces(scope.Edge).Where(f=>f.GetFeature() is IFeature owner && owner.Name==scope.Feature))
        foreach(var bound in (bevel.GetEdges() as object[]??Array.Empty<object>()).OfType<IEdge>())
        foreach(var cap in AdjacentFaces(bound))
        {
            if(cap.GetSurface() is not ISurface plane || !plane.IsPlane() || cap.Normal is not double[] {Length:3} n ||
                cap.GetFeature() is IFeature f && f.GetTypeName2()=="Chamfer") continue;
            foreach(var loop in (cap.GetLoops() as object[]??Array.Empty<object>()).OfType<ILoop2>())
            {
                if(!loop.IsOuter() || loop.GetEdges() is not object[] edges || edges.Length<2 ||
                    edges.Length>EntityLimit || edges.Length!=loop.GetEdgeCount() || !edges.Contains(bound)) continue;
                var walls=new HashSet<IFace2>();
                var points=new List<double[]>();
                foreach(var item in edges.OfType<IEdge>())
                {
                    var wall=AdjacentFaces(item).FirstOrDefault(w=>w.GetFeature() is IFeature owner &&
                        owner.Name==scope.Feature && owner.GetTypeName2()=="Chamfer");
                    if(wall==null || item.GetStartVertex() is not IVertex a || item.GetEndVertex() is not IVertex b ||
                        a.GetPoint() is not double[] p || b.GetPoint() is not double[] q ||
                        item.GetCurve() is not ICurve curve || !(curve.IsLine() || curve.IsCircle())) break;
                    walls.Add(wall);
                    points.Add(p); points.Add(q);
                    if(curve.IsCircle() && curve.CircleParams is double[] circle) points.Add(circle.Take(3).ToArray());
                }
                if(walls.Count<2 || walls.Count!=edges.Length || points.Count<2*edges.Length) continue;
                var info=new OuterCircuit{Cap=cap,Group=cap,Normal=n,Family=family,Walls=walls.ToArray(),Points=points.ToArray()};
                foreach(var other in outerCircuits.Values.Where(x=>x!=null && x.Family==family && x.Points.Length==points.Count).Distinct())
                {
                    if(Equals(other.Cap,cap)) return outerCircuits[key]=other;
                    if(!Equals(other.Cap.GetBody(),cap.GetBody()) || other.Normal.Zip(n,(a,b)=>a*b).Sum()>-.999999) continue;
                    var delta=Enumerable.Range(0,3).Sum(i=>(points[0][i]-other.Points[0][i])*n[i]);
                    if(Math.Abs(delta)<=DrawingAnnotationRules.StationTolerance) continue;
                    var unmatched=other.Points.ToList();
                    foreach(var p in points)
                    {
                        var k=unmatched.FindIndex(q=>Enumerable.Range(0,3).All(i=>
                            Math.Abs(p[i]-q[i]-n[i]*delta)<=DrawingAnnotationRules.StationTolerance));
                        if(k<0) break;
                        unmatched.RemoveAt(k);
                    }
                    if(unmatched.Count==0) { info.Group=other.Group; break; }
                }
                return outerCircuits[key]=info;
            }
        }
        return null;
    }

    private readonly Dictionary<(IView,object),string> bevelGroups=new();
    private readonly Dictionary<(IView,IFace2),IFace2> cornerPlanes=new();
    private IFace2 GroupPlane(ViewGeometry g,(IFace2 Plane,string Feature,object Edge) scope)
    {
        var face=scope.Plane;
        if(OuterBevel(g,scope) is OuterCircuit circuit) return circuit.Group;
        if(face==null || ChamferGroup(g,scope)?.EndsWith("/外角",StringComparison.Ordinal)!=true) return face;
        if(cornerPlanes.TryGetValue((g.View,face),out var known)) return known;
        // 分割面仅合并同一实体、同向共面的外角。实际距离用模型点积核实。
        if(face.Normal is double[] n && n.Length==3 && face.GetSurface() is ISurface surface &&
            surface.PlaneParams is double[] p && p.Length>=6 && face.GetBody() is IBody2 solid)
        foreach(var pair in cornerPlanes.Where(p=>p.Key.Item1==g.View))
        {
            var other=pair.Value;
            if(!Equals(solid,other.GetBody()) || other.Normal is not double[] m || n.Zip(m,(a,b)=>a*b).Sum()<.999999 ||
                other.GetSurface() is not ISurface plane || plane.PlaneParams is not double[] q || q.Length<6) continue;
            if(Math.Abs(Enumerable.Range(0,3).Sum(i=>n[i]*(p[3+i]-q[3+i])))<=DrawingAnnotationRules.StationTolerance)
                return cornerPlanes[(g.View,face)]=other;
        }
        return cornerPlanes[(g.View,face)]=face;
    }

    private string ChamferGroup(ViewGeometry g,(IFace2 Plane,string Feature,object Edge) scope)
    {
        if(scope.Edge==null || scope.Feature==null) return null;
        var key=(g.View,scope.Edge);
        if(bevelGroups.TryGetValue(key,out var known)) return known;
        var family=ChamferFamily(g,scope.Feature);
        if(OuterBevel(g,scope)!=null) return bevelGroups[key]=family+"/连续外圈";
        var line=g.Lines.FirstOrDefault(l=>Equals(l.Entity,scope.Edge));
        if(line.Entity==null) chamferPlaneEdges.TryGetValue((g,scope.Edge),out line);
        var body=g.SolidBounds.Valid?g.SolidBounds:g.Bounds.Inset(g.Border);
        var tol=g.Scale*DrawingAnnotationRules.StationTolerance;
        if(line.Entity==null || !body.Valid) return family;
        bool Touch(int axis,double value)=>Math.Min(Math.Abs(line.Start[axis]-value),Math.Abs(line.End[axis]-value))<=tol;
        var x=Touch(0,body.Left)||Touch(0,body.Right);
        var y=Touch(1,body.Bottom)||Touch(1,body.Top);
        var region=x && y?"外角":x || y?"缺口":"台阶";
        if(!x && !y && scope.Plane?.GetLoops() is object[] loops)
            for(var i=0;i<loops.Length;i++)
                if(loops[i] is ILoop2 loop && !loop.IsOuter() && loop.GetEdges() is object[] edges && edges.Contains(scope.Edge))
                {
                    region="内开口"+i;
                    break;
                }
        return bevelGroups[key]=family+"/"+region;
    }

    private bool SameChamferFamily(ViewGeometry g,(IFace2 Plane,string Feature,object Edge) scope,object entity)
    {
        var other=ChamferScope(entity);
        return scope.Plane!=null && scope.Feature!=null && other.Feature!=null &&
            ChamferGroup(g,scope)==ChamferGroup(g,other) && ReferenceEquals(GroupPlane(g,scope),GroupPlane(g,other));
    }

    private readonly Dictionary<(ViewGeometry,IFace2),ProjectedEdge[]> chamferSections=new();
    private readonly Dictionary<(ViewGeometry,object),ProjectedEdge> chamferPlaneEdges=new();

    // 遮挡只改变可选箭尖，不改变同一实体上共面加工组的成员。补读边仅供计数及复核。
    private ProjectedEdge[] ChamferSectionEdges(ViewGeometry g,IFace2 cap)
    {
        var key=(g,cap);
        if(chamferSections.TryGetValue(key,out var known)) return known;
        var result=g.Lines.Where(l=>l.Entity!=null).GroupBy(l=>l.Entity).ToDictionary(group=>group.Key,group=>group.First());
        if(cap?.GetBody() is IBody2 body && body.GetFaces() is object[] faces && faces.Length<=EntityLimit &&
            cap.Normal is double[] {Length:3} normal && cap.GetSurface() is ISurface surface &&
            surface.PlaneParams is double[] {Length:>=6} plane && g.View.ModelToViewTransform?.ArrayData is double[] matrix)
        foreach(var face in faces.OfType<IFace2>())
        {
            if(face.Normal is not double[] {Length:3} n || normal.Zip(n,(a,b)=>a*b).Sum()<.999999 ||
                face.GetSurface() is not ISurface s || !s.IsPlane() || s.PlaneParams is not double[] {Length:>=6} p ||
                Math.Abs(Enumerable.Range(0,3).Sum(i=>normal[i]*(p[3+i]-plane[3+i])))>DrawingAnnotationRules.StationTolerance ||
                face.GetEdges() is not object[] edges || edges.Length>EntityLimit) continue;
            foreach(var e in edges.OfType<IEdge>())
            {
                if(result.ContainsKey(e) || e.GetCurve() is not ICurve curve || !curve.IsLine()) continue;
                var limits=e.GetCurveParams3();
                var a=DrawingAnnotationRules.ProjectPoint(limits?.StartPoint as double[],matrix);
                var b=DrawingAnnotationRules.ProjectPoint(limits?.EndPoint as double[],matrix);
                if(a==null || b==null) continue;
                result[e]=chamferPlaneEdges[(g,e)]=new ProjectedEdge(e,a,b);
            }
        }
        return chamferSections[key]=result.Values.ToArray();
    }

    private int ChamferPositions(ViewGeometry g,double scale,double size,
        (IFace2 Plane,string Feature,object Edge) scope)
    {
        var walls = new HashSet<IFace2>();
        var loops=new HashSet<IFace2>();
        foreach (var line in ChamferSectionEdges(g,scope.Plane))
        {
            if (!DrawingAnnotationRules.SameChamfer(line.Dx/scale,line.Dy/scale,(line.Start[2]-line.End[2])/scale,size)) continue;
            if(!SameChamferFamily(g,scope,line.Entity)) continue;
            var member=ChamferScope(line.Entity);
            if(OuterBevel(g,member) is OuterCircuit rim) { loops.Add(rim.Cap); continue; }
            if(ChamferWall(line.Entity,member.Feature) is IFace2 wall) walls.Add(wall);
        }
        return loops.Count>0?loops.Count:walls.Count;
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
                var source=ChamferSectionEdges(geometry,scope.Plane).FirstOrDefault(line=>Equals(line.Entity,edge));
                if (source.Entity == null) continue;
                var size = source.Dx/scale;
                if (!DrawingAnnotationRules.SameChamfer(size,source.Dy/scale,(source.Start[2]-source.End[2])/scale,size) ||
                    !DrawingAnnotationRules.MatchesChamfer(a,b,size)) continue;
                var count = ChamferPositions(geometry,scale,size,scope);
                if (!seen.Add((GroupPlane(geometry,scope),ChamferGroup(geometry,scope),Millimetres(size))))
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
            DimensionParameter(dimension)?.Tolerance?.Type > 0 || dimension.GetAnnotation() is not IAnnotation annotation ||
            annotation.IsDangling() || annotation.GetAttachedEntityCount3() == 0) return;
        var text=(dimension.GetText(TextPrefix)??"")+" "+(dimension.GetText(TextSuffix)??"");
        if (PerimeterInstruction(source.Entity,dimension,text,geometry.View.GetName2(),findings,true)) return;
        if (scope.Plane == null || scope.Feature == null) return;
        var count = ChamferPositions(geometry,scale,size,scope);
        if (count < 2 && !(count==1 && OuterBevel(geometry,scope)!=null)) return;
        var name = geometry.View.GetName2();
        var key = (geometry.View,GroupPlane(geometry,scope),ChamferGroup(geometry,scope),Millimetres(size));
        if (retainedChamfers.Contains(key))
        {
            if (CanReplacePlainDimension(dimension)) HideDimension(dimension);
            return;
        }
        var prefix = DrawingAnnotationRules.ChamferPrefix(count);
        var previous = dimension.GetText(TextPrefix) ?? "";
        if (previous.Length != 0 && previous != prefix &&
            !(DrawingAnnotationRules.HasCornerCount(previous) && !ProtectedDesignDimension(dimension) &&
              !dimension.IsLinked && string.IsNullOrWhiteSpace(dimension.GetText(TextSuffix)))) return;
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

    private const double PendingChamferLayout=1000;
    // 只在首次遇到倒角时读取本视图的尺寸线和文字。候选斜边和延长距离的比较不再访问 COM。
    private (bool Valid,double X,double Y,double Score) ChamferLeader(ViewGeometry geometry,ProjectedEdge edge,
        IAnnotation moving = null,bool strict=false,bool allowLayoutRepair=false)
    {
        var start = ChamferAnchor(edge);
        var bounds = geometry.Bounds;
        var normal=BevelNormal(geometry.View,edge.Entity,edge.Start,edge.End,bounds);
        if (normal.X == 0 && normal.Y == 0)
        {
            if(allowLayoutRepair) PluginDiagnosticLog.Record("C39 倒角候选",geometry.View.GetName2()+" · 无法核实斜边外法向");
            return default;
        }
        var otherBodies=ChamferObstructions(geometry);
        if (!chamferObstacles.TryGetValue(geometry,out var obstacles))
        {
            obstacles = geometry.OriginalDimensions.Select(d => ReadChamferObstacle(geometry,d))
                .Where(label => label != null && !replaceableChamferParameters.ContainsKey(label.Annotation)).ToList();
            chamferObstacles.Add(geometry,obstacles);
        }

        static double Exit(double origin,double direction,double low,double high) => direction == 0
            ? double.PositiveInfinity : ((direction > 0 ? high + Offset : low - Offset) - origin)/direction;
        (bool Valid,double X,double Y,double Score) best = default;
        int outside=0,obstructed=0,blocked=0;
        void Consider(double dx,double dy,double penalty)
        {
            var distance = Math.Max(Offset,Math.Min(Exit(start.X,dx,bounds.Left,bounds.Right),
                Exit(start.Y,dy,bounds.Bottom,bounds.Top)));
            // 先沿外法向向外试排，再在原有排距之间插入半层候选，避免跨过可用的窄空白。
            var stride=allowLayoutRepair?Math.Min(Offset,Math.Max(Rules.VisualRowStep/2,pitch.Step))/2:Offset;
            var reach=allowLayoutRepair?Math.Max(3*Offset,Rules.MaxColumnShift):3*Offset;
            for (var step = 0; step*stride <= reach+Rules.StationTolerance; step++)
            {
                var length = distance + step*stride;
                var x = start.X + length*dx;
                var y = start.Y + length*dy;
                var text = new DrawingBounds(x-Offset,y-Offset/2,x+Offset,y+Offset/2);
                if (!CanPlace(x,y) || !page.Contains(text,0) || title.Intersects(text,0))
                { outside++; continue; }
                if(bounds.Inset(geometry.Border).Intersects(text,0) ||
                    otherBodies.Any(other=>other.Intersects(text,0))) { obstructed++; continue; }
                var score = obstacles.Where(item => !ReferenceEquals(item.Annotation,moving))
                    .Sum(item => item.RouteInterference(start.X,start.Y,x,y,text));
                var near=DrawingDimensionLabel.ChamferNeighbours(obstacles,moving,text,pitch.Step);
                var route=new[]{x,y,0d,start.X,start.Y,0d};
                var clear=ChamferRouteClear(route,bounds.Inset(geometry.Border),edge.Start,edge.End) &&
                    otherBodies.All(other=>ChamferRouteClear(route,other));
                if(strict && !clear) { obstructed++; continue; }
                if(strict && score!=0)
                {
                    blocked++;
                    if(!allowLayoutRepair) continue;
                    // 仅原生 C 允许在其他可整理标注附近暂放。孔表、相邻实体及图框始终是硬边界。
                }
                var cost=(strict && score!=0?PendingChamferLayout:0)+DrawingAnnotationRules.ChamferSiteCost(score,near,length,pitch.Step)+penalty+
                    (DrawingAnnotationRules.SlopedLeader(dx,dy)?0:4)+
                    (clear?0:100);
                if(!best.Valid || cost<best.Score) best=(true,x,y,cost);
                if(score==0 && near==0) break;
            }
        }
        Consider(normal.X,normal.Y,0);
        // 法向出框或压字才试同侧的偏转方向，锚点仍在原斜边。
        if (!best.Valid || !strict && best.Score >= 4 || best.Score>=PendingChamferLayout)
        {
            Consider(normal.X*0.8-normal.Y*0.6,normal.Y*0.8+normal.X*0.6,2);
            Consider(normal.X*0.8+normal.Y*0.6,normal.Y*0.8-normal.X*0.6,2);
        }
        if(allowLayoutRepair && (!best.Valid || best.Score>=PendingChamferLayout))
            PluginDiagnosticLog.Record("C39 倒角候选",geometry.View.GetName2()+" · 斜边中点 "+
                Millimetres(start.X)+","+Millimetres(start.Y)+$" · 越框或标题栏 {outside} · 轮廓或保留区 {obstructed} · 邻注干涉 {blocked}");
        return best;
    }

    private DrawingBounds[] ChamferObstructions(ViewGeometry geometry) => chamferViews
        .Where(other=>other.View!=geometry.View).Select(other=>other.Bounds.Inset(other.Border))
        .Concat(TableClearance).ToArray();

    private string ChamferClearanceFailure(double[] route,ProjectedEdge edge,(double X,double Y) normal,
        DrawingBounds body,DrawingBounds[] others,DrawingDimensionLabel label)
    {
        if(route==null || route.Length<6 || route.Length%3!=0) return "未读到完整的原生倒角引线路径。";
        if(!Rules.ExternalChamferPath(normal.X,normal.Y,route)) return "倒角引线未朝实际斜边外侧。";
        if(!ChamferRouteClear(route,body,edge.Start,edge.End)) return "倒角引线穿过本视图轮廓。";
        if(others.Any(other=>!ChamferRouteClear(route,other))) return "倒角引线穿过相邻视图或孔表。";
        if(label==null || !label.Bounds.Valid) return "未读到实际倒角文字范围。";
        var at=ChamferAnchor(edge);
        if(!Rules.BevelTextSide(at.X,at.Y,normal.X,normal.Y,label.Bounds.X,label.Bounds.Y))
            return "倒角文字落在斜边外法向的反侧。";
        if(!page.Contains(label.Bounds,0)) return "倒角文字越出图页安全区。";
        if(title.Intersects(label.Bounds,0)) return "倒角文字压到标题栏。";
        if(body.Intersects(label.Bounds,0)) return "倒角文字压到本视图轮廓。";
        return others.Any(other=>other.Intersects(label.Bounds,0))?"倒角文字压到相邻视图或孔表。":null;
    }

    private bool MakeChamfer(ViewGeometry geometry, ProjectedEdge edge, ProjectedEdge reference, double expected,
        List<string> findings = null, (bool Valid,double X,double Y,double Score) leader = default,bool selected=false,
        double expectedAngle=Math.PI/4,Action<IDisplayDimension> accepted=null,bool externalGroup=false)
    {
        var view = geometry.View;
        if (!leader.Valid) leader = ChamferLeader(geometry,edge);
        if (!leader.Valid) return false;
        var x = leader.X;
        var y = leader.Y;
        IDisplayDimension dimension=null;
        var confirmed=false;
        bool Reject(string reason)
        {
            var at=ChamferAnchor(edge);
            var feature=ChamferScope(edge.Entity).Feature;
            PluginDiagnosticLog.Record("C30 原生创建",view.GetName2()+" · "+(feature??"倒角")+
                " · 斜边中点 "+Millimetres(at.X)+", "+Millimetres(at.Y)+" mm · "+reason);
            return false;
        }
        void RemoveRejected()
        {
            document.ClearSelection2(true);
            if(dimension.GetAnnotation() is not IAnnotation rejected || !rejected.Select3(false,null) ||
                !document.Extension.DeleteSelection2(0))
                throw new DrawingToolException("未能安全撤除未通过核对的倒角标注，草稿未保存。");
        }
        if(!selected) document.ClearSelection2(true);
        try
        {
            var diagonal=selected || SelectChamferMidpoint(geometry,edge);
            var anchor=diagonal && view.SelectEntity(reference.Entity,true);
            if(anchor && document.SelectionManager is ISelectionMgr mgr && mgr.GetSelectedObjectCount2(-1)==2 &&
                Equals(mgr.GetSelectedObject6(2,-1),reference.Entity) && Equals(mgr.GetSelectedObjectsDrawingView2(2,-1),view))
            {
                // 第二个实体被选中时 SW 可能重置前一个选点。两项都在选择集中后再次指定中点。
                if(edge.Entity is IEdge or OutlinePick &&
                    Equals(mgr.GetSelectedObject6(1,-1),edge.Entity is OutlinePick outline?outline.Edge:edge.Entity))
                {
                    var point=ChamferAnchor(edge);
                    mgr.SetSelectionPoint2(1,-1,point.X,point.Y,0);
                }
                dimension=DrawingSheetLayout.PlaceNativeAnnotation(document,
                    ()=>((IDrawingDoc)document).AddChamferDim(x,y,0) as IDisplayDimension);
                DraftDimensionAccess.Current?.Register(dimension,view);
            }
            if(dimension==null && !anchor) return Reject("无法同时选取可见斜边和参照边");
            if (dimension == null) return Reject("SOLIDWORKS 未返回原生倒角");
            var annotation = dimension.GetAnnotation() as IAnnotation;
            if (annotation != null && !annotation.IsDangling() && ReadChamfer(dimension, out var value, out var angle) &&
                dimension.ShowDimensionValue && !dimension.GetOverride() &&
                annotation.Visible!=(int)swAnnotationVisibilityState_e.swAnnotationHidden &&
                annotation.GetAttachedEntityCount3()>0 && EquivalentValue(value,expected) && Math.Abs(angle-expectedAngle)<1e-5 &&
                (selected || edge.Entity is not IEdge || annotation.GetAttachedEntities3() is object[] actual &&
                    actual.Contains(edge.Entity) && (actual.Length==1 || actual.Contains(reference.Entity))) &&
                (edge.Entity is not OutlinePick {NeedsBoundRim:true} candidate ||
                    annotation.GetAttachedEntities3() is object[] scoped && scoped.Contains(reference.Entity) &&
                    (scoped.Contains(candidate.Edge) || TipOnBevel(dimension,NativeChamferRoute(dimension,annotation),edge,geometry.Scale))))
            {
                confirmed=true;
                if(!FormatChamfer(dimension,angle))
                    findings?.Add(view.GetName2()+" · 倒角引用与实测值正确，保留原生尺寸，请复核显示样式。");
                if(!selected) CenterChamferAttachment(geometry,edge,dimension,annotation);
                if(externalGroup)
                {
                    var route=NativeChamferRoute(dimension,annotation);
                    var normal=BevelNormal(view,edge.Entity,edge.Start,edge.End,geometry.Bounds);
                    var failure=ChamferClearanceFailure(route,edge,normal,geometry.Bounds.Inset(geometry.Border),
                        ChamferObstructions(geometry),ReadChamferObstacle(geometry,dimension,annotation));
                    if(failure!=null)
                    {
                        PluginDiagnosticLog.Record("C30 保留关联倒角",view.GetName2()+" · "+failure);
                        findings?.Add(view.GetName2()+" · "+failure+"已保留关联倒角，排版后复核。");
                    }
                }
                if (findings != null && Is45Degrees(angle)) ApplyChamferQuantity(geometry,edge,dimension,value,findings);
                var selection=dimension.GetNameForSelection();
                if(selected && edge.Entity is OutlinePick {Cone: { } cone} && !string.IsNullOrEmpty(selection))
                    generatedConeChamfers[(view.GetName2(),selection)]=cone;

                RememberChamfer(geometry,dimension,annotation);
                accepted?.Invoke(dimension);
                return true;
            }
            RemoveRejected();
            return Reject("返回对象的倒角值、C 样式、可见性或实体引用未通过核对");
        }
        catch (COMException error) when(!Rules.IsDraftDisconnect(error.ErrorCode))
        {
            RecordNativeAnnotation("倒角",view,error);
            if(!confirmed && dimension!=null) RemoveRejected();
            return confirmed;
        }
        finally { document.ClearSelection2(true); }
    }
}
