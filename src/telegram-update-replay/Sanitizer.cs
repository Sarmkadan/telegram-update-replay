using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramUpdateReplay;

/// <summary>
/// Replaces personal data in updates and calls with stable pseudonyms. The mapping is a keyed hash of the
/// original value, so the same user gets the same fake id, name and phone in every update, every outgoing
/// call and every file sanitised with the same salt.
/// </summary>
public sealed partial class Sanitizer
{
    private const long SupergroupBase = 1_000_000_000_000;
    private readonly SanitizerOptions _options;
    private readonly byte[] _key;

    /// <summary>Creates a sanitizer.</summary>
    public Sanitizer(SanitizerOptions? options = null)
    {
        _options = options ?? new SanitizerOptions();
        _key = Encoding.UTF8.GetBytes(_options.Salt);
    }

    /// <summary>Returns a sanitised deep copy of an entry (body and response).</summary>
    public CorpusEntry Sanitize(CorpusEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var body = Sanitize(entry.Body);
        JsonNode? response = null;
        if (entry.Response is not null)
        {
            response = entry.Response.DeepClone();
            Walk(response, null);
        }

        return entry.With(body, response);
    }

    /// <summary>Returns a sanitised deep copy of a JSON object.</summary>
    public JsonObject Sanitize(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var copy = (JsonObject)body.DeepClone();
        Walk(copy, null);
        return copy;
    }

    /// <summary>Sanitises every entry of a corpus.</summary>
    public IEnumerable<CorpusEntry> SanitizeAll(IEnumerable<CorpusEntry> entries) => entries.Select(Sanitize);

    /// <summary>Maps a user or chat id to a stable pseudonymous id of the same kind (user, group, supergroup).</summary>
    public long MapId(long id)
    {
        if (id == 0 || _options.PreservedIds.Contains(id))
        {
            return id;
        }

        var h = HashToUInt64("id", id.ToString(CultureInfo.InvariantCulture));
        if (id <= -SupergroupBase)
        {
            return -(SupergroupBase + (long)(h % 9_000_000_000UL) + 1_000_000_000L);
        }

        var mapped = (long)(h % 900_000_000UL) + 100_000_000L;
        return id < 0 ? -mapped : mapped;
    }

    /// <summary>Maps a personal name to a pseudonym such as <c>Name_3fa9c2</c>.</summary>
    public string MapName(string name) => "Name_" + HashHex("name", name, 6);

    /// <summary>Maps a username (with or without '@') to a pseudonym, preserving a trailing "bot" suffix.</summary>
    public string MapUsername(string username)
    {
        var at = username.StartsWith('@');
        var bare = at ? username[1..] : username;
        var isBot = bare.EndsWith("bot", StringComparison.OrdinalIgnoreCase);
        var mapped = "user_" + HashHex("username", bare.ToUpperInvariant(), 8) + (isBot ? "_bot" : string.Empty);
        return at ? "@" + mapped : mapped;
    }

    /// <summary>Maps a phone number to a fake number with the same digit count, keeping a leading '+'.</summary>
    public string MapPhone(string phone)
    {
        var digits = new string(phone.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0)
        {
            return phone;
        }

        var h = HashToUInt64("phone", digits);
        var sb = new StringBuilder(digits.Length + 1);
        if (phone.TrimStart().StartsWith('+'))
        {
            sb.Append('+');
        }

        sb.Append('9');
        for (var i = 1; i < digits.Length; i++)
        {
            sb.Append((char)('0' + (int)(h % 10)));
            h = (h / 10) ^ (ulong)(i * 2654435761L);
        }

        return sb.ToString();
    }

    /// <summary>Maps a Telegram file id, unique id or file path to a stable fake identifier.</summary>
    public string MapFileId(string fileId) => "file_" + HashHex("file", fileId, 16);

    private void Walk(JsonNode? node, string? parentKey)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    var child = obj[key];
                    if (child is JsonObject or JsonArray)
                    {
                        Walk(child, key);
                    }
                    else if (child is JsonValue value)
                    {
                        var replaced = Rewrite(key, parentKey, value);
                        if (replaced is not null)
                        {
                            obj[key] = replaced;
                        }
                    }
                }

                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonObject or JsonArray)
                    {
                        Walk(array[i], parentKey);
                    }
                    else if (array[i] is JsonValue value && parentKey is not null && _options.IdFields.Contains(parentKey)
                             && CorpusEntry.TryGetInt64(value, out var arrId))
                    {
                        array[i] = MapId(arrId);
                    }
                }

                break;
        }
    }

    private JsonNode? Rewrite(string key, string? parentKey, JsonValue value)
    {
        var isId = _options.IdFields.Contains(key)
                   || (key == "id" && parentKey is not null && _options.IdContainers.Contains(parentKey));
        if (isId)
        {
            if (CorpusEntry.TryGetInt64(value, out var id))
            {
                return MapId(id);
            }

            if (value.TryGetValue<string>(out var text))
            {
                if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
                {
                    return MapId(parsed).ToString(CultureInfo.InvariantCulture);
                }

                return text.StartsWith('@') ? MapUsername(text) : null;
            }

            return null;
        }

        if (!value.TryGetValue<string>(out var s))
        {
            return null;
        }

        if (_options.NameFields.Contains(key))
        {
            return MapName(s);
        }

        if (key == "username")
        {
            return MapUsername(s);
        }

        if (key == "title" && parentKey is not null && _options.IdContainers.Contains(parentKey))
        {
            return "Chat_" + HashHex("title", s, 6);
        }

        if (key == "phone_number")
        {
            return MapPhone(s);
        }

        if (key == "email")
        {
            return "mail_" + HashHex("email", s.ToUpperInvariant(), 8) + "@example.invalid";
        }

        if (_options.FileIdFields.Contains(key))
        {
            return MapFileId(s);
        }

        if (_options.ScrubText && _options.TextFields.Contains(key))
        {
            var scrubbed = ScrubText(s);
            return scrubbed == s ? null : scrubbed;
        }

        return null;
    }

    /// <summary>Replaces phone numbers and @mentions in free text.</summary>
    public string ScrubText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = PhoneRegex().Replace(text, m => MapPhone(m.Value));
        return MentionRegex().Replace(result, m => MapUsername(m.Value));
    }

    private ulong HashToUInt64(string kind, string value)
    {
        var hash = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(kind + ":" + value));
        return BitConverter.ToUInt64(hash, 0);
    }

    private string HashHex(string kind, string value, int length)
    {
        var hash = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(kind + ":" + value));
        return Convert.ToHexStringLower(hash)[..length];
    }

    [GeneratedRegex(@"(?<![\w+])\+?\d[\d\s\-()]{8,}\d")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"(?<![\w@])@[A-Za-z][A-Za-z0-9_]{3,31}")]
    private static partial Regex MentionRegex();
}
