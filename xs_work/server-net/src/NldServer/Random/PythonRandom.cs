using System.Security.Cryptography;

namespace NldServer.Random;

public sealed class PythonRandom
{
    private readonly uint[] mt = new uint[624];
    private int index = 624;
    public PythonRandom(ulong? seed = null)
    {
        var actual = seed ?? BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
        Seed(actual);
    }
    public void Seed(ulong seed)
    {
        uint[] key = seed > uint.MaxValue ? [(uint)seed, (uint)(seed >> 32)] : [(uint)seed];
        unchecked
        {
            mt[0] = 19650218;
            for (var k = 1; k < 624; k++) mt[k] = 1812433253 * (mt[k - 1] ^ (mt[k - 1] >> 30)) + (uint)k;
            var i = 1; var j = 0;
            for (var k = Math.Max(624, key.Length); k > 0; k--)
            {
                mt[i] = (mt[i] ^ ((mt[i - 1] ^ (mt[i - 1] >> 30)) * 1664525)) + key[j] + (uint)j;
                if (++i >= 624) { mt[0] = mt[623]; i = 1; }
                if (++j >= key.Length) j = 0;
            }
            for (var k = 623; k > 0; k--)
            {
                mt[i] = (mt[i] ^ ((mt[i - 1] ^ (mt[i - 1] >> 30)) * 1566083941)) - (uint)i;
                if (++i >= 624) { mt[0] = mt[623]; i = 1; }
            }
            mt[0] = 0x80000000; index = 624;
        }
    }
    public uint NextUInt32()
    {
        if (index >= 624)
        {
            for (var k = 0; k < 624; k++)
            {
                var y = (mt[k] & 0x80000000) | (mt[(k + 1) % 624] & 0x7fffffff);
                mt[k] = mt[(k + 397) % 624] ^ (y >> 1) ^ ((y & 1) != 0 ? 0x9908b0df : 0);
            }
            index = 0;
        }
        var value = mt[index++];
        value ^= value >> 11; value ^= (value << 7) & 0x9d2c5680; value ^= (value << 15) & 0xefc60000; value ^= value >> 18;
        return value;
    }
    public double Random() => ((NextUInt32() >> 5) * 67108864.0 + (NextUInt32() >> 6)) / 9007199254740992.0;
    public ulong GetRandBits(int count)
    {
        if (count is < 0 or > 64) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return 0;
        if (count <= 32) return NextUInt32() >> (32 - count);
        return NextUInt32() | ((ulong)(NextUInt32() >> (64 - count)) << 32);
    }
    public T Choice<T>(IReadOnlyList<T> items)
    {
        if (items.Count == 0) throw new ArgumentException("Empty population", nameof(items));
        var bits = 32 - int.LeadingZeroCount(items.Count);
        ulong pick;
        do { pick = GetRandBits(bits); } while (pick >= (ulong)items.Count);
        return items[(int)pick];
    }
    public T[] Choices<T>(IReadOnlyList<T> items, IReadOnlyList<double> weights, int count)
    {
        if (weights.Count != items.Count || items.Count == 0) throw new ArgumentException("Population/weights mismatch");
        var cumulative = new double[weights.Count]; var total = 0.0;
        for (var i = 0; i < weights.Count; i++) cumulative[i] = total += weights[i];
        if (!(total > 0) || !double.IsFinite(total)) throw new ArgumentException("Total weight must be finite and positive");
        var result = new T[Math.Max(0, count)];
        for (var i = 0; i < result.Length; i++)
        {
            var target = Random() * total; var low = 0; var high = items.Count - 1;
            while (low < high) { var mid = (low + high) / 2; if (target < cumulative[mid]) high = mid; else low = mid + 1; }
            result[i] = items[low];
        }
        return result;
    }
}
