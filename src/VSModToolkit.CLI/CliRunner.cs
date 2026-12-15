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

public sealed class CliRunner
{
    private readonly IServiceProvider _services;
    private readonly IReadOnlyDictionary<string, DiscoveredTool> _tools;

    public CliRunner(IServiceProvider services, Assembly? toolsAssembly = null)
    {
        _services = services;
        _tools = DiscoverTools(toolsAssembly ?? typeof(InstallTools).Assembly);
    }

    public static IReadOnlyDictionary<string, DiscoveredTool> DiscoverTools(Assembly assembly)
    {
        var map = new Dictionary<string, DiscoveredTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null)
            {
                continue;
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr is null)
                {
                    continue;
                }

                var name = attr.Name ?? method.Name;
                var title = attr.Title ?? name;
                var desc = method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "";
                map[name] = new DiscoveredTool(name, title, desc, type, method);
            }
        }
        return map;
    }

    public CliResult Execute(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            return new CliResult(0, FormatGeneralHelp());
        }

        if (args[0].Equals("list-tools", StringComparison.OrdinalIgnoreCase))
        {
            return new CliResult(0, FormatToolList());
        }

        var toolName = args[0];
        if (!_tools.TryGetValue(toolName, out var tool))
        {
            return new CliResult(1,
                $"ERROR: Unknown tool '{toolName}'.\nAvailable tools: {string.Join(", ", _tools.Keys.OrderBy(k => k))}");
        }

        var rest = args.Skip(1).ToArray();
        if (rest.Any(a => a is "-h" or "--help"))
        {
            return new CliResult(0, FormatToolHelp(tool));
        }

        try
        {
            var rawArgs = ParseArguments(rest, tool);
            var invokeArgs = BindParameters(tool.Method, rawArgs, cancellationToken);
            object? instance = tool.Method.IsStatic
                ? null
                : ActivatorUtilities.CreateInstance(_services, tool.DeclaringType);
            var result = tool.Method.Invoke(instance, invokeArgs);
            var output = UnwrapResult(result);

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
            if (token.Equals("--args", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--json", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= rest.Length)
                {
                    throw new InvalidOperationException($"Missing JSON payload after {token}.");
                }

                var json = rest[++i];
                var obj = JObject.Parse(json);
                foreach (var prop in obj.Properties())
                {
                    values[prop.Name] = prop.Value;
                }
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var rawKey = token[2..];
                var eqIdx = rawKey.IndexOf('=');
                if (eqIdx > 0)
                {
                    var key = rawKey[..eqIdx];
                    var val = rawKey[(eqIdx + 1)..];
                    values[key] = val;
                }
                else
                {
                    var key = rawKey;
                    if (i + 1 < rest.Length && !rest[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        values[key] = rest[++i];
                    }
                    else
                    {
                        values[key] = BareFlagSentinel.Instance;
                    }
                }
                continue;
            }

            throw new InvalidOperationException(
                $"Unexpected positional argument '{token}' for tool '{tool.Name}'. Use --paramName value or --args '{{...}}'.");
        }

        return values;
    }

    private static string UnwrapResult(object? result)
    {
        if (result is null) return "";
        if (result is string s) return s;
        if (result is Task<string> taskStr) return taskStr.GetAwaiter().GetResult();
        if (result is ValueTask<string> valueTaskStr) return valueTaskStr.GetAwaiter().GetResult();
        if (result is ValueTask valueTask)
        {
            valueTask.GetAwaiter().GetResult();
            return "OK";
        }

        var resultType = result.GetType();
        if (resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            var asTask = (Task)resultType.GetMethod("AsTask")!.Invoke(result, null)!;
            asTask.GetAwaiter().GetResult();
            return asTask.GetType().GetProperty("Result")?.GetValue(asTask)?.ToString() ?? "";
        }

        if (result is Task task)
        {
            task.GetAwaiter().GetResult();
            if (resultType.IsGenericType)
            {
                return resultType.GetProperty("Result")?.GetValue(task)?.ToString() ?? "";
            }
            return "OK";
        }

        return result.ToString() ?? "";
    }

    private static object?[] BindParameters(MethodInfo method, Dictionary<string, object?> rawArgs, CancellationToken cancellationToken)
    {
        var parameters = method.GetParameters();
        var userParameters = parameters.Where(p => p.ParameterType != typeof(CancellationToken)).ToList();
        var validNames = userParameters.Select(p => p.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unknown = rawArgs.Keys.Where(k => !validNames.Contains(k)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"Unknown parameter(s): {string.Join(", ", unknown)}. " +
                $"Valid camelCase parameters: {string.Join(", ", userParameters.Select(p => p.Name))}");
        }

        var bound = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (p.ParameterType == typeof(CancellationToken))
            {
                bound[i] = cancellationToken;
                continue;
            }
            if (rawArgs.TryGetValue(p.Name!, out var rawVal))
            {
                if (rawVal is BareFlagSentinel)
                {
                    var underlying = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
                    if (underlying == typeof(bool))
                    {
                        bound[i] = true;
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"Missing value for parameter '--{p.Name}' ({underlying.Name}).");
                    }
                }
                else if ((rawVal is null || (rawVal is JToken jt && jt.Type == JTokenType.Null)) &&
                         p.ParameterType.IsValueType &&
                         Nullable.GetUnderlyingType(p.ParameterType) is null &&
                         p.HasDefaultValue)
                {
                    bound[i] = p.DefaultValue;
                }
                else
                {
                    bound[i] = ConvertValue(rawVal, p.ParameterType, p.Name!);
                }
            }
            else if (p.HasDefaultValue)
            {
                bound[i] = p.DefaultValue;
            }
            else
            {
                throw new InvalidOperationException(
                    $"Missing required parameter '{p.Name}' ({p.ParameterType.Name}). Run '{method.GetCustomAttribute<McpServerToolAttribute>()?.Name ?? method.Name} --help'.");
            }
        }

        return bound;
    }

    private sealed class BareFlagSentinel
    {
        public static readonly BareFlagSentinel Instance = new();
    }

    private static object? ConvertValue(object? rawVal, Type targetType, string paramName)
    {
        if (rawVal is null) return null;

        var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

        if (rawVal is JToken token)
        {
            if (token.Type == JTokenType.Null) return null;
            return token.ToObject(targetType);
        }

        if (underlying == typeof(string)) return Convert.ToString(rawVal, CultureInfo.InvariantCulture);
        if (underlying == typeof(bool))
        {
            if (rawVal is bool b) return b;
            return bool.Parse(rawVal.ToString()!);
        }
        if (underlying == typeof(int)) return int.Parse(rawVal.ToString()!, CultureInfo.InvariantCulture);
        if (underlying == typeof(long)) return long.Parse(rawVal.ToString()!, CultureInfo.InvariantCulture);
        if (underlying == typeof(double)) return double.Parse(rawVal.ToString()!, CultureInfo.InvariantCulture);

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
