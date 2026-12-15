using System;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;

namespace GaeGGUL.DeckUpgrade
{
    /// <summary>Account growth uses real gold and a conditional two-table transaction.</summary>
    public sealed class AccountDeckUpgradeStore : IDeckUpgradeStore
    {
        private int _generation;
        public DeckUpgradeProgress Load()
        {
            if (EconomyGateway.Enabled) return new DeckUpgradeProgress { money = Player.PlayerData.Data?.Gold ?? 0,
                units = Player.PlayerData.CharacterLevels.Select(x => new DeckUpgradeProgress.Entry { id = x.Key, level = x.Value }).ToList() };
            if (!Player.Characters.IsReady) throw new InvalidOperationException("Character data is not loaded.");
            _generation = Player.Characters.Generation;
            return new DeckUpgradeProgress { money = Player.PlayerData.Data?.Gold ?? 0,
                units = Player.Characters.Data.Characters.Select(x => new DeckUpgradeProgress.Entry { id = x.Id, level = x.Level }).ToList() };
        }
        public bool IsOwned(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            var parts = id.Split(':');
            if (parts.Length != 2 || !int.TryParse(parts[1], out int key)) return false;
            return parts[0] == "unit" ? Player.Character.GetCount(key) > 0 : parts[0] == "chief" && Player.Character.GetChiefCount(key) > 0;
        }
        public void Save(DeckUpgradeProgress progress) => throw new InvalidOperationException("Account upgrades require the gold transaction.");
        public async UniTask<bool> TryUpgradeAsync(string id)
        {
            if (EconomyGateway.Enabled) return await TryServerUpgradeAsync(id);
            var document = Player.Characters;
            if (!document.IsReady || _generation != document.Generation || !Player.PlayerData.IsReady || !IsOwned(id)) return false;
            if (!await Player.PlayerData.TrySaveAsync()) return false;
            using var timeout = new CancellationTokenSource();
            using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(20), DelayType.Realtime);
            var row = await document.ReadCleanRowAsync(timeout.Token);
            if (_generation != document.Generation) return false;
            var next = JsonConvert.DeserializeObject<AccountCharacterData>(JsonConvert.SerializeObject(document.Data));
            var entry = next.Characters.Find(x => x.Id == id);
            if (entry == null) { entry = new AccountCharacterData.Entry { Id = id, Count = 1 }; next.Characters.Add(entry); }
            if (entry.Level >= DeckUpgradeProgress.CurrentMaxLevel) return false;
            var price = UnitBalanceRuntime.UpgradeCost(id, entry.Level + 1);
            int cost = price.Amount;
            if (DeckUpgradeCurrency.Balance(Player.PlayerData.Data, price.ItemId) < cost) return false;
            entry.Count = 1; entry.Level++; next.SaveId = Guid.NewGuid().ToString("N");
            AccountCharacterData.Validate(next);
            document.Lock();
            try
            {
                bool saved = await Player.PlayerData.TryCommitCharacterUpgradeAsync(cost, row, JsonConvert.SerializeObject(next), price.ItemId);
                if (!saved || _generation != document.Generation) return false;
                document.ApplyCommitted(next); return true;
            }
            finally { if (_generation == document.Generation) document.Unlock(); }
        }

        // 서버가 보유·비용·최대 레벨을 다시 판정한다. 여기서는 명백히 안 되는 요청만 거른다.
        // 탭마다 서버에 쓰지 않는다: 강화 대기열에 쌓아 바로 표시하고 연구와 같은 upgrade_batch로 묶어 확정한다.
        private static async UniTask<bool> TryServerUpgradeAsync(string id)
        {
            var balances = Player.PlayerData;
            if (!balances.HasEconomySnapshot || balances.Spend.NeedsReload || !IsOwnedNow(id)) return false;
            int target = balances.CharacterLevel(id) + 1;
            if (target > DeckUpgradeProgress.CurrentMaxLevel) return false;
            var price = UnitBalanceRuntime.UpgradeCost(id, target);
            if (DeckUpgradeCurrency.Balance(balances.Data, price.ItemId) < price.Amount) return false;
            if (ResearchUpgradeQueue.CharactersSupported)
            {
                ResearchUpgradeQueue.Enqueue(balances, ResearchUpgradeQueue.CharacterLevel(id, target, price.ItemId, price.Amount));
                balances.RefreshUI(balances.Data);
                return true;
            }
            // 이전 펑션(upgradeBatchCharacters 없음)은 단건 character_upgrade로 보낸다.
            string status = await EconomyGateway.UpgradeCharacterAsync(balances, id, target);
            if (status != "committed") UnityEngine.Debug.LogWarning("[CharacterUpgrade] " + id + " → " + target + ": " + status);
            return status == "committed";
        }
        private static bool IsOwnedNow(string id) => new AccountDeckUpgradeStore().IsOwned(id);
    }
}
