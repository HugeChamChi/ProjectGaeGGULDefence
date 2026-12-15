using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

// 강화 화면 표시(UpgradeProjection): 응답이 유실된 묶음을 서버 값 위에 다시 더하지 않는지.
internal static class UpgradeProjectionChecks
{
    internal static Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        static UpgradeStep Up(string node, int cost, int level) => new() { Op = "up", Tree = "BASIC", Node = node, Cost = cost, Level = level };
        static UpgradeStep Character(string id, int cost, int level, string currency) =>
            new() { Op = "character", Character = id, Cost = cost, Level = level, Currency = currency };
        var none = new Dictionary<string, int>();
        var empty = new List<UpgradeStep>();
        var before = JObject.Parse("{\"BASIC\":{\"1-1\":1}}");
        var after = JObject.Parse("{\"BASIC\":{\"1-1\":3}}");
        var sent = new List<UpgradeStep> { Up("1-1", 250, 2), Up("1-1", 300, 3) };
        var waiting = new List<UpgradeStep> { Up("2-1", 150, 1) };

        var shown = UpgradeProjection.Build(before, none, "", "batch", sent, waiting);
        Check(shown.Gold == 700 && shown.Trees["BASIC"]["1-1"] == 3 && shown.Trees["BASIC"]["2-1"] == 1, "Unconfirmed and queued steps are shown with their cost");

        shown = UpgradeProjection.Build(after, none, "batch", "batch", sent, waiting);
        Check(shown.Gold == 150 && shown.Trees["BASIC"]["1-1"] == 3 && shown.Trees["BASIC"]["2-1"] == 1,
            "A batch the server already confirmed is not charged again when its response was lost");
        Check(UpgradeProjection.Build(after, none, "older", "batch", sent, empty).Gold == 550, "A different confirmed batch does not hide this one");
        Check(UpgradeProjection.Build(before, none, null, "", empty, waiting).Gold == 150, "An empty batch ID never counts as confirmed");

        // 선택 초기화가 섞인 묶음: 레벨 비교로는 확정 여부를 알 수 없다.
        var mixed = new List<UpgradeStep>
        {
            Up("a", 100, 1), new() { Op = "reset", Tree = "BASIC", Node = "a", Removed = new List<string> { "a" } }, Up("b", 120, 1)
        };
        shown = UpgradeProjection.Build(new JObject(), none, "", "mix", mixed, empty);
        Check(shown.Gold == 220 && !shown.Trees["BASIC"].ContainsKey("a") && shown.Trees["BASIC"]["b"] == 1, "Reset removes the branch but keeps the paid cost");
        shown = UpgradeProjection.Build(JObject.Parse("{\"BASIC\":{\"b\":1}}"), none, "mix", "mix", mixed, empty);
        Check(shown.Gold == 0 && shown.Trees["BASIC"]["b"] == 1, "A confirmed batch with a reset is not charged again");

        var characters = new List<UpgradeStep> { Character("unit:1000", 40, 2, "Diamond"), Character("unit:1001", 30, 2, "UpgradeTokenA"), Character("chief:1", 20, 2, "Gold") };
        shown = UpgradeProjection.Build(null, none, "", "c", characters, empty);
        Check(shown.Diamond == 40 && shown.Essence == 30 && shown.Gold == 20 && shown.CharacterLevels["unit:1000"] == 2, "Character costs keep their own currency");
        shown = UpgradeProjection.Build(null, new Dictionary<string, int> { ["unit:1000"] = 5 }, "", "c", characters, empty);
        Check(shown.Diamond == 0 && shown.CharacterLevels["unit:1000"] == 5, "A higher server character level is not lowered or charged");

        // 기기 저널은 필드 이름으로 저장된다. 이름이 바뀌면 업데이트 뒤 대기 중인 강화를 잃는다.
        Check(typeof(UpgradeStep).GetFields().Select(field => field.Name).OrderBy(name => name, StringComparer.Ordinal)
            .SequenceEqual(new[] { "Character", "Cost", "Currency", "Level", "Node", "Op", "Removed", "Tree" }), "Journal field names are unchanged");

        Console.WriteLine($"PASS {passed} upgrade projection checks");
        return Task.CompletedTask;
    }
}
