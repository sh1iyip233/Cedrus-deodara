using System.Globalization;
using NldServer.Json;

namespace NldServer.Random;

// Pure random/pity kernel, exercised by G1 against raffle.roll_with_pity.
// File loading, request validation, tickets, POINT and persistence belong to phase 2/3.
public sealed class GachaRoller(PythonRandom random)
{
    public sealed record Result(long[] Ids, int[] Stars);
    public Result RollWithPity(OrderedMap pool, long gid, int count, OrderedMap save, OrderedMap? allConfig = null)
    {
        var pity = (OrderedMap)save.SetDefault("rafflePity", new OrderedMap())!;
        var key = gid.ToString(CultureInfo.InvariantCulture);
        var limit = pool.Int("pityLimit", 60); var first = pool.Int("firstPityLimit", limit); var group = pool.Int("gachaGroup");
        if (pity.Get(key) is not OrderedMap)
        {
            var groupKey = $"_group_{group}_pityLeft";
            var inherited = group is 2 or 3 or 5 && J.IsInteger(pity.Get(groupKey));
            pity[key] = new OrderedMap { ["pityLeft"] = inherited ? J.Int(pity[groupKey]) : first, ["guaranteedUp"] = false,
                ["totalDraws"] = 0L, ["firstPityDone"] = first == limit };
        }
        var state = pity.Map(key); var ids = new List<long>(); var stars = new List<int>();
        var tiers = J.Truth(pool.Get("five_star")) && J.Truth(pool.Get("four_star")) && J.Truth(pool.Get("three_star"));
        for (var i = 0; i < count; i++)
        {
            var left = state.Int("pityLeft", limit) - 1;
            state["totalDraws"] = state.Int("totalDraws") + 1;
            if (!tiers)
            {
                state["pityLeft"] = Math.Max(1, left);
                var chosen = RollLegacy(pool, 1)[0]; ids.Add(chosen); stars.Add(chosen is 100001 or 100007 ? 5 : 3); continue;
            }
            var rarity = left <= 0 ? 5 : Rarity(random.Random());
            if (rarity == 5)
            {
                state["pityLeft"] = limit; state["firstPityDone"] = true;
                var up = pool.Int("up_character"); var five = pool.List("five_star"); long chosen;
                if (up == 0) { chosen = Pick(five); state["guaranteedUp"] = false; }
                else if (J.Truth(state.Get("guaranteedUp"))) { chosen = up; state["guaranteedUp"] = false; }
                else if (random.Random() < 0.5) { chosen = up; state["guaranteedUp"] = false; }
                else
                {
                    state["guaranteedUp"] = true;
                    var nonUp = five.Where(row => J.Int(((List<object?>)row!)[0]) != up).ToList();
                    chosen = Pick(nonUp.Count > 0 ? nonUp : five);
                }
                ids.Add(chosen); stars.Add(5);
            }
            else { state["pityLeft"] = left; ids.Add(Pick(pool.List(rarity == 4 ? "four_star" : "three_star"))); stars.Add(rarity); }
        }
        if (allConfig is { Count: > 0 } && group is 2 or 3 or 5) SyncGroupPity(allConfig, save, gid, state.Int("pityLeft"), group is 2 or 3);
        return new(ids.ToArray(), stars.ToArray());
    }
    public long[] RollLegacy(OrderedMap pool, int count)
    {
        if (pool.Get("pool") is not List<object?> table || table.Count == 0) return [];
        var ids = table.Select(row => J.Int(((List<object?>)row!)[0])).ToArray();
        var weights = table.Select(row => (double)Math.Max(0, J.Int(((List<object?>)row!)[1]))).ToArray();
        return weights.Sum() <= 0 ? Enumerable.Range(0, Math.Max(0, count)).Select(_ => random.Choice(ids)).ToArray() : random.Choices(ids, weights, count);
    }
    private long Pick(List<object?> table) => random.Choices(table.Select(row => J.Int(((List<object?>)row!)[0])).ToArray(),
        table.Select(row => (double)J.Int(((List<object?>)row!)[1])).ToArray(), 1)[0];
    private static int Rarity(double value) => value < 0.03 ? 5 : value < 0.33 ? 4 : 3;
    public static void SyncGroupPity(OrderedMap config, OrderedMap save, long gid, long left, bool resetOtherUp)
    {
        var pools = config.Map("pools"); var key = gid.ToString(CultureInfo.InvariantCulture); var group = pools.Map(key).Int("gachaGroup");
        if (group is not (2 or 3 or 5)) return;
        var pity = (OrderedMap)save.SetDefault("rafflePity", new OrderedMap())!;
        pity[$"_group_{group}_pityLeft"] = left;
        foreach (var (otherId, value) in pools)
            if (((OrderedMap)value!).Int("gachaGroup") == group && pity.Get(otherId) is OrderedMap state)
            {
                state["pityLeft"] = left;
                if (resetOtherUp && otherId != key) state["guaranteedUp"] = false;
            }
    }
}
