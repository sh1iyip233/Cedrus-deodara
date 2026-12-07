using System.Collections;
using NldServer.Json;

namespace NldServer;

public static class PyFormat
{
    public static string Bool(bool value) => value ? "True" : "False";
    public static string List(IEnumerable values) => "[" + string.Join(", ",values.Cast<object?>().Select(Value)) + "]";
    public static string Value(object? value) => value switch
    {
        null => "None", bool b => Bool(b), string s => "'" + s.Replace("\\","\\\\",StringComparison.Ordinal).Replace("'","\\'",StringComparison.Ordinal).Replace("\n","\\n",StringComparison.Ordinal).Replace("\r","\\r",StringComparison.Ordinal) + "'",
        OrderedMap map => "{" + string.Join(", ", map.Select(pair => Value(pair.Key) + ": " + Value(pair.Value))) + "}",
        IEnumerable list => List(list), _ => J.Str(value)
    };
}
