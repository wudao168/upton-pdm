using System.Diagnostics;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api;

public sealed class PdmBootstrapHostedService(
    IServiceProvider serviceProvider,
    IHostEnvironment environment,
    IConfiguration configuration,
    ILogger<PdmBootstrapHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        await using var scope = serviceProvider.CreateAsyncScope();
        var migrationRunner = scope.ServiceProvider.GetRequiredService<MySqlMigrationRunner>();
        await migrationRunner.RunAsync(cancellationToken);
        var databaseMs = timer.ElapsedMilliseconds;
        var storage = scope.ServiceProvider.GetRequiredService<ServerStorageAdministration>();
        if (configuration.GetValue<bool>("Pdm:FreshStorage:VerifyAccess"))
            await storage.VerifyFreshInstallAccessAsync(cancellationToken);
        await storage.InitializeAsync(cancellationToken);
        var storageMs = timer.ElapsedMilliseconds;

        var repository = scope.ServiceProvider.GetRequiredService<IPdmRepository>();
        var (rootCount, pending) = await repository.CheckProjectFolderTreesAsync(cancellationToken);
        var checkMs = timer.ElapsedMilliseconds;
        foreach (var rootId in pending)
        {
            await repository.EnsureProjectFolderTreeAsync(rootId, cancellationToken);
        }
        var ensureMs = timer.ElapsedMilliseconds;
        await InitializeAccountsAsync(scope.ServiceProvider, repository, cancellationToken);
        var totalMs = timer.ElapsedMilliseconds;
        logger.LogInformation(
            "PLM 启动初始化完成，共 {TotalMs}ms，数据库准备 {DatabaseMs}ms，存储 {StorageMs}ms，核验目录 {CheckMs}ms（根项目 {Roots} 个），复核及补建 {EnsureMs}ms（待处理 {Pending} 个），账号及权限 {AccountsMs}ms。",
            totalMs, databaseMs, storageMs - databaseMs, checkMs - storageMs, rootCount, ensureMs - checkMs, pending.Count, totalMs - ensureMs);
    }

    private async Task InitializeAccountsAsync(IServiceProvider services, IPdmRepository repository, CancellationToken cancellationToken)
    {
        if (await repository.CountUsersAsync(cancellationToken) > 0)
        {
            await repository.GetAuthorizationSettingsAsync(cancellationToken);
            return;
        }

        var password = PlmConfiguration.EnvironmentValue(configuration, "BOOTSTRAP_ADMIN_PASSWORD");
        if (string.IsNullOrWhiteSpace(password))
        {
            if (!environment.IsDevelopment())
            {
                logger.LogWarning("PLM has no users. Set PLM_BOOTSTRAP_ADMIN_PASSWORD before first production start.");
            }

            return;
        }

        var passwordService = services.GetRequiredService<IPasswordService>();
        var primaryCompanyId = (await repository.GetProjectNumberingOptionsAsync(cancellationToken)).Organizations
            .Where(item => item.IsActive)
            .OrderBy(item => item.Name, StringComparer.Ordinal)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefault();
        if (primaryCompanyId is null)
        {
            logger.LogWarning("PLM has no active company. Create a company before bootstrapping the platform administrator.");
            return;
        }
        await repository.CreateUserAsync(new UserAccount(
            Guid.NewGuid(),
            "admin",
            "系统管理员",
            passwordService.Hash(password),
            UserRole.PlatformAdministrator,
            true,
            RoleCode: "platform_admin",
            CompanyId: primaryCompanyId,
            RoleCodes: [nameof(UserRole.Administrator)]), cancellationToken);
        await repository.GetAuthorizationSettingsAsync(cancellationToken);
        logger.LogInformation("Created the initial PLM account with platform administrator and system administrator roles.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
