using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

// 뒤끝 펑션 검사 단위 목록. 새 검사 묶음은 여기에 등록한다.
// 인자 없음: 전체를 이 프로세스에서 차례로 실행(실패해도 계속). --list: 단위 목록. --only a,b: 고른 단위만.
// 단위마다 별도 프로세스로 돌리고 결과 파일을 남기는 것은 tools/backnd-mcp/run-tests.mjs가 한다.
Console.OutputEncoding = System.Text.Encoding.UTF8; // 실행기가 출력을 UTF-8로 읽는다(Windows 기본 코드페이지면 한글이 깨짐).
var units = new (string Name, string Summary, Func<Task> Run)[]
{
    ("google-purchase", "Play 영수증 서명·계정 바인딩, 지급 예약 형식, 서버 상품 지급표", GooglePurchaseChecks.RunAsync),
    ("economy", "EconomyService 공통 커밋: 잔액·동시 커밋·원장 재전송·보상 지급", EconomyChecks.RunAsync),
    ("research-upgrade", "upgrade_batch: 연구 노드·캐릭터 단계 묶음 확정", ResearchUpgradeChecks.RunAsync),
    ("character-upgrade", "character_upgrade 단건, 비용 차트 해석, 보유권 지급", CharacterUpgradeChecks.RunAsync),
    ("battle-run", "출격 예약·정산·광고 보너스·스태미나 충전", BattleRunChecks.RunAsync),
    ("round-reward", "라운드 도달 보상 상태·수령", RoundRewardClaimChecks.RunAsync),
    ("spend-batch", "spend_batch: 상점·스태미나·출격·출석·라운드 보상·미션 묶음", SpendBatchChecks.RunAsync),
    ("mail-coupon", "관리자 우편·웹 쿠폰 목록·수령", MailClaimChecks.RunAsync),
    ("mission-claim", "미션 진행 기록·수령", MissionClaimChecks.RunAsync),
    ("refund", "Google 무효 구매 대조·지급분 회수·이어 받기·하루 1회 확인 문", RefundChecks.RunAsync),
    ("remove-ads-restore", "광고 제거 구매 복구의 영수증당 계정 수 제한", RemoveAdsRestoreChecks.RunAsync),
    ("package-migration", "전환 전 패키지 구매 기록을 서버 한도로 이관", PackageMigrationChecks.RunAsync),
    ("economy-log", "확정된 지급·차감의 게임 로그 내용과 1회 기록", EconomyLogChecks.RunAsync),
    ("operation-retention", "원장 보존: 날짜 표시 행·v2 요청 30일 만료, 하루 1회 정리", OperationRetentionChecks.RunAsync),
    ("queue-retry", "클라이언트 대기열 재시도 상한(EconomyRetryGate)·소비 전송 판정(SpendSendPlan)·요청 ID(EconomyRequestId)", QueueRetryChecks.RunAsync),
    ("upgrade-projection", "강화 대기열 화면 표시(UpgradeProjection)", UpgradeProjectionChecks.RunAsync),
};

if (args.Contains("--list"))
{
    foreach (var unit in units) Console.WriteLine(unit.Name + "\t" + unit.Summary);
    return 0;
}

var selected = units;
int only = Array.IndexOf(args, "--only");
if (only >= 0)
{
    var names = only + 1 < args.Length ? args[only + 1].Split(',', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
    var unknown = names.Where(name => units.All(unit => unit.Name != name)).ToArray();
    if (names.Length == 0 || unknown.Length > 0)
    {
        Console.Error.WriteLine("Unknown unit: " + string.Join(",", unknown) + ". Use --list.");
        return 2;
    }
    selected = units.Where(unit => names.Contains(unit.Name)).ToArray();
}

var failed = new List<string>();
foreach (var unit in selected)
{
    var clock = Stopwatch.StartNew();
    try
    {
        await unit.Run();
        Console.WriteLine($"[OK] {unit.Name} {clock.Elapsed.TotalSeconds:0.0}s");
    }
    catch (Exception error)
    {
        // 각 묶음의 Check는 실패한 항목 이름을 예외 메시지로 던진다.
        failed.Add(unit.Name);
        Console.WriteLine($"[FAIL] {unit.Name}: {error.GetType().Name}: {error.Message}");
        Console.Error.WriteLine(error);
    }
}
Console.WriteLine($"{selected.Length - failed.Count} units passed, {failed.Count} failed" + (failed.Count > 0 ? ": " + string.Join(",", failed) : ""));
return failed.Count == 0 ? 0 : 1;
