using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Scaffolding;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class ScaffoldTools(ModScaffolderService scaffolder)
{
    [McpServerTool(Name = "vs_scaffold_mod", Title = "Scaffold Vintage Story Mod Project")]
    [Description(
        "Create a clean Vintage Story mod project from embedded Tier 1-6 templates ('theme', 'content', or 'code' targeting net10.0). " +
        "Validates ModID (^[a-z][a-z0-9]*$), enforces <Private>false</Private> on game DLL references, isolates Server-side code mods from client namespaces, " +
        "and optionally wires Harmony with world-reload-safe Dispose() unpatching.")]
    public string ScaffoldMod(
        [Description("Target directory where mod files will be created.")] string outputDirectory,
        [Description("Mod ID matching ^[a-z][a-z0-9]*$ (lowercase ASCII letters and digits, starting with a letter).")] string modId,
        [Description("Human-readable mod display name (defaults to modId).")] string? modName = null,
        [Description("Template tier: 'theme', 'content' (default), or 'code'.")] string templateType = "content",
        [Description("Target app side: 'Universal' (default), 'Client', or 'Server'.")] string side = "Universal",
        [Description("Initial SemVer mod version (default '1.0.0').")] string modVersion = "1.0.0",
        [Description("Mod author name (default 'ModAuthor').")] string author = "ModAuthor",
        [Description("Short mod description.")] string description = "",
        [Description("Include 0Harmony reference and Dispose()-safe PatchAll/UnpatchAll boilerplate (code template only).")] bool includeHarmony = false,
        [Description("Allow overwriting existing files in outputDirectory (default false).")] bool overwrite = false,
        [Description("Include protobuf-net reference, [ProtoContract] config DTO, shared channel registration, and server-authoritative PlayerNowPlaying config sync boilerplate (code template only).")] bool includeNetworking = false)
    {
        try
        {
            var result = scaffolder.Scaffold(BuildScaffoldRequest(
                outputDirectory, modId, modName, templateType, side, modVersion, author, description,
                includeHarmony, overwrite, includeNetworking));
            return FormatResult(result);
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }

    private static ScaffoldRequest BuildScaffoldRequest(
        string outputDirectory, string modId, string? modName, string? templateType, string? side,
        string? modVersion, string? author, string? description, bool includeHarmony, bool overwrite, bool includeNetworking) =>
        new(outputDirectory, modId, modName ?? modId, templateType ?? "content", side ?? "Universal",
            modVersion ?? "1.0.0", author ?? "ModAuthor", description ?? "", includeHarmony, overwrite, includeNetworking);

    internal static string FormatResult(ScaffoldResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Scaffolded Vintage Story '{result.TemplateType}' mod '{result.ModId}' (side: {result.Side}) in '{result.OutputDirectory}':");
        foreach (var file in result.CreatedFiles)
        {
            sb.AppendLine($"- {Path.GetRelativePath(result.OutputDirectory, file).Replace('\\', '/')}");
        }
        return sb.ToString().TrimEnd();
    }
}
