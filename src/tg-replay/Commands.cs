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
          tg-replay sanitize in.jsonl out.jsonl [--salt-file PATH | --salt SECRET] [--keep-id 123456] [--no-text-scrub]
          tg-replay run corpus.jsonl [--webhook URL | (long-poll by default)] [--expect expected.jsonl] [--save actual.jsonl]
                        [--api-port 8081] [--token 123456:TEST-TOKEN] [--speed 0] [--max-gap 5] [--settle 0.5]
                        [--secret-token VALUE] [--ignore field]... [--unordered] [--overwrite-expected]
                        [--chaos-duplicate 0.1] [--chaos-reorder 0.1] [--chaos-429 5] [--retry-after 1] [--seed 1]

        Exit codes: 0 success, 1 golden mismatch or delivery failure, 2 usage error, 130 cancelled, 70 internal error.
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

        var inPath = Path.GetFullPath(args.Positionals[0]);
        var outPath = Path.GetFullPath(args.Positionals[1]);
        if (string.Equals(inPath, outPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new UsageException("sanitize input and output must be different files.");
        }

        var salt = ResolveSalt(args);
        if (salt.Length < 16)
        {
            output.WriteLine("warning: salt is shorter than 16 characters; pseudonymised ids can be brute-forced.");
        }

        var options = new SanitizerOptions
        {
            Salt = salt,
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
        WriteAtomically(outPath, sanitizer.SanitizeAll(entries));
        output.WriteLine($"Sanitised {entries.Count} entries -> {args.Positionals[1]}");
        return 0;
    }

    private static string ResolveSalt(CliArguments args)
    {
        var salt = args.Get("salt");
        if (salt is null && args.Get("salt-file") is { } saltFile)
        {
            using var reader = new StreamReader(saltFile);
            salt = reader.ReadLine()?.Trim() ?? string.Empty;
        }

        salt ??= Environment.GetEnvironmentVariable("TG_REPLAY_SALT");
        return string.IsNullOrEmpty(salt)
            ? throw new UsageException("sanitize needs a secret salt: pass --salt-file, --salt or set TG_REPLAY_SALT. A public or default salt makes pseudonyms reversible.")
            : salt;
    }

    /// <summary>Writes to a temp file next to <paramref name="outPath"/> and moves it into place, so a failure leaves any previous output intact.</summary>
    private static void WriteAtomically(string outPath, IEnumerable<CorpusEntry> entries)
    {
        var tempPath = $"{outPath}.tmp-{Guid.NewGuid():N}";
        try
        {
            using (var writer = new StreamWriter(tempPath, append: false))
            {
                CorpusFile.Write(writer, entries);
            }

            File.Move(tempPath, outPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    public static async Task<int> RunAsync(CliArguments args, TextWriter output, CancellationToken cancellationToken)
    {
        if (args.Positionals.Count != 1)
        {
            throw new UsageException("run needs exactly one corpus file.");
        }

        RejectOverwritingExpected(args);
        var replay = BuildReplayOptions(args);
        var corpus = CorpusFile.ReadFile(args.Positionals[0]);
        if (!corpus.Any(e => e.Kind == EntryKind.Update))
        {
            throw new UsageException("corpus contains no update entries");
        }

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
        foreach (var failed in result.Deliveries.Where(d => d.StatusCode is < 200 or > 299).Take(5))
        {
            await output.WriteLineAsync($"  update {failed.Delivery.Entry.UpdateId}: {failed.Error}").ConfigureAwait(false);
        }

        // Read the golden file before --save may overwrite it.
        IReadOnlyList<CorpusEntry> expected = args.Get("expect") is { } goldenPath ? CorpusFile.ReadFile(goldenPath) : [];

        if (args.Get("save") is { } savePath)
        {
            // Rejected (429) calls never reached the bot logic, so they do not belong in a golden file.
            CorpusFile.WriteFile(savePath, result.Calls.Where(c => !c.RateLimited).Select(c => c.ToCorpusEntry()));
            await output.WriteLineAsync($"Saved calls to {savePath}").ConfigureAwait(false);
        }

        var exitCode = result.FailedDeliveries > 0 || !result.Drained ? 1 : 0;
        if (result.DroppedUpdates > 0)
        {
            await output.WriteLineAsync($"Bot confirmed {result.DroppedUpdates} update(s) it never received.").ConfigureAwait(false);
        }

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

            var diff = GoldenDiff.Compare(expected, result.Calls, diffOptions);
            await output.WriteLineAsync(GoldenDiff.Format(diff)).ConfigureAwait(false);
            if (!diff.IsMatch)
            {
                exitCode = 1;
            }
        }

        return exitCode;
    }

    /// <summary>Refuses <c>--save</c> onto the <c>--expect</c> file unless <c>--overwrite-expected</c> is given, so a golden file cannot be replaced by the run it is supposed to check.</summary>
    private static void RejectOverwritingExpected(CliArguments args)
    {
        if (args.Get("save") is not { } savePath || args.Get("expect") is not { } expectPath)
        {
            return;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(savePath), Path.GetFullPath(expectPath), comparison)
            && File.Exists(expectPath)
            && !args.GetSwitch("overwrite-expected"))
        {
            throw new UsageException("--save and --expect name the same existing file; pass --overwrite-expected to replace the golden file.");
        }
    }

    internal static ReplayOptions BuildReplayOptions(CliArguments args)
    {
        var webhook = args.Get("webhook");
        var maxGapSeconds = args.GetDouble("max-gap", 5);
        if (maxGapSeconds is < 0 or > 86400)
        {
            throw new UsageException("--max-gap must be between 0 and 86400 seconds.");
        }

        var settleSeconds = args.GetDouble("settle", 0.5);
        if (settleSeconds is < 0 or > 3600)
        {
            throw new UsageException("--settle must be between 0 and 3600 seconds.");
        }

        var replay = new ReplayOptions
        {
            Mode = webhook is null ? DeliveryMode.LongPoll : DeliveryMode.Webhook,
            WebhookUrl = webhook is null ? null : ParseUri(webhook, "webhook"),
            SecretToken = args.Get("secret-token"),
            Speed = args.GetDouble("speed", 0),
            MaxGap = TimeSpan.FromSeconds(maxGapSeconds),
            SettleTime = TimeSpan.FromSeconds(settleSeconds),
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
