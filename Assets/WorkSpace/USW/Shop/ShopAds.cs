using System;
using System.Threading;
using BackEnd;
using Cysharp.Threading.Tasks;
using GoogleMobileAds.Api;
using UnityEngine;

namespace GaeGGUL.Shop
{
    /// <summary>
    /// AdMob rewarded ads for shop products. The reward is granted by the caller only after the SDK
    /// reports an earned reward and the ad closes. Server-side verification (SSV) is not connected yet
    /// (design/gdd/rewarded-ads-architecture.md); until then the client grant is trusted.
    /// In the Editor the SDK shows its placeholder ad.
    /// </summary>
    public static class ShopAds
    {
        private const int RequestTimeoutSeconds = 15;
        private const int PresentationTimeoutSeconds = 180;

        /// <summary>Google's public rewarded test unit (Android).</summary>
        public const string TestRewardedUnitAndroid = "ca-app-pub-3940256099942544/5224354917";

        /// <summary>
        /// Editor, Development Build and INTERNAL_TEST_BUILD always load Google's test unit (same split as
        /// ChartEnvironment) so testing never requests or clicks real ads; release builds use the given unit.
        /// </summary>
#if UNITY_EDITOR || DEVELOPMENT_BUILD || INTERNAL_TEST_BUILD
        public static string ResolveUnitId(string adUnitId) => TestRewardedUnitAndroid;
#else
        public static string ResolveUnitId(string adUnitId) => adUnitId;
#endif
        private static UniTaskCompletionSource _initialized;
        private static bool _showing;

        // 클릭 시 대기를 없애려고 광고 한 개를 미리 받아 둔다. AdMob 보상형 광고는 1시간 뒤 만료된다.
        private const float CachedAdLifetimeSeconds = 55 * 60;
        private static RewardedAd _cached;
        private static string _cachedUnit;
        private static float _cachedAt;
        private static UniTaskCompletionSource _loading;
        private static string _loadingUnit;

        /// <summary>True on platforms where the AdMob SDK can show a rewarded ad.</summary>
        public static bool IsAvailable => Application.isEditor || Application.platform == RuntimePlatform.Android;

        private static async UniTask InitializeAsync(CancellationToken token)
        {
            if (_initialized == null)
            {
                var attempt = new UniTaskCompletionSource();
                _initialized = attempt;
                try
                {
                    MobileAds.RaiseAdEventsOnUnityMainThread = true;
                    MobileAds.Initialize(_ => attempt.TrySetResult());
                    await attempt.Task.AttachExternalCancellation(token);
                }
                catch
                {
                    _initialized = null;
                    throw;
                }
            }
        }

        /// <summary>Starts loading one ad in the background so the next ShowAsync can present it at once.</summary>
        public static void Preload(string adUnitId)
        {
            if (!IsAvailable || string.IsNullOrEmpty(adUnitId)) return;
            EnsureLoading(ResolveUnitId(adUnitId)).Forget();
        }

        private static UniTask EnsureLoading(string adUnitId)
        {
            if (HasCached(adUnitId)) return UniTask.CompletedTask;
            if (_loading != null && _loadingUnit == adUnitId) return _loading.Task;
            // 로드가 동기로 끝나면 _loading이 바로 비워지므로 지역 변수로 반환한다.
            var completion = new UniTaskCompletionSource();
            _loading = completion;
            _loadingUnit = adUnitId;
            LoadIntoCacheAsync(adUnitId, completion).Forget();
            return completion.Task;
        }

        private static async UniTaskVoid LoadIntoCacheAsync(string adUnitId, UniTaskCompletionSource completion)
        {
            try
            {
                var ad = await LoadAsync(adUnitId);
                if (ad != null)
                {
                    _cached?.Destroy();
                    _cached = ad; _cachedUnit = adUnitId; _cachedAt = Time.realtimeSinceStartup;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException) { Debug.LogWarning("[ShopAds] Preload failed: " + error.Message); }
            catch (OperationCanceledException) { }
            finally
            {
                if (_loading == completion) { _loading = null; _loadingUnit = null; }
                completion.TrySetResult();
            }
        }

        private static bool HasCached(string adUnitId)
        {
            if (_cached == null) return false;
            if (_cachedUnit == adUnitId && Time.realtimeSinceStartup - _cachedAt < CachedAdLifetimeSeconds && _cached.CanShowAd()) return true;
            _cached.Destroy();
            _cached = null;
            return false;
        }

        private static RewardedAd TakeCached(string adUnitId)
        {
            if (!HasCached(adUnitId)) return null;
            var ad = _cached;
            _cached = null;
            return ad;
        }

        /// <summary>Initializes the SDK and loads one ad with the request timeout; null when it could not load.</summary>
        private static async UniTask<RewardedAd> LoadAsync(string adUnitId)
        {
            using (var timeout = new CancellationTokenSource())
            using (timeout.CancelAfterSlim(TimeSpan.FromSeconds(RequestTimeoutSeconds), DelayType.Realtime))
                await InitializeAsync(timeout.Token);

            using (var timeout = new CancellationTokenSource())
            // 타이머를 CTS보다 먼저 정리한다. 남겨 두면 제한 시간 뒤 이미 정리된 CTS를 취소하려다 ObjectDisposedException이 난다.
            using (timeout.CancelAfterSlim(TimeSpan.FromSeconds(RequestTimeoutSeconds), DelayType.Realtime))
            {
                var loaded = new UniTaskCompletionSource<RewardedAd>();
                using (timeout.Token.Register(() => loaded.TrySetCanceled(timeout.Token)))
                {
                    RewardedAd.Load(adUnitId, new AdRequest(), (result, error) =>
                    {
                        if (error != null) Debug.LogWarning("[ShopAds] Load failed: " + error.GetMessage());
                        if (error != null || !loaded.TrySetResult(result)) result?.Destroy();
                        if (error != null) loaded.TrySetResult(null);
                    });
                    return await loaded.Task;
                }
            }
        }

        /// <summary>Shows the preloaded ad, or loads one first; true only when the reward was earned.
        /// placement는 분석 로그(ad_show)에 남는 광고 위치 이름이다.</summary>
        public static async UniTask<bool> ShowAsync(string adUnitId, string placement, CancellationToken token)
        {
            if (!IsAvailable || string.IsNullOrEmpty(adUnitId) || _showing) return false;
            adUnitId = ResolveUnitId(adUnitId);
            _showing = true;
            RewardedAd ad = null;
            string outcome = "error"; // 취소가 아닌 예외로 끝나면 남는 값
            try
            {
                token.ThrowIfCancellationRequested();
                ad = TakeCached(adUnitId);
                if (ad == null)
                {
                    // 미리 받던 광고가 있으면 새로 요청하지 않고 그 결과를 기다린다.
                    await EnsureLoading(adUnitId).AttachExternalCancellation(token);
                    ad = TakeCached(adUnitId);
                }
                token.ThrowIfCancellationRequested();
                if (ad == null || !ad.CanShowAd()) { outcome = "no_ad"; return false; }

                bool earned = false, failed = false;
                var closed = new UniTaskCompletionSource();
                ad.OnAdFullScreenContentClosed += () => closed.TrySetResult();
                ad.OnAdFullScreenContentFailed += error => { failed = true; Debug.LogWarning("[ShopAds] Show failed: " + error.GetMessage()); closed.TrySetResult(); };
                using var presentation = CancellationTokenSource.CreateLinkedTokenSource(token);
                using var presentationTimer = presentation.CancelAfterSlim(TimeSpan.FromSeconds(PresentationTimeoutSeconds), DelayType.Realtime);
                ad.Show(_ => earned = true);
                try
                {
                    await closed.Task.AttachExternalCancellation(presentation.Token);
                    // Mediation adapters can report the reward after their close callback.
                    if (!earned)
                    {
                        using var grace = CancellationTokenSource.CreateLinkedTokenSource(presentation.Token);
                        using var graceTimer = grace.CancelAfterSlim(TimeSpan.FromSeconds(2), DelayType.Realtime);
                        await UniTask.WaitUntil(() => earned, cancellationToken: grace.Token);
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                bool rewarded = earned && !token.IsCancellationRequested;
                outcome = rewarded ? "rewarded" : token.IsCancellationRequested ? "canceled" : failed ? "failed" : "closed";
                return rewarded;
            }
            catch (OperationCanceledException) { outcome = "canceled"; return false; }
            finally
            {
                ad?.Destroy();
                _showing = false;
                // 다음 시청을 위해 바로 다음 광고를 받아 둔다.
                EnsureLoading(adUnitId).Forget();
                GameLog.Send("ad_show", new Param { { "placement", placement }, { "result", outcome } });
            }
        }
    }
}
