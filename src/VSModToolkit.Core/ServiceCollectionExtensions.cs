using Microsoft.Extensions.DependencyInjection;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Scaffolding;
using VSModToolkit.Core.Validation;

namespace VSModToolkit.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddVsModToolkitCore(
        this IServiceCollection services,
        string? homeDirectoryOverride = null)
    {
        services.AddSingleton(_ => new ToolkitPaths(homeDirectoryOverride));
        services.AddSingleton<InstallRegistryService>();
        services.AddSingleton<AssetIndexService>();
        services.AddSingleton<ApiIndexService>();
        services.AddSingleton<DecompilerService>();
        services.AddSingleton<ModScaffolderService>();
        services.AddSingleton<ModValidatorService>();
        services.AddSingleton<JsonPatchSimulatorService>();
        return services;
    }
}
