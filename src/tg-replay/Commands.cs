using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using TelegramUpdateReplay;

namespace TgReplay;

/// <summary>Implements the tg-replay commands.</summary>
internal static class Commands
{
    public const string Usage = """
        tg-replay - record, sanitise and replay Telegram Bot API traffic

        Usage:
          tg-replay record --listen :8443 --forward http://localhost:5000/bot [--out corpus.jsonl] [--api-upstream https://api.telegram.org]
          tg-replay sanitize in.jsonl out.jsonl [--salt SECRET] [--keep-id 123456] [--no-text-scrub]
          tg-replay run corpus.jsonl [--webhook URL | (long-poll by default)] [--expect expected.jsonl] [--save actual.jsonl]
                        [--api-port 8081] [--token 123456:TEST-TOKEN] [--speed 0] [--max-gap 5] [--settle 0.5]
                        [--secret-token VALUE] [--ignore field]... [--unordered]
                        [--chaos-duplicate 0.1] [--chaos-reorder 0.1] [--chaos-429 5] [--retry-after 1] [--seed 1]

        Exit codes: 0 success, 1 golden mismatch or delivery failure, 2 usage error.
        """;

    public static async Task<int> RecordAsync(CliArguments args, TextWriter output, CancellationToken cancellationToken)
    {
        var url = CliArguments.ParseListen(args.Require("listen"));
        var forward = ParseUri(args.Require("forward"), "forward");
        var upstream = ParseUri(args.Get("api-upstream") ?? "https://api.telegram.org/", "api-upstream");
        var outPath = args.Get("out") ?? "corpus.jsonl";

        using var writer = CorpusWriter.OpenFile(outPath);
        using var client = new HttpClient();
        var recorder = new UpdateRecorder(new UpdateRecorderOptions { ForwardTo = forward, ApiUpstream = upstream }, writer, client);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        await using var app = builder.Build();
        app.Run(recorder.HandleAsync);
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"Recording on {url}: updates -> {forward}, API calls -> {upstream}, writing {outPath}. Ctrl+C to stop.").ConfigureAwait(false);
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }

        await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await output.WriteLineAsync($"Recorded {writer.Count} entries.").ConfigureAwait(false);
        return 0;
    }

    public static int Sanitize(CliArguments args, TextWriter output)
    {
        if (args.Positionals.Count != 2)
        {
            throw new UsageException("sanitize needs <in.jsonl> <out.jsonl>.");
        }

        var options = new SanitizerOptions
        {
            Salt = args.Get("salt") ?? Environment.GetEnvironmentVariable("TG_REPLAY_SALT") ?? "tg-replay",
            ScrubText = !args.GetSwitch("no-text-scrub"),
        };
        foreach (var keep in args.GetAll("keep-id"))
        {
            options.PreservedIds.Add(long.TryParse(keep, System.Globalization.CultureInfo.InvariantCulture, out var id)
                ? id
                : throw new UsageException($"--keep-id expects an integer, got '{keep}'."));
        }

        var entries = CorpusFile.ReadFile(args.Positionals[0]);
        var sanitizer = new Sanitizer(options);
        CorpusFile.WriteFile(args.Positionals[1], sanitizer.SanitizeAll(entries));
        output.WriteLine($"Sanitised {entries.Count} entries -> {args.Positionals[1]}");
        return 0;
    }

    public static async Task<int> RunAsync(CliArguments args, TextWriter output, CancellationToken cancellationToken)
    {
        if (args.Positionals.Count != 1)
        {
            throw new UsageException("run needs exactly one corpus file.");
        }

        var replay = BuildReplayOptions(args);
        var corpus = CorpusFile.ReadFile(args.Positionals[0]);
        var apiOptions = ReplaySession.CreateApiOptions(replay, new FakeBotApiOptions
        {
            Port = args.GetInt("api-port", 8081),
            Token = args.Get("token") ?? "123456:TEST-TOKEN",
        });

        await using var api = await FakeBotApi.StartAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"Fake Bot API at {api.BaseAddress} (token {apiOptions.Token}); mode {replay.Mode}.").ConfigureAwait(false);
        var session = new ReplaySession(api.Simulator, replay);
        var result = await session.RunAsync(corpus, cancellationToken).ConfigureAwait(false);
        await output.WriteLineAsync($"Delivered {result.Deliveries.Count} update(s), {result.FailedDeliveries} failed; bot made {result.Calls.Count} call(s).").ConfigureAwait(false);

        if (args.Get("save") is { } savePath)
        {
            CorpusFile.WriteFile(savePath, result.Calls.Select(c => c.ToCorpusEntry()));
            await output.WriteLineAsync($"Saved calls to {savePath}").ConfigureAwait(false);
        }

        var exitCode = result.FailedDeliveries > 0 || !result.Drained ? 1 : 0;
        if (!result.Drained)
        {
            await output.WriteLineAsync("Bot did not consume all updates before the drain timeout.").ConfigureAwait(false);
        }

        if (args.Get("expect") is { } expectPath)
        {
            var diffOptions = new DiffOptions { OrderSensitive = !args.GetSwitch("unordered") };
            foreach (var field in args.GetAll("ignore"))
            {
                diffOptions.IgnoredFields.Add(field);
            }

            var diff = GoldenDiff.Compare(CorpusFile.ReadFile(expectPath), result.Calls, diffOptions);
            await output.WriteLineAsync(GoldenDiff.Format(diff)).ConfigureAwait(false);
            if (!diff.IsMatch)
            {
                exitCode = 1;
            }
        }

        return exitCode;
    }

    internal static ReplayOptions BuildReplayOptions(CliArguments args)
    {
        var webhook = args.Get("webhook");
        var replay = new ReplayOptions
        {
            Mode = webhook is null ? DeliveryMode.LongPoll : DeliveryMode.Webhook,
            WebhookUrl = webhook is null ? null : ParseUri(webhook, "webhook"),
            SecretToken = args.Get("secret-token"),
            Speed = args.GetDouble("speed", 0),
            MaxGap = TimeSpan.FromSeconds(args.GetDouble("max-gap", 5)),
            SettleTime = TimeSpan.FromSeconds(args.GetDouble("settle", 0.5)),
        };
        replay.Chaos.DuplicateRate = args.GetDouble("chaos-duplicate", 0);
        replay.Chaos.ReorderRate = args.GetDouble("chaos-reorder", 0);
        replay.Chaos.RateLimitEveryN = args.GetInt("chaos-429", 0);
        replay.Chaos.RetryAfterSeconds = args.GetInt("retry-after", 1);
        replay.Chaos.Seed = args.GetInt("seed", 1);
        try
        {
            replay.Chaos.Validate();
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new UsageException(ex.Message);
        }

        if (replay.Speed < 0)
        {
            throw new UsageException("--speed must not be negative.");
        }

        return replay;
    }

    private static Uri ParseUri(string value, string option) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : throw new UsageException($"--{option} must be an absolute http(s) URL, got '{value}'.");
}
