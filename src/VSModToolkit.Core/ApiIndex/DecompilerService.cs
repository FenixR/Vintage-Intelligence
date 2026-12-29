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
            throw new InvalidOperationException("fullTypeName must not be empty.");

        var (assemblyPath, canonicalName) = ResolveAssemblyAndType(profile, fullTypeName.Trim(), assemblyPathOverride);
        if (assemblyPath is null || !File.Exists(assemblyPath))
        {
            var hints = assemblyPathOverride is null
                ? SuggestCoreTypes(fullTypeName.Trim(), CollectCoreTypeNames(profile), 5)
                : Array.Empty<string>();
            var hintSuffix = hints.Count > 0 ? $" Did you mean: {string.Join(", ", hints)}?" : "";
            throw new FileNotFoundException(
                $"Type '{fullTypeName}' was not found in core assemblies of Vintage Story {profile.VersionId}. " +
                $"Call vs_search_api first to verify the exact full type name.{hintSuffix}");
        }

        using var peFile = new PEFile(assemblyPath);
        var decompiler = CreateDecompiler(profile, assemblyPath, peFile);
        var resolvedFullName = new FullTypeName(canonicalName);

        return string.IsNullOrWhiteSpace(memberName)
            ? decompiler.DecompileTypeAsString(resolvedFullName)
            : DecompileMember(decompiler, assemblyPath, fullTypeName, resolvedFullName, memberName.Trim());
    }

    private static (string? AssemblyPath, string CanonicalName) ResolveAssemblyAndType(
        VsInstallProfile profile,
        string canonicalName,
        string? assemblyPathOverride)
    {
        if (assemblyPathOverride is not null)
            return (assemblyPathOverride, canonicalName);

        var found = FindAssemblyContainingType(profile, canonicalName);
        return found is null ? (null, canonicalName) : (found.Value.AssemblyPath, found.Value.CanonicalFullTypeName);
    }

    private static CSharpDecompiler CreateDecompiler(VsInstallProfile profile, string assemblyPath, PEFile peFile)
    {
        var resolver = new UniversalAssemblyResolver(
            assemblyPath,
            throwOnError: false,
            targetFramework: profile.Tfm == "unknown" ? null : profile.Tfm);
        resolver.AddSearchDirectory(profile.GamePath);
        AddDirectoryIfExists(resolver, Path.Combine(profile.GamePath, "Mods"));
        AddDirectoryIfExists(resolver, Path.Combine(profile.GamePath, "Lib"));

        var settings = new DecompilerSettings(LanguageVersion.Latest)
        {
            ThrowOnAssemblyResolveErrors = false,
            ShowXmlDocumentation = true
        };
        return new CSharpDecompiler(peFile, resolver, settings);
    }

    private static void AddDirectoryIfExists(UniversalAssemblyResolver resolver, string dir)
    {
        if (Directory.Exists(dir)) resolver.AddSearchDirectory(dir);
    }

    private static string DecompileMember(
        CSharpDecompiler decompiler,
        string assemblyPath,
        string fullTypeName,
        FullTypeName resolvedFullName,
        string memberName)
    {
        var typeDef = decompiler.TypeSystem.FindType(resolvedFullName).GetDefinition()
            ?? throw new InvalidOperationException($"Type '{fullTypeName}' could not be resolved in '{Path.GetFileName(assemblyPath)}'.");

        var matchingHandles = typeDef.Members
            .Where(m => string.Equals(m.Name, memberName, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.MetadataToken)
            .Where(h => !h.IsNil)
            .ToList();

        if (matchingHandles.Count == 0)
        {
            var inherited = FindInheritedMemberHandles(typeDef, memberName);
            if (inherited is not null)
                return $"// Declared on {inherited.Value.DeclaringType}\n{decompiler.DecompileAsString(inherited.Value.Handles)}";

            var memberNames = typeDef.Members.Select(m => m.Name).Where(n => n != ".ctor").Distinct().ToList();
            var allMemberNames = typeDef.GetAllBaseTypeDefinitions()
                .SelectMany(b => b.Members.Select(m => m.Name))
                .Where(n => n != ".ctor")
                .Distinct()
                .ToList();
            if (memberNames.Count == 0)
                memberNames = allMemberNames;
            var suggestions = FuzzySuggester.Suggest(memberName, allMemberNames, 5);
            var hint = suggestions.Count > 0 ? $" Did you mean: {string.Join(", ", suggestions)}?" : "";
            var available = string.Join(", ", memberNames.Take(30));
            throw new InvalidOperationException($"Member '{memberName}' not found on '{fullTypeName}'.{hint} Available members: {available}");
        }

        return decompiler.DecompileAsString(matchingHandles);
    }

    private static (string DeclaringType, List<EntityHandle> Handles)? FindInheritedMemberHandles(
        ITypeDefinition typeDef,
        string memberName)
    {
        foreach (var baseDef in typeDef.GetAllBaseTypeDefinitions())
        {
            if (baseDef == typeDef) continue;
            var handles = baseDef.Members
                .Where(m => string.Equals(m.Name, memberName, StringComparison.OrdinalIgnoreCase))
                .Select(m => m.MetadataToken)
                .Where(h => !h.IsNil)
                .ToList();
            if (handles.Count > 0)
                return (baseDef.FullName, handles);
        }
        return null;
    }

    internal static IReadOnlyList<string> SuggestCoreTypes(string requested, IReadOnlyCollection<string> candidates, int maxCount)
    {
        var shortName = requested.Contains('.') ? requested[(requested.LastIndexOf('.') + 1)..] : requested;
        var suffix = "." + shortName;
        var exactShort = candidates
            .Where(c => string.Equals(c, shortName, StringComparison.OrdinalIgnoreCase) ||
                        c.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
        if (exactShort.Count == maxCount)
            return exactShort;

        return exactShort
            .Concat(FuzzySuggester.Suggest(requested, candidates, maxCount))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    internal static List<string> CollectCoreTypeNames(VsInstallProfile profile)
    {
        var names = new List<string>();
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
                    var (_, full, _) = ApiIndexService.BuildFullTypeName(mr, mr.GetTypeDefinition(tdh));
                    if (!string.IsNullOrWhiteSpace(full) && !full.StartsWith('<'))
                        names.Add(full);
                }
            }
            catch { }
        }
        return names;
    }

    internal static (string AssemblyPath, string CanonicalFullTypeName)? FindAssemblyContainingType(
        VsInstallProfile profile,
        string typeOrFullName)
    {
        (string AssemblyPath, string CanonicalFullTypeName)? shortMatch = null;
        foreach (var dllPath in ApiIndexService.GetCoreAssemblyPaths(profile))
        {
            var (exact, shortHit) = SearchAssemblyForType(dllPath, typeOrFullName);
            if (exact is not null) return exact;
            shortMatch ??= shortHit;
        }
        return shortMatch;
    }

    private static ((string AssemblyPath, string CanonicalFullTypeName)? Exact, (string AssemblyPath, string CanonicalFullTypeName)? ShortMatch)
        SearchAssemblyForType(string dllPath, string typeOrFullName)
    {
        (string AssemblyPath, string CanonicalFullTypeName)? shortMatch = null;
        try
        {
            using var fs = File.OpenRead(dllPath);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return (null, null);

            var mr = pe.GetMetadataReader();
            foreach (var tdh in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(tdh);
                var (_, full, _) = ApiIndexService.BuildFullTypeName(mr, td);
                if (string.Equals(full, typeOrFullName, StringComparison.OrdinalIgnoreCase))
                    return ((dllPath, full), shortMatch);
                if (shortMatch is null && string.Equals(mr.GetString(td.Name), typeOrFullName, StringComparison.OrdinalIgnoreCase))
                    shortMatch = (dllPath, full);
            }
        }
        catch { }
        return (null, shortMatch);
    }
}
