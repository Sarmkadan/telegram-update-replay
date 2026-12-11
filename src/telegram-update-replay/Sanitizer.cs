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
    private const long UserPseudonymBase = 10_000_000_000;
    private const long BasicGroupPseudonymBase = 200_000_000_000;
    private const ulong BasicGroupPseudonymSpan = 700_000_000_000;
    private const long SupergroupPseudonymOffset = 10_000_000_000;
    private const ulong IdPseudonymSpan = 1UL << 44;
    private const string UsernameAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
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
            Walk(response, null, CollectKnownIds(response));
        }

        return entry.With(body, response);
    }

    /// <summary>Returns a sanitised deep copy of a JSON object.</summary>
    public JsonObject Sanitize(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var copy = (JsonObject)body.DeepClone();
        Walk(copy, null, CollectKnownIds(copy));
        return copy;
    }

    /// <summary>Sanitises every entry of a corpus.</summary>
    public IEnumerable<CorpusEntry> SanitizeAll(IEnumerable<CorpusEntry> entries) => entries.Select(Sanitize);

    /// <summary>
    /// Maps a user or chat id to a stable pseudonymous id of the same kind. Users map to positive ids below 2^53,
    /// basic groups to ids in [-9·10^11, -2·10^11] that never start with "-100", and supergroups and channels to
    /// ids at or below -10^12 that stay above -2^53. A pseudonym equal to a preserved id is re-hashed.
    /// </summary>
    public long MapId(long id)
    {
        if (id == 0 || _options.PreservedIds.Contains(id))
        {
            return id;
        }

        var input = id.ToString(CultureInfo.InvariantCulture);
        for (var attempt = 0; ; attempt++)
        {
            var label = attempt == 0 ? input : input + "#" + attempt.ToString(CultureInfo.InvariantCulture);
            var mapped = PseudonymFor(id, HashToUInt64("id", label));
            if (!_options.PreservedIds.Contains(mapped))
            {
                return mapped;
            }
        }
    }

    private static long PseudonymFor(long id, ulong h)
    {
        if (id <= -SupergroupBase)
        {
            return -(SupergroupBase + SupergroupPseudonymOffset + (long)(h % IdPseudonymSpan));
        }

        if (id < 0)
        {
            return -(BasicGroupPseudonymBase + (long)(h % BasicGroupPseudonymSpan));
        }

        return UserPseudonymBase + (long)(h % IdPseudonymSpan);
    }

    /// <summary>Maps a personal name to a pseudonym such as <c>Name_3fa9c2</c>.</summary>
    public string MapName(string name) => "Name_" + HashHex("name", name, 6);

    /// <summary>
    /// Maps a username (with or without '@') to a pseudonym of the same length, preserving a trailing "bot"
    /// suffix. Same length keeps entity offsets valid when a mention is replaced inside text.
    /// </summary>
    public string MapUsername(string username)
    {
        var at = username.StartsWith('@');
        var bare = at ? username[1..] : username;
        var suffix = bare.Length >= 4 && bare.EndsWith("bot", StringComparison.OrdinalIgnoreCase) ? "_bot" : string.Empty;
        var length = bare.Length - suffix.Length;
        var bytes = HashBytes("username", bare.ToUpperInvariant(), length);
        var sb = new StringBuilder(bare.Length + 1);
        if (at)
        {
            sb.Append('@');
        }

        for (var i = 0; i < length; i++)
        {
            sb.Append(i < 5 ? "user_"[i] : UsernameAlphabet[bytes[i] % UsernameAlphabet.Length]);
        }

        return sb.Append(suffix).ToString();
    }

    /// <summary>
    /// Maps a phone number to a fake number with the same digit count. Separators, spaces and a leading '+' are
    /// kept in place, so the result has the same length as the input.
    /// </summary>
    public string MapPhone(string phone)
    {
        var digits = new string(phone.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 0)
        {
            return phone;
        }

        var h = HashToUInt64("phone", digits);
        var sb = new StringBuilder(phone.Length);
        var index = 0;
        foreach (var c in phone)
        {
            if (!char.IsAsciiDigit(c))
            {
                sb.Append(c);
                continue;
            }

            if (index == 0)
            {
                sb.Append('9');
            }
            else
            {
                sb.Append((char)('0' + (int)(h % 10)));
                h = (h / 10) ^ (ulong)(index * 2654435761L);
            }

            index++;
        }

        return sb.ToString();
    }

    /// <summary>Maps a Telegram file id, unique id or file path to a stable fake identifier.</summary>
    public string MapFileId(string fileId) => "file_" + HashHex("file", fileId, 16);

    private void Walk(JsonNode? node, string? parentKey, ISet<long> known)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    var child = obj[key];
                    if (child is JsonObject or JsonArray)
                    {
                        Walk(child, key, known);
                    }
                    else if (child is JsonValue value)
                    {
                        var replaced = Rewrite(key, parentKey, value, known);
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
                        Walk(array[i], parentKey, known);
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

    /// <summary>Collects every user or chat id in a tree, so that embedded copies of them can be replaced too.</summary>
    private HashSet<long> CollectKnownIds(JsonNode? node)
    {
        var ids = new HashSet<long>();
        CollectIds(node, null, ids);
        return ids;
    }

    private void CollectIds(JsonNode? node, string? parentKey, ISet<long> ids)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    if (child is JsonValue value)
                    {
                        var isId = _options.IdFields.Contains(key)
                                   || (key == "id" && parentKey is not null && _options.IdContainers.Contains(parentKey));
                        if (isId && TryReadId(value, out var id))
                        {
                            ids.Add(id);
                        }
                    }
                    else
                    {
                        CollectIds(child, key, ids);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is JsonValue value)
                    {
                        if (parentKey is not null && _options.IdFields.Contains(parentKey) && TryReadId(value, out var id))
                        {
                            ids.Add(id);
                        }
                    }
                    else
                    {
                        CollectIds(item, parentKey, ids);
                    }
                }

                break;
        }
    }

    private static bool TryReadId(JsonValue value, out long id)
    {
        if (CorpusEntry.TryGetInt64(value, out id))
        {
            return true;
        }

        return value.TryGetValue<string>(out var text)
               && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out id);
    }

    private JsonNode? Rewrite(string key, string? parentKey, JsonValue value, ISet<long> known)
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

        if (_options.CoarsenLocations && parentKey == "location" && (key == "latitude" || key == "longitude")
            && value.TryGetValue<double>(out var coordinate))
        {
            return JsonValue.Create(Math.Round(coordinate, 2, MidpointRounding.AwayFromZero));
        }

        if (!value.TryGetValue<string>(out var s))
        {
            return null;
        }

        if (key == "address" && (parentKey == "venue" || parentKey == "location"))
        {
            return MaskShape(s, "address");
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

        if (_options.IdBearingFields.Contains(key))
        {
            var replaced = ReplaceKnownIds(s, known);
            return replaced == s ? null : replaced;
        }

        if (_options.TextFields.Contains(key))
        {
            // Ids in the start payload are replaced before ScrubText, which would otherwise read them as phones.
            var scrubbed = ReplaceStartPayloadIds(s, known);
            if (_options.ScrubText)
            {
                scrubbed = ScrubText(scrubbed);
            }

            return scrubbed == s ? null : scrubbed;
        }

        return null;
    }

    /// <summary>
    /// Replaces phone numbers and @mentions in free text. Each replacement has the same UTF-16 length as the
    /// original, so entity offsets and lengths stay valid.
    /// </summary>
    public string ScrubText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = PhoneRegex().Replace(text, m => MapPhone(m.Value));
        return MentionRegex().Replace(result, m => MapUsername(m.Value));
    }

    /// <summary>
    /// Replaces each whole number token equal to a known id with a pseudonym of the same digit count. The
    /// pseudonym is <see cref="MapId"/> truncated or zero-padded to fit, so it stays the same length.
    /// </summary>
    private string ReplaceKnownIds(string text, ISet<long> known)
    {
        if (known.Count == 0)
        {
            return text;
        }

        return KnownIdRegex().Replace(text, m =>
        {
            if (!long.TryParse(m.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var id)
                || !known.Contains(id))
            {
                return m.Value;
            }

            var digitCount = m.Value.TrimStart('-').Length;
            var mapped = MapId(id).ToString(CultureInfo.InvariantCulture).TrimStart('-');
            var digits = mapped.Length >= digitCount ? mapped[..digitCount] : mapped.PadLeft(digitCount, '0');
            return (id < 0 ? "-" : string.Empty) + digits;
        });
    }

    private string ReplaceStartPayloadIds(string text, ISet<long> known) =>
        StartPayloadRegex().Replace(text, m => m.Groups[1].Value + ReplaceKnownIds(m.Groups[2].Value, known));

    /// <summary>
    /// Replaces every letter and digit with a pseudonymous one of the same kind and case, keeping spaces and
    /// punctuation. The result has the same length as the input.
    /// </summary>
    private string MaskShape(string text, string kind)
    {
        var bytes = HashBytes(kind, text, text.Length);
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsLetter(c))
            {
                sb.Append((char)((char.IsUpper(c) ? 'A' : 'a') + bytes[i] % 26));
            }
            else if (char.IsDigit(c))
            {
                sb.Append((char)('0' + bytes[i] % 10));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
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

    /// <summary>Returns <paramref name="count"/> keyed pseudorandom bytes, built from consecutive HMAC blocks.</summary>
    private byte[] HashBytes(string kind, string value, int count)
    {
        var result = new byte[count];
        for (var block = 0; block * 32 < count; block++)
        {
            var label = kind + ":" + block.ToString(CultureInfo.InvariantCulture) + ":" + value;
            var hash = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(label));
            Array.Copy(hash, 0, result, block * 32, Math.Min(hash.Length, count - block * 32));
        }

        return result;
    }

    [GeneratedRegex(@"(?<![\w+])\+?\d[\d\s\-()]{8,}\d")]
    private static partial Regex PhoneRegex();

    [GeneratedRegex(@"(?<![\w@])@[A-Za-z][A-Za-z0-9_]{3,31}")]
    private static partial Regex MentionRegex();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])-?\d+(?![\p{L}\p{N}])")]
    private static partial Regex KnownIdRegex();

    [GeneratedRegex(@"^(/start(?:@\w+)?\s+)(\S+)")]
    private static partial Regex StartPayloadRegex();
}
