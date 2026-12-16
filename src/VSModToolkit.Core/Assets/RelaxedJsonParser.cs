using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VSModToolkit.Core.Assets;

public sealed record JsonSyntaxResult(
    bool IsValid,
    int? LineNumber = null,
    int? LinePosition = null,
    string? ErrorMessage = null);

public static class RelaxedJsonParser
{
    private static readonly JsonLoadSettings LoadSettings = new()
    {
        CommentHandling = CommentHandling.Ignore,
        LineInfoHandling = LineInfoHandling.Load,
        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Replace
    };

    public static JToken Parse(string rawJson)
    {
        ArgumentNullException.ThrowIfNull(rawJson);
        using var sr = new StringReader(rawJson);
        using var reader = new JsonTextReader(sr)
        {
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Double
        };
        var token = JToken.Load(reader, LoadSettings);
        while (reader.Read())
        {
            if (reader.TokenType != JsonToken.Comment)
            {
                throw new JsonReaderException(
                    $"Unexpected trailing token '{reader.TokenType}' after root JSON value.",
                    reader.Path,
                    reader.LineNumber,
                    reader.LinePosition,
                    null);
            }
        }
        return token;
    }

    public static JsonSyntaxResult ValidateSyntax(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return new JsonSyntaxResult(false, 1, 1, "JSON content is empty.");
        }

        try
        {
            _ = Parse(rawJson);
            return new JsonSyntaxResult(true);
        }
        catch (JsonReaderException ex)
        {
            return new JsonSyntaxResult(false, ex.LineNumber, ex.LinePosition, ex.Message);
        }
        catch (Exception ex)
        {
            return new JsonSyntaxResult(false, null, null, ex.Message);
        }
    }

    public static string NormalizeToStrictJson(string rawJson, bool indented = true)
    {
        var token = Parse(rawJson);
        return token.ToString(indented ? Formatting.Indented : Formatting.None);
    }
}
