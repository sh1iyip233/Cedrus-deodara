using NldServer.Json;

namespace NldServer;

public interface IRequestClock : IClock
{
    void BeginRequest(int connection, uint sequence, int mid);
}

// Test injection only, selected by NLD_TEST_CLOCK_FILE; normal launches use SystemClock.
// The oracle keeps its real clock. Only observed per-request times are replayed here.
public sealed class RequestReplayClock(string path) : IRequestClock
{
    private readonly object gate = new();
    private OrderedMap? plan;
    private long? current;
    public DateTimeOffset UtcNow
    {
        get { lock (gate) return current is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : DateTimeOffset.UtcNow; }
    }
    public void BeginRequest(int connection, uint sequence, int mid)
    {
        lock (gate)
        {
            plan ??= (OrderedMap)PyJson.ReadFile(path)!;
            var key = $"{connection}:{sequence}";
            if (plan.Map("requests").Get(key) is not OrderedMap request || request.Int("mid") != mid)
                throw new InvalidDataException($"Clock plan has no matching request {key} mid={mid}");
            current = request.Int("unixSeconds");
        }
    }
}
