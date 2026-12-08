using Cysharp.Threading.Tasks;
using UnityEngine;

// 아이템, 유닛, 스테이지 데이터 등을 관리하는 테이블
public static class Table
{
    public static CouponManager Coupon          { get; private set; } = new();
    public static ProfileItemTable Profile      { get; private set; } = new();
    public static CharacterTable Character      { get; private set; } = new();
    public static ItemTable Item                { get; private set; } = new();
    public static ShopTables Shop               { get; private set; } = new();
    public static ProjectileTable Projectile    { get; private set; } = new();

    // 로그인과 무관한 Addressables 정의 에셋. 부팅 시작에 미리 받기 시작하고 InitializeAsync는 같은 작업을 기다린다.
    private static AsyncLazy _assets;

    /// <summary>로그인 전에 받아도 되는 정의 에셋을 받는다. 실패하면 다음 호출이 다시 받는다.</summary>
    public static async UniTask PreloadAssetsAsync()
    {
        var assets = _assets ??= LoadAssetsAsync().ToAsyncLazy();
        try { await assets.Task; }
        catch { if (_assets == assets) _assets = null; throw; }
    }

    private static async UniTask LoadAssetsAsync()
    {
        var errors = await UniTask.WhenAll(new[] {
            CaptureAsync(Profile.InitializeAsync()),
            CaptureAsync(Character.InitializeAsync()),
            CaptureAsync(Item.InitializeAsync()),
            CaptureAsync(Projectile.InitializeAsync())
        });
        foreach (var error in errors)
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    public static async UniTask InitializeAsync()
    {
        // 확률 ID 목록은 아래 테이블이 읽지 않으므로 함께 받는다.
        // 하나가 실패해도 모두 끝난 뒤 첫 오류를 던져, 재시도가 남은 작업과 겹치지 않게 한다.
        var errors = await UniTask.WhenAll(new[] {
            CaptureAsync(Chart.InitializeAsync()),
            CaptureAsync(PreloadAssetsAsync()),
            CaptureAsync(Shop.InitializeAsync())
        });
        foreach (var error in errors)
            if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();

        Debug.Log("<color=green><b>Table</b></color> initialized successfully.");
    }

    private static async UniTask<System.Exception> CaptureAsync(UniTask task)
    {
        try { await task; return null; }
        catch (System.Exception error) { return error; }
    }
}