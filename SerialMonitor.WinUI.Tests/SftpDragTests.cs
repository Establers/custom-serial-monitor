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
    }

    [Fact]
    public void DroppingSuppliesIndependentStreamsFromOneVerifiedDownload()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [7, 11, 19]);
            var requests = 0;
            var drag = new SftpFileDrag(FileEntry, () => { requests++; return Task.FromResult(path); });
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
            for (int i = 0; i < 2; i++)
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
            Assert.Equal(1, requests);
            Assert.Equal(SftpDropResult.NotCopied, drag.Result(false));
            Assert.Equal(SftpDropResult.HandedOff, drag.Result(true));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FailedVerificationDoesNotPublishAStreamOrRetryOnRepeatedRequests()
    {
        var attempts = 0;
        var drag = new SftpFileDrag(FileEntry, () =>
        {
            attempts++;
            return Task.FromException<string>(new IOException("Verification failed"));
        });
        var contents = Format("FileContents", TYMED.TYMED_ISTREAM, 0);
        Assert.Equal(0x40100, drag.QueryContinueDrag(false, 0));
        Assert.Throws<IOException>(() => drag.GetData(ref contents, out _));
        Assert.Throws<IOException>(() => drag.GetData(ref contents, out _));
        Assert.Equal(1, attempts);
        Assert.Equal(SftpDropResult.DownloadFailed, drag.Result(false));
    }

    [Fact]
    public void InvalidNameCannotBeOfferedToTheShell() =>
        Assert.Throws<ArgumentException>(() => new SftpFileDrag(FileEntry with { Name = "../bad" }, () => Task.FromResult("")));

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
