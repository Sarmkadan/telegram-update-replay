using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class CorpusFileTests
{
    [Fact]
    public void RoundTrip_PreservesKindMethodBodyAndResponse()
    {
        var entries = new[]
        {
            TestData.Update(1, "hi"),
            CorpusEntry.ForCall("sendMessage", new JsonObject { ["chat_id"] = 42, ["text"] = "yo" }, DateTimeOffset.Parse("2026-01-02T03:04:05Z", System.Globalization.CultureInfo.InvariantCulture), new JsonObject { ["ok"] = true }),
        };
        var writer = new StringWriter();
        CorpusFile.Write(writer, entries);

        var read = CorpusFile.Read(new StringReader(writer.ToString()));

        Assert.Equal(2, read.Count);
        Assert.Equal(EntryKind.Update, read[0].Kind);
        Assert.Equal(1, read[0].UpdateId);
        Assert.Equal("sendMessage", read[1].Method);
        Assert.Equal(entries[1].Timestamp, read[1].Timestamp);
        Assert.True(JsonNode.DeepEquals(entries[1].Body, read[1].Body));
        Assert.True(read[1].Response!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void Read_SkipsBlankAndCommentLines_AndAcceptsBareUpdates()
    {
        var text = "# recorded corpus\n\n{\"update_id\":7,\"message\":{\"text\":\"x\"}}\n";

        var read = CorpusFile.Read(new StringReader(text));

        var entry = Assert.Single(read);
        Assert.Equal(EntryKind.Update, entry.Kind);
        Assert.Equal(7, entry.UpdateId);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"kind\":\"call\",\"body\":{}}")]
    [InlineData("{\"kind\":\"weird\",\"body\":{}}")]
    [InlineData("{\"kind\":\"update\"}")]
    [InlineData("{\"kind\":1,\"body\":{}}")]
    [InlineData("{\"kind\":{},\"body\":{}}")]
    [InlineData("{\"kind\":\"call\",\"method\":5,\"body\":{}}")]
    [InlineData("{\"foo\":1}")]
    [InlineData("{\"kind\":\"update\",\"ts\":true,\"body\":{}}")]
    public void Read_MalformedLine_ThrowsWithLineNumber(string line)
    {
        var ex = Assert.Throws<FormatException>(() => CorpusFile.Read(new StringReader("\n" + line)));
        Assert.StartsWith("Line 2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FromJsonLine_NumericTs_IsUnixSeconds()
    {
        var entry = CorpusFile.FromJsonLine("{\"kind\":\"update\",\"ts\":1700000000,\"body\":{\"update_id\":1}}");

        Assert.Equal(1700000000, entry.Timestamp.ToUnixTimeSeconds());
    }

    [Fact]
    public void FromJsonLine_BareUpdate_TakesTimestampFromMessageDate()
    {
        var entry = CorpusFile.FromJsonLine("{\"update_id\":1,\"message\":{\"message_id\":1,\"date\":1700000100,\"chat\":{\"id\":1}}}");

        Assert.Equal(1700000100, entry.Timestamp.ToUnixTimeSeconds());
    }

    [Fact]
    public void FromJsonLine_BareUpdateWithoutDate_UsesUnixEpoch()
    {
        var entry = CorpusFile.FromJsonLine("{\"update_id\":1,\"message\":{\"message_id\":1,\"chat\":{\"id\":1}}}");

        Assert.Equal(DateTimeOffset.UnixEpoch, entry.Timestamp);
    }

    [Fact]
    public void FromJsonLine_UpdateWithoutTs_FallsBackToMessageDate()
    {
        var entry = CorpusFile.FromJsonLine("{\"kind\":\"update\",\"body\":{\"update_id\":1,\"message\":{\"message_id\":1,\"date\":1700000200,\"chat\":{\"id\":1}}}}");

        Assert.Equal(1700000200, entry.Timestamp.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task CorpusWriter_ConcurrentAppends_ProduceWholeLines()
    {
        var sw = new StringWriter();
        using var writer = new CorpusWriter(sw);

        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => writer.Append(TestData.Update(i, "m" + i)))));

        Assert.Equal(200, writer.Count);
        var read = CorpusFile.Read(new StringReader(sw.ToString()));
        Assert.Equal(200, read.Select(e => e.UpdateId).Distinct().Count());
    }

    [Fact]
    public void OpenFile_ExistingFileWithoutTrailingNewline_StartsOnNewLine()
    {
        var dir = NewTempDirectory();
        try
        {
            var path = Path.Combine(dir, "corpus.jsonl");
            File.WriteAllText(path, "{\"kind\":\"update\",\"ts\":\"2026-12-01T10:00:00+00:00\",\"bo");

            using (var writer = CorpusWriter.OpenFile(path))
            {
                writer.Append(TestData.Update(7, "x"));
            }

            var lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            Assert.Equal(7, CorpusFile.FromJsonLine(lines[1]).UpdateId);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenFile_ExistingFileEndingWithNewline_AddsNoBlankLine()
    {
        var dir = NewTempDirectory();
        try
        {
            var path = Path.Combine(dir, "corpus.jsonl");
            File.WriteAllText(path, CorpusFile.ToJsonLine(TestData.Update(1, "a")) + "\n");

            using (var writer = CorpusWriter.OpenFile(path))
            {
                writer.Append(TestData.Update(2, "b"));
            }

            Assert.Equal(2, File.ReadAllLines(path).Length);
            Assert.Equal(2, CorpusFile.ReadFile(path).Count);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void OpenFile_NewFile_HasNoLeadingNewline()
    {
        var dir = NewTempDirectory();
        try
        {
            var path = Path.Combine(dir, "corpus.jsonl");

            using (var writer = CorpusWriter.OpenFile(path))
            {
                writer.Append(TestData.Update(1, "a"));
            }

            var bytes = File.ReadAllBytes(path);
            Assert.Equal((byte)'{', bytes[0]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Dispose_Twice_DoesNotThrow()
    {
        var dir = NewTempDirectory();
        try
        {
            var writer = CorpusWriter.OpenFile(Path.Combine(dir, "corpus.jsonl"));

            writer.Dispose();
            var ex = Record.Exception(writer.Dispose);

            Assert.Null(ex);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ToJsonLine_WritesNonAsciiVerbatim()
    {
        var line = CorpusFile.ToJsonLine(TestData.Update(1, "Привет 👋 ü"));

        Assert.Contains("Привет 👋 ü", line, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ToJsonLine_EscapesControlAndLineSeparators()
    {
        const string text = "a\nb\tc\u2028d\u2029e\u0001fg";

        var line = CorpusFile.ToJsonLine(TestData.Update(1, text));

        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.DoesNotContain('\u2028', line);
        Assert.DoesNotContain('\u2029', line);
        var parsed = CorpusFile.FromJsonLine(line);
        Assert.Equal(text, parsed.Body["message"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void RoundTrip_PreservesHtmlCharacters()
    {
        const string text = "<b>a&b</b>'";

        var line = CorpusFile.ToJsonLine(TestData.Update(1, text));

        Assert.Contains(text, line, StringComparison.Ordinal);
        var parsed = CorpusFile.FromJsonLine(line);
        Assert.Equal(text, parsed.Body["message"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void OldEscapedFile_StillParses()
    {
        const string oldLine = @"{""kind"":""update"",""ts"":""2026-12-01T10:00:00+00:00"",""body"":{""update_id"":1,""message"":{""message_id"":1,""date"":1700000000,""chat"":{""id"":1},""text"":""Привет 👋""}}}";

        var entry = CorpusFile.FromJsonLine(oldLine);

        Assert.Equal("Привет 👋", entry.Body["message"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void WriteFile_ProducesUtf8WithoutBom()
    {
        var dir = NewTempDirectory();
        try
        {
            var path = Path.Combine(dir, "corpus.jsonl");

            CorpusFile.WriteFile(path, new[] { TestData.Update(1, "Привет") });

            var bytes = File.ReadAllBytes(path);
            Assert.NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
            Assert.Contains("Привет", System.Text.Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string NewTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "corpus-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
