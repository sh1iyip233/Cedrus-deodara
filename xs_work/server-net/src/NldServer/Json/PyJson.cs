using System.Collections;
using System.Globalization;
using System.Text;

namespace NldServer.Json;

public static class PyJson
{
    public sealed record IntegerText(string Digits);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public static object? Loads(string json) => new Parser(json).Parse();
    public static object? ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Loads(StrictUtf8.GetString(bytes, offset, bytes.Length - offset));
    }
    public static string Dumps(object? value, int indent = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(indent);
        var text = new StringBuilder();
        Write(text, value, indent, 0);
        return text.ToString();
    }
    public static byte[] Encode(object? value, int indent = 1) => StrictUtf8.GetBytes(Dumps(value, indent));
    // pathlib.Path.write_text uses universal-newline translation on Windows.
    // Dumps itself uses LF; the disk contract also includes CRLF and no BOM/tail newline.
    public static void WriteFile(string path, object? value, int indent = 1) =>
        File.WriteAllText(path, Dumps(value, indent).Replace("\n", Environment.NewLine, StringComparison.Ordinal), StrictUtf8);

    private static void Write(StringBuilder text, object? value, int indent, int depth)
    {
        if (depth > 1024) throw new InvalidOperationException("JSON nesting exceeds 1024");
        switch (value)
        {
            case null: text.Append("null"); return;
            case string s: Quote(text, s); return;
            case bool b: text.Append(b ? "true" : "false"); return;
            case double d: text.Append(FloatRepr(d)); return;
            case float f: text.Append(FloatRepr(f)); return;
            case IntegerText n: text.Append(n.Digits); return;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                text.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); return;
            case IDictionary<string, object?> map:
                WriteMap(text, map.ToArray(), indent, depth); return;
            case IDictionary map:
                WriteMap(text, map.Cast<DictionaryEntry>().Select(e => KeyValuePair.Create(Key(e.Key), e.Value)).ToArray(), indent, depth); return;
            case IEnumerable list:
                var items = list.Cast<object?>().ToArray();
                text.Append('[');
                for (var i = 0; i < items.Length; i++)
                {
                    NewLine(text, indent, depth + 1);
                    Write(text, items[i], indent, depth + 1);
                    if (i + 1 < items.Length) text.Append(',');
                }
                if (items.Length > 0) NewLine(text, indent, depth);
                text.Append(']'); return;
            default: throw new ArgumentException($"Unsupported JSON value: {value.GetType()}");
        }
    }
    private static string Key(object? key) => key switch
    {
        string s => s, null => "null", bool b => b ? "true" : "false", double d => FloatRepr(d),
        sbyte or byte or short or ushort or int or uint or long or ulong => J.Str(key),
        _ => throw new ArgumentException("JSON key must be a string, number, bool or null")
    };
    private static void WriteMap(StringBuilder text, KeyValuePair<string, object?>[] entries, int indent, int depth)
    {
        text.Append('{');
        for (var i = 0; i < entries.Length; i++)
        {
            NewLine(text, indent, depth + 1);
            Quote(text, entries[i].Key);
            text.Append(": ");
            Write(text, entries[i].Value, indent, depth + 1);
            if (i + 1 < entries.Length) text.Append(',');
        }
        if (entries.Length > 0) NewLine(text, indent, depth);
        text.Append('}');
    }
    private static void NewLine(StringBuilder text, int indent, int depth) => text.Append('\n').Append(' ', checked(indent * depth));
    private static void Quote(StringBuilder text, string value)
    {
        text.Append('"');
        foreach (var c in value)
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\b': text.Append("\\b"); break;
                case '\f': text.Append("\\f"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                default:
                    if (c < 32) text.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else text.Append(c);
                    break;
            }
        text.Append('"');
    }
    public static string FloatRepr(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        var sign = double.IsNegative(value) ? "-" : "";
        if (value == 0) return sign + "0.0";
        var raw = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture).ToLowerInvariant();
        var e = raw.IndexOf('e');
        var exponent = e < 0 ? 0 : int.Parse(raw[(e + 1)..], CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? raw : raw[..e];
        var point = mantissa.IndexOf('.');
        if (point < 0) point = mantissa.Length;
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal);
        var leading = digits.TakeWhile(c => c == '0').Count();
        exponent += point - leading - 1;
        digits = digits[leading..].TrimEnd('0');
        if (exponent < -4 || exponent >= 16)
            return sign + digits[0] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (exponent < 0 ? "-" : "+") + Math.Abs(exponent).ToString("D2", CultureInfo.InvariantCulture);
        var position = exponent + 1;
        return sign + (position <= 0 ? "0." + new string('0', -position) + digits :
            position >= digits.Length ? digits + new string('0', position - digits.Length) + ".0" : digits.Insert(position, "."));
    }

    private sealed class Parser(string text)
    {
        private int p;
        public object? Parse()
        {
            var value = Value(0); Space();
            if (p != text.Length) throw Error();
            return value;
        }
        private FormatException Error() => new($"Invalid JSON at offset {p}");
        private void Space() { while (p < text.Length && text[p] is ' ' or '\r' or '\n' or '\t') p++; }
        private bool Take(char c) { Space(); if (p >= text.Length || text[p] != c) return false; p++; return true; }
        private void Expect(char c) { if (!Take(c)) throw Error(); }
        private object? Value(int depth)
        {
            if (depth > 1024) throw Error();
            Space(); if (p == text.Length) throw Error();
            if (text[p] == '"') return String();
            if (Take('{'))
            {
                var map = new OrderedMap();
                if (Take('}')) return map;
                do { Space(); var key = String(); Expect(':'); map[key] = Value(depth + 1); if (Take('}')) return map; } while (Take(','));
                throw Error();
            }
            if (Take('['))
            {
                var list = new List<object?>();
                if (Take(']')) return list;
                do { list.Add(Value(depth + 1)); if (Take(']')) return list; } while (Take(','));
                throw Error();
            }
            foreach (var (token, value) in new (string, object?)[] { ("true", true), ("false", false), ("null", null), ("NaN", double.NaN), ("Infinity", double.PositiveInfinity), ("-Infinity", double.NegativeInfinity) })
                if (text.AsSpan(p).StartsWith(token, StringComparison.Ordinal)) { p += token.Length; return value; }
            var start = p;
            if (text[p] == '-') p++;
            if (p == text.Length || !char.IsAsciiDigit(text[p])) throw Error();
            if (text[p] == '0') p++;
            else while (p < text.Length && char.IsAsciiDigit(text[p])) p++;
            var floating = false;
            if (p < text.Length && text[p] == '.')
            {
                floating = true; p++; var digits = p;
                while (p < text.Length && char.IsAsciiDigit(text[p])) p++;
                if (p == digits) throw Error();
            }
            if (p < text.Length && text[p] is 'e' or 'E')
            {
                floating = true; p++;
                if (p < text.Length && text[p] is '+' or '-') p++;
                var digits = p;
                while (p < text.Length && char.IsAsciiDigit(text[p])) p++;
                if (p == digits) throw Error();
            }
            var number = text[start..p];
            if (floating) return double.Parse(number, CultureInfo.InvariantCulture);
            if (long.TryParse(number, CultureInfo.InvariantCulture, out var signed)) return signed;
            if (ulong.TryParse(number, CultureInfo.InvariantCulture, out var unsigned)) return unsigned;
            return new IntegerText(number);
        }
        private string String()
        {
            if (p >= text.Length || text[p++] != '"') throw Error();
            var value = new StringBuilder();
            while (p < text.Length)
            {
                var c = text[p++];
                if (c == '"') return value.ToString();
                if (c < 32) throw Error();
                if (c != '\\') { value.Append(c); continue; }
                if (p == text.Length) throw Error();
                c = text[p++];
                if (c == 'u')
                {
                    if (p + 4 > text.Length || !ushort.TryParse(text.AsSpan(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)) throw Error();
                    value.Append((char)code); p += 4;
                }
                else value.Append(c switch { '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => throw Error() });
            }
            throw Error();
        }
    }
}
