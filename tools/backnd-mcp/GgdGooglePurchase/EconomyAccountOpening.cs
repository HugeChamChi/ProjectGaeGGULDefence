using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

internal static class EconomyAccountOpening
{
    internal static async Task<JObject> SnapshotAsync(EconomyService economy, string owner, bool allowAutoOpen)
    {
        if (await economy.ReadStateAsync(owner) is { } existing)
            return new JObject { ["status"] = "ready", ["snapshot"] = existing.Snapshot() };

        if (!allowAutoOpen) return EconomyService.Status("account_not_ready");

        var openPlan = MakeDevOpenPlan(owner);
        var result = await economy.CommitAsync(owner, openPlan, allowNewAccount: true);
        if ((string)result["status"] == "committed")
            return new JObject { ["status"] = "ready", ["snapshot"] = result["snapshot"] };
        return result;
    }

    internal static EconomyPlan MakeDevOpenPlan(string owner) =>
        new(EconomyService.HashParts("open_account_dev", owner), "open_account_dev", EconomyService.HashParts(owner),
            Ownership: CharacterOwnership.Starter);
}
