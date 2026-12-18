using System;
using System.Globalization;
using System.Threading.Tasks;

namespace BackendFunction;

// 광고 제거 구매 복구(restore_remove_ads)는 영수증의 계정 확인을 생략한다(같은 Play 계정의 다른 게임 계정 복구, 2026-12-13 결정).
// 그대로면 유포된 영수증 하나로 계정 수 제한 없이 복구되므로, 구매 계정이 아닌 계정은 영수증당 자리 수만큼만 받는다(2026-12-17).
// 자리는 원장 표시 행이다. 운영자가 자리 행을 지우면 그 자리가 풀린다.
internal static class RemoveAdsRestore
{
    internal const string Operation = "remove_ads_restore";
    internal const string SlotAction = "remove_ads_restore_slot";
    internal const int AccountLimit = 3;

    internal static string RestoreKey(string owner, string receiptId) => EconomyService.HashParts(Operation, owner, receiptId);
    internal static string SlotKey(string receiptId, int slot) =>
        EconomyService.HashParts(SlotAction, receiptId, slot.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// 복구할 수 있는 결제인가. 서버가 지급한 결제(<c>granted</c>), 또는 서버 지급 이전(<paramref name="cutover"/> 전)에 확정된 결제만.
    /// 지급 없이 복구하고 Play의 미확정 자동 환불을 받으면 환불 목록에도 결제 행에도 회수 근거가 없다.
    /// 앱은 확정된 주문만 복구에 보내고, 서버 지급 뒤의 결제는 지급 뒤에야 확정되므로 정상 복구는 이 조건을 넘는다.
    /// </summary>
    internal static bool IsPaid(IapPurchase purchase, GoogleReceipt receipt, DateTimeOffset cutover) =>
        purchase != null ? purchase.PurchaseState == "granted" : receipt.Acknowledged && receipt.PurchaseTimeMs < cutover.ToUnixTimeMilliseconds();

    /// <summary>
    /// 이 계정이 이 영수증으로 복구해도 되면 null, 자리가 없으면 <c>restore_limit</c>, DB 결과를 알 수 없으면 <c>retry</c>.
    /// 구매 계정과 이미 이 영수증으로 복구한 계정은 자리를 쓰지 않는다. 자리를 잡은 계정의 재시도는 같은 자리를 쓴다.
    /// </summary>
    internal static async Task<string> ClaimSlotAsync(EconomyService economy, string owner, string receiptId, bool buyer)
    {
        if (buyer) return null;
        var restored = await economy.ReadOperationAsync(RestoreKey(owner, receiptId));
        if (restored != null && restored.Owner == owner && restored.Outcome == "committed") return null;
        // 자기 자리를 먼저 찾는다. 운영자가 앞 자리를 풀었을 때 자리 보유자의 재시도가 자리를 하나 더 차지하지 않게.
        var slots = new EconomyOperation[AccountLimit];
        for (int i = 0; i < AccountLimit; i++)
        {
            slots[i] = await economy.ReadOperationAsync(SlotKey(receiptId, i + 1));
            if (slots[i]?.Owner == owner) return null;
        }
        for (int i = 0; i < AccountLimit; i++)
        {
            if (slots[i] != null) continue;
            string key = SlotKey(receiptId, i + 1);
            if (await economy.TryInsertMarkerAsync(owner, key, SlotAction, EconomyService.HashParts(receiptId), "reserved")) return null;
            var row = await economy.ReadOperationAsync(key);
            if (row == null) return "retry";
            if (row.Owner == owner) return null;
        }
        return "restore_limit";
    }
}
