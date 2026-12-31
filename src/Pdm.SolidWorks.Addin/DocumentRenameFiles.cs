#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Upton.Pdm.SolidWorks;

// No live document is ever written through its file handle. The caller must release
// the clean windows first. Originals stay in the recovery directory until reopen succeeds.
internal sealed class DocumentRenameFiles
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly DocumentRenamePlan plan;
    private readonly Dictionary<string, string> originals = new(Paths);
    private readonly Dictionary<string, string> hashes = new(Paths);
    private readonly Dictionary<string, string> written = new(Paths);
    private readonly Dictionary<string, string> moved = new(Paths);
    private readonly List<string> scratch = new();
    private readonly Func<string, string> fingerprint;
    internal string Recovery { get; }
    internal bool Changed => moved.Count != 0 || written.Count != 0;

    internal DocumentRenameFiles(DocumentRenamePlan plan, string recovery, Func<string, string> fingerprint)
    {
        this.plan = plan;
        this.fingerprint = fingerprint;
        Recovery = recovery;
    }

    internal void Prepare()
    {
        Directory.CreateDirectory(Recovery);
        foreach (var source in plan.Observed)
        {
            var hash = hashes[source] = fingerprint(source);
            if (!plan.Writes.Contains(source)) continue;
            var backup = Path.Combine(Recovery, originals.Count.ToString("D5") + Path.GetExtension(source));
            File.Copy(source, backup, false);
            originals.Add(source, backup);
            RequireHash(backup, hash);
        }
        var journal = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        File.WriteAllText(Path.Combine(Recovery, "rename.json"), journal.Serialize(new
        {
            originals, hashes, plan.Moves, plan.Copies, plan.Replacements
        }));
    }

    private void RequireHash(string path, string expected)
    {
        if (!File.Exists(path) || fingerprint(path) != expected)
            throw new InvalidOperationException("图档内容已变化，为避免覆盖已停止操作：" + path);
    }

    internal void Apply(Action<string> verifyCopy, Action<string, string, string> replace, Action<string, string> verifyOwner)
    {
        foreach (var entry in hashes) RequireHash(entry.Key, entry.Value);
        foreach (var entry in plan.Copies)
        {
            // File.Copy on NTFS also copies the original PLM identity stream.
            var staged = TemporaryPath(entry.Value);
            using (var input = new FileStream(entry.Key, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                scratch.Add(staged);
                input.CopyTo(output);
                output.Flush(true);
            }
            RequireHash(staged, hashes[entry.Key]);
            File.Move(staged, entry.Value);
            written.Add(entry.Value, hashes[entry.Key]);
            verifyCopy(entry.Value);
        }
        foreach (var entry in plan.Moves)
        {
            File.Move(entry.Key, entry.Value);
            moved.Add(entry.Key, entry.Value);
            RequireHash(entry.Value, hashes[entry.Key]);
        }
        foreach (var owner in plan.Replacements)
        {
            var path = plan.FinalPath(owner.Key);
            var staged = TemporaryPath(path);
            File.Copy(path, staged, false);
            scratch.Add(staged);
            RequireHash(staged, hashes[owner.Key]);
            foreach (var change in owner.Value) replace(staged, change.Key, change.Value);
            verifyOwner(owner.Key, staged);
            var hash = fingerprint(staged);
            RequireHash(path, hashes[owner.Key]);
            // Atomic swap also retains the exact displaced bytes for a final concurrency check.
            Swap(staged, path, hash, hashes[owner.Key], true);
            RequireHash(path, hash);
        }

        foreach (var path in plan.Observed)
        {
            var current = plan.FinalPath(path);
            RequireHash(current, written.TryGetValue(current, out var hash) ? hash : hashes[path]);
            verifyOwner(path, current);
            if (!plan.Copies.TryGetValue(path, out var copy)) continue;
            RequireHash(copy, hashes[path]);
            verifyOwner(path, copy);
            verifyCopy(copy);
        }
    }

    private static string TemporaryPath(string path) => Path.Combine(Path.GetDirectoryName(path),
        "~$uplm-" + Guid.NewGuid().ToString("N") + Path.GetExtension(path));

    private void Swap(string staged, string path, string next, string expected, bool applying)
    {
        var displaced = TemporaryPath(path);
        File.Replace(staged, path, displaced);
        if (applying) written.Add(path, next);
        if (fingerprint(displaced) != expected)
        {
            // The writer won the race between RequireHash and Replace. Restore its
            // actual file, retaining any further concurrent edit under a unique name.
            RequireHash(path, next);
            var conflict = TemporaryPath(path);
            File.Replace(displaced, path, conflict);
            if (applying) written.Remove(path);
            if (fingerprint(conflict) == next) scratch.Add(conflict);
            else throw new InvalidOperationException("图档多次发生并发修改，另一份修改保留在 " + conflict);
            throw new InvalidOperationException("引用图档在替换时发生变化，已保留其他操作的修改：" + path);
        }
        scratch.Add(displaced);
    }

    internal void Restore()
    {
        // Never roll back onto a different writer's version, even during a failed retry.
        foreach (var file in written) RequireHash(file.Key, file.Value);
        foreach (var entry in moved)
        {
            if (File.Exists(entry.Key) || Directory.Exists(entry.Key)) throw new IOException("原文件名已被占用：" + entry.Key);
            if (!written.ContainsKey(entry.Value)) RequireHash(entry.Value, hashes[entry.Key]);
        }
        foreach (var entry in originals)
        {
            var path = moved.TryGetValue(entry.Key, out var next) ? next : entry.Key;
            if (!written.TryGetValue(path, out var hash)) continue;
            var staged = TemporaryPath(path);
            File.Copy(entry.Value, staged, false);
            scratch.Add(staged);
            RequireHash(staged, hashes[entry.Key]);
            RequireHash(path, hash);
            Swap(staged, path, hashes[entry.Key], hash, false);
        }
        foreach (var entry in moved) File.Move(entry.Value, entry.Key);
        foreach (var path in originals.Keys.Where(p => moved.ContainsKey(p) || written.ContainsKey(p)))
            RequireHash(path, hashes[path]);
        foreach (var path in plan.Copies.Values.Where(written.ContainsKey))
        {
            RequireHash(path, written[path]);
            var retired = TemporaryPath(path);
            File.Move(path, retired);
            try { RequireHash(retired, written[path]); }
            catch
            {
                if (!File.Exists(path)) File.Move(retired, path);
                else throw new InvalidOperationException("另存副本在恢复时被修改，已将其保留在 " + retired);
                throw;
            }
            scratch.Add(retired);
        }
    }

    internal void Cleanup(bool keepBackup)
    {
        foreach (var path in scratch.Where(File.Exists)) File.Delete(path);
        if (keepBackup || !Directory.Exists(Recovery)) return;
        foreach (var backup in originals.Values.Where(File.Exists)) File.Delete(backup);
        File.Delete(Path.Combine(Recovery, "rename.json"));
        Directory.Delete(Recovery, false);
    }
}
