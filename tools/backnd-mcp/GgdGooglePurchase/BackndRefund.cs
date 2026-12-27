using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

/// <summary>
/// 뒤끝 환불 관리 목록(<c>Backend.Refund.GetRefundList</c>, PRO 요금제 필요)으로 호출 계정의 환불을 회수한다. 런타임 <c>refundSource: "backnd"</c>일 때만 쓴다.
/// 목록은 호출 유저 단위라 호출 계정이 소유한 결제만 회수한다. 회수 원장 키는 Google 대조와 같아 소스를 바꿔도 두 번 회수하지 않는다.
/// </summary>
internal static class BackndRefund
{
    // 하루 1회 이하로 읽으므로 미처리 행이 묻히지 않게 끝까지(최대 1,000건) 넘긴다.
    internal const int PageSize = 50, MaxPages = 20;
    // 스토어 환불 뒤 아직 게임에서 처리하지 않은 상태. 완료 표시는 이 상태의 행에만 보낸다.
    private static readonly HashSet<string> PendingStatus = new(StringComparer.Ordinal) { "REFUNDED", "NOTIFICATION_SENT" };
    // 유저도 자기 행을 완료·제외·기타로 바꿀 수 있어(UpdateRefundStatus) 처리 전 상태만으로 회수 여부를 정하지 않는다.
    // PURCHASED와, 운영자가 환불 전에 미리 등록할 수 있는 BLOCKING_EXCLUDED(차단 제외)는 환불이 아니다.
    private static readonly HashSet<string> RefundedStatus = new(StringComparer.Ordinal)
        { "REFUNDED", "NOTIFICATION_SENT", "REFUND_COMPLETED", "REFUND_EXCLUDED", "OTHER" };

    internal sealed record Row(string OrderId, string ReceiptId, string OwnerHash, string Environment, bool Pending);

    // 상태 변경은 환불 시각(refundAt)을 바꾸지 않으므로 시각이 있으면 상태와 관계없이 환불이다.
    // JObject.Parse는 ISO 시각 문자열을 Date 토큰으로 바꾸므로 둘 다 받는다.
    private static bool IsRefunded(JObject row) => row["refundAt"]?.Type == JTokenType.Date
        || !string.IsNullOrEmpty(Text(row["refundAt"])) || RefundedStatus.Contains(Text(row["orderStatus"]) ?? "");

    /// <summary>환불 행을 고른다. 영수증 검증 때 남긴 상세값(<c>ggdReceipt</c>·<c>ggdOwner</c>·<c>ggdEnvironment</c>)이 없는 행은 건드리지 않는다.</summary>
    internal static List<Row> ReadRows(JToken body)
    {
        var rows = new List<Row>();
        if (body?["rows"] is not JArray list) return rows;
        foreach (var item in list.OfType<JObject>())
        {
            string orderId = Text(item["orderID"]);
            if (string.IsNullOrEmpty(orderId) || !IsRefunded(item)) continue;
            JObject details;
            try { details = item["details"]?.Type == JTokenType.String ? JObject.Parse((string)item["details"]) : item["details"] as JObject; }
            catch (JsonException) { continue; }
            // 형식이 다른 행 하나가 전체를 실패시키지 않게 문자열 값만 읽는다.
            string receiptId = Text(details?["ggdReceipt"]);
            if (string.IsNullOrEmpty(receiptId)) continue;
            rows.Add(new Row(orderId, receiptId, Text(details["ggdOwner"]), Text(details["ggdEnvironment"]),
                PendingStatus.Contains(Text(item["orderStatus"]) ?? "")));
        }
        return rows;
    }

    /// <summary>
    /// 호출 계정의 환불 목록을 끝까지 읽어 회수하고, 회수·무효·이미 처리를 확인한 미처리 행에 완료를 표시한다.
    /// 목록 조회가 실패하면 <c>list_failed</c>(PRO 미가입 포함). 일일 확인 문은 이미 열렸으므로 다음 영업일에 다시 확인한다.
    /// </summary>
    /// <param name="list">(쪽 크기, 시작 위치) → 목록 응답. 실패면 null.</param>
    /// <param name="complete">주문 번호에 REFUND_COMPLETED 표시. 실패해도 원장 키로 다시 회수되지 않고 다음 확인 때 다시 표시된다.</param>
    internal static async Task<IapRefund.SyncReport> SyncAsync(EconomyService economy, string owner, string environment,
        IapRefund.PurchaseAccess access, Func<int, int, JToken> list, Action<string> complete)
    {
        var rows = new List<Row>();
        for (int page = 0; page < MaxPages; page++)
        {
            var body = list(PageSize, page * PageSize);
            if (body == null)
            {
                if (page == 0) return new IapRefund.SyncReport("list_failed");
                break;
            }
            rows.AddRange(ReadRows(body));
            if (body["rows"] is not JArray got || got.Count < PageSize) break;
        }

        int seen = 0, revoked = 0, voided = 0, missing = 0, mismatch = 0, failed = 0;
        var review = new List<string>();
        string ownerHash = GoogleReceipt.Hash(owner);
        foreach (var row in rows)
        {
            seen++;
            string result;
            // 다른 환경의 결제는 이 환경 테이블에 없다. 다른 계정의 상세값을 가져온 행은 처리하지 않는다.
            if (row.Environment != environment) result = "missing";
            else if (row.OwnerHash != ownerHash) result = "mismatch";
            else
            {
                try { result = await IapRefund.RevokeAsync(economy, environment, access, new GooglePlayVoided.Entry(row.ReceiptId, GoogleReceipt.Hash(row.OrderId)), owner); }
                catch (Exception) { result = "failed"; }
            }
            switch (result)
            {
                case "revoked": revoked++; break;
                case "voided": voided++; break;
                case "missing": missing++; break;
                case "mismatch": mismatch++; break;
                case "failed": failed++; break;
            }
            if (result is "mismatch" or "failed" && review.Count < 10) review.Add(row.ReceiptId);
            // 표시 실패가 뒤 행의 회수를 막지 않게 한다.
            if (row.Pending && result is "revoked" or "voided" or "done")
                try { complete(row.OrderId); }
                catch (Exception) { }
        }
        return new IapRefund.SyncReport("done", seen, revoked, voided, missing, mismatch, 0, failed, review.Count == 0 ? null : string.Join(",", review));
    }

    private static string Text(JToken token) => token?.Type == JTokenType.String ? (string)token : null;
}
