using System;
using System.Linq;
using System.Threading.Tasks;
using BackendFunction;

// 광고 제거 구매 복구: 영수증 하나로 복구할 수 있는 다른 게임 계정 수를 자리 행으로 제한한다.
internal static class RemoveAdsRestoreChecks
{
    internal static async Task RunAsync()
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }

        var store = new EconomyChecks.Store();
        var economy = new EconomyService(store);
        int SlotRows(string receipt) => store.Operations.Values.Count(row => row.Action == RemoveAdsRestore.SlotAction
            && Enumerable.Range(1, RemoveAdsRestore.AccountLimit).Any(slot => row.Key == RemoveAdsRestore.SlotKey(receipt, slot)));

        for (int i = 1; i <= RemoveAdsRestore.AccountLimit; i++)
            Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "account-" + i, "receipt-1", buyer: false) == null, "Account " + i + " gets a slot");
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "account-4", "receipt-1", buyer: false) == "restore_limit",
            "A shared receipt cannot restore remove-ads on more accounts than the limit");
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "account-2", "receipt-1", buyer: false) == null && SlotRows("receipt-1") == RemoveAdsRestore.AccountLimit,
            "A retry by an account that holds a slot reuses it");
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "buyer", "receipt-1", buyer: true) == null && SlotRows("receipt-1") == RemoveAdsRestore.AccountLimit,
            "The buying account restores without using a slot");
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "account-5", "receipt-2", buyer: false) == null, "Receipts have separate slots");

        // 자리 제도 이전에 이미 복구한 계정은 자리 없이 다시 받는다(같은 작업 키로 재생).
        Check((string)(await economy.CommitAsync("early", new EconomyPlan("open-early", "open", "o"), true))["status"] == "committed", "seed early");
        Check((string)(await economy.CommitAsync("early", new EconomyPlan(RemoveAdsRestore.RestoreKey("early", "receipt-1"), RemoveAdsRestore.Operation, "r",
            UnlockRemoveAds: true)))["status"] == "committed", "seed early restore");
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "early", "receipt-1", buyer: false) == null,
            "An account with a committed restore of this receipt is not limited");

        var slotRow = store.Operations[RemoveAdsRestore.SlotKey("receipt-1", 1)];
        Check(slotRow.Owner == "account-1" && slotRow.Action == RemoveAdsRestore.SlotAction && slotRow.Outcome == "reserved"
            && !string.IsNullOrEmpty(slotRow.InputHash) && slotRow.Result == "{}" && !string.IsNullOrEmpty(slotRow.CommittedAt),
            "Slot rows fill every NOT NULL column and are not committed restores (the refund check reads only committed restores)");

        var raced = await Task.WhenAll(Enumerable.Range(1, 5).Select(i => RemoveAdsRestore.ClaimSlotAsync(economy, "race-" + i, "receipt-3", buyer: false)));
        Check(raced.Count(status => status == null) == RemoveAdsRestore.AccountLimit
            && raced.Count(status => status == "restore_limit") == 5 - RemoveAdsRestore.AccountLimit,
            "Concurrent accounts fill exactly the limit");

        // 운영자가 자리 하나를 풀어도, 이미 다른 자리를 가진 계정의 재시도는 풀린 자리를 차지하지 않는다.
        store.Operations.Remove(RemoveAdsRestore.SlotKey("receipt-1", 1));
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "account-2", "receipt-1", buyer: false) == null
            && !store.Operations.ContainsKey(RemoveAdsRestore.SlotKey("receipt-1", 1)), "A slot holder's retry does not take a released slot");
        Check(await RemoveAdsRestore.ClaimSlotAsync(economy, "account-4", "receipt-1", buyer: false) == null
            && store.Operations[RemoveAdsRestore.SlotKey("receipt-1", 1)].Owner == "account-4", "A released slot goes to a new account");

        // 서버가 지급한 결제나 서버 지급 이전에 확정된 결제만 복구한다. 지급 없이 복구하고 미확정 자동 환불을 받으면 회수 근거가 없다.
        var cutover = DateTimeOffset.Parse("2026-12-01T00:00:00Z");
        long before = cutover.AddDays(-1).ToUnixTimeMilliseconds(), after = cutover.AddDays(1).ToUnixTimeMilliseconds();
        GoogleReceipt Receipt(bool acknowledged, long at) => new("r", "o", "remove_ads", acknowledged, at);
        IapPurchase Row(string state) => new() { ReceiptId = "r", Owner = "buyer", PurchaseState = state };
        Check(RemoveAdsRestore.IsPaid(Row("granted"), Receipt(true, after), cutover), "A server-granted purchase can be restored");
        Check(RemoveAdsRestore.IsPaid(null, Receipt(true, before), cutover), "A purchase confirmed before server grants began can be restored");
        Check(!RemoveAdsRestore.IsPaid(null, Receipt(false, after), cutover), "An unconfirmed purchase the server never granted is refused");
        Check(!RemoveAdsRestore.IsPaid(null, Receipt(true, after), cutover), "A confirmed purchase after the cutover without a grant is refused");
        Check(!RemoveAdsRestore.IsPaid(null, Receipt(false, before), cutover), "An old purchase that was never confirmed is refused");
        Check(!RemoveAdsRestore.IsPaid(Row("reserved"), Receipt(true, after), cutover) && !RemoveAdsRestore.IsPaid(Row("verified"), Receipt(true, after), cutover),
            "A grant still in progress is not restored on another path");

        var refusing = new EconomyService(new RefundChecks.RefusingInserts(new EconomyChecks.Store()));
        Check(await RemoveAdsRestore.ClaimSlotAsync(refusing, "unknown", "receipt-4", buyer: false) == "retry",
            "An unknown database result asks the app to retry instead of granting or refusing");

        Console.WriteLine($"PASS {passed} remove-ads restore checks");
    }
}
