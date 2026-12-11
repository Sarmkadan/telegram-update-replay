using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace TelegramUpdateReplay;

/// <summary>
/// Normalises Bot API request arguments from query strings, JSON bodies, urlencoded and multipart forms
/// into one <see cref="JsonObject"/>, so calls compare equal regardless of how a client library encodes them.
/// </summary>
public static class BotRequestParser
{
    private static readonly HashSet<string> StringFields = new(StringComparer.Ordinal)
    {
        "text", "caption", "parse_mode", "callback_query_id", "inline_query_id", "inline_message_id", "file_id",
        "url", "title", "description", "question", "explanation", "emoji", "action", "name", "first_name",
        "last_name", "phone_number", "address", "payload", "start_parameter", "secret_token", "custom_title",
        "business_connection_id", "message_effect_id", "next_offset", "photo", "document", "video", "audio",
        "voice", "animation", "sticker", "video_note",
    };

    private static readonly HashSet<string> IdFields = new(StringComparer.Ordinal)
    {
        "chat_id", "from_chat_id", "user_id", "message_id", "reply_to_message_id", "message_thread_id",
    };

    /// <summary>Parses all arguments of a Bot API request. Does not consume the body irreversibly if buffering is enabled.</summary>
    public static async Task<JsonObject> ParseAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var args = new JsonObject();
        foreach (var (key, values) in request.Query)
        {
            args[key] = ConvertScalar(key, values[^1] ?? string.Empty);
        }

        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (key, values) in form)
            {
                args[key] = ConvertScalar(key, values[^1] ?? string.Empty);
            }

            foreach (var file in form.Files)
            {
                args[file.Name] = new JsonObject
                {
                    ["upload"] = file.FileName,
                    ["size"] = file.Length,
                };
            }
        }
        else if (request.ContentLength is not 0 && IsJson(request.ContentType))
        {
            using var reader = new StreamReader(request.Body, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text) && JsonNode.Parse(text) is JsonObject obj)
            {
                foreach (var (key, value) in obj.ToList())
                {
                    obj.Remove(key);
                    args[key] = IdFields.Contains(key) && value?.GetValueKind() == JsonValueKind.String
                        && TryCanonicalInteger(value.GetValue<string>(), out var id)
                        ? JsonValue.Create(id)
                        : value;
                }
            }
        }

        return args;
    }

    /// <summary>
    /// Converts a form or query value for <paramref name="key"/>. Fields that Bot API defines as strings
    /// (for example <c>text</c> or <c>caption</c>) stay strings whatever they contain; other keys go through
    /// <see cref="ConvertScalar(string)"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> or <paramref name="value"/> is <see langword="null"/>.</exception>
    public static JsonNode? ConvertScalar(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return StringFields.Contains(key) ? JsonValue.Create(value) : ConvertScalar(value);
    }

    /// <summary>
    /// Converts a form or query value into its JSON equivalent: integers, booleans and embedded JSON
    /// (for example <c>reply_markup</c>) become typed nodes; everything else stays a string.
    /// </summary>
    public static JsonNode? ConvertScalar(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (TryCanonicalInteger(value, out var number))
        {
            return number;
        }

        if (value is "true" or "false")
        {
            return value == "true";
        }

        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                return JsonNode.Parse(value);
            }
            catch (JsonException)
            {
                return value;
            }
        }

        return value;
    }

    /// <summary>True when <paramref name="value"/> is the decimal form of a long, so "007" and "-0" stay strings.</summary>
    private static bool TryCanonicalInteger(string value, out long number) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number)
        && number.ToString(CultureInfo.InvariantCulture) == value;

    private static bool IsJson(string? contentType) =>
        contentType is null || contentType.Contains("json", StringComparison.OrdinalIgnoreCase);
}
