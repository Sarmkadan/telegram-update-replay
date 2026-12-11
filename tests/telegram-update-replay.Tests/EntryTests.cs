using System.Net;
using System.Net.Sockets;
using System.Text;
using TelegramUpdateReplay;
using TgReplay;

namespace TelegramUpdateReplay.Tests;

public sealed class EntryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tg-replay-entry-tests").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteOneUpdateCorpus()
    {
        var path = Path.Combine(_dir, "corpus.jsonl");
        CorpusFile.WriteFile(path, [TestData.Update(1, "hello")]);
        return path;
    }

    [Fact]
    public async Task Run_CancelledBeforeStart_Returns130()
    {
        var err = new StringWriter();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var code = await Entry.RunAsync(["run", WriteOneUpdateCorpus(), "--api-port", "0"], TextWriter.Null, err, cts.Token);

        Assert.Equal(130, code);
        Assert.Contains("Cancelled.", err.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_CancelledDuringLongPollDrain_Returns130()
    {
        var err = new StringWriter();
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(300));
        var started = DateTime.UtcNow;

        var code = await Entry.RunAsync(["run", WriteOneUpdateCorpus(), "--api-port", "0"], TextWriter.Null, err, cts.Token);

        Assert.Equal(130, code);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.Contains("Cancelled.", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_UsageError_StillReturns2()
    {
        var err = new StringWriter();

        var code = await Entry.RunAsync(["frobnicate"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("Unknown command", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_Success_PassesThroughZero()
    {
        var stdout = new StringWriter();

        var code = await Entry.RunAsync(["--help"], stdout, TextWriter.Null, CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("Usage:", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Record_CancelledWhileListening_Returns0()
    {
        int port;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }

        var output = new LockedStringWriter();
        var err = new StringWriter();
        var outPath = Path.Combine(_dir, "recorded.jsonl");
        using var cts = new CancellationTokenSource();
        var run = Entry.RunAsync(
            ["record", "--listen", $"127.0.0.1:{port}", "--forward", "http://127.0.0.1:1/", "--out", outPath],
            output,
            err,
            cts.Token);

        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            while (!output.ToString()!.Contains("Recording on", StringComparison.Ordinal))
            {
                await Task.Delay(20, timeout.Token);
            }
        }

        await cts.CancelAsync();
        var code = await run;

        Assert.Equal(0, code);
        Assert.Contains("Recorded 0 entries.", output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>StringWriter whose reads and writes are serialised, so the test can poll output written by another task.</summary>
    private sealed class LockedStringWriter : TextWriter
    {
        private readonly object _gate = new();
        private readonly StringWriter _inner = new();

        public override Encoding Encoding => _inner.Encoding;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _inner.Write(value);
            }
        }

        public override void Write(string? value)
        {
            lock (_gate)
            {
                _inner.Write(value);
            }
        }

        public override string ToString()
        {
            lock (_gate)
            {
                return _inner.ToString();
            }
        }
    }
}
