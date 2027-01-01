using AIMRAN_Data_Science_Lab.Services;
using AIMRAN_Data_Science_Lab.Services.Agent;
using AIMRAN_Data_Science_Lab.Services.Marketplace;
using AIMRAN_Data_Science_Lab.Services.Agent.Chat;
using AIMRAN_Data_Science_Lab.Services.Agent.Mcp;
using AIMRAN_Data_Science_Lab.Services.Auth;
using AIMRAN_Data_Science_Lab.Services.Azure;
using AIMRAN_Data_Science_Lab.Services.Local;
using AIMRAN_Data_Science_Lab.Services.Sqlite;
using AIMRAN_Data_Science_Lab.Services.Collaboration;
using AIMRAN_Data_Science_Lab.Services.Notifications;
using AimranDataScienceLab.Engine.Data;
using AimranDataScienceLab.Gateway;
using AimranDataScienceLab.Gateway.Clients;
using AimranDataScienceLab.Core;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AimranDataScienceLab.Engine;

/// <summary>
/// One-call registration of every AIMRAN Data Science Lab service.
/// Used by both the MAUI Blazor Hybrid host and the Blazor Server Web host
/// so the service graph is identical in both deployment targets.
/// </summary>
public static class DataScienceLabServiceExtensions
{
    /// <summary>
    /// Register the full AIMRAN Data Science Lab service stack:
    /// Engine core, SQLite persistence, data cleaning, dataset versioning,
    /// Azure cloud services, the Python/Rust service gateway, and the plugin manager.
    /// </summary>
    public static IServiceCollection AddAimranDataScienceLab(
        this IServiceCollection services,
        Action<EngineOptions>? configureEngine = null,
        Action<Gateway.Configuration.GatewayOptions>? configureGateway = null)
    {
        // ── Engine Core ──────────────────────────────────────────────────
        services.AddAimranEngine(configureEngine);
        services.AddSingleton<RuntimeMonitor>();

        // ── SQLite Persistence Layer ─────────────────────────────────────
        services.AddSingleton<SqliteConnectionFactory>(_ =>
        {
            var factory = new SqliteConnectionFactory();
            try
            {
                DatabaseInitializer.Initialize(factory);
                return factory;
            }
            catch
            {
                factory.Dispose();
                throw;
            }
        });

        // The folder that holds the lab's files. AI and the engines can't open anything outside it.
        services.AddSingleton(_ => new LabWorkspace());

        // Core services — SQLite-backed (persistent)
        services.AddSingleton<IProjectService, SqliteProjectService>();
        services.AddSingleton<IDatasetService, SqliteDatasetService>();
        services.AddSingleton<IExperimentService, SqliteExperimentService>();
        services.AddSingleton<IModelService, SqliteModelService>();
        services.AddSingleton<Deletions>();

        // ── Resource Monitoring (real-time system metrics) ───────────────
        services.AddSingleton<IResourceMonitorService, LocalResourceMonitorService>();

        // ── Data Cleaning Services ───────────────────────────────────────
        services.AddSingleton<IDataProfilingService, LocalDataProfilingService>();
        services.AddSingleton<IOutlierDetectionService, LocalOutlierDetectionService>();
        services.AddSingleton<AIMRAN_Data_Science_Lab.Services.MachineLearning.IModelTraining, AIMRAN_Data_Science_Lab.Services.MachineLearning.ModelTraining>();
        services.AddSingleton<IDataCleaningService, LocalDataCleaningService>();
        services.AddSingleton<ICleaningRuleService, LocalCleaningRuleService>();

        // ── Dataset Versioning ───────────────────────────────────────────
        services.AddSingleton<IDatasetStorageProvider, LocalDatasetStorageProvider>();
        services.AddSingleton<IDeltaEngine, LocalDeltaEngine>();
        services.AddSingleton<IDatasetVersionService, LocalDatasetVersionService>();

        // ── Authentication & Authorization ────────────────────────────
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddScoped<LocalAuthService>();
        services.AddScoped<CollaborationSession>();
        services.AddScoped<IAuthService>(sp => sp.GetRequiredService<LocalAuthService>());
        services.AddScoped<IAccountManagement>(sp => sp.GetRequiredService<LocalAuthService>());
        services.AddScoped<AuthenticationStateProvider, AimranAuthStateProvider>();
        services.AddScoped<IEngineTokenProvider, AuthenticatedTokenProvider>();
        services.AddAuthorizationCore();

        // ── Authorization, Audit, Security ───────────────────────────────
        services.AddScoped<IAuthorizationService, LocalAuthorizationService>();
        services.AddScoped<IAuditService, LocalAuditService>();
        services.AddScoped<IExecutionSandbox, SecureExecutionService>();
        services.AddSingleton<IRateLimiter, InMemoryRateLimiter>();
        services.AddSingleton<ISecretStore, LocalSecretStore>();
        services.AddScoped<ISessionManager, SessionManager>();

        // ── Azure Cloud Services ─────────────────────────────────────
        services.AddSingleton<IAzureConfigService, AzureConfigService>();
        services.AddSingleton<IAzureStorageService, AzureStorageService>();
        services.AddSingleton<IAzureMlService, AzureMlService>();

        // ── Service Gateway Layer (Python AI Engine + Rust Resource Engine)
        services.AddAimranGateway(configureGateway);

        // ── Gateway-Backed Services (code execution, packages, visualization) ─
        services.AddSingleton(lab => new ScriptRunner((lab.GetService<IEngineManager>() as EngineManager)?.EngineRoot, lab.GetRequiredService<LabWorkspace>().Root));
        services.AddSingleton<IPythonExecutionService, GatewayPythonExecutionService>();
        services.AddSingleton<IRExecutionService, GatewayRExecutionService>();
        services.AddSingleton<IPackageManagerService, GatewayPackageManagerService>();
        services.AddSingleton<IVisualizationService, GatewayVisualizationService>();

        // ── Plugin Manager ───────────────────────────────────────────────
        services.AddSingleton<IPluginManagerService, LocalPluginManagerService>();

        // ── Extension System ─────────────────────────────────────────────
        services.AddSingleton<IExtensionManagerService, LocalExtensionManagerService>();

        // ── AI control ───────────────────────────────────────────────────
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ActivityLog>();
        services.AddSingleton<LabChanges>();
        services.AddSingleton<UndoStore>();
        services.AddSingleton<LabCalls>();
        services.AddSingleton<LabPresence>();
        foreach (var tool in LabTools.All) services.AddSingleton(tool);
        services.AddSingleton<LabToolCatalog>();
        services.AddSingleton<ToolServers>();
        var market = MarketplaceHttp.Client();
        services.AddSingleton(new ToolServerRegistry(market));
        services.AddSingleton(new PythonPackageIndex(market));
        services.AddSingleton(new OpenVsx(market));
        services.AddSingleton(lab => new HuggingFaceModels(market, lab.GetRequiredService<LabWorkspace>()));
        services.AddSingleton<LabToolRunner>();
        services.AddSingleton<LabConnections>();
        services.AddSingleton<LabMcpServer>();
        services.AddSingleton<LabConnectionTest>();
        services.AddScoped<LabWindow>();
        services.AddSingleton<ChatKeys>();
        var web = ChatHttp.Client(); // One for all: connections are shared, sign-ins go with each request.
        var ollama = new OllamaChat(web, Environment.GetEnvironmentVariable("OLLAMA_HOST"));
        services.AddSingleton(ollama);
        services.AddSingleton<IChatProvider>(ollama);
        services.AddSingleton<IChatProvider>(new ClaudeChat(web));
        services.AddSingleton<IChatProvider>(new OpenAiChat(web));
        services.AddSingleton<IChatProvider>(new GeminiChat(web));
        services.AddScoped<LabChat>();

        // ── Administration ───────────────────────────────────────────────
        services.AddScoped<IAdminService, LocalAdminService>();

        // ── Collaboration & Notifications ─────────────────────────────────
        services.AddSingleton<IPresenceService, PresenceService>();
        services.AddSingleton<ICollaborationService, CollaborationService>();
        services.AddSingleton<IConflictResolutionService, ConflictResolutionService>();
        services.AddSingleton<IRealTimeNotificationService, RealTimeNotificationService>();

        return services;
    }
}
