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
    public void Constructor_ZeroOrNegativeWebhookTimeout_ThrowsNamedArgument()
    {
        foreach (var timeout in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1) })
        {
            var options = WebhookOptions();
            options.WebhookTimeout = timeout;

            var ex = Assert.Throws<ArgumentOutOfRangeException>(() => new ReplaySession(new BotApiSimulator(), options, new StaticHandler(System.Net.HttpStatusCode.OK)));
            Assert.Equal("WebhookTimeout", ex.ParamName);
        }
    }

    [Fact]
    public async Task InfiniteWebhookTimeout_IsAccepted()
    {
        using var bot = new StaticHandler(System.Net.HttpStatusCode.OK);
        var options = WebhookOptions();
        options.WebhookTimeout = Timeout.InfiniteTimeSpan;

        var result = await new ReplaySession(new BotApiSimulator(), options, bot).RunAsync([TestData.Update(1, "a")]);

        Assert.Equal(0, result.FailedDeliveries);
    }

    [Fact]
    public void Constructor_NegativeDrainOrSettleTime_ThrowsNamedArgument()
    {
        var drain = WebhookOptions();
        drain.DrainTimeout = TimeSpan.FromSeconds(-1);
        Assert.Equal("DrainTimeout", Assert.Throws<ArgumentOutOfRangeException>(() => new ReplaySession(new BotApiSimulator(), drain, new StaticHandler(System.Net.HttpStatusCode.OK))).ParamName);

        var settle = WebhookOptions();
        settle.SettleTime = TimeSpan.FromSeconds(-1);
        Assert.Equal("SettleTime", Assert.Throws<ArgumentOutOfRangeException>(() => new ReplaySession(new BotApiSimulator(), settle, new StaticHandler(System.Net.HttpStatusCode.OK))).ParamName);
    }

    [Fact]
    public async Task Redirect_IsReportedAsFailure_WithLocation()
    {
        // Injected handlers are used as-is; the no-redirect policy applies only to the default client (see the Kestrel test).
        using var bot = new DelegateHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("https://x/bot") } });

        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        var failed = Assert.Single(result.Deliveries);
        Assert.Equal(301, failed.StatusCode);
        Assert.Contains("redirect to https://x/bot", failed.Error);
    }

    [Fact]
    public async Task Non2xx_ErrorContainsStatusAndBody()
    {
        using var bot = new DelegateHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { Content = new StringContent("Not Found\nno such route") });

        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        Assert.Equal("HTTP 404: Not Found no such route", Assert.Single(result.Deliveries).Error);
    }

    [Fact]
    public async Task DefaultClient_DoesNotFollowRedirect_ReportsFailure()
    {
        // A loopback app whose /hook redirects POST to /bot, which answers 200 to GET. A client that follows
        // the 301 as GET would report success; the session must report the redirect as a failure.
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapPost("/hook", () => Results.Redirect("/bot", permanent: true));
        app.MapGet("/bot", () => Results.Ok());
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var options = new ReplayOptions { WebhookUrl = new Uri(address + "/hook"), SettleTime = TimeSpan.Zero };

        var result = await new ReplaySession(new BotApiSimulator(), options).RunAsync([TestData.Update(1, "a")]);

        var failed = Assert.Single(result.Deliveries);
        Assert.Equal(301, failed.StatusCode);
        Assert.Contains("redirect to /bot", failed.Error);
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

    [Fact]
    public async Task LongPoll_DuplicateAfterConfirmation_IsDeliveredAndReplayDrains()
    {
        var replay = new ReplayOptions { Mode = DeliveryMode.LongPoll, SettleTime = TimeSpan.Zero, DrainTimeout = TimeSpan.FromSeconds(10) };
        replay.Chaos.DuplicateRate = 1;
        await using var api = await FakeBotApi.StartAsync();
        using var cts = new CancellationTokenSource();
        var loop = RunPollingBotAsync(api, cts.Token);

        var result = await new ReplaySession(api.Simulator, replay).RunAsync([TestData.Update(1, "a"), TestData.Update(2, "b")]);
        await cts.CancelAsync();
        await loop;

        Assert.True(result.Drained);
        Assert.Equal(0, result.DroppedUpdates);
        var sent = result.Calls.Select(c => c.Body["text"]!.GetValue<string>()).Order().ToList();
        Assert.Equal(["echo: a", "echo: a", "echo: b", "echo: b"], sent);
    }

    [Fact]
    public async Task LongPoll_ReorderedPair_BothReachBot()
    {
        var replay = new ReplayOptions { Mode = DeliveryMode.LongPoll, SettleTime = TimeSpan.Zero, DrainTimeout = TimeSpan.FromSeconds(10) };
        replay.Chaos.ReorderRate = 1;
        await using var api = await FakeBotApi.StartAsync();
        using var cts = new CancellationTokenSource();
        var loop = RunPollingBotAsync(api, cts.Token);

        var result = await new ReplaySession(api.Simulator, replay).RunAsync([TestData.Update(1, "a"), TestData.Update(2, "b")]);
        await cts.CancelAsync();
        await loop;

        Assert.True(result.Drained);
        Assert.Equal(0, result.DroppedUpdates);
        Assert.Equal(["echo: b", "echo: a"], result.Calls.Select(c => c.Body["text"]!.GetValue<string>()));
    }

    [Fact]
    public async Task LongPoll_UpdateConfirmedUnseen_IsReportedAsDropped_AndNotDrained()
    {
        // The delay hook runs before the second delivery; the "bot" confirms offset 2 there, so update 1 is
        // removed before anyone received it.
        var sim = new BotApiSimulator();
        var replay = new ReplayOptions { Mode = DeliveryMode.LongPoll, Speed = 1, SettleTime = TimeSpan.Zero, DrainTimeout = TimeSpan.FromMilliseconds(100) };
        Func<TimeSpan, CancellationToken, Task> confirmUnseen = async (_, cancellationToken) =>
            await sim.HandleAsync("getUpdates", new JsonObject { ["offset"] = 2 }, cancellationToken);

        var result = await new ReplaySession(sim, replay, null, confirmUnseen).RunAsync([TestData.Update(1, "a", 0), TestData.Update(2, "b", 3)]);

        Assert.Equal(1, result.DroppedUpdates);
        Assert.False(result.Drained);
    }

    [Fact]
    public async Task Webhook_Timeout_IsReportedAndRunContinues()
    {
        var options = WebhookOptions();
        options.WebhookTimeout = TimeSpan.FromMilliseconds(100);
        var requests = 0;
        using var bot = new LambdaHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });
        var started = DateTime.UtcNow;

        var result = await new ReplaySession(new BotApiSimulator(), options, bot).RunAsync([TestData.Update(1, "a"), TestData.Update(2, "b")]);

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
        Assert.Equal(0, result.Deliveries[0].StatusCode);
        Assert.StartsWith("timeout:", result.Deliveries[0].Error);
        Assert.Equal(200, result.Deliveries[1].StatusCode);
        Assert.Equal(1, result.FailedDeliveries);
    }

    [Fact]
    public async Task Webhook_TransportError_IsReportedWithMessage()
    {
        using var bot = new LambdaHandler((_, _) => throw new HttpRequestException("connection refused"));

        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        var failed = Assert.Single(result.Deliveries);
        Assert.Equal(0, failed.StatusCode);
        Assert.Contains("connection refused", failed.Error);
    }

    [Fact]
    public async Task Webhook_CallerCancellation_Propagates()
    {
        using var bot = new LambdaHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")], cts.Token));
    }

    [Fact]
    public async Task Webhook_NonJsonBody_RecordsNoCall()
    {
        using var bot = new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("OK") }));

        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        Assert.Empty(result.Calls);
        Assert.Equal(0, result.FailedDeliveries);
    }

    [Fact]
    public async Task Webhook_InlineReplyOnErrorStatus_IsNotRecorded()
    {
        using var bot = new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("""{"method":"sendMessage","chat_id":42,"text":"x"}"""),
        }));

        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        Assert.Empty(result.Calls);
        Assert.Equal(1, result.FailedDeliveries);
    }

    [Fact]
    public async Task Webhook_InvalidInlineReply_IsRecordedAsFailedCall()
    {
        using var bot = new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"method":"sendMessage","text":"x"}"""),
        }));

        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        var call = Assert.Single(result.Calls);
        Assert.True(call.Inline);
        Assert.Equal(400, call.StatusCode);
        Assert.False(call.Succeeded);
    }

    [Fact]
    public async Task Webhook_InlineReply_IsNeverRateLimited()
    {
        var sim = new BotApiSimulator(new FakeBotApiOptions { RateLimitEveryN = 1 });
        using var bot = new LambdaHandler((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("""{"method":"sendMessage","chat_id":42,"text":"x"}"""),
        }));

        var result = await new ReplaySession(sim, WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        var call = Assert.Single(result.Calls);
        Assert.True(call.Inline);
        Assert.Equal(200, call.StatusCode);
    }

    [Fact]
    public async Task Run_ExcludesCallsMadeBeforeTheSession()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var bot = new EchoBotHandler(api);
        api.Simulator.Handle("getMe", []);

        var result = await new ReplaySession(api.Simulator, WebhookOptions(), bot).RunAsync([TestData.Update(1, "a")]);

        Assert.Equal(2, api.Simulator.Calls.Count);
        var call = Assert.Single(result.Calls);
        Assert.Equal("sendMessage", call.Method);
    }

    [Fact]
    public async Task Run_UpdatesWithoutUpdateId_GetSequentialIds()
    {
        var bodies = new List<JsonObject>();
        using var bot = new LambdaHandler(async (request, ct) =>
        {
            bodies.Add(JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject());
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });
        var bare = new JsonObject { ["message"] = TestData.TextUpdate(0, 42, "b")["message"]!.DeepClone() };
        var corpus = new[] { TestData.Update(10, "a"), CorpusEntry.ForUpdate(bare, DateTimeOffset.UnixEpoch) };

        await new ReplaySession(new BotApiSimulator(), WebhookOptions(), bot).RunAsync(corpus);

        Assert.Equal(2, bodies.Count);
        Assert.Equal(11, bodies[1]["update_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Run_EmptyCorpus_ReturnsEmptyResult()
    {
        var result = await new ReplaySession(new BotApiSimulator(), WebhookOptions(), new LambdaHandler((_, _) => throw new InvalidOperationException("unexpected POST")))
            .RunAsync([TestData.Call("sendMessage", [])]);

        Assert.Empty(result.Deliveries);
        Assert.Empty(result.Calls);
        Assert.True(result.Drained);
    }

    [Fact]
    public async Task LongPoll_NoBot_DrainTimeoutReportsNotDrained()
    {
        var replay = new ReplayOptions { Mode = DeliveryMode.LongPoll, SettleTime = TimeSpan.Zero, DrainTimeout = TimeSpan.FromMilliseconds(200) };

        var result = await new ReplaySession(new BotApiSimulator(), replay).RunAsync([TestData.Update(1, "a")]);

        Assert.False(result.Drained);
        var delivery = Assert.Single(result.Deliveries);
        Assert.Equal(200, delivery.StatusCode);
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
                    // Telegram's rule: confirm the highest id seen, not the last one, since batches can be out of order.
                    offset = Math.Max(offset, update!["update_id"]!.GetValue<long>() + 1);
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

    private sealed class LambdaHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            f(request, cancellationToken);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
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
