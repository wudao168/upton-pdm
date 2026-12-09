using System;
using System.Threading;
using System.Threading.Tasks;

namespace Upton.Pdm.SolidWorks;

public sealed partial class PdmAddin
{
    private int workspaceProjectsRevision;
    private int workspaceProjectsSnapshotRevision;
    private int projectReadSequence;
    private int publishedProjectRead;
    private Task workspaceProjectsRefresh;

    private async Task RefreshArchiveProjectsAsync(CancellationToken token)
    {
        var client = apiClient;
        var scope = client.EditJournalScope;
        var session = authenticatedSessionJson;
        do
        {
            var revision = workspaceProjectsRevision;
            var sequence = ++projectReadSequence;
            var projects = await client.GetProjectsAsync(token);
            token.ThrowIfCancellationRequested();
            if (client != apiClient || scope != client.EditJournalScope || session != authenticatedSessionJson)
                throw new OperationCanceledException("账号或公司已切换，请重新打开存档窗口。", token);

            // A read started before a confirmed commit cannot clear its refresh request.
            if (revision != workspaceProjectsRevision) continue;
            if (sequence > publishedProjectRead)
            {
                publishedProjectRead = sequence;
                workspaceProjectsSnapshotRevision = revision;
                availableProjects = projects;
                taskPaneControl?.UpdateProjects(projects);
            }
            return;
        } while (workspaceProjectsSnapshotRevision != workspaceProjectsRevision);
    }

    private void MarkWorkspaceProjectsChanged()
    {
        workspaceProjectsRevision++;
        if (taskPaneControl?.IsWorkspaceProjectBrowserOpen == true)
            _ = RefreshWorkspaceProjectsAsync();
    }

    private void OnWorkspaceProjectBrowserOpened(object sender, EventArgs args) => _ = RefreshWorkspaceProjectsAsync();

    private Task RefreshWorkspaceProjectsAsync()
    {
        if (workspaceProjectsSnapshotRevision == workspaceProjectsRevision || apiClient?.IsAuthenticated != true || lifetime == null)
            return Task.CompletedTask;
        if (workspaceProjectsRefresh?.IsCompleted == false)
            return workspaceProjectsRefresh;
        return workspaceProjectsRefresh = RefreshWorkspaceProjectsCoreAsync();
    }

    private async Task RefreshWorkspaceProjectsCoreAsync()
    {
        var client = apiClient;
        var scope = client.EditJournalScope;
        var session = authenticatedSessionJson;
        var token = lifetime.Token;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            taskPaneControl?.SetWorkspaceProjectStatusNotice("正在核对");
            await RefreshArchiveProjectsAsync(token);
            LogOperation("工作区项目图档状态已核对；项目数=" + availableProjects.Count + "；耗时毫秒=" + elapsed.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || client != apiClient
            || scope != client.EditJournalScope || session != authenticatedSessionJson) { }
        catch (Exception error)
        {
            LogDiagnostic("核对工作区项目图档状态", error);
            if (client == apiClient && scope == client.EditJournalScope && session == authenticatedSessionJson
                && workspaceProjectsSnapshotRevision != workspaceProjectsRevision)
                taskPaneControl?.SetWorkspaceProjectStatusNotice("状态待核对");
        }
    }
}
