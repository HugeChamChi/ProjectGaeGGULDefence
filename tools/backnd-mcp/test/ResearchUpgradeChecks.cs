using System;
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

        Console.WriteLine($"PASS {passed} research upgrade checks");
    }
}
