using System.Threading.Channels;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Models;
using SerialMonitor.WinUI.Services;

// Forward original chunks so LogPipeline sees native start/idle metadata.
// Every LAB exchange is one continuous response, even across 64 KiB segments.
internal sealed class HexVerifier : IAsyncDisposable
{
    private readonly Channel<ReceivedByteChunk> _input = Channel.CreateBounded<ReceivedByteChunk>(128);
    private readonly LogPipeline _pipeline = new(new EncodingDecoder(), new LineParser());
    internal int Groups { get; private set; }

    internal Task StartAsync(SerialSettings settings, int idleMs, CancellationToken token)
    {
        _pipeline.ConfigureRxDisplay(RxDisplayMode.Hex, idleMs);
        return _pipeline.StartAsync(_input.Reader, settings, token);
    }

    internal void Transfer(ReceivedByteChunk chunk)
    {
        if (!_input.Writer.TryWrite(chunk)) throw new IOException("Test pipeline input full.");
    }

    internal async Task VerifyAsync(ReadOnlyMemory<byte> expected, CancellationToken token)
    {
        int offset = 0;
        while (true)
        {
            var line = await _pipeline.Logs.ReadAsync(token);
            if (line.IsPartialRxTerminator)
            {
                if (offset != expected.Length)
                    throw new InvalidDataException($"HEX group {Groups + 1} ended at {offset} of {expected.Length} bytes.");
                Groups++;
                return;
            }
            if (!line.IsPartialRxSegment || line.IsRxStreamBoundary || line.RawBytes is not { Length: > 0 } bytes ||
                !expected.Span[offset..].StartsWith(bytes))
                throw new InvalidDataException($"Wrong HEX output at group {Groups + 1}, byte {offset}.");
            offset += bytes.Length;
        }
    }

    internal async Task CompleteAsync(long received, CancellationToken token)
    {
        _input.Writer.TryComplete();
        await _pipeline.DrainAsync(token);
        if (!_pipeline.Logs.Completion.IsCompletedSuccessfully ||
            _pipeline.ProcessedRxByteCount != received || _pipeline.HexAcceptedByteCount != received ||
            _pipeline.HexEmittedByteCount != received || _pipeline.HexGroupFlushCount != Groups)
            throw new IOException("HEX pipeline did not drain all verified bytes and groups.");
    }

    public async ValueTask DisposeAsync()
    {
        _input.Writer.TryComplete();
        await _pipeline.StopAsync(CancellationToken.None);
        while (_input.Reader.TryRead(out var pending)) pending.Dispose();
    }
}
