namespace TelegramUpdateReplay;

/// <summary>
/// Configures <see cref="FakeBotApi"/> and <see cref="BotApiSimulator"/>.
/// </summary>
public sealed class FakeBotApiOptions
{
    /// <summary>Gets or sets the bot token accepted in <c>/bot{token}/{method}</c>. Other tokens get 401.</summary>
    public string Token { get; set; } = "123456:TEST-TOKEN";

    /// <summary>Gets or sets the loopback port; 0 picks a free port.</summary>
    public int Port { get; set; }

    /// <summary>Gets or sets the bot's user id returned by <c>getMe</c>.</summary>
    public long BotId { get; set; } = 123456;

    /// <summary>Gets or sets the bot's username returned by <c>getMe</c>.</summary>
    public string BotUsername { get; set; } = "replay_test_bot";

    /// <summary>Gets or sets the bot's display name.</summary>
    public string BotFirstName { get; set; } = "Replay Bot";

    /// <summary>Gets or sets N so that every N-th call is rejected with 429; 0 disables throttling.</summary>
    public int RateLimitEveryN { get; set; }

    /// <summary>Gets or sets the <c>retry_after</c> value sent with injected 429 responses.</summary>
    public int RetryAfterSeconds { get; set; } = 1;

    /// <summary>Gets or sets the upper bound for <c>getUpdates</c> long-poll waits, whatever the client asks.</summary>
    public TimeSpan MaxLongPollWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets or sets the largest upload in bytes; bigger requests get 413. The server reads 1 MiB more to allow for multipart framing. Defaults to 50 MiB, the Bot API upload limit.</summary>
    public long MaxUploadBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>Gets or sets the clock used for message dates and call timestamps.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}
