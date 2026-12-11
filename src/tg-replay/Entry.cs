namespace TgReplay;

/// <summary>Turns cancellation and unexpected failures into exit codes and a single error line.</summary>
internal static class Entry
{
    /// <summary>Runs the CLI and maps its outcome to an exit code: 130 when <paramref name="cancellationToken"/> stopped it, 70 for any other unhandled exception.</summary>
    /// <remarks>Stack traces are written to <paramref name="error"/> only when the TG_REPLAY_DEBUG environment variable is "1".</remarks>
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            return await Cli.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cancelled.").ConfigureAwait(false);
            return 130;
        }
        catch (Exception ex)
        {
            await error.WriteLineAsync($"error: {ex.GetType().Name}: {ex.Message}").ConfigureAwait(false);
            if (Environment.GetEnvironmentVariable("TG_REPLAY_DEBUG") == "1")
            {
                await error.WriteLineAsync(ex.ToString()).ConfigureAwait(false);
            }

            return 70;
        }
    }
}
