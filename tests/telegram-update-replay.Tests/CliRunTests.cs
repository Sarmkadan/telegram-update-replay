using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramUpdateReplay;
using TgReplay;

namespace TelegramUpdateReplay.Tests;

/// <summary>End-to-end tests for <c>tg-replay run</c>, driven through <see cref="Cli.RunAsync"/> against an in-process bot.</summary>
public sealed class CliRunTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tg-replay-run-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Run_Save_WritesCallsAndReturns0()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));
        var saved = Path.Combine(_dir, "golden.jsonl");

        var (code, stdout, _) = await RunAsync(corpus, bot, "--save", saved);

        Assert.Equal(0, code);
        Assert.Contains("Delivered 2 update(s), 0 failed; bot made 2 call(s).", stdout, StringComparison.Ordinal);
        Assert.Contains("Saved calls to", stdout, StringComparison.Ordinal);
        var calls = CorpusFile.ReadFile(saved);
        Assert.Equal(2, calls.Count);
        Assert.Equal(["echo: a", "echo: b"], calls.Select(c => (string?)c.Body["text"]));
    }

    [Fact]
    public async Task Run_ExpectMatchingGolden_Returns0()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));
        var golden = Path.Combine(_dir, "golden.jsonl");
        Assert.Equal(0, (await RunAsync(corpus, bot, "--save", golden)).Code);

        var (code, stdout, _) = await RunAsync(corpus, bot, "--expect", golden);

        Assert.Equal(0, code);
        Assert.Contains("OK: 2 call(s) match the golden file.", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_ExpectChangedGolden_Returns1()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));
        var golden = Path.Combine(_dir, "golden.jsonl");
        Assert.Equal(0, (await RunAsync(corpus, bot, "--save", golden)).Code);
        RewriteFirstCallText(golden, "echo: X");

        var (code, stdout, _) = await RunAsync(corpus, bot, "--expect", golden);

        Assert.Equal(1, code);
        Assert.Contains("FAIL:", stdout, StringComparison.Ordinal);
        Assert.Contains("$.text", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_IgnoreField_MakesChangedGoldenPass()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));
        var golden = Path.Combine(_dir, "golden.jsonl");
        Assert.Equal(0, (await RunAsync(corpus, bot, "--save", golden)).Code);
        RewriteFirstCallText(golden, "echo: X");

        var (code, _, _) = await RunAsync(corpus, bot, "--expect", golden, "--ignore", "text");

        Assert.Equal(0, code);
    }

    [Fact]
    public async Task Run_Unordered_AcceptsReversedGolden()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));
        var golden = Path.Combine(_dir, "golden.jsonl");
        Assert.Equal(0, (await RunAsync(corpus, bot, "--save", golden)).Code);
        var reversed = CorpusFile.ReadFile(golden);
        reversed.Reverse();
        CorpusFile.WriteFile(golden, reversed);

        Assert.Equal(1, (await RunAsync(corpus, bot, "--expect", golden)).Code);
        Assert.Equal(0, (await RunAsync(corpus, bot, "--expect", golden, "--unordered")).Code);
    }

    [Fact]
    public async Task Run_WebhookReturns500_Returns1()
    {
        await using var bot = await StartBotAsync(_ => (500, "internal error"));
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));

        var (code, stdout, _) = await RunAsync(corpus, bot);

        Assert.Equal(1, code);
        Assert.Contains("2 failed", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_WebhookUnreachable_Returns1()
    {
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));

        var output = new StringWriter();

        var code = await Cli.RunAsync(
            ["run", corpus, "--webhook", "http://127.0.0.1:1/hook", "--api-port", "0", "--settle", "0"],
            output, new StringWriter(), CancellationToken.None);

        Assert.Equal(1, code);
        Assert.Contains("2 failed", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_MissingCorpusFile_Returns2()
    {
        var error = new StringWriter();

        var code = await Cli.RunAsync(
            ["run", Path.Combine(_dir, "missing.jsonl"), "--webhook", "http://127.0.0.1:1/hook", "--api-port", "0", "--settle", "0"],
            new StringWriter(), error, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.StartsWith("error:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_MissingGoldenFile_Returns2()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));
        var error = new StringWriter();

        var code = await Cli.RunAsync(
            ["run", corpus, "--webhook", bot.Url, "--api-port", "0", "--settle", "0", "--expect", Path.Combine(_dir, "missing.jsonl")],
            new StringWriter(), error, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.StartsWith("error:", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_SecretToken_IsSentToBot()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = WriteCorpus("corpus.jsonl", TestData.Update(1, "a"), TestData.Update(2, "b"));

        var (code, _, _) = await RunAsync(corpus, bot, "--secret-token", "s1");

        Assert.Equal(0, code);
        Assert.Equal(2, bot.SecretHeaders.Count);
        Assert.All(bot.SecretHeaders, value => Assert.Equal("s1", value));
    }

    [Fact]
    public async Task Run_CorpusWithoutUpdates_Returns2()
    {
        await using var bot = await StartBotAsync(Echo);
        var corpus = Path.Combine(_dir, "empty.jsonl");
        File.WriteAllText(corpus, "# no updates here\n");

        var (code, _, stderr) = await RunAsync(corpus, bot);

        Assert.Equal(2, code);
        Assert.Contains("corpus contains no update entries", stderr, StringComparison.Ordinal);
    }

    private string WriteCorpus(string name, params CorpusEntry[] entries)
    {
        var path = Path.Combine(_dir, name);
        CorpusFile.WriteFile(path, entries);
        return path;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string corpus, TestBot bot, params string[] extra)
    {
        var args = new List<string> { "run", corpus, "--webhook", bot.Url, "--api-port", "0", "--settle", "0" };
        args.AddRange(extra);
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await Cli.RunAsync(args.ToArray(), output, error, CancellationToken.None);
        return (code, output.ToString(), error.ToString());
    }

    private static (int Status, string? Body) Echo(JsonObject update)
    {
        var message = update["message"]!.AsObject();
        var reply = new JsonObject
        {
            ["method"] = "sendMessage",
            ["chat_id"] = message["chat"]!["id"]!.DeepClone(),
            ["text"] = "echo: " + message["text"]!.GetValue<string>(),
        };
        return (200, reply.ToJsonString());
    }

    private static void RewriteFirstCallText(string path, string text)
    {
        var entries = CorpusFile.ReadFile(path);
        var first = entries[0];
        var body = (JsonObject)first.Body.DeepClone();
        body["text"] = text;
        entries[0] = first.With(body, first.Response);
        CorpusFile.WriteFile(path, entries);
    }

    private static async Task<TestBot> StartBotAsync(Func<JsonObject, (int Status, string? Body)> respond)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var bot = new TestBot(app);
        app.MapPost("/hook", async context =>
        {
            bot.SecretHeaders.Add(context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString());
            var update = (JsonObject)(await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted))!;
            var (status, body) = respond(update);
            context.Response.StatusCode = status;
            if (body is not null)
            {
                await context.Response.WriteAsync(body, Encoding.UTF8, context.RequestAborted);
            }
        });
        await app.StartAsync().ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        bot.Url = address.TrimEnd('/') + "/hook";
        return bot;
    }

    /// <summary>An in-process webhook bot. Disposing it stops the Kestrel app.</summary>
    private sealed class TestBot(WebApplication app) : IAsyncDisposable
    {
        public string Url { get; set; } = string.Empty;

        public List<string> SecretHeaders { get; } = [];

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
