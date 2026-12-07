namespace NldServer;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
    long UnixSeconds => UtcNow.ToUnixTimeSeconds();
    long UnixMilliseconds => UtcNow.ToUnixTimeMilliseconds();
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
