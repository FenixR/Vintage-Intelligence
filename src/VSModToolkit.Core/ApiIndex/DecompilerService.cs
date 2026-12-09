using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.ApiIndex;

public sealed class DecompilerService
{
    public string DecompileType(
        VsInstallProfile profile,
        string fullTypeName,
        string? memberName = null,
        string? assemblyPathOverride = null)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            throw new InvalidOperationException("fullTypeName must not be empty.");
        }

        var assemblyPath = assemblyPathOverride ?? FindAssemblyContainingType(profile, fullTypeName.Trim());
        if (assemblyPath is null || !File.Exists(assemblyPath))
        {
            throw new FileNotFoundException(
                $"Type '{fullTypeName}' was not found in core assemblies of Vintage Story {profile.VersionId}. " +
                "Call vs_search_api first to verify the exact full type name.");
        }

        var resolver = new UniversalAssemblyResolver(
            assemblyPath,
            throwOnError: false,
            targetFramework: profile.Tfm == "unknown" ? null : profile.Tfm);
        resolver.AddSearchDirectory(profile.GamePath);
        var modsDir = Path.Combine(profile.GamePath, "Mods");
        if (Directory.Exists(modsDir)) resolver.AddSearchDirectory(modsDir);
        var libDir = Path.Combine(profile.GamePath, "Lib");
        if (Directory.Exists(libDir)) resolver.AddSearchDirectory(libDir);

        var settings = new DecompilerSettings(LanguageVersion.Latest)
        {
            ThrowOnAssemblyResolveErrors = false,
            ShowXmlDocumentation = true
        };

        using var peFile = new PEFile(assemblyPath);
        var decompiler = new CSharpDecompiler(peFile, resolver, settings);
        var resolvedFullName = new FullTypeName(fullTypeName.Trim());

        if (string.IsNullOrWhiteSpace(memberName))
        {
            return decompiler.DecompileTypeAsString(resolvedFullName);
        }

        var typeDef = decompiler.TypeSystem.FindType(resolvedFullName).GetDefinition()
            ?? throw new InvalidOperationException($"Type '{fullTypeName}' could not be resolved in '{Path.GetFileName(assemblyPath)}'.");

        var matchingHandles = typeDef.Members
            .Where(m => string.Equals(m.Name, memberName.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(m => m.MetadataToken)
            .Where(h => !h.IsNil)
            .ToList();

        if (matchingHandles.Count == 0)
        {
            var available = string.Join(", ", typeDef.Members.Select(m => m.Name).Distinct().Take(30));
            throw new InvalidOperationException(
                $"Member '{memberName}' not found on '{fullTypeName}'. Available members: {available}");
        }

        return decompiler.DecompileAsString(matchingHandles);
    }

    private static string? FindAssemblyContainingType(VsInstallProfile profile, string fullTypeName)
    {
        foreach (var dllPath in ApiIndexService.GetCoreAssemblyPaths(profile))
        {
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var mr = pe.GetMetadataReader();
                foreach (var tdh in mr.TypeDefinitions)
                {
                    var td = mr.GetTypeDefinition(tdh);
                    var ns = mr.GetString(td.Namespace);
                    var name = mr.GetString(td.Name);
                    var full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                    if (string.Equals(full, fullTypeName, StringComparison.OrdinalIgnoreCase))
                    {
                        return dllPath;
                    }
                }
            }
            catch { }
        }
        return null;
    }
}
