using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TelegramUpdateReplay;

/// <summary>
/// A loopback Kestrel server that speaks the Bot API at <c>{BaseAddress}bot{token}/{method}</c>, backed by
/// <see cref="BotApiSimulator"/>. Point a bot's API base URL at <see cref="BaseAddress"/> to capture its calls.
/// </summary>
public sealed class FakeBotApi : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private readonly WebApplication _app;

    private FakeBotApi(WebApplication app, BotApiSimulator simulator, FakeBotApiOptions options, Uri baseAddress)
    {
        _app = app;
        Simulator = simulator;
        Options = options;
        BaseAddress = baseAddress;
    }

    /// <summary>Gets the simulator holding state and recorded calls.</summary>
    public BotApiSimulator Simulator { get; }

    /// <summary>Gets the options the server was started with.</summary>
    public FakeBotApiOptions Options { get; }

    /// <summary>Gets the server root, for example <c>http://127.0.0.1:53211/</c>.</summary>
    public Uri BaseAddress { get; }

    /// <summary>Gets recorded calls (shortcut for <see cref="BotApiSimulator.Calls"/>).</summary>
    public IReadOnlyList<RecordedCall> Calls => Simulator.Calls;

    /// <summary>Gets the full URL of a method for the configured token.</summary>
    public Uri MethodUri(string method) => new(BaseAddress, "./bot" + Options.Token + "/" + method);

    /// <summary>Starts a server on a loopback port.</summary>
    public static async Task<FakeBotApi> StartAsync(FakeBotApiOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new FakeBotApiOptions();
        var simulator = new BotApiSimulator(options);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        var maxRequestBytes = options.MaxUploadBytes + 1024 * 1024;
        builder.Services.Configure<FormOptions>(form => form.MultipartBodyLengthLimit = maxRequestBytes);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, options.Port);
            k.Limits.MaxRequestBodySize = maxRequestBytes;
        });
        var app = builder.Build();
        app.Map("/bot{token}/{method}", ctx => HandleAsync(ctx, simulator, options));
        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Kestrel may already have bound the port before failing; release it so the next start can use it.
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new FakeBotApi(app, simulator, options, new Uri(address.TrimEnd('/') + "/"));
    }

    private static async Task HandleAsync(HttpContext context, BotApiSimulator simulator, FakeBotApiOptions options)
    {
        var token = context.Request.RouteValues["token"]?.ToString();
        var method = context.Request.RouteValues["method"]?.ToString() ?? string.Empty;
        if (!string.Equals(token, options.Token, StringComparison.Ordinal))
        {
            await WriteAsync(context, 401, new JsonObject { ["ok"] = false, ["error_code"] = 401, ["description"] = "Unauthorized" }).ConfigureAwait(false);
            return;
        }

        try
        {
            JsonObject args;
            try
            {
                args = await BotRequestParser.ParseAsync(context.Request, context.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                await WriteAsync(context, 400, new JsonObject { ["ok"] = false, ["error_code"] = 400, ["description"] = "Bad Request: can't parse JSON" }).ConfigureAwait(false);
                return;
            }

            var (status, response) = await simulator.HandleAsync(method, args, context.RequestAborted).ConfigureAwait(false);
            await WriteAsync(context, status, response).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The bot stopped waiting (for example a long-poll during shutdown); there is nobody left to answer.
        }
        catch (BadHttpRequestException ex)
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.StatusCode == 413 ? "Request Entity Too Large" : ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // Multipart framing errors surface as InvalidDataException or, for truncated bodies, IOException.
            await WriteErrorAsync(context, 400, "Bad Request: can't parse request body").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(context, 500, "Internal Server Error: " + ex.Message).ConfigureAwait(false);
        }
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string description)
    {
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        return WriteAsync(context, status, new JsonObject { ["ok"] = false, ["error_code"] = status, ["description"] = description });
    }

    private static Task WriteAsync(HttpContext context, int status, JsonNode body)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        if (status == 429 && body["parameters"]?["retry_after"] is { } retry)
        {
            context.Response.Headers.RetryAfter = retry.ToString();
        }

        return context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Graceful stop waits for in-flight requests, and a parked getUpdates long poll only ends at its own
        // timeout (up to MaxLongPollWait). Bound the wait so disposal cannot hang; when the token fires Kestrel
        // aborts the remaining connections, which releases the port.
        using var stopCts = new CancellationTokenSource(StopTimeout);
        try
        {
            await _app.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
        {
            // Stop was forced; continue to dispose.
        }

        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
