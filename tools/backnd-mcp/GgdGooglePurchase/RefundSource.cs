using System;
using System.Threading;
using System.Threading.Tasks;
using BackEnd;
using BACKND.Database;
using BACKND.Database.Exceptions;
using Newtonsoft.Json.Linq;

namespace BackendFunction;

/// <summary>환불을 찾아 회수하는 소스. 일일 확인 문을 연 요청에서 한 번 부른다. 실패는 본 요청을 막지 않는다.</summary>
internal interface IRefundSource
{
    Task RunAsync(RefundContext context);
}

/// <param name="Economy">호출 계정의 경제 서비스.</param>
internal sealed record RefundContext(Client Db, EconomyService Economy, string Owner, string Environment);

/// <summary>런타임 <c>refundSource</c>로 소스를 고른다. 두 소스의 회수 원장 키가 같아 바꿔 끼워도 두 번 회수하지 않는다.</summary>
internal static class RefundSources
{
    internal const string Google = "google", Backnd = "backnd";

    /// <summary>키가 없으면 google. 그 밖의 값(오타·null·빈 문자열)은 null이며 외부 대조만 끈다(배포 전 검사가 막는다).</summary>
    internal static string Parse(JToken value) => value == null ? Google
        : value.Type == JTokenType.String && (string)value is Google or Backnd ? (string)value : null;

    internal static IRefundSource Create(string source) => source switch
    {
        Google => new GoogleRefundSource(),
        Backnd => new BackndRefundSource(),
        _ => null
    };
}

/// <summary>Google Play 무효 구매 목록 전역 대조(<see cref="IapRefund.SyncAsync"/>). 환불 전용 서비스 계정 키가 있어야 동작한다.</summary>
internal sealed class GoogleRefundSource : IRefundSource
{
    private static bool keyMissingLogged;

    public async Task RunAsync(RefundContext context)
    {
        var db = context.Db;
        string environment = context.Environment;
        try
        {
            var key = GooglePlayVoided.Key;
            if (key == null)
            {
                if (!keyMissingLogged) Console.WriteLine("Refund sync: no service account key");
                keyMissingLogged = true;
                return;
            }
            // 다른 환경 테이블의 결제를 회수하지 않는다.
            if (!string.Equals(DbTables.Prefix, environment + "_", StringComparison.OrdinalIgnoreCase)) return;
            // 다른 계정의 회수가 호출 계정의 경제 로그·DEV 실패 사유에 섞이지 않게 별도 저장소로 커밋한다.
            var store = new BackndEconomyStore(db);
            string syncKey = IapRefund.SyncKey(environment);
            var report = await IapRefund.SyncAsync(new EconomyService(store), environment, BFunc.RefundAccess(db),
                new IapRefund.SyncStorage(
                    () => store.ReadOperation(syncKey),
                    async row =>
                    {
                        try { return await store.TryInsertOperation(row); }
                        catch (DatabaseException) { return false; }
                    },
                    store.TryUpdateRefundSync),
                async (start, end, page) =>
                {
                    using var timeout = new CancellationTokenSource(IapRefund.FetchTimeout);
                    return await GooglePlayVoided.ListAsync(key, start, end, page, timeout.Token);
                },
                () => DateTimeOffset.UtcNow);
            // 건수와 검토할 영수증 ID(해시)만 남긴다(토큰·주문 번호 없음).
            if (report.Status is not ("done_today" or "waiting" or "busy")) Console.WriteLine("Refund sync: " + environment + " " + report);
        }
        // Lambda 로그만 남긴다. 원격 게임 로그는 동기 호출이고 호출 계정 이름으로 남는다.
        catch (Exception error) { Console.WriteLine("Refund sync: " + environment + " failed " + error.GetType().Name); }
    }
}

/// <summary>뒤끝 환불 관리 목록으로 호출 계정의 환불을 회수한다(<see cref="BackndRefund.SyncAsync"/>). PRO 요금제가 없으면 목록 조회가 실패해 아무것도 하지 않는다.</summary>
internal sealed class BackndRefundSource : IRefundSource
{
    public async Task RunAsync(RefundContext context)
    {
        string environment = context.Environment;
        try
        {
            if (!string.Equals(DbTables.Prefix, environment + "_", StringComparison.OrdinalIgnoreCase)) return;
            var report = await BackndRefund.SyncAsync(context.Economy, context.Owner, environment, BFunc.RefundAccess(context.Db),
                (limit, offset) =>
                {
                    var response = Backend.Refund.GetRefundList(limit, offset, RefundSortOrder.DESC);
                    if (!response.IsSuccess()) { Console.WriteLine("Refund list: " + response.GetStatusCode()); return null; }
                    return JObject.Parse(response.GetReturnValuetoJSON().ToJson());
                },
                orderId =>
                {
                    var marked = Backend.Refund.UpdateRefundStatus(orderId, RefundStatus.REFUND_COMPLETED);
                    if (!marked.IsSuccess()) Console.WriteLine("Refund mark: " + marked.GetStatusCode());
                });
            if (report.Status != "done" || report.Seen > 0) Console.WriteLine("Refund sync (backnd): " + environment + " " + report);
        }
        catch (Exception error) { Console.WriteLine("Refund sync (backnd): " + environment + " failed " + error.GetType().Name); }
    }
}
