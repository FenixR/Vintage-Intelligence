using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using VSModToolkit.Core.Packaging;

namespace VSModToolkit.Core.Tools;

[McpServerToolType]
public sealed class PackagingTools
{
    private readonly ModPackagerService _packager;

    public PackagingTools(ModPackagerService packager)
    {
        _packager = packager;
    }

    [McpServerTool(Name = "vs_package_mod", Title = "Package a Vintage Story Mod into a Clean Release .zip")]
    [Description(
        "Validate (optional), compile C# .csproj (optional), exclude dev files and game-provided DLLs, " +
        "verify root modinfo.json, and emit '<modId>-<version>.zip' with SHA-256 and file counts.")]
    public string PackageMod(
        [Description("Path to the source mod directory containing root modinfo.json.")] string modPath,
        [Description("Optional output .zip file path or target directory (defaults to parent of modPath; must not be inside modPath or game install).")] string? outputPath = null,
        [Description("Optional registered Vintage Story version or alias for build/validation.")] string? version = null,
        [Description("If true (default), compile any top-level .csproj in Release mode and include only non-game DLLs.")] bool buildCode = true,
        [Description("If true (default), run vs_validate_mod first and abort if any errors are found.")] bool validateFirst = true,
        [Description("If true, include .pdb debug symbol files (default false).")] bool includePdb = false,
        [Description("If true, overwrite an existing output .zip file (default false).")] bool overwrite = false)
    {
        try
        {
            var report = _packager.PackageMod(new ModPackageRequest(
                ModPath: modPath,
                OutputPath: outputPath,
                Version: version,
                BuildCode: buildCode,
                ValidateFirst: validateFirst,
                IncludePdb: includePdb,
                Overwrite: overwrite));

            var sb = new StringBuilder();
            var status = report.IsSuccess ? "PASS" : "FAIL";
            sb.AppendLine($"[{status} | {report.ModId} v{report.ModVersion} | Included: {report.IncludedFileCount} | Excluded: {report.ExcludedFileCount} | Validation: {report.ValidationErrorCount}E/{report.ValidationWarningCount}W]");
            if (report.IsSuccess)
            {
                sb.AppendLine($"Archive: {report.OutputZipPath}");
                sb.AppendLine($"Size: {report.SizeBytes} bytes | SHA-256: {report.Sha256}");
            }
            sb.AppendLine(report.SummaryMessage);
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"ERROR: {ex.Message}";
        }
    }
}
