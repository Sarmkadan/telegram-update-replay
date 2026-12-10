using System.Text;
using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class ReplaySessionTests
{
    private static readonly Uri Webhook = new("http://bot.invalid/hook");

    private static ReplayOptions WebhookOptions() => new() { WebhookUrl = Webhook, SettleTime = TimeSpan.Zero };

    [Fact]
    public async Task Webhook_EchoBot_CallsMatchGolden()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var bot = new EchoBotHandler(api);
        var corpus = new[] { TestData.Update(1, "a"), TestData.Update(2, "b"), TestData.Call("sendMessage", []) };

        var result = await new ReplaySession(api.Simulator, WebhookOptions(), bot).RunAsync(corpus);

        Assert.Equal(2, result.Deliveries.Count);
        Assert.Equal(0, result.FailedDeliveries);
        var golden = new[]
        {
            TestData.Call("sendMessage", new JsonObject { ["chat_id"] = 42, ["text"] = "echo: a" }),
            TestData.Call("sendMessage", new JsonObject { ["chat_id"] = 42, ["text"] = "echo: b" }),
        };
        Assert.True(GoldenDiff.Compare(golden, result.Calls).IsMatch, GoldenDiff.Format(GoldenDiff.Compare(golden, result.Calls)));
    }

    [Fact]
    public async Task Webhook_InlineReply_IsRecordedAsCall()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var bot = new EchoBotHandler(api, replyInline: true);

        var result = await new ReplaySession(api.Simulator, WebhookOptions(), bot).RunAsync([TestData.Update(1, "x")]);

        var call = Assert.Single(result.Calls);
        Assert.True(call.Inline);
        Assert.Equal("echo: x", call.Body["text"]!.GetValue<string>());
        Assert.False(call.Body.ContainsKey("method"));
    }

    [Fact]
    public async Task Webhook_DuplicateChaos_DeliversSameUpdateIdTwice()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var bot = new EchoBotHandler(api);
        var options = WebhookOptions();
        options.Chaos.DuplicateRate = 1;

        var result = await new ReplaySession(api.Simulator, options, bot).RunAsync([TestData.Update(5, "x")]);

        Assert.Equal(2, bot.Received);
        Assert.Equal([5L, 5L], result.Deliveries.Select(d => d.Delivery.Entry.UpdateId!.Value));
    }

    [Fact]
    public async Task Webhook_UsesInjectedDelays_ForRelativeTiming()
    {
        var sim = new BotApiSimulator();
        using var bot = new StaticHandler(System.Net.HttpStatusCode.OK);
        var delays = new List<TimeSpan>();
        var options = WebhookOptions();
        options.Speed = 1;

        await new ReplaySession(sim, options, bot, (d, _) => { delays.Add(d); return Task.CompletedTask; })
            .RunAsync([TestData.Update(1, "a", 0), TestData.Update(2, "b", 3)]);

        Assert.Equal([TimeSpan.FromSeconds(3)], delays);
    }

    [Fact]
    public async Task Webhook_ServerErrors_AreCountedAsFailedDeliveries_AndSecretHeaderIsSent()
    {
        using var bot = new StaticHandler(System.Net.HttpStatusCode.InternalServerError);
        var options = WebhookOptions();
        options.SecretToken = "s3cret";

        var result = await new ReplaySession(new BotApiSimulator(), options, bot).RunAsync([TestData.Update(1, "a")]);

        Assert.Equal(1, result.FailedDeliveries);
        Assert.Equal("s3cret", bot.LastSecret);
    }

    [Fact]
    public void Constructor_WebhookModeWithoutUrl_Throws()
    {
        Assert.Throws<ArgumentException>(() => new ReplaySession(new BotApiSimulator(), new ReplayOptions()));
    }

    [Fact]
    public async Task LongPoll_BotLoopConsumesAllUpdates_AndRetriesAfter429()
    {
        var replay = new ReplayOptions { Mode = DeliveryMode.LongPoll, SettleTime = TimeSpan.FromMilliseconds(100), DrainTimeout = TimeSpan.FromSeconds(10) };
        replay.Chaos.RateLimitEveryN = 2;
        replay.Chaos.RetryAfterSeconds = 0;
        await using var api = await FakeBotApi.StartAsync(ReplaySession.CreateApiOptions(replay));
        using var cts = new CancellationTokenSource();
        var loop = RunPollingBotAsync(api, cts.Token);

        var result = await new ReplaySession(api.Simulator, replay).RunAsync([TestData.Update(1, "a"), TestData.Update(2, "b"), TestData.Update(3, "c")]);
        await cts.CancelAsync();
        await loop;

        Assert.True(result.Drained);
        var sent = result.Calls.Where(c => c.Succeeded).Select(c => c.Body["text"]!.GetValue<string>()).ToList();
        Assert.Equal(["echo: a", "echo: b", "echo: c"], sent);
        Assert.Contains(result.Calls, c => c.RateLimited);
    }

    private static async Task RunPollingBotAsync(FakeBotApi api, CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        long offset = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var response = await client.GetStringAsync(new Uri(api.MethodUri("getUpdates") + $"?timeout=1&offset={offset}"), cancellationToken);
                foreach (var update in JsonNode.Parse(response)!["result"]!.AsArray())
                {
                    offset = update!["update_id"]!.GetValue<long>() + 1;
                    var body = new JsonObject { ["chat_id"] = 42, ["text"] = "echo: " + update["message"]!["text"] };
                    while (true)
                    {
                        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                        using var sent = await client.PostAsync(api.MethodUri("sendMessage"), content, cancellationToken);
                        if ((int)sent.StatusCode != 429)
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Test finished.
        }
    }

    private sealed class StaticHandler(System.Net.HttpStatusCode status) : HttpMessageHandler
    {
        public string? LastSecret { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastSecret = request.Headers.TryGetValues("X-Telegram-Bot-Api-Secret-Token", out var v) ? v.Single() : null;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
