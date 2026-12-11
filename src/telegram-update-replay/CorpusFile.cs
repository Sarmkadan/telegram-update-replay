using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TelegramUpdateReplay;

/// <summary>
/// Reads and writes JSONL corpora. Each line is
/// <c>{"kind":"update"|"call","ts":"...","method":"...","body":{...},"response":{...}}</c>.
/// </summary>
public static class CorpusFile
{
    // Matches the escapes the default encoder writes: a surrogate pair, a single \uXXXX, or any other escape.
    private static readonly Regex EscapeSequence = new(
        @"\\u(?<hi>[dD][89abAB][0-9a-fA-F]{2})\\u(?<lo>[dD][c-fC-F][0-9a-fA-F]{2})|\\u(?<unit>[0-9a-fA-F]{4})|\\.",
        RegexOptions.CultureInvariant);

    /// <summary>Serialises one entry to a single JSON line (no trailing newline).</summary>
    public static string ToJsonLine(CorpusEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var obj = new JsonObject
        {
            ["kind"] = entry.Kind == EntryKind.Update ? "update" : "call",
            ["ts"] = entry.Timestamp.ToString("O", CultureInfo.InvariantCulture),
        };
        if (entry.Method is not null)
        {
            obj["method"] = entry.Method;
        }

        obj["body"] = entry.Body.DeepClone();
        if (entry.Response is not null)
        {
            obj["response"] = entry.Response.DeepClone();
        }

        // The default encoder escapes all non-ASCII and '<', '>', '&', '\''. Decode those back to characters because the
        // file is never embedded in HTML. Escapes stay for control characters, U+2028/U+2029, unpaired surrogates, and
        // '"' and '\' (decoding them would produce invalid JSON).
        return EscapeSequence.Replace(obj.ToJsonString(), DecodeReadableEscape);
    }

    private static string DecodeReadableEscape(Match match)
    {
        if (match.Groups["hi"].Success)
        {
            return string.Concat(
                (char)Convert.ToInt32(match.Groups["hi"].Value, 16),
                (char)Convert.ToInt32(match.Groups["lo"].Value, 16));
        }

        if (match.Groups["unit"].Success)
        {
            var c = (char)Convert.ToInt32(match.Groups["unit"].Value, 16);
            if (!char.IsControl(c) && !char.IsSurrogate(c) && c is not ('\u2028' or '\u2029' or '"' or '\\'))
            {
                return c.ToString();
            }
        }

        return match.Value;
    }

    /// <summary>Parses one JSON line. Throws <see cref="FormatException"/> with the line number on malformed input.</summary>
    public static CorpusEntry FromJsonLine(string line, int lineNumber = 0)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Line {lineNumber}: invalid JSON ({ex.Message})", ex);
        }

        if (node is not JsonObject obj)
        {
            throw new FormatException($"Line {lineNumber}: expected a JSON object");
        }

        string? kindText = null;
        if (obj["kind"] is { } kindNode)
        {
            if (kindNode is not JsonValue kindValue || !kindValue.TryGetValue<string>(out kindText))
            {
                throw new FormatException($"Line {lineNumber}: 'kind' must be a string");
            }
        }

        // A bare Telegram update (as produced by curl dumps) is accepted as an update entry.
        if (kindText is null)
        {
            if (!obj.ContainsKey("update_id"))
            {
                throw new FormatException($"Line {lineNumber}: expected 'kind' or a bare update with 'update_id'");
            }

            return CorpusEntry.ForUpdate(obj, BareUpdateTimestamp(obj));
        }

        var kind = kindText switch
        {
            "update" => EntryKind.Update,
            "call" => EntryKind.Call,
            _ => throw new FormatException($"Line {lineNumber}: unknown kind '{kindText}'"),
        };

        DateTimeOffset? timestamp = null;
        if (obj["ts"] is { } tsNode)
        {
            if (tsNode is JsonValue tsValue && tsValue.TryGetValue<string>(out var tsText))
            {
                if (!DateTimeOffset.TryParse(tsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                {
                    throw new FormatException($"Line {lineNumber}: invalid timestamp '{tsText}'");
                }

                timestamp = parsed;
            }
            else if (TryUnixSeconds(tsNode, out var unixTs))
            {
                timestamp = unixTs;
            }
            else
            {
                throw new FormatException($"Line {lineNumber}: invalid timestamp");
            }
        }

        if (obj["body"] is not JsonObject body)
        {
            throw new FormatException($"Line {lineNumber}: missing 'body' object");
        }

        string? method = null;
        if (obj["method"] is { } methodNode)
        {
            if (methodNode is not JsonValue methodValue || !methodValue.TryGetValue<string>(out method))
            {
                throw new FormatException($"Line {lineNumber}: 'method' must be a string");
            }
        }

        if (kind == EntryKind.Call && string.IsNullOrEmpty(method))
        {
            throw new FormatException($"Line {lineNumber}: call entry without 'method'");
        }

        return new CorpusEntry
        {
            Kind = kind,
            Timestamp = timestamp ?? (kind == EntryKind.Update ? BareUpdateTimestamp(body) : DateTimeOffset.UnixEpoch),
            Method = method,
            Body = (JsonObject)body.DeepClone(),
            Response = obj["response"]?.DeepClone(),
        };
    }

    /// <summary>
    /// Takes the timestamp of a Telegram update from the first integral <c>date</c> found under
    /// message, edited_message, channel_post, edited_channel_post or callback_query.message; epoch if none.
    /// </summary>
    private static DateTimeOffset BareUpdateTimestamp(JsonObject update)
    {
        foreach (var key in new[] { "message", "edited_message", "channel_post", "edited_channel_post" })
        {
            if (update[key] is JsonObject item && TryUnixSeconds(item["date"], out var fromItem))
            {
                return fromItem;
            }
        }

        if (update["callback_query"] is JsonObject query
            && query["message"] is JsonObject queryMessage
            && TryUnixSeconds(queryMessage["date"], out var fromQuery))
        {
            return fromQuery;
        }

        return DateTimeOffset.UnixEpoch;
    }

    /// <summary>Reads an integral JSON number as Unix seconds; false if it is not integral or outside the DateTimeOffset range.</summary>
    private static bool TryUnixSeconds(JsonNode? node, out DateTimeOffset value)
    {
        value = default;
        if (!CorpusEntry.TryGetInt64(node, out var seconds)
            || seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds()
            || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return false;
        }

        value = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    /// <summary>Reads all entries from a reader, skipping blank lines and lines starting with '#'.</summary>
    public static List<CorpusEntry> Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var result = new List<CorpusEntry>();
        var lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
            {
                continue;
            }

            result.Add(FromJsonLine(line, lineNumber));
        }

        return result;
    }

    /// <summary>Reads all entries from a file.</summary>
    public static List<CorpusEntry> ReadFile(string path)
    {
        using var reader = new StreamReader(path);
        return Read(reader);
    }

    /// <summary>Writes entries as JSONL.</summary>
    public static void Write(TextWriter writer, IEnumerable<CorpusEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var entry in entries)
        {
            writer.Write(ToJsonLine(entry));
            writer.Write('\n');
        }
    }

    /// <summary>Writes entries to a file, replacing it.</summary>
    public static void WriteFile(string path, IEnumerable<CorpusEntry> entries)
    {
        using var writer = new StreamWriter(path, append: false);
        Write(writer, entries);
    }
}

/// <summary>
/// Thread-safe, line-flushed JSONL appender used while recording.
/// </summary>
public sealed class CorpusWriter : IDisposable
{
    private readonly TextWriter _writer;
    private readonly bool _ownsWriter;
    private readonly Lock _gate = new();
    private int _count;
    private bool _disposed;

    /// <summary>Creates a writer over an existing <see cref="TextWriter"/>.</summary>
    public CorpusWriter(TextWriter writer, bool ownsWriter = false)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _ownsWriter = ownsWriter;
    }

    /// <summary>
    /// Opens a file for appending. If the existing file does not end with '\n' (a torn last line from an
    /// interrupted run), a '\n' is written first so the next entry starts on its own line.
    /// </summary>
    public static CorpusWriter OpenFile(string path)
    {
        var startsOnNewLine = EndsWithPartialLine(path);
        var writer = new StreamWriter(path, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (startsOnNewLine)
        {
            writer.Write('\n');
            writer.Flush();
        }

        return new CorpusWriter(writer, ownsWriter: true);
    }

    /// <summary>True when the file exists, is non-empty and its last byte is not '\n'.</summary>
    private static bool EndsWithPartialLine(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0)
        {
            return false;
        }

        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() != '\n';
    }

    /// <summary>Gets the number of entries written so far.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>
    /// Gets or sets a function applied to each entry in <see cref="Append"/> before it is serialised; its result is
    /// what gets written. Null writes entries unchanged. Set it before recording starts.
    /// </summary>
    public Func<CorpusEntry, CorpusEntry>? Transform { get; set; }

    /// <summary>Appends an entry and flushes.</summary>
    public void Append(CorpusEntry entry)
    {
        if (Transform is { } transform)
        {
            entry = transform(entry);
        }

        var line = CorpusFile.ToJsonLine(entry);
        lock (_gate)
        {
            _writer.Write(line);
            _writer.Write('\n');
            _writer.Flush();
            _count++;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_ownsWriter)
            {
                _writer.Flush();
                _writer.Dispose();
            }
        }
    }
}
