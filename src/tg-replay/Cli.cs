namespace TgReplay;

/// <summary>Entry point dispatch, separated from Program for testing.</summary>
internal static class Cli
{
    public static async Task<int> RunAsync(string[] argv, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            var args = CliArguments.Parse(argv, "no-text-scrub", "unordered", "overwrite-expected", "help");
            switch (args.Command)
            {
                case "record":
                    return await Commands.RecordAsync(args, output, cancellationToken).ConfigureAwait(false);
                case "sanitize":
                    return Commands.Sanitize(args, output);
                case "run":
                    return await Commands.RunAsync(args, output, cancellationToken).ConfigureAwait(false);
                case null or "help" or "--help":
                    await output.WriteLineAsync(Commands.Usage).ConfigureAwait(false);
                    return args.Command is null && !args.GetSwitch("help") ? 2 : 0;
                default:
                    throw new UsageException($"Unknown command '{args.Command}'.");
            }
        }
        catch (UsageException ex)
        {
            await error.WriteLineAsync("error: " + ex.Message).ConfigureAwait(false);
            await error.WriteLineAsync(Commands.Usage).ConfigureAwait(false);
            return 2;
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync("error: " + ex.Message).ConfigureAwait(false);
            return 2;
        }
    }
}
