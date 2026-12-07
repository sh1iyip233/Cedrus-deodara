using System.Text;

namespace NldServer.Net;

public static class Utf8
{
    private static readonly Encoding Replace = new UTF8Encoding(false, false);
    private static readonly Encoding Ignore = Encoding.GetEncoding("UTF-8", EncoderFallback.ExceptionFallback, new DecoderReplacementFallback(""));
    private static readonly Encoding Strict = new UTF8Encoding(false, true);
    public static string DecodeReplace(byte[] bytes) => Replace.GetString(bytes);
    public static string DecodeIgnore(byte[] bytes) => Ignore.GetString(bytes);
    public static string DecodeStrict(byte[] bytes) => Strict.GetString(bytes);
    public static byte[] Encode(string value) => Strict.GetBytes(value);
}
