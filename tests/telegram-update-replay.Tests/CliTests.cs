using System.Text.Json.Nodes;
using TelegramUpdateReplay;
using TgReplay;

namespace TelegramUpdateReplay.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tg-replay-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(":8443", "http://localhost:8443")]
    [InlineData("8443", "http://localhost:8443")]
    [InlineData("0.0.0.0:9000", "http://*:9000")]
    [InlineData("127.0.0.1:80", "http://127.0.0.1:80")]
    public void ParseListen_AcceptsCommonForms(string input, string expected)
    {
        Assert.Equal(expected, CliArguments.ParseListen(input));
    }

    [Theory]
    [InlineData(":0")]
    [InlineData(":http")]
    [InlineData("host:70000")]
    public void ParseListen_InvalidPort_Throws(string input)
    {
        Assert.Throws<UsageException>(() => CliArguments.ParseListen(input));
    }

    [Fact]
    public void BuildReplayOptions_MapsFlags()
    {
        var args = CliArguments.Parse(["run", "c.jsonl", "--webhook", "http://localhost:5000/bot", "--speed=10", "--chaos-duplicate", "0.2", "--chaos-429", "4", "--seed", "9"]);

        var options = Commands.BuildReplayOptions(args);

        Assert.Equal(DeliveryMode.Webhook, options.Mode);
        Assert.Equal(10, options.Speed);
        Assert.Equal(0.2, options.Chaos.DuplicateRate);
        Assert.Equal(4, options.Chaos.RateLimitEveryN);
        Assert.Equal(9, options.Chaos.Seed);
        Assert.Equal(DeliveryMode.LongPoll, Commands.BuildReplayOptions(CliArguments.Parse(["run", "c"])).Mode);
    }

    [Fact]
    public async Task Run_UnknownCommandAndBadFlags_ReturnUsageError()
    {
        var err = new StringWriter();

        Assert.Equal(2, await Cli.RunAsync(["frobnicate"], TextWriter.Null, err, CancellationToken.None));
        Assert.Equal(2, await Cli.RunAsync(["run", "x.jsonl", "--chaos-reorder", "3"], TextWriter.Null, err, CancellationToken.None));
        Assert.Equal(2, await Cli.RunAsync(["run", "x.jsonl", "--webhook", "ftp://nope"], TextWriter.Null, err, CancellationToken.None));
        Assert.Contains("Unknown command", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sanitize_WritesPseudonymisedCorpus_KeepingPreservedId()
    {
        var input = Path.Combine(_dir, "in.jsonl");
        var output = Path.Combine(_dir, "out.jsonl");
        CorpusFile.WriteFile(input, [TestData.Update(1, "call me +49 178 57 29 777", userId: 777), TestData.Call("sendMessage", new JsonObject { ["chat_id"] = 777, ["text"] = "ok" })]);

        var code = await Cli.RunAsync(["sanitize", input, output, "--salt", "s", "--keep-id", "123"], TextWriter.Null, TextWriter.Null, CancellationToken.None);

        Assert.Equal(0, code);
        var text = await File.ReadAllTextAsync(output);
        Assert.DoesNotContain("777,", text, StringComparison.Ordinal);
        Assert.DoesNotContain("57 29 777", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Anna", text, StringComparison.Ordinal);
        var entries = CorpusFile.ReadFile(output);
        var mapped = new Sanitizer(new SanitizerOptions { Salt = "s" }).MapId(777);
        Assert.Equal(mapped, entries[1].Body["chat_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Sanitize_MissingFile_ReturnsError()
    {
        var err = new StringWriter();

        var code = await Cli.RunAsync(["sanitize", Path.Combine(_dir, "nope.jsonl"), Path.Combine(_dir, "o.jsonl")], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.StartsWith("error:", err.ToString(), StringComparison.Ordinal);
    }
}
