using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class CharacterUpgradeChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "character-account";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        // Readable rows: stat rows are ignored, UpgradeCost rows price unit:1000 and chief:0 up to level 3.
        var readable = new JArray(
            new JObject { ["UnitKey"] = "U1", ["Tier"] = "Normal", ["RecordType"] = "Stat" },
            Cost("unit:1000", 2, "UpgradeTokenA", 5), Cost("unit:1000", 3, "Gold", 300),
            Cost("chief:0", 2, "Diamond", 7), Cost("chief:0", 3, "Diamond", 9));
        var outgame = new JArray(new JObject { ["Key"] = "DeckUpgrade.MaxLevel", ["Value"] = "3" });
        Func<string, JArray> charts = name => name.EndsWith("UnitBaseStats") ? readable : name.EndsWith("OutgameBalance") ? outgame : null;

        var prices = CharacterUpgrade.ParsePrices(readable);
        Check(prices != null && prices.Count == 4 && prices["unit:1000/2"] == new CharacterPrice("UpgradeTokenA", 5), "Readable cost rows parse");
        var config = new JObject { ["SchemaVersion"] = 1, ["UpgradeCosts"] = new JArray(new JObject
            { ["Id"] = "unit:1000", ["TargetLevel"] = 2, ["ItemId"] = "Gold", ["Amount"] = 40 }) }.ToString();
        var payload = Payload(config);
        Check(CharacterUpgrade.ParsePrices(payload)?["unit:1000/2"] == new CharacterPrice("Gold", 40), "Payload chart parses with checksum");
        payload[0]["Sha256"] = new string('0', 64);
        Check(CharacterUpgrade.ParsePrices(payload) == null, "Checksum mismatch rejects the chart");
        Check(CharacterUpgrade.ParsePrices(new JArray(Cost("unit:1000", 2, "Essence", 5))) == null, "Unknown currency rejects the chart");
        Check(CharacterUpgrade.ReadMaxLevel(new JArray()) == 20 && CharacterUpgrade.ReadMaxLevel(outgame) == 3, "Max level from OutgameBalance, app default when absent");

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        await service.CommitAsync(owner, new EconomyPlan("seed-character", "open_account_dev", "seed", Diamond: 10, Gold: 1000, Essence: 8,
            Items: new Dictionary<string, int> { ["unit:1000"] = 1 }), allowNewAccount: true);
        Task<JObject> Send(string id, int target, Func<string, JArray> read = null) => CharacterUpgrade.ApplyAsync(service, owner,
            new JObject { ["characterId"] = id, ["targetLevel"] = target }, "DEV", read ?? charts);

        var first = await Send("unit:1000", 2);
        var state = await store.ReadState(owner);
        Check((string)first["status"] == "committed" && state.Essence == 3 && (int)first["snapshot"]["characters"]["unit:1000"]["level"] == 2,
            "Level 2 costs 5 upgrade tokens and the snapshot returns the level");
        var replay = await Send("unit:1000", 2);
        Check((string)replay["status"] == "committed" && (await store.ReadState(owner)).Essence == 3, "Retry of the same level is not charged twice");
        Check((string)(await Send("unit:1000", 3))["status"] == "committed" && (await store.ReadState(owner)).Gold == 700, "Level 3 costs gold");
        Check((string)(await Send("unit:1000", 4))["status"] == "upgrade_rejected", "Above the chart max level is rejected");
        Check((string)(await Send("unit:2000", 2))["status"] == "upgrade_rejected", "A character without a price row is rejected");
        Check((string)(await Send("chief:0", 3))["status"] == "upgrade_rejected"
            && (await store.ReadState(owner)).Diamond == 10, "Skipping a level is rejected without charge");
        Check((string)(await Send("chief:0", 2))["status"] == "committed" && (await store.ReadState(owner)).Diamond == 3, "Default chief is always owned");
        Check((string)(await Send("chief:0", 3))["status"] == "insufficient_balance"
            && (await store.ReadState(owner)).Diamond == 3
            && (int)JObject.Parse((await store.ReadState(owner)).Characters)["chief:0"]["level"] == 2, "Shortfall changes nothing");

        // 이후 추가될 캐릭터 필드는 강화가 지우지 않는다.
        var keep = await store.ReadState(owner);
        var stored = JObject.Parse(keep.Characters);
        stored["unit:1000"]["stars"] = 2;
        keep.Characters = stored.ToString();
        var extended = CharacterUpgrade.Apply(keep, new CharacterLevelUp("unit:1000", 4, 5, new CharacterPrice("Gold", 1)));
        var after = JObject.Parse(keep.Characters)["unit:1000"];
        Check(extended == null && (int)after["level"] == 4 && (int)after["stars"] == 2, "Upgrade keeps other character fields");
        keep.Characters = "{\"unit:1000\":3}";
        Check(CharacterUpgrade.Apply(keep, new CharacterLevelUp("unit:1000", 4, 5, new CharacterPrice("Gold", 1))) == "character_state_invalid",
            "Non-object character entry is rejected");

        var other = "character-unowned";
        await service.CommitAsync(other, new EconomyPlan("seed-unowned", "open_account_dev", "seed", Essence: 50), allowNewAccount: true);
        var unowned = await CharacterUpgrade.ApplyAsync(service, other, new JObject { ["characterId"] = "unit:1000", ["targetLevel"] = 2 }, "DEV", charts);
        Check((string)unowned["status"] == "character_not_owned" && (await store.ReadState(other)).Essence == 50, "Unowned character cannot be upgraded");
        Check((string)(await Send("unit:1000", 4, _ => null))["status"] == "catalog_unavailable", "Missing chart is retryable");
        Check((string)(await CharacterUpgrade.ApplyAsync(service, owner, new JObject { ["characterId"] = "unit:01", ["targetLevel"] = 2 }, "DEV", charts))["status"]
            == "invalid_request", "Non-canonical ID is invalid");
        Check((string)(await CharacterUpgrade.ApplyAsync(service, owner, new JObject { ["characterId"] = "unit:1000", ["targetLevel"] = "2" }, "DEV", charts))["status"]
            == "invalid_request", "String level is invalid");

        Console.WriteLine($"PASS {passed} character upgrade checks");
    }

    private static JObject Cost(string id, int level, string item, int amount) => new()
        { ["RecordType"] = "UpgradeCost", ["CharacterKey"] = id, ["TargetLevel"] = level.ToString(), ["ItemKey"] = item, ["Amount"] = amount.ToString() };

    private static JArray Payload(string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string text = Convert.ToBase64String(bytes);
        var parts = Enumerable.Range(0, (text.Length + 99) / 100).Select(i => text.Substring(i * 100, Math.Min(100, text.Length - i * 100))).ToArray();
        return new JArray(parts.Select((part, i) => new JObject
        {
            ["SchemaVersion"] = "1", ["PartCount"] = parts.Length.ToString(), ["PartIndex"] = i.ToString(),
            ["ReleaseKey"] = "r1", ["Sha256"] = hash, ["Encoding"] = "Base64", ["Payload"] = part
        }));
    }
}
