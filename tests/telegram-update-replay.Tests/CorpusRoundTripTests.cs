using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

/// <summary>
/// Seeded round-trip checks: a corpus written by <see cref="CorpusFile"/> must read back to an equal corpus.
/// </summary>
public class CorpusRoundTripTests
{
    private static readonly string[] Methods = { "sendMessage", "editMessageText", "answerCallbackQuery", "deleteMessage" };

    private static readonly long[] Longs = { long.MinValue, long.MaxValue, 0, -1 };

    // System.Text.Json writes 3.0 as the text "3", so the number comes back as 3 (same JSON value, different text).
    // The number test pins that the text form is stable; the round trip itself only compares JSON values.
    private static readonly double[] Doubles = { 0.1, 1e-7, 1.5e300, 3.0 };

    private static readonly string LongString = BuildLongString();

    private static readonly string[] Strings =
    {
        "",
        "say \"hi\"",
        "back\\slash",
        "line\nfeed",
        "carriage\rreturn",
        "tab\tstop",
        "sep\u2028and\u2029",
        "ctrl\u0001\u001f",
        "Привет, мир",
        "你好世界",
        "👋🏽 😀",
        "<b>'&</b>",
        "\\u0041 literal escape text",
        LongString,
    };

    private static readonly string[] Keys = { "", "a.b", "a b", "$ref", "$", "ключ", "k" };

    [Fact]
    public void RoundTrip_ManySeeds()
    {
        for (var seed = 0; seed < 300; seed++)
        {
            try
            {
                AssertRoundTrip(seed);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Corpus round trip failed for seed {seed}: {ex.Message}", ex);
            }
        }
    }

    [Fact]
    public void OneEntryPerPhysicalLine()
    {
        for (var seed = 0; seed < 50; seed++)
        {
            var entries = GenerateEntries(new Random(seed));
            var writer = new StringWriter();

            CorpusFile.Write(writer, entries);

            var text = writer.ToString();
            Assert.True(text.Count(c => c == '\n') == entries.Count, $"seed {seed}: newline count");
            Assert.DoesNotContain('\r', text);
        }
    }

    [Fact]
    public void ReadHandlesCrLfAndTrailingBlankLines()
    {
        var first = CorpusFile.ToJsonLine(TestData.Update(1, "a"));
        var second = CorpusFile.ToJsonLine(TestData.Update(2, "b"));
        var text = first + "\r\n\r\n# note\r\n" + second + "\r\n\r\n\r\n";

        var read = CorpusFile.Read(new StringReader(text));

        Assert.Equal(new long?[] { 1, 2 }, read.Select(e => e.UpdateId).ToArray());
    }

    [Fact]
    public void ReadFile_Utf8BomAndCrLf_BomIsStrippedAndLinesParse()
    {
        var dir = NewTempDirectory();
        try
        {
            var path = Path.Combine(dir, "corpus.jsonl");
            var text = CorpusFile.ToJsonLine(TestData.Update(1, "Привет")) + "\r\n"
                       + CorpusFile.ToJsonLine(TestData.Update(2, "мир")) + "\r\n";
            File.WriteAllText(path, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(path).Take(3).ToArray());

            // StreamReader detects the UTF-8 BOM and strips it, so the first line starts with '{'.
            var read = CorpusFile.ReadFile(path);

            Assert.Equal(new long?[] { 1, 2 }, read.Select(e => e.UpdateId).ToArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Number_StringFormSurvivesRoundTrip()
    {
        var body = new JsonObject();
        for (var i = 0; i < Doubles.Length; i++)
        {
            body["d" + i] = JsonValue.Create(Doubles[i]);
        }

        for (var i = 0; i < Longs.Length; i++)
        {
            body["l" + i] = JsonValue.Create(Longs[i]);
        }

        var line = CorpusFile.ToJsonLine(CorpusEntry.ForUpdate(body, DateTimeOffset.UnixEpoch));
        var read = CorpusFile.FromJsonLine(line).Body;

        foreach (var key in body.Select(p => p.Key))
        {
            Assert.Equal(body[key]!.ToJsonString(), read[key]!.ToJsonString());
        }
    }

    [Fact]
    public async Task ConcurrentCorpusWriter_ProducesValidLines()
    {
        var sw = new StringWriter();
        using var writer = new CorpusWriter(sw);

        var tasks = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
            {
                writer.Append(TestData.Update(t * 1000 + i, $"task {t} message {i}"));
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(4000, writer.Count);
        var read = CorpusFile.Read(new StringReader(sw.ToString()));
        Assert.Equal(4000, read.Count);
        Assert.Equal(4000, read.Select(e => e.UpdateId).Distinct().Count());
    }

    [Fact]
    public void WriteFile_ThenReadFile_Large()
    {
        var dir = NewTempDirectory();
        try
        {
            var path = Path.Combine(dir, "corpus.jsonl");
            var entries = Enumerable.Range(0, 20_000).Select(i => TestData.Update(i, "message " + i)).ToList();

            var stopwatch = Stopwatch.StartNew();
            CorpusFile.WriteFile(path, entries);
            var read = CorpusFile.ReadFile(path);
            stopwatch.Stop();

            Assert.Equal(20_000, read.Count);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"write+read took {stopwatch.Elapsed}");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertRoundTrip(int seed)
    {
        var entries = GenerateEntries(new Random(seed));
        var writer = new StringWriter();
        CorpusFile.Write(writer, entries);

        var read = CorpusFile.Read(new StringReader(writer.ToString()));

        Assert.Equal(entries.Count, read.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            Assert.True(entries[i].Kind == read[i].Kind, $"entry {i}: kind {entries[i].Kind} != {read[i].Kind}");
            Assert.True(entries[i].Method == read[i].Method, $"entry {i}: method '{entries[i].Method}' != '{read[i].Method}'");
            Assert.True(entries[i].Timestamp.UtcTicks == read[i].Timestamp.UtcTicks, $"entry {i}: timestamp {entries[i].Timestamp:O} != {read[i].Timestamp:O}");
            Assert.True(JsonNode.DeepEquals(entries[i].Body, read[i].Body), $"entry {i}: body differs");
            Assert.True(JsonNode.DeepEquals(entries[i].Response, read[i].Response), $"entry {i}: response differs");
        }
    }

    private static List<CorpusEntry> GenerateEntries(Random random)
    {
        var count = 1 + random.Next(12);
        var entries = new List<CorpusEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var timestamp = RandomTimestamp(random);
            if (random.Next(2) == 0)
            {
                entries.Add(CorpusEntry.ForUpdate(RandomJson.Object(random), timestamp));
            }
            else
            {
                var response = random.Next(2) == 0 ? null : RandomJson.Object(random);
                entries.Add(CorpusEntry.ForCall(Methods[random.Next(Methods.Length)], RandomJson.Object(random), timestamp, response));
            }
        }

        return entries;
    }

    /// <summary>A moment in 1970 or 2099 with sub-millisecond ticks and an offset between -14:00 and +14:00.</summary>
    private static DateTimeOffset RandomTimestamp(Random random)
    {
        var year = random.Next(2) == 0 ? 1970 : 2099;
        var utcTicks = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks
                       + random.NextInt64(0, 365L * TimeSpan.TicksPerDay);
        var offset = TimeSpan.FromMinutes(random.Next(-840, 841));
        return new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(offset);
    }

    private static string BuildLongString()
    {
        const string pool = "ab\"\\\n Ж";
        var sb = new StringBuilder(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            sb.Append(pool[i % pool.Length]);
        }

        return sb.ToString();
    }

    private static string NewTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "corpus-roundtrip-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Builds random JSON objects for corpus bodies: up to 8 properties per level, nested up to depth 4.</summary>
    private static class RandomJson
    {
        private const int MaxDepth = 4;
        private const int PropertiesPerLevel = 8;

        public static JsonObject Object(Random random, int depth = 1)
        {
            var obj = new JsonObject();
            for (var i = 0; i < PropertiesPerLevel; i++)
            {
                obj[Keys[random.Next(Keys.Length)]] = Value(random, depth);
            }

            return obj;
        }

        private static JsonNode? Value(Random random, int depth)
        {
            if (depth < MaxDepth && random.Next(3) == 0)
            {
                return Object(random, depth + 1);
            }

            return Leaf(random);
        }

        private static JsonValue? Leaf(Random random) => random.Next(7) switch
        {
            0 => JsonValue.Create(Longs[random.Next(Longs.Length)]),
            1 => JsonValue.Create(Doubles[random.Next(Doubles.Length)]),
            2 => JsonValue.Create(random.Next(2) == 0),
            3 => null,
            _ => JsonValue.Create(Strings[random.Next(Strings.Length)]),
        };
    }
}
