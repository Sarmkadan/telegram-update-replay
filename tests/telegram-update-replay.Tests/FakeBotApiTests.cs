using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class FakeBotApiTests
{
    [Fact]
    public async Task Json_Form_And_Query_Requests_AreNormalisedToTheSameArguments()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();

        using var json = new StringContent("""{"chat_id":42,"text":"a","reply_markup":{"inline_keyboard":[]}}""", Encoding.UTF8, "application/json");
        (await client.PostAsync(api.MethodUri("sendMessage"), json)).EnsureSuccessStatusCode();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["chat_id"] = "42", ["text"] = "a", ["reply_markup"] = """{"inline_keyboard":[]}""" });
        (await client.PostAsync(api.MethodUri("sendMessage"), form)).EnsureSuccessStatusCode();
        (await client.GetAsync(new Uri(api.MethodUri("sendMessage") + "?chat_id=42&text=a&reply_markup=%7B%22inline_keyboard%22%3A%5B%5D%7D"))).EnsureSuccessStatusCode();

        var calls = api.Calls;
        Assert.Equal(3, calls.Count);
        Assert.True(JsonNode.DeepEquals(calls[0].Body, calls[1].Body));
        Assert.True(JsonNode.DeepEquals(calls[0].Body, calls[2].Body));
        Assert.Equal(3, calls[2].Response["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task WrongToken_Returns401_AndIsNotRecorded()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();

        var response = await client.GetAsync(new Uri(api.BaseAddress, "./bot999:WRONG/getMe"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task RateLimitedCall_SetsRetryAfterHeader()
    {
        await using var api = await FakeBotApi.StartAsync();
        api.Simulator.FailNextWithRateLimit(3);
        using var client = new HttpClient();

        var limited = await client.GetAsync(api.MethodUri("getMe"));
        var ok = await client.GetAsync(api.MethodUri("getMe"));

        Assert.Equal((HttpStatusCode)429, limited.StatusCode);
        Assert.Equal("3", limited.Headers.GetValues("Retry-After").Single());
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task MultipartUpload_IsRecordedWithoutBytes()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var content = new MultipartFormDataContent
        {
            { new StringContent("42"), "chat_id" },
            { new ByteArrayContent([1, 2, 3, 4]), "document", "report.pdf" },
        };

        var response = await client.PostAsync(api.MethodUri("sendDocument"), content);

        response.EnsureSuccessStatusCode();
        var body = Assert.Single(api.Calls).Body;
        Assert.Equal("report.pdf", body["document"]!["upload"]!.GetValue<string>());
        Assert.Equal(4, body["document"]!["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task MalformedJson_Returns400()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var content = new StringContent("{oops", Encoding.UTF8, "application/json");

        var response = await client.PostAsync(api.MethodUri("sendMessage"), content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task MalformedMultipart_Returns400Json()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var content = new StringContent("garbage", Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data") { Parameters = { new NameValueHeaderValue("boundary", "x") } };

        var response = await client.PostAsync(api.MethodUri("sendDocument"), content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.False(body["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ThrowingCustomHandler_Returns500Json_AndServerKeepsWorking()
    {
        await using var api = await FakeBotApi.StartAsync();
        api.Simulator.SetHandler("getMe", _ => throw new InvalidOperationException("boom"));
        using var client = new HttpClient();

        var failed = await client.GetAsync(api.MethodUri("getMe"));
        var failedBody = JsonNode.Parse(await failed.Content.ReadAsStringAsync())!;
        using var json = new StringContent("""{"chat_id":42,"text":"after"}""", Encoding.UTF8, "application/json");
        var ok = await client.PostAsync(api.MethodUri("sendMessage"), json);

        Assert.Equal((HttpStatusCode)500, failed.StatusCode);
        Assert.Contains("boom", failedBody["description"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task UploadOverLimit_Returns413Json()
    {
        await using var api = await FakeBotApi.StartAsync(new FakeBotApiOptions { MaxUploadBytes = 1024 });
        using var client = new HttpClient();
        using var content = new MultipartFormDataContent
        {
            { new StringContent("42"), "chat_id" },
            { new ByteArrayContent(new byte[2 * 1024 * 1024]), "document", "big.bin" },
        };

        var response = await client.PostAsync(api.MethodUri("sendDocument"), content);

        Assert.Equal((HttpStatusCode)413, response.StatusCode);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(413, body["error_code"]!.GetValue<int>());
        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task UploadUnderDefaultLimit_Succeeds()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var content = new MultipartFormDataContent
        {
            { new StringContent("42"), "chat_id" },
            { new ByteArrayContent(new byte[35 * 1024 * 1024]), "document", "video.mp4" },
        };

        var response = await client.PostAsync(api.MethodUri("sendDocument"), content);

        response.EnsureSuccessStatusCode();
        var body = Assert.Single(api.Calls).Body;
        Assert.Equal(35L * 1024 * 1024, body["document"]!["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task AbortedLongPoll_DoesNotBreakServer()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(api.MethodUri("getUpdates") + "?timeout=30", cts.Token));
        var ok = await client.GetAsync(api.MethodUri("getMe"));

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task DisposeAsync_Twice_DoesNotThrow()
    {
        var api = await FakeBotApi.StartAsync();

        await api.DisposeAsync();
        var second = await Record.ExceptionAsync(() => api.DisposeAsync().AsTask());

        Assert.Null(second);
    }

    [Fact]
    public async Task Dispose_ReleasesPort()
    {
        var api = await FakeBotApi.StartAsync(new FakeBotApiOptions { Port = 0 });
        var port = api.BaseAddress.Port;

        await api.DisposeAsync();

        Assert.True(await CanBindWithinAsync(port, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task StartAsync_PortInUse_ThrowsIOException_WithPortInMessage()
    {
        using var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var ex = await Assert.ThrowsAnyAsync<IOException>(() => FakeBotApi.StartAsync(new FakeBotApiOptions { Port = port }));

        Assert.Contains(port.ToString(CultureInfo.InvariantCulture), ex.Message);
    }

    [Fact]
    public async Task StartAsync_CancelledToken_Throws_AndDoesNotLeakPort()
    {
        var port = FreePort();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FakeBotApi.StartAsync(new FakeBotApiOptions { Port = port }, cts.Token));

        Assert.True(await CanBindWithinAsync(port, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task TwoInstances_UseDifferentPorts_AndSeparateState()
    {
        await using var first = await FakeBotApi.StartAsync();
        await using var second = await FakeBotApi.StartAsync();
        using var client = new HttpClient();

        Assert.NotEqual(first.BaseAddress.Port, second.BaseAddress.Port);
        using var json = new StringContent("""{"chat_id":42,"text":"only first"}""", Encoding.UTF8, "application/json");
        (await client.PostAsync(first.MethodUri("sendMessage"), json)).EnsureSuccessStatusCode();
        (await client.GetAsync(second.MethodUri("getMe"))).EnsureSuccessStatusCode();

        Assert.Equal("sendMessage", Assert.Single(first.Calls).Method);
        Assert.Equal("getMe", Assert.Single(second.Calls).Method);
    }

    [Fact]
    public async Task LongPoll_ClientDisconnect_ReleasesWaiter()
    {
        await using var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        using var cts = new CancellationTokenSource();
        var poll = client.GetAsync(api.MethodUri("getUpdates") + "?timeout=30", cts.Token);
        Assert.True(await WaitUntilAsync(() => api.Simulator.ActivePolls == 1, TimeSpan.FromSeconds(5)));

        await Task.Delay(100);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll);
        Assert.True(await WaitUntilAsync(() => api.Simulator.ActivePolls == 0, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task LongPoll_TimeoutParameter_IsCappedByMaxLongPollWait()
    {
        await using var api = await FakeBotApi.StartAsync(new FakeBotApiOptions { MaxLongPollWait = TimeSpan.FromMilliseconds(200) });
        using var client = new HttpClient();
        var watch = Stopwatch.StartNew();

        var response = await client.GetAsync(api.MethodUri("getUpdates") + "?timeout=30");

        watch.Stop();
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Empty(body["result"]!.AsArray());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"long poll took {watch.Elapsed}");
    }

    [Fact]
    public async Task DisposeDuringLongPoll_CompletesPromptly()
    {
        var api = await FakeBotApi.StartAsync();
        using var client = new HttpClient();
        _ = client.GetAsync(api.MethodUri("getUpdates") + "?timeout=30");
        Assert.True(await WaitUntilAsync(() => api.Simulator.ActivePolls == 1, TimeSpan.FromSeconds(5)));
        var watch = Stopwatch.StartNew();

        var dispose = api.DisposeAsync().AsTask();
        var finished = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5)));

        watch.Stop();
        Assert.True(finished == dispose, "DisposeAsync did not finish within 5 s while a long poll was open");
        await dispose;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"dispose took {watch.Elapsed}");
    }

    [Fact]
    public async Task MethodUri_ComposesBotTokenPath()
    {
        await using var api = await FakeBotApi.StartAsync(new FakeBotApiOptions { Token = "999:ABC" });

        Assert.Equal(api.BaseAddress.AbsoluteUri + "bot999:ABC/getMe", api.MethodUri("getMe").AbsoluteUri);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(10);
        }

        return true;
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

    private static async Task<bool> CanBindWithinAsync(int port, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!TryBind(port))
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(50);
        }

        return true;
    }

    private static bool TryBind(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            listener.Stop();
        }
    }
}
