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

    public static async UniTask InitializeAsync()
    {
        // 확률 ID 목록은 아래 테이블이 읽지 않으므로 함께 받는다.
        // 하나가 실패해도 모두 끝난 뒤 첫 오류를 던져, 재시도가 남은 작업과 겹치지 않게 한다.
        var errors = await UniTask.WhenAll(new[] {
            CaptureAsync(Chart.InitializeAsync()),
            CaptureAsync(Profile.InitializeAsync()),
            CaptureAsync(Character.InitializeAsync()),
            CaptureAsync(Item.InitializeAsync()),
            CaptureAsync(Shop.InitializeAsync()),
            CaptureAsync(Projectile.InitializeAsync())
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