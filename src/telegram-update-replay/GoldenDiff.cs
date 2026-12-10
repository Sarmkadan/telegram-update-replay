using System.Text.Json.Nodes;

namespace TelegramUpdateReplay;

/// <summary>
/// Controls how outgoing calls are compared with a golden file.
/// </summary>
public sealed class DiffOptions
{
    /// <summary>Gets argument names removed from both sides before comparison (any depth).</summary>
    public ISet<string> IgnoredFields { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Gets methods excluded from comparison; defaults to transport plumbing.</summary>
    public ISet<string> IgnoredMethods { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "getMe", "getUpdates", "setWebhook", "deleteWebhook", "getWebhookInfo",
    };

    /// <summary>Gets or sets whether call order matters. Turn off for chaos runs with concurrent handlers.</summary>
    public bool OrderSensitive { get; set; } = true;

    /// <summary>Gets or sets whether calls rejected with 429 are compared too (normally only accepted ones).</summary>
    public bool IncludeRateLimited { get; set; }
}

/// <summary>One difference between expected and actual calls.</summary>
/// <param name="Index">Position in the compared sequence.</param>
/// <param name="Kind">missing, unexpected or changed.</param>
/// <param name="Message">Human-readable description.</param>
public sealed record DiffLine(int Index, string Kind, string Message);

/// <summary>Outcome of a golden comparison.</summary>
/// <param name="Differences">All differences; empty on match.</param>
/// <param name="ExpectedCount">Number of compared expected calls.</param>
/// <param name="ActualCount">Number of compared actual calls.</param>
public sealed record DiffResult(IReadOnlyList<DiffLine> Differences, int ExpectedCount, int ActualCount)
{
    /// <summary>Gets whether the calls matched.</summary>
    public bool IsMatch => Differences.Count == 0;
}

/// <summary>
/// Compares the bot's outgoing calls with a golden JSONL file of call entries.
/// </summary>
public static class GoldenDiff
{
    /// <summary>Compares recorded calls with expected corpus call entries.</summary>
    public static DiffResult Compare(IEnumerable<CorpusEntry> expected, IEnumerable<RecordedCall> actual, DiffOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(actual);
        options ??= new DiffOptions();
        var actualEntries = actual
            .Where(c => options.IncludeRateLimited || !c.RateLimited)
            .Select(c => CorpusEntry.ForCall(c.Method, c.Body, c.Timestamp));
        return Compare(expected, actualEntries, options);
    }

    /// <summary>Compares two sequences of call entries.</summary>
    public static DiffResult Compare(IEnumerable<CorpusEntry> expected, IEnumerable<CorpusEntry> actual, DiffOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        options ??= new DiffOptions();
        var left = Normalize(expected, options);
        var right = Normalize(actual, options);
        var differences = options.OrderSensitive ? CompareOrdered(left, right) : CompareUnordered(left, right);
        return new DiffResult(differences, left.Count, right.Count);
    }

    /// <summary>Formats a result for terminal output.</summary>
    public static string Format(DiffResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsMatch)
        {
            return $"OK: {result.ActualCount} call(s) match the golden file.";
        }

        var lines = result.Differences.Select(d => $"  #{d.Index} {d.Kind}: {d.Message}");
        return $"FAIL: {result.Differences.Count} difference(s) (expected {result.ExpectedCount} call(s), got {result.ActualCount})"
               + Environment.NewLine + string.Join(Environment.NewLine, lines);
    }

    private static List<(string Method, JsonObject Body)> Normalize(IEnumerable<CorpusEntry> entries, DiffOptions options) =>
        entries
            .Where(e => e.Kind == EntryKind.Call && e.Method is not null && !options.IgnoredMethods.Contains(e.Method))
            .Select(e =>
            {
                var body = (JsonObject)e.Body.DeepClone();
                Strip(body, options.IgnoredFields);
                return (e.Method!, body);
            })
            .ToList();

    private static void Strip(JsonNode? node, ISet<string> fields)
    {
        if (fields.Count == 0)
        {
            return;
        }

        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(p => p.Key).ToList())
            {
                if (fields.Contains(key))
                {
                    obj.Remove(key);
                }
                else
                {
                    Strip(obj[key], fields);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                Strip(item, fields);
            }
        }
    }

    private static List<DiffLine> CompareOrdered(List<(string Method, JsonObject Body)> left, List<(string Method, JsonObject Body)> right)
    {
        var result = new List<DiffLine>();
        var count = Math.Max(left.Count, right.Count);
        for (var i = 0; i < count; i++)
        {
            if (i >= right.Count)
            {
                result.Add(new DiffLine(i, "missing", $"{left[i].Method} {left[i].Body.ToJsonString()}"));
            }
            else if (i >= left.Count)
            {
                result.Add(new DiffLine(i, "unexpected", $"{right[i].Method} {right[i].Body.ToJsonString()}"));
            }
            else if (!string.Equals(left[i].Method, right[i].Method, StringComparison.OrdinalIgnoreCase))
            {
                result.Add(new DiffLine(i, "changed", $"method {left[i].Method} -> {right[i].Method}"));
            }
            else
            {
                var fieldDiffs = new List<string>();
                DescribeDifferences(left[i].Body, right[i].Body, "$", fieldDiffs);
                if (fieldDiffs.Count > 0)
                {
                    result.Add(new DiffLine(i, "changed", $"{left[i].Method}: {string.Join("; ", fieldDiffs)}"));
                }
            }
        }

        return result;
    }

    private static List<DiffLine> CompareUnordered(List<(string Method, JsonObject Body)> left, List<(string Method, JsonObject Body)> right)
    {
        var remaining = right.ToList();
        var result = new List<DiffLine>();
        for (var i = 0; i < left.Count; i++)
        {
            var match = remaining.FindIndex(r => string.Equals(r.Method, left[i].Method, StringComparison.OrdinalIgnoreCase)
                                                 && JsonNode.DeepEquals(r.Body, left[i].Body));
            if (match >= 0)
            {
                remaining.RemoveAt(match);
            }
            else
            {
                result.Add(new DiffLine(i, "missing", $"{left[i].Method} {left[i].Body.ToJsonString()}"));
            }
        }

        for (var i = 0; i < remaining.Count; i++)
        {
            result.Add(new DiffLine(i, "unexpected", $"{remaining[i].Method} {remaining[i].Body.ToJsonString()}"));
        }

        return result;
    }

    private static void DescribeDifferences(JsonNode? expected, JsonNode? actual, string path, List<string> output)
    {
        if (expected is JsonObject e && actual is JsonObject a)
        {
            foreach (var key in e.Select(p => p.Key).Union(a.Select(p => p.Key)).Order(StringComparer.Ordinal))
            {
                DescribeDifferences(e[key], a[key], path + "." + key, output);
            }

            return;
        }

        if (!JsonNode.DeepEquals(expected, actual))
        {
            output.Add($"{path}: expected {expected?.ToJsonString() ?? "<absent>"}, got {actual?.ToJsonString() ?? "<absent>"}");
        }
    }
}
