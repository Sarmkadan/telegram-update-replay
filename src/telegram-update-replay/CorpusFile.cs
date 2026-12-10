using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TelegramUpdateReplay;

/// <summary>
/// Reads and writes JSONL corpora. Each line is
/// <c>{"kind":"update"|"call","ts":"...","method":"...","body":{...},"response":{...}}</c>.
/// </summary>
public static class CorpusFile
{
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

        return obj.ToJsonString();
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

        var kindText = obj["kind"]?.GetValue<string>();
        var kind = kindText switch
        {
            "update" => EntryKind.Update,
            "call" => EntryKind.Call,
            null when obj.ContainsKey("update_id") => EntryKind.Update,
            _ => throw new FormatException($"Line {lineNumber}: unknown kind '{kindText}'"),
        };

        // A bare Telegram update (as produced by curl dumps) is accepted as an update entry.
        if (kindText is null)
        {
            return CorpusEntry.ForUpdate(obj, DateTimeOffset.UnixEpoch);
        }

        var timestamp = DateTimeOffset.UnixEpoch;
        if (obj["ts"] is JsonValue tsValue && tsValue.TryGetValue<string>(out var tsText)
            && !DateTimeOffset.TryParse(tsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out timestamp))
        {
            throw new FormatException($"Line {lineNumber}: invalid timestamp '{tsText}'");
        }

        if (obj["body"] is not JsonObject body)
        {
            throw new FormatException($"Line {lineNumber}: missing 'body' object");
        }

        var method = obj["method"]?.GetValue<string>();
        if (kind == EntryKind.Call && string.IsNullOrEmpty(method))
        {
            throw new FormatException($"Line {lineNumber}: call entry without 'method'");
        }

        return new CorpusEntry
        {
            Kind = kind,
            Timestamp = timestamp,
            Method = method,
            Body = (JsonObject)body.DeepClone(),
            Response = obj["response"]?.DeepClone(),
        };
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

    /// <summary>Creates a writer over an existing <see cref="TextWriter"/>.</summary>
    public CorpusWriter(TextWriter writer, bool ownsWriter = false)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _ownsWriter = ownsWriter;
    }

    /// <summary>Opens a file for appending.</summary>
    public static CorpusWriter OpenFile(string path) => new(new StreamWriter(path, append: true), ownsWriter: true);

    /// <summary>Gets the number of entries written so far.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Appends an entry and flushes.</summary>
    public void Append(CorpusEntry entry)
    {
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
        if (_ownsWriter)
        {
            _writer.Dispose();
        }
    }
}
