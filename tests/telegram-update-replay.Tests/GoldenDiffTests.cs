using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class GoldenDiffTests
{
    private static CorpusEntry Send(long chat, string text) =>
        TestData.Call("sendMessage", new JsonObject { ["chat_id"] = chat, ["text"] = text });

    [Fact]
    public void Compare_IdenticalCalls_Match_IgnoringPlumbingMethods()
    {
        var expected = new[] { Send(1, "a"), Send(1, "b") };
        var actual = new[] { TestData.Call("getMe", []), Send(1, "a"), Send(1, "b") };

        var result = GoldenDiff.Compare(expected, actual);

        Assert.True(result.IsMatch);
        Assert.StartsWith("OK", GoldenDiff.Format(result), StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_ChangedField_ReportsPath()
    {
        var result = GoldenDiff.Compare([Send(1, "hello")], [Send(1, "hullo")]);

        var line = Assert.Single(result.Differences);
        Assert.Equal("changed", line.Kind);
        Assert.Contains("$.text: expected \"hello\", got \"hullo\"", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_MissingAndUnexpected_AreReported()
    {
        var missing = GoldenDiff.Compare([Send(1, "a"), Send(1, "b")], [Send(1, "a")]);
        var unexpected = GoldenDiff.Compare([Send(1, "a")], [Send(1, "a"), Send(1, "b")]);

        Assert.Equal("missing", Assert.Single(missing.Differences).Kind);
        Assert.Equal("unexpected", Assert.Single(unexpected.Differences).Kind);
        Assert.Contains("FAIL", GoldenDiff.Format(missing), StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_IgnoredFields_AreRemovedAtAnyDepth()
    {
        var expected = TestData.Call("sendMessage", JsonNode.Parse("""{"chat_id":1,"text":"a","reply_markup":{"inline_keyboard":[[{"text":"x","callback_data":"t1"}]]}}""")!.AsObject());
        var actual = TestData.Call("sendMessage", JsonNode.Parse("""{"chat_id":1,"text":"a","reply_markup":{"inline_keyboard":[[{"text":"x","callback_data":"t2"}]]}}""")!.AsObject());
        var options = new DiffOptions();
        options.IgnoredFields.Add("callback_data");

        Assert.False(GoldenDiff.Compare([expected], [actual]).IsMatch);
        Assert.True(GoldenDiff.Compare([expected], [actual], options).IsMatch);
    }

    [Fact]
    public void Compare_Unordered_MatchesPermutationButNotMultisetDifference()
    {
        var options = new DiffOptions { OrderSensitive = false };

        Assert.True(GoldenDiff.Compare([Send(1, "a"), Send(2, "b")], [Send(2, "b"), Send(1, "a")], options).IsMatch);
        Assert.False(GoldenDiff.Compare([Send(1, "a"), Send(1, "a")], [Send(1, "a")], options).IsMatch);
        Assert.False(GoldenDiff.Compare([Send(1, "a"), Send(2, "b")], [Send(2, "b"), Send(1, "a")]).IsMatch);
    }

    [Fact]
    public void Compare_RecordedCalls_SkipsRateLimitedAttempts()
    {
        var sim = new BotApiSimulator();
        sim.FailNextWithRateLimit(1);
        sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a" });
        sim.Handle("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a" });

        Assert.True(GoldenDiff.Compare([Send(1, "a")], sim.Calls).IsMatch);
        Assert.False(GoldenDiff.Compare([Send(1, "a")], sim.Calls, new DiffOptions { IncludeRateLimited = true }).IsMatch);
    }

    [Fact]
    public void DefaultIgnoredMethods_AreCaseInsensitive()
    {
        var result = GoldenDiff.Compare([TestData.Call("GETME", [])], [TestData.Call("getMe", [])]);

        Assert.True(result.IsMatch);
        Assert.Equal(0, result.ExpectedCount);
        Assert.Equal(0, result.ActualCount);
    }

    [Fact]
    public void IgnoredMethods_CanBeCleared_AndThenCompared()
    {
        var options = new DiffOptions();
        options.IgnoredMethods.Clear();

        var withPlumbing = GoldenDiff.Compare([Send(1, "a")], [TestData.Call("getMe", []), Send(1, "a")], options);
        var goldenPlumbing = GoldenDiff.Compare([TestData.Call("getMe", [])], [TestData.Call("getMe", [])], options);

        Assert.False(withPlumbing.IsMatch);
        Assert.Equal(2, withPlumbing.ActualCount);
        Assert.True(goldenPlumbing.IsMatch);
        Assert.Equal(1, goldenPlumbing.ExpectedCount);
    }

    [Fact]
    public void IgnoredField_IsRemovedInsideArraysOfObjects()
    {
        var expected = MarkupCall("t1");
        var actual = MarkupCall("t2");
        var options = new DiffOptions();
        options.IgnoredFields.Add("callback_data");

        Assert.False(GoldenDiff.Compare([expected], [actual]).IsMatch);
        Assert.True(GoldenDiff.Compare([expected], [actual], options).IsMatch);
    }

    [Fact]
    public void IgnoredField_DoesNotMutateInputEntries()
    {
        var expected = MarkupCall("t1");
        var actual = MarkupCall("t2");
        var options = new DiffOptions();
        options.IgnoredFields.Add("callback_data");

        GoldenDiff.Compare([expected], [actual], options);
        GoldenDiff.Compare([expected], [actual], options);

        Assert.Equal("t1", expected.Body["reply_markup"]!["inline_keyboard"]![0]![0]!["callback_data"]!.GetValue<string>());
        Assert.Equal("t2", actual.Body["reply_markup"]!["inline_keyboard"]![0]![0]!["callback_data"]!.GetValue<string>());
    }

    [Fact]
    public void UpdateEntriesInGolden_AreIgnored()
    {
        var expected = new[] { TestData.Update(1, "hi"), Send(1, "a") };

        var result = GoldenDiff.Compare(expected, [Send(1, "a")]);

        Assert.True(result.IsMatch);
        Assert.Equal(1, result.ExpectedCount);
    }

    [Fact]
    public void MethodNames_CompareCaseInsensitively_Ordered_And_Unordered()
    {
        var expected = new[] { TestData.Call("SENDMESSAGE", new JsonObject { ["chat_id"] = 1, ["text"] = "a" }) };
        var actual = new[] { Send(1, "a") };

        Assert.True(GoldenDiff.Compare(expected, actual).IsMatch);
        Assert.True(GoldenDiff.Compare(expected, actual, new DiffOptions { OrderSensitive = false }).IsMatch);
    }

    [Fact]
    public void RateLimitedActual_Excluded_ByDefault_Included_WhenRequested()
    {
        var accepted = new RecordedCall(1, "sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a" }, DateTimeOffset.UnixEpoch, 200, new JsonObject());
        var limited = new RecordedCall(1, "sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a" }, DateTimeOffset.UnixEpoch, 429, new JsonObject());
        var expected = new[] { Send(1, "a") };

        Assert.True(GoldenDiff.Compare(expected, [limited, accepted]).IsMatch);

        var included = GoldenDiff.Compare(expected, [limited, accepted], new DiffOptions { IncludeRateLimited = true });
        Assert.False(included.IsMatch);
        Assert.Equal(2, included.ActualCount);
        Assert.Equal("unexpected", Assert.Single(included.Differences).Kind);
    }

    [Fact]
    public void Unordered_RespectsMultiplicity()
    {
        var options = new DiffOptions { OrderSensitive = false };

        var missing = GoldenDiff.Compare([Send(1, "a"), Send(1, "a")], [Send(1, "a")], options);
        var unexpected = GoldenDiff.Compare([Send(1, "a"), Send(1, "a")], [Send(1, "a"), Send(1, "a"), Send(1, "a")], options);

        Assert.Equal("missing", Assert.Single(missing.Differences).Kind);
        Assert.Equal("unexpected", Assert.Single(unexpected.Differences).Kind);
    }

    [Fact]
    public void Unordered_DifferentKeyOrderInBody_StillMatches()
    {
        var expected = TestData.Call("sendMessage", JsonNode.Parse("""{"chat_id":1,"text":"a"}""")!.AsObject());
        var actual = TestData.Call("sendMessage", JsonNode.Parse("""{"text":"a","chat_id":1}""")!.AsObject());

        Assert.True(GoldenDiff.Compare([expected], [actual]).IsMatch);
        Assert.True(GoldenDiff.Compare([expected], [actual], new DiffOptions { OrderSensitive = false }).IsMatch);
    }

    [Fact]
    public void Ordered_NumberRepresentation_IntegerRealAndExponentForms_AreEqual()
    {
        var integer = TestData.Call("sendMessage", JsonNode.Parse("""{"n":1}""")!.AsObject());
        var real = TestData.Call("sendMessage", JsonNode.Parse("""{"n":1.0}""")!.AsObject());
        var exponent = TestData.Call("sendMessage", JsonNode.Parse("""{"n":1e0}""")!.AsObject());

        Assert.True(GoldenDiff.Compare([integer], [real]).IsMatch);
        Assert.True(GoldenDiff.Compare([integer], [exponent]).IsMatch);
        Assert.True(GoldenDiff.Compare([real], [exponent]).IsMatch);
    }

    [Fact]
    public void Ordered_MissingAndUnexpected_Indexes()
    {
        var missing = GoldenDiff.Compare([Send(1, "a"), Send(1, "b"), Send(1, "c")], [Send(1, "a")]);
        var unexpected = GoldenDiff.Compare([Send(1, "a")], [Send(1, "a"), Send(1, "b"), Send(1, "c")]);

        Assert.Equal([1, 2], missing.Differences.Select(d => d.Index));
        Assert.All(missing.Differences, d => Assert.Equal("missing", d.Kind));
        Assert.Equal("sendMessage {\"chat_id\":1,\"text\":\"b\"}", missing.Differences[0].Message);
        Assert.Equal([1, 2], unexpected.Differences.Select(d => d.Index));
        Assert.All(unexpected.Differences, d => Assert.Equal("unexpected", d.Kind));
    }

    [Fact]
    public void Format_Ok_And_Fail_Text()
    {
        var nl = Environment.NewLine;

        var ok = GoldenDiff.Format(GoldenDiff.Compare([Send(1, "a"), Send(1, "b")], [Send(1, "a"), Send(1, "b")]));
        var fail = GoldenDiff.Format(GoldenDiff.Compare([Send(1, "a"), Send(1, "b")], [Send(1, "a")]));

        Assert.Equal("OK: 2 call(s) match the golden file.", ok);
        Assert.Equal(
            "FAIL: 1 difference(s) (expected 2 call(s), got 1)" + nl +
            "  #1 missing: sendMessage {\"chat_id\":1,\"text\":\"b\"}",
            fail);
    }

    [Fact]
    public void NestedDifference_PathIsReported()
    {
        var expected = MarkupCall("t1", "x");
        var actual = MarkupCall("t1", "y");

        var line = Assert.Single(GoldenDiff.Compare([expected], [actual]).Differences);

        Assert.Equal("changed", line.Kind);
        Assert.Contains(
            "$.reply_markup.inline_keyboard: expected [[{\"text\":\"x\",\"callback_data\":\"t1\"}]], got [[{\"text\":\"y\",\"callback_data\":\"t1\"}]]",
            line.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AbsentKey_IsReportedAsAbsent()
    {
        var withKey = TestData.Call("sendMessage", new JsonObject { ["chat_id"] = 1, ["text"] = "a", ["parse_mode"] = "HTML" });
        var withoutKey = Send(1, "a");

        var missingInActual = Assert.Single(GoldenDiff.Compare([withKey], [withoutKey]).Differences);
        var extraInActual = Assert.Single(GoldenDiff.Compare([withoutKey], [withKey]).Differences);

        Assert.Contains("$.parse_mode: expected \"HTML\", got <absent>", missingInActual.Message, StringComparison.Ordinal);
        Assert.Contains("$.parse_mode: expected <absent>, got \"HTML\"", extraInActual.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        var calls = Array.Empty<RecordedCall>();
        var entries = Array.Empty<CorpusEntry>();

        Assert.Throws<ArgumentNullException>(() => GoldenDiff.Compare(null!, entries));
        Assert.Throws<ArgumentNullException>(() => GoldenDiff.Compare(entries, (IEnumerable<CorpusEntry>)null!));
        Assert.Throws<ArgumentNullException>(() => GoldenDiff.Compare(entries, (IEnumerable<RecordedCall>)null!));
        Assert.Throws<ArgumentNullException>(() => GoldenDiff.Compare((IEnumerable<CorpusEntry>)null!, calls));
        Assert.Throws<ArgumentNullException>(() => GoldenDiff.Format(null!));
    }

    [Fact]
    public void EmptyVersusEmpty_Matches()
    {
        var result = GoldenDiff.Compare(Array.Empty<CorpusEntry>(), Array.Empty<CorpusEntry>());

        Assert.True(result.IsMatch);
        Assert.Equal("OK: 0 call(s) match the golden file.", GoldenDiff.Format(result));
    }

    private static CorpusEntry MarkupCall(string callbackData, string text = "x") =>
        TestData.Call("sendMessage", new JsonObject
        {
            ["chat_id"] = 1,
            ["text"] = "a",
            ["reply_markup"] = new JsonObject
            {
                ["inline_keyboard"] = new JsonArray(new JsonArray(new JsonObject { ["text"] = text, ["callback_data"] = callbackData })),
            },
        });
}
