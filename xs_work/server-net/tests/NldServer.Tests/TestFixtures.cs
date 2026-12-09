using System.Security.Cryptography;
using System.Text;
using NldServer.Json;

namespace NldServer.Tests;

internal static class TestFixtures
{
    private static string? frozenGacha;
    private static string Golden(string root, string file) => Path.Combine(root, "tests", "golden", file);

    // G2 already includes the frozen G1–G3 gacha input, with normalized line endings.
    public static string FrozenGacha(string root) => frozenGacha ??= LoadFrozenGacha(root);

    private static string LoadFrozenGacha(string root)
    {
        var cases = (List<object?>)PyJson.ReadFile(Golden(root, "g2/gacha-files.json"))!;
        return cases.Cast<OrderedMap>().Single(row => row.Str("name") == "real").Str("input").Replace("\n", "\r\n");
    }

    public static void WriteEmptyMailbox(string dataDir) =>
        File.WriteAllText(Path.Combine(dataDir, "mails.json"), "{\"mails\":[]}");

    public static void VerifyOracleHashes(string root, OrderedMap provenance)
    {
        var baseline = Path.Combine(root, "..", provenance.Str("baseline"));
        foreach (var (path, expected) in provenance.Map("oracleSha256"))
        {
            var relative = path.Replace('\\', '/');
            byte[] bytes;
            if (relative == "server/gacha.json")
                bytes = Encoding.UTF8.GetBytes(FrozenGacha(root));
            else if (relative == "server/savestate.json")
                bytes = File.ReadAllBytes(Golden(root, "savestate.golden.json"));
            else if (relative == "server/mails.json")
                bytes = File.ReadAllBytes(Golden(root, "mails.golden.json"));
            else if (relative.StartsWith("context/xs_work/capture/", StringComparison.Ordinal))
                bytes = File.ReadAllBytes(Path.Combine(root, "..", relative["context/xs_work/".Length..]));
            else if (Directory.Exists(baseline))
                bytes = File.ReadAllBytes(Path.Combine(baseline, relative));
            else
                continue; // Original Python source is available only in the historical migration backup.

            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals((string)expected!, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Oracle hash mismatch: " + path);
        }
    }
}
