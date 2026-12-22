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
        if (string.IsNullOrEmpty(modId))
        {
            return false;
        }

        for (int i = 0; i < modId.Length; i++)
        {
            var c = modId[i];
            var isLower = c >= 'a' && c <= 'z';
            var isDigit = c >= '0' && c <= '9';
            if (!isLower && (!isDigit || i == 0))
            {
                return false;
            }
        }

        return true;
    }

    public static string SuggestValidModId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "mymod";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        var cleaned = sb.ToString();
        if (string.IsNullOrEmpty(cleaned))
        {
            return "mymod";
        }

        if (char.IsAsciiDigit(cleaned[0]))
        {
            return "mod" + cleaned;
        }

        return cleaned;
    }

    public ScaffoldResult Scaffold(ScaffoldRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            throw new InvalidOperationException("outputDirectory must not be empty.");
        }

        if (!IsValidModId(request.ModId))
        {
            var suggestion = SuggestValidModId(request.ModId);
            throw new InvalidOperationException(
                $"Invalid modId '{request.ModId}'. Vintage Story ModID must match ^[a-z][a-z0-9]*$ (lowercase ASCII letters and digits, starting with a letter). Suggested: '{suggestion}'.");
        }

        var templateType = (request.TemplateType ?? "content").Trim().ToLowerInvariant();
        if (!TemplateMap.TryGetValue(templateType, out var entries))
        {
            throw new InvalidOperationException(
                $"Invalid templateType '{request.TemplateType}'. Expected one of: {string.Join(", ", ValidTemplates)}.");
        }

        var rawSide = (request.Side ?? "Universal").Trim();
        var side = ValidSides.FirstOrDefault(s => s.Equals(rawSide, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(
                $"Invalid side '{request.Side}'. Expected one of: {string.Join(", ", ValidSides)}.");

        if (request.IncludeHarmony && templateType != "code")
        {
            throw new InvalidOperationException("includeHarmony=true is only valid when templateType='code'.");
        }

        if (request.IncludeNetworking && templateType != "code")
        {
            throw new InvalidOperationException("includeNetworking=true is only valid when templateType='code'.");
        }

        var outDir = Path.GetFullPath(request.OutputDirectory);
        var modName = string.IsNullOrWhiteSpace(request.ModName) ? request.ModId : request.ModName.Trim();
        var version = string.IsNullOrWhiteSpace(request.Version) ? "1.0.0" : request.Version.Trim();
        var author = string.IsNullOrWhiteSpace(request.Author) ? "ModAuthor" : request.Author.Trim();
        var description = request.Description?.Trim() ?? "";

        var pascalName = ToPascalIdentifier(request.ModId);
        var projectName = request.ModId;

        var pathTokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["__MODID__"] = request.ModId,
            ["__PROJECT_NAME__"] = projectName,
            ["__CLASS_NAME__"] = pascalName
        };

        var plannedFiles = new List<(string ResourceSuffix, string DestinationPath)>();
        foreach (var (resSuffix, relOut) in entries)
        {
            var expandedRel = ReplaceTokensSinglePass(relOut, pathTokens);

            var destPath = Path.Combine(outDir, expandedRel.Replace('/', Path.DirectorySeparatorChar));
            if (!request.Overwrite && File.Exists(destPath))
            {
                throw new InvalidOperationException(
                    $"Target file '{destPath}' already exists. Pass overwrite=true to replace existing files.");
            }

            plannedFiles.Add((resSuffix, destPath));
        }

        var (usings, body) = BuildModSystemCode(pascalName, side, request.IncludeHarmony, request.IncludeNetworking);
        var harmonyRef = request.IncludeHarmony
            ? "\n    <Reference Include=\"0Harmony\">\n      <HintPath>$(VintageStoryPath)\\Lib\\0Harmony.dll</HintPath>\n      <Private>false</Private>\n    </Reference>"
            : "";
        var networkingRef = request.IncludeNetworking
            ? "\n    <Reference Include=\"protobuf-net\">\n      <HintPath>$(VintageStoryPath)\\Lib\\protobuf-net.dll</HintPath>\n      <Private>false</Private>\n    </Reference>"
            : "";

        var assembly = typeof(ModScaffolderService).Assembly;
        var created = new List<string>();
        Directory.CreateDirectory(outDir);

        foreach (var (resSuffix, destPath) in plannedFiles)
        {
            var rawTemplate = LoadEmbeddedTemplate(assembly, resSuffix);
            var isJson = destPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

            var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["__MODID__"] = isJson ? JsonEscape(request.ModId) : request.ModId,
                ["__MOD_NAME__"] = isJson ? JsonEscape(modName) : modName,
                ["__VERSION__"] = isJson ? JsonEscape(version) : version,
                ["__DESCRIPTION__"] = isJson ? JsonEscape(description) : description,
                ["__AUTHOR__"] = isJson ? JsonEscape(author) : author,
                ["__SIDE__"] = side,
                ["__PROJECT_NAME__"] = projectName,
                ["__NAMESPACE__"] = pascalName,
                ["__CLASS_NAME__"] = pascalName,
                ["__HARMONY_REFERENCE__"] = harmonyRef + networkingRef,
                ["__MODSYSTEM_USINGS__"] = usings,
                ["__MODSYSTEM_BODY__"] = body
            };

            var rendered = ReplaceTokensSinglePass(rawTemplate, tokens);

            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.WriteAllText(destPath, rendered, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            created.Add(destPath);
        }

        if (request.IncludeNetworking)
        {
            var configPath = Path.Combine(outDir, "src", $"{pascalName}Config.cs");
            if (!request.Overwrite && File.Exists(configPath))
            {
                throw new InvalidOperationException(
                    $"Target file '{configPath}' already exists. Pass overwrite=true to replace existing files.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, BuildConfigDtoCode(pascalName), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            created.Add(configPath);
        }

        return new ScaffoldResult(outDir, request.ModId, templateType, side, created);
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
        var usings = new StringBuilder();
        if (includeHarmony)
        {
            usings.AppendLine("using HarmonyLib;");
        }
        if (side is "Universal" or "Client")
        {
            usings.AppendLine("using Vintagestory.API.Client;");
        }
        usings.AppendLine("using Vintagestory.API.Common;");
        if (side is "Universal" or "Server")
        {
            usings.AppendLine("using Vintagestory.API.Server;");
        }

        var body = new StringBuilder();
        if (includeHarmony)
        {
            body.AppendLine("    private Harmony? _harmony;");
            body.AppendLine();
        }
        if (includeNetworking)
        {
            body.AppendLine($"    private {className}Config _config = new();");
            if (side is "Universal" or "Server")
            {
                body.AppendLine("    private IServerNetworkChannel? _serverChannel;");
            }
            if (side is "Universal" or "Client")
            {
                body.AppendLine("    private IClientNetworkChannel? _clientChannel;");
            }
            body.AppendLine();
        }

        if (side == "Server")
        {
            body.AppendLine("    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Server;");
            body.AppendLine();
            if (includeNetworking)
            {
                body.AppendLine("    public override void Start(ICoreAPI api)");
                body.AppendLine("    {");
                body.AppendLine("        base.Start(api);");
                body.AppendLine($"        api.Network.RegisterChannel(Mod.Info.ModID).RegisterMessageType<{className}Config>();");
                body.AppendLine("    }");
                body.AppendLine();
            }
            body.AppendLine("    public override void StartServerSide(ICoreServerAPI api)");
            body.AppendLine("    {");
            body.AppendLine("        base.StartServerSide(api);");
            if (includeNetworking)
            {
                AppendServerConfigSync(body, className);
            }
            if (includeHarmony)
            {
                AppendHarmonyPatchBlock(body, className);
            }
            body.AppendLine("    }");
        }
        else if (side == "Client")
        {
            body.AppendLine("    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;");
            body.AppendLine();
            if (includeNetworking)
            {
                body.AppendLine("    public override void Start(ICoreAPI api)");
                body.AppendLine("    {");
                body.AppendLine("        base.Start(api);");
                body.AppendLine($"        api.Network.RegisterChannel(Mod.Info.ModID).RegisterMessageType<{className}Config>();");
                body.AppendLine("    }");
                body.AppendLine();
            }
            body.AppendLine("    public override void StartClientSide(ICoreClientAPI api)");
            body.AppendLine("    {");
            body.AppendLine("        base.StartClientSide(api);");
            if (includeNetworking)
            {
                AppendClientConfigSync(body, className);
            }
            if (includeHarmony)
            {
                AppendHarmonyPatchBlock(body, className);
            }
            body.AppendLine("    }");
        }
        else
        {
            body.AppendLine("    public override void Start(ICoreAPI api)");
            body.AppendLine("    {");
            body.AppendLine("        base.Start(api);");
            if (includeNetworking)
            {
                body.AppendLine($"        api.Network.RegisterChannel(Mod.Info.ModID).RegisterMessageType<{className}Config>();");
            }
            if (includeHarmony)
            {
                AppendHarmonyPatchBlock(body, className);
            }
            body.AppendLine("    }");
            body.AppendLine();
            body.AppendLine("    public override void StartServerSide(ICoreServerAPI api)");
            body.AppendLine("    {");
            body.AppendLine("        base.StartServerSide(api);");
            if (includeNetworking)
            {
                AppendServerConfigSync(body, className);
            }
            body.AppendLine("    }");
            body.AppendLine();
            body.AppendLine("    public override void StartClientSide(ICoreClientAPI api)");
            body.AppendLine("    {");
            body.AppendLine("        base.StartClientSide(api);");
            if (includeNetworking)
            {
                AppendClientConfigSync(body, className);
            }
            body.AppendLine("    }");
        }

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

        return (usings.ToString(), body.ToString());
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
            ?? throw new InvalidOperationException(
                $"Embedded template resource '{suffix}' not found in '{assembly.GetName().Name}'.");

        using var stream = assembly.GetManifestResourceStream(fullName)
            ?? throw new InvalidOperationException($"Failed to open embedded template '{fullName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ReplaceTokensSinglePass(string template, IReadOnlyDictionary<string, string> tokens) =>
        PlaceholderTokenRegex().Replace(template, m => tokens.TryGetValue(m.Value, out var val) ? val : m.Value);

    [GeneratedRegex(@"__[A-Z0-9_]+__")]
    private static partial Regex PlaceholderTokenRegex();

    private static string ToPascalIdentifier(string modId)
    {
        if (string.IsNullOrEmpty(modId))
        {
            return "MyMod";
        }

        return char.ToUpperInvariant(modId[0]) + modId[1..];
    }

    private static string JsonEscape(string value)
    {
        var serialized = JsonConvert.ToString(value);
        return serialized.Length >= 2 ? serialized[1..^1] : "";
    }
}
