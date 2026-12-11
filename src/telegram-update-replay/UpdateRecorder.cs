using System.IO.Pipelines;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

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

    /// <summary>
    /// Gets or sets how long the bot may take to accept a forwarded update and send its response. Expiry answers
    /// Telegram with 504 Gateway Timeout. Default is 30 seconds.
    /// </summary>
    public TimeSpan ForwardTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the largest outgoing Bot API request body, in bytes, that is buffered and parsed in full.
    /// Larger bodies are forwarded as they arrive; only query arguments, non-file form fields, and file names and
    /// sizes are recorded. Zero streams every non-empty body. Default is 1 MiB.
    /// </summary>
    public int MaxRecordedBodyBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Gets or sets whether bot tokens and <c>secret_token</c> values are replaced by <see cref="SecretRedactor"/>
    /// in the corpus. Applied only when the writer has no <see cref="CorpusWriter.Transform"/> of its own. Forwarded
    /// requests and responses are never changed.
    /// </summary>
    public bool RedactSecrets { get; set; } = true;
}

/// <summary>
/// Recording proxy. Mount it as terminal middleware: POSTs to <c>/bot&lt;digits&gt;:&lt;secret&gt;/&lt;method&gt;</c> are the bot's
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
    private readonly object _recentUpdatesLock = new();
    private readonly Queue<(long UpdateId, DateTimeOffset Arrived)> _recentUpdates = new();

    /// <summary>Creates a recorder.</summary>
    public UpdateRecorder(UpdateRecorderOptions options, CorpusWriter writer, HttpClient client)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        if (options.RedactSecrets)
        {
            writer.Transform ??= SecretRedactor.Redact;
        }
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

        var arrived = _options.TimeProvider.GetUtcNow();
        var entry = CorpusEntry.ForUpdate(update, arrived);
        if (TryClaimUpdateId(entry.UpdateId, arrived))
        {
            _writer.Append(entry);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, _options.ForwardTo) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType ?? "application/json");
        CopyRequestHeaders(context.Request, request);

        using var forwardCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        forwardCts.CancelAfter(_options.ForwardTimeout);

        HttpResponseMessage? response = null;
        byte[] body;
        try
        {
            response = await _client.SendAsync(request, forwardCts.Token).ConfigureAwait(false);
            body = await response.Content.ReadAsByteArrayAsync(forwardCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            response?.Dispose();
            return;
        }
        catch (TaskCanceledException)
        {
            response?.Dispose();
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            return;
        }
        catch (HttpRequestException)
        {
            response?.Dispose();
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        using (response)
        {
            if (response.IsSuccessStatusCode && IsJsonResponse(response) && TryParseInlineCall(body) is { } inline)
            {
                _writer.Append(CorpusEntry.ForCall(inline.Method, inline.Args, arrived));
            }

            await WriteResponseAsync(context, response, body).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Returns false when <paramref name="updateId"/> was already recorded within the last 60 seconds, which means
    /// Telegram is retrying that update. Otherwise remembers the id as recorded at <paramref name="arrived"/> and
    /// returns true. Keeps at most 1000 recent ids. Updates without an <c>update_id</c> are always recorded.
    /// </summary>
    private bool TryClaimUpdateId(long? updateId, DateTimeOffset arrived)
    {
        if (updateId is not { } id)
        {
            return true;
        }

        var window = TimeSpan.FromSeconds(60);
        lock (_recentUpdatesLock)
        {
            while (_recentUpdates.Count > 0 && arrived - _recentUpdates.Peek().Arrived > window)
            {
                _recentUpdates.Dequeue();
            }

            if (_recentUpdates.Any(r => r.UpdateId == id && arrived - r.Arrived <= window))
            {
                return false;
            }

            if (_recentUpdates.Count >= 1000)
            {
                _recentUpdates.Dequeue();
            }

            _recentUpdates.Enqueue((id, arrived));
            return true;
        }
    }

    private async Task ProxyApiCallAsync(HttpContext context, string token, string method)
    {
        var prefix = await ReadPrefixAsync(context.Request.Body, _options.MaxRecordedBodyBytes, context.RequestAborted).ConfigureAwait(false);
        var target = new Uri(_options.ApiUpstream, "./bot" + token + "/" + method + context.Request.QueryString.Value);
        if (prefix.Complete)
        {
            await ProxyBufferedCallAsync(context, target, method, prefix).ConfigureAwait(false);
        }
        else
        {
            await ProxyStreamedCallAsync(context, target, method, prefix).ConfigureAwait(false);
        }
    }

    private async Task ProxyBufferedCallAsync(HttpContext context, Uri target, string method, BodyPrefix body)
    {
        context.Request.Body = new MemoryStream(body.Buffer, 0, body.Length, writable: false);
        JsonObject args;
        try
        {
            args = await BotRequestParser.ParseAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            args = new JsonObject();
        }

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (body.Length > 0)
        {
            request.Content = new ByteArrayContent(body.Buffer, 0, body.Length);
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

        await RecordCallAndRespondAsync(context, method, args, response).ConfigureAwait(false);
    }

    private async Task ProxyStreamedCallAsync(HttpContext context, Uri target, string method, BodyPrefix body)
    {
        // The upstream reads the body through a tee: every byte goes to the Bot API unchanged and, via the pipe,
        // to the parser, which runs concurrently and keeps only the fields and file metadata.
        var pipe = new Pipe();
        var parsing = ParseStreamedArgsAsync(context.Request, pipe.Reader, context.RequestAborted);
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target)
        {
            Content = new StreamContent(new TeeStream(body.Buffer.AsMemory(0, body.Length), context.Request.Body, pipe.Writer)),
        };
        if (context.Request.ContentLength is { } length)
        {
            request.Content.Headers.ContentLength = length;
        }

        if (context.Request.ContentType is { } contentType)
        {
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        HttpResponseMessage? response = null;
        string? proxyError = null;
        try
        {
            response = await _client.SendAsync(request, context.RequestAborted).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            proxyError = ex.Message;
        }
        finally
        {
            // Signals end-of-body to the parser on every path, so it can never wait forever.
            pipe.Writer.Complete();
        }

        var args = await parsing.ConfigureAwait(false);
        if (response is null)
        {
            _writer.Append(CorpusEntry.ForCall(method, args, _options.TimeProvider.GetUtcNow(), new JsonObject { ["proxy_error"] = proxyError }));
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        await RecordCallAndRespondAsync(context, method, args, response).ConfigureAwait(false);
    }

    private async Task RecordCallAndRespondAsync(HttpContext context, string method, JsonObject args, HttpResponseMessage response)
    {
        using (response)
        {
            var body = await response.Content.ReadAsByteArrayAsync(context.RequestAborted).ConfigureAwait(false);
            var parsed = IsJsonResponse(response) ? ParseJson(body) : null;
            _writer.Append(CorpusEntry.ForCall(method, args, _options.TimeProvider.GetUtcNow(), parsed));
            await WriteResponseAsync(context, response, body).ConfigureAwait(false);
        }
    }

    /// <summary>Reads up to <paramref name="limit"/> bytes plus one more, stopping early at end of body.</summary>
    private static async Task<BodyPrefix> ReadPrefixAsync(Stream body, int limit, CancellationToken cancellationToken)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (buffer.Length <= limit)
        {
            var read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return new BodyPrefix(buffer.GetBuffer(), (int)buffer.Length, Complete: true);
            }

            buffer.Write(chunk, 0, read);
        }

        return new BodyPrefix(buffer.GetBuffer(), (int)buffer.Length, Complete: false);
    }

    /// <summary>
    /// Reads query arguments and, from a streamed body, multipart or urlencoded fields in one pass.
    /// File parts record only their name and size. Malformed input stops parsing and keeps what was read so far.
    /// </summary>
    private static async Task<JsonObject> ParseStreamedArgsAsync(HttpRequest request, PipeReader reader, CancellationToken cancellationToken)
    {
        var args = new JsonObject();
        foreach (var (key, values) in request.Query)
        {
            args[key] = BotRequestParser.ConvertScalar(values.ToString());
        }

        try
        {
            var contentType = request.ContentType ?? string.Empty;
            if (contentType.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                await ReadMultipartArgsAsync(contentType, reader.AsStream(leaveOpen: true), args, cancellationToken).ConfigureAwait(false);
            }
            else if (contentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            {
                var form = await new FormPipeReader(reader).ReadFormAsync(cancellationToken).ConfigureAwait(false);
                foreach (var (key, values) in form)
                {
                    args[key] = BotRequestParser.ConvertScalar(values.ToString());
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException)
        {
            // Malformed or truncated form: keep the arguments read so far.
        }
        finally
        {
            reader.Complete();
        }

        return args;
    }

    private static async Task ReadMultipartArgsAsync(string contentType, Stream stream, JsonObject args, CancellationToken cancellationToken)
    {
        var boundary = HeaderUtilities.RemoveQuotes(MediaTypeHeaderValue.Parse(contentType).Boundary).ToString();
        var multipart = new MultipartReader(boundary, stream);
        for (var section = await multipart.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false);
             section is not null;
             section = await multipart.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
                || !disposition.Name.HasValue)
            {
                continue;
            }

            var name = HeaderUtilities.RemoveQuotes(disposition.Name).ToString();
            if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
            {
                var fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).ToString();
                args[name] = new JsonObject
                {
                    ["upload"] = fileName,
                    ["size"] = await DrainAsync(section.Body, cancellationToken).ConfigureAwait(false),
                };
            }
            else
            {
                using var text = new StreamReader(section.Body, leaveOpen: true);
                args[name] = BotRequestParser.ConvertScalar(await text.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
            }
        }
    }

    private static async Task<long> DrainAsync(Stream body, CancellationToken cancellationToken)
    {
        var chunk = new byte[8192];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
        }

        return total;
    }

    private static bool IsJsonResponse(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType is { } mediaType
        && (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    private static JsonNode? ParseJson(byte[] body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return null;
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

    [GeneratedRegex(@"^/bot(?<token>\d+:[A-Za-z0-9_-]+)/(?<method>[A-Za-z]+)$")]
    private static partial Regex ApiPath();

    /// <summary>The first bytes of a request body; <see cref="Complete"/> means they are the whole body.</summary>
    private readonly record struct BodyPrefix(byte[] Buffer, int Length, bool Complete);

    /// <summary>Read-only stream that replays a buffered prefix, then reads the source, copying every byte to a pipe.</summary>
    private sealed class TeeStream(ReadOnlyMemory<byte> prefix, Stream source, PipeWriter tap) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use ReadAsync.");

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read;
            if (!prefix.IsEmpty)
            {
                read = Math.Min(buffer.Length, prefix.Length);
                prefix[..read].CopyTo(buffer);
                prefix = prefix[read..];
            }
            else
            {
                read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }

            if (read > 0)
            {
                // A completed reader makes this a no-op, so the upstream keeps reading even after the parser stops.
                await tap.WriteAsync(buffer[..read], cancellationToken).ConfigureAwait(false);
            }

            return read;
        }
    }
}
