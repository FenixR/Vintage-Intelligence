using System.Diagnostics;
using System.IO.Compression;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Porting;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class ModPortingAuditorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _homeDir;
    private readonly InstallRegistryService _registry;
    private readonly AssetIndexService _assetIndex;
    private readonly ModPortingAuditor _auditor;
    private readonly VersionDiffService _diffService;

    public ModPortingAuditorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_port_" + Guid.NewGuid().ToString("N"));
        _homeDir = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_homeDir);

        _registry = new InstallRegistryService(new ToolkitPaths(_homeDir), _ => null);
        _assetIndex = new AssetIndexService(_registry);
        _auditor = new ModPortingAuditor(_assetIndex);
        _diffService = new VersionDiffService(_registry, _assetIndex, _auditor);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void AuditMod_Static122To123Rules_DetectsAllBreakingPatternsInFolderAndZip()
    {
        var modDir = Path.Combine(_tempRoot, "legacymod");
        Directory.CreateDirectory(modDir);

        WriteFile(Path.Combine(modDir, "modinfo.json"), """
            {
              "type": "Code",
              "modid": "legacymod",
              "name": "Legacy Mod",
              "version": "1.0.0",
              "side": "Server"
            }
            """);

        // 1. Legacy .csproj targeting net8.0
        WriteFile(Path.Combine(modDir, "legacymod.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);

        // 2. Legacy armor item using class: "ItemWearable" and protectionModifiers
        WriteFile(Path.Combine(modDir, "assets", "legacymod", "itemtypes", "myarmor.json"), """
            {
              code: "myarmor",
              class: "ItemWearable",
              attributes: {
                protectionModifiers: {
                  protectionTier: 3,
                  relativeProtection: 0.75,
                }
              }
            }
            """);

        // 3. Patch targeting wearable armor and armor recipes
        WriteFile(Path.Combine(modDir, "assets", "legacymod", "patches", "armorpatch.json"), """
            [
              { op: "replace", path: "/attributes/protectionModifiers/protectionTier", value: 4, file: "survival:itemtypes/wearable/seraph/armor.json" },
              { op: "add", path: "/0/enabled", value: false, file: "survival:recipes/grid/armor/plate.json" }
            ]
            """);

        // 4. Entity with unprefixed multiply codes
        WriteFile(Path.Combine(modDir, "assets", "legacymod", "entities", "mywolf.json"), """
            {
              code: "mywolf",
              server: {
                behaviors: [
                  {
                    code: "multiply",
                    requiresNearbyEntityCodes: ["wolf-male"],
                    spawnEntityCode: "wolf-pup"
                  }
                ]
              }
            }
            """);

        // 5. Shape with "shade": false
        WriteFile(Path.Combine(modDir, "assets", "legacymod", "shapes", "glowbox.json"), """
            {
              elements: [
                {
                  name: "Box",
                  shade: false,
                  from: [0, 0, 0],
                  to: [16, 16, 16]
                }
              ]
            }
            """);

        // 6. C# source with client-only ref on Server mod, FromBytes(BinaryReader), ItemWearable, and TagRegistry in AssetsFinalize
        WriteFile(Path.Combine(modDir, "src", "LegacySystem.cs"), """
            using System.IO;
            using Vintagestory.API.Client;
            using Vintagestory.API.Common;
            using Vintagestory.GameContent;

            namespace LegacyMod
            {
                public class MyArmor : ItemWearable { }

                public class LegacyEntity
                {
                    public override void FromBytes(BinaryReader reader, bool isSync) { }
                }

                public class LegacySystem : ModSystem
                {
                    public override void AssetsFinalize(ICoreAPI api)
                    {
                        api.TagRegistry.RegisterTag("customtag");
                    }
                }
            }
            """);

        // Audit unpacked folder (offline — no installs registered -> BR-09!)
        var folderReport = _diffService.DiffVersions(modPath: modDir);
        Assert.NotNull(folderReport.FallbackNotice);
        Assert.Equal("legacymod", folderReport.AuditedModId);
        Assert.Equal("Server", folderReport.AuditedModSide);

        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-TFM-NET10");
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-SIDE-ISOLATION");
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-ARMOR-OVERHAUL" && f.FilePath.EndsWith("myarmor.json"));
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-ARMOR-OVERHAUL" && f.FilePath.EndsWith("armorpatch.json"));
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-ARMOR-OVERHAUL" && f.FilePath.EndsWith("LegacySystem.cs"));
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-ENTITY-MULTIPLY-DOMAIN");
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-SHAPE-SHADE-FALSE" && f.Line is > 0);
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-FROMBYTES-SPANREADER");
        Assert.Contains(folderReport.PortingFindings, f => f.RuleId == "PORT-123-TAGREGISTRY-LOCK");

        // Audit packaged .zip (including ignored obj/ entry that must be skipped)
        var zipPath = Path.Combine(_tempRoot, "legacymod.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", File.ReadAllText(Path.Combine(modDir, "modinfo.json")));
            WriteZipEntry(zip, "assets/legacymod/shapes/glowbox.json", File.ReadAllText(Path.Combine(modDir, "assets", "legacymod", "shapes", "glowbox.json")));
            WriteZipEntry(zip, "obj/Debug/net8.0/garbage.json", "{ not valid json");
        }

        var zipResult = _auditor.AuditMod(zipPath, fromProfile: null, toProfile: null, toSnapshot: null, buildCode: false);
        Assert.Equal("legacymod", zipResult.ModId);
        Assert.Contains(zipResult.Findings, f => f.RuleId == "PORT-123-SHAPE-SHADE-FALSE");
        Assert.DoesNotContain(zipResult.Findings, f => f.FilePath.Contains("obj/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AuditMod_LiveTargetInstall_ChecksBinaryRefsWithInheritanceAndPatchedAssets()
    {
        // Build synthetic v1 and v2 VintagestoryAPI.dll
        var v1Dir = Path.Combine(_tempRoot, "vs_v1");
        var v2Dir = Path.Combine(_tempRoot, "vs_v2");
        Directory.CreateDirectory(Path.Combine(v1Dir, "assets"));
        Directory.CreateDirectory(Path.Combine(v2Dir, "assets"));

        var v1ApiDll = CompileAssembly(Path.Combine(_tempRoot, "build_v1"), "VintagestoryAPI", """
            using System;
            using System.IO;
            namespace Vintagestory.API.Common
            {
                public class BaseEntity
                {
                    public void InheritedAlive() { }
                    public virtual void FromBytes(BinaryReader reader, bool isSync) { }
                    public void RemovedCall() { }
                }
                public class SubEntity : BaseEntity { }
                public class RemovedType { public void Ping() { } }
                public class SoftObsoleteType { public void OldWay() { } }
            }
            """);

        var v2ApiDll = CompileAssembly(Path.Combine(_tempRoot, "build_v2"), "VintagestoryAPI", """
            using System;
            using System.IO;
            namespace Vintagestory.API.Common
            {
                public class BaseEntity
                {
                    public void InheritedAlive() { }
                    [Obsolete("Use BinarySpanReader", true)]
                    public virtual void FromBytes(BinaryReader reader, bool isSync) { }
                }
                public class SubEntity : BaseEntity { }
                [Obsolete("Use NewWay")]
                public class SoftObsoleteType
                {
                    [Obsolete("Use NewWay")]
                    public void OldWay() { }
                }
            }
            """);

        File.Copy(v1ApiDll, Path.Combine(v1Dir, "VintagestoryAPI.dll"), overwrite: true);
        File.Copy(v2ApiDll, Path.Combine(v2Dir, "VintagestoryAPI.dll"), overwrite: true);
        WriteFile(Path.Combine(v1Dir, "assets", "version-1.22.7.txt"), "");
        WriteFile(Path.Combine(v2Dir, "assets", "version-1.23.0.txt"), "");
        WriteFile(Path.Combine(v1Dir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        WriteFile(Path.Combine(v2Dir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        // Vanilla assets: one removed in v2, one schema-changed between v1 and v2
        WriteFile(Path.Combine(v1Dir, "assets", "survival", "entities", "oldwolf.json"), """{ code: "oldwolf" }""");
        WriteFile(Path.Combine(v1Dir, "assets", "survival", "itemtypes", "tool", "pick.json"), """{ code: "pick", class: "OldPick" }""");
        WriteFile(Path.Combine(v2Dir, "assets", "survival", "itemtypes", "tool", "pick.json"), """{ code: "pick", class: "NewPick", behaviors: [{ name: "Tool" }] }""");

        _registry.RegisterInstall(v1Dir, alias: "v122");
        _registry.RegisterInstall(v2Dir, alias: "v123", setAsDefault: true);

        // Compile a mod against v1 API DLL that calls inherited, removed, obsolete-error, and obsolete-warning members
        var modDir = Path.Combine(_tempRoot, "binmod");
        Directory.CreateDirectory(modDir);
        WriteFile(Path.Combine(modDir, "modinfo.json"), """
            { "type": "Code", "modid": "binmod", "name": "Bin Mod", "version": "1.0.0", "side": "Universal" }
            """);
        WriteFile(Path.Combine(modDir, "assets", "binmod", "patches", "targets.json"), """
            [
              { op: "replace", path: "/code", value: "x", file: "survival:entities/oldwolf.json" },
              { op: "replace", path: "/class", value: "Custom", file: "survival:itemtypes/tool/pick.json" }
            ]
            """);

        var modDll = CompileAssembly(Path.Combine(_tempRoot, "build_mod"), "binmod", """
            using System.IO;
            using Vintagestory.API.Common;
            namespace BinMod
            {
                public class Runner
                {
                    public void Run(SubEntity sub, BinaryReader br, RemovedType rt, SoftObsoleteType soft)
                    {
                        sub.InheritedAlive(); // MUST NOT false-positive (inherited from BaseEntity)
                        sub.RemovedCall();    // PORT-API-MISSING-MEMBER (Error)
                        sub.FromBytes(br, true); // PORT-API-OBSOLETE (Error) + PORT-123-FROMBYTES-SPANREADER
                        rt.Ping();            // PORT-API-MISSING-TYPE (Error)
                        soft.OldWay();        // PORT-API-OBSOLETE (Warning)
                    }
                }
            }
            """, referenceDll: v1ApiDll);
        File.Copy(modDll, Path.Combine(modDir, "binmod.dll"), overwrite: true);

        var report = _diffService.DiffVersions(fromVersion: "v122", toVersion: "v123", modPath: modDir);

        Assert.Null(report.FallbackNotice);
        Assert.DoesNotContain(report.PortingFindings, f => f.Message.Contains("InheritedAlive", StringComparison.Ordinal));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-MISSING-TYPE" && f.Severity == PortingSeverity.Error && f.Message.Contains("RemovedType"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-MISSING-MEMBER" && f.Severity == PortingSeverity.Error && f.Message.Contains("RemovedCall"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-OBSOLETE" && f.Severity == PortingSeverity.Error && f.Message.Contains("FromBytes"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-123-FROMBYTES-SPANREADER");
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-OBSOLETE" && f.Severity == PortingSeverity.Warning && f.Message.Contains("OldWay"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-PATCH-TARGET-REMOVED" && f.Message.Contains("survival:entities/oldwolf.json"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-PATCH-TARGET-CHANGED" && f.Message.Contains("survival:itemtypes/tool/pick.json"));
    }

    [Fact]
    public void AuditMod_DetectsObsoletePropertiesVirtualOverridesQualifiedFromBytesAndTagRegistryDll()
    {
        var v1ApiDll = CompileAssembly(Path.Combine(_tempRoot, "rev_v1"), "VintagestoryAPI", """
            using System;
            namespace Vintagestory.API.Common
            {
                public interface ITagRegistry { void RegisterTag(string code); }
                public interface ICoreAPI { ITagRegistry CollectibleTagRegistry { get; } }
                public class ModSystem { public virtual void AssetsFinalize(ICoreAPI api) { } }
                public class BaseBlock
                {
                    public string LegacyProp { get; set; } = "";
                    public virtual void CustomHook() { }
                    public virtual void SealedHook() { }
                }
            }
            """);

        var v2ApiDll = CompileAssembly(Path.Combine(_tempRoot, "rev_v2"), "VintagestoryAPI", """
            using System;
            namespace Vintagestory.API.Common
            {
                public interface ITagRegistry { void RegisterTag(string code); }
                public interface ICoreAPI { ITagRegistry CollectibleTagRegistry { get; } }
                public class ModSystem { public virtual void AssetsFinalize(ICoreAPI api) { } }
                public class BaseBlock
                {
                    [Obsolete("Use NewProp", true)]
                    public string LegacyProp { get; set; } = "";
                    public void SealedHook() { }
                }
            }
            """);

        var v2Dir = Path.Combine(_tempRoot, "rev_vs_v2");
        Directory.CreateDirectory(Path.Combine(v2Dir, "assets"));
        File.Copy(v2ApiDll, Path.Combine(v2Dir, "VintagestoryAPI.dll"), overwrite: true);
        WriteFile(Path.Combine(v2Dir, "assets", "version-1.23.0.txt"), "");
        WriteFile(Path.Combine(v2Dir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        _registry.RegisterInstall(v2Dir, alias: "rev123", setAsDefault: true);

        var modDir = Path.Combine(_tempRoot, "revmod");
        Directory.CreateDirectory(modDir);
        WriteFile(Path.Combine(modDir, "modinfo.json"), """
            { "type": "Code", "modid": "revmod", "name": "Rev Mod", "version": "1.0.0", "side": "Universal" }
            """);
        // Qualified System.IO.BinaryReader and CollectibleTagRegistry in .cs
        WriteFile(Path.Combine(modDir, "src", "SourceOnly.cs"), """
            namespace RevMod
            {
                public class SourceOnly
                {
                    public override void FromBytes(System.IO.BinaryReader reader, bool isSync) { }
                    public override void AssetsFinalize(ICoreAPI api)
                    {
                        api.CollectibleTagRegistry.RegisterTag("late");
                    }
                }
            }
            """);

        // Compiled mod DLL with: obsolete property getter, virtual override of removed method, virtual override of now-non-virtual method, and AssetsFinalize TagRegistry call
        var modDll = CompileAssembly(Path.Combine(_tempRoot, "rev_build_mod"), "revmod", """
            using Vintagestory.API.Common;
            namespace RevMod
            {
                public class MyBlock : BaseBlock
                {
                    public string ReadLegacy() => LegacyProp;
                    public override void CustomHook() { }
                    public override void SealedHook() { }
                }

                public class MySys : ModSystem
                {
                    public override void AssetsFinalize(ICoreAPI api)
                    {
                        api.CollectibleTagRegistry.RegisterTag("dll_late");
                    }
                }
            }
            """, referenceDll: v1ApiDll);
        File.Copy(modDll, Path.Combine(modDir, "revmod.dll"), overwrite: true);

        var report = _diffService.DiffVersions(toVersion: "rev123", modPath: modDir);

        // Important #1: CollectibleTagRegistry in .cs AND TagRegistry in .dll AssetsFinalize
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-123-TAGREGISTRY-LOCK" && f.FilePath.EndsWith("SourceOnly.cs"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-123-TAGREGISTRY-LOCK" && f.FilePath.EndsWith("revmod.dll"));

        // Important #2: [Obsolete] property getter detected via DLL MemberRef
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-OBSOLETE" && f.Severity == PortingSeverity.Error && f.Message.Contains("LegacyProp"));

        // Important #3: Virtual overrides of removed & non-virtual base methods detected
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-MISSING-MEMBER" && f.Message.Contains("CustomHook"));
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-API-MISSING-MEMBER" && f.Message.Contains("SealedHook"));

        // Important #6: Qualified System.IO.BinaryReader in .cs detected
        Assert.Contains(report.PortingFindings, f => f.RuleId == "PORT-123-FROMBYTES-SPANREADER" && f.FilePath.EndsWith("SourceOnly.cs"));
    }

    [Fact]
    public void AuditMod_SupportsCompatibilityCategories_Pre123RuleGating_Generics_AndUnforwardedMove()
    {
        var v1Surv = CompileAssembly(Path.Combine(_tempRoot, "gen_v1_surv"), "VSSurvivalMod", """
            namespace Vintagestory.GameContent
            {
                public class BaseRepo<T>
                {
                    public void Save(T item) { }
                }
                public class StringRepo : BaseRepo<string> { }
                public class MovedNoForward { public void Ping() { } }
            }
            """);

        var v2Ess = CompileAssembly(Path.Combine(_tempRoot, "gen_v2_ess"), "VSEssentials", """
            namespace Vintagestory.GameContent
            {
                public class BaseRepo<T>
                {
                    public void Save(T item) { }
                }
                public class StringRepo : BaseRepo<string> { }
                public class MovedNoForward { public void Ping() { } }
            }
            """);

        var v122Dir = Path.Combine(_tempRoot, "vs_122_gate");
        Directory.CreateDirectory(Path.Combine(v122Dir, "assets"));
        Directory.CreateDirectory(Path.Combine(v122Dir, "Mods"));
        File.Copy(v1Surv, Path.Combine(v122Dir, "VintagestoryAPI.dll"), overwrite: true);
        File.Copy(v1Surv, Path.Combine(v122Dir, "Mods", "VSSurvivalMod.dll"), overwrite: true);
        WriteFile(Path.Combine(v122Dir, "assets", "version-1.22.7.txt"), "");
        WriteFile(Path.Combine(v122Dir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        var v123Dir = Path.Combine(_tempRoot, "vs_123_gate");
        Directory.CreateDirectory(Path.Combine(v123Dir, "assets"));
        Directory.CreateDirectory(Path.Combine(v123Dir, "Mods"));
        File.Copy(v2Ess, Path.Combine(v123Dir, "VintagestoryAPI.dll"), overwrite: true);
        File.Copy(v2Ess, Path.Combine(v123Dir, "Mods", "VSEssentials.dll"), overwrite: true);
        WriteFile(Path.Combine(v123Dir, "assets", "version-1.23.0.txt"), "");
        WriteFile(Path.Combine(v123Dir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");

        _registry.RegisterInstall(v122Dir, alias: "g122");
        _registry.RegisterInstall(v123Dir, alias: "g123", setAsDefault: true);

        var modDir = Path.Combine(_tempRoot, "compat_gate_mod");
        Directory.CreateDirectory(modDir);
        WriteFile(Path.Combine(modDir, "modinfo.json"), """
            { "type": "Code", "modid": "compatgate", "name": "Compat Gate", "version": "1.0.0", "side": "Universal" }
            """);
        WriteFile(Path.Combine(modDir, "compatgate.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        WriteFile(Path.Combine(modDir, "assets", "compatgate", "compatibility", "othermod", "itemtypes", "legacyarmor.json"), """
            { code: "legacyarmor", class: "ItemWearable" }
            """);

        var modDll = CompileAssembly(Path.Combine(_tempRoot, "gen_mod_build"), "compatgate", """
            using Vintagestory.GameContent;
            namespace CompatGate
            {
                public class UseGenerics
                {
                    public void Run(StringRepo repo, MovedNoForward m)
                    {
                        repo.Save("ok");
                        m.Ping();
                    }
                }
            }
            """, referenceDll: v1Surv);
        File.Copy(modDll, Path.Combine(modDir, "compatgate.dll"), overwrite: true);

        // Auditing against 1.23 catches compatibility/ ItemWearable + unforwarded assembly move, without false-positive on generic BaseRepo<T>.Save
        var r123 = _diffService.DiffVersions(fromVersion: "g122", toVersion: "g123", modPath: modDir);
        Assert.Contains(r123.PortingFindings, f => f.RuleId == "PORT-123-ARMOR-OVERHAUL" && f.FilePath.Contains("compatibility/othermod/itemtypes/legacyarmor.json"));
        Assert.Contains(r123.PortingFindings, f => f.RuleId == "PORT-API-TYPE-MOVED-ASSEMBLY" && f.Message.Contains("MovedNoForward"));
        Assert.DoesNotContain(r123.PortingFindings, f => f.RuleId == "PORT-API-MISSING-MEMBER" && f.Message.Contains("Save"));

        // Auditing against 1.22.7 gates 1.23-only rules (no PORT-123-ARMOR-OVERHAUL), while still enforcing net10.0 TFM
        var r122 = _diffService.DiffVersions(toVersion: "g122", modPath: modDir);
        Assert.DoesNotContain(r122.PortingFindings, f => f.RuleId == "PORT-123-ARMOR-OVERHAUL");
        Assert.Contains(r122.PortingFindings, f => f.RuleId == "PORT-123-TFM-NET10");
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var sw = new StreamWriter(entry.Open());
        sw.Write(content);
    }

    [Fact]
    public void AuditMod_DetectsFieldTypeMismatch_AndSuppressesRequiredMembersCtorObsolete()
    {
        var v1ApiDll = CompileAssembly(Path.Combine(_tempRoot, "fld_v1"), "VintagestoryAPI", """
            namespace Vintagestory.API.Common
            {
                public interface INatFloat { }
                public class NatFloat : INatFloat { }
                public class TransitionableProperties
                {
                    public NatFloat FreshHours = new NatFloat();
                    public NatFloat TransitionHours = new NatFloat();
                }
                public class JsonItemStack
                {
                    public string Code { get; set; } = "";
                }
                public class BadCtor
                {
                    public BadCtor() { }
                }
                public class GenericBox<T>
                {
                    public T Value = default!;
                    public T ValueToConcrete = default!;
                }
            }
            """);

        var v2ApiDll = CompileAssembly(Path.Combine(_tempRoot, "fld_v2"), "VintagestoryAPI", """
            namespace Vintagestory.API.Common
            {
                public interface INatFloat { }
                public class NatFloat : INatFloat { }
                public class TransitionableProperties
                {
                    public INatFloat FreshHours = new NatFloat();
                    public INatFloat TransitionHours = new NatFloat();
                }
                public class JsonItemStack
                {
                    public required string Code { get; set; }
                }
                public class BadCtor
                {
                    [System.Obsolete(null, true)]
                    public BadCtor() { }
                }
                public class GenericBox<T>
                {
                    public T Value = default!;
                    public string ValueToConcrete = "";
                }
            }
            """);

        var v2Dir = Path.Combine(_tempRoot, "fld_vs_v2");
        Directory.CreateDirectory(Path.Combine(v2Dir, "assets"));
        File.Copy(v2ApiDll, Path.Combine(v2Dir, "VintagestoryAPI.dll"), overwrite: true);
        WriteFile(Path.Combine(v2Dir, "assets", "version-1.23.0.txt"), "");
        WriteFile(Path.Combine(v2Dir, "Vintagestory.runtimeconfig.json"), """{"runtimeOptions":{"tfm":"net10.0"}}""");
        _registry.RegisterInstall(v2Dir, alias: "fld123", setAsDefault: true);

        var modDir = Path.Combine(_tempRoot, "fldmod");
        Directory.CreateDirectory(modDir);
        WriteFile(Path.Combine(modDir, "modinfo.json"), """
            { "type": "Code", "modid": "fldmod", "name": "Field Mod", "version": "1.0.0", "side": "Universal" }
            """);

        var modDll = CompileAssembly(Path.Combine(_tempRoot, "fld_build_mod"), "fldmod", """
            using Vintagestory.API.Common;
            namespace FldMod
            {
                public class Arrow
                {
                    public void Build()
                    {
                        var tp = new TransitionableProperties();
                        tp.FreshHours = new NatFloat();
                        var stack = new JsonItemStack { Code = "game:arrow" };
                        var bad = new BadCtor();
                        var boxVal = new GenericBox<int>().Value;
                        var boxConcrete = new GenericBox<int>().ValueToConcrete;
                        _ = stack;
                        _ = bad;
                        _ = boxVal;
                        _ = boxConcrete;
                    }
                }
            }
            """, referenceDll: v1ApiDll);
        File.Copy(modDll, Path.Combine(modDir, "fldmod.dll"), overwrite: true);

        var report = _diffService.DiffVersions(toVersion: "fld123", modPath: modDir);

        Assert.Contains(report.PortingFindings, f =>
            f.RuleId == "PORT-API-MISSING-MEMBER" &&
            f.Severity == PortingSeverity.Error &&
            f.Message.Contains("FreshHours", StringComparison.Ordinal) &&
            f.Message.Contains("NatFloat", StringComparison.Ordinal) &&
            f.Message.Contains("INatFloat", StringComparison.Ordinal));
        Assert.DoesNotContain(report.PortingFindings, f =>
            f.RuleId == "PORT-API-OBSOLETE" &&
            f.Message.Contains("JsonItemStack..ctor", StringComparison.Ordinal));
        Assert.Contains(report.PortingFindings, f =>
            f.RuleId == "PORT-API-OBSOLETE" &&
            f.Severity == PortingSeverity.Error &&
            f.Message.Contains("BadCtor..ctor", StringComparison.Ordinal));
        Assert.DoesNotContain(report.PortingFindings, f =>
            f.RuleId == "PORT-API-MISSING-MEMBER" &&
            f.Message.Contains("GenericBox", StringComparison.Ordinal));
    }

    private static string CompileAssembly(string dir, string assemblyName, string sourceCode, string? referenceDll = null)
    {
        Directory.CreateDirectory(dir);
        var refXml = string.IsNullOrWhiteSpace(referenceDll)
            ? ""
            : $"""
              <ItemGroup>
                <Reference Include="{Path.GetFileNameWithoutExtension(referenceDll)}">
                  <HintPath>{referenceDll}</HintPath>
                  <Private>false</Private>
                </Reference>
              </ItemGroup>
              """;

        var csproj = Path.Combine(dir, $"{assemblyName}.csproj");
        File.WriteAllText(csproj, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <AssemblyName>{assemblyName}</AssemblyName>
                <NoWarn>CS0618</NoWarn>
              </PropertyGroup>
              {refXml}
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "Code.cs"), sourceCode);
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
