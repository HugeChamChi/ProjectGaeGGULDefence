using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using UnityEditor;
using UnityEngine;

public static class PurchaseRewardChecks
{
    private static int _passed;
    private static void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        _passed++;
    }

    private sealed class Store : BackendGameData
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        public string Owner = "reward-check-A";
        public PlayerData Server = new() { Gold = 100, SaveId = "base" };
        public bool DelayRead;
        public bool FailWrite;
        public string Expected;
        private Action<PlayerData> _read;
        protected override string CurrentOwner => Owner;
        public override void GameDataGet(Action<PlayerData> callback = null)
        {
            if (DelayRead) _read = callback;
            else Reply(callback);
        }

        public void FinishRead() { DelayRead = false; Reply(_read); _read = null; }

        private void Reply(Action<PlayerData> callback)
        {
            var snapshot = JsonUtility.FromJson<PlayerData>(JsonUtility.ToJson(Server));
            var type = typeof(BackendGameData);
            var rowType = type.GetNestedType("LoadedRow", BindingFlags.NonPublic);
            var session = (int)type.GetField("_session", Private).GetValue(this);
            var row = Activator.CreateInstance(rowType, "row", Owner, true, session, null);
            var staged = type.GetField("_loadedRows", Private).GetValue(this);
            staged.GetType().GetMethod("Add").Invoke(staged, new object[] { snapshot, row });
            callback?.Invoke(snapshot);
        }

        protected override void SendUpdate(BackEnd.Param param, string expected, bool conditional, Action<bool, string> callback)
        {
            if (!conditional) throw new Exception("Expected a conditional update.");
            Expected = expected;
            callback(false, FailWrite ? "500" : expected == Server.SaveId ? "500" : "404");
        }

        protected override void ReadRemoteSaveId(Action<bool, string> callback) => callback(true, Server.SaveId);
    }

    public static async Task<string> Run()
    {
        _passed = 0;
        var prefix = "PurchaseRewardChecks." + Guid.NewGuid().ToString("N") + ".";
        var store = new Store();
        var controller = new PlayerDataController(() => store.Owner, () => 1000, prefix);
        controller.Inject(store);
        var config = Resources.Load<AttendanceConfig>("AttendanceConfig");
        var now = new DateTime(2026, 11, 29, 2, 0, 0, DateTimeKind.Utc);
        try
        {
            Check(config != null && config.IsValid, "Serialized attendance asset must load.");
            await controller.InitalizeAsync();
            store.DelayRead = true;
            var refresh = controller.ResumeAsync();
            controller.AddGold(7);
            store.Server = new PlayerData { Gold = 900, SaveId = "remote" };
            store.FinishRead();
            await refresh;
            Check(controller.Data.Gold == 107 && controller.IsDirty, "Slow refresh may not overwrite local reward.");
            Check(!await controller.TrySaveAsync() && store.Expected == "base", "Discarded read may not change save precondition.");
            Check(controller.HasSaveConflict && PlayerPrefs.HasKey(prefix + store.Owner), "Conflict must retain the local journal.");

            controller.Clear();
            SignedPrefs.DeleteKey(prefix + store.Owner);
            store.Server = new PlayerData { Gold = 100, SaveId = "before-attendance" };
            await controller.InitalizeAsync();
            var clock = new UniTaskCompletionSource<DateTime?>();
            var attendance = new AttendanceService(config, controller, _ => clock.Task);
            var claim = attendance.ClaimAsync(CancellationToken.None);
            controller.Clear();
            store.Owner = "reward-check-B";
            await controller.InitalizeAsync();
            clock.TrySetResult(now);
            Check((await claim).result == AttendanceService.ClaimResult.NotReady && controller.Data.AttendanceCount == 0,
                "Attendance may not cross account sessions.");

            store.FailWrite = true;
            attendance = new AttendanceService(config, controller, _ => UniTask.FromResult<DateTime?>(now));
            var failedClaim = await attendance.ClaimAsync(CancellationToken.None);
            Check(failedClaim.result == AttendanceService.ClaimResult.ClaimedSavePending && failedClaim.day == 1,
                "Locally journaled attendance remains pending after server failure.");
            string localJournal = SignedPrefs.GetString(prefix + store.Owner);
            var pending = JsonUtility.FromJson<PlayerDataJournal>(localJournal);
            Check(pending.Data.AttendanceCount == 1 && pending.Data.RewardInventory.Receipts.Count == 1,
                "Attendance and the item grant are recorded together in the real asset flow.");
            controller.Clear();
            await controller.InitalizeAsync();
            Check(controller.Data.AttendanceCount == 1 && controller.Data.RewardInventory.Receipts.Count == 1 && controller.IsDirty,
                "Restart restores the pending reward and attendance together.");
            return $"PASS {_passed} purchase/reward checks";
        }
        finally
        {
            controller.Clear();
            SignedPrefs.DeleteKey(prefix + "reward-check-A");
            SignedPrefs.DeleteKey(prefix + "reward-check-B");
            PlayerPrefs.Save();
        }
    }

    public static async void Batch()
    {
        try { Debug.Log(await Run()); EditorApplication.Exit(0); }
        catch (Exception error) { Debug.LogException(error); EditorApplication.Exit(1); }
    }
}
