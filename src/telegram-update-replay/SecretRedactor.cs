using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramUpdateReplay;

/// <summary>
/// Removes bot tokens and webhook secrets from corpus entries. Every <c>secret_token</c> string at any depth is
/// replaced, and bot tokens (<c>{digits}:{token}</c>) are replaced wherever they appear inside string values,
/// including webhook URLs that carry the token in their path.
/// </summary>
public static partial class SecretRedactor
{
    private const string SecretTokenProperty = "secret_token";
    private const string RedactedSecret = "<redacted>";
    private const string RedactedToken = "<redacted-token>";

    /// <summary>
    /// Returns <paramref name="entry"/> itself when neither its body nor its response holds a secret. Otherwise
    /// returns a copy with the secrets replaced; the input is never mutated.
    /// </summary>
    public static CorpusEntry Redact(CorpusEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!HasSecret(entry.Body) && !HasSecret(entry.Response))
        {
            return entry;
        }

        return entry.With((JsonObject)RedactNode(entry.Body)!, RedactNode(entry.Response));
    }

    private static bool HasSecret(JsonNode? node, string? name = null)
    {
        switch (node)
        {
            case JsonObject obj:
                return obj.Any(property => HasSecret(property.Value, property.Key));
            case JsonArray array:
                return array.Any(item => HasSecret(item));
            case JsonValue value when IsString(value):
                var text = value.GetValue<string>();
                return RedactText(name, text) != text;
            default:
                return false;
        }
    }

    /// <summary>Returns a deep copy of <paramref name="node"/> with secrets replaced.</summary>
    private static JsonNode? RedactNode(JsonNode? node)
    {
        if (node is JsonValue value && IsString(value))
        {
            return RedactText(null, value.GetValue<string>());
        }

        var copy = node?.DeepClone();
        ApplyRedaction(copy);
        return copy;
    }

    /// <summary>Replaces secrets in the children of a container, in place. The node must not be shared.</summary>
    private static void ApplyRedaction(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(property => property.Key).ToList())
                {
                    if (obj[key] is JsonValue value && IsString(value))
                    {
                        obj[key] = RedactText(key, value.GetValue<string>());
                    }
                    else
                    {
                        ApplyRedaction(obj[key]);
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue value && IsString(value))
                    {
                        array[i] = RedactText(null, value.GetValue<string>());
                    }
                    else
                    {
                        ApplyRedaction(array[i]);
                    }
                }

                break;
        }
    }

    private static string RedactText(string? name, string text) =>
        name == SecretTokenProperty ? RedactedSecret : BotToken().Replace(text, RedactedToken);

    private static bool IsString(JsonValue value) => value.GetValueKind() == JsonValueKind.String;

    [GeneratedRegex(@"\d{5,}:[A-Za-z0-9_-]{30,}")]
    private static partial Regex BotToken();
}
