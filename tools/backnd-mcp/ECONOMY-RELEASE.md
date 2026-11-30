# GGD 출시 경제 구현 기록

**상태 `LIVE_BLOCKED`**. DEV 검증용 함수와 Unity 내부 빌드 경로가 준비되어 있다. 기존 계정의 경제 데이터 이관, 나머지 지급 경로, 실제 DEV 권한·경합·Play 검증을 거쳐야 출시할 수 있다.

## 권한 경계

`PlayerData`의 UI 인터페이스는 유지한다. 내부 Android 빌드에 `GGD_SERVER_ECONOMY`와 `INTERNAL_TEST_BUILD`를 모두 설정하면 잔액은 서버 리비전이 포함된 스냅샷에서 표시한다. 일반 저장은 `EconomySettingsSaveId`, 프로필 아이콘·프레임, 피해 숫자·진동 설정만 보낸다. 설정 재시도 기록과 SaveId는 구형 빌드의 경제 저장과 분리해, 롤백 후 구형 앱이 설정용 기록을 경제 저장으로 해석하지 못하게 한다. 기존 앱이 자기 게임 정보 행에 쓰더라도 경제 원본은 바뀌지 않아야 한다. 이 보장은 콘솔에서 아래 테이블의 클라이언트 읽기·쓰기를 해제해야 성립한다.

`GgdGooglePurchase`의 행동 핸들러는 뒤끝 로그인 사용자와 서버 자료로 변경 계획을 만든다. `EconomyService`가 요청을 원장과 대조하고, `BackndEconomyStore`가 계정 기본 키와 현재 리비전을 조건으로 상태를 쓰면서 작업 기록을 삽입한다. Google 지급은 동일 트랜잭션에 토큰 기본 키 지급 기록을 추가한다. 트랜잭션 작업 수는 상점 2개, Google 지급 3개다. 상점의 최종 거절도 동일 기본 키를 삽입하므로 나중에 끝나는 요청이 같은 키로 다시 지급할 수 없다. 검증된 결제 토큰은 일시적인 잔액 상한이 해소된 뒤 같은 키로 다시 지급할 수 있다. 클라이언트는 낮은 리비전의 결과로 최신 화면을 덮어쓰지 않는다. [뒤끝펑션 DB 권한과 조건부 트랜잭션](https://docs.backnd.com/sdk-docs/function/backnd-features/database/) · [기존 게임 정보 SetUpdate](https://docs.backnd.com/sdk-docs/backend/base/game-information/transaction/crud/update/)

출시 후보의 미이관 경로에는 로컬 지급 대체를 연결하지 않는다. 일반 기존 빌드는 이전 데이터 형식을 계속 사용하므로, 이 구현을 운영 전환으로 취급하면 안 된다. 운영 전환 시 구형 클라이언트 차단, 신뢰 가능한 초기 값과 과거 주문 이력의 1회 이관, 저장·소비 경로 전환을 같은 릴리스에서 검증한다.

## 경로와 적용 상태

| 행동 | 기존 위치 | 이번 적용과 남은 출시 조건 |
| --- | --- | --- |
| Google Play 다이아·패키지·광고 제거 | `IAPManager`, `DiamondPurchaseService`, `GgdGooglePurchase/Function.cs` | `qa_grant`에서 공식 검증 → 검증 원장 → 공통 트랜잭션. 일반 `status`와 `grant`는 활성화 차단. QA 결과로 Play 확정하지 않는다. 구형 기록만 있는 주문은 대조 후 신뢰 원장에 이관해야 한다. |
| 다이아로 골드·정수 교환 | `AccountShopHost.PurchaseAsync`, `PlayerDataController.TryPurchaseShopItem` | 내부 `buy_exchange`. 서버 `DEV_ShopCatalog`에서 고정 상품 전체를 검증해 다이아 차감과 지급을 함께 반영한다. 표시 조건이 바뀐 경우 차감하지 않는다. |
| 일일 상점 | `DailyShopManager.BuyItem`, `AccountShopHost` | 내부 `buy_daily`. 현재 고정 진열 규칙에 맞춰 `DEV_ShopDailyList`를 읽고 KST 05시 경계의 계정별 구매 한도와 잔액, 지급을 함께 커밋한다. |
| 광고 상점 | `AccountShopHost`, `ShopAds` | 내부 빌드에서 광고 지급 차단. 광고 서버 검증 이벤트 ID 및 광고 제거 권한·한도의 서버 적용 필요. |
| 출석·이벤트·퀘스트 | `AttendanceService`, `AttendanceRules`, `EventMissions`, `AttendanceEventRuntime` | 내부 수령 차단. 누적 방문과 7일 순환 자료를 서버로 옮기고 스태미나 지급까지 원자적으로 처리해야 한다. 기존 로컬 이벤트 진행은 서버 수령 근거로 사용하지 않는다. |
| 우편·쿠폰 | `MailManager`, `MailGateway`, `CouponManager`, `WebCouponService` | 내부 수령 및 새 쿠폰 등록 진입 차단. 공식 소비가 먼저 끝났을 때 복구하기 위해 최초 보상과 안정적 우편·쿠폰 식별자를 지급 원장과 대조해야 한다. |
| 캐릭터 지급·해금·성장, 연구, 진입권·스태미나 | `DeckUpgradeService`, `AccountDeckUpgradeStore`, `PlayerDataController` | 내부 빌드의 기존 지급·강화·유료 충전·출격 예약 차단. 서버 보유량·레벨·비용, 지급 결과의 인벤토리 표시와 권한 적용 필요. 현재 일반 스태미나 회복은 내부 표시만 갱신하고 보호 저장소에 기록하지 않는다. |
| 라운드 보상·전투 결과·광고 보너스 | `RoundReachRewards`, `BattleRewardHandoff`, `PlayerDataController` | 내부 기존 지급 차단. 서버의 계정 귀속 run ID, 검증 가능한 결과 및 일괄 정산 필요. 전투 중 임시 아이템과 재화 계산은 그대로 둔다. |
| 업적·운영자·외부 지급 | 실제 출시 경로와 콘솔 설정 확인 필요 | 현재 공용 지급 RPC가 없다. 권한 있는 행위별 라우트와 승인·감사 계약 확보 후 연결한다. |

신규 경로를 열 때는 인증된 행동, 서버 산정 입력, 자연키 및 요청키, 트랜잭션 조건, 중복·유실 테스트, 로그 분류를 함께 검토한다. `npm test`의 경제 경계 검사가 보호 테이블에 대한 직접 쓰기와 Unity 허용 목록의 일부 회귀를 탐지한다. 보호 저장소에 대한 기존 앱 및 SDK 직접 쓰기의 거절은 DEV 콘솔에서도 검증한다.

## 신규 경로의 개발 규칙

- 서버 핸들러만 영구 보상·소비·회수 계획을 작성한다. 사용자, 가격, 수량, 테스트 환경은 인증·카탈로그·서버 설정에서 얻는다. Unity에 임의 지급 메서드를 추가하지 않는다.
- 인앱 구매 토큰, 기간별 수령 키, 범용 요청 ID는 각자의 중복 방지 단위다. 같은 요청 ID에 다른 행동이나 가격 조건이 들어오면 거절한다. 새 요청 ID로 일일 한도나 기존 지급 건을 우회할 수 없다.
- 처리 결과가 유실되면 같은 작업 키로 조회한다. 게임 정보 절대값이나 로컬 콜백에서 권위를 얻는 경로는 출시 후보에서 닫는다. 원본 영수증과 인증 키를 로깅하지 않는다.
- 지급과 차감에 필요한 모든 조건이 검증돼야 공통 서비스를 호출할 수 있다. 다른 뒤끝 시스템에서 먼저 소비하는 보상은 수령 정보의 복구 계약까지 확인 후 활성화한다.

## DEV 콘솔 스키마

모두 자유 테이블이며 클라이언트 읽기·쓰기 전부 해제. PK는 문자열, 자동 증가 해제. 새 쓰기의 컬럼은 전부 명시해 기본값에 의존하지 않는다. `Items`는 최대 8 KiB이며 `Result`는 이를 포함한 전체 UTF-8 스냅샷을 저장할 수 있어야 한다. 콘솔에서 문자열 한도를 확인한다. **기존 게임 정보의 값은 자동 이관하지 않는다.**

| 테이블 | PK | 나머지 컬럼 |
| --- | --- | --- |
| `EconomyState` | `Owner` | long `Revision`, int `Diamond`, `Gold`, `Essence`, `MigrationVersion`, bool `RemoveAds`, string `Items`, `DailyShopDay`, `DailyShopPurchases` |
| `EconomyOperation` | `Key` | string `Owner`, `Action`, `InputHash`, `Outcome`, `Result`, `CommittedAt`, long `Revision` |
| `GooglePurchaseVerification` | `ReceiptId` | string `Owner`, `Environment`, `ProductId`, `OrderHash`, `VerificationNonce`, `VerifiedAt`, int `Diamond`, `Gold`, `Essence` |
| `GooglePurchaseGrant` | `ReceiptId` | string `Owner`, `Environment`, `ProductId`, `OrderHash`, `Period`, `GrantedAt`, `OperationKey`, long `Diamond`, `Gold`, `Essence` |

- DEV 경제 계정 준비에는 검증된 Google QA 지급 또는 운영자가 승인한 신규 테스트 행을 사용한다. 테스트 행은 `Owner`를 지정 DEV 계정 inDate로, `Revision`을 1, `MigrationVersion`을 0, `Items` 및 `DailyShopPurchases`를 `{}`, `DailyShopDay`를 빈 문자열로 둔다. 테스트 잔액은 운영 값과 분리한다. 이 설정은 장기 데이터 이관 절차와 별개다.
- 내부 테스트는 별도 DEV 프로젝트에 기존 로그인용 `PlayerData` 행이 있는 계정을 사용한다. 스키마 지정 테이블에는 문자열 `EconomySettingsSaveId`를 허용해야 한다.
- 실제 사용자 이관은 DEV에서 쓰기 동결 하에 검산한 승인 스냅샷, 단일 원자적 이관 기록 및 과거 주문 토큰 대조가 필요하다. DEV 롤백은 먼저 플래그와 테스트 함수를 닫고 보호 원장을 보존한다. 원장이 이미 있는 계정에 다시 초기 값을 넣지 않는다.
- DEV와 LIVE는 분리된 프로젝트·권한으로 관리한다. JWT JSON·Play RSA와 패키지, Play 라이선스 테스터 설정은 [Google Play 운영 가이드](GOOGLE-PLAY-IAP.md)를 따른다.

## 빌드와 DEV 연동

저장소 루트 기준이다. DEV 배포는 프로필 프로젝트·인증·사용자 승인 확인 후에만 실행한다.

```powershell
$backendCli = "$env:LOCALAPPDATA/AFI/Function/bin/backend.exe"
$functionProject = (Resolve-Path 'tools/backnd-mcp/GgdGooglePurchase').Path
dotnet run --project tools/backnd-mcp/test/GooglePurchaseChecks.csproj
npm --prefix tools/backnd-mcp test
& $backendCli config --profile ggd-dev
# 로컬 환경 설정은 configure_google_purchase_function(DEV, databaseId, googlePlayPublicKey, testAccountInDate).
node --input-type=module -e "import {functionBuild} from './tools/backnd-mcp/functions.mjs'; console.log(await functionBuild('DEV'))"
$env:GGD_PURCHASE_ENVIRONMENT = 'DEV'
& $backendCli deploy GgdGooglePurchase --project $functionProject --profile ggd-dev --dry-run --non-interactive
# 대상과 승인 확인 후
& $backendCli deploy GgdGooglePurchase --project $functionProject --profile ggd-dev --yes --non-interactive
& $backendCli invoke GgdGooglePurchase --project $functionProject --profile ggd-dev --data default
```

- `qa_ready`와 테이블 접근을 확인한다. 다른 계정, 인증 없는 호출, 구형 앱과 일반 SDK로 보호 테이블 읽기·쓰기를 시도해 거절되는지 확인한다. 로컬 `backend debug`는 배포 함수의 서버 권한을 검증하는 대체 수단이 아니다. [뒤끝펑션 DB 권한](https://docs.backnd.com/sdk-docs/function/backnd-features/database/)
- Unity Android의 Scripting Define Symbols에 `GGD_SERVER_ECONOMY`를 추가한 뒤 내부 테스트 빌드 메뉴로 빌드한다. 기존 내부 빌드 도구가 `INTERNAL_TEST_BUILD`를 추가한다. 골드·정수 교환, 일일 무료 및 유료 상품을 실행한다. 동일 요청 ID를 재전송하고 상품·표시 조건을 바꿔 재전송한다. 새 요청 ID로도 일일 한도를 넘길 수 없는지 확인한다. 잔액이 두 상품 중 하나만 구매할 수 있도록 준비해 두 기기 또는 동시 호출로 경합시킨다.
- 결제 DEV 검증에는 지정 계정과 동일 패키지의 미확정 Play 라이선스 테스트 주문과 전용 테스트 하네스가 필요하다. 현재 일반 Unity 구매 버튼은 이 테스트 주문 생성에 사용하지 않는다. 하네스는 원본 영수증을 로그·저장소에 남기지 않고 `qa_grant`에 전달한다. 지원되지 않는 테스트 구분이나 환불 상태를 익숙한 응답 값으로 추정하지 않는다. [Play Billing 테스트](https://developer.android.com/google/play/billing/test)

## 확인 결과와 출시 차단 사유

- `dotnet run --project tools/backnd-mcp/test/GooglePurchaseChecks.csproj`에서 Google Play 검사 43개와 경제 검사 31개 통과. 최종 DLL을 독립 검증에서도 다시 실행했다.
- `npm --prefix tools/backnd-mcp test` 20개 통과. 이 중 3개는 경제 직접 쓰기 경계, 설정 저장 허용 목록, 우편 사전 차단 검사다.
- 뒤끝 CLI 1.1.1의 .NET 8 Linux x64 Release 빌드, 프로젝트 빌드 도구와 DEV 배포 dry-run 통과. 로컬 `ggd-dev` 인증 프로필 조회는 `AUTH_REQUIRED`였다.
- Unity 6000.3.11f1의 현재 Bee 응답 파일과 Roslyn으로 Editor 및 내부 Android 심볼 조합의 C# 컴파일을 확인했다. Unity PlayMode, 서명 Android 패키지 및 실제 기기 테스트는 미실행이다.
- 독립 검토 중 찾은 최종 거절 경합, 롤백 기록 혼용, 잔액 상한 이후 영수증 복구 이슈를 수정하고 재검증했다. DEV와 LIVE 모두 실제 배포를 하지 않았다.

| 범위 | 상태 |
| --- | --- |
| T02–T04, T06, T12–T14, T16, T22–T24 일부 | 로컬 서명·파서와 저장소 모형으로 계정·수량·재시도·PK 충돌·경합·상한 검증. Play·뒤끝 실제 결과는 미실행. |
| T01, T05, T07–T11, T15, T21, T27–T28 통합 | 실제 기기, JWT, 뒤끝 테이블 및 ACL, 테스트 주문 필요. 운영 모드의 신규 Play 확정은 비활성. |
| T17–T20, T25 및 데이터 이관 | 해당 보상·발생 조건과 이관·운영자 정책 구현 전. 개인 데이터나 과거 거래를 변경하지 않았다. |
| T26 | 보호 빌드 저장 필드 허용 목록을 로컬 정적 검사. 구형 앱과 SDK의 보호 저장소 접근은 DEV에서 확인해야 한다. |

1. **P0**. 보호 저장소 권한, 조건부 커밋 및 독립된 DEV·LIVE 프로젝트를 실제 서버에서 확인해야 한다. 기존 운영 빌드의 게임 정보는 본인 쓰기가 허용된다.
2. **P0**. 유료 재화 이관 기준과 구형 주문 원장 출처를 확정해야 한다. 로컬 과거 지급 기록만으로 주문을 확정하는 경로는 중지했다.
3. **P0**. 뒤끝 공식 응답에 테스트 여부, 현재 승인·소비 상태·수량이 노출되지 않는다. Play 격리와 환불 정책, 실기기 미확정 주문 및 승인 기한을 검증해야 한다.
4. **P0**. 출석, 광고 상점, 우편·쿠폰, 강화·성장·강화재료, 전투 영구 정산과 운영자 조정은 내부 빌드에서 활성화할 수 없다. 실존 경로를 이관한 뒤 릴리스 검사를 완료한다.
5. **P1**. 가격 확인에 CDN 목록·콘텐츠 호출이 필요하다. 신규 교환은 인증·원장·상태 읽기와 2작업 트랜잭션을 실행한다. 호출 한도, 원장 보존 정책, 실제 데이터 크기와 응답 지연은 DEV에서 측정한다.
