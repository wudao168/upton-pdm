using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal static readonly string[] HandFields={"左右件","左右属性","零件左右"};
    internal static string HandLabel(string value) => (value??"").Trim().ToUpperInvariant() switch
    {
        "左" or "左件" or "左侧" or "L" or "LH" or "LEFT"=>"左件",
        "右" or "右件" or "右侧" or "R" or "RH" or "RIGHT"=>"右件",
        _=>""
    };

    // 螺纹旋向与零件左右属性无关。未明确的旋向不能从观察方向或镜像关系推算。
    internal static bool ThreadHandMatches(string design,string actual,bool? rightHanded=null)
    {
        bool Left(string s)=>Regex.IsMatch(s??"",@"左旋|(?<![a-z])LH(?![a-z])",RegexOptions.IgnoreCase);
        bool Right(string s)=>Regex.IsMatch(s??"",@"右旋|(?<![a-z])RH(?![a-z])",RegexOptions.IgnoreCase);
        var left=Left(design) || rightHanded==false;
        var right=Right(design) || rightHanded==true;
        if(left && right) return false;
        if(left) return Left(actual) && !Right(actual);
        if(right) return !Left(actual);
        return !(Left(actual) && Right(actual));
    }

    internal sealed partial class MainOrientation
    {
#nullable enable annotations
        internal DrawingMirrorBatch.Part? PairPart = null;
#nullable restore annotations
        internal int PairFace = 0, PairUp = 0, PairAxis = 0;
        internal double PairScale = 0;
        internal (int Axis,int Normal,double Level)[] PairSteps(double[] center)=>steps
            .Where(s=>Math.Abs(s.Normal) is >=1 and <=3)
            .Select(s=>(s.Axis,s.Normal,s.Level*StationTolerance-center[Math.Abs(s.Normal)-1])).ToArray();
        internal double[] PairSpan()=>span.ToArray();
        internal DrawingMirrorBatch.Port[] PairPorts()=>holes.Select(h=>new DrawingMirrorBatch.Port
        {
            Face=h.Face, P=h.Center, Recess=h.Recess, Special=h.Special, Depth=h.Depth, Requirement=h.Requirement
        }).ToArray();
        internal int PairDetail(int direction)=>PairAxis==0 || Math.Abs(direction)!=PairAxis?0:
            holes.Count(h=>Math.Sign(direction)*h.Center[PairAxis-1]>StationTolerance);
    }
}

// MR01～16 仅在本次选取的图档间传递值。不会从配对属性或派生来源打开文件或扩展任务列表。
internal sealed partial class DrawingMirrorBatch
{
    internal sealed class Port
    {
        internal int Face;
        internal double[] P = Array.Empty<double>();
        internal bool Recess,Special;
        internal double Depth;
        internal string Requirement="";
    }
    internal sealed class Part
    {
        internal string Path="",Config="",MirrorSource="",Group="",Hand="",Issue="";
        internal int FaceCount = 0, Front = 0, Up = 0, Axis = 0;
        internal double Width = 0, Height = 0, Scale = 0;
        internal long Length = 0, Stamp = 0;
        internal bool Single = false, Stable = false;
        internal double[] Size = Array.Empty<double>();
        internal Port[] Ports = Array.Empty<Port>();
        internal (int Axis,int Normal,double Level)[] Steps = Array.Empty<(int, int, double)>();
        internal int[] Projections=Array.Empty<int>();
        internal string Peer="",PeerPath="";
        internal int[] Layout=Array.Empty<int>(),WantedLayout=Array.Empty<int>();
        internal double PeerWidth = 0, PeerHeight = 0, PeerScale = 0;
        internal int WantedFace = 0, WantedUp = 0;
        internal int[] WantedViews=Array.Empty<int>();
    }
}
