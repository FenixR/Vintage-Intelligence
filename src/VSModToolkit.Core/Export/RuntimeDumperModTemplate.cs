using VSModToolkit.Core.InstallRegistry;

namespace VSModToolkit.Core.Export;

public static class RuntimeDumperModTemplate
{
    public const string ModId = "vsmodtoolkitdumper";
    public const string AssemblyName = "VSModToolkitDumper";

    public static string BuildModInfoJson() => """
        {
          "type": "code",
          "modid": "vsmodtoolkitdumper",
          "name": "VSModToolkit Runtime Asset Dumper",
          "authors": ["VSModToolkit"],
          "description": "Temporary local-only runtime asset and registry snapshot exporter.",
          "version": "1.0.0",
          "side": "Universal"
        }
        """;

    public static string BuildCsproj(VsInstallProfile profile)
    {
        var tfm = string.IsNullOrWhiteSpace(profile.Tfm) ? "net8.0" : profile.Tfm.Trim();
        var gamePath = EscapeXml(profile.GamePath);
        var newtonsoftPath = Path.Combine(profile.GamePath, "Lib", "Newtonsoft.Json.dll");
        var newtonsoftRef = File.Exists(newtonsoftPath)
            ? $"""
                <Reference Include="Newtonsoft.Json">
                  <HintPath>{EscapeXml(newtonsoftPath)}</HintPath>
                  <Private>false</Private>
                </Reference>
              """
            : "";

        return $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{EscapeXml(tfm)}</TargetFramework>
                <LangVersion>latest</LangVersion>
                <Nullable>disable</Nullable>
                <ImplicitUsings>false</ImplicitUsings>
                <AssemblyName>{AssemblyName}</AssemblyName>
                <EnableDynamicLoading>true</EnableDynamicLoading>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="VintagestoryAPI">
                  <HintPath>{gamePath}\VintagestoryAPI.dll</HintPath>
                  <Private>false</Private>
                </Reference>
            {newtonsoftRef}
              </ItemGroup>
            </Project>
            """;
    }

    // Written conservatively with VS 1.18–1.23 stable APIs (no newer overload dependencies).
    public static string BuildSourceCode() => """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Linq;
        using System.Text;
        using Newtonsoft.Json;
        using Vintagestory.API.Client;
        using Vintagestory.API.Common;
        using Vintagestory.API.Server;

        namespace VSModToolkitDumper
        {
            public sealed class AssetDumperModSystem : ModSystem
            {
                private bool _dumped;
                private ICoreAPI _api;

                public override double ExecuteOrder()
                {
                    return double.MaxValue;
                }

                public override void AssetsFinalize(ICoreAPI api)
                {
                    _api = api;
                    // Fallback: if RunGame/LevelFinalize never fires (e.g. early stop), still have api reference.
                    TryDumpIfRequested(api, "AssetsFinalize");
                }

                public override void StartServerSide(ICoreServerAPI api)
                {
                    _api = api;
                    api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () => TryDumpOnce(api, "RunGame"));
                }

                public override void StartClientSide(ICoreClientAPI api)
                {
                    _api = api;
                    api.Event.LevelFinalize += () => TryDumpOnce(api, "LevelFinalize");
                }

                private void TryDumpIfRequested(ICoreAPI api, string phase)
                {
                    var onlyFinalize = Environment.GetEnvironmentVariable("VSMOD_DUMP_PHASE");
                    if (string.Equals(onlyFinalize, "AssetsFinalize", StringComparison.OrdinalIgnoreCase))
                    {
                        TryDumpOnce(api, phase);
                    }
                }

                private void TryDumpOnce(ICoreAPI api, string phase)
                {
                    if (_dumped) return;
                    _dumped = true;

                    var outDir = Environment.GetEnvironmentVariable("VSMOD_DUMP_DIR");
                    if (string.IsNullOrWhiteSpace(outDir)) return;

                    var includeVanilla = string.Equals(
                        Environment.GetEnvironmentVariable("VSMOD_DUMP_INCLUDE_VANILLA"),
                        "1",
                        StringComparison.OrdinalIgnoreCase);

                    var gamePath = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

                    int assetsWritten = 0;
                    int blocksCount = 0;
                    int itemsCount = 0;
                    int entitiesCount = 0;
                    int recipesCount = 0;
                    var utf8NoBom = new UTF8Encoding(false);

                    try
                    {
                        Directory.CreateDirectory(outDir);
                        var assetsRoot = Path.Combine(outDir, "assets");
                        Directory.CreateDirectory(assetsRoot);

                        var allAssets = api.Assets.AllAssets;
                        if (allAssets != null)
                        {
                            foreach (var kv in allAssets)
                            {
                                var loc = kv.Key;
                                var asset = kv.Value;
                                if (loc == null || asset == null) continue;
                                if (!loc.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;

                                bool isVanilla = IsVanillaAsset(asset, gamePath);
                                if (isVanilla && !includeVanilla) continue;

                                byte[] data = asset.Data;
                                if (data == null || data.Length == 0) continue;

                                var dest = Path.Combine(assetsRoot, SanitizeSegment(loc.Domain), loc.Path.Replace('/', Path.DirectorySeparatorChar));
                                var parent = Path.GetDirectoryName(dest);
                                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                File.WriteAllBytes(dest, data);
                                assetsWritten++;
                            }
                        }

                        var regRoot = Path.Combine(outDir, "registry");
                        Directory.CreateDirectory(regRoot);

                        if (api.World != null)
                        {
                            var blocks = new List<object>();
                            if (api.World.Blocks != null)
                            {
                                foreach (var b in api.World.Blocks)
                                {
                                    if (b == null || b.Code == null) continue;
                                    blocks.Add(new
                                    {
                                        code = b.Code.ToString(),
                                        cls = b.Class,
                                        variant = b.Variant,
                                        behaviors = b.BlockBehaviors?.Select(x => x?.GetType().Name).Where(x => x != null).ToList(),
                                        attributes = b.Attributes?.Token?.ToString(Formatting.None),
                                        creativeTabs = b.CreativeInventoryTabs,
                                        dropCount = b.Drops?.Length ?? 0
                                    });
                                }
                            }
                            blocksCount = blocks.Count;
                            File.WriteAllText(Path.Combine(regRoot, "blocks.json"), JsonConvert.SerializeObject(blocks, Formatting.Indented), utf8NoBom);

                            var items = new List<object>();
                            if (api.World.Items != null)
                            {
                                foreach (var it in api.World.Items)
                                {
                                    if (it == null || it.Code == null) continue;
                                    items.Add(new
                                    {
                                        code = it.Code.ToString(),
                                        cls = it.Class,
                                        variant = it.Variant,
                                        behaviors = it.CollectibleBehaviors?.Select(x => x?.GetType().Name).Where(x => x != null).ToList(),
                                        attributes = it.Attributes?.Token?.ToString(Formatting.None),
                                        creativeTabs = it.CreativeInventoryTabs
                                    });
                                }
                            }
                            itemsCount = items.Count;
                            File.WriteAllText(Path.Combine(regRoot, "items.json"), JsonConvert.SerializeObject(items, Formatting.Indented), utf8NoBom);

                            var entities = new List<object>();
                            if (api.World.EntityTypes != null)
                            {
                                foreach (var et in api.World.EntityTypes)
                                {
                                    if (et == null || et.Code == null) continue;
                                    entities.Add(new
                                    {
                                        code = et.Code.ToString(),
                                        cls = et.Class,
                                        attributes = et.Attributes?.Token?.ToString(Formatting.None)
                                    });
                                }
                            }
                            entitiesCount = entities.Count;
                            File.WriteAllText(Path.Combine(regRoot, "entities.json"), JsonConvert.SerializeObject(entities, Formatting.Indented), utf8NoBom);

                            var recipes = new List<object>();
                            if (api.World.GridRecipes != null)
                            {
                                foreach (var r in api.World.GridRecipes)
                                {
                                    if (r == null) continue;
                                    recipes.Add(new
                                    {
                                        name = r.Name?.ToString(),
                                        output = r.Output?.Code?.ToString(),
                                        quantity = r.Output?.Quantity ?? 0,
                                        width = r.Width,
                                        height = r.Height,
                                        pattern = r.IngredientPattern
                                    });
                                }
                            }
                            recipesCount = recipes.Count;
                            File.WriteAllText(Path.Combine(regRoot, "grid-recipes.json"), JsonConvert.SerializeObject(recipes, Formatting.Indented), utf8NoBom);
                        }

                        var status = new
                        {
                            ok = true,
                            phase,
                            side = api.Side.ToString(),
                            assetsWritten,
                            blocksCount,
                            itemsCount,
                            entitiesCount,
                            recipesCount,
                            includeVanilla,
                            timestampUtc = DateTimeOffset.UtcNow.ToString("O")
                        };

                        var statusPath = Path.Combine(outDir, "_dumper_status.json");
                        var tmp = statusPath + ".tmp";
                        File.WriteAllText(tmp, JsonConvert.SerializeObject(status, Formatting.Indented), utf8NoBom);
                        File.Move(tmp, statusPath, true);
                        api.Logger.Notification($"[VSModToolkitDumper] Exported {assetsWritten} JSON assets and registry snapshots ({blocksCount} blocks, {itemsCount} items, {entitiesCount} entities, {recipesCount} recipes) at phase {phase}.");
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            var statusPath = Path.Combine(outDir, "_dumper_status.json");
                            File.WriteAllText(statusPath, JsonConvert.SerializeObject(new { ok = false, phase, error = ex.Message }), utf8NoBom);
                        }
                        catch { }
                        api.Logger.Error($"[VSModToolkitDumper] Dump failed at {phase}: {ex}");
                    }
                }

                private static bool IsVanillaAsset(IAsset asset, string gamePath)
                {
                    try
                    {
                        var origin = asset.Origin?.OriginPath;
                        if (string.IsNullOrWhiteSpace(origin)) return false;
                        var full = Path.GetFullPath(origin);
                        if (!full.StartsWith(gamePath, StringComparison.OrdinalIgnoreCase)) return false;
                        var rel = full.Substring(gamePath.Length);
                        return rel.StartsWith("assets" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            || rel.StartsWith("Mods" + Path.DirectorySeparatorChar + "VSSurvivalMod", StringComparison.OrdinalIgnoreCase)
                            || rel.StartsWith("Mods" + Path.DirectorySeparatorChar + "VSCreativeMod", StringComparison.OrdinalIgnoreCase)
                            || rel.StartsWith("Mods" + Path.DirectorySeparatorChar + "VSEssentials", StringComparison.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        return false;
                    }
                }

                private static string SanitizeSegment(string s)
                {
                    if (string.IsNullOrWhiteSpace(s)) return "game";
                    var sb = new StringBuilder(s.Length);
                    foreach (var c in s)
                    {
                        sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_');
                    }
                    return sb.ToString();
                }
            }
        }
        """;

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
