using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TelegramUpdateReplay;

/// <summary>How updates reach the bot during replay.</summary>
public enum DeliveryMode
{
    /// <summary>POST each update to the bot's webhook URL.</summary>
    Webhook,

    /// <summary>Queue updates in the fake API for the bot's <c>getUpdates</c> loop.</summary>
    LongPoll,
}

/// <summary>Configures a <see cref="ReplaySession"/>.</summary>
public sealed class ReplayOptions
{
    /// <summary>Gets or sets the delivery mode.</summary>
    public DeliveryMode Mode { get; set; } = DeliveryMode.Webhook;

    /// <summary>Gets or sets the bot webhook URL (webhook mode).</summary>
    public Uri? WebhookUrl { get; set; }

    /// <summary>Gets or sets the value of the <c>X-Telegram-Bot-Api-Secret-Token</c> header, if the bot checks it.</summary>
    public string? SecretToken { get; set; }

    /// <summary>Gets or sets replay speed: 1 keeps recorded gaps, larger compresses, 0 sends back to back.</summary>
    public double Speed { get; set; }

    /// <summary>Gets or sets the cap for a single gap between updates.</summary>
    public TimeSpan MaxGap { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets or sets how long to keep collecting calls after the last delivery.</summary>
    public TimeSpan SettleTime { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets or sets how long to wait for the bot to drain the long-poll queue.</summary>
    public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the timeout of one webhook POST. Must be greater than zero or <see cref="Timeout.InfiniteTimeSpan"/> (webhook mode).</summary>
    public TimeSpan WebhookTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the chaos settings. 429 injection is applied by configuring the fake API (see <see cref="ReplaySession"/>).</summary>
    public ChaosOptions Chaos { get; } = new();
}

/// <summary>Result of one delivery.</summary>
/// <param name="Delivery">The planned delivery.</param>
/// <param name="StatusCode">Webhook HTTP status, 200 for long-poll queueing, 0 when the request failed.</param>
/// <param name="Error">Transport error message, if any.</param>
public sealed record DeliveryResult(PlannedDelivery Delivery, int StatusCode, string? Error);

/// <summary>Outcome of a replay.</summary>
/// <param name="Deliveries">Per-delivery outcomes in send order.</param>
/// <param name="Calls">Calls the bot made, including inline webhook replies.</param>
/// <param name="Drained">False when long-poll mode timed out before the bot confirmed all updates, or when any update was dropped.</param>
/// <param name="DroppedUpdates">Updates the bot confirmed without ever receiving during this replay (see <see cref="BotApiSimulator.DroppedUpdates"/>).</param>
public sealed record ReplayResult(IReadOnlyList<DeliveryResult> Deliveries, IReadOnlyList<RecordedCall> Calls, bool Drained, int DroppedUpdates = 0)
{
    /// <summary>Gets the number of webhook deliveries that did not return 2xx.</summary>
    public int FailedDeliveries => Deliveries.Count(d => d.StatusCode is < 200 or > 299);
}

/// <summary>
/// Replays the updates of a corpus to a bot and collects the calls it makes against a <see cref="BotApiSimulator"/>.
/// The bot must be configured to use the fake API's base address. Rate-limit chaos is enabled on the simulator
/// by <see cref="FakeBotApiOptions.RateLimitEveryN"/>; use <see cref="CreateApiOptions"/> to derive it.
/// </summary>
public sealed class ReplaySession
{
    private readonly BotApiSimulator _simulator;
    private readonly ReplayOptions _options;
    private readonly HttpMessageHandler? _handler;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>Creates a session.</summary>
    /// <param name="simulator">The simulator the bot talks to (usually <see cref="FakeBotApi.Simulator"/>).</param>
    /// <param name="options">Replay options.</param>
    /// <param name="webhookHandler">Optional HTTP handler for webhook POSTs (tests can host the bot in-process).</param>
    /// <param name="delay">Optional delay function, replaceable in tests.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A timing option is out of range; the exception's <c>ParamName</c> is the name of the <see cref="ReplayOptions"/> property.
    /// </exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2208", Justification = "ParamName intentionally names the ReplayOptions property, not a constructor parameter.")]
    public ReplaySession(BotApiSimulator simulator, ReplayOptions options, HttpMessageHandler? webhookHandler = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _handler = webhookHandler;
        _delay = delay ?? Task.Delay;
        if (_options.Mode == DeliveryMode.Webhook && _options.WebhookUrl is null)
        {
            throw new ArgumentException("Webhook mode requires WebhookUrl.", nameof(options));
        }

        if (_options.Mode == DeliveryMode.Webhook && _options.WebhookTimeout != Timeout.InfiniteTimeSpan && _options.WebhookTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ReplayOptions.WebhookTimeout), _options.WebhookTimeout, "WebhookTimeout must be greater than zero or Timeout.InfiniteTimeSpan.");
        }

        if (_options.DrainTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ReplayOptions.DrainTimeout), _options.DrainTimeout, "DrainTimeout must not be negative.");
        }

        if (_options.SettleTime < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ReplayOptions.SettleTime), _options.SettleTime, "SettleTime must not be negative.");
        }
    }

    /// <summary>Builds fake API options carrying the rate-limit chaos of <paramref name="replay"/>.</summary>
    public static FakeBotApiOptions CreateApiOptions(ReplayOptions replay, FakeBotApiOptions? baseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(replay);
        var options = baseOptions ?? new FakeBotApiOptions();
        options.RateLimitEveryN = replay.Chaos.RateLimitEveryN;
        options.RetryAfterSeconds = replay.Chaos.RetryAfterSeconds;
        return options;
    }

    /// <summary>Replays the update entries of <paramref name="corpus"/>; call entries are ignored.</summary>
    public async Task<ReplayResult> RunAsync(IEnumerable<CorpusEntry> corpus, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        var updates = DeliveryPlanner.AssignUpdateIds(corpus.Where(e => e.Kind == EntryKind.Update));
        var plan = DeliveryPlanner.Plan(updates, _options.Speed, _options.MaxGap, _options.Chaos);
        var startSequence = _simulator.Calls.Count;
        var startDropped = _simulator.DroppedUpdates;
        var results = new List<DeliveryResult>(plan.Count);
        var drained = true;

        // The default client does not follow redirects: a 301/302/303 would be re-issued as GET and could pass as 200.
        using var client = _handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(1) })
            : new HttpClient(_handler, disposeHandler: false);
        client.Timeout = _options.WebhookTimeout;

        foreach (var delivery in plan)
        {
            if (delivery.Delay > TimeSpan.Zero)
            {
                await _delay(delivery.Delay, cancellationToken).ConfigureAwait(false);
            }

            if (_options.Mode == DeliveryMode.LongPoll)
            {
                _simulator.EnqueueUpdate(delivery.Entry.Body);
                results.Add(new DeliveryResult(delivery, 200, null));
            }
            else
            {
                _simulator.ObserveUpdate(delivery.Entry.Body);
                results.Add(await PostAsync(client, delivery, cancellationToken).ConfigureAwait(false));
            }
        }

        if (_options.Mode == DeliveryMode.LongPoll)
        {
            var deadline = DateTime.UtcNow + _options.DrainTimeout;
            while (_simulator.PendingUpdates > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }

            drained = _simulator.PendingUpdates == 0;
        }

        if (_options.SettleTime > TimeSpan.Zero)
        {
            await _delay(_options.SettleTime, cancellationToken).ConfigureAwait(false);
        }

        var dropped = _simulator.DroppedUpdates - startDropped;
        if (dropped > 0)
        {
            drained = false;
        }

        var calls = _simulator.Calls.Skip(startSequence).ToArray();
        return new ReplayResult(results, calls, drained, dropped);
    }

    private async Task<DeliveryResult> PostAsync(HttpClient client, PlannedDelivery delivery, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _options.WebhookUrl)
        {
            Content = new StringContent(delivery.Entry.Body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json")),
        };
        if (_options.SecretToken is not null)
        {
            request.Headers.Add("X-Telegram-Bot-Api-Secret-Token", _options.SecretToken);
        }

        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                RecordInlineReply(text);
                return new DeliveryResult(delivery, code, null);
            }

            var error = code is >= 300 and <= 399
                ? $"redirect to {response.Headers.Location}; webhook URL must be the final URL"
                : $"HTTP {code}: {SingleLine(text)}";
            return new DeliveryResult(delivery, code, error);
        }
        catch (HttpRequestException ex)
        {
            return new DeliveryResult(delivery, 0, ex.Message);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new DeliveryResult(delivery, 0, "timeout: " + ex.Message);
        }
    }

    private static string SingleLine(string text)
    {
        var line = string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return line.Length <= 200 ? line : line[..200];
    }

    private void RecordInlineReply(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject reply && reply["method"] is JsonValue methodValue
                && methodValue.TryGetValue<string>(out var method))
            {
                reply.Remove("method");
                _simulator.Handle(method, reply, inline: true);
            }
        }
        catch (JsonException)
        {
            // Non-JSON webhook bodies are legal and carry no call.
        }
    }
}
