#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    // 带符号的模型轴，±1、±2、±3 分别代表 ±X、±Y、±Z。只保存数值，不持有跨文档的 COM 对象。
    internal static int DirectedAxis(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "+X" or "X" => 1, "-X" => -1, "+Y" or "Y" => 2, "-Y" => -2,
        "+Z" or "Z" => 3, "-Z" => -3, _ => 0
    };

    internal static bool SameDrawingOrientation(double[]? a,double[]? b) =>
        a is {Length:>=9} && b is {Length:>=9} && Enumerable.Range(0,9).All(i=>Math.Abs(a[i]-b[i])<=1e-7);

    internal static int ViewAxis(double[]? matrix,int column)
    {
        if (matrix==null || matrix.Length<9) return 0;
        for(int i=0;i<3;i++)
            if(TrueShape(matrix[i*3+column])) return (i+1)*Math.Sign(matrix[i*3+column]);
        return 0;
    }

    internal sealed partial class MainOrientation
    {
        private const double SupportFraction=.70, StepContrast=.23;
        private readonly double[] span;
        private readonly Dictionary<int,double> contact=new();
        private readonly Dictionary<int,int> details=new();
        // SM04/08 先限定面积、工作姿态，再比较能正视的真实折弯截面和开口。
        internal bool LongStock = false;
        internal int LongPlateNormal = 0;
        internal bool FirstAngle=true;
        internal bool LongPlate { get; private set; }
        internal string PoseComparison { get; private set; }="";
        internal int TransmissionAxis = 0, SpringAxis = 0;
        private readonly int[] bendSections=new int[4];
        private readonly Dictionary<int,int> bendOpenings=new();
        internal void RecordBend(double[] cylinder,double[] bounds)
        {
            if(cylinder==null || cylinder.Length<7 || bounds==null || bounds.Length<6) return;
            int axis=Array.FindIndex(cylinder,3,3,TrueShape)-2;
            if(axis<=0) return;
            ++bendSections[axis];
            for(int i=0;i<3;i++)
            {
                if(i==axis-1) continue;
                double delta=cylinder[i]-(bounds[i]+bounds[i+3])/2;
                if(Math.Abs(delta)<=StationTolerance) continue;
                int direction=(i+1)*Math.Sign(delta);
                bendOpenings[direction]=BendOpenings(direction)+1;
            }
        }
        private int BendOpenings(int direction)=>bendOpenings.TryGetValue(direction,out var n)?n:0;
        private readonly HashSet<int> profileFaces=new();
        internal void RecordProfileFace(int face)=>profileFaces.Add(face);
        private readonly HashSet<int> blankEnds=new();
        private readonly HashSet<int> drilledEnds=new();

        // F04/F17 保留无孔面的换向条件，K02 另核对两端同轴孔的真实台肩。
        // 零散共面片的面积不能相加充当整面。正反均有特征时留给孔口核对分别处理。
        internal void RecordEnd(int direction,bool exterior,double coverage,int loops,int edges,bool verifiedMouth)
        {
            if(direction==0 || Math.Abs(direction)>3 || !exterior) return;
            if(loops>1 && verifiedMouth) drilledEnds.Add(direction);
            if(loops==1 && edges==4 && Math.Abs(coverage-1)<=1e-7) blankEnds.Add(direction);
        }
        internal void RecordDrilledEnd(int direction) => drilledEnds.Add(direction);
        internal bool NeedsEnd(int face)=>drilledEnds.Contains(face);
        internal bool PreferOpposite(int face)=>BetterRecess(face) || blankEnds.Contains(face) && !NeedsEnd(face) && NeedsEnd(-face);
        // 标准投影的观察方向不随孔口变化。优先旋转整组，其余反面孔由剖切和补投影处理。
        internal int SideFace=>-Right;
        internal int VerticalFace=>Up;
        private readonly List<(int Face,double[] Center,bool Recess,bool Special,double Depth,string Requirement)> holes=new();
        internal int Axis { get; private set; }
        internal int[] CandidateAxes { get; }
        private readonly HashSet<(int Axis,int Normal,long Level)> steps=new();
        internal void AddStep(int axis,int normal,double level)
        {
            if(!double.IsNaN(level) && !double.IsInfinity(level))
                steps.Add((axis,normal,(long)Math.Round(level/StationTolerance)));
        }
        private double Area(int axis)=>span[axis%3]*span[(axis+1)%3];
        internal int WorkUp, MountNormal, Shaft, LargeEnd;
        internal bool Pin;
        internal int Face { get; private set; }
        internal int Right { get; private set; }
        internal int Up { get; private set; }
        internal int Turns { get; private set; }
        internal string Reason { get; private set; }="";
        internal string ViewName="";
        internal int AssemblyFront = 0;
        internal MainOrientation(double[] dimensions,bool assembly=false)
        {
            span=dimensions;
            Axis=MainProjectionAxis(span)+1;
            CandidateAxes=Axis==0 ? Array.Empty<int>() :
                new[]{3,2,1}.Where(i=>assembly || MainAreaEligible(Area(i),Area(Axis))).ToArray();
        }

        private double Length(int direction) => span[Math.Abs(direction)-1];
        private static double Value(double[] point,int direction) => point[Math.Abs(direction)-1]*Math.Sign(direction);
        internal void AddContact(int direction,double fraction)
        {
            contact.TryGetValue(direction,out var old);
            if(Positive(fraction)) contact[direction]=Math.Min(1,old+fraction);
        }
        private double Support(int direction) => contact.TryGetValue(direction,out var value) ? value : 0;
        internal void AddDetail(int face)
        {
            details.TryGetValue(face,out int count);
            details[face]=count+1;
        }
        // 同一方向的同轴孔口只取最外层。一个槽只传入一次槽中心，另一面独立核对。
        internal void AddMouth(int face,double[] center,bool recess,bool special,double depth=0,string requirement="")
        {
            var axis=Math.Abs(face);
            int x=axis%3,y=(axis+1)%3;
            int index=holes.FindIndex(h=>h.Face==face && Math.Abs(h.Center[x]-center[x])<=StationTolerance &&
                Math.Abs(h.Center[y]-center[y])<=StationTolerance);
            if(index<0) holes.Add((face,center,recess,special,depth,requirement));
            else if(Value(center,face)>Value(holes[index].Center,face)+StationTolerance)
                holes[index]=(face,center,recess,special,depth,requirement);
        }
        internal (int Count,int Recesses,int Features) Counts(int face)
        {
            var side=holes.Where(h=>h.Face==face).ToArray();
            details.TryGetValue(face,out int n);
            return (side.Length,side.Count(h=>h.Recess),n+side.Count(h=>h.Special));
        }

        internal void Select(double width,double height)
        {
            if(CandidateAxes.Length==0) return;
            // 一条可直标的台阶站或独立孔位各占一个位置，沉孔和槽按加工信息补充比较。
            // 轴类优先保留纵向，安装面和工作朝向需要留在投影平面内。
            var plate=SingleBody && AssemblyFront==0 && Shaft==0 && SpringAxis==0 && TransmissionAxis==0 && !PinProfile && !LongStock;
            var direct=Enumerable.Range(1,3).SelectMany(axis=>new[]{axis,-axis}).ToDictionary(face=>face,face=>
            {
                var count=Counts(face);
                var machining=plate ? steps.Count(s=>s.Axis==Math.Abs(face))+(profileFaces.Contains(face)?1:0):0;
                return count.Count+count.Features+count.Recesses+machining;
            });
            int StandardWork(int face)
            {
                if(!plate) return 0;
                // 标准俯、侧是同一姿态的正旋转，不能同时取相互矛盾的两个反向最大值。
                int a=Math.Abs(face)==1 ? -3*Math.Sign(face) : Math.Abs(face)==2 ? 1 : Math.Sign(face);
                int b=Math.Abs(face)==2 ? -3*Math.Sign(face) : 2;
                return direct[face]+new[]{(-a,b),(b,a),(a,-b),(-b,-a)}
                    .Max(pair=>direct[pair.Item1]+direct[pair.Item2]);
            }
            var chosen=CandidateAxes.SelectMany(axis=>new[]{axis,-axis}).Select(face=>
            {
                var axis=Math.Abs(face);
                var features=Counts(face);
                var shoulders=steps.Count(s=>s.Axis==axis);
                return new { face,axis,features,shoulders,area=Area(axis) };
            }).OrderByDescending(c=>c.axis!=Math.Abs(WorkUp))
              .ThenByDescending(c=>c.axis!=Math.Abs(MountNormal))
              .ThenByDescending(c=>c.face==AssemblyFront)
            .ThenByDescending(c=>c.axis!=SpringAxis)
            .ThenByDescending(c=>c.axis!=TransmissionAxis)
            .ThenByDescending(c=>c.axis!=Math.Abs(Shaft))
            .ThenByDescending(c=>StandardWork(c.face))
              .ThenByDescending(c=>c.features.Count+c.shoulders+c.features.Features+bendSections[c.axis]+
                (profileFaces.Contains(c.face)?1:0))
            .ThenByDescending(c=>profileFaces.Contains(c.face))
              .ThenByDescending(c=>c.features.Recesses)
              .ThenByDescending(c=>c.face==PairFace)
              .ThenByDescending(c=>c.area).ThenByDescending(c=>c.face==3)
              .ThenByDescending(c=>c.axis).ThenByDescending(c=>c.face).First();
            Face=chosen.face;
            Axis=chosen.axis;
            // SOLIDWORKS 标准前、后、左、右、上、下视的原始纸面轴。每次仅做正旋转。
            int x=Axis==1 ? -3*Math.Sign(Face) : Axis==2 ? 1 : Math.Sign(Face);
            int y=Axis==2 ? -3*Math.Sign(Face) : 2;
            var mouths=holes.Where(h=>h.Face==Face).Select(h=>h.Center).ToArray();
            bool Symmetric(int a,int b) => mouths.Length>0 && mouths.All(p=>mouths.Any(q=>
                Math.Abs(Value(p,a)+Value(q,a))<=StationTolerance && Math.Abs(Value(p,b)-Value(q,b))<=StationTolerance));
            bool symmetricX=Symmetric(x,y), symmetricY=Symmetric(y,x);
            bool rotary=Math.Abs(Shaft)>0 && Math.Abs(Shaft)!=Axis;
            bool upright=rotary && PreferUpright;
            // 整面支承且对面显著收窄时才推断支架底座。普通平板不能仅凭一条长边推断安装姿态。
            double Base(int up)
            {
                if(rotary || Support(-up)<SupportFraction || Support(-up)-Support(up)<StepContrast) return 0;
                return Math.Round(Support(-up)-Support(up),3);
            }
            var poses=new[]{(X:x,Y:y),(X:-y,Y:x),(X:-x,Y:-y),(X:y,Y:-x)};
            LongPlate=plate && LongPlateNormal==Axis && WorkUp==0 && MountNormal==0 &&
                !Pin && !NamedShaft && bendSections.All(n=>n==0);
            var alternatives=poses.Select((pose,i)=>
            {
                int a=pose.X,b=pose.Y;
                double w=Length(a),h=Length(b);
                double scale=Math.Min(width/(w+Length(Axis)),height/(h+Length(Axis)));
                // 长板试排与实际建图共用投影法。标准视图在第一角法向右、向下，第三角法相反。
                var sideRight=!LongPlate || FirstAngle;
                int tight=0;
                foreach(var p in mouths)
                {
                    var u=Value(p,a)/w;
                    var v=Value(p,b)/h;
                    var toward=(.5-Math.Abs(u))*w < (.5-Math.Abs(v))*h ? u:-v;
                    if(sideRight?toward>0:toward<0) tight++;
                }
                var topDemand=plate?SideDemand(b,a,-Face):default;
                var sideDemand=plate?SideDemand(-a,Face,b):default;
                var frontDemand=plate?SideDemand(Face,a,b):default;
                var crowded=sideRight?Math.Max(frontDemand.Right+sideDemand.Left,frontDemand.Bottom+topDemand.Top):
                    Math.Max(frontDemand.Left+sideDemand.Right,frontDemand.Top+topDemand.Bottom);
                var extra=plate ? (RequiresReverse(a)?1:0)+(RequiresReverse(-b)?1:0):0;
                // 与初排共用各侧空间估计，计入侧视和俯视的轮廓、孔注层和投影间隙。
                if(LongPlate)
                {
                    var space=PlateSpace(frontDemand,topDemand,sideDemand,sideRight,!sideRight);
                    scale=Math.Min((width-space.X)/(w+Length(Axis)),(height-space.Y)/(h+Length(Axis)));
                }
                var readable=LongPlate && scale>0 && Math.Max(w,h)*scale>=
                    new LayoutDemand(0,mouths.Length,steps:0,faces:FaceCount).Target.Readable;
                return new {i,a,b,extra,crowded,readable,Work=WorkUp==b,Mount=MountNormal==-b,Foot=Base(b),
                    Shape=rotary ? Math.Abs(upright?b:a)==Math.Abs(Shaft) : w+StationTolerance>=h,
                    Feature=rotary ? (PinProfile ? PinHead==b : LargeEnd==(upright?b:-a)) : Support(-b)-Support(b)>StepContrast,
                    Direct=plate?direct[-a]+direct[b]:0,
                    Reverse=(PreferOpposite(-a)?1:0)+(PreferOpposite(b)?1:0),
                    Symmetry=Math.Abs(a)==Math.Abs(x)?symmetricX:symmetricY,
                    Datums=Math.Round(Support(-b)+Support(-a),3),tight,scale};
            }).ToArray();
            if(LongPlate) PoseComparison=string.Join("，",alternatives.Select(c=>
                $"{c.i*90}° 可用比例 {c.scale:F3}，相邻侧负荷 {c.crowded}，反向 {c.extra}"));
            var best=alternatives.OrderByDescending(c=>c.Work).ThenByDescending(c=>c.Mount)
                .ThenByDescending(c=>LongPlate && c.readable)
                .ThenByDescending(c=>LongPlate && c.Shape)
                .ThenByDescending(c=>Math.Abs(c.a)==SpringAxis).ThenByDescending(c=>!rotary && LongStock && Length(c.a)>Length(c.b))
                .ThenByDescending(c=>LongPlate?0:c.Foot)
                .ThenByDescending(c=>plate && Face==PairFace && c.b==PairUp)
                .ThenByDescending(c=>c.Direct).ThenBy(c=>c.extra).ThenByDescending(c=>LongPlate?c.scale:0).ThenBy(c=>c.crowded)
                .ThenByDescending(c=>c.Shape).ThenByDescending(c=>Face==PairFace && c.b==PairUp)
                .ThenByDescending(c=>PinProfile && c.Feature).ThenBy(c=>c.Reverse).ThenByDescending(c=>c.Feature).ThenByDescending(c=>c.Symmetry)
                .ThenByDescending(c=>c.Datums).ThenBy(c=>c.tight).ThenByDescending(c=>c.scale).ThenBy(c=>c.i).First();
            Right=best.a;
            Up=best.b;
            Turns=best.i;
            Reason=best.Work?"工作姿态":best.Mount?"安装底面":LongPlate?(best.Shape?"长板长边横放":"长板纵向净空较优"):best.Foot>0?"支承底面":PinProfile?(PinHead==0?"销端待核实":"销轴竖直"):
                upright?"短轴竖直":LongShaft && rotary?"长轴水平":rotary?"轴线水平":best.Symmetry?"长边与对称轴":"长边与标注空间";
        }

        internal string? Difference(double[]? matrix)
        {
            if(ViewAxis(matrix,2)!=Face) return MainFaceRule;
            return ViewAxis(matrix,0)==Right && ViewAxis(matrix,1)==Up ? null : MainRotationRule;
        }
    }
}
