using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using VSModToolkit.Core.Tools;

namespace VSModToolkit.CLI;

public sealed record CliResult(int ExitCode, string Output);

public sealed record DiscoveredTool(
    string Name,
    string Title,
    string Description,
    Type DeclaringType,
    MethodInfo Method);

public sealed class CliRunner(IServiceProvider services, Assembly? toolsAssembly = null)
{
    private readonly IReadOnlyDictionary<string, DiscoveredTool> _tools =
        DiscoverTools(toolsAssembly ?? typeof(InstallTools).Assembly);

    public static IReadOnlyDictionary<string, DiscoveredTool> DiscoverTools(Assembly assembly)
    {
        var map = new Dictionary<string, DiscoveredTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            RegisterToolsFromType(map, type);
        }
        return map;
    }

    private static void RegisterToolsFromType(Dictionary<string, DiscoveredTool> map, Type type)
    {
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        {
            var attr = method.GetCustomAttribute<McpServerToolAttribute>();
            if (attr is null) continue;
            var name = attr.Name ?? method.Name;
            var title = attr.Title ?? name;
            var desc = method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
            map[name] = new DiscoveredTool(name, title, desc, type, method);
        }
    }

    public CliResult Execute(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            return new CliResult(0, FormatGeneralHelp());

        if (args[0].Equals("list-tools", StringComparison.OrdinalIgnoreCase))
            return new CliResult(0, FormatToolList());

        var toolName = args[0];
        if (!_tools.TryGetValue(toolName, out var tool))
            return new CliResult(1, $"ERROR: Unknown tool '{toolName}'.\nAvailable tools: {string.Join(", ", _tools.Keys.OrderBy(k => k))}");

        var rest = args.Skip(1).ToArray();
        if (rest.Any(a => a is "-h" or "--help"))
            return new CliResult(0, FormatToolHelp(tool));

        return InvokeTool(tool, rest, cancellationToken);
    }

    private CliResult InvokeTool(DiscoveredTool tool, string[] rest, CancellationToken cancellationToken)
    {
        try
        {
            var rawArgs = ParseArguments(rest, tool);
            var invokeArgs = BindParameters(tool.Method, rawArgs, cancellationToken);
            object? instance = tool.Method.IsStatic ? null : ActivatorUtilities.CreateInstance(services, tool.DeclaringType);
            var output = UnwrapResult(tool.Method.Invoke(instance, invokeArgs));
            var exitCode = output.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            return new CliResult(exitCode, output);
        }
        catch (TargetInvocationException tex) when (tex.InnerException is not null)
        {
            return new CliResult(1, $"ERROR: {tex.InnerException.Message}");
        }
        catch (Exception ex)
        {
            return new CliResult(1, $"ERROR: {ex.Message}");
        }
    }

    private static Dictionary<string, object?> ParseArguments(string[] rest, DiscoveredTool tool)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rest.Length; i++)
        {
            var token = rest[i];
            if (IsJsonArgsFlag(token))
            {
                ParseJsonPayload(rest, ref i, token, values);
                continue;
            }
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                ParseNamedFlag(rest, ref i, token[2..], values);
                continue;
            }
            throw new InvalidOperationException(
                $"Unexpected positional argument '{token}' for tool '{tool.Name}'. Use --paramName value or --args '{{...}}'.");
        }
        return values;
    }

    private static bool IsJsonArgsFlag(string token) =>
        token.Equals("--args", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("--json", StringComparison.OrdinalIgnoreCase);

    private static void ParseJsonPayload(string[] rest, ref int i, string token, Dictionary<string, object?> values)
    {
        if (i + 1 >= rest.Length)
            throw new InvalidOperationException($"Missing JSON payload after {token}.");

        var obj = JObject.Parse(rest[++i]);
        foreach (var prop in obj.Properties())
            values[prop.Name] = prop.Value;
    }

    private static void ParseNamedFlag(string[] rest, ref int i, string rawKey, Dictionary<string, object?> values)
    {
        var eqIdx = rawKey.IndexOf('=');
        if (eqIdx > 0)
        {
            values[rawKey[..eqIdx]] = rawKey[(eqIdx + 1)..];
            return;
        }
        values[rawKey] = i + 1 < rest.Length && !rest[i + 1].StartsWith("--", StringComparison.Ordinal)
            ? rest[++i]
            : BareFlagSentinel.Instance;
    }

    internal static string UnwrapResult(object? result) => result switch
    {
        null => "",
        string s => s,
        Task<string> taskStr => taskStr.GetAwaiter().GetResult(),
        ValueTask<string> valueTaskStr => valueTaskStr.GetAwaiter().GetResult(),
        ValueTask valueTask => UnwrapValueTask(valueTask),
        Task task => UnwrapTask(task),
        _ => UnwrapGenericValueTaskOrDefault(result)
    };

    private static string UnwrapValueTask(ValueTask valueTask)
    {
        valueTask.GetAwaiter().GetResult();
        return "OK";
    }

    private static string UnwrapTask(Task task)
    {
        task.GetAwaiter().GetResult();
        var resultType = task.GetType();
        if (!resultType.IsGenericType) return "OK";
        var value = resultType.GetProperty("Result")?.GetValue(task);
        return value?.GetType().Name == "VoidTaskResult" ? "OK" : value?.ToString() ?? "";
    }

    private static string UnwrapGenericValueTaskOrDefault(object result)
    {
        var resultType = result.GetType();
        if (resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            var asTask = (Task)resultType.GetMethod("AsTask")!.Invoke(result, null)!;
            return UnwrapTask(asTask);
        }
        return result.ToString() ?? "";
    }

    private static object?[] BindParameters(MethodInfo method, Dictionary<string, object?> rawArgs, CancellationToken cancellationToken)
    {
        var parameters = method.GetParameters();
        ValidateKnownParameterNames(parameters, rawArgs);
        var bound = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
            bound[i] = BindSingleParameter(method, parameters[i], rawArgs, cancellationToken);
        return bound;
    }

    private static void ValidateKnownParameterNames(ParameterInfo[] parameters, Dictionary<string, object?> rawArgs)
    {
        var userParameters = parameters.Where(p => p.ParameterType != typeof(CancellationToken)).ToList();
        var validNames = userParameters.Select(p => p.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = rawArgs.Keys.Where(k => !validNames.Contains(k)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"Unknown parameter(s): {string.Join(", ", unknown)}. " +
                $"Valid camelCase parameters: {string.Join(", ", userParameters.Select(p => p.Name))}");
        }
    }

    private static object? BindSingleParameter(
        MethodInfo method,
        ParameterInfo p,
        Dictionary<string, object?> rawArgs,
        CancellationToken cancellationToken)
    {
        if (p.ParameterType == typeof(CancellationToken)) return cancellationToken;
        if (rawArgs.TryGetValue(p.Name!, out var rawVal))
            return BindProvidedValue(p, rawVal);
        if (p.HasDefaultValue) return p.DefaultValue;

        var toolName = method.GetCustomAttribute<McpServerToolAttribute>()?.Name ?? method.Name;
        throw new InvalidOperationException(
            $"Missing required parameter '{p.Name}' ({p.ParameterType.Name}). Run '{toolName} --help'.");
    }

    private static object? BindProvidedValue(ParameterInfo p, object? rawVal)
    {
        if (rawVal is BareFlagSentinel)
        {
            var underlying = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
            return underlying == typeof(bool)
                ? true
                : throw new InvalidOperationException($"Missing value for parameter '--{p.Name}' ({underlying.Name}).");
        }

        var isNull = rawVal is null || (rawVal is JToken jt && jt.Type == JTokenType.Null);
        if (isNull && p.ParameterType.IsValueType && Nullable.GetUnderlyingType(p.ParameterType) is null && p.HasDefaultValue)
            return p.DefaultValue;

        return ConvertValue(rawVal, p.ParameterType, p.Name!);
    }

    private sealed class BareFlagSentinel
    {
        public static readonly BareFlagSentinel Instance = new();
    }

    internal static object? ConvertValue(object? rawVal, Type targetType, string paramName)
    {
        if (rawVal is null) return null;
        if (rawVal is JToken token)
            return token.Type == JTokenType.Null ? null : token.ToObject(targetType);

        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
        return ConvertScalar(rawVal, underlying, paramName);
    }

    private static object? ConvertScalar(object rawVal, Type underlying, string paramName)
    {
        if (underlying == typeof(string)) return Convert.ToString(rawVal, CultureInfo.InvariantCulture);
        if (underlying == typeof(bool)) return rawVal is bool b ? b : bool.Parse(rawVal.ToString()!);
        if (underlying == typeof(int)) return int.Parse(rawVal.ToString()!, CultureInfo.InvariantCulture);
        if (underlying == typeof(long)) return long.Parse(rawVal.ToString()!, CultureInfo.InvariantCulture);
        if (underlying == typeof(double)) return double.Parse(rawVal.ToString()!, CultureInfo.InvariantCulture);
        return ConvertFallback(rawVal, underlying, paramName);
    }

    private static object? ConvertFallback(object rawVal, Type underlying, string paramName)
    {
        try
        {
            return Convert.ChangeType(rawVal, underlying, CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Cannot convert parameter '{paramName}' value '{rawVal}' to {underlying.Name}: {ex.Message}");
        }
    }

    private string FormatGeneralHelp()
    {
        var sb = new StringBuilder();
        sb.AppendLine("vsmod — Vintage Story Modding Toolkit CLI (reflection-parity with VSModToolkit.MCP)");
        sb.AppendLine();
        sb.AppendLine("Usage:");
        sb.AppendLine("  vsmod list-tools");
        sb.AppendLine("  vsmod <tool_name> --help");
        sb.AppendLine("  vsmod <tool_name> --args '{\"paramName\":\"value\"}'");
        sb.AppendLine("  vsmod <tool_name> --paramName value");
        sb.AppendLine();
        sb.Append(FormatToolList());
        return sb.ToString();
    }

    private string FormatToolList()
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Tool | Parameters | Title |");
        sb.AppendLine("| :--- | :--- | :--- |");
        foreach (var t in _tools.Values.OrderBy(x => x.Name))
        {
            var parms = string.Join(", ", t.Method.GetParameters()
                .Where(p => p.ParameterType != typeof(CancellationToken))
                .Select(p => p.HasDefaultValue ? $"{p.Name}?" : p.Name));
            sb.AppendLine($"| `{t.Name}` | {parms} | {t.Title} |");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatToolHelp(DiscoveredTool tool)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{tool.Name} — {tool.Title}");
        sb.AppendLine();
        sb.AppendLine(tool.Description);
        sb.AppendLine();
        sb.AppendLine("Parameters (camelCase):");
        foreach (var p in tool.Method.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)))
        {
            var req = p.HasDefaultValue ? $"optional, default={p.DefaultValue ?? "null"}" : "REQUIRED";
            var pDesc = p.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
            sb.AppendLine($"  --{p.Name} ({p.ParameterType.Name}, {req}): {pDesc}");
        }
        return sb.ToString().TrimEnd();
    }
}
