using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

    [Theory]
    [InlineData("--speed", "NaN")]
    [InlineData("--speed", "Infinity")]
    [InlineData("--max-gap", "1e300")]
    [InlineData("--max-gap", "-5")]
    [InlineData("--settle", "-1")]
    [InlineData("--chaos-duplicate", "NaN")]
    [InlineData("--retry-after", "-2")]
    public async Task Run_NonFiniteOrOutOfRangeNumbers_AreUsageErrors(string option, string value)
    {
        var err = new StringWriter();

        var code = await Cli.RunAsync(["run", "x.jsonl", option, value], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.StartsWith("error:", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_MisspelledOption_IsUsageError_WithSuggestion()
    {
        var err = new StringWriter();

        var code = await Cli.RunAsync(["run", "c.jsonl", "--expct", "e.jsonl"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("Unknown option --expct for 'run'", err.ToString(), StringComparison.Ordinal);
        Assert.Contains("--expect", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_HelpAfterCommand_PrintsUsageAndReturns0()
    {
        var stdout = new StringWriter();

        var code = await Cli.RunAsync(["run", "--help"], stdout, TextWriter.Null, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Usage:", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShortHelp_Returns0()
    {
        var stdout = new StringWriter();

        var code = await Cli.RunAsync(["-h"], stdout, TextWriter.Null, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Usage:", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sanitize_OptionValueLooksLikeOption_IsUsageError()
    {
        var err = new StringWriter();

        var code = await Cli.RunAsync(["sanitize", "a", "b", "--salt", "--keep-id", "5"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("--salt needs a value", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_EqualsForm_AllowsValueStartingWithDashes()
    {
        var args = CliArguments.Parse(["sanitize", "a", "b", "--salt=--weird"]);

        Assert.Equal("--weird", args.Get("salt"));
    }

    [Fact]
    public void Parse_NegativeNumberValue_IsAccepted()
    {
        var args = CliArguments.Parse(["run", "c", "--seed", "-1"]);

        Assert.Equal(-1, args.GetInt("seed", 0));
    }

    [Fact]
    public void KnownOptions_CoverEveryFlagInUsage()
    {
        string? command = null;
        foreach (var line in Commands.Usage.Split('\n'))
        {
            var words = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is ["tg-replay", var word, ..] && CliArguments.KnownOptions.ContainsKey(word))
            {
                command = word;
            }

            foreach (Match match in Regex.Matches(line, "--[a-z0-9-]+"))
            {
                var name = match.Value[2..];
                Assert.NotNull(command);
                Assert.Contains(name, CliArguments.KnownOptions[command]);
            }
        }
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

    [Fact]
    public async Task Sanitize_WithoutAnySalt_ReturnsUsageError()
    {
        var input = WriteCallCorpus("in.jsonl");
        var output = Path.Combine(_dir, "out.jsonl");
        var err = new StringWriter();
        var saved = ClearSaltEnvironment();
        try
        {
            var code = await Cli.RunAsync(["sanitize", input, output], TextWriter.Null, err, CancellationToken.None);

            Assert.Equal(2, code);
            Assert.Contains("needs a secret salt", err.ToString(), StringComparison.Ordinal);
            Assert.False(File.Exists(output));
        }
        finally
        {
            RestoreSaltEnvironment(saved);
        }
    }

    [Fact]
    public async Task Sanitize_SaltFile_IsUsed()
    {
        var input = WriteCallCorpus("in.jsonl");
        var output = Path.Combine(_dir, "out.jsonl");
        var saltFile = Path.Combine(_dir, "salt.txt");
        await File.WriteAllTextAsync(saltFile, "my-very-long-secret-salt\n");
        var saved = ClearSaltEnvironment();
        try
        {
            var code = await Cli.RunAsync(["sanitize", input, output, "--salt-file", saltFile], TextWriter.Null, TextWriter.Null, CancellationToken.None);

            Assert.Equal(0, code);
            var entries = CorpusFile.ReadFile(output);
            var expected = new Sanitizer(new SanitizerOptions { Salt = "my-very-long-secret-salt" }).MapId(777);
            Assert.Equal(expected, entries[0].Body["chat_id"]!.GetValue<long>());
        }
        finally
        {
            RestoreSaltEnvironment(saved);
        }
    }

    [Fact]
    public async Task Sanitize_EnvironmentSalt_IsUsed()
    {
        var input = WriteCallCorpus("in.jsonl");
        var output = Path.Combine(_dir, "out.jsonl");
        var saved = ClearSaltEnvironment();
        try
        {
            Environment.SetEnvironmentVariable("TG_REPLAY_SALT", "my-very-long-secret-salt");

            var code = await Cli.RunAsync(["sanitize", input, output], TextWriter.Null, TextWriter.Null, CancellationToken.None);

            Assert.Equal(0, code);
            var entries = CorpusFile.ReadFile(output);
            var expected = new Sanitizer(new SanitizerOptions { Salt = "my-very-long-secret-salt" }).MapId(777);
            Assert.Equal(expected, entries[0].Body["chat_id"]!.GetValue<long>());
        }
        finally
        {
            RestoreSaltEnvironment(saved);
        }
    }

    [Fact]
    public async Task Sanitize_ShortSalt_PrintsWarningButSucceeds()
    {
        var input = WriteCallCorpus("in.jsonl");
        var output = Path.Combine(_dir, "out.jsonl");
        var stdout = new StringWriter();

        var code = await Cli.RunAsync(["sanitize", input, output, "--salt", "s"], stdout, TextWriter.Null, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("warning: salt is shorter", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sanitize_MalformedInput_KeepsExistingOutput()
    {
        var input = Path.Combine(_dir, "in.jsonl");
        var output = Path.Combine(_dir, "out.jsonl");
        await File.WriteAllTextAsync(input, "{not json\n");
        await File.WriteAllTextAsync(output, "KEEP");
        var err = new StringWriter();

        var code = await Cli.RunAsync(["sanitize", input, output, "--salt", "my-very-long-secret-salt"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Equal("KEEP", await File.ReadAllTextAsync(output));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp-*"));
    }

    [Fact]
    public async Task Sanitize_SameInputAndOutput_ReturnsUsageError()
    {
        var input = WriteCallCorpus("in.jsonl");
        var err = new StringWriter();

        var code = await Cli.RunAsync(["sanitize", input, input, "--salt", "my-very-long-secret-salt"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.StartsWith("error:", err.ToString(), StringComparison.Ordinal);
        Assert.Contains("must be different", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_CorpusWithoutUpdates_IsUsageError()
    {
        var input = WriteCallCorpus("calls.jsonl");
        var err = new StringWriter();

        var code = await Cli.RunAsync(["run", input, "--settle", "0"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("no update entries", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_SaveAndExpectNamingSameExistingFile_IsUsageError_AndFileIsKept()
    {
        var corpus = Path.Combine(_dir, "corpus.jsonl");
        CorpusFile.WriteFile(corpus, [TestData.Update(1, "hi")]);
        var golden = Path.Combine(_dir, "golden.jsonl");
        await File.WriteAllTextAsync(golden, "KEEP");
        var err = new StringWriter();

        var code = await Cli.RunAsync(["run", corpus, "--settle", "0", "--save", golden, "--expect", golden], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("--overwrite-expected", err.ToString(), StringComparison.Ordinal);
        Assert.Equal("KEEP", await File.ReadAllTextAsync(golden));
    }

    [Fact]
    public async Task Run_SaveAfterRateLimitChaos_OmitsRejectedCalls()
    {
        var corpus = Path.Combine(_dir, "corpus.jsonl");
        CorpusFile.WriteFile(corpus, [TestData.Update(1, "a"), TestData.Update(2, "b"), TestData.Update(3, "c")]);
        var saved = Path.Combine(_dir, "saved.jsonl");
        var port = FreePort();
        using var cts = new CancellationTokenSource();
        var bot = RunSendOnlyBotAsync(new Uri($"http://127.0.0.1:{port}/bot123456:TEST-TOKEN/"), cts.Token);

        // Every 2nd call is rejected with 429; the bot retries, so three sendMessage calls succeed.
        var code = await Cli.RunAsync(
            ["run", corpus, "--settle", "0", "--api-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--chaos-429", "2", "--save", saved],
            TextWriter.Null, TextWriter.Null, CancellationToken.None);
        await cts.CancelAsync();
        await bot;

        Assert.Equal(0, code);
        var entries = CorpusFile.ReadFile(saved);
        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.NotEqual(429, e.Response?["error_code"]?.GetValue<int>()));
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Long-polls getUpdates and answers each update with sendMessage, retrying on 429, until cancelled.</summary>
    private static async Task RunSendOnlyBotAsync(Uri baseUri, CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        long offset = 0;
        try
        {
            while (true)
            {
                string response;
                try
                {
                    response = await client.GetStringAsync(new Uri(baseUri, $"getUpdates?timeout=1&offset={offset}"), cancellationToken);
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(20, cancellationToken); // API not listening yet
                    continue;
                }

                foreach (var update in JsonNode.Parse(response)!["result"]!.AsArray())
                {
                    offset = update!["update_id"]!.GetValue<long>() + 1;
                    while (true)
                    {
                        using var content = new StringContent(new JsonObject { ["chat_id"] = 42, ["text"] = "ok" }.ToJsonString(), Encoding.UTF8, "application/json");
                        using var sent = await client.PostAsync(new Uri(baseUri, "sendMessage"), content, cancellationToken);
                        if (sent.StatusCode != (HttpStatusCode)429)
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private string WriteCallCorpus(string name)
    {
        var path = Path.Combine(_dir, name);
        CorpusFile.WriteFile(path, [TestData.Call("sendMessage", new JsonObject { ["chat_id"] = 777, ["text"] = "ok" })]);
        return path;
    }

    private static string? ClearSaltEnvironment()
    {
        var saved = Environment.GetEnvironmentVariable("TG_REPLAY_SALT");
        Environment.SetEnvironmentVariable("TG_REPLAY_SALT", null);
        return saved;
    }

    private static void RestoreSaltEnvironment(string? saved) =>
        Environment.SetEnvironmentVariable("TG_REPLAY_SALT", saved);
}
