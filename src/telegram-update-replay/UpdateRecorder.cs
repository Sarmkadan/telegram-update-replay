using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace TelegramUpdateReplay;

/// <summary>Configures <see cref="UpdateRecorder"/>.</summary>
public sealed class UpdateRecorderOptions
{
    /// <summary>Gets or sets the bot's webhook URL that incoming updates are forwarded to.</summary>
    public required Uri ForwardTo { get; set; }

    /// <summary>Gets or sets the real Bot API root that outgoing calls are forwarded to.</summary>
    public Uri ApiUpstream { get; set; } = new("https://api.telegram.org/");

    /// <summary>Gets or sets the clock used for timestamps.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}

/// <summary>
/// Recording proxy. Mount it as terminal middleware: POSTs to <c>/bot{token}/{method}</c> are the bot's
/// outgoing Bot API calls and are forwarded to <see cref="UpdateRecorderOptions.ApiUpstream"/>; any other POST
/// is an incoming update from Telegram and is forwarded to <see cref="UpdateRecorderOptions.ForwardTo"/>.
/// Both directions are appended to a <see cref="CorpusWriter"/>. Bot tokens are never written to the corpus.
/// </summary>
public sealed partial class UpdateRecorder
{
    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Transfer-Encoding", "Content-Length", "Keep-Alive", "Upgrade", "Content-Type",
    };

    private readonly UpdateRecorderOptions _options;
    private readonly CorpusWriter _writer;
    private readonly HttpClient _client;

    /// <summary>Creates a recorder.</summary>
    public UpdateRecorder(UpdateRecorderOptions options, CorpusWriter writer, HttpClient client)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    /// <summary>Handles one proxied request.</summary>
    public async Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var match = ApiPath().Match(context.Request.Path.Value ?? string.Empty);
        if (match.Success)
        {
            await ProxyApiCallAsync(context, match.Groups["token"].Value, match.Groups["method"].Value).ConfigureAwait(false);
        }
        else if (HttpMethods.IsPost(context.Request.Method))
        {
            await ProxyUpdateAsync(context).ConfigureAwait(false);
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
        }
    }

    private async Task ProxyUpdateAsync(HttpContext context)
    {
        var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        var bytes = buffer.ToArray();

        JsonObject? update;
        try
        {
            update = JsonNode.Parse(bytes) as JsonObject;
        }
        catch (JsonException)
        {
            update = null;
        }

        if (update is null)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        _writer.Append(CorpusEntry.ForUpdate(update, _options.TimeProvider.GetUtcNow()));

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.ForwardTo) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType ?? "application/json");
        CopyRequestHeaders(context.Request, request);

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (response)
        {
            var body = await response.Content.ReadAsByteArrayAsync(context.RequestAborted).ConfigureAwait(false);
            if (response.IsSuccessStatusCode && TryParseInlineCall(body) is { } inline)
            {
                _writer.Append(CorpusEntry.ForCall(inline.Method, inline.Args, _options.TimeProvider.GetUtcNow()));
            }

            await WriteResponseAsync(context, response, body).ConfigureAwait(false);
        }
    }

    private async Task ProxyApiCallAsync(HttpContext context, string token, string method)
    {
        context.Request.EnableBuffering();
        JsonObject args;
        try
        {
            args = await BotRequestParser.ParseAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            args = new JsonObject();
        }

        context.Request.Body.Position = 0;
        var raw = new MemoryStream();
        await context.Request.Body.CopyToAsync(raw, context.RequestAborted).ConfigureAwait(false);

        var target = new Uri(_options.ApiUpstream, "./bot" + token + "/" + method + context.Request.QueryString.Value);
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (raw.Length > 0)
        {
            request.Content = new ByteArrayContent(raw.ToArray());
            if (context.Request.ContentType is { } contentType)
            {
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
        }

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _writer.Append(CorpusEntry.ForCall(method, args, _options.TimeProvider.GetUtcNow(), new JsonObject { ["proxy_error"] = ex.Message }));
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (response)
        {
            var body = await response.Content.ReadAsByteArrayAsync(context.RequestAborted).ConfigureAwait(false);
            JsonNode? parsed;
            try
            {
                parsed = body.Length > 0 ? JsonNode.Parse(body) : null;
            }
            catch (JsonException)
            {
                parsed = null;
            }

            _writer.Append(CorpusEntry.ForCall(method, args, _options.TimeProvider.GetUtcNow(), parsed));
            await WriteResponseAsync(context, response, body).ConfigureAwait(false);
        }
    }

    private static (string Method, JsonObject Args)? TryParseInlineCall(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(body) is JsonObject obj && obj["method"] is JsonValue v && v.TryGetValue<string>(out var method))
            {
                obj.Remove("method");
                return (method, obj);
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static void CopyRequestHeaders(HttpRequest source, HttpRequestMessage target)
    {
        foreach (var (name, values) in source.Headers)
        {
            if (!HopByHopHeaders.Contains(name))
            {
                target.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
        }
    }

    private static async Task WriteResponseAsync(HttpContext context, HttpResponseMessage response, byte[] body)
    {
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType is { } contentType)
        {
            context.Response.ContentType = contentType.ToString();
        }

        if (body.Length > 0)
        {
            await context.Response.Body.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    [GeneratedRegex(@"^/bot(?<token>[^/]+)/(?<method>[A-Za-z]+)$")]
    private static partial Regex ApiPath();
}
