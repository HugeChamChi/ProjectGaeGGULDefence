using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

/// <summary>강화 대기열의 단계 하나(연구·캐릭터). 기기 저널에 필드 이름으로 저장되므로 이름을 바꾸지 않는다.</summary>
[Serializable]
internal sealed class UpgradeStep
{
    public string Op;
    public string Tree;
    public string Node;
    public int Cost;
    public int Level;
    public List<string> Removed = new();
    public string Character; // Op "character": 캐릭터 ID(unit:1000). Level은 목표 레벨
    public string Currency;  // Op "character": Gold/Diamond/UpgradeTokenA. 연구는 항상 골드
}

/// <summary>
/// 화면에 보일 강화 상태: 서버 값 + 아직 확정되지 않은 단계, 대기 중인 통화별 비용.
/// Unity에 의존하지 않아 run-tests.mjs의 cs:upgrade-projection으로 검사한다.
/// </summary>
internal sealed class UpgradeProjection
{
    internal readonly SortedDictionary<string, Dictionary<string, int>> Trees = new(StringComparer.Ordinal);
    internal Dictionary<string, int> CharacterLevels;
    internal int Gold, Diamond, Essence;

    /// <param name="confirmedBatch">서버 스냅샷에 마지막으로 반영된 묶음 ID. 보낸 묶음과 같으면 응답을 못 받았어도 이미 확정된 것이라 다시 더하지 않는다.</param>
    internal static UpgradeProjection Build(JObject server, IReadOnlyDictionary<string, int> serverCharacters, string confirmedBatch,
        string batchId, IReadOnlyList<UpgradeStep> inFlight, IReadOnlyList<UpgradeStep> queued)
    {
        var result = new UpgradeProjection { CharacterLevels = new Dictionary<string, int>(StringComparer.Ordinal) };
        foreach (var pair in serverCharacters) result.CharacterLevels[pair.Key] = pair.Value;
        if (server != null)
            foreach (var tree in server.Properties())
            {
                if (tree.Value is not JObject levels) continue;
                var values = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var node in levels.Properties())
                    if (node.Value.Type == JTokenType.Integer && (long)node.Value is > 0 and <= int.MaxValue) values[node.Name] = (int)node.Value;
                result.Trees[tree.Name] = values;
            }
        bool confirmed = !string.IsNullOrEmpty(batchId) && batchId == confirmedBatch;
        foreach (var step in confirmed ? queued : inFlight.Concat(queued)) result.Add(step, serverCharacters);
        return result;
    }

    private void Add(UpgradeStep step, IReadOnlyDictionary<string, int> serverCharacters)
    {
        if (step.Op == "character")
        {
            // 서버 레벨이 이미 목표 이상이면 다른 기기가 올린 단계다(이전 펑션에서는 확정 응답 전의 스냅샷일 수도 있다).
            // 레벨을 낮춰 덮거나 비용을 다시 빼지 않는다. 서버는 오래된 목표를 거절한다.
            if (serverCharacters.TryGetValue(step.Character, out int committed) && committed >= step.Level) return;
            CharacterLevels[step.Character] = step.Level;
            if (step.Currency == "Diamond") Diamond += step.Cost;
            else if (step.Currency == "UpgradeTokenA") Essence += step.Cost;
            else Gold += step.Cost;
            return;
        }
        if (!Trees.TryGetValue(step.Tree, out var levels)) Trees[step.Tree] = levels = new Dictionary<string, int>(StringComparer.Ordinal);
        if (step.Op == "up") { levels[step.Node] = step.Level; Gold += step.Cost; }
        else foreach (string id in step.Removed) levels.Remove(id);
    }
}
