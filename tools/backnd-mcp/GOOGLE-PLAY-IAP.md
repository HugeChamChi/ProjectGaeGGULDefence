# Google Play 결제 운영 가이드

| 구성 | 확인한 버전 |
| --- | --- |
| Unity Editor / Unity IAP | 6000.3.11f1 / `com.unity.purchasing` 5.4.2 |
| Unity 뒤끝베이스 | `Assets/TheBackend/Plugins/Backend.dll` 5.18.3 |
| 뒤끝펑션 / 내장 뒤끝베이스 | CLI와 템플릿 1.1.1 / `Backend.dll` 5.18.17, SDK 스냅샷 `d6ef1b2188e3ac9b` |

## 검증과 지급

현재 변경은 **DEV 결제 검증 단계**입니다. 게임 상점의 신규 결제는 DEV와 LIVE 모두 닫혀 있습니다. 실제 게임 재화 이관 전에는 지정 DEV 계정의 격리 지갑에서만 지급 트랜잭션을 검증합니다.

1. Unity는 `PendingOrder.Info.Receipt`와 확인용 상품 ID를 `GgdGooglePurchase`로 보냅니다. 함수는 로그인 사용자 정보를 서버에서 확인하고, Play Billing RSA 공개키로 영수증의 원본 JSON 서명을 확인합니다. 서명된 패키지명, 상품, 주문 ID, 구매 토큰, 난독화 계정 ID, 구매 상태와 수량을 확인합니다.
2. 함수는 구매 토큰 해시를 기본 키로 하는 `iap_purchase` 행을 `reserved` 상태로 먼저 생성합니다. 이 행에는 주문 해시, 계정, 상품, 서버 카탈로그에서 계산한 지급액(`grant_payload`), 서버 생성 난수가 포함됩니다. 영수증 검증이 끝나면 `verified`로 바꿉니다. `Backend.Receipt.ValidateReceipt(new ReceiptParam("google", receipt))`는 Unity의 원본 영수증을 받아 처리합니다. `UsedReceipt`에서는 최초 검증 시점의 상세 정보가 서버 전용 행과 모두 일치할 때만 미지급 주문을 처리합니다.
3. DEV 전용 `qa_grant`는 공유 `EconomyService`를 호출합니다. `economystate`의 잔액·광고 제거 권한·패키지 한도, `economyoperation`의 작업 결과, `iap_purchase`의 `verified` → `granted` 전이가 하나의 뒤끝 DB 트랜잭션으로 반영됩니다. QA 결과로 Play 주문을 확정하지 않습니다.
4. 일반 `grant`는 활성화 검증이 끝날 때까지 닫습니다. 이전 `PlayerData.DiamondPurchases` 기록은 대조에 사용하며, 기존 주문을 확정하려면 믿을 수 있는 지급 증거를 서버 원장에 먼저 반영해야 합니다. [출시 경제 구현 기록](ECONOMY-RELEASE.md)

기존 게임 정보의 `SetUpdate(Where)` 조건은 행을 조회하는 데 사용됩니다. 두 기기의 저장이나 지급이 겹치는 경우 쓰기 시점의 버전을 다시 검사한다는 보장이 없습니다. 게임 재화 지급을 열려면 재화 저장·차감과 지급 원장을 서버 전용 뒤끝 데이터베이스에 두고 같은 트랜잭션 경계에서 운영해야 합니다. [게임 정보 SetUpdate](https://docs.backnd.com/sdk-docs/backend/base/game-information/transaction/crud/update/) · [뒤끝 데이터베이스 트랜잭션](https://docs.backnd.com/sdk-docs/function/backnd-features/database/)

지급액은 펑션에 포함된 기존 `Assets/Resources/IAPProductCatalog.json`에서 읽습니다. 함수가 포함하는 파일은 서버 배포물의 사본이며 요청에서 지급액을 받지 않습니다. 기존 `DEV_/LIVE_ShopCatalog`는 상점 노출, 보상 표시, 구매 한도에 사용됩니다. 상점에서 상품을 내린 뒤에도 이미 결제된 주문을 지급할 수 있도록 지급 카탈로그를 독립적으로 유지합니다. 원격 지급 카탈로그로 전환하려면 숨겨진 SKU와 과거 미확정 주문까지 포함하는 전용 차트 및 엑셀 동기화가 필요합니다.

## 공식 API 비교와 환경 정책

| 항목 | Google Play Developer API 직접 조회 | 뒤끝펑션 `ValidateReceipt`와 프로젝트 처리 |
| --- | --- | --- |
| 상품·결제 ID | `productLineItem[].productId`, `orderId`와 요청 토큰 | 뒤끝이 상품 ID를 검증합니다. 성공 응답의 공개 계약은 `usedDate`입니다. 함수가 같은 영수증의 Google 서명을 검증하고 서명된 SKU와 주문·토큰으로 지급 대상을 정합니다. |
| 수량 | `productOfferDetails.quantity` | 공식 응답에 수량이 없습니다. 서명 데이터가 1을 명시하거나 수량을 생략하는 기존 단건 형식만 받습니다. 모든 SKU의 Play 다중 수량을 끄고 단건 정책을 유지합니다. |
| 구매 상태 | `purchaseStateContext.purchaseState` | 유효성 검증 성공 및 `AbnormalReceipt`는 지원합니다. 상태 열거값과 `UsedReceipt` 시점의 실시간 상태는 응답에서 보장되지 않습니다. 서명된 구매 완료 상태를 요구하고 보류 주문은 Play 완료 콜백 이후 처리합니다. |
| 승인·소비·환불 가능 수량 | `acknowledgementState`, `consumptionState`, `refundableQuantity` | 공식 응답에 이 필드가 없습니다. 서명된 승인 상태가 참이고 지급 이력이 없는 주문은 운영 검토로 보냅니다. 서명은 발급 시점의 상태를 담습니다. 사후 승인·소비·부분 환불 조회와 보상 회수는 Play Console 대조 또는 신뢰할 수 있는 서버 측 조회가 필요합니다. |
| 테스트 결제 | `testPurchaseContext`에서 확인 가능. 기존 함수는 이 값을 사용하지 않았습니다. | 공식 응답에 구분자가 없습니다. DEV의 지정 뒤끝 계정, Play 라이선스 테스터, 내부 트랙으로 제한합니다. 내부 트랙만 사용하면 실제로 청구될 수 있으므로 구매 화면의 테스트 결제 수단을 확인합니다. LIVE 신규 구매·지급은 비활성 상태입니다. |
| 최초 검증 계정 | Google의 난독화 계정 ID | 현재 로그인 계정으로 원본 서명과 서버 전용 검증 행을 확인합니다. `UsedReceipt`의 `AddDetail`은 서버 생성 난수, 계정 해시, 상품과 결제 식별자가 일치해야 합니다. |

운영 앱에서 테스트 주문을 자동 제외하거나, 소비·승인 상태를 지급 직전에도 조회해야 한다면 뒤끝에 공식 응답 또는 조회 API 지원을 요청하세요. 지원 전 자동화가 필요하다면 Google Developer API로 필요한 상태만 조회하는 서버 보완책이 있습니다. 사후 환불은 펑션이 Google `voidedpurchases.list`로 직접 대조합니다(아래 "사후 환불 회수"). 이 목록은 결제 시점의 상태를 대신하지 않습니다. [뒤끝펑션 ValidateReceipt](https://docs.backnd.com/sdk-docs/function/backnd-features/receipt-check/validate-receipt/) · [뒤끝 Legacy 검증](https://docs.backnd.com/sdk-docs/function/backnd-features/receipt-check/google/) · [Google ProductPurchaseV2](https://developers.google.com/android-publisher/api-ref/rest/v3/purchases.productsv2) · [Play Billing 테스트](https://developer.android.com/google/play/billing/test) · [뒤끝 환불 조회](https://docs.backnd.com/en/sdk-docs/backend/base/receipt/refund/get-refund-list/)

### DEV 주문 수명주기 검사

DEV 펑션에서 `qa_play_grant`와 Google Play Developer API 직접 연동을 제거했다. `qa_grant`는 지정 테스트 계정의 영수증 검증과 지급 트랜잭션을 검사하고 `confirm: false`를 반환한다. 주문 확정·소비는 별도 검증이 필요하다. 사후 환불 회수는 2026-12-26부터 펑션이 목록 조회만 직접 한다(아래). [Play 일회성 구매 수명주기](https://developer.android.com/google/play/billing/lifecycle/one-time) · [Play Voided Purchases](https://developers.google.com/android-publisher/api-ref/rest/v3/purchases.voidedpurchases/list)

## 사후 환불 회수 (2026-12-26)

뒤끝 환불 관리(PRO 요금제)를 쓰지 않고, 펑션이 Google Play Developer API `purchases.voidedpurchases.list`를 직접 읽습니다. 동작과 결정은 [구현 기록](ECONOMY-RELEASE.md#2026-12-26-환불-회수를-google-무효-구매-목록으로-전환-dev-배포)에 있습니다.

- 서비스 계정 키: Play Console에서 `com.GaeGGUL`의 주문 조회 권한이 있는 서비스 계정의 JSON 키를 받아 `GgdGooglePurchase/google-play-refund.DEV.local.json`과 `google-play-refund.LIVE.local.json`으로 저장합니다. `*.local.json`은 gitignore 대상이므로 **커밋하지 않습니다**(공개 저장소). 빌드가 이 파일을 펑션 DLL에 리소스로 넣으므로 `bin/`·`obj/`·`.backend/` 결과물도 키처럼 다룹니다.
- 키를 바꾸면 그 환경의 빌드 식별값이 바뀌어 다음 배포에 포함됩니다. 파일이 없으면 배포 도구가 경고하고, 펑션은 환불 대조만 끈 채 나머지를 처리합니다.
- 키를 폐기할 때는 Google Cloud 콘솔에서 해당 키를 삭제하고 새 키로 두 파일을 바꾼 뒤 DEV·LIVE를 다시 배포합니다.
- 범위: 목록은 최근 30일만 줍니다. 펑션은 평소 지난 대조 끝에서 3일 겹쳐 묻고, 처음과 7일마다 28일 전체를 묻습니다. Play Console에서 환불할 때 "사용 권한 삭제"를 켜야 목록에 옵니다. 부분 수량 환불과 구독은 대상이 아닙니다.
- 쿼터: 하루 6,000회, 30초에 30회. 펑션은 환경당 하루 토큰 1회와 목록 1~2회 정도만 씁니다.
- 권한: 목록 조회에는 Play Console의 **재무 데이터 보기**만 있으면 됩니다. 펑션 DLL에 키가 들어가므로 LIVE 전에 이 권한만 가진 전용 서비스 계정으로 바꾸는 것을 권합니다.

## 콘솔과 테이블

1. DEV 뒤끝 프로젝트의 서버 설정에서 Android 패키지 `com.GaeGGUL`과 구글 스토어의 서비스 계정 JWT JSON 및 Play Billing RSA 공개키를 확인합니다. 기존 등록은 그대로 사용할 수 있습니다. 해당 서비스 계정의 앱·주문 조회 권한을 확인합니다. 로컬 펑션 빌드에는 RSA **공개키**를 복사하고, 환불 대조용으로 같은 서비스 계정 JSON을 `GgdGooglePurchase/google-play-refund.{DEV|LIVE}.local.json`에 둡니다(아래 "사후 환불 회수"). [뒤끝 Google Play 스토어 설정](https://docs.backnd.com/guide/console-guide/server-setting/store/googlestore/)
2. DEV 뒤끝 데이터베이스를 활성화하고 UUID를 확인합니다. [경제 스키마](ECONOMY-RELEASE.md#dev-콘솔-스키마)에 있는 모든 테이블을 만들고 클라이언트 읽기·쓰기 권한을 해제합니다. 기본 키는 자동 증가 없이 문자열로 설정합니다. 같은 Play 앱에서 지급을 활성화하는 함수는 하나의 원장을 공유해야 합니다. 서로 다른 DB에 만든 원장은 각 DB 내에서 중복을 제어합니다. [뒤끝펑션 데이터베이스](https://docs.backnd.com/sdk-docs/function/backnd-features/database/)

| 테이블 | 기본 키 | 나머지 컬럼 |
| --- | --- | --- |
| `iap_purchase` | `receipt_id` | string `owner`, `product_id`, `order_hash`, `verification_nonce`, `purchase_state`, `store_state`, `grant_payload`, `package_period`, `verified_at`, `granted_at`, `revoked_at` |
| `economystate`, `economyoperation` | `owner`, `operation_key` | 공통 상태 및 작업 원장. 실제 타입은 [경제 스키마](ECONOMY-RELEASE.md#dev-콘솔-스키마)를 따릅니다. |

`receipt_id`는 `GooglePlay:`와 토큰 SHA-256을 결합한 값입니다. `order_hash`는 서명된 주문 ID의 SHA-256입니다. `owner`는 뒤끝 사용자 inDate입니다. `verified_at`·`granted_at`·`revoked_at`은 각 전이 시각이며 그 전에는 비어 있습니다. 환불 회수 호출 경로가 아직 없어 `revoked_at`은 현재 쓰이지 않습니다. `package_period`에는 계정 한도인 `account`, 주간 한도인 월요일 날짜를 기록하고 일반 상품은 비워 둡니다.

3. 기존 게임 정보 `PlayerData` 테이블은 유지합니다. 새 펑션은 과거 주문 확인을 위해 계정당 유효 행 한 개와 문자열 JSON `DiamondPurchases`를 읽습니다.
4. 기존 DEV v1 빌드가 있다면 남은 주문을 정산하고 같은 Play 앱에서 v1 지급 경로부터 비활성화하세요. QA에서는 전용 뒤끝 계정과 구성 시각 이후에 생성된 Play 주문만 처리합니다. 예전 미지급·소비·검증 주문은 뒤끝 이력, Play 주문, 계정 지급 기록을 대조합니다. 구형 `PurchaseSettings` 키를 사용하는 펑션을 모두 교체한 뒤 해당 키를 회수하세요.

이상 징후는 `GooglePurchaseError` 게임 로그에 고정 상태 코드만 기록합니다. 함수 실행 예외 역시 고정 코드로 남깁니다. 원본 영수증, 토큰, API 응답 본문 및 인증 값을 애플리케이션 로그나 CLI 요청 파일에 남기지 마세요.

## CLI

저장소 루트에서 실행합니다. 첫 체크아웃은 `build_google_purchase_function` 또는 아래 Node 명령으로 공식 SDK DLL을 복원하고 고정 해시를 검증합니다. 런타임 설정은 관리 MCP의 `configure_google_purchase_function`에 환경, Database UUID, Play Billing RSA 공개키, DEV 테스트 계정 inDate를 입력합니다. 설정 파일은 `purchase-runtime.DEV.local.json`이며 Git에서 제외됩니다.

```powershell
$backendCli = "$env:LOCALAPPDATA/AFI/Function/bin/backend.exe"
$purchaseProject = (Resolve-Path 'tools/backnd-mcp/GgdGooglePurchase').Path
& $backendCli --version
& $backendCli config --profile ggd-dev
$env:GGD_PURCHASE_ENVIRONMENT = 'DEV'
node --input-type=module -e "import {functionBuild} from './tools/backnd-mcp/functions.mjs'; console.log(await functionBuild('DEV'))"
# SDK DLL 복원 이후에는 공식 CLI로 직접 빌드 가능
& $backendCli build --project $purchaseProject --non-interactive
& $backendCli deploy GgdGooglePurchase --project $purchaseProject --profile ggd-dev --dry-run --non-interactive
# DEV 배포 단계. 콘솔과 프로필 대상 확인 후 실행
& $backendCli deploy GgdGooglePurchase --project $purchaseProject --profile ggd-dev --yes --non-interactive
# LIVE는 대상 점검만
& $backendCli deploy GgdGooglePurchase --project $purchaseProject --profile ggd-live --dry-run --non-interactive
```

기본 요청 파일로 `backend invoke GgdGooglePurchase --project $purchaseProject --profile ggd-dev --data default`를 실행하면 지정 계정에서 `qa_ready`를 확인할 수 있습니다. 이 호출은 단품 결제용 설정과 테이블 접근을 검사합니다. 패키지 한도와 운영 우편 테이블은 각 기능을 테스트할 때 준비합니다. JWT와 구매 상태 검증은 실제 테스트 주문이 필요합니다. DEV 라이선스 테스터의 전용 Play 테스트 빌드나 하네스에서 구성 후 미확정 주문을 생성하세요. 하네스는 `qa_grant`와 `receiptVersion: 2`, `productId`, `receipt: PendingOrder.Info.Receipt`를 보내며 QA 처리 후에도 주문을 확정하지 않습니다. 일반 내부 빌드는 `GGD_SERVER_IAP`와 `INTERNAL_TEST_BUILD` 또는 `DEVELOPMENT_BUILD`로 기존 주문 복구를 확인할 수 있습니다. [Backend CLI 1.1.1](https://docs.backnd.com/update-note-function/Function-1-1-1/)

## 결제 QA

| 케이스 | 통과 조건 |
| --- | --- |
| 다이아, 패키지, 광고 제거 | 격리 지갑에 SKU별 기존 카탈로그 금액과 광고 제거 권한이 적용되고, 지급 원장의 패키지 주차가 일치합니다. QA는 Play 주문을 확정하지 않습니다. |
| 보류 → 승인 / 거절 / 사용자 취소 | 승인 전 잔액과 지급 기록 0건. 승인된 주문만 재조회 후 처리합니다. |
| 위변조, 다른 캐릭터·계정, 다른 SKU, 수량 | 토큰·상품·소유 계정·서명·주문 ID 변경, DEV 비지정 계정, 2개 주문 요청 모두 지급·확정 없이 거절합니다. 요청에 추가된 재화 수량은 지급에 영향을 주지 않습니다. |
| 검증 직후 함수 종료 | 검증 이력만 남고 계정 지급은 0입니다. 다음 요청의 `UsedReceipt`에 기존 검증 값이 맞으면 1회 지급합니다. |
| 지급 트랜잭션 실패 또는 경합 | 지급 기록 삽입이 실패하면 지갑 변경도 취소됩니다. 서로 다른 구매를 동시에 요청해 각 구매가 누적되는지 확인합니다. |
| 지급 직후 네트워크 단절 또는 앱 종료 | Play 미확정 주문을 다시 보내면 기존 QA 지급 기록을 반환하고 잔액은 한 번만 바뀝니다. 운영용 복구와 과거 주문의 Play 확정은 원장 이관 및 실기기 검증 전 비활성입니다. |
| 중복, 두 기기, 두 계정 | 동시에 같은 토큰을 제출해도 기본 키는 한 행, 해당 계정의 지급 기록도 한 건입니다. 다른 계정에는 지급하지 않습니다. |
| 이미 검증된 과거 주문, 다른 상세 값 | 확인 가능한 기존 지급 기록은 재지급 없이 응답합니다. 검증 주체가 불일치하고 지급 기록이 없는 주문은 `review_required`입니다. |
| 환불·소비·승인, 응답 형태, 로그 | 지급 직전 `AbnormalReceipt` 거절, `UsedReceipt` 상세 값의 실제 형태, 소비·승인 주문의 수동 대조를 확인합니다. 뒤끝 로그·기기 로그에 원본 영수증이나 키가 없어야 합니다. |
| DEV/LIVE 경계 | Play 테스트 카드와 지정 DEV 계정에서만 테스트합니다. 게임 상점의 새 결제 시작은 두 환경에서 막혀 있어야 합니다. LIVE 함수는 QA 지급을 거절합니다. |

게임 재화 이관에는 현재 잔액·인벤토리 초기값 이관, 소모와 지급의 서버 권한 전환, 구형 클라이언트 차단, 기존 주문 이력 대조가 포함됩니다. LIVE 활성화 전에는 별도로 호출 키와 배포 키의 권한 분리, Google 테스트 주문 정책, 결제 확정 직후의 복구와 사후 환불 처리를 확인해야 합니다.
