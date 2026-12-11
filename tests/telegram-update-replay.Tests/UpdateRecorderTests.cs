using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class UpdateRecorderTests
{
    private sealed class FakeUpstream(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, string Body, string? Secret)> Requests { get; } = [];

        public byte[] LastBody { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var raw = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            LastBody = raw;
            var body = Encoding.UTF8.GetString(raw);
            var secret = request.Headers.TryGetValues("X-Telegram-Bot-Api-Secret-Token", out var v) ? v.Single() : null;
            Requests.Add((request.RequestUri!, body, secret));
            return respond(request);
        }
    }

    private sealed class HangingUpstream : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StatelessUpstream(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static DefaultHttpContext Context(string method, string path, string body, string contentType = "application/json")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.ContentType = contentType;
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ResponseText(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body).ReadToEnd();
    }

    [Fact]
    public async Task IncomingUpdate_IsRecordedAndForwarded_InlineReplyRecordedAsCall()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"method":"sendMessage","chat_id":42,"text":"hi"}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/bot") }, writer, client);
        var context = Context("POST", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());
        context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = "abc";

        await recorder.HandleAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Contains("sendMessage", ResponseText(context), StringComparison.Ordinal);
        var forwarded = Assert.Single(upstream.Requests);
        Assert.Equal("http://localhost:5000/bot", forwarded.Uri.ToString());
        Assert.Equal("abc", forwarded.Secret);
        var entries = CorpusFile.Read(new StringReader(sink.ToString()));
        Assert.Equal([EntryKind.Update, EntryKind.Call], entries.Select(e => e.Kind));
        Assert.Equal("hi", entries[1].Body["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task OutgoingApiCall_IsForwardedUpstream_AndRecordedWithoutToken()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":5}}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot111:SECRET/sendMessage", "chat_id=42&text=yo", "application/x-www-form-urlencoded");

        await recorder.HandleAsync(context);

        Assert.Equal("http://api.invalid/bot111:SECRET/sendMessage", Assert.Single(upstream.Requests).Uri.ToString());
        Assert.Equal("chat_id=42&text=yo", upstream.Requests[0].Body);
        Assert.Contains("message_id", ResponseText(context), StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", sink.ToString(), StringComparison.Ordinal);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("sendMessage", call.Method);
        Assert.Equal(42, call.Body["chat_id"]!.GetValue<long>());
        Assert.Equal(5, call.Response!["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task SetWebhook_SecretsAreRedactedInCorpus_ButForwardedIntact()
    {
        const string body = """{"url":"https://ex.org/hook/123456:AAHk3jf8sdfJKHsdf87sdfhjk234sdfsdf9","secret_token":"s3cr3t"}""";
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":true}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot111:SECRET/setWebhook", body);

        await recorder.HandleAsync(context);

        Assert.Equal(body, Assert.Single(upstream.Requests).Body);
        Assert.DoesNotContain("s3cr3t", sink.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("AAHk3jf8", sink.ToString(), StringComparison.Ordinal);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("https://ex.org/hook/<redacted-token>", call.Body["url"]!.GetValue<string>());
        Assert.Equal("<redacted>", call.Body["secret_token"]!.GetValue<string>());
    }

    [Fact]
    public async Task RedactSecretsFalse_RecordsVerbatim()
    {
        const string body = """{"url":"https://ex.org/hook/123456:AAHk3jf8sdfJKHsdf87sdfhjk234sdfsdf9","secret_token":"s3cr3t"}""";
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":true}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/"), RedactSecrets = false };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot111:SECRET/setWebhook", body);

        await recorder.HandleAsync(context);

        Assert.Contains("s3cr3t", sink.ToString(), StringComparison.Ordinal);
        Assert.Contains("AAHk3jf8", sink.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidUpdateBody_Returns400_AndRecordsNothing()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", "not json");

        await recorder.HandleAsync(context);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal(0, writer.Count);
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task UnreachableBot_Returns502_ButUpdateIsStillRecorded()
    {
        using var upstream = new FakeUpstream(_ => throw new HttpRequestException("refused"));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", TestData.TextUpdate(1, 42, "x").ToJsonString());

        await recorder.HandleAsync(context);

        Assert.Equal(502, context.Response.StatusCode);
        Assert.Equal(1, writer.Count);
    }

    [Fact]
    public async Task ForwardTimeout_Returns504_AndRecordsUpdateOnce()
    {
        var upstream = new HangingUpstream();
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ForwardTimeout = TimeSpan.FromMilliseconds(100) };
        var recorder = new UpdateRecorder(options, writer, client);
        var update = TestData.TextUpdate(1, 42, "hello").ToJsonString();

        var first = Context("POST", "/", update);
        await recorder.HandleAsync(first);
        var retry = Context("POST", "/", update);
        await recorder.HandleAsync(retry);

        Assert.Equal(504, first.Response.StatusCode);
        Assert.Equal(504, retry.Response.StatusCode);
        Assert.Equal(2, upstream.Requests);
        var entry = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal(EntryKind.Update, entry.Kind);
    }

    [Fact]
    public async Task AbortedRequest_DoesNotThrow()
    {
        var upstream = new HangingUpstream();
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());
        using var aborted = new CancellationTokenSource();
        context.RequestAborted = aborted.Token;
        aborted.CancelAfter(TimeSpan.FromMilliseconds(50));

        await recorder.HandleAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(1, upstream.Requests);
        Assert.Equal(1, writer.Count);
    }

    [Fact]
    public async Task InlineReply_UsesArrivalTimestamp()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddSeconds(1_700_000_000));
        using var upstream = new FakeUpstream(_ =>
        {
            time.Advance(TimeSpan.FromSeconds(5));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"method":"sendMessage","chat_id":42,"text":"hi"}""", Encoding.UTF8, "application/json"),
            };
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), TimeProvider = time }, writer, client);
        var context = Context("POST", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());

        await recorder.HandleAsync(context);

        var entries = CorpusFile.Read(new StringReader(sink.ToString())).ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddSeconds(1_700_000_000), entries[0].Timestamp);
        Assert.Equal(entries[0].Timestamp, entries[1].Timestamp);
    }

    [Fact]
    public async Task LargeMultipartUpload_IsForwardedByteForByte_AndRecordedAsMetadataOnly()
    {
        var file = new byte[5 * 1024 * 1024];
        new Random(7).NextBytes(file);
        const string boundary = "----tg-replay-test";
        var body = MultipartBody(boundary, file);
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":9}}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/bot111:SECRET/sendDocument";
        context.Request.ContentType = "multipart/form-data; boundary=" + boundary;
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        context.Response.Body = new MemoryStream();

        await recorder.HandleAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal(body, upstream.LastBody);
        var line = Assert.Single(sink.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.True(Encoding.UTF8.GetByteCount(line) < 10 * 1024);
        Assert.DoesNotContain("SECRET", line, StringComparison.Ordinal);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("sendDocument", call.Method);
        Assert.Equal(42, call.Body["chat_id"]!.GetValue<long>());
        Assert.Equal("big upload", call.Body["caption"]!.GetValue<string>());
        Assert.Equal("big.bin", call.Body["document"]!["upload"]!.GetValue<string>());
        Assert.Equal(file.Length, call.Body["document"]!["size"]!.GetValue<long>());
        Assert.Equal(9, call.Response!["result"]!["message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task NonJsonUpstreamResponse_IsForwardedButNotParsed()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>maintenance</html>", Encoding.UTF8, "text/html"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot111:SECRET/getMe", string.Empty, "application/x-www-form-urlencoded");

        await recorder.HandleAsync(context);

        Assert.Equal("<html>maintenance</html>", ResponseText(context));
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("getMe", call.Method);
        Assert.Null(call.Response);
    }

    [Theory]
    [InlineData("/bothook/telegram")]
    [InlineData("/bots/main")]
    [InlineData("/botapi/update")]
    public async Task WebhookPathStartingWithBot_IsTreatedAsUpdate(string path)
    {
        var forwardTo = new Uri("http://localhost:5000/bot");
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = forwardTo, ApiUpstream = new Uri("http://api.invalid/") }, writer, client);
        var context = Context("POST", path, TestData.TextUpdate(1, 42, "hello").ToJsonString());

        await recorder.HandleAsync(context);

        Assert.Equal(forwardTo, Assert.Single(upstream.Requests).Uri);
        var entry = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal(EntryKind.Update, entry.Kind);
    }

    [Fact]
    public async Task ApiPathWithRealTokenShape_IsProxiedUpstream()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"id":111}}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot111:SECRET/getMe", string.Empty, "application/x-www-form-urlencoded");

        await recorder.HandleAsync(context);

        Assert.Equal("http://api.invalid/bot111:SECRET/getMe", Assert.Single(upstream.Requests).Uri.ToString());
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("getMe", call.Method);
    }

    [Fact]
    public async Task TokenWithQueryCharacters_IsNotProxiedAsApiCall()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") }, writer, client);
        // The path as ASP.NET exposes it after URL-decoding "/bot1:a%3Fx=1/getMe".
        var context = Context("GET", "/bot1:a?x=1/getMe", string.Empty);

        await recorder.HandleAsync(context);

        Assert.Equal(404, context.Response.StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task NonPostNonApiPath_Returns404_NothingRecorded()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("PUT", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());

        await recorder.HandleAsync(context);

        Assert.Equal(404, context.Response.StatusCode);
        Assert.Empty(upstream.Requests);
        Assert.Equal(0, writer.Count);
        Assert.Empty(sink.ToString());
    }

    [Fact]
    public async Task GetOnWebhookPath_Returns404()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/telegram/webhook") }, writer, client);
        var context = Context("GET", "/telegram/webhook", string.Empty);

        await recorder.HandleAsync(context);

        Assert.Equal(404, context.Response.StatusCode);
        Assert.Empty(upstream.Requests);
        Assert.Equal(0, writer.Count);
    }

    [Fact]
    public async Task InvalidJsonUpdate_Returns400_NothingForwarded()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", "{\"update_id\":");

        await recorder.HandleAsync(context);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.Empty(upstream.Requests);
        Assert.Equal(0, writer.Count);
    }

    [Fact]
    public async Task JsonArrayUpdate_Returns400()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", "[" + TestData.TextUpdate(1, 42, "hello").ToJsonString() + "]");

        await recorder.HandleAsync(context);

        Assert.Equal(400, context.Response.StatusCode);
        Assert.Empty(upstream.Requests);
        Assert.Equal(0, writer.Count);
        Assert.Empty(sink.ToString());
    }

    [Fact]
    public async Task BotDown_Returns502_UpdateStillRecordedOnce()
    {
        using var upstream = new FakeUpstream(_ => throw new HttpRequestException("refused"));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var update = TestData.TextUpdate(1, 42, "hello").ToJsonString();

        // Telegram retries the same update while the bot is down.
        var first = Context("POST", "/", update);
        await recorder.HandleAsync(first);
        var retry = Context("POST", "/", update);
        await recorder.HandleAsync(retry);

        Assert.Equal(502, first.Response.StatusCode);
        Assert.Equal(502, retry.Response.StatusCode);
        Assert.Equal(2, upstream.Requests.Count);
        var entry = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal(EntryKind.Update, entry.Kind);
        Assert.Equal(1, writer.Count);
    }

    [Fact]
    public async Task SecretTokenHeader_IsForwardedToBot()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());
        context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = "s3cr3t-value";

        await recorder.HandleAsync(context);

        Assert.Equal("s3cr3t-value", Assert.Single(upstream.Requests).Secret);
        Assert.DoesNotContain("s3cr3t-value", sink.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HopByHopHeaders_AreNotForwarded()
    {
        var sent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long? sentContentLength = null;
        using var upstream = new FakeUpstream(r =>
        {
            foreach (var header in r.Headers)
            {
                sent[header.Key] = string.Join(",", header.Value);
            }

            sentContentLength = r.Content?.Headers.ContentLength;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var update = TestData.TextUpdate(1, 42, "hello").ToJsonString();
        var context = Context("POST", "/", update);
        context.Request.Headers["Host"] = "public.example";
        context.Request.Headers["Connection"] = "keep-alive";
        context.Request.Headers["Transfer-Encoding"] = "chunked";
        context.Request.Headers["Content-Length"] = "999";
        context.Request.Headers["X-Trace-Id"] = "trace-1";

        await recorder.HandleAsync(context);

        Assert.False(sent.ContainsKey("Host"));
        Assert.False(sent.ContainsKey("Connection"));
        Assert.False(sent.ContainsKey("Transfer-Encoding"));
        Assert.False(sent.ContainsKey("Content-Length"));
        Assert.Equal("trace-1", sent["X-Trace-Id"]);
        Assert.Equal((long)Encoding.UTF8.GetByteCount(update), sentContentLength);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "ok")]
    [InlineData(HttpStatusCode.InternalServerError, "boom")]
    public async Task BotStatusAndBody_AreReturnedToTelegram(HttpStatusCode status, string text)
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(text, Encoding.UTF8, "text/plain"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);
        var context = Context("POST", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());

        await recorder.HandleAsync(context);

        Assert.Equal((int)status, context.Response.StatusCode);
        Assert.Equal(text, ResponseText(context));
        Assert.StartsWith("text/plain", context.Response.ContentType, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiCall_QueryStringIsForwarded()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("https://upstream/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot123:ABC/getChat", string.Empty, "application/x-www-form-urlencoded");
        context.Request.QueryString = new QueryString("?chat_id=5");

        await recorder.HandleAsync(context);

        Assert.Equal("https://upstream/bot123:ABC/getChat?chat_id=5", Assert.Single(upstream.Requests).Uri.ToString());
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("getChat", call.Method);
        Assert.Equal(5, call.Body["chat_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task ApiCall_UrlencodedBody_RecordedAsNormalisedArgs()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot123:ABC/sendMessage", "chat_id=5&text=hi", "application/x-www-form-urlencoded");

        await recorder.HandleAsync(context);

        Assert.Equal("chat_id=5&text=hi", Assert.Single(upstream.Requests).Body);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("sendMessage", call.Method);
        Assert.Equal(2, call.Body.Count);
        Assert.Equal(5, call.Body["chat_id"]!.GetValue<long>());
        Assert.Equal("hi", call.Body["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ApiCall_Multipart_RecordsUploadNameAndSize()
    {
        var file = "abc"u8.ToArray();
        const string boundary = "----tg-replay-small";
        var body = MultipartBody(boundary, file);
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/bot123:ABC/sendDocument";
        context.Request.ContentType = "multipart/form-data; boundary=" + boundary;
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;
        context.Response.Body = new MemoryStream();

        await recorder.HandleAsync(context);

        Assert.Equal(body, upstream.LastBody);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("sendDocument", call.Method);
        Assert.Equal("big.bin", call.Body["document"]!["upload"]!.GetValue<string>());
        Assert.Equal(file.Length, call.Body["document"]!["size"]!.GetValue<long>());
    }

    [Fact]
    public async Task ApiCall_UpstreamDown_RecordsProxyError_Returns502()
    {
        using var upstream = new FakeUpstream(_ => throw new HttpRequestException("connection refused"));
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot123:ABC/getMe", string.Empty, "application/x-www-form-urlencoded");

        await recorder.HandleAsync(context);

        Assert.Equal(502, context.Response.StatusCode);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Equal("getMe", call.Method);
        Assert.Equal("connection refused", call.Response!["proxy_error"]!.GetValue<string>());
    }

    [Fact]
    public async Task ApiCall_NonJsonUpstreamBody_RecordsNoResponse_ButForwardsBody()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>maintenance</html>", Encoding.UTF8, "text/html"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var context = Context("POST", "/bot123:ABC/getMe", string.Empty, "application/x-www-form-urlencoded");

        await recorder.HandleAsync(context);

        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("<html>maintenance</html>", ResponseText(context));
        Assert.StartsWith("text/html", context.Response.ContentType, StringComparison.Ordinal);
        var call = Assert.Single(CorpusFile.Read(new StringReader(sink.ToString())));
        Assert.Null(call.Response);
    }

    [Fact]
    public async Task Token_NeverAppearsInCorpusText()
    {
        using var upstream = new FakeUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true,"result":{"message_id":5}}""", Encoding.UTF8, "application/json"),
        });
        using var client = new HttpClient(upstream);
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var options = new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/"), ApiUpstream = new Uri("http://api.invalid/") };
        var recorder = new UpdateRecorder(options, writer, client);
        var update = Context("POST", "/", TestData.TextUpdate(1, 42, "hello").ToJsonString());
        var call = Context("POST", "/bot123:ABC/sendMessage", "chat_id=42&text=yo", "application/x-www-form-urlencoded");

        await recorder.HandleAsync(update);
        await recorder.HandleAsync(call);

        Assert.Equal(2, writer.Count);
        Assert.DoesNotContain("123:ABC", sink.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelUpdates_AllRecordedAsValidLines()
    {
        using var client = new HttpClient(new StatelessUpstream(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var sink = new StringWriter();
        using var writer = new CorpusWriter(sink);
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = new Uri("http://localhost:5000/") }, writer, client);

        var tasks = Enumerable.Range(1, 50)
            .Select(i => Task.Run(() => recorder.HandleAsync(Context("POST", "/", TestData.TextUpdate(i, 42, $"msg {i}").ToJsonString()))))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(50, writer.Count);
        var lines = sink.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(50, lines.Length);
        var entries = CorpusFile.Read(new StringReader(sink.ToString()));
        Assert.All(entries, e => Assert.Equal(EntryKind.Update, e.Kind));
        Assert.Equal(Enumerable.Range(1, 50).Select(i => (long)i), entries.Select(e => e.UpdateId!.Value).Order());
    }

    private static byte[] MultipartBody(string boundary, byte[] file)
    {
        var head = Encoding.UTF8.GetBytes(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"chat_id\"\r\n\r\n42\r\n" +
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"caption\"\r\n\r\nbig upload\r\n" +
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"document\"; filename=\"big.bin\"\r\n" +
            "Content-Type: application/octet-stream\r\n\r\n");
        var tail = Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n");
        return [.. head, .. file, .. tail];
    }
}
