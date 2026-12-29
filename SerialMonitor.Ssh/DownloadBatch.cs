using System.Diagnostics;

namespace SerialMonitor.Ssh;

internal sealed class DownloadBatch
{
    private readonly Lock _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Action<TransferProgress> _progress;
    private readonly long _length;
    private readonly int _total;
    private TransferResult _result;
    private long _copied, _verified, _skippedBytes, _nextReport;

    internal DownloadBatch(DownloadPlan plan, TransferResult initial, Action<TransferProgress> progress)
    {
        _length = plan.Length;
        _total = checked(plan.Count + initial.Completed + initial.Skipped);
        _result = initial;
        _progress = progress;
        Report();
    }

    // A file contributes half its weight for the download and half for the
    // second read. A pass may finish between two throttled stream callbacks.
    internal Action<TransferProgress> Track(long length)
    {
        long copied = 0, verified = 0;
        return p =>
        {
            if (p.Stage is not (TransferStage.Transferring or TransferStage.VerifyingRemote or TransferStage.Completed)) return;
            var current = p.Stage == TransferStage.Transferring ? Math.Min(p.Bytes, length) : length;
            var checkedBytes = p.Stage == TransferStage.Completed ? length :
                p.Stage == TransferStage.VerifyingRemote ? Math.Min(p.Bytes, length) : 0;
            lock (_gate)
            {
                _copied += current - copied;
                _verified += checkedBytes - verified;
                (copied, verified) = (current, checkedBytes);
                Report();
            }
        };
    }

    internal void FinishFile(bool saved, long length)
    {
        lock (_gate)
        {
            _result += saved ? new TransferResult(1, 0) : new TransferResult(0, 1);
            if (!saved) _skippedBytes += length;
            Report();
        }
    }

    private void Report(bool finished = false)
    {
        if (!finished && _clock.ElapsedMilliseconds < _nextReport) return;
        _nextReport = _clock.ElapsedMilliseconds + 100;
        var processed = _result.Completed + _result.Skipped;
        var bytes = _skippedBytes + _verified + (_copied - _verified) / 2;
        _progress(new TransferProgress(bytes, _length, _copied / Math.Max(.001, _clock.Elapsed.TotalSeconds),
            finished ? TransferStage.Completed : TransferStage.DownloadingBatch)
        {
            ProcessedItems = processed,
            TotalItems = _total
        });
    }

    internal TransferResult Finish()
    {
        if (_result.Skipped == 0) Report(finished: true);
        return _result;
    }
}
