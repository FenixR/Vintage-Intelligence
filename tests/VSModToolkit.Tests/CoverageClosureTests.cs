using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.ApiIndex;
using VSModToolkit.Core.Assets;
using VSModToolkit.Core.DebugBridge;
using VSModToolkit.Core.Export;
using VSModToolkit.Core.InstallRegistry;
using VSModToolkit.Core.Patches;
using VSModToolkit.Core.Porting;
using VSModToolkit.Core.Smoke;
using VSModToolkit.Core.Tools;
using VSModToolkit.Core.Validation;
using Xunit;

namespace VSModToolkit.Tests;

public sealed class CoverageClosureTests : IDisposable
{
    private readonly string _tempDir;

    public CoverageClosureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"vsmod_covclose_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void VersionDiffService_DiskAssetAndApiQueryHelpers_CoverAllBranches()
    {
        var smallShape = new VanillaAssetDiffRow("game:shapes/a.json", "game", "shapes", Path.Combine(_tempDir, "a.json"), ".json", 100, "{}");
        var largeBlock = new VanillaAssetDiffRow("game:blocktypes/b.json", "game", "blocktypes", Path.Combine(_tempDir, "b.json"), ".json", 5_000_000, "{}");
        var smallBlockA = Path.Combine(_tempDir, "blkA.json");
        var smallBlockB = Path.Combine(_tempDir, "blkB.json");
        File.WriteAllText(smallBlockA, """{ "code": "oak", "hp": 1 }""");
        File.WriteAllText(smallBlockB, """{ "code": "oak", "hp": 2, "newKey": true }""");

        Assert.True(VersionDiffService.ShouldSkipLargeDiskAsset("game:shapes/a.json", smallShape, smallShape, new(false, false, false, null)));
        Assert.False(VersionDiffService.ShouldSkipLargeDiskAsset("game:shapes/a.json", smallShape, smallShape, new(true, false, true, "a")));
        Assert.True(VersionDiffService.ShouldSkipLargeDiskAsset("game:blocktypes/b.json", largeBlock, largeBlock, new(false, false, true, null)));
        Assert.False(VersionDiffService.ShouldSkipLargeDiskAsset("game:blocktypes/b.json", largeBlock, largeBlock, new(true, false, true, null)));

        var rowA = new VanillaAssetDiffRow("game:blocktypes/oak.json", "game", "blocktypes", smallBlockA, ".json", new FileInfo(smallBlockA).Length, "{}");
        var rowB = new VanillaAssetDiffRow("game:blocktypes/oak.json", "game", "blocktypes", smallBlockB, ".json", new FileInfo(smallBlockB).Length, "{}");
        var diff = VersionDiffService.DiffDiskAssetPair("game:blocktypes/oak.json", rowA, rowB, new(true, false, true, null));
        Assert.NotNull(diff);
        Assert.Equal(AssetDiffKind.AssetSchemaChanged, diff!.Kind);

        Assert.Null(VersionDiffService.DiffDiskAssetPair("game:blocktypes/oak.json", rowA, rowA, new(true, false, true, null)));
        Assert.Null(VersionDiffService.DiffDiskAssetPair("game:shapes/a.json", smallShape, smallShape, new(false, false, false, null)));
        Assert.Null(VersionDiffService.DiffDiskAssetPair("game:blocktypes/missing.json",
            smallShape with { OriginPath = Path.Combine(_tempDir, "nope1.json") },
            smallShape with { OriginPath = Path.Combine(_tempDir, "nope2.json") },
            new(true, false, true, null)));

        var entry = new ApiDiffEntry(ApiDiffKind.MemberChanged, "VintagestoryAPI", "Vintagestory.API.BlockPos", "int X", "oldFoo", "newBar", true);
        Assert.True(VersionDiffService.ApiEntryMatchesQuery(entry, "BlockPos"));
        Assert.True(VersionDiffService.ApiEntryMatchesQuery(entry, "int X"));
        Assert.True(VersionDiffService.ApiEntryMatchesQuery(entry, "oldFoo"));
        Assert.True(VersionDiffService.ApiEntryMatchesQuery(entry, "newBar"));
        Assert.False(VersionDiffService.ApiEntryMatchesQuery(entry, "zzz_missing"));

        Assert.Equal(0, VersionDiffService.GetApiQueryRank(entry, "Vintagestory.API.BlockPos"));
        Assert.Equal(0, VersionDiffService.GetApiQueryRank(entry, "BlockPos"));
        Assert.Equal(1, VersionDiffService.GetApiQueryRank(entry, "Block"));
        Assert.Equal(2, VersionDiffService.GetApiQueryRank(entry, "oldFoo"));

        var parts = new List<string>();
        VersionDiffService.AppendSetDiff(parts, "behaviors", ["A", "B"], ["B", "C"]);
        Assert.Contains(parts, p => p.Contains("-behaviors: [A]"));
        Assert.Contains(parts, p => p.Contains("+behaviors: [C]"));
    }

    [Fact]
    public void ModPortingAuditor_GenericParamsAndFailingCsproj_Work()
    {
        Assert.True(ModPortingAuditor.ParametersCompatibleWithGenerics(["System.Int32", "!0"], ["System.Int32", "System.String"]));
        Assert.True(ModPortingAuditor.ParametersCompatibleWithGenerics(["System.String"], ["!!0"]));
        Assert.False(ModPortingAuditor.ParametersCompatibleWithGenerics(["System.Int32"], ["System.String"]));

        var badCsproj = Path.Combine(_tempDir, "Broken.csproj");
        File.WriteAllText(badCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_tempDir, "Broken.cs"), "class Broken { invalid syntax !!! }");

        var findings = new List<string>();
        var dlls = new List<(string, string)>();
        ModPortingAuditor.TryBuildCsproj(
            "Broken.csproj",
            badCsproj,
            _tempDir,
            Path.Combine(_tempDir, "out"),
            dlls,
            (code, _, _, _, _, _) => findings.Add(code));
        Assert.Contains("PORT-CSHARP-BUILD-FAILED", findings);
        Assert.Empty(dlls);
    }

    [Fact]
    public void MergedAssetExportService_RuntimeProcessHelpers_Work()
    {
        var psi = MergedAssetExportService.BuildRuntimeProcessStartInfo("cmd.exe", _tempDir, "server", _tempDir, true, ["/c", "echo dump-ok"]);
        Assert.True(psi.RedirectStandardInput);
        Assert.Equal("1", psi.Environment["VSMOD_DUMP_INCLUDE_VANILLA"]);
        Assert.Equal(_tempDir, psi.Environment["VSMOD_DUMP_DIR"]);

        var sb = new StringBuilder();
        var gate = new object();
        MergedAssetExportService.AppendTail(sb, gate, null);
        MergedAssetExportService.AppendTail(sb, gate, "");
        MergedAssetExportService.AppendTail(sb, gate, new string('x', 2500));
        Assert.True(sb.Length <= 2000);

        var statusFile = Path.Combine(_tempDir, "status.json");
        var (detectedMissing, tail) = MergedAssetExportService.RunRuntimeProcessUntilDump(psi, "cmd.exe", "server", statusFile, 5);
        Assert.False(detectedMissing);
        Assert.Contains("dump-ok", tail);

        File.WriteAllText(statusFile, "{}");
        var psi2 = MergedAssetExportService.BuildRuntimeProcessStartInfo("cmd.exe", _tempDir, "client", _tempDir, false, ["/c", "echo hi"]);
        var (detectedPresent, _) = MergedAssetExportService.RunRuntimeProcessUntilDump(psi2, "cmd.exe", "client", statusFile, 5);
        Assert.True(detectedPresent);
    }

    [Fact]
    public void SystemDebugProcessLauncher_EnvBlockAndDetachedExit_Work()
    {
        var psi = new ProcessStartInfo("cmd.exe") { WorkingDirectory = _tempDir };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("exit 0");
        psi.Environment["VSMOD_B"] = "2";
        psi.Environment["VSMOD_A"] = "1";
        var block = SystemDebugProcessLauncher.BuildUnicodeEnvironmentBlock(psi);
        Assert.Contains("VSMOD_A=1\0", block);
        Assert.Contains("VSMOD_B=2\0", block);
        Assert.True(block.IndexOf("VSMOD_A=", StringComparison.Ordinal) < block.IndexOf("VSMOD_B=", StringComparison.Ordinal));
        Assert.EndsWith("\0\0", block);

        var launcher = new SystemDebugProcessLauncher();
        var pid = launcher.StartDetached(psi);
        Assert.True(pid > 0);
        launcher.TryCloseAndKill(pid, isClientWindow: false, gracefulWaitMs: 2_000);
        Assert.True(launcher.TryCloseAndKill(0, isClientWindow: false, gracefulWaitMs: 100));
        Assert.True(launcher.TryCloseAndKill(999_999_999, isClientWindow: true, gracefulWaitMs: 100));
    }

    [Fact]
    public async Task LoopbackDebugBridgeHttpClient_SendAsync_HandlesOkAndTimeout()
    {
        using var okClient = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"side":"server","data":{"ready":true}}""", Encoding.UTF8, "application/json")
            })));
        var ok = await new LoopbackDebugBridgeHttpClient(okClient)
            .SendAsync(5000, "tok", "POST", "health", new JObject { ["ping"] = true }, TimeSpan.FromSeconds(3));
        Assert.True(ok.Ok);
        Assert.Equal("server", ok.Side);

        using var timeoutClient = new HttpClient(new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var timeout = await new LoopbackDebugBridgeHttpClient(timeoutClient)
            .SendAsync(5000, "tok", "GET", "/health", null, TimeSpan.FromMilliseconds(50));
        Assert.False(timeout.Ok);
        Assert.Equal("TimeoutException", timeout.ExceptionType);

        using var errClient = new HttpClient(new StubHandler((_, _) => throw new InvalidOperationException("boom")));
        var err = await new LoopbackDebugBridgeHttpClient(errClient)
            .SendAsync(5000, "tok", "GET", "/health", null, TimeSpan.FromSeconds(1));
        Assert.False(err.Ok);
        Assert.Equal("InvalidOperationException", err.ExceptionType);

        var badJson = LoopbackDebugBridgeHttpClient.ParseResponse("not-json", 502);
        Assert.False(badJson.Ok);
        Assert.Equal("JsonException", badJson.ExceptionType);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    [Fact]
    public void SandboxSmokeRunnerService_CopyDirectoryRecursiveAndStageBuiltCsprojs_Work()
    {
        var src = Path.Combine(_tempDir, "srcmod");
        var dst = Path.Combine(_tempDir, "dstmod");
        Directory.CreateDirectory(Path.Combine(src, "assets"));
        Directory.CreateDirectory(Path.Combine(src, "bin"));
        File.WriteAllText(Path.Combine(src, "assets", "a.json"), "{}");
        File.WriteAllText(Path.Combine(src, "bin", "skip.dll"), "x");

        SandboxSmokeRunnerService.CopyDirectoryRecursive(src, dst);
        Assert.True(File.Exists(Path.Combine(dst, "assets", "a.json")));
        Assert.False(Directory.Exists(Path.Combine(dst, "bin")));

        var badCsproj = Path.Combine(_tempDir, "BadSmoke.csproj");
        File.WriteAllText(badCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_tempDir, "BadSmoke.cs"), "broken {");
        var err = SandboxSmokeRunnerService.StageBuiltCsprojs([badCsproj], _tempDir, Path.Combine(_tempDir, "bo"), Path.Combine(_tempDir, "do"));
        Assert.NotNull(err);
    }

    public sealed class SampleEventAndFromBytesFixture
    {
        public event EventHandler? InstanceChanged;
        public static event EventHandler? StaticChanged;
        [Obsolete("use NewChanged")]
        public event EventHandler? OldChanged;

        public void RaiseAll()
        {
            InstanceChanged?.Invoke(this, EventArgs.Empty);
            StaticChanged?.Invoke(null, EventArgs.Empty);
            OldChanged?.Invoke(this, EventArgs.Empty);
        }

        public void FromBytes(BinaryReader reader) { _ = reader; }
    }

    [Fact]
    public void BinaryApiSnapshotBuilder_ReadEvents_CapturesInstanceStaticAndObsoleteEvents()
    {
        var snapshot = BinaryApiSnapshotBuilder.BuildFromAssemblies("test", [typeof(SampleEventAndFromBytesFixture).Assembly.Location]);
        var fullName = typeof(SampleEventAndFromBytesFixture).FullName!;
        Assert.True(snapshot.TypesByFullName.TryGetValue(fullName, out var typeSnap));
        var events = typeSnap!.Members.Where(m => m.MemberKind == "event").ToList();
        Assert.Contains(events, e => e.Name == "InstanceChanged" && !e.IsStatic);
        Assert.Contains(events, e => e.Name == "StaticChanged" && e.IsStatic);
        Assert.Contains(events, e => e.Name == "OldChanged" && e.Obsolete is not null);
    }

    [Fact]
    public void ModPortingAuditor_CheckFromBytesAndLoadFromZipAndBuild_CoverBranches()
    {
        var dllPath = typeof(SampleEventAndFromBytesFixture).Assembly.Location;
        var findings = new List<string>();
        using (var fs = File.OpenRead(dllPath))
        using (var pe = new PEReader(fs))
        {
            var mr = pe.GetMetadataReader();
            foreach (var mdh in mr.MethodDefinitions)
            {
                var md = mr.GetMethodDefinition(mdh);
                if (mr.GetString(md.Name) == "FromBytes")
                    ModPortingAuditor.CheckFromBytesBinaryReader(md, "test.dll", "msg", "sug", (code, _, _, _, _, _) => findings.Add(code));
            }
        }
        Assert.Contains("PORT-123-FROMBYTES-SPANREADER", findings);

        var zipPath = Path.Combine(_tempDir, "sample.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipEntry(zip, "modinfo.json", """{"modid":"sample","version":"1.0.0"}""");
            WriteZipEntry(zip, "assets/sample/blocktypes/a.json", "{}");
            WriteZipEntry(zip, "src/Main.cs", "class Main {}");
            WriteZipEntry(zip, "Sample.csproj", "<Project />");
            WriteZipEntry(zip, "VintagestoryAPI.dll", "fake");
            WriteZipEntry(zip, "Sample.dll", "fake");
            WriteZipEntry(zip, "bin/Debug/skip.dll", "skip");
        }

        var jsonEntries = new List<(string, string)>();
        var csEntries = new List<(string, string)>();
        var csprojEntries = new List<(string, string, string)>();
        var dllFiles = new List<(string, string)>();
        var tempFiles = new List<string>();
        string? modInfo = null;
        ModPortingAuditor.LoadFromZip(zipPath, jsonEntries, csEntries, csprojEntries, dllFiles, tempFiles, ref modInfo);
        foreach (var f in tempFiles) File.Delete(f);
        Assert.NotNull(modInfo);
        Assert.Single(jsonEntries);
        Assert.Single(csEntries);
        Assert.Single(csprojEntries);
        Assert.Single(dllFiles);

        var tempDirs = new List<string>();
        var portFindings = new List<string>();
        var profile = new VsInstallProfile("test", _tempDir, "net10.0", "1.23.0");
        Assert.Empty(ModPortingAuditor.BuildModProjectsIfRequested(false, true, csprojEntries, profile, tempDirs, (c, _, _, _, _, _) => portFindings.Add(c)));
        var badCsproj = Path.Combine(_tempDir, "PortBad.csproj");
        File.WriteAllText(badCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_tempDir, "PortBad.cs"), "broken {");
        ModPortingAuditor.BuildModProjectsIfRequested(true, true, [("PortBad.csproj", badCsproj, "<Project />")], profile, tempDirs, (c, _, _, _, _, _) => portFindings.Add(c));
        foreach (var d in tempDirs) { if (Directory.Exists(d)) Directory.Delete(d, true); }
        Assert.Contains("PORT-CSHARP-BUILD-FAILED", portFindings);
    }

    private static void WriteZipEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name);
        using var sw = new StreamWriter(entry.Open(), Encoding.UTF8);
        sw.Write(content);
    }

    [Fact]
    public void ModValidatorService_BuildModProjectsIfRequested_CoversBranches()
    {
        var tempDirs = new List<string>();
        var diags = new List<ValidationDiagnostic>();
        var emptyDir = Path.Combine(_tempDir, "valempty");
        Directory.CreateDirectory(emptyDir);
        Assert.Empty(ModValidatorService.BuildModProjectsIfRequested(emptyDir, false, true, null, tempDirs, diags));
        Assert.Empty(ModValidatorService.BuildModProjectsIfRequested(emptyDir, true, true, null, tempDirs, diags));

        var modDir = Path.Combine(_tempDir, "valmod");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "Mod.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(modDir, "Mod.cs"), "broken {");
        Assert.Empty(ModValidatorService.BuildModProjectsIfRequested(modDir, true, true, null, tempDirs, diags));

        var fakeGame = Path.Combine(_tempDir, "fakegame");
        Directory.CreateDirectory(fakeGame);
        File.WriteAllText(Path.Combine(fakeGame, "VintagestoryAPI.dll"), "stub");
        var profile = new VsInstallProfile("test", fakeGame, "net10.0", "1.23.0");
        ModValidatorService.BuildModProjectsIfRequested(modDir, true, true, profile, tempDirs, diags);
        foreach (var d in tempDirs) { if (Directory.Exists(d)) Directory.Delete(d, true); }
        Assert.Contains(diags, d => d.RuleId == "CSHARP-BUILD-FAILED");
    }

    [Fact]
    public void DecompilerService_DecompileMember_HitsAndThrowsOnMissing()
    {
        var svc = new DecompilerService();
        var dllPath = typeof(SampleEventAndFromBytesFixture).Assembly.Location;
        var profile = new VsInstallProfile("test", Path.GetDirectoryName(dllPath)!, "net10.0", "1.23.0");
        var fullName = typeof(SampleEventAndFromBytesFixture).FullName!;
        var code = svc.DecompileType(profile, fullName, memberName: "RaiseAll", assemblyPathOverride: dllPath);
        Assert.Contains("InstanceChanged", code);
        var ex = Assert.Throws<InvalidOperationException>(() =>
            svc.DecompileType(profile, fullName, memberName: "NoSuchMember", assemblyPathOverride: dllPath));
        Assert.DoesNotContain("Did you mean:", ex.Message);

        var typoEx = Assert.Throws<InvalidOperationException>(() =>
            svc.DecompileType(profile, fullName, memberName: "RaiseAl", assemblyPathOverride: dllPath));
        Assert.Contains("Did you mean: RaiseAll", typoEx.Message);
    }

    [Fact]
    public void SystemSmokeProcessRunner_TryCloseMainWindow_HandlesExitedProcess()
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { CreateNoWindow = true, UseShellExecute = false })!;
        proc.WaitForExit(5000);
        SystemSmokeProcessRunner.TryCloseMainWindow(proc);
    }

    public static class SampleAsyncFixture
    {
        public static async Task DoWorkAsync()
        {
            await Task.Yield();
        }
    }

    [Fact]
    public unsafe void RemainingCrapHelpers_CoverAllBranches()
    {
        // NetworkContractScanner.TrySkipNamedArgValue
        byte[] blob = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 1, (byte)'a', 0];
        fixed (byte* ptr = blob)
        {
            var r1 = new BlobReader(ptr, blob.Length);
            Assert.True(NetworkContractScanner.TrySkipNamedArgValue(ref r1, 0x02));
            Assert.True(NetworkContractScanner.TrySkipNamedArgValue(ref r1, 0x06));
            Assert.True(NetworkContractScanner.TrySkipNamedArgValue(ref r1, 0x08));
            Assert.True(NetworkContractScanner.TrySkipNamedArgValue(ref r1, 0x0A));
            var rStr = new BlobReader(ptr + 16, 3);
            Assert.True(NetworkContractScanner.TrySkipNamedArgValue(ref rStr, 0x0E));
            var rBad = new BlobReader(ptr, blob.Length);
            Assert.False(NetworkContractScanner.TrySkipNamedArgValue(ref rBad, 0xFF));
        }

        // VersionDiffService.CompareMemberSignatures
        var m1 = new ApiMemberSnapshot("property", "Val", "int Val", "prop:Val[]", "System.Int32", false, true, false, 0, 0, [], null, HasGetter: true, HasSetter: false);
        var m2 = new ApiMemberSnapshot("property", "Val", "string Val", "prop:Val[]", "System.String", true, false, false, 0, 0, [], null, HasGetter: false, HasSetter: true);
        var (notes, isBreaking) = VersionDiffService.CompareMemberSignatures(m1, m2);
        Assert.True(isBreaking);
        Assert.Contains(notes, n => n.Contains("type"));
        Assert.Contains(notes, n => n.Contains("static"));
        Assert.Contains(notes, n => n.Contains("virtual"));
        Assert.Contains(notes, n => n.Contains("getter removed"));
        Assert.Contains(notes, n => n.Contains("setter added"));

        // ModPortingAuditor.ReadModInfo
        Assert.Equal((null, "Universal"), ModPortingAuditor.ReadModInfo(null));
        Assert.Equal((null, "Universal"), ModPortingAuditor.ReadModInfo("{not json"));
        Assert.Equal((null, "Universal"), ModPortingAuditor.ReadModInfo("[]"));
        Assert.Equal((null, "Universal"), ModPortingAuditor.ReadModInfo("""{"modid":"","side":""}"""));
        Assert.Equal(("mymod", "Server"), ModPortingAuditor.ReadModInfo("""{"modid":"mymod","side":"Server"}"""));

        // WildcardReachabilityAnalyzer.CountVariantGroupStates
        var vgObj = JObject.Parse("""{"states":["a","b"],"loadFromProperties":"block/wood","loadFromPropertiesCombine":["block/rock",""]}""");
        Assert.Equal(6, WildcardReachabilityAnalyzer.CountVariantGroupStates(vgObj, _ => 2));
        Assert.Equal(2, WildcardReachabilityAnalyzer.CountVariantGroupStates(vgObj, null));

        // AssetTools.FormatSearchResult
        var profile = new VsInstallProfile("test", _tempDir, "net10.0", "1.23.0");
        var emptyRes = new AssetSearchResult("test", 0, [], [], [], ["game:blocktypes/oak.json"]);
        var emptyText = AssetTools.FormatSearchResult(emptyRes, profile, "oakz", "game", "blocktypes", null, false, false);
        Assert.Contains("Did you mean", emptyText);
        var countRes = new AssetSearchResult("test", 3, [], [], [], []);
        var countText = AssetTools.FormatSearchResult(countRes, profile, "oak", "game", "blocktypes", null, true, false);
        Assert.Contains("3", countText);
        var populatedRes = new AssetSearchResult("test", 1,
            [new AssetSummary("game:blocktypes/oak.json", "game", "blocktypes", "game:blocktypes/oak.json", "vanilla", "disk", 42)],
            ["game"], ["blocktypes"], []);
        var populatedText = AssetTools.FormatSearchResult(populatedRes, profile, "oak", "game", "blocktypes", null, false, false);
        Assert.Contains("game:blocktypes/oak.json", populatedText);

        // PortingTools.FormatDiffReport (IsEmptyLiveQueryResult + AppendEmptyQueryHint)
        var emptyLive = new VersionDiffReport("1.22", "1.22", "1.23", "1.23", true, true, null, 0, 0, [], 0, 0, 0, 0, [], [], null, null, null, [], []);
        var diffText = PortingTools.FormatDiffReport(emptyLive, "all", "nonexistent", "VintagestoryAPI", "game", "blocktypes");
        Assert.Contains("0 matches for query `nonexistent`", diffText);

        // CilSideIsolationScanner.InspectDirectStateMachines
        var dllPath = typeof(SampleAsyncFixture).Assembly.Location;
        using (var fs = File.OpenRead(dllPath))
        using (var pe = new PEReader(fs))
        {
            var mr = pe.GetMetadataReader();
            var map = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
            foreach (var tdh in mr.TypeDefinitions)
            {
                var full = CilSideIsolationScanner.GetTypeFullName(mr, mr.GetTypeDefinition(tdh));
                if (!string.IsNullOrEmpty(full)) map[full] = tdh;
            }
            var smName = map.Keys.FirstOrDefault(k => k.Contains("DoWorkAsync"));
            var emitted = new List<string>();
            var names = smName is null ? new List<string> { "Missing.Sm" } : new List<string> { "Missing.Sm", smName };
            CilSideIsolationScanner.InspectDirectStateMachines(pe, mr, "Owner", "DoWorkAsync", names, map, new(), (l, t, _) => emitted.Add($"{l}|{t}"), "hint");
            Assert.Empty(emitted);
        }

        // ModValidatorService.TryReadWorldPropertyVariantCount (missing asset -> null)
        var home = Path.Combine(_tempDir, "home");
        Directory.CreateDirectory(home);
        var reg = new InstallRegistryService(new ToolkitPaths(home));
        var assetSvc = new AssetIndexService(reg);
        var apiSvc = new ApiIndexService(reg);
        var validator = new ModValidatorService(reg, assetSvc, apiSvc);
        Assert.Null(validator.TryReadWorldPropertyVariantCount(profile, "game:worldproperties/missing.json"));

        // ModValidatorService CheckByTypeBaseRefs via ValidateMod
        var btMod = Path.Combine(_tempDir, "btmod");
        Directory.CreateDirectory(Path.Combine(btMod, "assets", "btmod", "blocktypes"));
        File.WriteAllText(Path.Combine(btMod, "modinfo.json"), """{"modid":"btmod","name":"BT","version":"1.0.0","side":"Universal","type":"content"}""");
        File.WriteAllText(Path.Combine(btMod, "assets", "btmod", "blocktypes", "test.json"),
            """{"code":"test","shapeByType":{"*":{"base":"btmod:block/missing"}}}""");
        var valReport = validator.ValidateMod(btMod, null, buildCode: false);
        Assert.NotEmpty(valReport.Diagnostics);

        // WindowsClientSilencer.ShouldRestoreForeground
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(IntPtr.Zero, new IntPtr(1), new IntPtr(2)));
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(new IntPtr(1), new IntPtr(1), IntPtr.Zero));
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(new IntPtr(1), new IntPtr(1), new IntPtr(1)));
        Assert.False(WindowsClientSilencer.ShouldRestoreForeground(new IntPtr(1), new IntPtr(1), new IntPtr(999_999)));
    }

    [Fact]
    public void JsonPatchSimulatorService_EdgeCases_CoverLowCoverageBranches()
    {
        var home = Path.Combine(_tempDir, "ps_home");
        Directory.CreateDirectory(home);
        var reg = new InstallRegistryService(new ToolkitPaths(home));
        var assetSvc = new AssetIndexService(reg);
        var sim = new JsonPatchSimulatorService(reg, assetSvc);

        var modDir = Path.Combine(_tempDir, "ps_mod");
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "psmod", "blocktypes"));
        Directory.CreateDirectory(Path.Combine(modDir, "assets", "psmod", "patches"));
        File.WriteAllText(Path.Combine(modDir, "modinfo.json"), """{"modid":"psmod","version":"1.0.0"}""");
        File.WriteAllText(Path.Combine(modDir, "assets", "psmod", "blocktypes", "a.json"), """{"code":"a","hp":1}""");
        File.WriteAllText(Path.Combine(modDir, "assets", "psmod", "patches", "bad.json"), "{ not json");
        File.WriteAllText(Path.Combine(modDir, "assets", "psmod", "patches", "obj.json"), """{"op":"replace"}""");
        File.WriteAllText(Path.Combine(modDir, "assets", "psmod", "patches", "cases.json"),
            """
            [
              "not-an-object",
              { "op": "replace", "path": "/hp", "value": 2 },
              { "op": "replace", "file": "psmod:blocktypes/missing", "path": "/hp", "value": 2 },
              { "op": "replace", "file": "psmod:blocktypes/*", "path": "/hp", "value": 3, "condition": { "when": "flag", "isValue": "true" } },
              { "op": "replace", "file": "psmod:blocktypes/a", "path": "/hp", "value": 9, "condition": { "when": "num", "useValue": true } },
              { "op": "replace", "file": "psmod:blocktypes/a", "path": "/hp", "value": 4, "condition": { "when": "flag", "isValue": "false" } },
              { "op": "replace", "file": "psmod:blocktypes/a", "path": "/hp", "value": 5, "condition": { "when": "unsetKey", "isValue": "true" } }
            ]
            """);

        var extraDir = Path.Combine(_tempDir, "ps_extra");
        var subMod = Path.Combine(extraDir, "submod");
        Directory.CreateDirectory(subMod);
        File.WriteAllText(Path.Combine(subMod, "modinfo.json"), """{"modid":"submod","version":"1.0.0"}""");
        var zipExtra = Path.Combine(extraDir, "zipmod.zip");
        using (var zip = ZipFile.Open(zipExtra, ZipArchiveMode.Create))
            WriteZipEntry(zip, "modinfo.json", """{"modid":"zipmod","version":"1.0.0"}""");

        var fakeGame = Path.Combine(_tempDir, "ps_game");
        Directory.CreateDirectory(fakeGame);
        File.WriteAllText(Path.Combine(fakeGame, "VintagestoryAPI.dll"), "stub");
        reg.RegisterInstall(fakeGame, alias: "1.23.0");

        var report = sim.SimulatePatches(
            modDir,
            version: "1.23.0",
            worldConfigJson: """{"flag":true,"num":7}""",
            includeInstalledModpack: false,
            extraModPaths: [extraDir, Path.Combine(_tempDir, "does_not_exist"), modDir]);

        Assert.Contains(report.Entries, e => e.Status == PatchOutcomeStatus.Applied);
        Assert.Contains(report.Entries, e => e.Status == PatchOutcomeStatus.SkippedCondition);
        Assert.Contains(report.Entries, e => e.Status == PatchOutcomeStatus.TargetFileNotFound);
        Assert.Contains(report.Entries, e => e.Status == PatchOutcomeStatus.OperationError);
    }
}
