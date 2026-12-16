using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using HSD.UI.Setting;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 로비·인게임 어디서나 쓰는 공용 팝업: 구매 확인, 서버 대기 로딩, 보상 획득.
/// 확인·보상 팝업은 인게임 설정의 "로비로 이동" 확인 팝업을 복제한 프리팹이다 (AppPopupPrefabBuilder).
/// </summary>
public static class AppPopups
{
    private const string ConfirmPath = "UI/AppConfirmPopup";
    private const string RewardPath = "UI/AppRewardPopup";
    private const string LoadingPath = "UI/AppLoadingOverlay";

    private static Transform _root;
    private static UI_Popup_Confirm _confirm;
    private static UI_Popup_Reward _reward;
    private static UI_LoadingOverlay _loading;
    private static int _busy;

    /// <summary>예를 누르면 true. 아니요·배경 터치는 false.</summary>
    public static UniTask<bool> ConfirmAsync(string title, string message)
    {
        var popup = Get(ref _confirm, ConfirmPath);
        if (popup == null) return UniTask.FromResult(false); // 확인을 받지 못하면 구매하지 않는다.
        var done = new UniTaskCompletionSource<bool>();
        popup.OnClosed = () => done.TrySetResult(false);
        popup.Show(title, message, () => done.TrySetResult(true), () => done.TrySetResult(false));
        return done.Task;
    }

    internal static bool IsShowing => _busy > 0 || (_confirm != null && _confirm.gameObject.activeInHierarchy)
        || (_reward != null && _reward.gameObject.activeInHierarchy);

    internal static UniTask<bool> AlertAsync(string title, string message)
    {
        var popup = Get(ref _confirm, ConfirmPath);
        if (popup == null) return UniTask.FromResult(false);
        var done = new UniTaskCompletionSource<bool>();
        bool confirmed = false;
        popup.OnClosed = () => done.TrySetResult(confirmed);
        popup.Show(title, message, () => confirmed = true, canCancel: false);
        return done.Task;
    }

    /// <summary>반투명 배경과 스피너로 입력을 막는다. 돌려받은 값을 Dispose하면 닫힌다. 겹쳐 호출해도 된다.</summary>
    public static IDisposable Busy()
    {
        var overlay = Get(ref _loading, LoadingPath);
        if (overlay != null) overlay.Show();
        _busy++;
        return new BusyScope();
    }

    /// <summary>획득한 보상을 아이콘·수량 슬롯으로 보여 주고, 닫힐 때까지 기다린다.</summary>
    public static UniTask ShowRewardsAsync(IReadOnlyList<(Sprite Icon, int Amount)> rewards, string title = null)
    {
        var popup = Get(ref _reward, RewardPath);
        return popup == null || rewards == null || rewards.Count == 0 ? UniTask.CompletedTask : popup.ShowAsync(title ?? L10n.Get("ui_title_reward"), rewards);
    }

    /// <summary>"1,000", "+30", "100개" 같은 표시 문자열의 숫자만 읽는다. 숫자가 없으면 0.</summary>
    public static int Amount(string text)
    {
        long value = 0;
        foreach (char c in text ?? "")
            if (c is >= '0' and <= '9' && (value = value * 10 + (c - '0')) > int.MaxValue) return int.MaxValue;
        return (int)value;
    }

    /// <summary>보상 팝업 프리팹에 지정된 스태미나 아이콘.</summary>
    public static Sprite StaminaIcon => Get(ref _reward, RewardPath)?.StaminaIcon;

    private sealed class BusyScope : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _busy = Math.Max(0, _busy - 1);
            if (_busy == 0 && _loading != null) _loading.Hide();
        }
    }

    private static T Get<T>(ref T cached, string path) where T : Component
    {
        if (cached != null) return cached;
        var prefab = Resources.Load<T>(path);
        if (prefab == null)
        {
            Debug.LogWarning("[AppPopups] 프리팹이 없습니다: Resources/" + path);
            return null;
        }
        cached = UnityEngine.Object.Instantiate(prefab, Root(), false);
        cached.gameObject.SetActive(false);
        // 로딩 오버레이가 항상 맨 위에 와서 팝업 조작까지 막는다.
        if (_loading != null) _loading.transform.SetAsLastSibling();
        return cached;
    }

    private static Transform Root()
    {
        if (_root != null) return _root;
        var go = new GameObject("AppPopups", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        UnityEngine.Object.DontDestroyOnLoad(go);
        var canvas = go.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 5000;
        var scaler = go.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1080, 1920);
        scaler.matchWidthOrHeight = 0f;
        _root = go.transform;
        return _root;
    }
}
