using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting.Messaging;

internal static partial class Program
{
    static void ArchiveDrawingBatchSourceScenario(string output)
    {
        var errors = new List<string>();
        foreach (var mode in new[] { "inserted", "nested", "subassembly-drawing", "unchecked", "other-copy", "same-name-same-bytes", "other-drawing-model", "ordinary-open",
            "unconfirmed-path", "other-session", "external-dependency", "unrelated-selected", "not-native-child", "unregistered-title",
            "missing-edit-record", "edited-other-copy", "registered-version", "other-project", "changed-after-preflight",
            "other-root-preflight-version", "root-changed-since-confirmation" })
        {
            try { CheckDrawingBatchSources(Path.GetFullPath(Path.Combine(output, mode)), mode); }
            catch (Exception error) { errors.Add(mode + ": " + error); }
        }
        if (errors.Count != 0) throw new InvalidOperationException(string.Join("\n", errors));
        RelocatedDrawingDiscoveryScenario(Path.Combine(output, "relocated-drawing-discovery"));
        SuppressedRelocatedDrawingScenario(Path.Combine(output, "suppressed-relocated-drawing"));
    }

    private static void RelocatedDrawingDiscoveryScenario(string work)
    {
        var current = Directory.CreateDirectory(Path.Combine(work, "current")).FullName;
        var previous = Directory.CreateDirectory(Path.Combine(work, "old")).FullName;
        var model = LinkedNode(current, "MODEL.SLDPRT", "Part");
        var modelPath = (string)Get(model, "FullPath");
        var previousModel = Path.Combine(previous, "MODEL.SLDPRT");
        File.Copy(modelPath, previousModel, true);
        var oldDrawing = LinkedNode(previous, "MODEL.SLDDRW", "Drawing");
        Set(oldDrawing, "DocumentId", null);
        var oldPath = (string)Get(oldDrawing, "FullPath");
        var selectedCopy = Path.Combine(current, "MODEL.SLDDRW");
        File.WriteAllText(selectedCopy, "current drawing with different contents");
        var oldHash = WorkingReuseHash(oldPath);
        var currentHash = WorkingReuseHash(selectedCopy);
        var children = (IList)Get(model, "Children");
        children.Add(oldDrawing);
        var appType = Type("PdmAddin").GetField("application", Flags).FieldType;
        var reference = Path.Combine(work, "unrelated", "MODEL.SLDPRT");
        var app = new Proxy(appType, call =>
        {
            if (call.MethodName == "GetType") return appType;
            if (call.MethodName == "GetOpenDocumentByName") return null;
            if (call.MethodName == "GetCurrentWorkingDirectory") return current;
            if (call.MethodName == "SetCurrentWorkingDirectory") return true;
            if (call.MethodName == "GetDocumentDependencies2") return new[] { "MODEL.SLDPRT", reference };
            throw new Exception("Unexpected native call: " + call.MethodName);
        }).GetTransparentProxy();
        var scanner = New("SolidWorksReferenceTreeScanner", app);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [previousModel] = modelPath };
        var nodeType = Type("CadTreeNode");
        var omittedModels = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(nodeType, nodeType));
        DiscardCall(scanner, "ReconcileRelocatedArchiveDrawings", model, aliases, omittedModels);
        if (!children.Contains(oldDrawing) || aliases.ContainsKey(oldPath))
            throw new Exception("A drawing of an unrelated same-name model displaced the discovered drawing.");

        reference = previousModel;
        scanner = New("SolidWorksReferenceTreeScanner", app);
        DiscardCall(scanner, "ReconcileRelocatedArchiveDrawings", model, aliases, omittedModels);
        if (children.Count != 1 || (string)Get(children[0], "FullPath") != selectedCopy || aliases[oldPath] != selectedCopy
            || oldHash == currentHash || WorkingReuseHash(oldPath) != oldHash || WorkingReuseHash(selectedCopy) != currentHash)
            throw new Exception("Archive did not prefer the independently verified current drawing while retaining both originals.");
        Console.WriteLine("PASS: 首存采用已核对关联的当前目录配套工程图，两份同名工程图内容均保留。");
    }

    private static void SuppressedRelocatedDrawingScenario(string work)
    {
        var current = Directory.CreateDirectory(Path.Combine(work, "current")).FullName;
        var previous = Directory.CreateDirectory(Path.Combine(work, "old")).FullName;
        var root = LinkedNode(current, "ROOT.SLDASM", "Assembly");
        var rootChildren = (IList)Get(root, "Children");
        var model = LinkedNode(previous, "CLAMP.SLDPRT", "Part");
        var oldModelPath = (string)Get(model, "FullPath");
        var oldDrawing = LinkedNode(previous, "CLAMP.SLDDRW", "Drawing");
        var oldDrawingPath = (string)Get(oldDrawing, "FullPath");
        Set(model, "DocumentId", null);
        Set(model, "SourceReferencePath", oldModelPath);
        Set(model, "Status", Enum.Parse(Type("CadReferenceStatus"), "Suppressed"));
        Set(model, "IsSuppressed", true);
        Set(oldDrawing, "DocumentId", null);
        ((IList)Get(model, "Children")).Add(oldDrawing);
        rootChildren.Add(model);
        var localModel = Path.Combine(current, "CLAMP.SLDPRT");
        var localDrawing = Path.Combine(current, "CLAMP.SLDDRW");
        File.WriteAllText(localModel, "current model with different bytes");
        File.WriteAllText(localDrawing, "current native drawing package");
        var appType = Type("PdmAddin").GetField("application", Flags).FieldType;
        var app = new Proxy(appType, call =>
        {
            switch (call.MethodName)
            {
                case "GetType": return appType;
                case "GetRunningCommandInfo":
                    call.Args[0] = 0; call.Args[1] = string.Empty; call.Args[2] = false; return true;
                case "GetDocuments":
                case "GetOpenDocumentByName": return null;
                case "GetCurrentWorkingDirectory": return current;
                case "SetCurrentWorkingDirectory": return true;
                case "GetDocumentDependencies2": return new[] { "CLAMP.SLDPRT", oldModelPath };
                default: throw new InvalidOperationException("Unexpected native call: " + call.MethodName);
            }
        }).GetTransparentProxy();
        var addin = New("PdmAddin");
        SetField(addin, "application", app);
        var aliases = (IDictionary)DiscardCall(addin, "ResolveArchiveFileLocations", root);
        var selected = ((IEnumerable)Type("PdmAddin").GetMethod("BuildBatchOperationItems", Flags).Invoke(null, new[] { root }))
            .Cast<object>().Select(item => (string)Get(Get(item, "Node"), "FullPath")).ToArray();
        var retainedDrawing = rootChildren.Cast<object>().Single(child => (string)Get(child, "FullPath") == localDrawing);
        if (!Equals(Get(model, "IsOutsideNativeFileScope"), true)
            || !Equals(Get(retainedDrawing, "StructureIndexPending"), true)
            || aliases.Contains(oldModelPath) || !Equals(aliases[oldDrawingPath], localDrawing)
            || !selected.Contains(localDrawing) || selected.Contains(oldDrawingPath) || selected.Contains(oldModelPath) || selected.Contains(localModel))
            throw new InvalidOperationException("Expected the verified local drawing without assuming a model version or including old source files.");
        Console.WriteLine("PASS: 未加载的同名压缩件只记录来源诊断，已核实的当前配图保留原视图和待补关联。");
    }

    static void CheckDrawingBatchSources(string work, string mode)
    {
        var folder = Directory.CreateDirectory(Path.Combine(work, "controlled")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(work, "another")).FullName;
        var root = LinkedNode(folder, "70002725.00.SLDASM", "Assembly");
        var sub = LinkedNode(folder, "70002725.F1.SLDASM", "Assembly");
        var drawing = LinkedNode(folder, "70002725.00.SLDDRW", "Drawing");
        var added = LinkedNode(folder, "70002725.QA-261121-R1.SLDPRT", "Part");
        if (mode != "registered-version") Set(added, "DocumentId", null);
        var nested = mode == "nested" || mode == "subassembly-drawing";
        var subDrawing = mode == "subassembly-drawing";
        string PathOf(object node) => (string)Get(node, "FullPath");
        var otherPart = Path.Combine(external, (string)Get(added, "FileName"));
        if (mode == "same-name-same-bytes") File.Copy(PathOf(added), otherPart, true);
        else File.WriteAllText(otherPart, "different model");
        var loadedPartPath = mode == "other-copy" || mode == "same-name-same-bytes" ? otherPart : PathOf(added);
        var project = Guid.NewGuid();
        var manifest = New("ControlledOpenManifestDto");
        Set(manifest, "ProjectId", project);
        Set(manifest, "RootDocumentId", Get(root, "DocumentId"));
        Set(manifest, "RootRelativePath", Get(root, "FileName"));
        var files = (IList)Activator.CreateInstance(Property(manifest, "Files").PropertyType);
        foreach (var original in new[] { root, sub, drawing })
        {
            var file = New("ControlledOpenFileDto");
            Set(file, "DocumentId", Get(original, "DocumentId")); Set(file, "VersionId", Guid.NewGuid());
            Set(file, "FileName", Get(original, "FileName")); Set(file, "RelativePath", Get(original, "FileName"));
            Set(file, "Sha256", WorkingReuseHash(PathOf(original))); Set(file, "FileLength", new FileInfo(PathOf(original)).Length);
            Set(file, "IsRoot", original == root);
            if (original == root) Set(manifest, "RootVersionId", Get(file, "VersionId"));
            files.Add(file);
        }
        Set(manifest, "Files", files);
        File.AppendAllText(PathOf(root), "\nadded an occurrence");
        if (nested) File.AppendAllText(PathOf(sub), "\nsubassembly contains new part");
        ((IList)Get(root, "Children")).Add(sub);
        if (mode != "unrelated-selected") ((IList)Get(nested ? sub : root, "Children")).Add(added);
        ((IList)Get(drawing, "ReferencedModels")).Add(subDrawing ? sub : root);

        var applicationType = Type("PdmAddin").GetField("application", Flags).FieldType;
        var interop = applicationType.Assembly;
        var modelType = interop.GetType("SolidWorks.Interop.sldworks.ModelDoc2", true);
        object[] occurrences = null, rootDirect = null, subDirect = null;
        var scans = 0;
        object Model(string fullPath, bool assembly, bool projectionRoot = false)
        {
            Func<IMethodCallMessage, object> dispatch = call =>
            {
                if (call.MethodName == "GetType" && (call.MethodBase as MethodInfo)?.ReturnType == typeof(Type)) return modelType;
                switch (call.MethodName)
                {
                    case "GetType": return assembly ? 2 : 1;
                    case "GetPathName": return fullPath;
                    case "GetTitle": return Path.GetFileName(fullPath);
                    case "GetDesignTable": case "GetEquationMgr": case "get_Extension": return null;
                    case "GetComponents":
                        if ((bool)call.Args[0]) return projectionRoot ? rootDirect : subDirect;
                        if (projectionRoot == subDrawing) throw new Exception("unexpected traversal");
                        scans++;
                        return subDrawing ? subDirect : occurrences;
                    default: throw new InvalidOperationException("unexpected native method " + call.MethodName);
                }
            };
            return assembly ? new AssemblyProxy(modelType, dispatch).GetTransparentProxy() : new Proxy(modelType, dispatch).GetTransparentProxy();
        }
        object Component(string path, object loaded)
        {
            return new Proxy(interop.GetType("SolidWorks.Interop.sldworks.Component2", true), call =>
            {
                switch (call.MethodName)
                {
                    case "get_Name2": return Path.GetFileNameWithoutExtension(path) + "-1";
                    case "GetPathName": return path;
                    case "GetModelDoc2": return loaded;
                    case "get_IsVirtual": case "IsSuppressed": return false;
                    default: throw new Exception(call.MethodName);
                }
            }).GetTransparentProxy();
        }
        var modelRoot = Model(mode == "other-drawing-model" ? Path.Combine(external, (string)Get(root, "FileName")) : PathOf(root), true, true);
        var nativeSub=Model(PathOf(sub),true);
        var nativeAdded=Model(loadedPartPath,false);
        var subOccurrence=Component(PathOf(sub),nativeSub);
        var addedOccurrence=Component(PathOf(added),nativeAdded);
        occurrences=new[]{subOccurrence,addedOccurrence};
        rootDirect = nested || mode == "not-native-child" ? new[] { subOccurrence } : occurrences;
        subDirect = nested ? new[] { addedOccurrence } : Array.Empty<object>();
        var view = new AssemblyProxy(interop.GetType("SolidWorks.Interop.sldworks.View", true), call =>
            call.MethodName == "get_ReferencedDocument" ? (subDrawing ? nativeSub : modelRoot) : throw new Exception(call.MethodName)).GetTransparentProxy();
        var modelDrawing = new SheetReferenceModelProxy(modelType, true, call =>
        {
            switch (call.MethodName)
            {
                case "GetType": return 3;
                case "GetPathName": return PathOf(drawing);
                case "GetDesignTable": case "GetEquationMgr": case "get_Extension": return null;
                case "GetViews": return new[] { new object[] { null, view } };
                default: throw new Exception(call.MethodName);
            }
        }).GetTransparentProxy();
        var application = new Proxy(applicationType, call => call.MethodName=="GetDocuments"?new[]{modelRoot,nativeSub,modelDrawing,nativeAdded}:
            throw new Exception("unexpected native application method " + call.MethodName)).GetTransparentProxy();
        var plugin = New("PdmAddin");
        SetField(plugin, "currentTree", root); SetField(plugin, "currentProjectId", project); SetField(plugin, "application", application);
        var nodes = new[] {root, sub, added, drawing};
        var selected = mode == "unchecked" ? new[] { root, sub, drawing } : nodes;
        var session=(Guid)Field(plugin,"checkoutSessionId");
        SetField(plugin,"authenticatedUsername","tester");
        foreach (var node in nodes)
        {
            Set(node,"CheckedOutBy","tester");
            Set(node,"CheckoutSessionId",mode=="other-session" && node==root ? Guid.NewGuid() : session);
            Set(node,"StoredVersionStateKnown",true);
            Set(node,"HasStoredVersion",node!=added || mode=="registered-version");
            Set(node,"WorkState",Enum.Parse(Type("CadWorkState"),"PendingCheckIn"));
            Set(node,"ConfirmedArchivePaths",new HashSet<string>(nodes.Where(n=>mode!="unconfirmed-path"||n!=added).Select(PathOf),StringComparer.OrdinalIgnoreCase));
            if(node!=added && (mode!="missing-edit-record" || node!=root)){
                var draft=New("LocalEditDraft");
                Set(draft,"DocumentId",Get(node,"DocumentId"));Set(draft,"ProjectId",project);Set(draft,"SessionId",session);
                Set(draft,"SourcePath",mode=="edited-other-copy" && node==root?Path.Combine(external,(string)Get(node,"FileName")):PathOf(node));
                ((IDictionary)Field(plugin,"localEdits"))[Get(node,"DocumentId")]=draft;
            }
        }
        if(mode=="external-dependency") Set(added,"Role",Enum.Parse(Type("CadReferenceRole"),"ExternalFileDependency"));
        Exception failure = null;
        try
        {
            var effective = BuildBatchDrawingSourceContext(plugin, manifest, folder, drawing, selected, added, project, mode);
            if (mode == "inserted" || nested || mode == "other-root-preflight-version" || mode == "root-changed-since-confirmation")
            {
                var hashes = (IDictionary)Get(effective, "RetainedWorkingHashes");
                var id = Get(root, "DocumentId");
                var expected = mode == "inserted" || nested;
                TreeCheck(expected ? Equals(hashes[id], WorkingReuseHash(PathOf(root))) : !hashes.Contains(id),
                    "受控根版本及当前检出会话的存档预检证据不正确：" + mode);
                TreeCheck(((IDictionary)Get(manifest, "RetainedWorkingHashes")).Count == 0, "工程图预检污染原清单");
            }
            TreeCallStatic("PdmAddin", "ValidateControlledLoadedSources", modelDrawing, PathOf(drawing), effective, application, new HashSet<string>(), true);
        }
        catch (TargetInvocationException error) { failure = error.InnerException; }
        var accepted = mode == "inserted" || nested || mode == "other-root-preflight-version" || mode == "root-changed-since-confirmation";
        var contentChanged = mode == "changed-after-preflight" && scans == 0 && failure is InvalidOperationException
            && failure.Message.Contains("存档确认后发生变化") && failure.Message.Contains(PathOf(added));
        TreeCheck(scans == 1 || contentChanged, "工程图实际模型引用未经核验");
        if (accepted && failure != null) throw failure;
        TreeCheck(accepted || contentChanged || failure is InvalidOperationException && failure.Message.Contains("实际来源"), "未阻止未经批准的实际加载路径：" + mode);
        TreeCheck(((IList)Get(manifest, "Files")).Count == 3 && ((IDictionary)Get(manifest, "RetainedLocalReferences")).Count == 0,
            "批次范围改变了原始打开清单");
        if(accepted)
        {
            Exception ordinaryFailure=null;
            try {TreeCallStatic("PdmAddin","ValidateControlledLoadedSources",modelDrawing,PathOf(drawing),manifest,application,new HashSet<string>(),true);}
            catch(TargetInvocationException error){ordinaryFailure=error.InnerException;}
            TreeCheck(ordinaryFailure is InvalidOperationException&&ordinaryFailure.Message.Contains((string)Get(added,"FileName")),
                "普通打开受到了上一批次的临时许可影响");
        }
        Console.WriteLine("PASS: archive drawing batch source " + mode);
    }

    static object BuildBatchDrawingSourceContext(object plugin, object manifest, string folder, object drawing, object[] selected, object added, Guid project, string mode)
    {
        var factory = Type("PdmAddin").GetMethod("CreateArchiveDrawingManifest", Flags);
        // Running the same test against an installed older add-in exercises its server-only context.
        if (factory==null || mode=="ordinary-open") return manifest;
        var rootPath = Path.Combine(folder, (string)Get(manifest, "RootRelativePath"));
        var version = New("DocumentVersionDto");
        Set(version, "DocumentId", Get(manifest, "RootDocumentId"));
        Set(version, "Id", mode == "other-root-preflight-version" ? Guid.NewGuid() : Get(manifest, "RootVersionId"));
        var versions = Array.CreateInstance(Type("DocumentVersionDto"), 1);
        versions.SetValue(version, 0);
        var proof = TreeCallStatic("PdmAddin+BatchCheckInPreflight", "Create", rootPath, versions, WorkingReuseHash(rootPath));
        var proofs = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), proof.GetType()), StringComparer.OrdinalIgnoreCase);
        proofs.Add(rootPath, proof);
        if (mode == "root-changed-since-confirmation") File.AppendAllText(rootPath, " concurrent change");
        var plan=New("PdmAddin+BatchCheckInPlan",LinkedItems(selected),0,proofs);
        var decisionType=Type("PdmAddin+RegistrationDecision");
        var decisions=(IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string),decisionType),StringComparer.OrdinalIgnoreCase);
        var path=(string)Get(added,"FullPath");
        if(mode!="unregistered-title")decisions.Add(path,New("PdmAddin+RegistrationDecision",WorkingReuseHash(path),true,"approved copy"));
        TreeCall(plan,"ConfirmNewReferences",project,decisions);
        if(mode=="changed-after-preflight") File.AppendAllText(path," changed concurrently");
        return factory.Invoke(plugin,new object[]{folder,manifest,drawing,plan,mode=="other-project"?Guid.NewGuid():project});
    }
}
