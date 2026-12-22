using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Upton.Pdm.SolidWorks;

internal sealed partial class BatchPropertyEditDialog
{
    private readonly System.Windows.Forms.Timer propertyCardRefreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
    private readonly Dictionary<string, FileSystemWatcher> propertyCardWatchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> changedCardExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> failedCardWatchers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<BatchPropertyEditItem> pendingCardReads = new HashSet<BatchPropertyEditItem>();
    private bool checkCardFolders;

    internal void WatchPropertyCardFolders(Func<IEnumerable<string>> readFolders, Func<bool> canRefresh)
    {
        try { UpdatePropertyCardWatchers(readFolders()); }
        catch (Exception error) { PluginDiagnosticLog.Record("监视属性卡目录", error.ToString()); }
        Activated += (_, _) => checkCardFolders = true;
        Shown += (_, _) => propertyCardRefreshTimer.Start();
        propertyCardRefreshTimer.Tick += (_, _) =>
        {
            if (!ContainsFocus || operationRunning || synchronizingProperties || grid.IsCurrentCellInEditMode
                || propertyCardSelectors.Values.Any(selector => selector.DroppedDown)) return;
            lock (changedCardExtensions)
                if (!checkCardFolders && changedCardExtensions.Count == 0 && pendingCardReads.Count == 0) return;

            try
            {
                if (!canRefresh()) return;
                string[] failed;
                lock (changedCardExtensions)
                {
                    failed = failedCardWatchers.ToArray();
                    failedCardWatchers.Clear();
                }
                if (checkCardFolders || failed.Length != 0)
                {
                    foreach (var path in failed) RemovePropertyCardWatcher(path);
                    checkCardFolders = false;
                    if (UpdatePropertyCardWatchers(readFolders()))
                        lock (changedCardExtensions) changedCardExtensions.Add(string.Empty);
                }

                RefreshChangedPropertyCardSources(false);
                var ready = pendingCardReads.Where(item => !item.HasChanges).ToArray();
                if (ready.Length != 0) ExecutePropertyCardRead(ready);
            }
            catch (Exception error)
            {
                PluginDiagnosticLog.Record("自动刷新属性卡", error.ToString());
            }
        };
    }

    private bool UpdatePropertyCardWatchers(IEnumerable<string> folders)
    {
        var current = new HashSet<string>(folders, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var path in propertyCardWatchers.Keys.Where(path => !current.Contains(path) || !Directory.Exists(path)).ToArray())
        {
            RemovePropertyCardWatcher(path);
            changed = true;
        }

        foreach (var path in current.Where(path => !propertyCardWatchers.ContainsKey(path) && Directory.Exists(path)))
        {
            FileSystemWatcher watcher = null;
            try
            {
                watcher = new FileSystemWatcher(path)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
                };
                watcher.Changed += (_, args) => QueuePropertyCardChange(args.Name);
                watcher.Created += (_, args) => QueuePropertyCardChange(args.Name);
                watcher.Deleted += (_, args) => QueuePropertyCardChange(args.Name);
                watcher.Renamed += (_, args) => { QueuePropertyCardChange(args.OldName); QueuePropertyCardChange(args.Name); };
                watcher.Error += (_, args) =>
                {
                    lock (changedCardExtensions)
                    {
                        changedCardExtensions.Add(string.Empty);
                        failedCardWatchers.Add(path);
                    }
                    PluginDiagnosticLog.Record("监视属性卡文件", args.GetException().ToString());
                };
                watcher.EnableRaisingEvents = true;
                propertyCardWatchers.Add(path, watcher);
                changed = true;
            }
            catch (Exception error) when (error is IOException || error is ArgumentException || error is UnauthorizedAccessException)
            {
                watcher?.Dispose();
                PluginDiagnosticLog.Record("监视属性卡文件", error.ToString());
            }
        }
        return changed;
    }

    private void RemovePropertyCardWatcher(string path)
    {
        if (!propertyCardWatchers.TryGetValue(path, out var watcher)) return;
        propertyCardWatchers.Remove(path);
        watcher.Dispose();
    }

    private void QueuePropertyCardChange(string name)
    {
        if (!NativePropertyCardCatalog.IsPropertyCardFile(name)) return;
        lock (changedCardExtensions) changedCardExtensions.Add(Path.GetExtension(name));
    }

    private void RefreshChangedPropertyCardSources(bool alwaysReload)
    {
        string[] changed;
        lock (changedCardExtensions)
        {
            if (!alwaysReload && changedCardExtensions.Count == 0) return;
            changed = changedCardExtensions.ToArray();
            changedCardExtensions.Clear();
        }

        ReloadCardSelectors();
        var affected = new HashSet<string>(changed, StringComparer.OrdinalIgnoreCase);
        pendingCardReads.UnionWith(items.Where(item => affected.Contains(string.Empty)
            || affected.Contains(NativePropertyCardTemplate.ExtensionFor(item.OperationItem.Node.Kind))));
    }
}
