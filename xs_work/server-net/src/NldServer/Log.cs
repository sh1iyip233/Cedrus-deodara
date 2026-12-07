using System.Globalization;
using System.Text;

namespace NldServer;

public sealed class Log(string? path, IClock clock, TextWriter? console = null, TimeZoneInfo? timeZone = null) : IDisposable
{
    public sealed record Entry(long Seq, string Line);
    private const int RingCapacity = 500;

    private readonly object gate = new();
    private readonly TextWriter output = console ?? Console.Out;
    private readonly Queue<Entry> recent = new(RingCapacity);
    private long nextSeq;
    private StreamWriter? file;
    public void Write(string message)
    {
        lock (gate)
        {
            string line;
            try { line = TimeZoneInfo.ConvertTime(clock.UtcNow, timeZone ?? TimeZoneInfo.Local).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message; }
            catch { return; }
            var seq = ++nextSeq;
            if (recent.Count >= RingCapacity) recent.Dequeue();
            recent.Enqueue(new Entry(seq, line));
            try { output.WriteLine(line); output.Flush(); } catch { }
            try
            {
                if (path is null) return;
                file ??= new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                file.WriteLine(line);
            }
            catch { try { file?.Dispose(); } catch { } file = null; }
        }
    }

    public Entry[] ReadRecent(int limit = 200, long afterSeq = 0, string? keyword = null)
    {
        lock (gate)
        {
            IEnumerable<Entry> query = recent;
            if (afterSeq > 0) query = query.Where(e => e.Seq > afterSeq);
            if (!string.IsNullOrWhiteSpace(keyword))
                query = query.Where(e => e.Line.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            var list = query.ToArray();
            if (limit > 0 && list.Length > limit)
                return list[^limit..];
            return list;
        }
    }

    public void Dispose() { lock (gate) { try { file?.Dispose(); } catch { } file = null; } }
}
