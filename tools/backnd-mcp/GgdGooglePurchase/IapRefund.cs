using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BackEnd;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

/// <summary>
/// 뒤끝 환불 관리 목록(<c>Backend.Refund.GetRefundList</c>)을 서버가 직접 읽어 지급한 결제를 회수한다.
/// 회수액은 지급 기록(<c>grant_payload</c>) 그대로이며 잔액이 모자라면 마이너스로 남긴다. 광고 제거도 회수한다.
/// 회수 커밋 뒤 뒤끝에 <c>REFUND_COMPLETED</c>를 표시한다. 표시가 실패해도 원장 키로 다시 회수되지 않는다.
/// </summary>
internal static class IapRefund
{
    internal const string Action = "google_refund";
    // 하루 1회 이하로 읽으므로 미처리 행이 묻히지 않게 끝까지(최대 1,000건) 넘긴다. 목록은 호출 유저 단위다.
    private const int PageSize = 50, MaxPages = 20;
    // 스토어 환불 발생 후 아직 게임에서 처리하지 않은 상태. 완료 표시는 이 상태의 행에만 보낸다.
    private static readonly HashSet<string> PendingStatus = new(StringComparer.Ordinal) { "REFUNDED", "NOTIFICATION_SENT" };

    // 유저도 자기 행을 완료·제외·기타로 바꿀 수 있어(UpdateRefundStatus) 처리 전 상태만으로 회수 여부를 정하지 않는다.
    // PURCHASED와, 운영자가 환불 전에 미리 등록할 수 있는 BLOCKING_EXCLUDED(차단 제외)는 환불이 아니다.
    private static readonly HashSet<string> RefundedStatus = new(StringComparer.Ordinal)
        { "REFUNDED", "NOTIFICATION_SENT", "REFUND_COMPLETED", "REFUND_EXCLUDED", "OTHER" };

    // 상태 변경은 환불 발생 시각(refundAt)을 바꾸지 않으므로 시각이 있으면 상태와 관계없이 환불이다.
    private static bool IsRefunded(JObject row) =>
        !string.IsNullOrEmpty(Text(row["refundAt"])) || RefundedStatus.Contains(Text(row["orderStatus"]) ?? "");

    internal sealed record Row(string OrderId, string ReceiptId, string OwnerHash, string Environment, bool Pending);

    internal const string CheckAction = "refund_check";

    /// <summary>
    /// 환불 확인을 계정·KST 05시 날짜마다 한 번만 연다. 지갑이 있고 원장 문 행을 이 호출이 처음 삽입했을 때만 상태를 돌려준다.
    /// 앱이 보내는 값과 관계없이 서버가 정한다(변조 앱이 확인을 건너뛰거나 연타로 조회를 늘리지 못하게).
    /// </summary>
    internal static async Task<EconomyState> OpenDailyCheckAsync(EconomyService economy, string owner, DateTimeOffset now)
    {
        string day = Attendance.Day(now);
        string key = EconomyService.HashParts(CheckAction, owner, day);
        if (await economy.ReadOperationAsync(key) != null) return null;
        var state = await economy.ReadStateAsync(owner);
        if (state == null) return null;
        return await economy.TryInsertMarkerAsync(owner, key, CheckAction, EconomyService.HashParts(day), "checked",
            EconomyService.DayMarkerExpiry(day)) ? state : null;
    }

    /// <summary>다이아를 차감할 수 있는 행동. 스냅샷을 부르지 않는 클라이언트도 환불 뒤 다이아를 계속 쓰지 못하게 이 앞에서 확인한다.</summary>
    internal static bool GuardsSpend(string operation) => operation is SpendBatch.Action or ResearchUpgrade.Action or CharacterUpgrade.Action
        or "buy_exchange" or "buy_daily" or BattleRun.Refill;

    /// <summary>회수 대상 행을 고른다. 우리 펑션이 검증 때 남긴 상세값이 없는 행은 건드리지 않는다.</summary>
    internal static List<Row> ReadRefundRows(JToken body)
    {
        var rows = new List<Row>();
        if (body?["rows"] is not JArray list) return rows;
        foreach (var item in list.OfType<JObject>())
        {
            string orderId = Text(item["orderID"]), status = Text(item["orderStatus"]);
            if (string.IsNullOrEmpty(orderId) || !IsRefunded(item)) continue;
            JObject details;
            try { details = item["details"]?.Type == JTokenType.String ? JObject.Parse((string)item["details"]) : item["details"] as JObject; }
            catch (Newtonsoft.Json.JsonException) { continue; }
            // 형식이 다른 행 하나가 스냅샷 전체를 실패시키지 않게 문자열 값만 읽는다.
            string receiptId = Text(details?["ggdReceipt"]);
            if (string.IsNullOrEmpty(receiptId)) continue;
            rows.Add(new Row(orderId, receiptId, Text(details["ggdOwner"]), Text(details["ggdEnvironment"]), PendingStatus.Contains(status)));
        }
        return rows;
    }

    private static string Text(JToken token) => token?.Type == JTokenType.String ? (string)token : null;

    internal const string RestoreRevokeAction = "remove_ads_restore_refund";

    /// <summary>처리 완료 여부와 관계없이 환불된 영수증 ID. 다른 계정이 먼저 완료 표시해도 복구 계정이 회수할 수 있게 한다.</summary>
    internal static IEnumerable<string> ReadRefundedReceipts(JToken body, string environment)
    {
        if (body?["rows"] is not JArray list) yield break;
        foreach (var item in list.OfType<JObject>())
        {
            if (!IsRefunded(item)) continue;
            JObject details;
            try { details = item["details"]?.Type == JTokenType.String ? JObject.Parse((string)item["details"]) : item["details"] as JObject; }
            catch (Newtonsoft.Json.JsonException) { continue; }
            string receiptId = Text(details?["ggdReceipt"]);
            if (!string.IsNullOrEmpty(receiptId) && Text(details["ggdEnvironment"]) == environment) yield return receiptId;
        }
    }

    // 다른 게임 계정에서 복구한 광고 제거: 원구매가 환불되면 회수한다. 복구한 다른 영수증이나 지급 결제가 남아 있으면 유지.
    // 환불 목록은 유저 단위라 원구매 계정의 환불 행은 이 계정 목록에 오지 않는다. 원구매 결제 행이 회수·무효면 환불로 본다.
    private static async Task RevokeRestoredAsync(EconomyService economy, string owner, string environment, HashSet<string> refunded,
        Func<Task<IReadOnlyCollection<string>>> restoredReceipts, Func<string, Task<bool>> otherRemoveAds, Func<string, Task<IapPurchase>> find)
    {
        var restored = await restoredReceipts();
        foreach (string receiptId in restored.Where(id => !refunded.Contains(id)).ToArray())
            if ((await find(receiptId))?.PurchaseState is "revoked" or "voided") refunded.Add(receiptId);
        var revoked = restored.Where(refunded.Contains).ToArray();
        if (revoked.Length == 0) return;
        // 유지할 때는 기록하지 않는다(키를 쓰면 나중에 남은 근거가 환불돼도 회수하지 못한다).
        if (restored.Any(id => !refunded.Contains(id)) || await otherRemoveAds(null)) return;
        foreach (string receiptId in revoked)
            await economy.CommitAsync(owner, new EconomyPlan(EconomyService.HashParts(RestoreRevokeAction, owner, receiptId), RestoreRevokeAction,
                EconomyService.HashParts(environment, receiptId), RevokeRemoveAds: true, RetryableRejection: true));
    }

    /// <summary>회수 계획. 다른 지급 결제가 광고 제거를 주고 있으면 광고 제거는 유지한다.</summary>
    internal static EconomyPlan Plan(IapPurchase purchase, string environment, bool otherRemoveAds)
    {
        if (!IapPurchase.TryParseGrantPayload(purchase.GrantPayload, out int diamond, out int gold, out int essence, out bool removeAds))
            return null;
        return new EconomyPlan(EconomyService.HashParts(Action, purchase.ReceiptId), Action,
            EconomyService.HashParts(environment, purchase.ProductId, purchase.ReceiptId, purchase.OrderHash),
            -diamond, -gold, -essence, Purchase: purchase, Refund: true, RevokeRemoveAds: removeAds && !otherRemoveAds);
    }

    /// <summary>
    /// 이 계정의 미처리 환불을 회수한다. 처리한 건수를 돌려준다. 실패는 다음 로그인 때 다시 시도된다.
    /// </summary>
    internal static async Task<int> SyncAsync(EconomyService economy, string owner, string environment,
        Func<string, Task<IapPurchase>> find, Func<string, Task<bool>> otherRemoveAds, Func<string, string, Task<bool>> revokeUngranted,
        Func<int, int, JToken> list, Action<string> complete, Func<Task<IReadOnlyCollection<string>>> restoredReceipts = null)
    {
        var rows = new List<Row>();
        var refunded = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 0; page < MaxPages; page++)
        {
            var body = list(PageSize, page * PageSize);
            if (body == null) break;
            rows.AddRange(ReadRefundRows(body));
            refunded.UnionWith(ReadRefundedReceipts(body, environment));
            if ((body["rows"] as JArray)?.Count < PageSize) break;
        }
        int handled = 0;
        string ownerHash = GoogleReceipt.Hash(owner);
        foreach (var row in rows)
        {
            if (row.OwnerHash != ownerHash || row.Environment != environment) continue;
            bool done = false;
            // 지급 전 환불을 막는 사이 지급이 끝났으면 다시 읽어 회수한다.
            for (int attempt = 0; attempt < 2 && !done; attempt++)
            {
                var purchase = await find(row.ReceiptId);
                // 다른 계정·다른 주문의 상세값을 가져온 행은 처리하지 않는다.
                if (purchase == null || purchase.Owner != owner || purchase.OrderHash != GoogleReceipt.Hash(row.OrderId)) break;
                switch (purchase.PurchaseState)
                {
                    case "granted":
                        // 다른 결제의 광고 제거 조회는 이 결제가 광고 제거를 줬을 때만 한다.
                        bool keepAds = IapPurchase.TryParseGrantPayload(purchase.GrantPayload, out _, out _, out _, out bool grantedAds)
                            && grantedAds && await otherRemoveAds(purchase.ReceiptId);
                        var plan = Plan(purchase, environment, keepAds);
                        if (plan == null) break;
                        var result = await economy.CommitAsync(owner, plan);
                        done = (string)result["status"] == "committed";
                        break;
                    case "reserved":
                    case "verified":
                        // 지급 전 환불: 재화 변화 없이 voided로 막는다(지급 경로는 reserved·verified만 받는다).
                        done = await revokeUngranted(purchase.ReceiptId, purchase.PurchaseState);
                        break;
                    case "revoked":
                    case "voided":
                        done = true; // 이전에 회수했지만 완료 표시가 실패한 경우.
                        break;
                }
                if (purchase.PurchaseState is not ("reserved" or "verified")) break;
            }
            if (!done) continue;
            if (row.Pending) complete(row.OrderId);
            handled++;
        }
        // 복구 회수는 결제 환불 처리 뒤에 하고, 실패해도 결제 환불 결과를 막지 않는다(다음 확인 때 다시 시도).
        if (restoredReceipts != null)
        {
            try { await RevokeRestoredAsync(economy, owner, environment, refunded, restoredReceipts, otherRemoveAds, find); }
            catch (Exception) { }
        }
        return handled;
    }
}
