using System.Runtime.InteropServices;
using TgReplay;

using var cts = new CancellationTokenSource();
// The first Ctrl+C requests a clean stop. Once cancellation is requested, e.Cancel stays false,
// so a second Ctrl+C lets the runtime terminate a process that is stuck in shutdown.
Console.CancelKeyPress += (_, e) =>
{
    if (cts.IsCancellationRequested)
    {
        return;
    }

    e.Cancel = true;
    cts.Cancel();
};

using var termRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
{
    ctx.Cancel = true;
    cts.Cancel();
});

return await Entry.RunAsync(args, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);
