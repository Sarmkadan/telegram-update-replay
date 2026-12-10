using TgReplay;

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

return await Cli.RunAsync(args, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);
