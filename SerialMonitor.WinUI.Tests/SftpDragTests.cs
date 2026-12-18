using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using SerialMonitor.Ssh;

namespace SerialMonitor.WinUI.Tests;

public sealed class SftpDragTests
{
    private static readonly RemoteEntry FileEntry = new("장치.log", "/장치.log", false, true, 3);

    [Fact]
    public void HoverAndEscapeExposeOnlyMetadataEvenWhenTargetProbesForContents()
    {
        var requests = 0;
        var drag = new SftpFileDrag(FileEntry with { Length = 0x100000002 }, () =>
        {
            requests++;
            throw new InvalidOperationException();
        });
        var descriptor = Format("FileGroupDescriptorW", TYMED.TYMED_HGLOBAL, -1);
        var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(0, drag.QueryContinueDrag(false, 1));
            Assert.NotEqual(0, drag.QueryGetData(ref descriptor));
            Assert.NotEqual(0, drag.QueryGetData(ref contents));
            drag.GetData(ref descriptor, out var medium);
            try
            {
                var pointer = GlobalLock(medium.unionmember);
                try
                {
                    Assert.Equal(1, Marshal.ReadInt32(pointer));
                    Assert.Equal(1, Marshal.ReadInt32(pointer, 68));
                    Assert.Equal(2, Marshal.ReadInt32(pointer, 72));
                    Assert.Equal("장치.log", Marshal.PtrToStringUni(pointer + 76));
                }
                finally { GlobalUnlock(medium.unionmember); }
            }
            finally { ReleaseStgMedium(ref medium); }
            Assert.Throws<COMException>(() => drag.GetData(ref contents, out _));
        }
        Assert.Equal(0x40101, drag.QueryContinueDrag(true, 0));
        Assert.Throws<COMException>(() => drag.GetData(ref contents, out _));
        Assert.Equal(0, requests);
        Assert.Equal(SftpDropResult.Cancelled, drag.Result(false));
        Assert.False(drag.TryAcceptMove());
    }

    [Fact]
    public void RemoteMoveRequiresReleaseAndAcceptanceAndExcludesShellExtraction()
    {
        var drag = new SftpFileDrag(FileEntry, () => throw new InvalidOperationException());
        Assert.False(drag.TryAcceptMove());
        Assert.Equal(0x40100, drag.QueryContinueDrag(false, 0));
        Assert.True(drag.TryAcceptMove());
        Assert.False(drag.TryAcceptMove());
        var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
        Assert.Throws<COMException>(() => drag.GetData(ref contents, out _));
        Assert.Equal(SftpDropResult.NotCopied, drag.Result(false));
        Assert.Equal(SftpDropResult.MoveRequested, drag.Result(true));
    }

    [Fact]
    public async Task DroppingSuppliesIndependentStreamsUntilExtractionEnds()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var copy = new DragDownload(root.FullName, FileEntry.Name);
            File.WriteAllBytes(copy.FilePath, [7, 11, 19]);
            var requests = 0;
            var drag = new SftpFileDrag(FileEntry, () => { requests++; return Task.FromResult(copy); });
            var wrongIndex = Format("FileContents", TYMED.TYMED_ISTREAM, 1);
            var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
            Assert.Equal(0x40100, drag.QueryContinueDrag(false, 0));
            var descriptor = Format("FileGroupDescriptorW", TYMED.TYMED_HGLOBAL, -1);
            Assert.Equal(0, drag.QueryGetData(ref descriptor));
            Assert.Equal(0, drag.QueryGetData(ref contents));
            Assert.NotEqual(0, drag.QueryGetData(ref wrongIndex));
            Assert.Equal(SftpDropResult.NotCopied, drag.Result(true));
            Assert.Throws<COMException>(() => drag.GetData(ref wrongIndex, out _));
            Assert.Equal(0, requests);
            void ReadStream()
            {
                drag.GetData(ref contents, out var medium);
                try
                {
                    Assert.Equal(TYMED.TYMED_ISTREAM, medium.tymed);
                    var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                    try
                    {
                        var bytes = new byte[3];
                        stream.Read(bytes, 3, 0);
                        Assert.Equal(new byte[] { 7, 11, 19 }, bytes);
                    }
                    finally { Marshal.ReleaseComObject(stream); }
                }
                finally { ReleaseStgMedium(ref medium); }
            }
            ReadStream();
            // Simulate an overwrite prompt lasting longer than two minutes.
            var elapsed = 0;
            Assert.True(SftpFileDrag.WaitForExtraction(() => elapsed < 150_000, milliseconds =>
            {
                elapsed += milliseconds;
                if (elapsed == 150_000) ReadStream();
                return false;
            }));
            Assert.Equal(150_000, elapsed);
            Assert.Equal(1, requests);
            Assert.Equal(SftpDropResult.NotCopied, drag.Result(false));
            Assert.Equal(SftpDropResult.HandedOff, drag.Result(true));
            Assert.False(drag.TryAcceptMove());
            await drag.DisposeAsync();
            Assert.False(Directory.Exists(copy.Folder));
            Assert.Throws<COMException>(() => drag.GetData(ref contents, out _));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void UnresponsiveExtractionCanBeCancelled()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.False(SftpFileDrag.WaitForExtraction(() => true, cancel.Token.WaitHandle.WaitOne));
    }

    [Fact]
    public async Task EndingExtractionDuringARequestCleansUpALateDownload()
    {
        var root = Directory.CreateTempSubdirectory();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<DragDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var drag = new SftpFileDrag(FileEntry, () => { started.SetResult(); return ready.Task; });
        drag.QueryContinueDrag(false, 0);
        try
        {
            var request = Task.Run(() =>
            {
                var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
                drag.GetData(ref contents, out var medium);
                ReleaseStgMedium(ref medium);
            }, TestContext.Current.CancellationToken);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var cleanup = drag.DisposeAsync();
            var copy = new DragDownload(root.FullName, FileEntry.Name);
            File.WriteAllBytes(copy.FilePath, [1, 2, 3]);
            ready.SetResult(copy);
            await cleanup;
            Assert.False(Directory.Exists(copy.Folder));
            await Assert.ThrowsAsync<COMException>(() => request);
        }
        finally
        {
            ready.TrySetCanceled(TestContext.Current.CancellationToken);
            root.Delete(true);
        }
    }

    [Fact]
    public void FailedVerificationDoesNotPublishAStreamOrRetryOnRepeatedRequests()
    {
        var attempts = 0;
        var drag = new SftpFileDrag(FileEntry, () =>
        {
            attempts++;
            return Task.FromException<DragDownload>(new IOException("Verification failed"));
        });
        var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
        Assert.Equal(0x40100, drag.QueryContinueDrag(false, 0));
        Assert.Throws<IOException>(() => drag.GetData(ref contents, out _));
        Assert.Throws<IOException>(() => drag.GetData(ref contents, out _));
        Assert.Equal(1, attempts);
        Assert.Equal(SftpDropResult.DownloadFailed, drag.Result(false));
    }

    [Fact]
    public async Task MultiItemDropPublishesVerifiedPathsOnlyAfterRelease()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var copy = new DragDownload(root.FullName, FileEntry.Name);
            File.WriteAllBytes(copy.FilePath, [1, 2, 3]);
            var folder = Directory.CreateDirectory(Path.Combine(copy.Folder, "logs", "empty"));
            var requests = 0;
            var entries = new[] { FileEntry, new RemoteEntry("logs", "/logs", true, false, 0) };
            var drag = new SftpFileDrag(entries, () => { requests++; return Task.FromResult(copy); });
            var paths = new FORMATETC { cfFormat = 15, tymed = TYMED.TYMED_HGLOBAL,
                lindex = -1, dwAspect = DVASPECT.DVASPECT_CONTENT };
            Assert.Throws<COMException>(() => drag.GetData(ref paths, out _));
            Assert.Equal(0, requests);
            Assert.Equal(0x40100, drag.QueryContinueDrag(false, 0));
            Assert.Equal(0, drag.QueryGetData(ref paths));
            drag.GetData(ref paths, out var medium);
            try
            {
                var pointer = GlobalLock(medium.unionmember);
                try
                {
                    Assert.Equal(20, Marshal.ReadInt32(pointer));
                    var first = pointer + 20;
                    Assert.Equal(copy.FilePath, Marshal.PtrToStringUni(first));
                    Assert.Equal(folder.Parent!.FullName, Marshal.PtrToStringUni(first + (copy.FilePath.Length + 1) * 2));
                }
                finally { GlobalUnlock(medium.unionmember); }
            }
            finally { ReleaseStgMedium(ref medium); }
            Assert.Equal(1, requests);
            Assert.Equal(SftpDropResult.HandedOff, drag.Result(true));
            await drag.DisposeAsync();
            Assert.False(Directory.Exists(copy.Folder));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void InvalidNameCannotBeOfferedToTheShell() =>
        Assert.Throws<ArgumentException>(() => new SftpFileDrag(FileEntry with { Name = "../bad" }, () => throw new InvalidOperationException()));

    private static FORMATETC Format(string name, TYMED type, int index) => new()
    {
        cfFormat = (short)RegisterClipboardFormat(name), dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = index, tymed = type
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
