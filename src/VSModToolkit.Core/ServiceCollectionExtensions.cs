using Microsoft.Extensions.DependencyInjection;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.DebugBridge;
using VSModToolkit.Core.Export;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Logging;
using VSModToolkit.Core.Packaging;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Porting;
using VSModToolkit.Core.Scaffolding;
using VSModToolkit.Core.Smoke;
using VSModToolkit.Core.Validation;

namespace VSModToolkit.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVsModToolkitCore(
        this IServiceCollection services,
        string? homeDirectoryOverride = null)
    {
        services.AddSingleton(_ => new ToolkitPaths(homeDirectoryOverride));
        services.AddSingleton<StorageHygieneService>();
        services.AddSingleton<InstallRegistryService>();
        services.AddSingleton<AssetIndexService>();
        services.AddSingleton<ApiIndexService>();
        services.AddSingleton<DecompilerService>();
        services.AddSingleton<ModScaffolderService>();
        services.AddSingleton<ModValidatorService>();
        services.AddSingleton<ModPackagerService>();
        services.AddSingleton<JsonPatchSimulatorService>();
        services.AddSingleton<MergedAssetExportService>();
        services.AddSingleton<LogAnalyzerService>();
        services.AddSingleton<ISmokeProcessRunner, SystemSmokeProcessRunner>();
        services.AddSingleton<SandboxSmokeRunnerService>();
        services.AddSingleton<IDebugBridgeHttpClient, LoopbackDebugBridgeHttpClient>();
        services.AddSingleton<IDebugProcessLauncher, SystemDebugProcessLauncher>();
        services.AddSingleton<DebugBridgeSessionService>();
        services.AddSingleton<ModPortingAuditor>();
        services.AddSingleton<VersionDiffService>();
        return services;
    }
}
