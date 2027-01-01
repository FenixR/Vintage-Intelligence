using System.Diagnostics;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Porting;
using VSModToolkit.Core.Tools;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class VersionDiffTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;
    private readonly VersionDiffService _diffService;

    public VersionDiffTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_diff_" + Guid.NewGuid().ToString("N"));
        _homeDir = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_homeDir);

        _registry = new InstallRegistryService(new ToolkitPaths(_homeDir));
        _assetIndex = new AssetIndexService(_registry);
        _diffService = new VersionDiffService(_registry, _assetIndex);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void DiffBinarySnapshots_DetectsTypeAndMemberChangesIncludingObsoleteAndRefParams()
    {
        var v1Dll = CompileAssembly(Path.Combine(_tempRoot, "asm_v1"), "VintagestoryAPI", """
            using System;
            using System.IO;
            namespace Vintagestory.API.Common
            {
                public class BaseEntity
                {
                    public virtual void FromBytes(BinaryReader reader, bool isSync) { }
                    public virtual void Tick(float dt) { }
                    public void RemovedMethod(int x) { }
                    public int ChangedSig(int a) => a;
                }

                public class LegacyHelper
                {
                    public int Value;
                }

                public class SealableType
                {
                    public virtual void Act() { }
                }

                public class ItemWearable
                {
                    public string ProtectionModifiers = "";
                }
            }
            """);

        var v2Dll = CompileAssembly(Path.Combine(_tempRoot, "asm_v2"), "VintagestoryAPI", """
            using System;
            using System.IO;
            namespace Vintagestory.API.Datastructures
            {
                public ref struct BinarySpanReader { }
            }
            namespace Vintagestory.API.Common
            {
                using Vintagestory.API.Datastructures;

                public class BaseEntity
                {
                    [Obsolete("Use the BinarySpanReader overload.", true)]
                    public virtual void FromBytes(BinaryReader reader, bool isSync) { }
                    public virtual void FromBytes(ref BinarySpanReader reader, bool isSync) { }
                    public void Tick(float dt) { } // virtual removed (breaking)
                    public int ChangedSig(int a, bool extra) => a;
                    public void AddedOverload(string s) { }
                }

                public sealed class SealableType
                {
                    public void Act() { }
                }

                [Obsolete("Use CollectibleBehaviorWearable instead")]
                public class ItemWearable
                {
                    [Obsolete("Use IWearableStatsSupplier instead")]
                    public string ProtectionModifiers = "";
                }

                public class AbilityDefinition
                {
                    public string Code = "";
                }
            }
            """);

        var snap1 = BinaryApiSnapshotBuilder.BuildFromAssemblies("1.22.7", [v1Dll]);
        var snap2 = BinaryApiSnapshotBuilder.BuildFromAssemblies("1.23.0", [v2Dll]);

        var diffs = VersionDiffService.DiffSnapshots(snap1, snap2);

        // TypeAdded
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeAdded && d.FullTypeName == "Vintagestory.API.Common.AbilityDefinition" && !d.IsBreaking);
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeAdded && d.FullTypeName == "Vintagestory.API.Datastructures.BinarySpanReader" && !d.IsBreaking);

        // TypeRemoved (breaking)
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeRemoved && d.FullTypeName == "Vintagestory.API.Common.LegacyHelper" && d.IsBreaking);

        // TypeChanged: sealed (breaking) and Obsolete warning (non-breaking)
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeChanged && d.FullTypeName == "Vintagestory.API.Common.SealableType" && d.IsBreaking);
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeChanged && d.FullTypeName == "Vintagestory.API.Common.ItemWearable" && !d.IsBreaking && (d.AfterDetail?.Contains("CollectibleBehaviorWearable") ?? false));

        // MemberObsoleted with isError=true (compile-breaking!)
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberObsoleted
            && d.FullTypeName == "Vintagestory.API.Common.BaseEntity"
            && (d.MemberSignature?.Contains("FromBytes") ?? false)
            && (d.MemberSignature?.Contains("BinaryReader") ?? false)
            && d.IsBreaking);

        // New ref BinarySpanReader overload added (non-breaking)
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberAdded
            && d.FullTypeName == "Vintagestory.API.Common.BaseEntity"
            && (d.MemberSignature?.Contains("BinarySpanReader&") ?? false)
            && !d.IsBreaking);

        // MemberRemoved (breaking)
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberRemoved
            && d.FullTypeName == "Vintagestory.API.Common.BaseEntity"
            && (d.MemberSignature?.Contains("RemovedMethod") ?? false)
            && d.IsBreaking);

        // MemberChanged: single removed + single added same-name method paired cleanly
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberChanged
            && d.FullTypeName == "Vintagestory.API.Common.BaseEntity"
            && (d.BeforeDetail?.Contains("ChangedSig") ?? false)
            && (d.AfterDetail?.Contains("System.Boolean") ?? false)
            && d.IsBreaking);

        // MemberChanged: virtual removed on Tick (breaking)
        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberChanged
            && d.FullTypeName == "Vintagestory.API.Common.BaseEntity"
            && (d.MemberSignature?.Contains("Tick") ?? false)
            && d.IsBreaking);
    }

    [Fact]
    public void DiffVersions_VanillaRelaxedJsonAssets_DetectsAddedRemovedSchemaChangesAndBr03Suggestions()
    {
        var v1Dir = CreateSyntheticInstall("vs_122", "1.22.7", "net10.0");
        var v2Dir = CreateSyntheticInstall("vs_123", "1.23.0", "net10.0");

        // Shared armor.json with relaxed JSON (comments + unquoted keys + trailing commas) whose schema changed
        WriteFile(Path.Combine(v1Dir, "assets", "survival", "itemtypes", "wearable", "seraph", "armor.json"), """
            {
              // 1.22 legacy armor
              code: "armor",
              class: "ItemWearable",
              attributes: { protectionModifiers: { protectionTier: 2, }, },
            }
            """);
        WriteFile(Path.Combine(v2Dir, "assets", "survival", "itemtypes", "wearable", "seraph", "armor.json"), """
            {
              // 1.23 overhauled armor
              code: "armor",
              behaviors: [
                { name: "Wearable" },
                { name: "ArmorBitStats" },
              ],
            }
            """);

        // Unchanged asset should not appear as changed
        WriteFile(Path.Combine(v1Dir, "assets", "game", "blocktypes", "stone.json"), """{ code: "stone" }""");
        WriteFile(Path.Combine(v2Dir, "assets", "game", "blocktypes", "stone.json"), """{ code: "stone" }""");

        // Removed in 1.23
        WriteFile(Path.Combine(v1Dir, "assets", "survival", "recipes", "grid", "oldarmor.json"), """{ ingredientPattern: "A" }""");

        // Added in 1.23
        WriteFile(Path.Combine(v2Dir, "assets", "game", "abilities", "dash.json"), """{ code: "dash", "$type": "AbilityDefinition" }""");

        _registry.RegisterInstall(v1Dir, alias: "v122");
        _registry.RegisterInstall(v2Dir, alias: "v123", setAsDefault: true);

        var report = _diffService.DiffVersions(fromVersion: "v122", toVersion: "v123", scope: "assets");

        Assert.True(report.LiveAssetDiffExecuted);
        Assert.Null(report.FallbackNotice);
        Assert.Contains(report.AssetChanges, a => a.Kind == AssetDiffKind.AssetAdded && a.FullAssetPath == "game:abilities/dash.json");
        Assert.Contains(report.AssetChanges, a => a.Kind == AssetDiffKind.AssetRemoved && a.FullAssetPath == "survival:recipes/grid/oldarmor.json");
        Assert.Contains(report.AssetChanges, a => a.Kind == AssetDiffKind.AssetSchemaChanged
            && a.FullAssetPath == "survival:itemtypes/wearable/seraph/armor.json"
            && (a.ChangeSummary?.Contains("class") ?? false)
            && (a.ChangeSummary?.Contains("behaviors") ?? false));
        Assert.DoesNotContain(report.AssetChanges, a => a.FullAssetPath == "game:blocktypes/stone.json");

        // BR-03: 0-match typo query must return fuzzy suggestions
        var typoReport = _diffService.DiffVersions(fromVersion: "v122", toVersion: "v123", scope: "assets", query: "abilties/dsh");
        Assert.Equal(0, typoReport.TotalAssetChanges);
        Assert.NotEmpty(typoReport.Suggestions);
        Assert.Contains(typoReport.Suggestions, s => s.Contains("abilities/dash.json", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DiffVersions_UnregisteredVersion_TriggersBr09FallbackWithStaticRules()
    {
        var v2Dir = CreateSyntheticInstall("vs_123_only", "1.23.0", "net10.0");
        _registry.RegisterInstall(v2Dir, alias: "v123", setAsDefault: true);

        var report = _diffService.DiffVersions(fromVersion: "1.22.7", toVersion: "v123");

        Assert.False(report.LiveBinaryDiffExecuted);
        Assert.False(report.LiveAssetDiffExecuted);
        Assert.NotNull(report.FallbackNotice);
        Assert.Contains("vs_register_install", report.FallbackNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1.22.7", report.FallbackNotice);
        Assert.NotEmpty(report.BuiltInMigrationRules);
        Assert.Contains(report.BuiltInMigrationRules, r => r.RuleId == "PORT-123-SIDE-ISOLATION");
        Assert.Contains(report.BuiltInMigrationRules, r => r.RuleId == "PORT-123-ARMOR-OVERHAUL");
        Assert.Contains(report.BuiltInMigrationRules, r => r.RuleId == "PORT-123-FROMBYTES-SPANREADER");
    }

    [Fact]
    public void DiffVersions_LiveLocalInstalls_WhenAvailable_DetectsReal123Changes()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VINTAGE_STORY")))
        {
            return;
        }

        var realRegistry = new InstallRegistryService(new ToolkitPaths());
        var installs = realRegistry.ListInstalls()
            .Where(i => File.Exists(Path.Combine(i.GamePath, "VintagestoryAPI.dll")))
            .ToList();
        var vOld = installs.FirstOrDefault(i => i.VersionId.StartsWith("1.22.", StringComparison.OrdinalIgnoreCase))
            ?? installs.FirstOrDefault(i => i.VersionId.StartsWith("1.21.", StringComparison.OrdinalIgnoreCase));
        var v123 = installs.FirstOrDefault(i => i.VersionId.StartsWith("1.23.", StringComparison.OrdinalIgnoreCase));
        if (vOld is null || v123 is null)
        {
            return;
        }

        var liveAssets = new AssetIndexService(realRegistry);
        var liveDiff = new VersionDiffService(realRegistry, liveAssets);

        var fromBytesReport = liveDiff.DiffVersions(fromVersion: vOld.VersionId, toVersion: v123.VersionId, scope: "api", query: "FromBytes");
        Assert.True(fromBytesReport.LiveBinaryDiffExecuted);
        Assert.Contains(fromBytesReport.ApiChanges, c => c.IsBreaking);

        if (vOld.VersionId.StartsWith("1.21.", StringComparison.OrdinalIgnoreCase))
        {
            var wearableReport = liveDiff.DiffVersions(fromVersion: vOld.VersionId, toVersion: v123.VersionId, scope: "api", query: "ItemWearable");
            Assert.Contains(wearableReport.ApiChanges, c => c.FullTypeName == "Vintagestory.GameContent.ItemWearable" && c.Kind == ApiDiffKind.TypeChanged);
        }

        var spanReport = liveDiff.DiffVersions(fromVersion: vOld.VersionId, toVersion: v123.VersionId, scope: "api", query: "BinarySpanReader");
        Assert.Contains(spanReport.ApiChanges, c => c.Kind == ApiDiffKind.TypeAdded && c.FullTypeName == "Vintagestory.API.Datastructures.BinarySpanReader");

        var armorAssetReport = liveDiff.DiffVersions(fromVersion: vOld.VersionId, toVersion: v123.VersionId, scope: "assets", domain: "survival", category: "itemtypes", query: "wearable/seraph/armor.json");
        Assert.True(armorAssetReport.LiveAssetDiffExecuted);
        Assert.Contains(armorAssetReport.AssetChanges, a => a.FullAssetPath == "survival:itemtypes/wearable/seraph/armor.json" && a.Kind == AssetDiffKind.AssetSchemaChanged);
    }

    [Fact]
    public void DiffSnapshots_DistinguishesConversionOperatorsAndArrayRootJsonDiffs()
    {
        var v1Dll = CompileAssembly(Path.Combine(_tempRoot, "conv_v1"), "VintagestoryAPI", """
            namespace Vintagestory.API.MathTools
            {
                public readonly struct FastNum
                {
                    public static implicit operator int(FastNum v) => 0;
                    public static implicit operator float(FastNum v) => 0f;
                }
            }
            """);
        var v2Dll = CompileAssembly(Path.Combine(_tempRoot, "conv_v2"), "VintagestoryAPI", """
            namespace Vintagestory.API.MathTools
            {
                public readonly struct FastNum
                {
                    public static implicit operator int(FastNum v) => 0;
                    public static implicit operator double(FastNum v) => 0d;
                }
            }
            """);

        var snap1 = BinaryApiSnapshotBuilder.BuildFromAssemblies("1.22.7", [v1Dll]);
        var snap2 = BinaryApiSnapshotBuilder.BuildFromAssemblies("1.23.0", [v2Dll]);
        var diffs = VersionDiffService.DiffSnapshots(snap1, snap2);

        // float conversion removed, double conversion added (must not collide with int conversion!)
        Assert.Contains(diffs, d => (d.Kind == ApiDiffKind.MemberRemoved || d.Kind == ApiDiffKind.MemberChanged)
            && d.FullTypeName == "Vintagestory.API.MathTools.FastNum"
            && (d.BeforeDetail?.Contains("System.Single") ?? false));

        // Array-rooted JSON (VS recipes / patches) must report schema changes
        var arrayDiff = VersionDiffService.SummarizeJsonSchemaDiff(
            """[ { ingredientPattern: "AA", output: { code: "armor" } } ]""",
            """[ { ingredientPattern: "AA", output: { code: "armor" } }, { ingredientPattern: "BB", output: { code: "plate" } } ]""");
        Assert.NotNull(arrayDiff);
        Assert.Contains("1 -> 2", arrayDiff);
    }

    [Fact]
    public void DiffSnapshots_TracksPropertyVirtualSetterLoss_TypeForwardedTo_AndUnforwardedAssemblyMove()
    {
        var v1Surv = CompileAssembly(Path.Combine(_tempRoot, "mv_v1_surv"), "VSSurvivalMod", """
            namespace Vintagestory.GameContent
            {
                public class PropHost
                {
                    public virtual int Tier { get; set; }
                    public string Label { get; set; } = "";
                }
                public class ForwardedType { public int X; }
                public class UnforwardedType { public int Y; }
            }
            """);

        var v2Ess = CompileAssembly(Path.Combine(_tempRoot, "mv_v2_ess"), "VSEssentials", """
            namespace Vintagestory.GameContent
            {
                public class ForwardedType { public int X; }
                public class UnforwardedType { public int Y; }
            }
            """);

        var v2Surv = CompileAssemblyWithRef(Path.Combine(_tempRoot, "mv_v2_surv"), "VSSurvivalMod", """
            using System.Runtime.CompilerServices;
            [assembly: TypeForwardedTo(typeof(Vintagestory.GameContent.ForwardedType))]
            namespace Vintagestory.GameContent
            {
                public class PropHost
                {
                    public int Tier { get; set; }
                    public string Label { get; } = "";
                }
            }
            """, v2Ess);

        var snap1 = BinaryApiSnapshotBuilder.BuildFromAssemblies("1.22.7", [v1Surv]);
        var snap2 = BinaryApiSnapshotBuilder.BuildFromAssemblies("1.23.0", [v2Surv, v2Ess]);

        var diffs = VersionDiffService.DiffSnapshots(snap1, snap2);

        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberChanged
            && d.FullTypeName == "Vintagestory.GameContent.PropHost"
            && (d.MemberSignature?.Contains("Tier") ?? false)
            && (d.AfterDetail?.Contains("virtual removed") ?? false)
            && d.IsBreaking);

        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.MemberChanged
            && d.FullTypeName == "Vintagestory.GameContent.PropHost"
            && (d.MemberSignature?.Contains("Label") ?? false)
            && (d.AfterDetail?.Contains("setter removed") ?? false)
            && d.IsBreaking);

        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeChanged
            && d.FullTypeName == "Vintagestory.GameContent.ForwardedType"
            && !d.IsBreaking
            && (d.AfterDetail?.Contains("forwarded") ?? false));

        Assert.Contains(diffs, d => d.Kind == ApiDiffKind.TypeChanged
            && d.FullTypeName == "Vintagestory.GameContent.UnforwardedType"
            && d.IsBreaking
            && (d.AfterDetail?.Contains("no [TypeForwardedTo]") ?? false));

        // PortingTools formatting and invalid-scope error handling
        var tools = new PortingTools(_diffService);
        var rulesOut = tools.DiffVersions(scope: "rules");
        Assert.Contains("Built-In 1.22.8 <-> 1.23.0 Migration Rules", rulesOut);
        Assert.Contains("PORT-123-FROMBYTES-SPANREADER", rulesOut);
        Assert.Contains("PORT-123-NETWORK-OBSOLETE", rulesOut);
        Assert.Contains("PORT-123-GUI-RANGE-OBSOLETE", rulesOut);
        Assert.Contains("PORT-123-REMOVED-TYPES", rulesOut);

        var errOut = tools.DiffVersions(scope: "invalid_scope");
        Assert.StartsWith("ERROR:", errOut);
    }

    private static string CompileAssemblyWithRef(string dir, string assemblyName, string sourceCode, string referenceDll)
    {
        Directory.CreateDirectory(dir);
        var csproj = Path.Combine(dir, $"{assemblyName}.csproj");
        File.WriteAllText(csproj, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{assemblyName}</AssemblyName>
                <NoWarn>CS0618</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <Reference Include="{Path.GetFileNameWithoutExtension(referenceDll)}">
                  <HintPath>{referenceDll}</HintPath>
                  <Private>false</Private>
                </Reference>
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "Types.cs"), sourceCode);
        var outDir = Path.Combine(dir, "build_out");
        var psi = new ProcessStartInfo("dotnet", $"build \"{csproj}\" --nologo -c Release -o \"{outDir}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(60_000);
        Task.WaitAll(stdoutTask, stderrTask);
        Assert.True(proc.ExitCode == 0, $"Build failed:\n{stdoutTask.Result}\n{stderrTask.Result}");
        return Path.Combine(outDir, $"{assemblyName}.dll");
    }

    [Fact]
    public void DiffVersions_MissingApiDll_ThrowsActionableError()
    {
        var v1Dir = CreateSyntheticInstall("vs_122_deleted", "1.22.7", "net10.0");
        var v2Dir = CreateSyntheticInstall("vs_123_ok", "1.23.0-rc.1", "net10.0");
        _registry.RegisterInstall(v1Dir, alias: "v122");
        _registry.RegisterInstall(v2Dir, alias: "v123", setAsDefault: true);

        File.Delete(Path.Combine(v1Dir, "VintagestoryAPI.dll"));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            _diffService.DiffVersions(fromVersion: "v122", toVersion: "v123", scope: "api"));
        Assert.Contains("missing 'VintagestoryAPI.dll'", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1.22.7", ex.Message);
    }

    private string CreateSyntheticInstall(string folderName, string versionId, string tfm)
    {
        var dir = Path.Combine(_tempRoot, folderName);
        Directory.CreateDirectory(Path.Combine(dir, "assets"));
        File.Copy(typeof(VersionDiffTests).Assembly.Location, Path.Combine(dir, "VintagestoryAPI.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(dir, "assets", $"version-{versionId}.txt"), "");
        File.WriteAllText(Path.Combine(dir, "Vintagestory.runtimeconfig.json"), $$$"""{"runtimeOptions":{"tfm":"{{{tfm}}}"}}""");
        return dir;
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string CompileAssembly(string dir, string assemblyName, string sourceCode)
    {
        Directory.CreateDirectory(dir);
        var csproj = Path.Combine(dir, $"{assemblyName}.csproj");
        File.WriteAllText(csproj, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{assemblyName}</AssemblyName>
                <NoWarn>CS0618</NoWarn>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "Types.cs"), sourceCode);
        var outDir = Path.Combine(dir, "build_out");
        var psi = new ProcessStartInfo("dotnet", $"build \"{csproj}\" --nologo -c Release -o \"{outDir}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(60_000);
        Task.WaitAll(stdoutTask, stderrTask);
        Assert.True(proc.ExitCode == 0, $"Build failed:\n{stdoutTask.Result}\n{stderrTask.Result}");
        return Path.Combine(outDir, $"{assemblyName}.dll");
    }
}
