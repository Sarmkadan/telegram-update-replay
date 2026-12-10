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
    /// <summary>Parses all arguments of a Bot API request. Does not consume the body irreversibly if buffering is enabled.</summary>
    public static async Task<JsonObject> ParseAsync(HttpRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var args = new JsonObject();
        foreach (var (key, values) in request.Query)
        {
            args[key] = ConvertScalar(values.ToString());
        }

        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (key, values) in form)
            {
                args[key] = ConvertScalar(values.ToString());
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
                    args[key] = value;
                }
            }
        }

        return args;
    }

    /// <summary>
    /// Converts a form or query value into its JSON equivalent: integers, booleans and embedded JSON
    /// (for example <c>reply_markup</c>) become typed nodes; everything else stays a string.
    /// </summary>
    public static JsonNode? ConvertScalar(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            && number.ToString(CultureInfo.InvariantCulture) == value)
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

    private static bool IsJson(string? contentType) =>
        contentType is null || contentType.Contains("json", StringComparison.OrdinalIgnoreCase);
}
