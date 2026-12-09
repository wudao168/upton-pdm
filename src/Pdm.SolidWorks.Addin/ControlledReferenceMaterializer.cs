using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace Upton.Pdm.SolidWorks;

// Only downloaded/working copies are rewritten. Archived bytes and their version
// hashes remain immutable; the separately verified local hash is not a new version.
internal static class ControlledReferenceMaterializer
{
    internal static bool Matches(string path, ControlledOpenFileDto file)
        => TryReadVerifiedCopyHash(path, file, out _);

    internal static bool TryReadVerifiedCopyHash(string path, ControlledOpenFileDto file, out string hash)
    {
        hash = null;
        if (!File.Exists(path)) return false;
        hash = ArchiveFileFingerprint.Read(path);
        return MatchesHash(path, file, hash);
    }

    private static bool MatchesHash(string path, ControlledOpenFileDto file, string hash)
    {
        if (ControlledWorkingCopyScope.Matches(path, file, hash)) return true;
        if (file.NativeIsolation != null)
            return string.Equals(hash, file.NativeIsolation.Sha256, StringComparison.OrdinalIgnoreCase)
                || PdmDocumentIdentityStore.TryReadLocalMetadata(path, out var isolated)
                    && isolated.DocumentId == file.DocumentId && isolated.VersionId == file.VersionId
                    && isolated.NativeIsolationSnapshotId == file.NativeIsolation.ReferenceSnapshotId
                    && PdmDocumentIdentityStore.MatchesResolvedVersion(path, file.VersionId, file.Sha256, hash);
        if (file.IsNativeIsolated)
            return string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase)
                || PdmDocumentIdentityStore.TryReadLocalMetadata(path, out var independent)
                    && independent.DocumentId == file.DocumentId && independent.NativeIsolationSnapshotId == file.VersionId
                    && PdmDocumentIdentityStore.MatchesResolvedVersion(path, file.VersionId, file.Sha256, hash);
        return string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase)
            || PdmDocumentIdentityStore.TryReadLocalMetadata(path, out var metadata)
                && metadata.DocumentId == file.DocumentId
                && PdmDocumentIdentityStore.MatchesResolvedVersion(path, file.VersionId, file.Sha256, hash);
    }

    internal static string ReadVerifiedCopyHash(string path, ControlledOpenFileDto file)
    {
        var hash = ArchiveFileFingerprint.Read(path);
        if (!MatchesHash(path, file, hash)) throw new IOException("服务器版本副本校验失败，未恢复工作文件。");
        return hash;
    }

    internal static void Prepare(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest) =>
        PrepareCore(app, rootPath, manifest, false);

    internal static void PrepareWorkingCopyBeforeOpen(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest)
    {
        using var retained = new ControlledWorkingCopyScope(rootPath, manifest);
        using var search = new ControlledReferenceSearchScope(app, rootPath, manifest);
        Prepare(app, rootPath, manifest);
    }

    internal static void PrepareEditable(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest) =>
        PrepareCore(app, rootPath, manifest, true);

    internal static void PrepareDrawingOnly(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest) =>
        PrepareCore(app, rootPath, manifest, false, rootPath);

    internal static void PrepareEditableDrawingOnly(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest) =>
        PrepareCore(app, rootPath, manifest, true, rootPath);

    private static void PrepareCore(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest, bool preserveRecognizedEdits,
        string onlyOwner = null)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var reused = 0;
        try
        {
        var loaded = ControlledOpenBoundary.RequireLoadedSources(app, rootPath, manifest);
        manifest.CompletedReferencePrepasses.Clear();
        manifest.VerifiedNativePreloads.Clear();
        var directory = Path.GetDirectoryName(Path.GetFullPath(rootPath));
        var files = manifest.Files.ToDictionary(file => file.FileName, StringComparer.OrdinalIgnoreCase);
        var preparationKey = ReferencePreparationKey(directory, manifest);
        var omittedByOwner = (manifest.ReferenceIssues ?? new List<OpenReferenceIssueDto>())
            .Select(issue => (issue.OwnerDocumentId, Source: ArchiveMissingReferencePolicy.OmittedAuxiliarySource(issue.Reason)))
            .Where(issue => issue.OwnerDocumentId.HasValue && issue.Source != null)
            .ToLookup(issue => issue.OwnerDocumentId.Value, issue => issue.Source);
        var referenceDirectories = new Lazy<string[]>(() => manifest.Files
            .Select(file => Path.GetDirectoryName(ManifestPath(directory, file)))
            .Concat(manifest.RetainedLocalReferences.Values.SelectMany(record => record.Paths).Select(Path.GetDirectoryName))
            .Concat(new[] { directory })
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        foreach (var file in manifest.Files)
        {
            var owner = LocalPath(directory, file);
            if (onlyOwner != null && !string.Equals(owner, onlyOwner, StringComparison.OrdinalIgnoreCase)) continue;
            if (loaded.Contains(owner)) continue;
            if (!TryReadVerifiedCopyHash(owner, file, out var verifiedHash))
            {
                if (preserveRecognizedEdits && PdmDocumentIdentityStore.TryReadLocalMetadata(owner, out var edited)
                    && edited.DocumentId == file.DocumentId && edited.ProjectId == manifest.ProjectId && edited.VersionId.HasValue)
                {
                    PluginDiagnosticLog.Record("本地修改保留", "[F11] 编辑工作副本及原基准版本已保留，跳过引用改写：" + file.FileName);
                    continue;
                }
                var message = "受控副本存在未核对的本地修改，已保留文件，未重定位引用：" + file.FileName;
                if (DocumentRuleGate.ShouldBlock("F11", message)) throw new IOException(message);
                // Disabling the gate must not overwrite an unverified local edit.
                // Let the native open and its loaded-path validation determine usability.
                continue;
            }
            if (!IsNative(owner)) continue;
            if (ControlledWorkingCopyScope.Contains(owner, file))
                continue; // A verified saved edit must never be rewritten as a cache projection.
            // No native call or file write occurs between the verified read and
            // this metadata check. Reuse its stable, double-read fingerprint;
            // rewriting references below still obtains a fresh before/after hash.
            if (HasPreparedReferencesForHash(owner, file, manifest.ProjectId, preparationKey, verifiedHash))
            { reused++; continue; }
            var omittedPaths = new HashSet<string>(omittedByOwner[file.DocumentId], StringComparer.OrdinalIgnoreCase);
            var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var isolatedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unresolvedSourceRecord = false;
            var allDirectPathsKnown = true;
            try
            {
                var dependencyTimer = System.Diagnostics.Stopwatch.StartNew();
                var values = app.GetDocumentDependencies2(owner, false, false, false) as Array;
                if (dependencyTimer.ElapsedMilliseconds >= 250)
                    PluginDiagnosticLog.Record("引用读取耗时", file.FileName + "；耗时=" + dependencyTimer.ElapsedMilliseconds + "毫秒");
                if (values == null)
                {
                    PluginDiagnosticLog.Record("引用重定位", file.FileName + "：旧引用清单未完整读取，将按受控搜索目录原生打开。");
                    continue;
                }
                if (values.Length % 2 != 0) throw new IOException("原生引用清单格式不完整。");
                for (var index = 1; index < values.Length; index += 2)
                {
                    foreach (var native in (Convert.ToString(values.GetValue(index)) ?? "").Split('|'))
                    {
                        var omittedSource = omittedPaths.Contains(native);
                        var fileName = Path.GetFileName(native);
                        var hasControlledTarget = files.TryGetValue(fileName, out var target);
                        if (omittedSource || !hasControlledTarget)
                        {
                            if (!string.IsNullOrWhiteSpace(native)) allDirectPathsKnown = false;
                            var linkedResource = IsLinkedResource(native);
                            if (linkedResource) unresolvedSourceRecord = true;
                            if (omittedSource && ControlledReferenceSearchScope.CanRedirectOmittedStep(app, manifest, native)) continue;
                            if (omittedSource && linkedResource && !hasControlledTarget && !File.Exists(native)
                                && !referenceDirectories.Value.Any(folder => File.Exists(Path.Combine(folder, fileName))))
                            {
                                PluginDiagnosticLog.Record("受控引用提醒", file.FileName + "：包外辅助引用的原路径及工作区同名资源均不可用，保留原引用继续打开：" + native);
                                continue;
                            }
                            if (omittedSource || linkedResource && (File.Exists(native)
                                || File.Exists(Path.Combine(directory, fileName))))
                            {
                                // Redirect only the verified cache projection. Never copy unrelated
                                // bytes or update an equation/table from the source workstation.
                                var omitted = Path.Combine(directory, ".uplm-omitted", file.DocumentId.ToString("N")
                                    + "-" + index + Path.GetExtension(native));
                                if (File.Exists(omitted))
                                    throw new IOException("未纳入存档的资源在隔离位置已有文件，不能采用其内容。");
                                replacements[native] = omitted;
                                isolatedResources.Add(native);
                            }
                            continue;
                        }
                        var destination = LocalPath(directory, target);
                        if (!string.Equals(native, destination, StringComparison.OrdinalIgnoreCase)) replacements[native] = destination;
                    }
                }
            }
            catch (Exception error)
            {
                throw new IOException("无法核对原生引用来源，未继续打开图档，请稍后重试并查看诊断日志：" + file.FileName, error);
            }
            if (replacements.Count == 0)
            {
                if (!unresolvedSourceRecord) manifest.CompletedReferencePrepasses.Add(owner, allDirectPathsKnown);
                continue;
            }
            var before = ArchiveFileFingerprint.Read(owner);
            if (!MatchesHash(owner, file, before))
                throw new IOException("准备引用定位期间图档内容发生变化，已保留当前文件，未继续打开：" + file.FileName);
            PdmDocumentIdentityStore.TryReadLocalMetadata(owner, out var baseline);
            var unchanged = baseline?.VersionId != null && baseline.DocumentId == file.DocumentId
                && (string.Equals(before, baseline.Sha256, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(before, baseline.ResolvedReferenceSha256, StringComparison.OrdinalIgnoreCase));
            var attributes = File.GetAttributes(owner);
            var backup = Path.Combine(Path.GetDirectoryName(owner), ".ref-" + Guid.NewGuid().ToString("N") + ".bak");
            CopyVerifiedBackup(owner, backup, before);
            // SOLIDWORKS can report a successful native replacement but retain a
            // saved path. An existing old work copy can still win during open.
            var requiredSources = replacements.Where(pair => IsLinkedResource(pair.Key) || IsNative(pair.Key) && File.Exists(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var keepBackup = false;
            try
            {
                File.SetAttributes(owner, attributes & ~FileAttributes.ReadOnly);
                foreach (var pair in replacements)
                    if (!app.ReplaceReferencedDocument(owner, pair.Key, pair.Value))
                        throw new IOException("原生接口未完成引用替换：" + file.FileName + " → " + Path.GetFileName(pair.Value));
                if (requiredSources.Count > 0)
                {
                    var verified = app.GetDocumentDependencies2(owner, false, false, false) as Array;
                    if (verified == null || verified.Length % 2 != 0)
                        throw new IOException("引用来源的受控路径尚未核对完成：" + file.FileName);
                    var paths = Enumerable.Range(0, verified.Length / 2)
                        .SelectMany(index => (Convert.ToString(verified.GetValue(index * 2 + 1)) ?? string.Empty).Split('|')).ToArray();
                    if (paths.Any(path => IsLinkedResource(path) && files.TryGetValue(Path.GetFileName(path), out var target)
                            && !string.Equals(path, LocalPath(directory, target), StringComparison.OrdinalIgnoreCase))
                        || requiredSources.Any(pair => !MatchesReferencePath(paths, pair.Value))
                        || isolatedResources.Any(source => paths.Contains(source, StringComparer.OrdinalIgnoreCase)
                            || File.Exists(replacements[source])))
                        throw new IOException("引用替换后的实际路径尚未与受控清单一致：" + file.FileName);
                }
                if (unchanged && !PdmDocumentIdentityStore.TryRecordResolvedReferences(owner, baseline, ArchiveFileFingerprint.Read(owner)))
                    throw new IOException("引用已定位，但无法记录本地副本校验信息：" + file.FileName);
                if (!unresolvedSourceRecord) manifest.CompletedReferencePrepasses.Add(owner,
                    allDirectPathsKnown && requiredSources.Count == replacements.Count);
            }
            catch (Exception error)
            {
                // F14-F16: restore every partial rewrite before the native-open fallback.
                try
                {
                    // Native reference replacement can reapply read-only before
                    // returning false. Unchanged bytes need no write; a partial
                    // rewrite must be restored and verified before opening.
                    if (!string.Equals(before, ArchiveFileFingerprint.Read(owner), StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.Equals(before, ArchiveFileFingerprint.Read(backup), StringComparison.OrdinalIgnoreCase))
                            throw new IOException("引用恢复副本校验失败，未覆盖当前文件。");
                        File.SetAttributes(owner, File.GetAttributes(owner) & ~FileAttributes.ReadOnly);
                        File.Copy(backup, owner, true);
                        if (!string.Equals(before, ArchiveFileFingerprint.Read(owner), StringComparison.OrdinalIgnoreCase))
                            throw new IOException("引用恢复后的内容校验失败，未继续打开。");
                    }
                }
                catch (Exception recoveryError) when (recoveryError is IOException || recoveryError is UnauthorizedAccessException)
                {
                    keepBackup = true;
                    PluginDiagnosticLog.Record("引用恢复失败", file.FileName + "；原生定位：" + error + "；恢复：" + recoveryError);
                    throw new IOException("引用定位未完成，当前工作副本仍被占用或无法恢复，未继续打开：" + file.FileName
                        + "。完整恢复副本已保留：" + backup, new AggregateException(error, recoveryError));
                }
                if (isolatedResources.Count > 0)
                    throw new IOException("SolidWorks 未能隔离工作副本的包外资源，已恢复副本并保留原图档：" + file.FileName, error);
                if (requiredSources.Count > 0 && !ResolvesControlledSources(app, owner, requiredSources, files, directory))
                    throw new IOException("引用来源未能安全定位到PLM工作区，已恢复原副本，未加载原目录来源：" + file.FileName, error);
                if (requiredSources.Count > 0)
                {
                    var nativeTargets = requiredSources.Values.Where(path => NativeModelType(path) != 0
                        && !string.Equals(path, rootPath, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (nativeTargets.Length > 0)
                        manifest.VerifiedNativePreloads.Add(owner, new HashSet<string>(nativeTargets, StringComparer.OrdinalIgnoreCase));
                    PluginDiagnosticLog.Record("受控来源定位", file.FileName + "：替换结果未能确认，已恢复原副本并核对受控搜索结果；原有关联保留。");
                    continue;
                }
                PluginDiagnosticLog.Record("引用重定位", file.FileName + "：已恢复原始副本，将尝试原生打开并核对实际来源：" + error);
            }
            finally
            {
                File.SetAttributes(owner, attributes);
                if (!keepBackup) File.Delete(backup);
            }
        }
        // Preparation never opens or saves models. The user-requested open verifies actual sources.
        }
        finally
        {
            PluginDiagnosticLog.Record("引用准备耗时", Path.GetFileName(rootPath) + "；文件数=" + manifest.Files.Count
                + "；复用已核对引用=" + reused + "；耗时=" + elapsed.ElapsedMilliseconds + "毫秒");
        }
    }

    internal static void PreloadVerifiedNativeSources(ISldWorks app, string rootPath, ControlledOpenManifestDto manifest,
        Func<string, int, IModelDoc2> openReadOnly)
    {
        if (manifest.VerifiedNativePreloads.Count == 0) return;
        if (!ControlledOpenBoundary.IsActive) throw new InvalidOperationException("预加载引用须在PLM受控打开范围内进行。");
        var directory = Path.GetDirectoryName(Path.GetFullPath(rootPath));
        var files = manifest.Files.ToDictionary(file => ManifestPath(directory, file), StringComparer.OrdinalIgnoreCase);
        var pending = new HashSet<string>(manifest.VerifiedNativePreloads.Values.SelectMany(paths => paths), StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toolboxBrowser = new Lazy<string>(() => SolidWorksToolboxPaths.BrowserDirectory(app));
        var loadedPaths = ControlledOpenBoundary.RequireLoadedSources(app, rootPath, manifest);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var opened = 0;
        var reused = 0;
        foreach (var path in pending.OrderBy(NativeModelType).ThenBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray())
            Load(path);
        PluginDiagnosticLog.Record("引用预加载耗时", Path.GetFileName(rootPath) + "；原生打开=" + opened
            + "；复用已加载引用=" + reused + "；耗时=" + watch.ElapsedMilliseconds + "毫秒");

        void Load(string path)
        {
            if (!pending.Contains(path) || !visiting.Add(path)) return;
            if (manifest.VerifiedNativePreloads.TryGetValue(path, out var references))
                foreach (var reference in references) Load(reference);
            visiting.Remove(path);
            pending.Remove(path);

            var type = NativeModelType(path);
            if (type == 0 || !files.TryGetValue(path, out var file) || !Matches(path, file))
                throw new IOException("预加载引用未通过PLM工作副本校验，已停止打开：" + Path.GetFileName(path));
            if (loadedPaths.Contains(path)) { reused++; return; }
            var existingToolbox = loadedPaths.FirstOrDefault(actual => !file.IsRoot
                && string.Equals(Path.GetFileName(actual), file.FileName, StringComparison.OrdinalIgnoreCase)
                && SolidWorksToolboxPaths.IsBrowserPart(actual, toolboxBrowser.Value));
            if (existingToolbox != null)
            {
                PluginDiagnosticLog.Record("Toolbox引用提醒", "保留已打开的本机标准件，后续核对实际来源：" + existingToolbox);
                return;
            }

            var loaded = openReadOnly(path, type);
            opened++;
            if (loaded == null || !string.Equals(loaded.GetPathName(), path, StringComparison.OrdinalIgnoreCase)
                || !loaded.IsOpenedReadOnly() || !Matches(path, file))
                throw new IOException("SolidWorks预加载的引用与PLM清单不一致，已停止打开：" + file.FileName);
            loadedPaths = ControlledOpenBoundary.RequireLoadedSources(app, rootPath, manifest);
            PluginDiagnosticLog.Record("受控引用预加载", "已只读加载并核对PLM版本：" + path);
        }
    }

    private static int NativeModelType(string path)
    {
        switch (Path.GetExtension(path).ToUpperInvariant())
        {
            case ".SLDPRT": return (int)swDocumentTypes_e.swDocPART;
            case ".SLDASM": return (int)swDocumentTypes_e.swDocASSEMBLY;
            default: return 0;
        }
    }

    private static bool ResolvesControlledSources(ISldWorks app, string owner, IReadOnlyDictionary<string, string> replacements,
        IReadOnlyDictionary<string, ControlledOpenFileDto> files, string directory)
    {
        // Only the bounded native-open scope may use search resolution. A failed
        // ReplaceReferencedDocument is never sufficient evidence to load a source.
        if (!ControlledOpenBoundary.IsActive) return false;
        try
        {
            var values = app.GetDocumentDependencies2(owner, false, true, false) as Array;
            if (values == null || values.Length % 2 != 0) return false;
            var paths = Enumerable.Range(0, values.Length / 2)
                .SelectMany(index => (Convert.ToString(values.GetValue(index * 2 + 1)) ?? string.Empty).Split('|')).ToArray();
            foreach (var pair in replacements)
            {
                if (!files.TryGetValue(Path.GetFileName(pair.Value), out var file)
                    || !string.Equals(pair.Value, LocalPath(directory, file), StringComparison.OrdinalIgnoreCase)
                    || !Matches(pair.Value, file)
                    || !MatchesReferencePath(paths, pair.Value)) return false;
            }
            return true;
        }
        catch (Exception error)
        {
            PluginDiagnosticLog.Record("受控来源定位", owner + "：搜索结果未能确认，保留原拦截：" + error);
            return false;
        }
    }

    private static bool MatchesReferencePath(string[] paths, string expected) =>
        paths.Contains(expected, StringComparer.OrdinalIgnoreCase)
        && !paths.Any(path => string.Equals(Path.GetFileName(path), Path.GetFileName(expected), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, expected, StringComparison.OrdinalIgnoreCase));

    internal static bool IsLinkedResource(string path) => new[] { ".txt", ".xls", ".xlsx", ".xlsm", ".step", ".stp", ".iges", ".igs",
        ".x_t", ".x_b", ".sat", ".stl", ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".slddrt" }
        .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static string ReferencePreparationKey(string directory, ControlledOpenManifestDto manifest)
    {
        var map = "4|" + Path.GetFullPath(directory).TrimEnd('\\', '/').ToUpperInvariant() + "|" + manifest.ProjectId
            + "|" + string.Join("|", manifest.Files.OrderBy(file => file.FileName, StringComparer.OrdinalIgnoreCase)
                .Select(file => file.DocumentId + ":" + file.FileName.ToUpperInvariant() + ":" + (file.RelativePath ?? file.FileName).ToUpperInvariant()));
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(map))).Replace("-", "");
    }

    private static bool HasPreparedReferences(string path, ControlledOpenFileDto file, Guid projectId, string key) =>
        HasPreparedReferencesForHash(path, file, projectId, key, ArchiveFileFingerprint.Read(path));

    private static bool HasPreparedReferencesForHash(string path, ControlledOpenFileDto file, Guid projectId, string key, string verifiedHash) =>
        PdmDocumentIdentityStore.TryReadLocalMetadata(path, out var binding) && binding.DocumentId == file.DocumentId
        && binding.ProjectId == projectId && binding.VersionId == file.VersionId && binding.PreparedReferenceKey == key
        && string.Equals(binding.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)
        && (file.NativeIsolation != null ? binding.NativeIsolationSnapshotId == file.NativeIsolation.ReferenceSnapshotId
            : !file.IsNativeIsolated || binding.NativeIsolationSnapshotId == file.VersionId)
        && !string.IsNullOrWhiteSpace(binding.PreparedReferenceSha256)
        && string.Equals(binding.PreparedReferenceSha256, verifiedHash, StringComparison.OrdinalIgnoreCase);

    internal static void RememberVerifiedOpen(string rootPath, ControlledOpenManifestDto manifest, bool hasReferenceWarnings = false)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(rootPath));
        var key = ReferencePreparationKey(directory, manifest);
        foreach (var file in manifest.Files)
        {
            if (manifest.RetainedWorkingHashes.ContainsKey(file.DocumentId)) continue;
            var path = LocalPath(directory, file);
            if (!manifest.CompletedReferencePrepasses.TryGetValue(path, out var directlyVerified)
                || hasReferenceWarnings && !directlyVerified) continue;
            if (!TryReadVerifiedCopyHash(path, file, out var actual)
                || !PdmDocumentIdentityStore.TryReadLocalMetadata(path, out var binding)
                || binding.DocumentId != file.DocumentId || binding.ProjectId != manifest.ProjectId || binding.VersionId != file.VersionId) continue;
            if (!PdmDocumentIdentityStore.TryRecordReferencePreparation(path, binding, key, actual))
                PluginDiagnosticLog.Record("引用准备缓存", "本次打开已通过校验，复用记录稍后重试：" + file.FileName);
        }
    }

    private static void CopyVerifiedBackup(string owner, string backup, string expectedHash)
    {
        try
        {
            // Copy only the native document body. File.Copy also reads NTFS identity
            // streams, whose independent locks must not block a verified native read.
            using (var input = new FileStream(owner, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                input.CopyTo(output);
            if (!string.Equals(expectedHash, ArchiveFileFingerprint.Read(backup), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(expectedHash, ArchiveFileFingerprint.Read(owner), StringComparison.OrdinalIgnoreCase))
                throw new IOException("准备引用定位副本期间图档内容发生变化，未改写文件：" + Path.GetFileName(owner));
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            if (File.Exists(backup)) File.Delete(backup);
            throw new IOException("打开前无法准备引用定位副本，请等待文件保存或占用结束后重试；当前文件未改写："
                + Path.GetFileName(owner), error);
        }
    }
    private static bool IsNative(string path) => new[] { ".SLDASM", ".SLDPRT", ".SLDDRW" }
        .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static string ManifestPath(string directory, ControlledOpenFileDto file) =>
        ManagedCadPaths.Resolve(directory, file.RelativePath ?? file.FileName);

    internal static string LocalPath(string directory, ControlledOpenFileDto file)
    {
        var path = ManifestPath(directory, file);
        if (!File.Exists(path))
            throw new IOException("PLM受控清单中的文件尚未完整下载：" + file.FileName);
        return path;
    }

    internal static void CopyResolvedBinding(string source, string target) =>
        RecordCopiedReferences(source, target, workspaceCopy: false);

    internal static void CopyWorkspaceResolvedBinding(string source, string target) =>
        RecordCopiedReferences(source, target, workspaceCopy: true);

    private static void RecordCopiedReferences(string source, string target, bool workspaceCopy)
    {
        if (!PdmDocumentIdentityStore.TryReadLocalMetadata(source, out var baseline)
            || !baseline.VersionId.HasValue || string.IsNullOrWhiteSpace(baseline.ResolvedReferenceSha256)) return;
        var hash = ArchiveFileFingerprint.Read(target);
        if (!string.Equals(hash, baseline.ResolvedReferenceSha256, StringComparison.OrdinalIgnoreCase)) return;
        if (!PdmDocumentIdentityStore.TryWriteVersionBinding(target, baseline.DocumentId, baseline.ProjectId,
            baseline.VersionId.Value, baseline.Revision, baseline.Sha256, baseline.FileLength ?? new FileInfo(source).Length,
            workspaceCopy, hash, baseline.NativeIsolationSnapshotId ?? Guid.Empty))
            throw new IOException("工作副本引用校验记录未能保存：" + Path.GetFileName(target));
    }
}
