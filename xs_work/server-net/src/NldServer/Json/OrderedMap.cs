using System.Collections;
using System.Globalization;

namespace NldServer.Json;

public class OrderedMap<TKey, TValue> : IDictionary<TKey, TValue> where TKey : notnull
{
    private readonly Dictionary<TKey, TValue> values;
    private readonly List<TKey> keys = [];
    public OrderedMap(IEqualityComparer<TKey>? comparer = null) => values = new(comparer);
    public TValue this[TKey key]
    {
        get => values[key];
        set { if (!values.ContainsKey(key)) keys.Add(key); values[key] = value; }
    }
    public ICollection<TKey> Keys => keys.AsReadOnly();
    public ICollection<TValue> Values => keys.Select(key => values[key]).ToArray();
    public int Count => values.Count;
    public bool IsReadOnly => false;
    public void Add(TKey key, TValue value) { values.Add(key, value); keys.Add(key); }
    public bool ContainsKey(TKey key) => values.ContainsKey(key);
    public bool TryGetValue(TKey key, out TValue value) => values.TryGetValue(key, out value!);
    public bool Remove(TKey key)
    {
        if (!values.Remove(key)) return false;
        keys.RemoveAt(keys.FindIndex(existing => values.Comparer.Equals(existing, key)));
        return true;
    }
    public void Clear() { values.Clear(); keys.Clear(); }
    public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => keys.Select(key => KeyValuePair.Create(key, values[key])).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(KeyValuePair<TKey, TValue> item) => Add(item.Key, item.Value);
    public bool Contains(KeyValuePair<TKey, TValue> item) => values.TryGetValue(item.Key, out var value) && EqualityComparer<TValue>.Default.Equals(value, item.Value);
    public bool Remove(KeyValuePair<TKey, TValue> item) => Contains(item) && Remove(item.Key);
    public void CopyTo(KeyValuePair<TKey, TValue>[] array, int arrayIndex)
    {
        ArgumentNullException.ThrowIfNull(array);
        if (arrayIndex < 0 || arrayIndex > array.Length || array.Length - arrayIndex < Count)
            throw new ArgumentOutOfRangeException(nameof(arrayIndex));
        foreach (var key in keys) array[arrayIndex++] = KeyValuePair.Create(key, values[key]);
    }
}

public sealed class OrderedMap : OrderedMap<string, object?>
{
    public OrderedMap() : base(StringComparer.Ordinal) { }
    public object? Get(string key, object? fallback = null) => TryGetValue(key, out var value) ? value : fallback;
    public object? SetDefault(string key, object? value)
    {
        if (!ContainsKey(key)) this[key] = value;
        return this[key];
    }
    public long Int(string key, long fallback = 0) => J.Int(Get(key, fallback));
    public string Str(string key, string fallback = "") => J.OptStr(Get(key), fallback);
    public OrderedMap Map(string key) => (OrderedMap)this[key]!;
    public List<object?> List(string key) => (List<object?>)this[key]!;
}

public static class J
{
    public static long Int(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);
    public static ulong UInt(object? value) => value is ulong u ? u : unchecked((ulong)Int(value));
    public static string Str(object? value) => value switch
    {
        null => "None", bool b => b ? "True" : "False", double d => PyJson.FloatRepr(d),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };
    public static string OptStr(object? value, string fallback = "") => value is null ? fallback : Str(value);
    public static bool Truth(object? value) => value switch
    {
        null => false, bool b => b, string s => s.Length != 0, ICollection c => c.Count != 0,
        OrderedMap m => m.Count != 0, double d => d != 0,
        sbyte or byte or short or ushort or int or uint or long or ulong => UInt(value) != 0,
        _ => true
    };
    public static bool IsInteger(object? value) => value is sbyte or byte or short or ushort or int or uint or long or ulong or bool;
}
