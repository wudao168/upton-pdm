using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using System.Threading;
using System.Web.Script.Serialization;

namespace Upton.Pdm.SolidWorks.Drawing;

// 只存当前账号、当前输出文档的最近一批。未读到完整结果的项仍是待核实任务。
// 不保存或复用授权、COM 对象和模板，恢复时重新走正常预检。
internal sealed class DrawingBatchJournal : IDisposable
{
    internal sealed class Entry
    {
        public DrawingToolInput Input { get; set; }
        public string Status { get; set; }
        public string Output { get; set; }
        public string SkipReason { get; set; }
        public string SourceVersion { get; set; }
        public string OutputVersion { get; set; }
        public string VerifiedSource { get; set; }
        public string VerifiedConfiguration { get; set; }
        public Dictionary<string,string> Components { get; set; }
        internal bool CanContinue => !Input.NeedsChoice && DrawingToolEvent.CanContinueGeneration(Status,SkipReason);
        internal void Reset()
        {
            Status=Output=SourceVersion=OutputVersion=VerifiedSource=VerifiedConfiguration=SkipReason=null;
            Components=null;
        }
        internal void Accept(Entry result)
        {
            Status=result.Status;
            Output=result.Output;
            SourceVersion=result.SourceVersion;
            OutputVersion=result.OutputVersion;
            VerifiedSource=result.VerifiedSource;
            VerifiedConfiguration=result.VerifiedConfiguration;
            SkipReason=result.SkipReason;
            Components=result.Components;
        }
    }

    private readonly string file;
    private readonly JavaScriptSerializer json=new();
    private Dictionary<string,Entry> rowsByPath;
    private FileStream lease;
    private readonly (long Length,DateTime Time) snapshot;
    private (long,DateTime) Identity()
    {
        var info=new FileInfo(file);
        return info.Exists ? (info.Length,info.LastWriteTimeUtc) : (-1L,DateTime.MinValue);
    }
    internal Entry[] Rows { get; private set; } = Array.Empty<Entry>();
    internal string Document { get; }
    internal string Scope { get; }
    internal string Key => file;
    internal static bool Same(DrawingToolInput a,DrawingToolInput b) =>
        string.Equals(a.Path,b.Path,StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Configuration??"",b.Configuration??"",StringComparison.OrdinalIgnoreCase) &&
        (a.ConfigurationChoices??Array.Empty<string>()).SequenceEqual(b.ConfigurationChoices??Array.Empty<string>(),StringComparer.OrdinalIgnoreCase);

    internal DrawingBatchJournal(string path,string scope)
    {
        Document=path;
        Scope=scope;
        using var hash=System.Security.Cryptography.SHA256.Create();
        var key=BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(scope+"\0"+path.ToUpperInvariant()))).Replace("-","");
        file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "UPLM","DrawingTool","Batches",key+".jsonl");
        snapshot=Identity();
        if(snapshot.Length<0) return;
        using var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var reader=new StreamReader(stream,Encoding.UTF8);
        var rows=json.Deserialize<Entry[]>(reader.ReadLine()??"");
        if(rows==null || rows.Any(r=>r?.Input?.Path==null || !Path.IsPathRooted(r.Input.Path) ||
            !DrawingToolProtocol.IsSource(r.Input.Path)) ||
            rows.Select(r=>Path.GetFullPath(r.Input.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=rows.Length) return;
        var index=rows.ToDictionary(r=>r.Input.Path,StringComparer.OrdinalIgnoreCase);
        while(reader.ReadLine() is string line)
        {
            try
            {
                var r=json.Deserialize<Entry>(line);
                if(r?.Input?.Path==null || !index.TryGetValue(r.Input.Path,out var match) || !Same(match.Input,r.Input)) break;
                match.Accept(r);
            }
            catch(Exception e) when(e is ArgumentException or InvalidOperationException)
            {
                PluginDiagnosticLog.Record("出图任务尾记录未写完",e.ToString());
                break;
            }
        }
        Rows=rows;
    }

    internal void Begin(DrawingToolInput[] files,bool resume)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file));
        try { lease=new FileStream(file+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None); }
        catch(IOException) { throw new DrawingToolException("该文档的出图任务正在运行或记录被占用，请稍后重试。"); }
        if(Identity()!=snapshot)
            throw new DrawingToolException("另一窗口更新了本批任务，请重新核对待生成清单。");
        if(resume)
        {
            var requested=files.ToDictionary(f=>f.Path,StringComparer.OrdinalIgnoreCase);
            foreach(var row in Rows)
                if(row.CanContinue && requested.TryGetValue(row.Input.Path,out var input) && Same(input,row.Input))
                {
                    row.Reset();
                    requested.Remove(input.Path);
                }
            if(requested.Count!=0) throw new DrawingToolException("出图任务已变化，请重新选择图档。");
        }
        else Rows=files.Select(i=>new Entry { Input=i }).ToArray();
        var temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,json.Serialize(Rows)+"\n",Encoding.UTF8);
            if(File.Exists(file)) File.Replace(temp,file,null);
            else File.Move(temp,file);
            rowsByPath=Rows.ToDictionary(row=>row.Input.Path,StringComparer.OrdinalIgnoreCase);
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }

    internal static string Stamp(long length,long time)=>length+"|"+time;

    internal static string Version(string path,CancellationToken stop)
    {
        try
        {
            var data=new FileInfo(path);
            if(!data.Exists || data.Length==0) return null;
            var stamp=Stamp(data.Length,data.LastWriteTimeUtc.Ticks);
            // 能排除写入和替换时只读一遍。正在共享写入的图档仍须比对两次读数和文件身份。
            stop.ThrowIfCancellationRequested();
            string digest;
            try { digest=ArchiveFileFingerprint.ReadProtected(path,stop); }
            catch(IOException) { digest=ArchiveFileFingerprint.Read(path,stop); }
            data.Refresh();
            return data.Exists && Stamp(data.Length,data.LastWriteTimeUtc.Ticks)==stamp ? stamp+"|"+digest : null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            PluginDiagnosticLog.Record("续做文件版本",e.ToString());
            return null;
        }
    }

    internal void Record(DrawingToolInput input,DrawingToolEvent result)
    {
        var row=new Entry {Input=input,Status=result.Status,Output=result.Output,SkipReason=result.SkipReason,
            SourceVersion=result.SourceVersion,OutputVersion=result.OutputVersion,VerifiedSource=result.VerifiedSource,
            VerifiedConfiguration=result.VerifiedConfiguration,Components=result.Components};
        rowsByPath[input.Path].Accept(row);
        try
        {
            if(result.SkipReason=="excluded") row.SourceVersion=Version(input.Path,CancellationToken.None);
            File.AppendAllText(file,json.Serialize(row)+"\n",Encoding.UTF8);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PluginDiagnosticLog.Record("出图任务续做记录",error.ToString());
            result.Message+=" 未能记录本件进度，恢复前请核对输出文件。";
        }
    }
    public void Dispose() => lease?.Dispose();
}
