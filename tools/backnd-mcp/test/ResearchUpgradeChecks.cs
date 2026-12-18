using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;
using Newtonsoft.Json.Linq;

internal static class ResearchUpgradeChecks
{
    internal static async Task RunAsync()
    {
        const string owner = "research-account";
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../"));
        var bundled = JArray.Parse(File.ReadAllText(Path.Combine(root, "Assets/WorkSpace/USW/Resources/ResearchBalance.json")));
        var trees = ResearchUpgrade.Parse(bundled);
        Check(trees != null && trees.Count == 3 && trees["BASIC"].Count == 21 && trees["BASIC"].All(n => n.Purchasable),
            "Bundled chart parses with 21 purchasable BASIC nodes");
        Check(trees["CHOICE"].All(n => !n.Purchasable) && trees["LANES"].All(n => !n.Purchasable), "Preview trees are not purchasable");

        var store = new EconomyChecks.Store();
        var service = new EconomyService(store);
        await service.CommitAsync(owner, new EconomyPlan("seed-research", "open_account_dev", "seed", Gold: 10_000), allowNewAccount: true);

        JObject Request(Guid id, params (string Op, string Node)[] steps) => new()
        {
            ["batchId"] = id.ToString("N"),
            ["steps"] = new JArray(steps.Select(s => new JObject { ["op"] = s.Op, ["tree"] = "BASIC", ["node"] = s.Node }))
        };
        Task<JObject> Send(JObject request, JArray chart = null) =>
            ResearchUpgrade.ApplyAsync(service, owner, request, "DEV", _ => chart ?? bundled);

        // 1-1 x3 (200+250+300), 2-1 x1 (150), 2-2 x1 (250): one batch, one revision, server-priced.
        var batch = Guid.NewGuid();
        var first = await Send(Request(batch, ("up", "1-1"), ("up", "1-1"), ("up", "1-1"), ("up", "2-1"), ("up", "2-2")));
        var state = await store.ReadState(owner);
        Check((string)first["status"] == "committed" && state.Gold == 10_000 - 1150 && state.Revision == 2,
            "Batch is priced by the server chart and committed once");
        Check((int)first["snapshot"]["upgrades"]["BASIC"]["1-1"] == 3 && (int)first["snapshot"]["upgrades"]["BASIC"]["2-2"] == 1,
            "Snapshot returns the committed levels");
        Check((string)first["snapshot"]["upgradeBatchId"] == batch.ToString("N") && ((JObject)first["snapshot"]["upgrades"]).Count == 1,
            "Snapshot names the confirmed batch apart from the trees");

        var replay = await Send(Request(batch, ("up", "1-1"), ("up", "1-1"), ("up", "1-1"), ("up", "2-1"), ("up", "2-2")));
        Check((string)replay["status"] == "committed" && (await store.ReadState(owner)).Gold == 8_850, "Retried batch is not charged twice");
        Check((string)(await Send(Request(batch, ("up", "2-1"))))["status"] == "operation_conflict", "Batch ID cannot carry different steps");

        var locked = Guid.NewGuid();
        Check((string)(await Send(Request(locked, ("up", "3-1"), ("up", "4-1"))))["status"] == "upgrade_rejected"
            && (await store.ReadState(owner)).Revision == 2, "A locked step rejects the whole batch without changes");
        Check((string)(await Send(Request(locked, ("up", "3-1"), ("up", "4-1"))))["status"] == "upgrade_rejected",
            "Rejection is recorded under the batch ID");
        Check((string)(await Send(Request(Guid.NewGuid(), ("up", "1-1"))))["status"] == "upgrade_rejected", "A maxed node cannot be bought");

        // Two branches that can be taken together merge once each has one level.
        Check((string)(await Send(Request(Guid.NewGuid(), ("up", "2-1"), ("up", "2-1"), ("up", "2-2"), ("up", "2-2"),
            ("up", "3-1"), ("up", "3-2"), ("up", "4-1"))))["status"] == "committed" && (await store.ReadState(owner)).Gold == 6_150,
            "Maxed single parents open children; non-choice merge needs one level on both");

        var poor = await Send(Request(Guid.NewGuid(), Enumerable.Repeat(("up", "4-1"), 4).Append(("up", "S-1")).ToArray()));
        Check((string)poor["status"] == "insufficient_balance" && (await store.ReadState(owner)).Revision == 3, "Gold shortfall changes nothing");

        // Two devices: both valid batches commit; the second is re-evaluated against the first one's levels.
        var stateBefore = await store.ReadState(owner);
        var devices = await Task.WhenAll(Send(Request(Guid.NewGuid(), ("up", "3-1"))), Send(Request(Guid.NewGuid(), ("up", "3-1"))));
        var after = await store.ReadState(owner);
        Check(devices.All(d => (string)d["status"] == "committed")
            && (int)JObject.Parse(after.Upgrades)["BASIC"]["3-1"] == 3 && after.Gold == stateBefore.Gold - 300 - 350,
            "Concurrent batches keep both upgrades at the correct prices");

        Check((string)(await Send(Request(Guid.NewGuid(), ("up", "1-1")), new JArray()))["status"] == "catalog_unavailable",
            "Missing chart is retryable and changes nothing");
        Check((string)(await Send(new JObject { ["batchId"] = Guid.NewGuid().ToString("N"), ["steps"] = new JArray() }))["status"]
            == "invalid_request", "Empty batch is invalid");
        Check((string)(await Send(Request(Guid.NewGuid(), Enumerable.Repeat(("up", "1-1"), ResearchUpgrade.MaxSteps + 1).ToArray())))["status"]
            == "invalid_request", "Oversized batch is invalid");
        Check((string)(await Send(Request(Guid.NewGuid(), ("sell", "1-1"))))["status"] == "invalid_request", "Unknown step is invalid");
        var asText = Request(Guid.NewGuid(), ("up", "4-1"));
        asText["steps"] = asText["steps"].ToString(Newtonsoft.Json.Formatting.None);
        Check((string)(await Send(asText))["status"] == "committed", "Steps sent as one JSON string are accepted");
        Check((string)(await Send(new JObject { ["batchId"] = Guid.NewGuid().ToString("N"), ["steps"] = "not json" }))["status"]
            == "invalid_request", "Malformed step text is invalid");

        // Choice group: A -> {B, C} exclusive, B -> D. Reset frees the group and its descendants without refund.
        JObject Row(string id, string parents, string group = "", int max = 1) => new()
        {
            ["SchemaVersion"] = 1, ["TreeKey"] = "BASIC", ["NodeId"] = id, ["MaxLevel"] = max, ["Parents"] = parents,
            ["RequireAnyParent"] = "false", ["RequiredTotalLevel"] = 0, ["ExclusiveGroup"] = group,
            ["CostItemId"] = "Gold", ["BaseCost"] = 10, ["CostStep"] = 0
        };
        var choice = new JArray(Row("A", "[]"), Row("B", "[\"A\"]", "g"), Row("C", "[\"A\"]", "g"), Row("D", "[\"B\"]"));
        var choiceStore = new EconomyChecks.Store();
        var choiceService = new EconomyService(choiceStore);
        await choiceService.CommitAsync(owner, new EconomyPlan("seed-choice", "open_account_dev", "seed", Gold: 100), allowNewAccount: true);
        JObject Choice(params (string Op, string Node)[] steps) => new()
        {
            ["batchId"] = Guid.NewGuid().ToString("N"),
            ["steps"] = new JArray(steps.Select(s => new JObject { ["op"] = s.Op, ["tree"] = "BASIC", ["node"] = s.Node }))
        };
        Task<JObject> SendChoice(JObject request) => ResearchUpgrade.ApplyAsync(choiceService, owner, request, "DEV", _ => choice);
        Check((string)(await SendChoice(Choice(("up", "A"), ("up", "B"), ("up", "D"))))["status"] == "committed", "Choice branch taken");
        Check((string)(await SendChoice(Choice(("up", "C"))))["status"] == "upgrade_rejected", "Other side of a choice is blocked");
        var swapped = await SendChoice(Choice(("reset", "C"), ("up", "C")));
        var levels = (JObject)swapped["snapshot"]["upgrades"]["BASIC"];
        Check((string)swapped["status"] == "committed" && levels["B"] == null && levels["D"] == null && (int)levels["C"] == 1
            && (await choiceStore.ReadState(owner)).Gold == 60, "Reset clears the chosen branch and descendants without refund");
        Check((string)(await SendChoice(Choice(("reset", "A"))))["status"] == "upgrade_rejected", "Reset needs a choice group");

        // Readable Node/Parent rows parse to the same tree as the flat upload.
        var readable = new JArray(bundled.OfType<JObject>().Where(r => (string)r["TreeKey"] == "BASIC").SelectMany(r =>
        {
            var node = (JObject)r.DeepClone();
            node.Remove("Parents");
            node["RecordType"] = "Node";
            var rows = new JArray(node);
            var parents = JArray.Parse((string)r["Parents"]);
            for (int i = 0; i < parents.Count; i++)
                rows.Add(new JObject { ["RecordType"] = "Parent", ["TreeKey"] = "BASIC", ["NodeId"] = r["NodeId"], ["ParentIndex"] = i, ["ParentNodeId"] = parents[i] });
            return rows;
        }));
        var fromReadable = ResearchUpgrade.Parse(readable);
        Check(fromReadable != null && fromReadable["BASIC"].Select(n => n.Id + ":" + string.Join(",", n.Parents)).SequenceEqual(
            trees["BASIC"].Select(n => n.Id + ":" + string.Join(",", n.Parents))), "Readable chart rows match flat rows");

        var loose = (JArray)readable.DeepClone();
        foreach (var row in loose.OfType<JObject>())
        {
            if ((string)row["RecordType"] == "Parent") row["ParentIndex"] = row["ParentIndex"] + ".0";
            else row["SchemaVersion"] = "readable";
        }
        Check(ResearchUpgrade.Parse(loose)?["BASIC"].Count == 21, "Readable rows accept what the client parser accepts");

        var broken = (JArray)bundled.DeepClone();
        broken[0]["Parents"] = "[\"missing\"]";
        Check(ResearchUpgrade.Parse(broken) == null, "Unknown parent rejects the chart");
        var free = (JArray)bundled.DeepClone();
        free.OfType<JObject>().First(r => (string)r["TreeKey"] == "BASIC")["BaseCost"] = 0;
        Check(ResearchUpgrade.Parse(free) == null, "BASIC node without a gold cost rejects the chart");

        // Character steps ride the same batch: one commit, server prices per currency, whole batch rejected together.
        JObject Cost(string id, int level, string item, int amount) => new()
            { ["RecordType"] = "UpgradeCost", ["CharacterKey"] = id, ["TargetLevel"] = level.ToString(), ["ItemKey"] = item, ["Amount"] = amount.ToString() };
        var costs = new JArray(Cost("unit:1000", 2, "UpgradeTokenA", 5), Cost("unit:1000", 3, "Gold", 300), Cost("unit:1000", 4, "Gold", 1),
            Cost("unit:1004", 2, "Gold", 10), Cost("chief:0", 2, "Diamond", 7), Cost("chief:0", 3, "Diamond", 9));
        var outgame = new JArray(new JObject { ["Key"] = "DeckUpgrade.MaxLevel", ["Value"] = "3" });
        Func<string, JArray> Charts(JArray research = null, JArray unitStats = null) => name =>
            name.EndsWith("ResearchBalance") ? research : name.EndsWith("UnitBaseStats") ? unitStats : name.EndsWith("OutgameBalance") ? outgame : null;
        JObject Steps(params JObject[] steps) => new() { ["batchId"] = Guid.NewGuid().ToString("N"), ["steps"] = new JArray(steps) };
        JObject Up(string node) => new() { ["op"] = "up", ["tree"] = "BASIC", ["node"] = node };
        JObject Level(string character, JToken level) => new() { ["op"] = "character", ["character"] = character, ["level"] = level };

        var mixedStore = new EconomyChecks.Store();
        var mixedService = new EconomyService(mixedStore);
        await mixedService.CommitAsync(owner, new EconomyPlan("seed-mixed", "open_account_dev", "seed", Diamond: 10, Gold: 10_000, Essence: 8,
            Items: new Dictionary<string, int> { ["unit:1000"] = 1 }), allowNewAccount: true);
        Task<JObject> SendMixed(JObject request, Func<string, JArray> read = null) =>
            ResearchUpgrade.ApplyAsync(mixedService, owner, request, "DEV", read ?? Charts(bundled, costs));

        var mixed = Steps(Up("1-1"), Level("unit:1000", 2), Level("unit:1000", 3), Level("chief:0", 2));
        var mixedResult = await SendMixed(mixed);
        var mixedState = await mixedStore.ReadState(owner);
        Check((string)mixedResult["status"] == "committed" && mixedState.Revision == 2 && mixedState.Gold == 10_000 - 200 - 300
            && mixedState.Essence == 3 && mixedState.Diamond == 3, "Research and character steps commit once at server prices per currency");
        Check((int)mixedResult["snapshot"]["characters"]["unit:1000"]["level"] == 3 && (int)mixedResult["snapshot"]["characters"]["chief:0"]["level"] == 2
            && (int)mixedResult["snapshot"]["upgrades"]["BASIC"]["1-1"] == 1, "Snapshot returns character and research levels");
        Check((string)(await SendMixed(mixed))["status"] == "committed" && (await mixedStore.ReadState(owner)).Revision == 2,
            "Retried mixed batch is not charged twice");
        Check((string)(await SendMixed(Steps(Up("1-1"), Level("unit:1000", 4))))["status"] == "upgrade_rejected"
            && (await mixedStore.ReadState(owner)).Revision == 2, "A character step above the max level rejects the research steps too");
        Check((string)(await SendMixed(Steps(Level("chief:0", 2))))["status"] == "upgrade_rejected", "A stale target level is rejected");
        Check((string)(await SendMixed(Steps(Level("unit:1004", 2))))["status"] == "character_not_owned"
            && (await mixedStore.ReadState(owner)).Gold == 9_500, "An unowned character is rejected without charge");
        Check((string)(await SendMixed(Steps(Level("unit:2000", 2))))["status"] == "upgrade_rejected", "A character without a price row is rejected");
        Check((string)(await SendMixed(Steps(Level("unit:1000", 3)), Charts(bundled, null)))["status"] == "catalog_unavailable",
            "Missing character chart is retryable");
        Check((string)(await SendMixed(Steps(Level("unit:01", 2))))["status"] == "invalid_request"
            && (string)(await SendMixed(Steps(Level("unit:1000", "3"))))["status"] == "invalid_request"
            && (string)(await SendMixed(Steps(Level("unit:1000", 1))))["status"] == "invalid_request", "Malformed character steps are invalid");

        const string tight = "research-tight";
        await mixedService.CommitAsync(tight, new EconomyPlan("seed-tight", "open_account_dev", "seed", Gold: 400, Essence: 5,
            Items: new Dictionary<string, int> { ["unit:1000"] = 1 }), allowNewAccount: true);
        var noResearch = Charts(null, costs);
        Check((string)(await ResearchUpgrade.ApplyAsync(mixedService, tight, Steps(Level("unit:1000", 2)), "DEV", noResearch))["status"] == "committed",
            "A character-only batch does not need the research chart");
        Check((string)(await ResearchUpgrade.ApplyAsync(mixedService, tight, Steps(Up("1-1"), Level("unit:1000", 3)), "DEV", Charts(bundled, costs)))["status"]
            == "insufficient_balance" && (await mixedStore.ReadState(tight)).Gold == 400, "Research and character gold are checked together");

        // A refund can leave gold negative; a diamond-priced character step must still commit.
        const string refunded = "research-refunded";
        await mixedService.CommitAsync(refunded, new EconomyPlan("seed-refunded", "open_account_dev", "seed", Diamond: 10), allowNewAccount: true);
        (await mixedStore.ReadState(refunded)).Gold = -50;
        var diamondOnly = await ResearchUpgrade.ApplyAsync(mixedService, refunded, Steps(Level("chief:0", 2)), "DEV", noResearch);
        var afterRefund = await mixedStore.ReadState(refunded);
        Check((string)diamondOnly["status"] == "committed" && afterRefund.Diamond == 3 && afterRefund.Gold == -50,
            "Negative gold does not block a diamond character step");

        Console.WriteLine($"PASS {passed} research upgrade checks");
    }
}
