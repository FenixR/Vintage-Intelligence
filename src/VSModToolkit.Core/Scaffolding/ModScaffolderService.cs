using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace VSModToolkit.Core.Scaffolding;

public sealed partial class ModScaffolderService
{
    private static readonly string[] ValidTemplates = ["theme", "content", "code"];
    private static readonly string[] ValidSides = ["Universal", "Client", "Server"];

    private static readonly IReadOnlyDictionary<string, (string ResourceSuffix, string RelativeOutput)[]> TemplateMap =
        new Dictionary<string, (string, string)[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["theme"] =
            [
                ("Templates.theme.modinfo.json.template", "modinfo.json"),
                ("Templates.theme.assets.__MODID__.lang.en.json.template", "assets/__MODID__/lang/en.json")
            ],
            ["content"] =
            [
                ("Templates.content.modinfo.json.template", "modinfo.json"),
                ("Templates.content.assets.__MODID__.lang.en.json.template", "assets/__MODID__/lang/en.json"),
                ("Templates.content.assets.__MODID__.patches.sample-patch.json.template", "assets/__MODID__/patches/sample-patch.json")
            ],
            ["code"] =
            [
                ("Templates.code.modinfo.json.template", "modinfo.json"),
                ("Templates.code.assets.__MODID__.lang.en.json.template", "assets/__MODID__/lang/en.json"),
                ("Templates.code.__PROJECT_NAME__.csproj.template", "__PROJECT_NAME__.csproj"),
                ("Templates.code.src.__CLASS_NAME__ModSystem.cs.template", "src/__CLASS_NAME__ModSystem.cs")
            ]
        };

    public static bool IsValidModId(string? modId)
    {
        if (string.IsNullOrEmpty(modId)) return false;
        for (int i = 0; i < modId.Length; i++)
        {
            var c = modId[i];
            if (!(c is >= 'a' and <= 'z') && (!(c is >= '0' and <= '9') || i == 0))
                return false;
        }
        return true;
    }

    public static string SuggestValidModId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "mymod";
        var cleaned = new string(raw.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (string.IsNullOrEmpty(cleaned)) return "mymod";
        return char.IsAsciiDigit(cleaned[0]) ? "mod" + cleaned : cleaned;
    }

    public ScaffoldResult Scaffold(ScaffoldRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (templateType, side, entries) = ValidateRequest(request);
        var outDir = Path.GetFullPath(request.OutputDirectory);
        var pascalName = ToPascalIdentifier(request.ModId);
        var plannedFiles = PlanOutputFiles(outDir, request, entries, pascalName);
        var created = RenderTemplateFiles(outDir, request, side, pascalName, plannedFiles);

        if (request.IncludeNetworking)
            created.Add(WriteNetworkingConfigFile(outDir, pascalName, request.Overwrite));

        return new ScaffoldResult(outDir, request.ModId, templateType, side, created);
    }

    private static (string TemplateType, string Side, (string ResourceSuffix, string RelativeOutput)[] Entries) ValidateRequest(ScaffoldRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
            throw new InvalidOperationException("outputDirectory must not be empty.");

        if (!IsValidModId(request.ModId))
        {
            throw new InvalidOperationException(
                $"Invalid modId '{request.ModId}'. Vintage Story ModID must match ^[a-z][a-z0-9]*$ (lowercase ASCII letters and digits, starting with a letter). Suggested: '{SuggestValidModId(request.ModId)}'.");
        }

        var templateType = (request.TemplateType ?? "content").Trim().ToLowerInvariant();
        if (!TemplateMap.TryGetValue(templateType, out var entries))
            throw new InvalidOperationException($"Invalid templateType '{request.TemplateType}'. Expected one of: {string.Join(", ", ValidTemplates)}.");

        var rawSide = (request.Side ?? "Universal").Trim();
        var side = ValidSides.FirstOrDefault(s => s.Equals(rawSide, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Invalid side '{request.Side}'. Expected one of: {string.Join(", ", ValidSides)}.");

        ValidateTemplateOptions(request, templateType);
        return (templateType, side, entries);
    }

    private static void ValidateTemplateOptions(ScaffoldRequest request, string templateType)
    {
        if ((request.IncludeHarmony || request.IncludeNetworking) && templateType != "code")
            throw new InvalidOperationException("includeHarmony=true and includeNetworking=true are only valid when templateType='code'.");
    }

    private static List<(string ResourceSuffix, string DestinationPath)> PlanOutputFiles(
        string outDir,
        ScaffoldRequest request,
        (string ResourceSuffix, string RelativeOutput)[] entries,
        string pascalName)
    {
        var pathTokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["__MODID__"] = request.ModId,
            ["__PROJECT_NAME__"] = request.ModId,
            ["__CLASS_NAME__"] = pascalName
        };

        var planned = new List<(string, string)>();
        foreach (var (resSuffix, relOut) in entries)
        {
            var destPath = Path.Combine(outDir, ReplaceTokensSinglePass(relOut, pathTokens).Replace('/', Path.DirectorySeparatorChar));
            EnsureCanWrite(destPath, request.Overwrite);
            planned.Add((resSuffix, destPath));
        }
        return planned;
    }

    private static void EnsureCanWrite(string destPath, bool overwrite)
    {
        if (!overwrite && File.Exists(destPath))
            throw new InvalidOperationException($"Target file '{destPath}' already exists. Pass overwrite=true to replace existing files.");
    }

    private static List<string> RenderTemplateFiles(
        string outDir,
        ScaffoldRequest request,
        string side,
        string pascalName,
        List<(string ResourceSuffix, string DestinationPath)> plannedFiles)
    {
        var (usings, body) = BuildModSystemCode(pascalName, side, request.IncludeHarmony, request.IncludeNetworking);
        var refs = BuildExtraReferences(request.IncludeHarmony, request.IncludeNetworking);
        var assembly = typeof(ModScaffolderService).Assembly;
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var created = new List<string>();
        Directory.CreateDirectory(outDir);

        foreach (var (resSuffix, destPath) in plannedFiles)
        {
            var rendered = ReplaceTokensSinglePass(
                LoadEmbeddedTemplate(assembly, resSuffix),
                BuildFileTokens(request, side, pascalName, destPath, refs, usings, body));
            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.WriteAllText(destPath, rendered, encoding);
            created.Add(destPath);
        }
        return created;
    }

    private static Dictionary<string, string> BuildFileTokens(
        ScaffoldRequest request,
        string side,
        string pascalName,
        string destPath,
        string refs,
        string usings,
        string body)
    {
        var isJson = destPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
        var modName = string.IsNullOrWhiteSpace(request.ModName) ? request.ModId : request.ModName.Trim();
        var version = string.IsNullOrWhiteSpace(request.Version) ? "1.0.0" : request.Version.Trim();
        var author = string.IsNullOrWhiteSpace(request.Author) ? "ModAuthor" : request.Author.Trim();
        var desc = request.Description?.Trim() ?? "";
        string Esc(string v) => isJson ? JsonEscape(v) : v;

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["__MODID__"] = Esc(request.ModId),
            ["__MOD_NAME__"] = Esc(modName),
            ["__VERSION__"] = Esc(version),
            ["__DESCRIPTION__"] = Esc(desc),
            ["__AUTHOR__"] = Esc(author),
            ["__SIDE__"] = side,
            ["__PROJECT_NAME__"] = request.ModId,
            ["__NAMESPACE__"] = pascalName,
            ["__CLASS_NAME__"] = pascalName,
            ["__HARMONY_REFERENCE__"] = refs,
            ["__MODSYSTEM_USINGS__"] = usings,
            ["__MODSYSTEM_BODY__"] = body
        };
    }

    private static string BuildExtraReferences(bool includeHarmony, bool includeNetworking)
    {
        var sb = new StringBuilder();
        if (includeHarmony)
            sb.Append("\n    <Reference Include=\"0Harmony\">\n      <HintPath>$(VintageStoryPath)\\Lib\\0Harmony.dll</HintPath>\n      <Private>false</Private>\n    </Reference>");
        if (includeNetworking)
            sb.Append("\n    <Reference Include=\"protobuf-net\">\n      <HintPath>$(VintageStoryPath)\\Lib\\protobuf-net.dll</HintPath>\n      <Private>false</Private>\n    </Reference>");
        return sb.ToString();
    }

    private static string WriteNetworkingConfigFile(string outDir, string pascalName, bool overwrite)
    {
        var configPath = Path.Combine(outDir, "src", $"{pascalName}Config.cs");
        EnsureCanWrite(configPath, overwrite);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, BuildConfigDtoCode(pascalName), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return configPath;
    }

    private static string BuildConfigDtoCode(string className) =>
        $$"""
        using ProtoBuf;

        namespace {{className}};

        [ProtoContract]
        public sealed class {{className}}Config
        {
            [ProtoMember(1)]
            public bool Enabled { get; set; } = true;
        }
        """;

    private static (string Usings, string Body) BuildModSystemCode(string className, string side, bool includeHarmony, bool includeNetworking)
    {
        var usings = BuildModSystemUsings(side, includeHarmony);
        var body = new StringBuilder();
        AppendModSystemFields(body, className, side, includeHarmony, includeNetworking);

        if (side == "Universal")
            AppendUniversalLifecycle(body, className, includeHarmony, includeNetworking);
        else
            AppendSingleSideLifecycle(body, className, side, includeHarmony, includeNetworking);

        AppendDisposeMethod(body, includeHarmony);
        return (usings, body.ToString());
    }

    private static string BuildModSystemUsings(string side, bool includeHarmony)
    {
        var usings = new StringBuilder();
        if (includeHarmony) usings.AppendLine("using HarmonyLib;");
        if (side is "Universal" or "Client") usings.AppendLine("using Vintagestory.API.Client;");
        usings.AppendLine("using Vintagestory.API.Common;");
        if (side is "Universal" or "Server") usings.AppendLine("using Vintagestory.API.Server;");
        return usings.ToString();
    }

    private static void AppendModSystemFields(StringBuilder body, string className, string side, bool includeHarmony, bool includeNetworking)
    {
        if (includeHarmony)
        {
            body.AppendLine("    private Harmony? _harmony;");
            body.AppendLine();
        }
        if (!includeNetworking) return;
        body.AppendLine($"    private {className}Config _config = new();");
        if (side is "Universal" or "Server") body.AppendLine("    private IServerNetworkChannel? _serverChannel;");
        if (side is "Universal" or "Client") body.AppendLine("    private IClientNetworkChannel? _clientChannel;");
        body.AppendLine();
    }

    private static void AppendSingleSideLifecycle(StringBuilder body, string className, string side, bool includeHarmony, bool includeNetworking)
    {
        body.AppendLine($"    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.{side};");
        body.AppendLine();
        if (includeNetworking) AppendSharedStartMethod(body, className, includeHarmony: false);

        var apiType = side == "Server" ? "ICoreServerAPI" : "ICoreClientAPI";
        var methodName = side == "Server" ? "StartServerSide" : "StartClientSide";
        body.AppendLine($"    public override void {methodName}({apiType} api)");
        body.AppendLine("    {");
        body.AppendLine($"        base.{methodName}(api);");
        if (includeNetworking)
        {
            if (side == "Server") AppendServerConfigSync(body, className);
            else AppendClientConfigSync(body, className);
        }
        if (includeHarmony) AppendHarmonyPatchBlock(body, className);
        body.AppendLine("    }");
    }

    private static void AppendUniversalLifecycle(StringBuilder body, string className, bool includeHarmony, bool includeNetworking)
    {
        AppendSharedStartMethod(body, className, includeHarmony, includeNetworking);
        body.AppendLine("    public override void StartServerSide(ICoreServerAPI api)");
        body.AppendLine("    {");
        body.AppendLine("        base.StartServerSide(api);");
        if (includeNetworking) AppendServerConfigSync(body, className);
        body.AppendLine("    }");
        body.AppendLine();
        body.AppendLine("    public override void StartClientSide(ICoreClientAPI api)");
        body.AppendLine("    {");
        body.AppendLine("        base.StartClientSide(api);");
        if (includeNetworking) AppendClientConfigSync(body, className);
        body.AppendLine("    }");
    }

    private static void AppendSharedStartMethod(StringBuilder body, string className, bool includeHarmony, bool includeNetworking = true)
    {
        body.AppendLine("    public override void Start(ICoreAPI api)");
        body.AppendLine("    {");
        body.AppendLine("        base.Start(api);");
        if (includeNetworking) body.AppendLine($"        api.Network.RegisterChannel(Mod.Info.ModID).RegisterMessageType<{className}Config>();");
        if (includeHarmony) AppendHarmonyPatchBlock(body, className);
        body.AppendLine("    }");
        body.AppendLine();
    }

    private static void AppendDisposeMethod(StringBuilder body, bool includeHarmony)
    {
        body.AppendLine();
        body.AppendLine("    public override void Dispose()");
        body.AppendLine("    {");
        if (includeHarmony)
        {
            body.AppendLine("        _harmony?.UnpatchAll(Mod.Info.ModID);");
            body.AppendLine("        _harmony = null;");
        }
        body.AppendLine("        base.Dispose();");
        body.Append("    }");
    }

    private static void AppendServerConfigSync(StringBuilder sb, string className)
    {
        sb.AppendLine($"        var configFile = Mod.Info.ModID + \".json\";");
        sb.AppendLine($"        _config = api.LoadModConfig<{className}Config>(configFile) ?? new {className}Config();");
        sb.AppendLine("        api.StoreModConfig(_config, configFile);");
        sb.AppendLine("        _serverChannel = api.Network.GetChannel(Mod.Info.ModID);");
        sb.AppendLine("        api.Event.PlayerNowPlaying += player => _serverChannel.SendPacket(_config, player);");
    }

    private static void AppendClientConfigSync(StringBuilder sb, string className)
    {
        sb.AppendLine($"        _clientChannel = api.Network.GetChannel(Mod.Info.ModID)");
        sb.AppendLine($"            .SetMessageHandler<{className}Config>(cfg => _config = cfg ?? new {className}Config());");
    }

    private static void AppendHarmonyPatchBlock(StringBuilder sb, string className)
    {
        sb.AppendLine("        if (!Harmony.HasAnyPatches(Mod.Info.ModID))");
        sb.AppendLine("        {");
        sb.AppendLine("            _harmony = new Harmony(Mod.Info.ModID);");
        sb.AppendLine($"            _harmony.PatchAll(typeof({className}ModSystem).Assembly);");
        sb.AppendLine("        }");
    }

    private static string LoadEmbeddedTemplate(Assembly assembly, string suffix)
    {
        var fullName = assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Embedded template resource '{suffix}' not found in '{assembly.GetName().Name}'.");

        using var stream = assembly.GetManifestResourceStream(fullName)
            ?? throw new InvalidOperationException($"Failed to open embedded template '{fullName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ReplaceTokensSinglePass(string template, IReadOnlyDictionary<string, string> tokens) =>
        PlaceholderTokenRegex().Replace(template, m => tokens.TryGetValue(m.Value, out var val) ? val : m.Value);

    [GeneratedRegex(@"__[A-Z0-9_]+__")]
    private static partial Regex PlaceholderTokenRegex();

    private static string ToPascalIdentifier(string modId) =>
        string.IsNullOrEmpty(modId) ? "MyMod" : char.ToUpperInvariant(modId[0]) + modId[1..];

    private static string JsonEscape(string value)
    {
        var serialized = JsonConvert.ToString(value);
        return serialized.Length >= 2 ? serialized[1..^1] : "";
    }
}
