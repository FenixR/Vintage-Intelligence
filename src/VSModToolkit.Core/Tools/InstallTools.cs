using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class InstallTools
{
    private readonly InstallRegistryService _registry;

    public InstallTools(InstallRegistryService registry)
    {
        _registry = registry;
    }

    [McpServerTool(Name = "vs_list_installs", Title = "List Registered Vintage Story Installs")]
    [Description(
        "List all locally registered Vintage Story game installations, their detected .NET TFM, API version, data/mod paths, and cache status. " +
        "Call this first if unsure which game version is active; call vs_register_install to add a local game folder.")]
    public string ListInstalls()
    {
        var installs = _registry.ListInstalls();
        var defaultId = _registry.GetDefaultVersionId();
        var envInstall = _registry.TryGetEnvironmentInstall();

        if (installs.Count == 0 && envInstall is null)
        {
            return $"No Vintage Story installations registered in '{_registry.Paths.InstallsFilePath}'. " +
                   "Run vs_register_install with a local folder containing VintagestoryAPI.dll.";
        }

        var sb = new StringBuilder();
        sb.AppendLine("| Default | Version | Alias | TFM | API | Game Path | Mod Paths |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- |");
        if (installs.Count == 0 && envInstall is not null)
        {
            var mods = envInstall.ModPaths.Count == 0 ? "-" : string.Join("; ", envInstall.ModPaths);
            sb.AppendLine($"| env | {envInstall.VersionId} | env (VINTAGE_STORY) | {envInstall.Tfm} | {envInstall.ApiFileVersion} | {envInstall.GamePath} | {mods} |");
            sb.AppendLine();
            sb.Append($"Note: 0 persisted installs in '{_registry.Paths.InstallsFilePath}'; using VINTAGE_STORY env fallback. Run vs_register_install to persist.");
            return sb.ToString().TrimEnd();
        }

        foreach (var i in installs)
        {
            var def = string.Equals(i.VersionId, defaultId, StringComparison.OrdinalIgnoreCase) ? "*" : "";
            var mods = i.ModPaths.Count == 0 ? "-" : string.Join("; ", i.ModPaths);
            sb.AppendLine($"| {def} | {i.VersionId} | {i.Alias ?? "-"} | {i.Tfm} | {i.ApiFileVersion} | {i.GamePath} | {mods} |");
        }
        if (envInstall is not null)
        {
            sb.AppendLine();
            sb.Append($"VINTAGE_STORY env: {envInstall.VersionId} ({envInstall.GamePath})");
        }
        return sb.ToString().TrimEnd();
    }

    [McpServerTool(Name = "vs_register_install", Title = "Register Vintage Story Install")]
    [Description(
        "Register or update a local Vintage Story installation folder (must contain VintagestoryAPI.dll). " +
        "Auto-detects game version, .NET TFM, sibling Data folder, and Mods paths. " +
        "Args: gamePath (required local path), alias (optional short name like 'pre123' or 'stable'), " +
        "defaultDataPath (optional Data folder), modPathsCsv (optional semicolon-separated mod folders), setAsDefault (bool).")]
    public string RegisterInstall(
        [Description("Absolute path to Vintage Story folder containing VintagestoryAPI.dll.")] string gamePath,
        [Description("Optional short alias such as 'pre123' or 'stable'.")] string? alias = null,
        [Description("Optional path to Vintage Story Data directory.")] string? defaultDataPath = null,
        [Description("Optional semicolon-separated list of Mods folders to associate with this install.")] string? modPathsCsv = null,
        [Description("Set this install as the default active version.")] bool setAsDefault = false)
    {
        try
        {
            IEnumerable<string>? modPaths = string.IsNullOrWhiteSpace(modPathsCsv)
                ? null
                : modPathsCsv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var profile = _registry.RegisterInstall(gamePath, alias, defaultDataPath, modPaths, setAsDefault);
            return $"Registered Vintage Story {profile.VersionId} (alias: {profile.Alias ?? "-"}, TFM: {profile.Tfm}, API: {profile.ApiFileVersion})\n" +
                   $"GamePath: {profile.GamePath}\n" +
                   $"DataPath: {profile.DefaultDataPath ?? "-"}\n" +
                   $"ModPaths: {(profile.ModPaths.Count == 0 ? "-" : string.Join("; ", profile.ModPaths))}";
        }
        catch (InvalidOperationException ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
