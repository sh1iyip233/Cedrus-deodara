using NldServer.Json;

namespace NldServer.Domain;

public static class StateAccess
{
    private static readonly AsyncLocal<int> HeldDepth = new();
    public static SemaphoreSlim Gate { get; } = new(1, 1);
    public static bool IsHeldByCurrentFlow => HeldDepth.Value > 0;
    public static T Run<T>(Func<T> operation)
    {
        Gate.Wait();
        HeldDepth.Value++;
        try { return operation(); }
        finally
        {
            HeldDepth.Value--;
            Gate.Release();
        }
    }
    public static void Run(Action operation) => Run(() => { operation(); return true; });
    public static async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        HeldDepth.Value++;
        try { return await operation(); }
        finally
        {
            HeldDepth.Value--;
            Gate.Release();
        }
    }
    internal static T Clone<T>(T value) => (T)PyJson.Loads(PyJson.Dumps(value))!;

    /// <summary>保留的历史存档份数。每次写盘轮转一份，超过就丢最旧的。</summary>
    public const int BackupSlots = 8;

    internal static void WriteAtomic(string path, object? value, int indent = 1)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            PyJson.WriteFile(temporary, value, indent);
            if (File.Exists(path))
            {
                // File.Replace 原子地把旧文件挪成 .1，新文件顶上，不会出现「写到一半」的状态。
                RotateBackups(path);
                File.Replace(temporary, path, path + ".1");
            }
            else File.Move(temporary, path);
        }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } }
    }

    /// <summary>
    /// 把 savestate.json.1 .. .N-1 依次后移一位，为即将被替换的当前存档腾出 .1。
    /// 只在写盘路径上跑，失败不影响主流程（备份是尽力而为，主写入必须成功）。
    /// </summary>
    private static void RotateBackups(string path)
    {
        try
        {
            var oldest = path + "." + BackupSlots;
            if (File.Exists(oldest)) File.Delete(oldest);
            for (var slot = BackupSlots - 1; slot >= 1; slot--)
            {
                var from = path + "." + slot;
                if (!File.Exists(from)) continue;
                var to = path + "." + (slot + 1);
                if (File.Exists(to)) File.Delete(to);
                File.Move(from, to);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
