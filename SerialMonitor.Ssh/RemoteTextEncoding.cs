using System.Text;

namespace SerialMonitor.Ssh;

// Auto is a read policy. A normal save always uses the decoder that opened
// the file, including the original BOM choice.
public enum RemoteTextEncoding
{
    Auto, Utf8, Utf8Bom, Korean, Utf16Le, Utf16Be, Japanese, Gbk, Big5, Western
}

public static class RemoteTextEncodings
{
    public static string Name(this RemoteTextEncoding format) => format switch
    {
        RemoteTextEncoding.Utf8 => "UTF-8",
        RemoteTextEncoding.Utf8Bom => "UTF-8 BOM",
        RemoteTextEncoding.Korean => "EUC-KR (CP949)",
        RemoteTextEncoding.Utf16Le => "UTF-16 LE",
        RemoteTextEncoding.Utf16Be => "UTF-16 BE",
        RemoteTextEncoding.Japanese => "Shift JIS (CP932)",
        RemoteTextEncoding.Gbk => "GBK (CP936)",
        RemoteTextEncoding.Big5 => "Big5 (CP950)",
        RemoteTextEncoding.Western => "Windows-1252",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    internal static Encoding Codec(this RemoteTextEncoding format, bool bom = true) => format switch
    {
        RemoteTextEncoding.Utf8 => new UTF8Encoding(false, true),
        RemoteTextEncoding.Utf8Bom => new UTF8Encoding(true, true),
        RemoteTextEncoding.Utf16Le => new UnicodeEncoding(false, bom, true),
        RemoteTextEncoding.Utf16Be => new UnicodeEncoding(true, bom, true),
        RemoteTextEncoding.Korean => Legacy(949),
        RemoteTextEncoding.Japanese => Legacy(932),
        RemoteTextEncoding.Gbk => Legacy(936),
        RemoteTextEncoding.Big5 => Legacy(950),
        RemoteTextEncoding.Western => Legacy(1252),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private static Encoding Legacy(int page) => CodePagesEncodingProvider.Instance.GetEncoding(page,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    internal static (RemoteTextEncoding Format, Encoding Codec) Resolve(ReadOnlySpan<byte> bytes,
        RemoteTextEncoding requested, bool firstPage, bool paged)
    {
        if (paged && requested is not (RemoteTextEncoding.Auto or RemoteTextEncoding.Utf8 or RemoteTextEncoding.Utf8Bom))
            throw new RemoteTextException(RemoteTextError.PagedEncoding);
        // A page can start with a literal U+FEFF. Only the start of a file has a signature.
        var signature = RemoteTextEncoding.Auto;
        if (firstPage)
        {
            if (bytes.StartsWith(Encoding.UTF32.Preamble) || bytes is [0, 0, 0xFE, 0xFF, ..])
                throw new RemoteTextException(paged ? RemoteTextError.PagedEncoding : RemoteTextError.UnsupportedEncoding);
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) signature = RemoteTextEncoding.Utf8Bom;
            else if (bytes.StartsWith(Encoding.Unicode.Preamble)) signature = RemoteTextEncoding.Utf16Le;
            else if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) signature = RemoteTextEncoding.Utf16Be;
        }
        if (signature != RemoteTextEncoding.Auto)
        {
            if (paged && signature != RemoteTextEncoding.Utf8Bom)
                throw new RemoteTextException(RemoteTextError.PagedEncoding);
            if (requested != RemoteTextEncoding.Auto && requested != signature &&
                !(requested == RemoteTextEncoding.Utf8 && signature == RemoteTextEncoding.Utf8Bom))
                throw new RemoteTextException(RemoteTextError.BomMismatch);
            return (signature, signature.Codec());
        }
        if (requested == RemoteTextEncoding.Auto)
            requested = paged || System.Text.Unicode.Utf8.IsValid(bytes)
                ? RemoteTextEncoding.Utf8 : RemoteTextEncoding.Korean;
        if (requested == RemoteTextEncoding.Utf8Bom) requested = RemoteTextEncoding.Utf8;
        if (requested == RemoteTextEncoding.Korean && bytes.ContainsAny((byte)0x80, (byte)0xff))
            throw new RemoteTextException(RemoteTextError.UnsupportedEncoding);
        return (requested, requested.Codec(bom: false));
    }
}
