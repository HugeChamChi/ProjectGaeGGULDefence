# GGD 출시 경제 구현 기록

**상태 `LIVE_BLOCKED`**. Unity의 일반 Android APK·AAB 빌드는 경제 전환 준비 중 차단된다. 뒤끝 펑션 실행이 다시 가능해지면 DEV에서 보호 DB 권한, 이관, Play 테스트 주문, 재시도를 실제로 확인해야 한다.

## 호출 인증과 키

- 뒤끝의 공개 문서에서 배포·삭제와 Unity 호출에 같은 Function Auth Key를 사용한다. 호출만 허용된 키는 공개 문서에서 확인되지 않았다. 보호 DB를 여는 공개 호출 경로에는 뒤끝이 지원하는 사용자 인증 전달 방식과 서버에만 보관하는 Function Auth Key가 필요하다. [뒤끝 키 발급](https://docs.backnd.com/sdk-docs/function/intro/) · [CLI 인증과 권한](https://docs.backnd.com/sdk-docs/function/cli/setting/)
- Unity 빌드 검사에서 `TheBackend/Resources`의 Function Auth Key가 들어 있는 빌드를 거절한다. 전용 내부 상점 빌드는 일반 Android 출시 차단에서만 제외된다. 키가 필요한 DEV 함수 호출은 운영자 CLI에서 검증한다.
- 사용 중인 테스트 계정의 비밀번호는 계정의 뒤끝 프로젝트를 확인한 후 별도로 교체한다. 로컬 Unity 에디터에는 `GGD_EDITOR_LOGIN_ID`와 `GGD_EDITOR_LOGIN_PASSWORD`를 에디터 프로세스 환경으로 전달한다. 기존 소스에 들어 있던 값은 이미 유출된 것으로 취급한다. [뒤끝 커스텀 비밀번호 변경](https://docs.backnd.com/sdk-docs/backend/base/user/custom/password/)

## 권한 경계

`PlayerData`의 UI 인터페이스는 유지한다. `GGD_SERVER_ECONOMY`와 `INTERNAL_TEST_BUILD`가 적용된 Android에서는 잔액과 아이템을 서버 리비전이 포함된 스냅샷에서 표시한다. 일반 저장은 `EconomySettingsSaveId`, 프로필 아이콘·프레임, 피해 숫자·진동 설정, 튜토리얼 완료, 선택한 족장 ID만 보낸다. 족장 선택은 서버 보유권을 확인하며 캐릭터 보유권이나 레벨을 옛 SDK 문서에 저장하지 않는다. 기존 앱과 구형 저장의 접근 권한은 별도 운영 이관이 필요하며, 아래 보호 테이블의 읽기·쓰기 접근은 콘솔에서 차단한다.

`GgdGooglePurchase`의 행동 핸들러는 뒤끝 로그인 사용자와 서버 자료로 변경 계획을 만든다. `EconomyService`가 요청을 원장과 대조하고, `BackndEconomyStore`가 계정 기본 키와 현재 리비전을 조건으로 상태를 쓰면서 작업 기록을 삽입한다. Google 지급은 동일 트랜잭션에 토큰 기본 키 지급 기록을 추가한다. 트랜잭션 작업 수는 상점 2개, 일반 Google 지급 3개, 한도 카운터가 있는 패키지 지급 4개다. 상점의 최종 거절도 동일 기본 키를 삽입하므로 나중에 끝나는 요청이 같은 키로 다시 지급할 수 없다. 검증된 결제 토큰은 일시적인 잔액 상한이 해소된 뒤 같은 키로 다시 지급할 수 있다. 클라이언트는 낮은 리비전의 결과로 최신 화면을 덮어쓰지 않는다. [뒤끝펑션 DB 권한과 조건부 트랜잭션](https://docs.backnd.com/sdk-docs/function/backnd-features/database/) · [기존 게임 정보 SetUpdate](https://docs.backnd.com/sdk-docs/backend/base/game-information/transaction/crud/update/)

출시 후보의 미이관 경로에는 로컬 지급 대체를 연결하지 않는다. 일반 기존 빌드는 이전 데이터 형식을 계속 사용하므로, 이 구현을 운영 전환으로 취급하면 안 된다. 운영 전환 시 구형 클라이언트 차단, 신뢰 가능한 초기 값과 과거 주문 이력의 1회 이관, 저장·소비 경로 전환을 같은 릴리스에서 검증한다.

## 경로와 적용 상태

| 행동 | 기존 위치 | 이번 적용과 남은 출시 조건 |
| --- | --- | --- |
| Google Play 다이아·패키지·광고 제거 | `IAPManager`, `DiamondPurchaseService`, `GgdGooglePurchase/Function.cs` | `qa_grant`는 뒤끝 공식 검증과 지급만 수행한다. 별도 옵션인 `qa_play_grant`는 Play 상태를 조회하고 테스트 지급 이후 서버에서 승인·소비한다. 일반 `status`와 `grant`는 비활성이다. |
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

모두 자유 테이블이며 클라이언트 읽기·쓰기를 전부 해제한다. PK는 문자열이고 자동 증가는 해제한다. `Items`와 `DailyShopPurchases`는 필드당 UTF-8 4,000바이트를 넘기지 않는다. 원장 `Result`는 호환을 위해 `{}`를 쓰며, 재시도는 원장 리비전 이상의 보호 상태를 읽는다. [뒤끝 DB 자료형 한도](https://docs.backnd.com/sdk-docs/database/data-modeling/)

| 테이블 | PK | 나머지 컬럼 |
| --- | --- | --- |
| `EconomyState` | `Owner` | long `Revision`, int `Diamond`, `Gold`, `Essence`, `MigrationVersion`, bool `RemoveAds`, string `Items`, `DailyShopDay`, `DailyShopPurchases` |
| `EconomyOperation` | `Key` | string `Owner`, `Action`, `InputHash`, `Outcome`, `Result`, `CommittedAt`, long `Revision` |
| `EconomyOpeningBalance` | `Owner` | int `Version`, `Diamond`, `Gold`, `Essence`, bool `RemoveAds`, string `Items`, `PackageCounts` |
| `EconomyImportedPurchase` | `ReceiptId` | string `Owner`, `ProductId`, `OrderHash` |
| `EconomyPackagePurchaseCount` | `Key` | int `Count` |
| `GooglePurchaseVerification` | `ReceiptId` | string `Owner`, `Environment`, `ProductId`, `OrderHash`, `VerificationNonce`, `VerifiedAt`, int `Diamond`, `Gold`, `Essence` |
| `GooglePurchaseGrant` | `ReceiptId` | string `Owner`, `Environment`, `ProductId`, `OrderHash`, `Period`, `GrantedAt`, `OperationKey`, long `Diamond`, `Gold`, `Essence` |

- DEV 신규 지갑과 기존 잔액 준비에는 운영자가 검산한 `EconomyOpeningBalance`를 사용한다. `Owner`는 지정 계정의 inDate, `Version`은 1로 설정한다. `Items`에는 `{"unit:42":1,"chief:3":1}`처럼 보유 유형과 대상 ID를 기록한다. 이전 실험용 데이터에 숫자 키가 있다면 검증된 유형으로 변환한 뒤 적용한다.
- `PackageCounts`에는 기존 승인 수량을 `{"package_first_adventure:account":1,"package_weekly_growth:2026-11-30":1}`처럼 넣는다. 주 시작은 KST 월요일 05시다. 아이템과 한도 내역이 비어 있으면 각 필드에 `{}`를 넣는다. 첫 인증 스냅샷 요청은 지갑, 이관 원장, 최대 8개 한도 카운터를 한 트랜잭션에 기록한다. 이미 있는 지갑은 그대로 사용하며 새 유료 주문은 지갑을 초기화할 수 없다.
- 이전 Play 지급 이력은 검증된 토큰 해시를 `EconomyImportedPurchase`에 먼저 등록한다. `ReceiptId`는 `GooglePlay:`와 토큰의 소문자 SHA-256 해시를 이어 붙인다. 행이 있는 주문은 수동 대조로 넘겨 중복 지급을 막는다. 과거 레거시 데이터의 검산 원본, 운영 이력 적재, 전체 신규 로그인용 `PlayerData` 행 자동 개설은 출시 전 작업이다. [뒤끝 DB 트랜잭션 작업 수 한도](https://docs.backnd.com/sdk-docs/database/transaction/)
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
- 뒤끝 CLI로 골드·정수 교환, 일일 무료 및 유료 상품을 검증한다. 같은 요청 ID 재전송, 가격 변경, 새 요청 ID로 한도 초과, 동시 차감 및 유실 요청을 확인한다. Android 보호 경로의 실기기 검증은 안전한 호출 경로가 확보된 뒤 `GGD_SERVER_ECONOMY`와 내부 빌드 메뉴를 사용한다.
- 결제 DEV 검증에는 지정 계정과 동일 패키지의 미확정 Play 라이선스 테스트 주문과 전용 테스트 하네스가 필요하다. 현재 일반 Unity 구매 버튼은 이 테스트 주문 생성에 사용하지 않는다. 하네스는 원본 영수증을 로그·저장소에 남기지 않고 `qa_grant`에 전달한다. 지원되지 않는 테스트 구분이나 환불 상태를 익숙한 응답 값으로 추정하지 않는다. [Play Billing 테스트](https://developer.android.com/google/play/billing/test)

## 확인 결과와 출시 차단 사유

2026-11-30에 재실행한 결과다.

- `dotnet run --project tools/backnd-mcp/test/GooglePurchaseChecks.csproj`에서 Google Play 검사 59개와 경제 검사 49개가 통과했다. 여기에는 모의 Play 서버와 저장소 경합 검사가 포함된다.
- `npm --prefix tools/backnd-mcp test` 22개와 뒤끝 CLI DEV 함수 로컬 빌드가 통과했다.
- 현재 Unity 소스와 Bee 참조로 Editor와 보호 Android 심볼 조합을 C# 컴파일했다. Unity Pipeline 연결이 없어 PlayMode와 실제 Android 패키지 빌드는 실행하지 못했다.
- 별도 검토와 수정분 검토를 완료했다. 실제 DEV 테이블 ACL·경합·계정 적재, 기기 로그인, Play 주문 및 환불, DEV·LIVE 배포는 실행하지 않았다. `qa_ready`는 테이블 조회만 확인한다.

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
6. **P0**. Play LIVE 활성화 전 결제 시작 시 구매 자격, 서버 한도 표시, 승인·소비 복구 작업과 RTDN 또는 Voided Purchases를 연결한다. DEV의 수동 재호출로 테스트한 환불은 잔액이 충분한 소비 상품만 회수한다. 이미 쓴 상품, 광고 제거, 기존 주문과 거절된 결제의 운영 환불은 정책 및 실제 콘솔 권한 검증이 필요하다.
