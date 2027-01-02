using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Api;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Upton.Pdm.Protocol;

const string freshStorageArgument = "--initialize-fresh-storage";
var initializeFreshStorage = args.Contains(freshStorageArgument, StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(argument => argument is not "--storage-backup-plan" and not "--storage-backup-table-counts" and not freshStorageArgument).ToArray());
var httpUrlOverride = PlmConfiguration.EnvironmentValue(builder.Configuration, "HTTP_URL");
if (!string.IsNullOrWhiteSpace(httpUrlOverride))
{
    builder.Configuration["Kestrel:Endpoints:Http:Url"] = httpUrlOverride;
}
builder.Host.UseWindowsService(options => options.ServiceName = "UPLM API");
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
if (OperatingSystem.IsWindows()) builder.Logging.AddEventLog();
var timeProvider = TimeProvider.System;
builder.Services.AddSingleton(timeProvider);
var u9Policy = new U9RuntimePolicy(PlmConfiguration.GetSection(builder.Configuration, "U9").GetValue<bool>("ReadOnly"));
builder.Services.AddSingleton(u9Policy);

var databaseOptions = new PdmDatabaseOptions();
PlmConfiguration.GetSection(builder.Configuration, "Database").Bind(databaseOptions);
if (string.Equals(databaseOptions.Provider, "MySql", StringComparison.OrdinalIgnoreCase))
{
    var connectionBuilder = PlmConfiguration.DatabaseConnection(builder.Configuration);
    if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(connectionBuilder.Password))
    {
        throw new InvalidOperationException("生产环境必须设置 PLM_DB_PASSWORD。");
    }

    databaseOptions.ConnectionString = connectionBuilder.ConnectionString;
}

var storageOptions = PlmConfiguration.StorageOptions(builder.Configuration);
if (!Path.IsPathFullyQualified(storageOptions.StandardStructureRoot))
    storageOptions.StandardStructureRoot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, storageOptions.StandardStructureRoot));
if (!Path.IsPathFullyQualified(storageOptions.UploadTempRoot))
{
    storageOptions.UploadTempRoot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, storageOptions.UploadTempRoot));
}
if (!Path.IsPathFullyQualified(storageOptions.ProgramTemplateRoot))
{
    storageOptions.ProgramTemplateRoot = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, storageOptions.ProgramTemplateRoot));
}

if (initializeFreshStorage)
{
    using var logging = LoggerFactory.Create(log => log.AddConsole());
    try
    {
        var defaults = FreshServerStorageDefaults.Create(builder.Configuration["Pdm:FreshStorage:BusinessRoot"],
            builder.Configuration["Pdm:FreshStorage:BackupRoot"], Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        if (!StorageLocationPolicy.Normalize(storageOptions.StandardStructureRoot).Equals(defaults.StandardStructureRoot, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("首装标准结构目录须与所选业务存储位置一致。");
        var options = Options.Create(databaseOptions);
        var migrations = new MySqlMigrationRunner(options, logging.CreateLogger<MySqlMigrationRunner>(), timeProvider);
        await new ServerStorageSettingsStore(options, timeProvider).InitializeFreshInstallAsync(defaults, migrations, CancellationToken.None);
        Console.WriteLine("首装存储目录已初始化。");
    }
    catch (Exception error) when (error is PdmRuleException or PdmConflictException)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 1;
    }
    catch (Exception error)
    {
        logging.CreateLogger("首装存储").LogError(error, "首装存储初始化失败。");
        Console.Error.WriteLine("首装存储初始化失败，请查看安装日志后重试。");
        Environment.ExitCode = 1;
    }
    return;
}

var previewWorkerOptions = new PdmPreviewWorkerOptions();
PlmConfiguration.GetSection(builder.Configuration, "PreviewWorker").Bind(previewWorkerOptions);
var previewWorkerPathOverride = PlmConfiguration.EnvironmentValue(builder.Configuration, "PREVIEW_WORKER_PATH");
if (!string.IsNullOrWhiteSpace(previewWorkerPathOverride)) previewWorkerOptions.WorkerPath = previewWorkerPathOverride;

var authenticationOptions = new AuthenticationOptions();
PlmConfiguration.GetSection(builder.Configuration, "Authentication").Bind(authenticationOptions);
authenticationOptions.SigningKey = PlmConfiguration.EnvironmentValue(builder.Configuration, "JWT_SIGNING_KEY") ?? string.Empty;
if (authenticationOptions.SigningKey.Length < 32)
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException("生产环境必须设置至少 32 字符的 PLM_JWT_SIGNING_KEY。");
    }

    authenticationOptions.SigningKey = "development-only-pdm-signing-key-2026";
}

builder.Services.AddSingleton<IOptions<PdmDatabaseOptions>>(Options.Create(databaseOptions));
builder.Services.AddSingleton<U9ScheduledSyncRuns>();
builder.Services.AddSingleton<IOptions<PdmStorageOptions>>(Options.Create(storageOptions));
builder.Services.AddSingleton<IServerStoragePaths>(storageOptions);
builder.Services.AddSingleton<ServerStorageSettingsStore>();
builder.Services.AddScoped<ServerStorageAdministration>();
builder.Services.AddScoped<StorageBackupPlanner>();
builder.Services.AddSingleton<IOptions<PdmPreviewWorkerOptions>>(Options.Create(previewWorkerOptions));
builder.Services.AddSingleton<IOptions<AuthenticationOptions>>(Options.Create(authenticationOptions));

var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Upton.Pdm.CrmIntegration");
if (!builder.Environment.IsDevelopment())
{
    var keyDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "secrets", "data-protection-keys"));
    Directory.CreateDirectory(keyDirectory);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
    if (OperatingSystem.IsWindows()) dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
}

if (string.Equals(databaseOptions.Provider, "MySql", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<IPdmRepository, MySqlPdmRepository>();
    builder.Services.AddScoped<MySqlProjectFileRepository>();
    builder.Services.AddScoped<IProjectFileRepository>(provider => provider.GetRequiredService<MySqlProjectFileRepository>());
    builder.Services.AddScoped<IProjectFileFormRepository, MySqlProjectFileFormRepository>();
    builder.Services.AddScoped<IMaterialRepository, MySqlMaterialRepository>();
    builder.Services.AddScoped<IU9InventoryRepository, MySqlU9InventoryRepository>();
    builder.Services.AddScoped<IU9ProcurementRepository, MySqlU9ProcurementRepository>();
    builder.Services.AddScoped<IBomU9AutomationRetryStore, MySqlBomU9AutomationRetryStore>();
    builder.Services.AddScoped<IStandardLibraryRepository, MySqlStandardLibraryRepository>();
    builder.Services.AddScoped<IStockedMaterialStore, MySqlStockedMaterialStore>();
    builder.Services.AddScoped<IBomFileStore, MySqlBomFileStore>();
    builder.Services.AddScoped<IStandardStructureStore, MySqlStandardStructureStore>();
    builder.Services.AddScoped<IWorkflowNotificationStore, MySqlWorkflowNotificationStore>();
    builder.Services.AddScoped<IWorkHoursStore, MySqlWorkHoursStore>();
    builder.Services.AddScoped<IEngineeringKitRepository, MySqlEngineeringKitRepository>();
    builder.Services.AddScoped<IMaterialBrandRepository, MySqlMaterialBrandRepository>();
    builder.Services.AddScoped<IMaterialRelationRepository, MySqlMaterialRelationRepository>();
    builder.Services.AddScoped<IProgramTemplateRepository, MySqlProgramTemplateRepository>();
    builder.Services.AddScoped<IValidationPlanRepository, MySqlValidationPlanRepository>();
    builder.Services.AddKeyedScoped<IValidationPlanRepository>("quality", (provider, _) => new MySqlValidationPlanRepository(provider.GetRequiredService<IOptions<PdmDatabaseOptions>>(), true));
    builder.Services.AddScoped<IProjectBudgetRepository, MySqlProjectBudgetRepository>();
    builder.Services.AddScoped<IExpenseRequestRepository, MySqlExpenseRequestRepository>();
    builder.Services.AddScoped<IProjectBonusRepository, MySqlProjectBonusRepository>();
    builder.Services.AddScoped<IProjectNameplateRepository, MySqlProjectNameplateRepository>();
    builder.Services.AddScoped<IProjectContactInformationRepository, MySqlProjectContactInformationRepository>();
    builder.Services.AddScoped<IProjectOplRepository, MySqlProjectOplRepository>();
    builder.Services.AddScoped<IQualityReviewStore, MySqlQualityReviewStore>();
    builder.Services.AddScoped<IDingTalkConfigurationRepository, MySqlDingTalkConfigurationRepository>();
    builder.Services.AddScoped<IMobileOfficeLayoutRepository, MySqlMobileOfficeLayoutRepository>();
    builder.Services.AddScoped<IReleaseDeliveryStore, MySqlReleaseDeliveryStore>();
    builder.Services.AddScoped<IProductionTrackingStore, MySqlProductionTrackingStore>();
    builder.Services.AddScoped<IProductionSupplierStore, MySqlProductionSupplierStore>();
    builder.Services.AddScoped<IWorkshopStore, MySqlWorkshopStore>();
    builder.Services.AddScoped<IQualityInspectionRepository, MySqlQualityInspectionRepository>();
    builder.Services.AddScoped<IProjectWorkbenchRiskRepository, MySqlProjectWorkbenchRiskRepository>();
    builder.Services.AddScoped<IProjectPlanningRepository, MySqlProjectPlanningRepository>();
    builder.Services.AddScoped<IProjectContentResetStore, MySqlProjectContentResetStore>();
}
else
{
    builder.Services.AddSingleton<IPdmRepository, InMemoryPdmRepository>();
    builder.Services.AddSingleton(provider => ((InMemoryPdmRepository)provider.GetRequiredService<IPdmRepository>()).ProjectFiles);
    builder.Services.AddSingleton<IProjectFileRepository>(provider => provider.GetRequiredService<InMemoryProjectFileRepository>());
    builder.Services.AddSingleton<IProjectFileFormRepository, InMemoryProjectFileFormRepository>();
    builder.Services.AddSingleton<IMaterialRepository, InMemoryMaterialRepository>();
    builder.Services.AddSingleton<IU9InventoryRepository, InMemoryU9InventoryRepository>();
    builder.Services.AddSingleton<IU9ProcurementRepository, InMemoryU9ProcurementRepository>();
    builder.Services.AddSingleton<IBomU9AutomationRetryStore, BomU9AutomationRetryQueue>();
    builder.Services.AddSingleton<IStandardLibraryRepository, InMemoryStandardLibraryRepository>();
    builder.Services.AddSingleton<IStockedMaterialStore, InMemoryStockedMaterialStore>();
    builder.Services.AddSingleton<IBomFileStore, InMemoryBomFileStore>();
    builder.Services.AddSingleton<IStandardStructureStore, InMemoryStandardStructureStore>();
    builder.Services.AddSingleton<IWorkflowNotificationStore, InMemoryWorkflowNotificationStore>();
    builder.Services.AddSingleton<IWorkHoursStore, InMemoryWorkHoursStore>();
    builder.Services.AddSingleton<IEngineeringKitRepository, InMemoryEngineeringKitRepository>();
    builder.Services.AddSingleton<IMaterialBrandRepository, InMemoryMaterialBrandRepository>();
    builder.Services.AddSingleton<IMaterialRelationRepository, InMemoryMaterialRelationRepository>();
    builder.Services.AddSingleton<IProgramTemplateRepository, InMemoryProgramTemplateRepository>();
    builder.Services.AddSingleton<IValidationPlanRepository, InMemoryValidationPlanRepository>();
    builder.Services.AddKeyedSingleton<IValidationPlanRepository>("quality", new InMemoryValidationPlanRepository(qualityAcceptance: true));
    builder.Services.AddSingleton<IProjectBudgetRepository, InMemoryProjectBudgetRepository>();
    builder.Services.AddSingleton<IExpenseRequestRepository, InMemoryExpenseRequestRepository>();
    builder.Services.AddSingleton<IProjectBonusRepository, InMemoryProjectBonusRepository>();
    builder.Services.AddSingleton<IProjectNameplateRepository, InMemoryProjectNameplateRepository>();
    builder.Services.AddSingleton<IProjectContactInformationRepository, InMemoryProjectContactInformationRepository>();
    builder.Services.AddSingleton<IProjectOplRepository, InMemoryProjectOplRepository>();
    builder.Services.AddSingleton<IQualityReviewStore, InMemoryQualityReviewStore>();
    builder.Services.AddSingleton<IDingTalkConfigurationRepository, InMemoryDingTalkConfigurationRepository>();
    builder.Services.AddSingleton<IMobileOfficeLayoutRepository, InMemoryMobileOfficeLayoutRepository>();
    builder.Services.AddSingleton<IReleaseDeliveryStore, InMemoryReleaseDeliveryStore>();
    builder.Services.AddSingleton<IProductionTrackingStore, InMemoryProductionTrackingStore>();
    builder.Services.AddSingleton<IProductionSupplierStore, InMemoryProductionSupplierStore>();
    builder.Services.AddSingleton<IWorkshopStore, InMemoryWorkshopStore>();
    builder.Services.AddSingleton<IQualityInspectionRepository, InMemoryQualityInspectionRepository>();
    builder.Services.AddSingleton<IProjectWorkbenchRiskRepository, InMemoryProjectWorkbenchRiskRepository>();
    builder.Services.AddSingleton<IProjectPlanningRepository>(provider =>
        new InMemoryProjectPlanningRepository((InMemoryPdmRepository)provider.GetRequiredService<IPdmRepository>()));
    builder.Services.AddSingleton<IProjectContentResetStore, InMemoryProjectContentResetStore>();
}

builder.Services.AddScoped<MySqlMigrationRunner>();
// 主机按注册顺序启动服务。数据库迁移、目录与权限初始化完成后，后台服务才可以读库。
builder.Services.AddHostedService<PdmBootstrapHostedService>();
builder.Services.AddSingleton<IPasswordService, Pbkdf2PasswordService>();
builder.Services.AddSingleton<ITokenIssuer, JwtTokenIssuer>();
builder.Services.AddSingleton<IPersistentSessionTokenService, PersistentSessionTokenService>();
builder.Services.AddSingleton<LoginSecurityStore>();
builder.Services.AddSingleton<LoginSecurityService>();
builder.Services.AddScoped<IFileStorage, LocalFileStorage>();
builder.Services.AddScoped<IMaterialAttachmentStorage, LocalMaterialAttachmentStorage>();
builder.Services.AddScoped<IProgramTemplateStorage, LocalProgramTemplateStorage>();
builder.Services.AddScoped<IProjectFileStorage, LocalProjectFileStorage>();
builder.Services.AddSingleton<IValidationPlanTextRecognitionService, WindowsValidationPlanTextRecognitionService>();
// 图纸转换位置（本机/远程转图服务器）来自系统设置，转换器和发布器都按请求作用域解析。
// 显式构造转图转换器：只使用它自带的 HttpClient（超时由"转图超时"设置控制），避免容器注入默认 100 秒超时的
// HttpClient 把一次 100 秒的失败误报成"超过60分钟"。
builder.Services.AddScoped<IPdfReleaseStampProcessor, PdfReleaseStampProcessor>();
builder.Services.AddScoped<IServerPreviewConverter>(provider => new SolidWorksServerPreviewConverter(
    provider.GetRequiredService<IOptions<PdmPreviewWorkerOptions>>(),
    provider.GetRequiredService<IPdmRepository>(), pdfReleaseStamp: provider.GetRequiredService<IPdfReleaseStampProcessor>(), storageOptions: provider.GetRequiredService<IOptions<PdmStorageOptions>>()));
builder.Services.AddScoped<IAssemblyPreviewConverter>(provider => new SolidWorksServerPreviewConverter(
    provider.GetRequiredService<IOptions<PdmPreviewWorkerOptions>>(), provider.GetRequiredService<IPdmRepository>(), storageOptions: provider.GetRequiredService<IOptions<PdmStorageOptions>>()));
builder.Services.AddScoped<IReleasePackagePublisher, AtomicReleasePackagePublisher>();
builder.Services.AddSingleton<ICrmCredentialProtector, DataProtectionCrmCredentialProtector>();
builder.Services.AddSingleton<IU9SecretProtector, DataProtectionU9SecretProtector>();
builder.Services.AddHttpClient<ICrmCustomerClient, CrmCustomerClient>(client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<U9PurchaseOrderReadShare>();
RegisterU9Client<IU9OpenApiClient>(60);
RegisterU9Client<IU9InventoryClient>(120);
RegisterU9Client<IU9ProcurementClient>(300);
RegisterU9Client<IU9BomQueryClient>(20);
void RegisterU9Client<T>(int defaultTimeoutSeconds) where T : class
{
    builder.Services.AddHttpClient(typeof(T).Name, client => client.Timeout = Timeout.InfiniteTimeSpan)
        .RemoveAllLoggers().AddTypedClient<T>((client, services) =>
            (T)(object)new U9OpenApiClient(client, services.GetService<U9RuntimePolicy>(),
                services.GetService<U9ProcurementSyncTuning>(), services.GetService<ILogger<U9OpenApiClient>>(),
                TimeSpan.FromSeconds(defaultTimeoutSeconds), services.GetRequiredService<U9PurchaseOrderReadShare>()));
}
builder.Services.AddScoped<PdmWorkflowService>();
builder.Services.AddScoped<ReleaseReviewService>();
builder.Services.AddScoped<ISparePartStore>(provider => (ISparePartStore)provider.GetRequiredService<IPdmRepository>());
builder.Services.AddScoped<IProjectShortTermGoalStore>(provider => (IProjectShortTermGoalStore)provider.GetRequiredService<IPdmRepository>());
builder.Services.AddScoped<SparePartService>();
builder.Services.AddScoped<IPurchaseCostStore>(provider => (IPurchaseCostStore)provider.GetRequiredService<IPdmRepository>());
builder.Services.AddScoped<PurchaseCostService>();
builder.Services.AddSingleton<PurchaseCostSyncHostedService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PurchaseCostSyncHostedService>());
builder.Services.AddScoped<IPurchaseAnalysisStore>(provider => (IPurchaseAnalysisStore)provider.GetRequiredService<IPdmRepository>());
builder.Services.AddScoped<PurchaseAnalysisService>();
builder.Services.AddPdmAi();
builder.Services.AddSingleton<PurchaseAnalysisSyncCoordinator>();
builder.Services.AddHostedService<PurchaseAnalysisSyncHostedService>();
builder.Services.AddScoped<ProjectCopyService>();
builder.Services.AddScoped<ReleaseItemCommentService>();
builder.Services.AddScoped<ReleaseDrawingReviewService>();
builder.Services.AddScoped<CrmCustomerIntegrationService>();
builder.Services.AddScoped<MaterialService>();
builder.Services.AddScoped<MaterialBrandService>();
builder.Services.AddScoped<MaterialAttachmentService>();
builder.Services.AddScoped<BomFileService>();
builder.Services.AddScoped<StandardLibraryService>();
builder.Services.AddSingleton<StockedMaterialGate>();
builder.Services.AddScoped<StockedMaterialService>();
builder.Services.AddScoped<StockedMaterialQueryService>();
builder.Services.AddHostedService<StockedMaterialSyncHostedService>();
builder.Services.AddScoped<StandardLibraryImportService>();
builder.Services.AddMemoryCache();
builder.Services.AddScoped<StandardLibrarySpreadsheetService>();
builder.Services.AddScoped<StandardStructureService>();
builder.Services.AddSingleton<BrowserCadArchiveQueue>();
builder.Services.AddSingleton<IBrowserCadReader, FileBrowserCadReader>();
builder.Services.AddScoped<BrowserCadArchiveService>();
builder.Services.AddHostedService<BrowserCadArchiveHostedService>();
builder.Services.AddScoped<IStandardStructureFiles, LocalStandardStructureFiles>();
builder.Services.AddScoped<EngineeringKitService>();
builder.Services.AddScoped<MaterialRelationService>();
builder.Services.AddScoped<IMaterialRelationReleaseGuard>(provider => provider.GetRequiredService<MaterialRelationService>());
builder.Services.AddScoped<ProgramTemplateService>();
builder.Services.AddScoped<ProjectFileService>();
builder.Services.AddScoped<ProjectGalleryService>();
builder.Services.AddScoped<ProjectFileFormService>();
builder.Services.AddSingleton<IProjectFileFormWorkbook, ProjectFileFormWorkbook>();
builder.Services.AddScoped<IValidationPlanFileArchive, ValidationPlanFileArchive>();
builder.Services.AddScoped<ControlledDocumentRecycleService>();
builder.Services.AddScoped<IArchiveRecycleStore>(provider => (IArchiveRecycleStore)provider.GetRequiredService<IPdmRepository>());
builder.Services.AddScoped<ArchiveRecycleService>();
builder.Services.AddScoped<ProjectContentResetService>();
builder.Services.AddScoped<BomHeaderService>();
builder.Services.AddScoped<MaterialValidationLinkService>();
builder.Services.AddScoped<ValidationPlanService>();
builder.Services.AddKeyedScoped<ValidationPlanService>("quality", (provider, _) => new ValidationPlanService(
    provider.GetRequiredKeyedService<IValidationPlanRepository>("quality"), provider.GetRequiredService<IPdmRepository>(),
    provider.GetRequiredService<IFileStorage>(), provider.GetRequiredService<IValidationPlanTextRecognitionService>(),
    new ValidationPlanFileArchive(provider.GetRequiredService<IPdmRepository>(), provider.GetRequiredService<IProjectFileRepository>(), true),
    provider.GetRequiredService<TimeProvider>(), true));
builder.Services.AddScoped<ProjectPlanningService>();
builder.Services.AddSingleton<MaterialWatchIndex>();
builder.Services.AddScoped<MaterialWatchService>();
builder.Services.AddHostedService<MaterialWatchWorker>();
builder.Services.AddScoped<ProjectWorkGate>();
builder.Services.AddHostedService<ProjectWorkClosureHostedService>();
builder.Services.AddScoped<ProjectWorkbenchService>(provider => new ProjectWorkbenchService(
    provider.GetRequiredService<IPdmRepository>(), provider.GetRequiredService<IProjectPlanningRepository>(),
    provider.GetRequiredService<ProjectBudgetService>(),
    provider.GetRequiredService<U9ProcurementService>(), provider.GetRequiredKeyedService<IValidationPlanRepository>("quality"),
    provider.GetRequiredService<IQualityInspectionRepository>(), provider.GetRequiredService<IProjectWorkbenchRiskRepository>(), provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<IProjectOplRepository>()));
builder.Services.AddScoped<ProjectBudgetService>();
builder.Services.AddScoped<ProjectReportingService>();
builder.Services.AddSingleton<ProjectReportingSnapshots>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ProjectReportingSnapshots>());
builder.Services.AddScoped<ExpenseRequestService>();
builder.Services.AddScoped<ProjectBonusService>();
builder.Services.AddScoped<ProjectNameplateService>();
builder.Services.AddScoped<ProjectContactInformationService>();
builder.Services.AddScoped<IProjectApplicationRepository>(provider => (IProjectApplicationRepository)provider.GetRequiredService<IPdmRepository>());
builder.Services.AddScoped<ProjectApplicationService>();
builder.Services.AddScoped<ProjectApplicationPresalesService>();
builder.Services.AddScoped<WorkHoursService>();
builder.Services.AddSingleton<IWorkHoursCalendar, WorkHoursCalendar>();
builder.Services.AddHostedService<WorkHoursReminderHostedService>();
builder.Services.AddScoped<ProjectOplService>();
builder.Services.AddScoped<QualityReviewService>();
builder.Services.AddScoped<IQualityIssueGate>(provider => provider.GetRequiredService<QualityReviewService>());
builder.Services.AddHostedService<QualityReviewReminderHostedService>();
builder.Services.AddSingleton<ProjectOplViewState>();
builder.Services.Configure<DingTalkOplOptions>(builder.Configuration.GetSection("DingTalkOpl"));
builder.Services.Configure<OplSpeechOptions>(options => PlmConfiguration.GetSection(builder.Configuration, "OplSpeech").Bind(options));
builder.Services.AddSingleton<IOplSpeechRecognizer, LocalOplSpeechRecognizer>();
builder.Services.AddScoped<DingTalkConfigurationService>();
builder.Services.AddScoped<MobileOfficeLayoutService>();
builder.Services.AddSingleton<DingTalkProjectBindingCodes>();
builder.Services.AddSingleton<DingTalkEmployeePairing>();
builder.Services.AddRateLimiter(options => options.AddPolicy("dingtalk-pairing", context =>
    System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new()
        {
            PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        })));
builder.Services.AddSingleton<PreviewEnrollment>();
builder.Services.AddRateLimiter(options => options.AddPolicy("preview-enrollment", context =>
    System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new()
        {
            PermitLimit = 240, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        })));
builder.Services.AddSingleton<DingTalkStreamStatusCache>();
builder.Services.AddHttpClient("dingtalk-stream", client => client.Timeout = TimeSpan.FromSeconds(20)).RemoveAllLoggers();
builder.Services.AddHostedService<DingTalkStreamService>();
builder.Services.AddScoped<DingTalkVisitorSession>();
builder.Services.AddHttpClient<DingTalkOplIntegration>(client => client.Timeout = TimeSpan.FromSeconds(15)).RemoveAllLoggers();
builder.Services.AddScoped<IProjectOplStorage, LocalProjectOplStorage>();
builder.Services.AddScoped<BudgetAssessmentService>();
builder.Services.AddScoped<QualityInspectionService>();
builder.Services.AddScoped<ProcessInspectionService>();
builder.Services.AddScoped<U9MaterialIntegrationService>();
builder.Services.AddSingleton<SystemConnectionStatusCache>();
builder.Services.AddScoped<SystemConnectionStatus>();
builder.Services.AddSingleton(builder.Configuration.GetSection("U9MaterialSync").Get<U9MaterialSyncTuning>() ?? new());
builder.Services.AddScoped<U9MaterialFullSyncService>();
builder.Services.AddScoped<HistoricalBomService>();
builder.Services.AddScoped<HistoricalDetailService>();
builder.Services.AddSingleton(builder.Configuration.GetSection("HistoricalBomDetails").Get<HistoryDetailSchedule>() ?? new());
builder.Services.AddScoped<HistoricalBomProtectionService>();
builder.Services.AddScoped<HistoricalBomJobs>();
builder.Services.AddSingleton<HistoricalBomJobWorker>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<HistoricalBomJobWorker>());
builder.Services.AddSingleton<U9MaterialFullSyncCoordinator>();
builder.Services.AddScoped<U9InventoryService>();
builder.Services.AddSingleton<U9InventorySyncCoordinator>();
builder.Services.AddSingleton(builder.Configuration.GetSection("U9ProcurementSync").Get<U9ProcurementSyncTuning>() ?? new());
builder.Services.AddScoped<U9ProcurementService>();
builder.Services.AddSingleton<IU9SyncPolicyStore, U9SyncPolicyStore>();
builder.Services.AddSingleton<U9SyncDispatch>();
builder.Services.AddSingleton<IU9SyncAttemptStore, U9SyncAttemptStore>();
builder.Services.AddSingleton<U9SyncExecution>();
builder.Services.AddSingleton(builder.Configuration.GetSection("U9SyncWorker").Get<U9SyncWorkerTiming>() ?? new());
builder.Services.AddScoped<ReleasePreviewService>();
builder.Services.AddScoped<ProductionDrawingService>();
builder.Services.AddScoped<WearPartDrawingExport>();
builder.Services.AddScoped<ProductionTrackingService>();
builder.Services.AddScoped<ProductionScanService>();
builder.Services.AddScoped<ProductionLabelService>();
builder.Services.AddScoped<ProductionSupplierService>();
builder.Services.AddScoped<WorkshopLayoutService>();
builder.Services.AddScoped<IProductionTrackingObserver>(provider => provider.GetRequiredService<ProductionTrackingService>());
builder.Services.AddScoped<ReleaseDeliveryArchiveService>();
builder.Services.AddScoped<ReleaseNotificationSettingsService>();
builder.Services.AddScoped<WorkflowNotificationService>();
builder.Services.AddScoped<NotificationInboxService>();
builder.Services.AddSingleton<NotificationReminderSettingsStore>();
builder.Services.AddSingleton<NotificationPopupStateStore>();
builder.Services.AddScoped<NotificationReminderService>();
builder.Services.AddHostedService<WorkflowNotificationHostedService>();
builder.Services.AddScoped<IReleaseNotificationConfigurationProvider>(provider => provider.GetRequiredService<ReleaseNotificationSettingsService>());
builder.Services.AddScoped<IReleaseNotificationSender, ReleaseNotificationSender>();
builder.Services.AddScoped<ReleaseDeliveryService>();
builder.Services.AddScoped<IReleaseDeliveryObserver>(provider => provider.GetRequiredService<ReleaseDeliveryService>());
builder.Services.AddHostedService<ReleaseDeliveryHostedService>();
builder.Services.AddSingleton<ReleasePreviewCoordinator>();
builder.Services.AddSingleton<ReleasePublishingCoordinator>();
builder.Services.AddSingleton<U9ProcurementSyncCoordinator>();
builder.Services.AddScoped<U9BomQueryService>();
builder.Services.AddScoped<U9BomWriteService>();
builder.Services.AddScoped<ProjectBomU9SyncService>();
builder.Services.AddScoped<ApprovalU9AutomationService>();
builder.Services.AddScoped<MaterialCodeSynchronizationService>();
builder.Services.AddScoped<MaterialSyncBatchService>();
builder.Services.AddHostedService<MaterialValidationWorker>();
builder.Services.AddHostedService<CrmCustomerSyncHostedService>();
builder.Services.AddHostedService<MaterialU9SyncHostedService>();
builder.Services.AddHostedService<U9InventorySyncHostedService>();
builder.Services.AddHostedService<U9ProcurementSyncHostedService>();
// 暂停时不补种、不领取、不改写原队列。库存、采购等只读查询不受影响。
if (!u9Policy.ReadOnly)
{
    builder.Services.AddHostedService<MaterialU9SyncBatchHostedService>();
    builder.Services.AddHostedService<MaterialU9PendingSyncSeederHostedService>();
    builder.Services.AddHostedService<BomHeaderAutomaticHostedService>();
    builder.Services.AddHostedService<BomU9AutomationRetryHostedService>();
}
// 按全量保留历史文件的约定，不再自动清除项目文件回收站的版本记录及实体。
builder.Services.AddHostedService<ControlledDocumentRecycleCleanupService>();
builder.Services.AddHostedService<ReleasePreviewRetryHostedService>();
builder.Services.AddHostedService<PreviewAlerts>();
builder.Services.AddHostedService<ReleasePublishingRetryHostedService>();
builder.Services.AddHostedService<PublishRecoveryHostedService>();
builder.Services.AddHostedService<ProjectContentResetCleanupService>();
builder.Services.AddHostedService<ArchiveBatchRecoveryService>();
builder.Services.AddHostedService<ProjectPlanningReminderHostedService>();
builder.Services.AddHostedService<DrawingReviewWritebackTimeoutHostedService>();
builder.Services.AddHostedService<EditCollaborationHostedService>();

builder.Services.AddCors(options => options.AddPolicy("PlmClients", policy => policy
    .WithOrigins("http://127.0.0.1:5173", "http://localhost:5173", "http://127.0.0.1:5175", "http://localhost:5175",
        $"https://{PlmHttpContract.UiHost}", $"https://{PlmHttpContract.LegacyUiHost}")
    .AllowAnyHeader()
    .WithExposedHeaders("Content-Disposition", "X-UPLM-Session-Final", PlmHttpContract.RequestIdHeader, PlmHttpContract.LegacyRequestIdHeader)
    .AllowAnyMethod()));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        var acceptLegacyDefaults = authenticationOptions.Issuer == AuthenticationOptions.DefaultIssuer &&
                                   authenticationOptions.Audience == AuthenticationOptions.DefaultAudience;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authenticationOptions.Issuer,
            ValidIssuers = acceptLegacyDefaults ? [AuthenticationOptions.LegacyIssuer] : null,
            ValidateAudience = true,
            ValidAudience = authenticationOptions.Audience,
            ValidAudiences = acceptLegacyDefaults ? [AuthenticationOptions.LegacyAudience] : null,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(authenticationOptions.SigningKey)),
            NameClaimType = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
            RoleClaimType = "http://schemas.microsoft.com/ws/2008/06/identity/claims/role",
            ClockSkew = TimeSpan.FromMinutes(1)
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ProjectGalleryEndpoints.ReadPlaybackTicketAsync,
            OnTokenValidated = async context =>
            {
                // Only accept the legacy deployment defaults as a pair during the rename.
                if (acceptLegacyDefaults)
                {
                    var expectedAudience = context.SecurityToken.Issuer == AuthenticationOptions.LegacyIssuer
                        ? AuthenticationOptions.LegacyAudience : AuthenticationOptions.DefaultAudience;
                    if (context.Principal?.FindAll("aud").Any(claim => claim.Value == expectedAudience) != true)
                    {
                        context.Fail("登录凭据无效，请重新登录。");
                        return;
                    }
                }
                var versionText = context.Principal?.FindFirst("token_version")?.Value;
                var username = context.Principal?.Identity?.Name;
                var repository = context.HttpContext.RequestServices.GetRequiredService<IPdmRepository>();
                var loginStorage = context.HttpContext.RequestServices.GetRequiredService<LoginSecurityStore>();
                var account = string.IsNullOrWhiteSpace(username)
                    ? null
                    : await loginStorage.ReadWithRetryAsync(ct => repository.FindUserAsync(username, ct), context.HttpContext.RequestAborted);
                if (versionText is not null && (account is null || !account.IsActive || !long.TryParse(versionText, out var version) || version != account.TokenVersion))
                {
                    context.Fail("登录状态已失效，请重新登录。");
                    return;
                }
                if (account?.InitialPasswordChangeRequired == true)
                {
                    context.HttpContext.Items["LoginSecurityError"] = "首次登录须修改初始密码，请在网页版或桌面客户端完成。";
                    context.Fail("首次登录须修改初始密码。");
                    return;
                }
                var security = context.HttpContext.RequestServices.GetRequiredService<LoginSecurityService>();
                var error = await security.ValidateAsync(username ?? "", context.Principal?.FindFirst("sid")?.Value,
                    context.HttpContext.Request, context.HttpContext.RequestAborted);
                if (error is not null) { context.HttpContext.Items["LoginSecurityError"] = error; context.Fail(error); return; }
                if (account is not null) context.HttpContext.Features.Set(new VerifiedRequestAccount(account));
            },
            OnChallenge = async context =>
            {
                if (context.HttpContext.Items["LoginSecurityError"] is not string error) return;
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers["X-UPLM-Session-Final"] = "true";
                await context.Response.WriteAsJsonAsync(new { message = error });
            }
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddScoped<CompanySessionService>();
builder.Services.AddProblemDetails();
builder.Services.AddClientLogs(builder.Configuration);
builder.Services.AddSingleton<UserTablePreferenceStore>();
builder.Services.AddSingleton<CalculatorPdfRenderer>();
builder.Services.AddScoped<UserTodoService>();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes.Concat(["application/wasm"]);
});

builder.Services.AddHttpClient("preview-workbench").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
var app = builder.Build();
if (args.Contains("--storage-backup-plan", StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var administration = scope.ServiceProvider.GetRequiredService<ServerStorageAdministration>();
    var plan = await scope.ServiceProvider.GetRequiredService<StorageBackupPlanner>().BuildAsync(await administration.ReadAsync(CancellationToken.None), CancellationToken.None,
        includeTableCounts: args.Contains("--storage-backup-table-counts", StringComparer.OrdinalIgnoreCase), verifyReferences: true);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(plan, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
    return;
}
app.MapServerStorageEndpoints();
app.UseResponseCompression();
// 固定内存模式的启用时点；不能等首次打开生产工作台才开始计算新发布范围。
if (!string.Equals(databaseOptions.Provider, "MySql", StringComparison.OrdinalIgnoreCase))
    _ = app.Services.GetRequiredService<IProductionTrackingStore>();
var deployedWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var requestErrorLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("UnhandledRequest");
app.UseExceptionHandler(exceptionHandler => exceptionHandler.Run(async context =>
{
    var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    if (ArchiveBatchPayloadLimit.RejectionMessage(context, exception) is { } archiveRejection)
    {
        await Results.Json(new { message = archiveRejection }, statusCode: StatusCodes.Status413PayloadTooLarge).ExecuteAsync(context);
        return;
    }
    if (exception is not null)
        requestErrorLogger.LogError(exception, "Unhandled request {Method} {Path} (trace {TraceIdentifier})", context.Request.Method, context.Request.Path, context.TraceIdentifier);
    // A connection failure may occur after a write reached the database. Never replay the write here.
    if (exception is MySqlConnector.MySqlException databaseError &&
        (MySqlReadResilience.IsConnectionFailure(databaseError) || MySqlReadResilience.IsCommandTimeout(databaseError)
         || databaseError.InnerException is { } inner && MySqlReadResilience.IsCommandTimeout(inner)))
    {
        var message = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
            ? "数据库暂时无法响应，请稍后刷新重试。"
            : "数据库暂时无法响应，操作结果尚未确认。请先保留当前修改，核对最新数据后再操作。";
        await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: message).ExecuteAsync(context);
        return;
    }
    var status = exception switch
    {
        PdmNotFoundException => StatusCodes.Status404NotFound,
        PdmConflictException => StatusCodes.Status409Conflict,
        ArchiveBatchTemporarilyUnavailableException => StatusCodes.Status503ServiceUnavailable,
        LoginSecurityStateUnavailableException => StatusCodes.Status503ServiceUnavailable,
        CompanyScopeUnavailableException => StatusCodes.Status503ServiceUnavailable,
        PdmRuleException => StatusCodes.Status400BadRequest,
        UnauthorizedAccessException => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status500InternalServerError
    };
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new ProblemDetails
    {
        Status = status,
        Type = exception is PdmReferenceVersionConfirmationException ? "urn:uplm:reference-version-confirmation" : null,
        Title = status == 500 && exception is not UploadStagingException ? "PLM服务发生内部错误" : exception?.Message,
        Detail = status == 500 && !app.Environment.IsDevelopment() ? null : exception?.Message
    });
}));
if (Directory.Exists(deployedWebRoot))
{
    var deployedFiles = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(deployedWebRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = deployedFiles });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = deployedFiles,
        ContentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider
        {
            // Windows PowerShell 5.1 Invoke-RestMethod decodes JSON without a charset as ISO-8859-1 and mangles Chinese text.
            Mappings = { [".zip"] = "application/zip", [".json"] = "application/json; charset=utf-8" }
        },
        OnPrepareResponse = context =>
        {
            var fileName = context.File.Name;
            if (fileName is "index.html" or "review-overlay.html" or "client-bootstrap.json")
            {
                context.Context.Response.Headers.CacheControl = "no-store";
            }
            else if (context.Context.Request.Path.StartsWithSegments("/assets"))
            {
                context.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
        }
    });
}
app.UseCors("PlmClients");
app.UseAuthentication();
app.Use(async (context, next) =>
{
    var headers = context.Request.Headers;
    if (Guid.TryParse(headers[PlmHttpContract.RequestIdHeader].FirstOrDefault(), out var requestId) ||
        Guid.TryParse(headers[PlmHttpContract.LegacyRequestIdHeader].FirstOrDefault(), out requestId))
        context.TraceIdentifier = requestId.ToString("N");
    context.Response.Headers[PlmHttpContract.RequestIdHeader] = context.TraceIdentifier;
    context.Response.Headers[PlmHttpContract.LegacyRequestIdHeader] = context.TraceIdentifier;
    var watch = System.Diagnostics.Stopwatch.StartNew();
    try { await next(context); }
    finally
    {
        if ((headers.ContainsKey(PlmHttpContract.RequestIdHeader) || headers.ContainsKey(PlmHttpContract.LegacyRequestIdHeader)) &&
            !context.Request.Path.StartsWithSegments("/api/client-logs"))
            requestErrorLogger.LogInformation("客户端请求 {Method} {Path} 状态 {Status} 耗时 {Milliseconds}ms (trace {TraceIdentifier})", context.Request.Method, context.Request.Path, context.Response.StatusCode, watch.ElapsedMilliseconds, context.TraceIdentifier);
    }
});
app.UseMiddleware<CompanyContextMiddleware>();
app.UseAuthorization();
app.UseMiddleware<ProjectCenterPermissionMiddleware>();
app.UseMiddleware<FunctionPermissionMiddleware>();
app.UseRateLimiter();
app.MapClientLogs();
app.MapUserTablePreferences();
app.MapNotificationReminderSettings();
app.MapMaterialWatch();
app.MapLoginSecurity();
app.MapDocumentOperationRules();
app.MapArchiveWarningPolicy();
app.MapPdmEndpoints();
app.MapAuthorizationCenter();
app.MapGage();
app.MapDesignToolsEndpoints();
app.MapPreviewWorkbench();
app.MapPdmMaterialEndpoints();
app.MapBomFileEndpoints();
app.MapSparePartEndpoints();
app.MapPurchaseCostEndpoints();
app.MapPurchaseAnalysisEndpoints();
app.MapPdmAi();
app.MapQualityReviewEndpoints();
app.MapPdmInventoryEndpoints();
app.MapPdmProcurementEndpoints();
app.MapU9SyncPolicies();
app.MapStandardLibraryEndpoints();
app.MapStockedMaterialEndpoints();
app.MapStandardStructureEndpoints();
app.MapBrowserCadArchives();
app.MapEngineeringKitEndpoints();
app.MapMaterialRelationEndpoints();
app.MapMaterialBrandEndpoints();
app.MapPdmBomHeaderEndpoints();
app.MapHistoricalBomProtectionEndpoints();
app.MapHistoricalBomJobs();
app.MapHistoricalDetailEndpoints();
app.MapProgramTemplateEndpoints();
app.MapProjectFileEndpoints();
app.MapProjectGalleryEndpoints();
app.MapControlledDocumentRecycleEndpoints();
app.MapProjectContentResetEndpoints();
app.MapU9BomEndpoints();
app.MapReleaseDeliveryEndpoints();
app.MapProductionTrackingEndpoints();
app.MapProductionTrackingSettingsEndpoints();
app.MapProductionMobileEndpoints();
app.MapProductionSupplierEndpoints();
app.MapWorkshopLayoutEndpoints();
app.MapValidationPlanEndpoints();
app.MapWorkflowNotificationEndpoints();
app.MapQualityInspectionEndpoints();
app.MapProcessInspectionEndpoints();
app.MapProjectPlanningEndpoints();
app.MapProjectWorkbenchEndpoints();
app.MapCalendarTodos();
app.MapProjectBudgetEndpoints();
app.MapExpenseRequestEndpoints();
app.MapProjectBonusEndpoints();
app.MapProjectNameplateEndpoints();
app.MapProjectContactInformationEndpoints();
app.MapProjectApplicationEndpoints();
app.MapWorkHoursEndpoints();
app.MapProjectOplEndpoints();
app.MapDingTalkOplEndpoints();
app.MapDingTalkOfficeEndpoints();
app.MapMobileOfficeLayoutEndpoints();
if (Directory.Exists(deployedWebRoot))
{
    app.MapGet("/production-app", () => Results.Redirect("/production-app/index.html"));
    // A catch-all GET route makes ASP.NET return 405 for unknown API writes, even for retired routes.
    // Only serve the SPA when routing found neither a real endpoint nor a method mismatch.
    app.Use(async (context, next) =>
    {
        if (context.GetEndpoint() is not null || !HttpMethods.IsGet(context.Request.Method))
        {
            await next(context);
            return;
        }
        if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/health"))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var relativePath = (context.Request.Path.Value ?? string.Empty).TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var requestedFile = Path.GetFullPath(Path.Combine(deployedWebRoot, relativePath));
        var deployedRootPrefix = Path.GetFullPath(deployedWebRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (requestedFile.StartsWith(deployedRootPrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(requestedFile))
        {
            var contentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
            context.Response.ContentType = contentTypes.TryGetContentType(requestedFile, out var contentType)
                ? contentType
                : "application/octet-stream";
            await context.Response.SendFileAsync(requestedFile);
            return;
        }

        if (Path.HasExtension(relativePath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.SendFileAsync(Path.Combine(deployedWebRoot, "index.html"));
    });
}
try
{
    app.Run();
}
catch (IOException exception)
{
    app.Logger.LogCritical(exception, "PLM API 启动失败，请检查 5080 端口是否已由 UptonPlmApi 或旧版 UptonPdmApi 服务占用。");
    Environment.ExitCode = 1;
}

public partial class Program;
