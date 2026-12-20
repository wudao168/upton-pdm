#nullable enable
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
namespace Upton.Pdm.SolidWorks.Drawing;

internal static partial class DrawingAnnotationRules
{
    internal static bool IsGroupMark(string? value)=>Regex.IsMatch(value??"", @"^K[1-9]\d*$");
    internal static string GroupDiameter(double diameter,string model)
    {
        var tap=Regex.Match(model,@"\bM\s*(\d+(?:[.,]\d+)?)",RegexOptions.IgnoreCase);
        return tap.Success && !model.StartsWith("swCounter",StringComparison.Ordinal)?"M"+tap.Groups[1].Value.Replace(',','.'):"D"+Math.Round(diameter/StationTolerance);
    }
    internal static bool GroupDescription(string text,int count)=>HoleCountMatches(text,count) &&
        !text.Contains("待核对") && Regex.IsMatch(NoteText(text),@"[⌀Φφ∅]|[Mm]\s*\d");
    internal static int GroupOrder(string text)=>IsSingleWallText(text)?2:text.Contains("通孔")?0:1;
    internal static bool NeedsRimMarks(int count,int otherCount,double rim,double otherRim,double scale)=>
        count>1 && otherCount>1 && rim>0 && otherRim>0 && scale>0 &&
        Math.Abs(rim-otherRim)*scale<=StationTolerance;
    internal static bool DifferentGroup(string a,string b,string first,string second,bool sameFace)
    {
        string Spec(string t)=>Regex.Replace(Regex.Replace(NoteText(t),@"^\s*\d+\s*[-×xX*]",""),@"\s+","").Replace('x','×');
        return !sameFace || a!=b || Spec(first)!=Spec(second);
    }

    internal static IEnumerable<(double X,double Y)> GroupPositions(
        double x,double y,double radius,double width,double height,bool lower,bool native)
    {
        double dx=radius+width*.63,dy=radius+height*.24;
        if(lower) yield return(x+(native?dx:-dx),y+dy+height*.5);
        foreach(var sign in new[]{-1,1})
        {
            yield return(x+dx,y+sign*dy+(sign>0?height*.5:0));
            yield return(x-dx,y+sign*dy+(sign>0?height*.5:0));
        }
    }
}
