using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BackEnd;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

// Permanent upgrade (research) batches. The client sends only the ordered node steps it already showed;
// costs and unlock rules come from the applied ResearchBalance chart and are re-evaluated on every commit attempt.
internal sealed record ResearchNode(string Id, int MaxLevel, bool Purchasable, int BaseCost, int CostStep, string[] Parents,
    bool RequireAnyParent, bool RequireAllParentsMax, int RequiredTotalLevel, string ExclusiveGroup);

internal sealed record ResearchStep(bool Reset, string Tree, string Node);

internal sealed record ResearchBatch(IReadOnlyDictionary<string, List<ResearchNode>> Trees, IReadOnlyList<ResearchStep> Steps);

internal static class ResearchUpgrade
{
    internal const string Action = "upgrade_batch";
    internal const int MaxSteps = 200;
    private const int MaxIdLength = 64;

    internal static string ChartName(string environment) => environment == "LIVE" ? "LIVE_ResearchBalance" : "DEV_ResearchBalance";

    internal static async Task<JObject> ApplyAsync(EconomyService economy, string owner, JObject request, string environment,
        Func<string, JArray> readChart = null)
    {
        var steps = ReadSteps(request["steps"]);
        if (steps == null || !Guid.TryParseExact((string)request["batchId"], "N", out var id) || id == Guid.Empty)
            return EconomyService.Status("invalid_request");
        string key = EconomyService.RequestKey(owner, id);
        string input = EconomyService.HashParts(steps.SelectMany(s => new[] { s.Reset ? "reset" : "up", s.Tree, s.Node }).ToArray());
        var previous = await economy.ReadOperationAsync(key);
        if (previous != null) return await economy.ReplayAsync(previous, owner, Action, input);

        var rows = (readChart ?? ReadChart)(ChartName(environment));
        var trees = rows == null ? null : Parse(rows);
        if (trees == null) return EconomyService.Status("catalog_unavailable");
        return await economy.CommitAsync(owner, new EconomyPlan(key, Action, input, Research: new ResearchBatch(trees, steps)));
    }

    // The Unity SDK Param carries the steps as one JSON string; a JSON array is accepted as well.
    internal static List<ResearchStep> ReadSteps(JToken token)
    {
        if (token?.Type == JTokenType.String)
        {
            try { token = JArray.Parse((string)token); }
            catch (JsonException) { return null; }
        }
        if (token is not JArray array || array.Count is < 1 or > MaxSteps) return null;
        var steps = new List<ResearchStep>(array.Count);
        foreach (var entry in array)
        {
            if (entry is not JObject step || step["op"]?.Type != JTokenType.String
                || step["tree"]?.Type != JTokenType.String || step["node"]?.Type != JTokenType.String) return null;
            string op = (string)step["op"], tree = (string)step["tree"], node = (string)step["node"];
            if (op is not ("up" or "reset") || tree.Length is < 1 or > MaxIdLength || node.Length is < 1 or > MaxIdLength) return null;
            steps.Add(new ResearchStep(op == "reset", tree, node));
        }
        return steps;
    }

    // Mirrors ResearchProgress: unlock, choice blocking, cost and choice reset. Returns null on success.
    internal static string Apply(EconomyState state, ResearchBatch batch)
    {
        JObject saved;
        try { saved = JObject.Parse(string.IsNullOrEmpty(state.Upgrades) ? "{}" : state.Upgrades); }
        catch (JsonException) { return "upgrade_state_invalid"; }
        long cost = 0;
        foreach (var step in batch.Steps)
        {
            if (!batch.Trees.TryGetValue(step.Tree, out var nodes)) return "upgrade_rejected";
            var levels = saved[step.Tree] as JObject;
            if (saved[step.Tree] != null && levels == null) return "upgrade_state_invalid";
            if (levels == null) saved[step.Tree] = levels = new JObject();
            var node = nodes.FirstOrDefault(n => n.Id == step.Node);
            if (node == null) return "upgrade_rejected";
            if (step.Reset)
            {
                if (!ResetChoice(nodes, levels, node)) return "upgrade_rejected";
                continue;
            }
            int level = Level(levels, node);
            if (!node.Purchasable || level >= node.MaxLevel || IsBlockedByChoice(nodes, levels, node) || !IsUnlocked(nodes, levels, node))
                return "upgrade_rejected";
            cost += node.BaseCost + (long)node.CostStep * level;
            levels[node.Id] = level + 1;
        }
        foreach (var tree in saved.Properties().ToList())
            if (tree.Value is JObject levels && !levels.HasValues) tree.Remove();
        if (cost > state.Gold) return "insufficient_balance";
        string json = saved.ToString(Formatting.None);
        if (Encoding.UTF8.GetByteCount(json) > EconomyService.StringColumnByteLimit) return "upgrade_limit";
        state.Gold -= (int)cost;
        state.Upgrades = json;
        return null;
    }

    private static int Level(JObject levels, ResearchNode node)
    {
        if (node == null || levels[node.Id] is not JValue { Type: JTokenType.Integer } value) return 0;
        long level = (long)value;
        return level <= 0 ? 0 : (int)Math.Min(level, node.MaxLevel);
    }

    private static bool IsUnlocked(List<ResearchNode> nodes, JObject levels, ResearchNode node)
    {
        if (node.RequiredTotalLevel > 0 && nodes.Sum(n => Level(levels, n)) < node.RequiredTotalLevel) return false;
        if (node.Parents.Length == 0) return true;
        var parents = node.Parents.Select(id => nodes.FirstOrDefault(n => n.Id == id)).ToArray();
        // Two branches that can be taken together merge once each has one level; choice merges keep the MAX rule.
        if (!node.RequireAllParentsMax && parents.Length == 2 && parents[0] != null && parents[1] != null
            && (string.IsNullOrEmpty(parents[0].ExclusiveGroup) || parents[0].ExclusiveGroup != parents[1].ExclusiveGroup))
            return parents.All(p => Level(levels, p) >= 1);
        bool any = false, all = true;
        foreach (var parent in parents)
        {
            bool maxed = parent != null && Level(levels, parent) >= parent.MaxLevel;
            any |= maxed;
            all &= maxed;
        }
        return !node.RequireAllParentsMax && node.RequireAnyParent ? any : all;
    }

    private static bool IsBlockedByChoice(List<ResearchNode> nodes, JObject levels, ResearchNode node) =>
        !string.IsNullOrEmpty(node.ExclusiveGroup) && Level(levels, node) == 0
        && nodes.Any(o => o != node && o.ExclusiveGroup == node.ExclusiveGroup && Level(levels, o) > 0);

    private static bool ResetChoice(List<ResearchNode> nodes, JObject levels, ResearchNode node)
    {
        if (string.IsNullOrEmpty(node.ExclusiveGroup)) return false;
        var reset = new HashSet<string>(StringComparer.Ordinal);
        foreach (var other in nodes)
            if (other.ExclusiveGroup == node.ExclusiveGroup && Level(levels, other) > 0) Collect(nodes, other.Id, reset);
        if (reset.Count == 0) return false;
        foreach (string id in reset) levels.Remove(id);
        return true;
    }

    private static void Collect(List<ResearchNode> nodes, string id, HashSet<string> result)
    {
        if (!result.Add(id)) return;
        foreach (var child in nodes)
            if (child.Parents.Contains(id)) Collect(nodes, child.Id, result);
    }

    internal static JArray ReadChart(string chartName)
    {
        var list = Backend.CDN.Content.Table.Get();
        if (!list.IsSuccess()) return null;
        var tables = list.GetContentTableItemList().Where(x => x.chartName == chartName).ToList();
        if (tables.Count != 1 || string.IsNullOrEmpty(tables[0].selectedChartFileId) || tables[0].selectedChartFileId == "0") return null;
        var download = Backend.CDN.Content.Get(tables);
        if (!download.IsSuccess()) return null;
        var charts = download.GetContentDictionarySortByChartId();
        if (!charts.TryGetValue(tables[0].chartId, out var chart) || chart.selectedChartFileId != tables[0].selectedChartFileId
            || !string.IsNullOrEmpty(chart.errorString)) return null;
        // Keep date-like cell text as text, as the client parser does.
        using var reader = new JsonTextReader(new System.IO.StringReader(chart.contentJson.ToJson())) { DateParseHandling = DateParseHandling.None };
        return JArray.Load(reader);
    }

    // Accepts the flat upload rows and the readable Node/Parent rows the client parser accepts. Any malformed row rejects the chart.
    internal static Dictionary<string, List<ResearchNode>> Parse(JArray rows)
    {
        if (rows.Count is 0 or > 20000 || rows.Any(r => r is not JObject)) return null;
        if (rows[0]["RecordType"] != null && (rows = Flatten(rows)) == null) return null;
        var trees = new Dictionary<string, List<ResearchNode>>(StringComparer.Ordinal);
        foreach (JObject row in rows)
        {
            string Text(string name) => row[name]?.Type is JTokenType.String or JTokenType.Integer or JTokenType.Float or JTokenType.Boolean
                ? Convert.ToString(((JValue)row[name]).Value, CultureInfo.InvariantCulture) : null;
            bool Int(string name, int min, int max, out int value) =>
                int.TryParse(Text(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
            bool? Bool(string name) => Text(name) switch { "true" or "True" or "1" => true, "false" or "False" or "0" => false, _ => null };

            string tree = Text("TreeKey"), id = Text("NodeId"), costItem = Text("CostItemId") ?? "", group = Text("ExclusiveGroup") ?? "";
            string schema = Text("SchemaVersion");
            if (schema != null && schema != "1") return null;
            bool? any = Bool("RequireAnyParent");
            string allText = Text("RequireAllParentsMax");
            bool? all = string.IsNullOrWhiteSpace(allText) ? false : Bool("RequireAllParentsMax");
            if (string.IsNullOrWhiteSpace(tree) || string.IsNullOrWhiteSpace(id) || tree.Length > MaxIdLength || id.Length > MaxIdLength
                || any == null || all == null
                || !Int("MaxLevel", 1, 1000, out int max) || !Int("BaseCost", 0, int.MaxValue, out int baseCost)
                || !Int("CostStep", 0, int.MaxValue, out int step) || !Int("RequiredTotalLevel", 0, 20000000, out int total)) return null;
            string[] parents;
            try { parents = JArray.Parse(Text("Parents") ?? "").Select(p => p.Type == JTokenType.String ? (string)p : null).ToArray(); }
            catch (JsonException) { return null; }
            if (parents.Any(string.IsNullOrWhiteSpace) || parents.Distinct().Count() != parents.Length) return null;
            bool purchasable = costItem == "Gold" && baseCost >= 1;
            bool preview = tree != "BASIC" && costItem == "" && baseCost == 0 && step == 0;
            if (!purchasable && !preview) return null;
            if (purchasable && baseCost + (long)step * (max - 1) > int.MaxValue) return null;
            if (!trees.TryGetValue(tree, out var nodes)) trees.Add(tree, nodes = new List<ResearchNode>());
            if (nodes.Any(n => n.Id == id)) return null;
            nodes.Add(new ResearchNode(id, max, purchasable, baseCost, step, parents, any.Value, all.Value, total, group));
        }
        foreach (var nodes in trees.Values)
            foreach (var node in nodes)
                if (node.Parents.Any(p => p == node.Id || nodes.All(n => n.Id != p))) return null;
        return trees;
    }

    private static JArray Flatten(JArray rows)
    {
        var nodes = new List<JObject>();
        var parents = new Dictionary<string, SortedDictionary<int, string>>(StringComparer.Ordinal);
        string Cell(JObject row, string name) => row[name] is JValue value ? Convert.ToString(value.Value, CultureInfo.InvariantCulture) : null;
        foreach (JObject row in rows)
        {
            string key = Cell(row, "TreeKey") + "/" + Cell(row, "NodeId");
            switch (Cell(row, "RecordType"))
            {
                case "Node":
                    var node = (JObject)row.DeepClone();
                    node.Remove("RecordType");
                    node["SchemaVersion"] = 1; // The client parser also treats readable rows as schema 1.
                    nodes.Add(node);
                    break;
                case "Parent":
                    // Same as the client: any whole number, including "1.0".
                    if (!double.TryParse(Cell(row, "ParentIndex"), NumberStyles.Float, CultureInfo.InvariantCulture, out double index)
                        || index < 0 || index > int.MaxValue || index != Math.Truncate(index)) return null;
                    if (!parents.TryGetValue(key, out var list)) parents.Add(key, list = new SortedDictionary<int, string>());
                    if (!list.TryAdd((int)index, Cell(row, "ParentNodeId"))) return null;
                    break;
                case "Lane": break;
                default: return null;
            }
        }
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            string key = Cell(node, "TreeKey") + "/" + Cell(node, "NodeId");
            known.Add(key);
            node["Parents"] = new JArray(parents.TryGetValue(key, out var list) ? list.Values.ToArray() : Array.Empty<string>()).ToString(Formatting.None);
        }
        return parents.Keys.All(known.Contains) ? new JArray(nodes) : null;
    }
}
