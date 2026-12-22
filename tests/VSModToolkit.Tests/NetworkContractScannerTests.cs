using System.Diagnostics;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Validation;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class NetworkContractScannerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _stubDll;
    private readonly ModValidatorService _validator;

    public NetworkContractScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "vsmodtoolkit_netval_" + Guid.NewGuid().ToString("N"));
        var homeDir = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(homeDir);

        var registry = new InstallRegistryService(new ToolkitPaths(homeDir));
        _validator = new ModValidatorService(registry, new AssetIndexService(registry), new ApiIndexService(registry));
        _stubDll = CompileNetworkStubs(Path.Combine(_tempRoot, "stubs"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("Server", "true", "false", true)]
    [InlineData("Client", "false", "true", true)]
    [InlineData("Server", "false", "true", false)]
    [InlineData("Client", "true", "false", false)]
    [InlineData("Universal", "true", "true", false)]
    public void ValidateModInfo_RequiredSideContradictions_MatchExpectation(
        string side,
        string requiredOnClient,
        string requiredOnServer,
        bool expectWarning)
    {
        var modDir = Path.Combine(_tempRoot, $"side_{side}_{requiredOnClient}_{requiredOnServer}");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), $$"""
        {
          "type": "Code",
          "modid": "sidetest",
          "name": "Side Test",
          "version": "1.0.0",
          "side": "{{side}}",
          "requiredOnClient": {{requiredOnClient}},
          "requiredOnServer": {{requiredOnServer}}
        }
        """);

        var report = _validator.ValidateMod(modDir, buildCode: false);
        var hasWarning = report.Diagnostics.Any(d => d.RuleId == "MODINFO-REQUIRED-SIDE" && d.Severity == ValidationSeverity.Warning);
        Assert.Equal(expectWarning, hasWarning);
    }

    [Fact]
    public void ScanAssembly_NetworkChannelSide_FlagsOnlySideSpecificStartMethods()
    {
        var badDir = CompileModAssembly(
            Path.Combine(_tempRoot, "bad_chan"),
            "badchan",
            "Universal",
            requiredOnClient: null,
            requiredOnServer: null,
            """
            using Vintagestory.API.Common;
            using Vintagestory.API.Server;
            using Vintagestory.API.Client;
            using ProtoBuf;

            [ProtoContract]
            public class MyPacket { [ProtoMember(1)] public int Value { get; set; } }

            public class BadMod : ModSystem
            {
                public override void StartServerSide(ICoreServerAPI api)
                {
                    api.Network.RegisterChannel("bad").RegisterMessageType<MyPacket>();
                }
                public override void StartClientSide(ICoreClientAPI api)
                {
                    api.Network.RegisterChannel("bad");
                }
            }
            """);

        var goodDir = CompileModAssembly(
            Path.Combine(_tempRoot, "good_chan"),
            "goodchan",
            "Universal",
            requiredOnClient: true,
            requiredOnServer: true,
            """
            using Vintagestory.API.Common;
            using ProtoBuf;

            [ProtoContract]
            public class MyPacket { [ProtoMember(1)] public int Value { get; set; } }

            public class GoodMod : ModSystem
            {
                public override void Start(ICoreAPI api)
                {
                    api.Network.RegisterChannel("good").RegisterMessageType<MyPacket>();
                }
            }
            """);

        var badReport = _validator.ValidateMod(badDir, buildCode: false);
        Assert.Contains(badReport.Diagnostics, d => d.RuleId == "NET-CHANNEL-SIDE" && d.Message.Contains("StartServerSide") && d.Message.Contains("RegisterChannel"));
        Assert.Contains(badReport.Diagnostics, d => d.RuleId == "NET-CHANNEL-SIDE" && d.Message.Contains("StartServerSide") && d.Message.Contains("RegisterMessageType"));
        Assert.Contains(badReport.Diagnostics, d => d.RuleId == "NET-CHANNEL-SIDE" && d.Message.Contains("StartClientSide") && d.Message.Contains("RegisterChannel"));

        var goodReport = _validator.ValidateMod(goodDir, buildCode: false);
        Assert.DoesNotContain(goodReport.Diagnostics, d => d.RuleId == "NET-CHANNEL-SIDE");
        Assert.DoesNotContain(goodReport.Diagnostics, d => d.RuleId == "NET-REQUIRED-ON-MISMATCH");
    }

    [Fact]
    public void ScanAssembly_ProtoContractRules_CatchClientTypesAndEmptyContracts()
    {
        var modDir = CompileModAssembly(
            Path.Combine(_tempRoot, "proto_mod"),
            "protomod",
            "Universal",
            requiredOnClient: false,
            requiredOnServer: true,
            """
            using Vintagestory.API.Common;
            using Vintagestory.API.Client;
            using Cairo;
            using ProtoBuf;

            [ProtoContract]
            public class ClientLeakPacket
            {
                [ProtoMember(1)] public GuiDialog DialogField;
                [ProtoMember(2)] public Context CairoProp { get; set; }
            }

            [ProtoContract]
            public class EmptyPacket
            {
                public string Ignored { get; set; }
            }

            [ProtoContract(SkipConstructor = true, ImplicitFields = ImplicitFields.AllPublic)]
            public class ImplicitPacket
            {
                public string Name { get; set; }
            }

            [ProtoContract]
            public class CleanPacket
            {
                [ProtoMember(1)] public int Count { get; set; }
            }

            public class NetMod : ModSystem
            {
                public override void Start(ICoreAPI api)
                {
                    api.Network.RegisterChannel("proto").RegisterMessageType<CleanPacket>();
                }
            }
            """);

        var report = _validator.ValidateMod(modDir, buildCode: false);
        Assert.Contains(report.Diagnostics, d => d.RuleId == "NET-PROTO-CLIENT-TYPE" && d.Severity == ValidationSeverity.Error && d.Message.Contains("GuiDialog"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "NET-PROTO-CLIENT-TYPE" && d.Severity == ValidationSeverity.Error && d.Message.Contains("Cairo.Context"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "NET-PROTO-NO-MEMBERS" && d.Severity == ValidationSeverity.Warning && d.Message.Contains("EmptyPacket"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "NET-PROTO-NO-MEMBERS" && d.Message.Contains("ImplicitPacket"));
        Assert.DoesNotContain(report.Diagnostics, d => d.RuleId == "NET-PROTO-NO-MEMBERS" && d.Message.Contains("CleanPacket"));
        Assert.Contains(report.Diagnostics, d => d.RuleId == "NET-REQUIRED-ON-MISMATCH" && d.Message.Contains("requiredOnClient is false"));

        // Reuse compiled DLL to verify the other two NET-REQUIRED-ON-MISMATCH message branches
        var dllSrc = Path.Combine(modDir, "protomod.dll");
        foreach (var (roc, ros, expected) in new[]
        {
            ("false", "false", "requiredOnClient and requiredOnServer are false"),
            ("true", "false", "requiredOnServer is false")
        })
        {
            var variantDir = Path.Combine(_tempRoot, $"proto_req_{roc}_{ros}");
            Directory.CreateDirectory(variantDir);
            File.Copy(dllSrc, Path.Combine(variantDir, "protomod.dll"));
            File.WriteAllText(Path.Combine(variantDir, "modinfo.json"),
                $$"""{ "type": "Code", "modid": "protomod", "name": "protomod", "version": "1.0.0", "side": "Universal", "requiredOnClient": {{roc}}, "requiredOnServer": {{ros}} }""");
            var variantReport = _validator.ValidateMod(variantDir, buildCode: false);
            Assert.Contains(variantReport.Diagnostics, d => d.RuleId == "NET-REQUIRED-ON-MISMATCH" && d.Message.Contains(expected));
        }
    }

    private static string CompileNetworkStubs(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "NetStubs.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
            <ImplicitUsings>enable</ImplicitUsings>
          </PropertyGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(dir, "Stubs.cs"), """
        namespace ProtoBuf
        {
            public enum ImplicitFields { None = 0, AllPublic = 1, AllFields = 2 }
            [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
            public sealed class ProtoContractAttribute : Attribute
            {
                public bool SkipConstructor { get; set; }
                public ImplicitFields ImplicitFields { get; set; }
            }
            [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
            public sealed class ProtoMemberAttribute : Attribute
            {
                public ProtoMemberAttribute(int tag) { Tag = tag; }
                public int Tag { get; }
            }
        }
        namespace Vintagestory.API.Common
        {
            public interface INetworkChannel
            {
                INetworkChannel RegisterMessageType<T>();
            }
            public interface INetworkAPI
            {
                INetworkChannel RegisterChannel(string channelName);
            }
            public interface ICoreAPI { INetworkAPI Network { get; } }
            public abstract class ModSystem
            {
                public virtual void Start(ICoreAPI api) { }
                public virtual void StartServerSide(Vintagestory.API.Server.ICoreServerAPI api) { }
                public virtual void StartClientSide(Vintagestory.API.Client.ICoreClientAPI api) { }
            }
        }
        namespace Vintagestory.API.Server
        {
            public interface ICoreServerAPI : Vintagestory.API.Common.ICoreAPI { }
        }
        namespace Vintagestory.API.Client
        {
            public interface ICoreClientAPI : Vintagestory.API.Common.ICoreAPI { }
            public class GuiDialog { }
        }
        namespace Cairo
        {
            public class Context { }
        }
        """);

        var outDir = Path.Combine(dir, "out");
        RunDotnetBuild(Path.Combine(dir, "NetStubs.csproj"), outDir);
        return Path.Combine(outDir, "NetStubs.dll");
    }

    private string CompileModAssembly(
        string dir,
        string modId,
        string side,
        bool? requiredOnClient,
        bool? requiredOnServer,
        string sourceCode)
    {
        Directory.CreateDirectory(dir);
        var roc = requiredOnClient.HasValue ? $", \"requiredOnClient\": {(requiredOnClient.Value ? "true" : "false")}" : "";
        var ros = requiredOnServer.HasValue ? $", \"requiredOnServer\": {(requiredOnServer.Value ? "true" : "false")}" : "";
        File.WriteAllText(Path.Combine(dir, "modinfo.json"),
            $$"""{ "type": "Code", "modid": "{{modId}}", "name": "{{modId}}", "version": "1.0.0", "side": "{{side}}"{{roc}}{{ros}} }""");
        File.WriteAllText(Path.Combine(dir, $"{modId}.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="NetStubs">
              <HintPath>{_stubDll}</HintPath>
              <Private>false</Private>
            </Reference>
          </ItemGroup>
        </Project>
        """);
        File.WriteAllText(Path.Combine(dir, "Mod.cs"), sourceCode);
        var buildOut = Path.Combine(dir, "build_out");
        RunDotnetBuild(Path.Combine(dir, $"{modId}.csproj"), buildOut);
        File.Copy(Path.Combine(buildOut, $"{modId}.dll"), Path.Combine(dir, $"{modId}.dll"), overwrite: true);
        Directory.Delete(buildOut, recursive: true);
        return dir;
    }

    private static void RunDotnetBuild(string csproj, string outDir)
    {
        var psi = new ProcessStartInfo("dotnet", $"build \"{csproj}\" --nologo -c Release -o \"{outDir}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);
        Assert.True(proc.ExitCode == 0, $"Build failed for {csproj}:\n{stdout}\n{stderr}");
    }
}
