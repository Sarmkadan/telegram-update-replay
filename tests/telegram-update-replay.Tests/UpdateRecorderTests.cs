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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var secret = request.Headers.TryGetValues("X-Telegram-Bot-Api-Secret-Token", out var v) ? v.Single() : null;
            Requests.Add((request.RequestUri!, body, secret));
            return respond(request);
        }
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
}
