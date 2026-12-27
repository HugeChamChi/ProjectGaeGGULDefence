# GGD 출시 경제 구현 기록

**상태 `LIVE_BLOCKED`**. Unity의 일반 Android APK·AAB 빌드는 경제 전환 준비 중 차단된다. 뒤끝 펑션 실행이 다시 가능해지면 DEV에서 보호 DB 권한, 이관, Play 테스트 주문, 재시도를 실제로 확인해야 한다.

## 2026-12-03 사용자 결정: 계정 제한 해제와 이관 생략

- DEV 펑션은 모든 인증 계정을 받는다. `testAccountInDate` 확인(`account_not_allowed`)을 제거했다. owner는 호출자 인증에서만 정해진다.
- 기존 유저는 모두 테스트 계정이라 G4 이관은 하지 않는다. LIVE는 출격·정산(P0) 완료 후 LIVE 테이블 생성, 실결제 경로 활성화, `live_disabled`·`allowAutoOpenInDev` 해제를 한 번에 진행한다.

## 2026-12-27 환불 회수 소스 교체 구조: Google(환불 전용 계정)·뒤끝 (미배포)

- 결정(사용자, 2026-12-27): 환불 회수 소스를 인터페이스로 바꿔 끼운다. Google 무효 구매 목록(기본, 환불 전용 서비스 계정으로 전환)과 뒤끝 환불 관리(PRO 요금제 필요) 두 구현을 준비해 둔다. 설계 검토 Codex gpt-6.3-astra(read-only).
- 구조: `RefundSource.cs`의 `IRefundSource.RunAsync(RefundContext)`가 환불을 찾아 회수한다. 일일 확인 문을 연 요청에서 한 번 부른다(`Function.DailyRefundCheckAsync`). 구현은 `GoogleRefundSource`(전역 대조 `IapRefund.SyncAsync`, 이전 `SyncGoogleRefundsAsync`를 옮김)와 `BackndRefundSource`(`BackndRefund.SyncAsync`, 925e1959 이전의 뒤끝 목록 처리를 복원). 일일 확인 문, 복구분 회수(`SyncRefundsAsync`), 원장 정리, 시간 예산은 `Function`에 그대로 둔다. 회수 한 건은 공통 `IapRefund.RevokeAsync`(뒤끝은 `expectedOwner`로 결제 행 소유자가 호출 계정일 때만)와 `Plan`을 쓴다.
- 선택: 런타임 키 `refundSource`(`purchase-runtime.{env}.local.json`). 없으면 `google`, `"backnd"`면 뒤끝. 내장 리소스라 바꾸면 다시 배포해야 한다. 그 밖의 값(오타·`null`·빈 문자열)은 펑션이 외부 대조만 끄고(복구분·정리는 계속) Lambda 로그 `Refund sync: unknown refundSource`를 남긴다. 배포 검사가 먼저 막는다(`refundDeployCheck`, `function-deploy.mjs`와 MCP 배포 공통). 다른 소스로 자동 대체하지 않는다.
- 전환 안전: 두 소스 모두 원장 키가 `google_refund`+영수증이라 바꿔도 두 번 회수하지 않는다(검사로 고정). 일일 확인 문 키와 Google 진행 행은 그대로라, 바꾼 날 이미 확인한 계정은 다음 영업일에 새 소스로 확인한다. 뒤끝에서 Google로 돌아갈 때 Google 목록은 최근 30일만 주므로 그보다 오래된 환불은 자동으로 못 잡는다. Google에서 뒤끝으로 갈 때는 Lambda 로그로 그날 대조가 `done`인지 먼저 본다.
- 뒤끝 소스의 한계: PRO 요금제가 없으면 목록 조회가 실패해(`Refund list: <코드>`) 아무것도 하지 않고 다음 영업일에 다시 시도한다. 목록이 호출 계정 단위라 원구매 계정이 접속해야 회수되고, 다른 계정의 복구분 회수도 그 뒤다(12-17 수용 위험 S-2와 같음). 처리를 확인한 미처리 행(`REFUNDED`·`NOTIFICATION_SENT`)에만 `REFUND_COMPLETED`를 표시한다. 뒤끝 소스를 고르면 빌드가 Google 키를 DLL에 넣지 않고(`GGD_REFUND_SOURCE`, `BackendFunction.csproj` 조건) 빌드 식별값에서도 뺀다(`sourceBuildId`).
- **환불 전용 서비스 계정 전환 절차**(LIVE 전, 사용자 작업):
  1. Google Cloud `ggd-project-504118`에서 서비스 계정을 새로 만든다(예: `ggd-refund-reader`). 프로젝트 역할은 주지 않고 JSON 키를 발급한다.
  2. Play Console → 사용자 및 권한 → 새 사용자 초대에 그 이메일을 넣고, 이 앱에 **재무 데이터 보기**(View financial data, orders, and cancellation survey responses)만 준다.
  3. 키 JSON을 `GgdGooglePurchase/google-play-refund.{DEV|LIVE}.local.json`으로 바꿔 넣는다(gitignore, 커밋 금지).
  4. `node tools/backnd-mcp/function-deploy.mjs --env DEV`의 배포 검사에 `키 계정 <새 이메일>`이 나오고 경고가 없으면 배포한다. 배포 뒤 Lambda 로그 `Refund sync: DEV ... done`으로 권한을 확인한다(권한이 없으면 `auth`, 6시간 뒤 재시도).
  5. 영수증 검증 계정(`ggd-google-purchase`)은 뒤끝 콘솔 영수증 검증에 계속 쓰므로 지우지 않는다. 펑션에 넣었던 키(`private_key_id`)가 콘솔에 올린 키와 다르면 그 키만 폐기한다.
- **전환 1~3 완료(2026-12-27, Claude가 Chrome으로 진행)**: 서비스 계정 `ggd-refund-sync@ggd-project-504118.iam.gserviceaccount.com` 생성(프로젝트 역할 없음, 키 1개). 만들 권한이 없어 `masterpj2026` 계정에 프로젝트 `roles/iam.serviceAccountCreator`를 잠깐 주고 만든 뒤 회수했다(원래 역할 6개 그대로). Play Console(Studio Dart) 앱 권한: 개꿀띠펜스에 앱 정보 보기·앱 품질 정보 보기(기본 읽기 전용)와 **재무 데이터 보기**, 계정 전체 권한 없음. 키를 DEV·LIVE 환불 키 파일에 넣었고 배포 검사는 DEV·LIVE 모두 오류 없음. 직후 `voidedpurchases.list` 직접 호출은 토큰 200, 목록 401(insufficient permissions): Play Console 권한이 서비스 계정에 반영되기까지 최대 하루 이상 걸릴 수 있어 4(DEV 배포 뒤 로그 `done`)로 확인한다. 5: 영수증 검증 계정 키는 하나(`191e3816…`, 11-29 생성)뿐이라 펑션에 넣었던 키가 곧 뒤끝 콘솔 영수증 검증 키다. 폐기하지 않는다(다음 배포에서 DLL에서만 빠짐). 새 키 원본은 사용자 바탕화면 `json` 폴더.
- 배포 검사(google 소스): 런타임 키 `receiptServiceAccountEmail`(뒤끝 콘솔에 등록한 영수증 검증 계정, 이 PC의 DEV·LIVE 런타임에 12-27 기록)이 없거나(다른 PC에서 런타임을 새로 만든 경우) 환불 키 계정과 같으면 LIVE 배포를 막고, 같으면 DEV는 경고한다. 키가 없거나 깨졌으면 LIVE는 막는다(전에는 경고만). 1~3을 마쳐 지금은 막히지 않는다. 키 파일만으로 Play Console의 실제 권한은 알 수 없어 4의 로그로 확인한다.
- 검사: `cs:refund` 92건(+14: 선택, 뒤끝 행 읽기(날짜 토큰 refundAt 포함), 호출 계정 결제만 회수, 완료 표시와 표시 실패 재시도, 소스 전환 시 1회 회수, 목록 실패·형식·쪽 넘김), `node:function-deploy`(배포 검사, 키 포함 조건), `node:economy-boundary`(소스 연결 순서, 기본값 google, `Backend.Refund`는 뒤끝 소스에서만).

## 2026-12-26 환불 회수를 Google 무효 구매 목록으로 전환 (DEV 배포)

- 배포: DEV 2026-12-26(사용자). LIVE는 미배포.
- 결정(사용자, 2026-12-26): 뒤끝 환불 관리 PRO 요금제는 쓰지 않는다. 펑션이 Google Play Developer API `purchases.voidedpurchases.list`를 직접 읽는다. 서비스 계정 키는 영수증 검증에 이미 쓰던 `ggd-google-purchase@ggd-project-504118`이다. gitignore된 `GgdGooglePurchase/google-play-refund.{DEV|LIVE}.local.json`에 두고 펑션에 리소스(`GooglePlayRefund.json`)로 넣는다. 11-30의 "키를 펑션에 넣지 않는다"는 방침을 바꾼 것이다. 키가 든 DLL과 배포 ZIP(`.backend/`)도 개인키처럼 다룬다.
- 동작: 계정별 하루 1회 확인 문(`refund_check`)을 연 요청이 환경 전체의 대조를 이어 간다(`Function.SyncGoogleRefundsAsync` → `IapRefund.SyncAsync`).
  - 조회 구간: 평소에는 지난번 끝까지 대조한 시점에서 3일 겹쳐 1분 전까지(목록 반영이 늦은 환불을 놓치지 않으면서 목록을 작게 유지). 처음, 오래 멈춘 뒤, 마지막 전체 대조 뒤 7일이 지나면 최근 28일 전체(겹침 밖으로 밀린 건을 다시 잡는 안전망). 구간은 끝낼 때까지 고정한다. 28일 전체 대조는 하루 안에 끝나야 한다(첫 쪽을 다시 받을 때 시작 시각이 29일을 넘으면 새로 잡는다). 못 끝낸 전체 대조는 7일 뒤로 미루고 증분 대조를 이어 간다. 처음 한 번은 증분 기준이 없어 28일을 끝낼 때까지 되풀이한다(DEV 첫 배포 뒤 `done` 로그로 확인).
  - 토큰을 `GooglePlay:`+SHA256 영수증으로 바꾸고, 주문 해시까지 맞는 이 환경 `iap_purchase`만 결제 소유 계정으로 회수한다. granted면 `google_refund` 커밋, reserved·verified면 voided.
  - 원구매 계정이 접속하지 않아도 회수되므로 12-17 수용 위험 S-2(복구 계정에 광고 제거가 남음)도 해소된다. 복구 계정은 다음 일일 확인에서 원구매 행이 revoked·voided인 것을 보고 회수한다.
- 진행 행: `economyoperation`에 환경별 영구 행 하나를 둔다(owner `system:google_void_sync`, action `google_void_sync`, `expiresat` 0).
  - 리비전 조건부로 30초 선점한다.
  - 2초 예산을 넘으면 구간·쪽 토큰·위치를 저장하고 다음 요청이 이어 간다. 목록을 받으면 첫 항목은 시간과 무관하게 처리해 매번 나아간다. 남은 예산이 조회 상한(1.5초)보다 적으면 다음 쪽은 다음 요청이 받는다.
  - 끝까지 대조해야 그날(KST 05시)을 완료로 쓴다.
  - 실패 뒤 다시 시도 간격: 권한 6시간, 429 60분, 그 밖 5·15·45·60분. 조회 실패는 위치를 그대로 두고, 400(쪽 토큰·시작 시각 거절)만 구간을 새로 잡는다.
  - 회수 커밋이 하나라도 실패하면(중간 저장 전 실패, 한 건의 예외 포함) 나머지 항목은 계속 처리하되 그날을 끝내지 않고 같은 시작점부터 다시 대조한다. 같은 쪽 토큰을 되풀이해 받으면 400처럼 구간을 새로 잡는다. 지갑이 없는 계정의 결제는 자동 회수하지 않고 mismatch로 센다. 그 계정이 겹침 구간(3일) 안에 지갑을 다시 열면 다음 대조에서 새 지갑에 회수돼 잔액이 마이너스가 될 수 있다(DEV에서 지갑 행만 지운 경우).
  - 갱신은 `BackndEconomyStore.TryUpdateRefundSync`만 하고, 이 경로는 시스템 소유 행만 바꾼다.
- 대상에서 빼는 것: 부분 수량 환불(`voidedQuantity`, 상품은 수량 1만 판다)과 구독(type 0). 사유(`voidedReason`)·출처는 구분하지 않고 회수한다(차지백·미확정 자동 환불 포함). Play Console에서 환불할 때 "사용 권한 삭제"를 끄면 목록에 오지 않는다.
- 시간: 대조·복구분 회수·지난 행 정리를 합쳐 4초 안에 끝낸다. 대조가 오래 걸린 요청은 정리 상한을 줄이고, 0.5초도 남지 않으면 정리를 다음 날로 미룬다.
- 비용:
  - 그날 대조가 끝난 뒤에는 계정별 그날 첫 요청마다 진행 행 조회 1회만 든다.
  - Google 호출은 환경당 하루 토큰 1회와, 이어 받을 때마다 목록 1회(평소 목록이 작아 하루 1~2회)다. 쿼터는 하루 6,000회·30초 30회이고 DEV·LIVE가 나눠 쓴다.
  - 다른 계정의 회수는 호출 계정의 경제 로그에 섞지 않는다(별도 저장소). 회수 기록은 원장 행(`google_refund`)에만 남는다.
  - Lambda 로그 `Refund sync: <env> SyncReport { ... }`에는 건수와, mismatch·failed 영수증 ID(토큰 SHA-256, 최대 10개)만 남긴다. 실패도 Lambda 로그만 쓴다(원격 게임 로그 없음).
- LIVE 전 권장(검증 지적): 펑션에 넣는 키는 뒤끝 영수증 검증과 같은 서비스 계정이다. DLL·배포 ZIP이 새면 그 계정 권한이 함께 샌다. Play Console에서 **재무 데이터 보기**만 가진 전용 서비스 계정을 만들어 바꾼다(지금 계정의 실제 권한은 미확인).
- 기존 동작(이번에 안 고침): 본인 결제를 회수할 때 광고 제거 유지 여부는 다른 지급 결제만 보고 복구분은 보지 않는다. 복구분과 본인 구매가 모두 있는 계정이 본인 구매를 환불하면 광고 제거가 풀린다.
- 제거: `Backend.Refund.GetRefundList`·`UpdateRefundStatus` 호출과 PRO 목록 해석(12-17의 상태 다섯 가지 판정 포함). `ReceiptParam.AddDetail`(UsedReceipt 복구 근거)은 유지한다.
- 확인(2026-12-26, 이 PC):
  - 같은 키로 토큰 200, 목록 200. 최근 30일 11건이 나왔고, 모두 출처 2(Google)·사유 8(미확정 자동 환불)인 12-05~12-12 주문이다.
  - 빌드된 DLL의 `GooglePlayVoided.ListAsync`를 직접 호출해도 11건. 첫 호출 661ms, 토큰을 재사용한 호출 302ms.
  - 검사: `cs:refund` 78건을 포함한 run-tests 전체, Claude 독립 검증 4회(높음 없음, 중간·낮음 지적 반영).
  - 설계 검토 Codex(read-only), 전문은 로컬 `outputs/economy-20261226/refund-design.md`.
- DEV에서 확인할 것:
  - 뒤끝 Lambda가 외부 HTTPS(토큰·목록)를 허용하는지.
  - 첫 대조 로그의 건수와 응답 시간. 위 11건이 DEV에서 지급된 결제라면 해당 계정에서 회수돼 다이아가 줄 수 있다. 사유 8인데 '지급됨'이면 앱이 지급 뒤 확정을 못 한 것이므로 원인을 따로 본다.
  - 라이선스 테스트 주문을 환불(사용 권한 삭제 켬)한 뒤 목록에 반영되는 시간.

## 2026-12-26 원장 보존 2단계: 요청 30일 기한 (미배포, 서버 먼저)

- 결정(사용자): 일반 요청 유효기간 30일. 오래 접속하지 않은 유저의 미정산 전투 보상 인정 기간도 30일. 설계 검토 Codex(read-only, 전문은 로컬 `outputs/economy-20261226/retention-design.md`), 구현 Claude.
- 요청 ID v2: `v2.<발급 영업일 yyyy-MM-dd>.<32자 hex>`(앱 `EconomyRequestId`, 서버 `RequestId`). 영업일은 KST 05시에 바뀐다(`Attendance.Day`와 같음). 이전 앱의 GUID(N) ID(v1)는 키·입력 해시가 그대로라 기존 원장이 그대로 재생된다.
  - 기한: 발급 영업일 시작 + 30일. 이 시각부터 원장에 없는 요청은 `request_expired`로 끝내고 행을 남기지 않는다. 원장이 있으면 기한 뒤에도 재생한다.
  - 보존: v2 요청이 남기는 행(성공·기록되는 최종 거절·수령 재시도 바인딩·전투 세 행)의 `expiresat` = 기한 + 1일. 기한 직전에 시작한 요청과 정리가 겹치지 않게 하루를 둔다. 정리는 1단계 경로(`DeleteExpiredOperationsAsync`) 그대로다.
  - 영구(0) 유지: 수령 자연키(출석·라운드·미션·우편·쿠폰), 캐릭터 강화 단건, 결제·환불·복구·이관, v1 요청 행 전부.
  - 발급일은 다음 영업일까지 받는다(기기·서버 시각 오차). 그보다 뒤 날짜는 `invalid_request`.
  - 전투: 출격·정산·광고 행이 같은 runId에서 키와 보존 시각을 얻는다. 기한 확인은 출격 행 조회보다 먼저라, 정리 뒤에도 `run_not_found`와 `request_expired`가 구분된다. 기한 뒤 미정산 판은 출격 행이 남아 있어도 정산하지 않고, 스태미나도 돌려주지 않는다.
  - 수령: 기한이 지난 ID는 바인딩을 새로 만들지 않는다. 자연키가 있으면 재생, 없으면 `request_expired`.
- 앱(경제 버전 2):
  - 새 ID는 `ServerClock.LastKnownUtcNow`(마지막 서버 시각 + 지난 시간, 한 번도 못 받았으면 기기 시각)로 날짜를 붙인다. 동기화 전이라고 탭을 막지 않는다.
  - 소비 대기열·강화 묶음(보낼 때 만든다)·출격은 새 GUID, 수령·우편은 기존 계정·행동·대상 해시에 날짜를 붙인다. 이미 저장된 ID는 다시 만들지 않는다.
  - `request_expired`: 소비 대기열·강화 대기열은 기존 최종 거절 경로(대기열 폐기·서버 값 재로드), 전투 대기열은 최종 거절 목록에 추가. 전용 안내 문구는 없다.
  - 보관한 출격 예약(`KeptEntry`·`PendingEntryId`·구형 보관 예약)은 기한까지 하루 넘게 남을 때만 새 전투에 다시 쓴다.
  - 스냅샷이 `client_update_required`면 로딩 화면에 업데이트 안내와 스토어 버튼을 띄운다(기존 문구 `boot_update_available`, 출시 빌드만. Development 빌드는 배포 순서 실수일 수 있어 일반 실패·다시 시도). 다음 경제 버전 전환부터 쓰인다. 구형 앱에는 이 처리가 없어 C 이후 일반 로딩 실패 문구가 나오지만, 11-29부터 들어간 시작 시 Google Play 업데이트 확인(저장된 로그인으로 시작할 때)이 새 버전을 먼저 안내한다.
- 전환일 C: 런타임 키 `economyV1Until`(`purchase-runtime.{env}.local.json`). 오프셋을 적은 ISO 시각만 받는다(예: `2027-03-01T05:00:00+09:00`). `function-deploy.mjs`가 배포 전에 형식을 확인하고 C와 C + 30일을 출력한다. 서버와 배포 확인은 같은 사례 목록(`test/switch-date-cases.json`)으로 검사해 받는 값이 같다. 그때부터 경제 버전 1(구형 앱)은 `client_update_required`, v1 ID는 C + 30일에 기한이 끝난다. 없으면 둘 다 열려 있다. 잘못 쓴 값은 펑션 전체를 `not_configured`로 막는다. 런타임 파일은 빌드에 들어가므로 바꾸면 다시 배포해야 한다.
- 배포 순서(바꾸면 안 됨):
  1. 서버 먼저. 지금 배포된 펑션은 경제 버전 2와 v2 ID를 모두 거절하므로, 새 앱이 먼저 나가면 경제 요청이 전부 `client_update_required`·`invalid_request`가 된다.
  2. 새 앱. 구형 앱은 그대로 동작한다.
  3. 구형 앱 비율을 보고 C를 정해 다시 배포. C + 30일 뒤에는 v1 신규 실행이 닫힌다.
  - 첫 물리 삭제(배포 뒤 v2 행이 처음 기한 + 1일을 넘는 날, 빨라도 31일 뒤) 이후에는 기한 판정이 없는 펑션으로 되돌리지 않는다.
- 설계에서 바꾼 점: 강화 묶음 날짜는 가장 오래된 단계가 아니라 보낼 때 날짜(보낸 적 없는 단계라 이중 확정이 없다). v1 전투도 출격 시각 + 30일이 아니라 C + 30일로 통일. 커밋 재시도 안의 기한 재확인은 하루 유예로 대신한다. 기존 v1 행 일괄 정리는 하지 않는다.
- 검사: `cs:operation-retention` 89건(v2 해석·경계, v1 키 공식 유지, 전환일 형식 28사례, 상점·묶음·전투·출석·라운드·미션·우편·쿠폰·충전·강화의 기한, 정리 경계), `cs:queue-retry` 45건(앱 ID를 서버가 같은 영업일·기한으로 읽는지, KST 05시 전후), `node:function-deploy`(전환일 형식), 기존 경제 검사 전체, `unity:` 컴파일.
- 독립 검증(Claude, read-only, 2회): 둘 다 높음 없음. 이중 실행 불가 근거는 같은 ID의 기한 D < 보존 E이고, 새 실행은 요청 시각 < D, 삭제는 E ≤ 요청 시각에서만 일어난다는 것. 1차 중간 1건(앱에 업데이트 안내 없음)과 낮음(구형 보관 예약 기한, 전환일 형식, 날짜 상한, 검사 공백), 2차 중간 1건(JS·서버 전환일 해석이 ±14:01~14:59·`+0900`에서 갈림)과 낮음(개발 빌드 탈출구, 이전 스냅샷 상태 잔존, 공유 사례 목록)을 반영했다. 남긴 것: 전투 최종 거절 목록은 Unity 코드라 검사 밖, 만료된 전투 보상은 안내 없이 로그만 남는다, 서버 시각을 한 번도 못 받은 프로세스는 기기 시계로 보관 예약의 기한을 판정한다(29일 이상 앞선 시계면 예약 1건을 버림).
- DEV에서 확인할 것: 새 앱의 소비·강화·전투·수령이 v2 ID로 확정되는지(원장 `expiresat`가 기한 + 1일인지), 구형 저널(v1)이 새 앱에서 원래 ID로 복구되는지, 기기 시계를 바꾼 상태에서 재동기화 전 탭.

## 2026-12-21 새 서버 저장이 한 구조를 따르게 정리 (앱 빌드만, 펑션 미배포)

- 결정(사용자, 2026-12-20): 기능을 추가할 때마다 펑션을 배포하지 않고, 새 서버 저장은 지금의 저장 구조를 그대로 쓰게 한다. 설계 검토는 Codex(gpt-6.3-astra, read-only)가 했다.
- 수령 한 길: 라운드 도달 보상과 이벤트 미션이 `SpendQueue.Claim(행동, 키, 금액)`을 쓴다. 서버에 있는 수령 행동은 `SpendQueue.Claims`에 한 줄(행동 → 대상 키 필드, 바로 보낼지)을 더하면 즉시 표시·저널·재시도·중복 방지가 붙는다. 요청 ID는 `ClaimRequestId`(행동·계정·키 해시)로 이전 앱과 같다. 저널 형식은 그대로다.
- 미션: `mission_status`의 서버 목표·보상으로 버튼과 금액을 그리고, 누르면 바로 반영한 뒤 다음 Tick에 보낸다(이벤트가 끝나면 수령이 막힌다). 거절되면 재화 동기화 안내 뒤 서버 값으로 돌아간다. 거절된 항목 뒤에 쌓인 소비도 함께 되돌아가는 성질은 기존 묶음과 같다.
- 거절 판정 한 곳: 다시 보낼 답(`retry`, `catalog_unavailable`, `account_not_ready`, `account_required`, 응답 없음)만 `EconomyRetryGate.IsUnconfirmed`에 두고, 나머지 명시적 답은 모두 최종 거절이다. 행동마다 거절 사유를 목록에 더할 필요가 없다. 위치가 잘못된 `rejected`는 어디까지 확정됐는지 모르므로 같은 요청을 다시 보낸다. 전투 정산의 판정은 바꾸지 않았다.
- 이전 펑션용 단건 경로 제거: 상점 교환, 스태미나 충전, 출격 예약, 출석, 미션, 캐릭터 강화가 새 단건 요청을 만들지 않는다. 이전 앱이 남긴 미확정 교환·충전은 저장된 요청 ID로 확정하고(`FlushLegacyWalletAsync`), 남은 출격 예약도 그대로 이어받는다.
- 서버(미배포, 다음 배포에 포함): `SpendBatch`의 행동 목록과 분기를 `Handlers` 표 하나로 합쳤다. 목록에 없던 거절 사유가 `retry`로 나가 앱의 전송이 멈추던 문제도 막는다. 지금 DEV 펑션에서도 새 앱이 그대로 동작한다.
- 검사: `node:economy-boundary`가 펑션 호출 위치, `EconomyGateway`의 행동 목록, 서버 행동 분류, 뒤끝 테이블을 직접 쓰는 파일, `Player`의 계정 문서 등록을 확인한다. `cs:spend-batch`는 앱과 서버의 재시도 판정이 같은지, `cs:queue-retry`는 거절 위치 판정을 확인한다.
- 남은 일: 새 앱 빌드로 기기에서 미션 수령 즉시 표시·확정·재로그인 후 상태를 확인한다.

## 2026-12-20 라운드 도달 보상 즉시 수령, 배포 없이 대기열에 추가하는 구조

- 결정(사용자, 2026-12-20): 도달 보상 수령을 화면에 먼저 반영하고 대기열로 확정한다(2026-12-08의 "라운드 보상은 바꾸지 않는다"를 대체). 기능을 즉시 표시로 바꿀 때마다 펑션을 배포하지 않게 한다. 수령하면 보상 획득창(`AppPopups.ShowRewardsAsync`)을 띄운다.
- 전송 규칙(`SpendSendPlan`): `SpendQueue`는 서버가 묶음으로 받는 행동만 `spend_batch`로 묶고, 나머지는 **이미 배포된 단건 행동**을 같은 필드로 하나씩 보낸다. 순서는 유지한다. 그래서 배포된 행동을 대기열에 넣는 일은 앱 빌드만으로 끝난다. 항목의 필드는 단건 요청과 같아야 한다.
- 지금 DEV 펑션(2026-12-08 이후)에는 `round_reward_claim`이 단건으로 나간다. 보상 키당 계정에 한 번뿐이라 호출 수 증가는 작다(R12 예외 사유).
- 서버(미배포, 다음 배포에 포함): `economy_snapshot`이 `spendBatchActions`(묶음으로 받는 행동 목록)를 보내고, `spend_batch`가 `round_reward_claim`·`mission_claim`도 기존 핸들러로 받는다. 배포되면 같은 앱이 자동으로 묶어 보낸다. 스키마 변경은 없다. 우편·쿠폰(즉시 확정)과 정산·강화(별도 대기열)는 넣지 않는다.
- 서버 배포가 여전히 필요한 경우: 서버가 검증해야 할 새 지급 조건·보상 종류를 만들 때. 보상 수량·라운드는 차트만 바꾼다.
- 클라이언트: `SpendQueue.Claim`이 재화를 투영하고, `IsServerRoundRewardClaimed`는 확정 목록과 저널의 모든 대기 항목(결과를 모르는 전송 포함)을 함께 본다. 확정되면 투영을 지우기 전에 키를 확정 목록에 넣는다. 확정 목록은 세션 동안 늘기만 해서, 확정 전에 읽은 `round_reward_status` 응답이 늦게 와도 받은 보상이 다시 열리지 않는다. `reward_not_found`로 거절되면 다음 조회에서 차트를 새로 받는다.
- 서버 경제가 아닌 실행(에디터)은 재화와 수령 기록을 로컬 저널에 남기고 주기 저장(5~10분)으로 보낸다.
- 운영 주의: 유저가 보상을 누르고 확정되기 전에 `RoundRewards`(미션 수령은 `Events`·`Missions`) 차트를 적용 해제하거나 잘못된 행을 올리면, 서버가 `catalog_unavailable`을 답하는 동안 그 계정은 전송이 멈춰 로비에 들어가지 못한다(상점·스태미나 차트와 같은 성질). 차트는 항상 정상 파일로 교체한다.
- 남은 일: 새 앱 빌드로 기기에서 즉시 표시·60초 뒤 확정·재로그인 후 수령 상태를 확인한다(배포 불필요). 배포 뒤에는 `spendBatchActions` 응답을 확인한다.

## 2026-12-18 원장 보존 1단계 (미배포)

`economyoperation`이 행동마다 쌓이는 문제(뒤끝 요금 규칙 R4)의 1단계. 설계 검토는 Codex(gpt-6.3-astra, read-only)가 했다.

- **ToDoList의 원래 방향(재전송 방지 요청 기록을 만료시켜 다음 커밋 때 지움)은 그대로 하면 안 된다.** 요청 ID에 발급 시각이 없어서, 원장이 지워진 뒤 오래된 저널(앱 종료 뒤 재전송, 다른 기기 사용 뒤 옛 기기 실행)이 오면 서버는 새 요청으로 보고 다시 차감·지급한다. 리비전 조건부 트랜잭션은 최신 리비전을 다시 읽으므로 막지 못한다. 전투는 출격·정산·광고 세 행이 서로를 근거로 쓰므로 하나만 지워도 재차감·재지급이 생긴다.
- **1단계(이번 구현)**: 서버가 날짜를 정하는 표시 행만 지운다. `refund_check`·`attendance_visit`·`mission_visit`. 키의 날짜는 서버 시각(`Attendance.Day`)이라 지난 날짜를 다시 고를 수 없고, 출석·미션 방문은 상태(`attendanceVisitDay`, 미션 `visit`)로도 같은 날 중복이 막힌다. 새 열 `expiresat`(int64, 기본 0 = 영구)에 그날 종료 7일 뒤(`EconomyService.DayMarkerExpiry`)를 쓰고, 그날 환불 확인 문을 연 호출만 확인 뒤 `owner`·`0 < expiresat ≤ 지금` 행을 조건부 일괄 삭제한다(`DeleteExpiredOperationsAsync`). 이 호출은 경제 요청 경로에 있으므로 3초까지만 기다리고, 실패·초과는 결과에 영향 없이 Lambda 로그(`Economy cleanup: failed`·`timeout`)만 남기고 다음 날 다시 지운다. 원격 게임 로그는 동기 호출이라 상한을 다시 늘리므로 쓰지 않는다. 나머지 행(수령 자연키, 결제·환불·복구·자리, 요청 바인딩, 최종 거절, 교환·충전·강화·출격·정산·광고)은 0이라 지우지 않는다. 비용: 하루 1회 삭제 호출 1회.
- **DEV에서 확인할 일**: 배포 때 `function-deploy.mjs`가 `expiresat`를 자동 추가하는지와 기존 행이 0으로 채워지는지, 펑션 SDK의 `QueryBuilder.Where(...).Delete()`가 `>`·`<=` 조건으로 여러 행을 지우는지와 0행일 때 정상 반환하는지(그날 확인 문을 연 계정에 `expiresat`가 0보다 크고 지금 이전인 행이 남아 있으면 정리가 실패한 것: `db-table.mjs rows`로 확인), 응답 시간(문이 열리는 차감 요청이 15초 안), 콘솔에서 `(owner, expiresat)` 복합 인덱스 생성(인덱스 없이 삭제하면 원장 전체를 훑을 수 있다).
- **LIVE**: `node tools/backnd-mcp/db-table.mjs add-columns --env LIVE --table economyoperation --confirm-live`로 열을 먼저 추가하고(LIVE 배포는 빠진 열이 있으면 멈춘다), 인덱스를 만든 뒤 배포한다.
- **2단계(출시 전 필수, 사용자 결정 필요)**: 요청 ID에 서버 영업일을 넣는 버전형 ID(`v2.<영업일>.<GUID>`)와 서버 유효기간 판정(지난 요청은 원장이 있으면 재생, 없으면 `request_expired` 최종 거절)을 먼저 넣은 뒤 나머지 요청 기록을 지운다. 전투 세 행은 같은 `runId`의 공통 종료 시각을 쓴다. 정해야 할 것: 일반 요청 유효기간(제안 30일), **오래 접속하지 않은 유저의 미정산 전투 보상을 언제까지 인정할지**(지나면 정상 정산도 지급받지 못한다). 한 번 삭제를 시작하면 유효기간 판정이 없는 옛 펑션으로 되돌리면 안 된다.

## 2026-12-17 보안 점검 지적 수정 (미배포)

일반 유저 관점 점검(앱 변조·APK에서 꺼낸 키로 펑션 직접 호출)의 지적을 고쳤다. Claude 승인 에이전트의 조건부 승인 조건을 반영했다. **DEV·LIVE 펑션에는 아직 배포하지 않았다**(OTP 필요). 스키마 변경은 없다.

- **환불 회수 우회 차단**: 서버는 `REFUNDED`·`NOTIFICATION_SENT` 행만 회수했다. 유저는 `Backend.Refund.UpdateRefundStatus`(펑션 SDK에는 `/refund-management/{id}/change-status`가 있고, 앱 SDK 5.18.3에는 없다)로 자기 행을 먼저 완료 처리하면 회수를 피할 수 있었다. 이제 `IapRefund.ReadRefundRows`가 환불 상태 다섯 가지(`REFUNDED`·`NOTIFICATION_SENT`·`REFUND_COMPLETED`·`REFUND_EXCLUDED`·`OTHER`)를 모두 회수 대상으로 본다. `refundAt`(환불 발생 시각)이 있으면 상태와 관계없이 환불로 본다. `BLOCKING_EXCLUDED`는 운영자가 환불 전에 정상 결제를 차단 제외로 미리 등록할 수 있어서(콘솔 가이드, PRO 요금제·인증 유저 전용) 시각이 없으면 회수하지 않는다(재검증 지적). 뒤끝 문서상 SDK가 바꿀 수 있는 상태는 `REFUND_COMPLETED`·`REFUND_EXCLUDED`·`OTHER`뿐이고(`UpdateRefundStatus`), 콘솔 가이드는 목록이 환불 완료 웹훅 수신부터 기록된다고 한다(공개 문서 저장소 `afi-backnd/backnd_developer_docs`의 `sdk-docs/backend/02-base/20-receipt/03-refund`, `guide/console-guide/04-backnd-base/11-refund/management.md`). 그래서 `PURCHASED`로 되돌려 회수를 피하는 길은 문서상 없지만, 문서와 다르게 동작해도 막도록 시각을 함께 본다(검증 에이전트 지적 B-1). 완료 표시는 아직 처리 전인 두 상태의 행에만 보낸다. 중복 회수는 원장 키 `google_refund`+영수증과 `iap_purchase` 상태가 막는다. 운영자가 콘솔에서 `REFUND_EXCLUDED`로 회수를 빼던 방법은 더 이상 통하지 않는다(필요하면 사용자 결정).
- **환불 확인을 서버가 결정**: 이전에는 앱이 보낸 `refundCheck: 1`이나 출석 방문일 변경(출석 보상이 설정된 환경만)일 때만 확인했다. LIVE에는 `attendanceRewards`가 없어서, 플래그를 뺀 변조 앱은 확인되지 않았다. 이제 `IapRefund.OpenDailyCheckAsync`가 원장 문 행(`refund_check`, 키 = 계정·KST 05시 날짜, 결과 `checked`)을 읽고, 지갑이 있으면 삽입한다. 처음 삽입한 호출만 확인한다. 위치는 `economy_snapshot`과 다이아를 차감할 수 있는 6개 행동(`IapRefund.GuardsSpend`: `spend_batch`·`upgrade_batch`·`character_upgrade`·`buy_exchange`·`buy_daily`·`stamina_refill`) 앞이다. 앱의 `refundCheck` 값은 받아도 쓰지 않는다(구버전 호환). 문이나 확인이 실패해도 본 행동은 그대로 진행하고 그날은 건너뛴다(행이 남으므로 다음 날 회수된다). 비용: 해당 호출마다 원장 PK 읽기 1회, 확인은 하루 1회. 확인 때는 이제 처리가 끝난 환불 행도 행마다 결제 행 조회 1회를 하고, 광고 제거가 있는 계정은 복구 기록 조회 1회와 복구 영수증마다 결제 행 조회 1회를 더 한다(전에는 환불이 있을 때만). 그날 첫 호출이 스냅샷이면 지갑을 한 번 더 읽는다. 원장은 활성 계정당 하루 1행 늘어난다(`economyoperation` 정리 정책은 기존 보류 항목).
- **수용 위험(지적 S-2)**: 복구분 회수는 원구매 계정이 자기 확인에서 결제 행을 `revoked`로 바꾼 뒤에 일어난다. 원구매 계정이 환불 뒤 다시 접속하지 않으면 복구한 계정들의 광고 제거는 남는다(재화 영향 없음, 최대 3계정). 막으려면 펑션 SDK의 `GetRefundList(gamerId, ...)`로 복구 영수증의 구매자 목록을 하루 1회 읽어야 하고, `iap_purchase.owner`와 `gamerId`의 관계를 DEV에서 먼저 확인해야 한다(사용자 결정).
- **정정**: 뒤끝 문서상 환불 목록은 호출 유저 단위다. 그래서 "플래그 연타로 호출당 최대 20쪽 조회" 위험은 실제로는 스냅샷당 조회 약 1회였다. 다른 계정에서 복구한 광고 제거의 환불 회수도 목록만으로는 동작하지 않았다. 이제 복구 영수증의 `iap_purchase` 행이 `revoked`·`voided`이면 회수한다(원구매 계정이 자기 확인으로 회수를 마친 뒤에 반영된다).
- **광고 제거 복구 계정 수 제한**: `restore_remove_ads`는 영수증의 계정 확인을 생략해서, 유포된 영수증 하나로 계정 수 제한 없이 복구됐다. 이제 `RemoveAdsRestore.ClaimSlotAsync`가 영수증당 자리 행(`remove_ads_restore_slot`, 결과 `reserved`)을 3개까지 준다. 구매 계정(영수증의 계정 해시 또는 `iap_purchase.owner`가 일치)과 이미 이 영수증으로 복구한 계정은 자리를 쓰지 않는다. 자리가 없으면 `restore_limit`, DB 결과를 알 수 없으면 `retry`를 돌려준다. 자기 자리를 먼저 찾은 뒤 빈 자리를 잡으므로, 운영자가 앞 자리를 풀어도 자리 보유자의 재시도가 자리를 하나 더 차지하지 않는다. 또 복구는 서버가 지급한 결제(`granted`)나 서버 지급 시작(`qaPurchasesFromUtc`) 전에 확정된 결제만 받고, 그 밖은 `review_required`다(`RemoveAdsRestore.IsPaid`). **그래서 `qaPurchasesFromUtc`는 이제 복구 허용 여부도 정한다. LIVE 실결제 서버 경로를 켤 때 이 값을 그 시각으로 갱신해야 한다.** 현재 LIVE 값(2026-12-04)과 켜는 시각 사이에 클라이언트 지급 앱으로 산 광고 제거는 결제 행이 없어서, 갱신하지 않으면 복구가 영구히 거절된다(2026-12-04 결정상 기존 유저는 테스트 계정뿐). 복구 거절마다 `GooglePurchaseError` 로그가 1건 남는다(앱은 거절된 영수증을 세션당 1회만 보낸다). 지급 없이 복구한 뒤 Play의 미확정 3일 자동 환불을 받으면 환불 목록에도 결제 행에도 회수 근거가 없기 때문이다(지적 S-1). 앱은 확정된 주문만 복구에 보내고, 서버 지급 뒤의 결제는 지급 뒤에야 확정되므로 정상 복구는 영향이 없다. **2026-12-13 결정을 좁힌다. 상한 값 3과 앱 안내 문구 여부는 사용자 확인이 필요하다.** 게스트로 재설치한 계정도 상한에 걸릴 수 있다. 출시 빌드는 진단 팝업이 없어 안내 없이 실패한다. 운영 구제: 해당 자리 행을 지우면 그 자리가 풀린다. 서버는 광고 시청을 검증하지 않으므로 재화 이득은 없고 매출 문제다.
- **전투 정산 탐지 근거**: 진행량은 앱 보고값이다. 판당 상한(`battleMaxBossProgress` 100, 2026-12-15 결정)이 스태미나 1회당 보상의 실제 한계다. 출격 후 경과 시간 검사는 하지 않는다. 보스당 오탐 없는 하한은 4초(등장 3초 + 보상 대기 1초, 배속 없음)라 100보스면 약 6.7분이다. 스태미나는 50분에 1판(최대 30, 출격 5, 600초당 1)이라 스태미나당 보상은 그대로다. 또 출격은 낙관 표시 후 묶어서 확정되므로 통신이 끊긴 판은 오탐이 난다. 대신 `battle_settle` 원장 결과에 `elapsedSeconds`(출격 확정 서버 시각부터 정산까지의 초)를 넣고, 상한을 넘은 보고면 `reported`(보고값)도 넣는다. 거래 로그 `EconomyTransaction`의 정산 줄에 이 결과를 붙인다. 입력 해시·재생·광고 보너스는 바뀌지 않는다. 탐지 값은 정산 응답에도 들어가지만, 저장소와 펑션 소스가 공개라 기준을 숨기는 효과가 없어 그대로 둔다. 거래 로그에는 `environment`(DEV/LIVE)를 추가했다. 두 펑션이 한 프로젝트의 게임 로그를 함께 쓰기 때문이다.
- **노출 정리**: 에디터 자동 로그인(`BackendManager`)과 `tools/verification/ShopLiveChecks.cs`의 하드코딩 테스트 계정을 `GGD_EDITOR_LOGIN_ID`·`GGD_EDITOR_LOGIN_PASSWORD` 환경 변수로 바꿨다. 실패 시 회원가입으로 넘어가던 대체 경로도 없앴다. DEV 쿠폰 코드를 문서·도구 예시·테스트에서 지웠다. **공개 저장소의 git 기록에는 남아 있으므로, 테스트 계정 비밀번호 교체와 DEV 쿠폰 종료(또는 회수)는 콘솔에서 따로 해야 한다.**
- **사용자 결정으로 남긴 것**: 판당 상한 값 하향, DEV 펑션의 계정 제한 또는 프로젝트 분리(현재 LIVE 계정 인증으로 DEV 펑션을 부를 수 있다. DEV 테이블이라 LIVE 재화 영향은 없다), 광고 서버 검증(AdMob SSV는 공개 HTTPS 콜백 서버가 필요해 펑션만으로는 불가), 복구 상한 값과 안내 문구.
- **검사**: `RefundChecks`(유저가 먼저 처리한 환불 회수, 상태가 `PURCHASED`여도 환불 시각이 있으면 회수, 완료 표시 재전송 없음, 복구분 회수, 하루 1회 문·05시 경계·동시성·삽입 실패, 차감 행동 목록 고정), 신규 `RemoveAdsRestoreChecks`(상한, 재시도 자리 재사용, 풀린 자리를 보유자가 더 차지하지 않음, 구매 계정·기존 복구 계정 면제, 결제 근거 없는 복구 거절, 동시성, 불명확한 DB 결과 `retry`), `economy-boundary.test.mjs`(`Function.cs`의 확인 호출 위치·예외 처리·복구 판정 순서), `BattleRunChecks`(보고값·경과 초 기록, 재생 동일, 광고 보너스 불변), `EconomyLogChecks`(정산 결과 포함), `GooglePurchaseChecks`(복구 영수증의 계정 해시).
- **DEV에서 확인할 일**: 환불 목록이 유저 단위인지, 일반 세션으로 상태 변경을 호출할 수 있는지와 `PURCHASED`로도 바꿀 수 있는지, 환불되지 않은 결제가 목록에 `PURCHASED` 행으로 나오는지와 그 행·차단 제외로 미리 등록한 행의 `refundAt`이 비어 있는지(비어 있지 않으면 정상 결제를 회수하므로 시각 조건을 빼야 한다), 차감 경로에서 문이 열릴 때 응답 시간이 앱 대기 한도(`InvokeServerAsync` 기본 15초) 안인지, 실제 DB에서 문·자리 행 삽입이 성공하는지(NOT NULL 열).

## 2026-12-15 사용자 결정: 재시도 상한, 패키지 기록 이관, DEV 쿠폰

결정: 경제 확정 대기열은 자동 재시도 1회 뒤 BootScene으로 돌아가 다시 시도한다. `battleMaxBossProgress` 100과 LIVE 출석값은 지금 값을 유지한다. 전환 전 패키지 구매 기록은 DB로 옮긴다. DEV 쿠폰을 켠다. 남은 경제 작업은 추론·독립 검증을 Codex(gpt-6.3-astra), 구현을 Claude가 맡고, 테스트는 `run-tests.mjs`로만 돌려 반환값으로 판단한다.

- **대기열 재시도**: 강화 묶음·소비 묶음·정산·광고 보너스가 `EconomyRetryGate` 하나를 쓴다. 요청마다 최초 전송과 자동 재시도 1회(강화 15초, 소비·정산 60초 뒤)까지만 보낸다. 두 번째도 확정되지 않으면 모든 대기열이 멈추고, 로비에서 안내 후 BootScene으로 돌아가 로그인과 계정 데이터부터 다시 받는다. 점검·과다 호출 신호(`OnMaintenanceError`·`OnTooManyRequestError`)는 횟수와 관계없이 바로 멈춘다. 대기열 기록과 요청 ID는 지우지 않으므로 이미 반영된 요청은 원장이 한 번만 인정한다.
- **다시 시작한 뒤에도 실패하면**: 재화 사용(강화·소비)이 남아 있으면 자동 반복 없이 재시도 버튼을 보여 준다. 전투 정산만 실패하면 그 정산을 이번 세션 동안 보류하고 로비로 들어간다(다음 시작 때 다시 보낸다).
- **강화 이중 표시**: 응답이 유실된 묶음이 서버에서 이미 확정됐으면 비용이 한 번 더 빠져 보였다. 서버가 `economystate.upgrades`의 `$batch`에 마지막 확정 묶음 ID를 남기고 스냅샷 `upgradeBatchId`로 돌려준다. 앱(`UpgradeProjection`)은 보낸 묶음과 같으면 다시 더하지 않는다. 열 추가는 없다. 남은 한계: 그 사이 다른 기기가 새 묶음을 확정하면 재전송이 끝날 때까지 이중으로 보일 수 있다(서버 잔액은 정확함).
- **패키지 기록 이관**: `LegacyPackages`가 `economy_snapshot`과 패키지 지급 직전에 계정당 한 번 `PlayerData.DiamondPurchases`를 `packagecounts`로 옮기고 `legacyImported`를 남긴다. 구매 횟수만 늘리고 재화는 지급하지 않는다. `iap_purchase`에 있는 영수증과 중복 ID는 뺀다. 예전 앱은 계정당 1회 상품에도 주간 키를 저장해서 `상품:account`와 `상품:월요일` 두 키로 센다. 기록을 읽지 못하면 완료로 남기지 않고 다음에 다시 시도하며, 그동안 앱은 새 패키지 결제를 시작하지 않고(`packageImportPending`) 서버는 패키지 지급을 `retry`로 미룬다.
- **테스트 초기화 주의**: 패키지 한도를 초기화할 때 `packagecounts`를 `{"legacyImported":1}`로 둔다. `{}`로 두면 전환 전 기록이 다시 이관된다.
- **DEV 쿠폰**: `purchase-runtime.DEV.local.json`에 `couponClaimEnabled: true`, `couponCampaigns: {"DEV_ECONOMY_TEST_01":"2026-12-15T00:00:00Z"}`. 콘솔 캠페인은 같은 제목으로 만들었다(2026-12-15, 100회, 2027-01-31까지, Gold 100·Diamond 10·Stamina 5). 새 캠페인은 `coupon-campaign.mjs create` 또는 MCP `create_coupon_campaign`으로 만든다.
- **모드별 전투 미션**: 출격 예약(`entry_reserve`)에 선택 필드 `mode`(NORMAL/HARD)를 받아 원장 결과에 남긴다. 예약 모드와 정산 모드가 같은 판만 `BattleCount_Normal`·`BattleCount_Hard`에 센다. 입력 해시에는 넣지 않아 이전 펑션에 보낸 예약도 그대로 재생된다. 모드가 달라도 보상과 최고 라운드는 정산 모드로 인정한다(모드는 양쪽 다 앱이 보낸 값이라 막아도 방어 효과가 없고, 시작하지 못한 예약을 다른 모드로 다시 쓴 유저만 손해를 본다).
- **전투 진입 차트 조회 제거**: 전투마다 하던 전체 차트 확인을 없애고 로그인 때 받은 차트를 쓴다(요금 규칙 R2). 밸런스 변경은 다음 앱 시작부터 적용된다.
- **배포 확인**: 업로드 명령이 실패로 끝나도 반영된 적이 있어, `function-deploy.mjs`가 원격 `status` 응답의 `build`를 로컬 소스 식별값과 비교해 판정한다. 확인하지 못하면 "반영 여부 미확인"으로 끝낸다.
- 보류: 플레이 시간 미션(`PlaySeconds_Normal`, 서버가 검증한 시간 없음), 광고 SSV, 업적·운영자 지급, `economyoperation` 정리(보존 기간 결정 필요), PlayerData 저장·로그인 읽기 묶기.
- **거래 로그**(`EconomyLog.cs`, DEV 배포됨 2026-12-15 20:43, 빌드 `9b29d06a7a19e943`): 확정된 지급·차감을 뒤끝 게임 로그 `EconomyTransaction`에 요청당 한 줄로 남긴다(30일 보관). `transactions`에 거래별 행동·원장 키·바뀐 값·남은 잔액이 있다. 출격 스태미나만 쓴 커밋은 뺀다. 로그는 조회용이고 중복 방지는 계속 `economyoperation` 원장이 한다. 로그가 실패하거나 프로세스가 끊기면 빠질 수 있고 지급에는 영향이 없다. `InsertLogV2`에 호출별 시간 제한이 없어, DEV에서 로그 추가 뒤 응답 시간을 확인한다.
- DEV 펑션 배포됨(2026-12-15 19:18, 빌드 `9090a3a9194171a2` 응답 확인). 새 DEV APK의 기기 확인은 남았다.

## 2026-12-14 사용자 결정: 재화를 쓰는 행동은 묶음으로 확정

- 규칙: 인게임 재화를 쓰는 행동은 탭마다 서버에 쓰지 않는다. 클라이언트가 즉시 표시하고 계정별 대기열에 쌓아 묶음으로 확정한다. 강화류(앞 단계 위에 쌓이는 레벨업: 연구·캐릭터)는 `upgrade_batch`(묶음 = 커밋 1회·원장 1행), 소비류(상점·스태미나·출격·출석)는 `spend_batch`에 종류를 추가한다. 새 대기열이나 단건 펑션 액션을 만들지 않는다. 즉시 확정은 실결제 지급·우편·쿠폰처럼 다시 받을 수 없는 것만이다.
- 캐릭터 강화 이관: `AccountDeckUpgradeStore`가 `ResearchUpgradeQueue.CharacterLevel` 단계를 넣고 바로 표시한다(2초 무입력·최대 10초에 연구와 함께 전송). 표시 레벨 = 서버 레벨 + 대기 단계(`PlayerDataController.CharacterLevel`, 강화 화면·전투 `UnitLevelSnapshot` 공용), 잔액 = 서버 잔액 − 대기 비용(골드·다이아·정수 통화별).
- 서버: `upgrade_batch` 단계 `{"op":"character","character":"unit:1000","level":3}`. 캐릭터 단계가 있을 때만 `DEV_/LIVE_UnitBaseStats` 비용 행과 `OutgameBalance`의 `DeckUpgrade.MaxLevel`을 읽고, 단계마다 기존 `CharacterUpgrade.Apply`로 보유·현재 레벨+1·최대 레벨·잔액을 판정한다. 연구 단계와 한 커밋이며, 하나라도 거절되면 묶음 전체를 되돌린다(연구 단계 포함). 연구만 있는 묶음의 요청 해시는 그대로다. `economy_snapshot`이 `upgradeBatchCharacters: 1`을 보낸다.
- 검사: `ResearchUpgradeChecks` 12건 추가(한 커밋·통화별 차감, 재전송 무중복, 최대 레벨 초과 시 연구 단계까지 거절, 오래된 목표 레벨·미보유·비용 행 없음 거절, 차트 없음 재시도, 형식 오류, 캐릭터만 있는 묶음은 연구 차트 불필요, 연구·캐릭터 골드 합산 부족, 환불로 골드가 음수여도 다이아 캐릭터 단계 확정).
- DEV 펑션 배포됨. 남은 일: 기기 확인(연타 강화 → 묶음 1회, 잔액 부족·미보유 거절 시 되돌림, 전투 반영). LIVE는 DEV 완료 후 한 번에 옮긴다.

## 2026-12-13 사용자 결정: LIVE는 DEV 완료 후 한 번에

- DEV에서 남은 기기 검증까지 끝낸 뒤 그 상태를 LIVE로 한 번에 옮긴다. 그 전에는 LIVE 펑션을 재배포하지 않는다(현재 LIVE는 2026-12 Play 영수증 형식을 거절한다).
- 2026-12-13 조회 기준 LIVE와 DEV의 차이: `live_economystate`에 `staminaat`·`characters`·`accountprogress`·`missionprogress` 없음, `live_adminmail` 없음, `purchase-runtime.LIVE.local.json`에 `attendanceRewards`·`battleMaxRound`·`missionClaimEnabled` 없음. 옮길 때 열과 설정을 먼저 맞추고 배포한다.

## 2026-12-04 LIVE 결제 테스트 개방

사용자 결정으로 출격·정산(P0) 전에 LIVE에서 결제→재화 지급을 먼저 확인한다. 일반 출시 빌드 차단(`RequirePublicReleaseReady`)은 그대로다.

- 펑션: DEV와 LIVE는 한 뒤끝 프로젝트라 LIVE는 `GgdGooglePurchaseLive`로 따로 배포한다(인증 프로필 `ggd-dev` 공용). `GGD_PURCHASE_ENVIRONMENT=LIVE` 빌드는 `live_` 테이블·`LIVE_` 차트·`purchase-runtime.LIVE.local.json`(DEV와 같은 DB UUID·Play 공개키, 컷오버 `2026-12-04T06:54:15.472Z`)을 쓴다.
- 서버: 스냅샷·교환·일일 상점·영구 강화가 LIVE에서도 동작하고 첫 스냅샷에서 빈 지갑을 연다. 일반 `status`는 `ready`, `grant`는 지급 후 `granted`·`confirm: true`를 반환하고 클라이언트가 Play 주문을 확정(소비)한다. `qa_*`는 DEV 전용이다. 출석은 런타임에 `attendanceRewards`가 없어 DEV·LIVE 모두 `attendance_not_configured`다.
- 클라이언트: `GGD_SERVER_IAP`·`GGD_SERVER_ECONOMY`는 빌드 메뉴 `GaeGGUL/Build/Android APK (LIVE Server Economy Test)`만 지정한다. 출시형 빌드는 `GgdGooglePurchaseLive`, Editor·Development·내부 빌드는 `GgdGooglePurchase`를 부른다(`ChartEnvironment`와 같은 조건). 실제 AdMob 광고 단위를 쓰므로 테스트 중 광고를 보지 않는다.
- 테스트 조건: Play 라이선스 테스터, 업로드 키 서명 APK 사이드로드, `PlayerData` 행이 있는 계정(일반 빌드로 한 번 로그인한 계정), 미확정 주문이 남지 않은 상품. DEV `qa_grant`로 처리한 미소비 주문이나 컷오버 이전 주문은 LIVE에서 `review_required`가 된다.
- 남은 한계: `verified` 행은 재검증 없이 지급한다. 환불 회수는 아래 2026-12-09 절.
- 결제 복구는 Google Play 정책(미확정 주문 3일 후 자동 환불)을 따른다(2026-12-06 결정). 환불 회수는 2026-12-09 결정으로 뒤끝 환불 관리 목록을 서버가 읽어 처리한다.

## 호출 인증과 키

- 뒤끝 공식 문서는 Unity 호출과 CLI 배포·삭제 설정에 Function Auth Key를 사용한다. 공개 문서에서 호출 전용 키는 확인되지 않았다. 배포·삭제에는 키와 함께 콘솔 로그인 및 2단계 인증 코드가 필요하다. [뒤끝 키 발급](https://docs.backnd.com/sdk-docs/function/intro/) · [CLI 인증과 권한](https://docs.backnd.com/sdk-docs/function/cli/setting/)
- 2026-12-03 사용자 결정: Unity에서 펑션을 직접 호출하므로 Function Auth Key를 앱에 포함한다. 앱의 키는 공개될 수 있다고 전제한다. 콘솔 로그인과 2단계 인증이 배포·삭제를 보호하고, 펑션은 뒤끝이 인증한 계정에 대해서만 경제 요청을 처리한다. DEV는 모든 인증 계정을 받는다. 일반 Android 출시 차단은 유지한다.
- 2026-12-22 로컬 보강: 기존 `GetUserInfoV2()` 응답의 `row.inDate`가 비어 있거나 문자열이 아니면 요청 본문과 경제 DB를 처리하기 전에 `account_required`로 끝낸다. 계정은 뒤끝 응답에서만 읽고, SDK 호출 수는 그대로다. 배포된 펑션에서의 인증·보호 DB 권한은 DEV 검증 항목으로 남아 있다.
- 사용 중인 테스트 계정의 비밀번호는 계정의 뒤끝 프로젝트를 확인한 후 별도로 교체한다. 로컬 Unity 에디터에는 `GGD_EDITOR_LOGIN_ID`와 `GGD_EDITOR_LOGIN_PASSWORD`를 에디터 프로세스 환경으로 전달한다. 기존 소스에 들어 있던 값은 이미 유출된 것으로 취급한다. [뒤끝 커스텀 비밀번호 변경](https://docs.backnd.com/sdk-docs/backend/base/user/custom/password/)

## 권한 경계

`PlayerData`의 UI 인터페이스는 유지한다. `GGD_SERVER_ECONOMY`와 `INTERNAL_TEST_BUILD`가 적용된 Android에서는 잔액과 아이템을 서버 리비전이 포함된 스냅샷에서 표시한다. 일반 저장은 `EconomySettingsSaveId`, 닉네임(`PlayerName`, 표시용), 프로필 아이콘·프레임, 피해 숫자·진동 설정, 튜토리얼 완료, 선택한 족장 ID만 보낸다. 족장 선택은 서버 보유권을 확인하며 캐릭터 보유권이나 레벨을 옛 SDK 문서에 저장하지 않는다. 기존 앱과 구형 저장의 접근 권한은 별도 운영 이관이 필요하며, 아래 보호 테이블의 읽기·쓰기 접근은 콘솔에서 차단한다.

`GgdGooglePurchase`의 행동 핸들러는 뒤끝 로그인 사용자와 서버 자료로 변경 계획을 만든다. `EconomyService`가 요청을 원장과 대조하고, `BackndEconomyStore`가 계정 기본 키와 현재 리비전을 조건으로 상태를 쓰면서 작업 기록을 삽입한다. Google 지급은 동일 트랜잭션에 토큰 기본 키 지급 기록을 추가한다. 트랜잭션 작업 수는 상점 2개, 일반 Google 지급 3개, 한도 카운터가 있는 패키지 지급 4개다. 상점의 최종 거절도 동일 기본 키를 삽입하므로 나중에 끝나는 요청이 같은 키로 다시 지급할 수 없다. 검증된 결제 토큰은 일시적인 잔액 상한이 해소된 뒤 같은 키로 다시 지급할 수 있다. 클라이언트는 낮은 리비전의 결과로 최신 화면을 덮어쓰지 않는다. [뒤끝펑션 DB 권한과 조건부 트랜잭션](https://docs.backnd.com/sdk-docs/function/backnd-features/database/) · [기존 게임 정보 SetUpdate](https://docs.backnd.com/sdk-docs/backend/base/game-information/transaction/crud/update/)

출시 후보의 미이관 경로에는 로컬 지급 대체를 연결하지 않는다. 일반 기존 빌드는 이전 데이터 형식을 계속 사용하므로, 이 구현을 운영 전환으로 취급하면 안 된다. 운영 전환 시 구형 클라이언트 차단, 신뢰 가능한 초기 값과 과거 주문 이력의 1회 이관, 저장·소비 경로 전환을 같은 릴리스에서 검증한다.

## 경로와 적용 상태

| 행동 | 기존 위치 | 이번 적용과 남은 출시 조건 |
| --- | --- | --- |
| Google Play 다이아·패키지·광고 제거 | `IAPManager`, `DiamondPurchaseService`, `GgdGooglePurchase/Function.cs` | `qa_grant`는 뒤끝 공식 검증과 지급을 수행한다. Play 승인·소비 및 환불 검증은 별도 과제로 남아 있다. 일반 `status`와 `grant`는 비활성이다. |
| 다이아로 골드·정수 교환 | `AccountShopHost.PurchaseAsync`, `PlayerDataController.TryPurchaseShopItem` | 내부 `buy_exchange`. 서버 `DEV_ShopCatalog`(LIVE 펑션은 `LIVE_ShopCatalog`)에서 고정 상품 전체를 검증해 다이아 차감과 지급을 함께 반영한다. 표시 조건이 바뀐 경우 차감하지 않는다. |
| 일일 상점 | `DailyShopManager.BuyItem`, `AccountShopHost` | 내부 `buy_daily`. 현재 고정 진열 규칙에 맞춰 `DEV_ShopDailyList`(LIVE 펑션은 `LIVE_ShopDailyList`)를 읽고 KST 05시 경계의 계정별 구매 한도와 잔액, 지급을 함께 커밋한다. |
| 광고 상점 | `AccountShopHost`, `ShopAds` | 내부 빌드에서 광고 지급 차단. 광고 서버 검증 이벤트 ID 및 광고 제거 권한·한도의 서버 적용 필요. |
| 7일 출석 | `AttendanceService`, `Attendance.cs` | 보호 후보는 인증된 스냅샷 조회에서 KST 05시 기준 방문일을 기록한다. 실제 방문 한 번당 수령권 하나가 쌓이고, 일곱 번째 수령 다음에는 1일차 보상이 돌아온다. 수령권 소비·스태미나 등 보상 지급·수령 원장을 함께 저장한다. |
| 이벤트·퀘스트 | `EventMissions`, `AttendanceService`, `MissionClaim.cs` | 펑션 `mission_status`·`mission_claim`(2026-12-08). 서버 방문과 최초 커밋된 `battle_settle`로 진행을 쌓고 원장 자연키로 한 번 지급한다. 증빙이 있는 조건 유형만 연다. `missionClaimEnabled` 기본값은 꺼짐이다. 아래 2026-12-08 절 참고. |
| 관리자 우편 | `MailManager`, `AdminMail.cs` | 펑션 `mail_list`·`mail_claim`. 서버 전용 발행 원본과 공통 지급 원장을 사용한다. `adminMailEnabled` 기본값은 꺼짐이다. |
| 웹 쿠폰 | `WebCouponService`, `CouponClaim.cs` | 펑션 `coupon_list`·`coupon_claim`. 웹 등록 후 우편으로 받고, 보호 지갑 커밋 후 뒤끝 우편을 수령 완료 처리한다. `couponClaimEnabled` 기본값은 꺼짐이다. |
| 영구 강화(연구) | `ResearchProgress`, `PlayerDataController.TryPurchaseResearch`, `ResearchUpgradeQueue`, `ResearchUpgrade.cs` | 내부 `upgrade_batch`. 클라이언트는 누른 즉시 표시하고 2초 무입력(최대 10초)마다 노드 단계만 묶어 보낸다. 서버가 적용 중인 `DEV_ResearchBalance`로 해금·택1·비용을 단계마다 재계산하고 골드 차감과 `economystate.upgrades`를 한 커밋에 쓴다. 거절 시 대기열을 버리고 서버 스냅샷으로 되돌린다. 2026-12-03 DEV 스키마 일치와 `ggd-dev` 배포 후 빈 요청의 `invalid_request` 응답을 확인했다. 실제 차감·중복 제출, 기기 검증, 기존 강화 레벨 이관이 남았다. |
| 캐릭터 성장 | `DeckUpgradeService`, `AccountDeckUpgradeStore`, `ResearchUpgradeQueue`, `CharacterUpgrade.cs` | 2026-12-14부터 연구와 같은 `upgrade_batch`의 `character` 단계로 묶어 확정한다(위 2026-12-14 절). 이전 펑션용 단건 `character_upgrade`(2026-12-06)는 2026-12-21에 앱에서 제거했다(서버에는 이전 앱용으로 남음). 클라이언트는 캐릭터 ID와 목표 레벨만 보낸다. 서버가 `items` 보유(기본 족장 `chief:0`은 항상 보유), `DEV_/LIVE_UnitBaseStats` 비용 행, `OutgameBalance`의 `DeckUpgrade.MaxLevel`을 확인하고 골드·다이아·정수(`UpgradeTokenA`)를 차감해 `economystate.characters`의 캐릭터 객체 `level`에 레벨을 쓴다. 묶음은 계정·`batchId`가 키이고 커밋 단계의 거절도 그 키로 기록한다(단건 경로는 계정·캐릭터·목표 레벨 자연키, 거절 미기록). 기존 클라이언트 레벨은 이관하지 않고 1레벨부터 시작(사용자 결정 2026-12-06). 강화 화면과 전투 레벨 보너스는 서버 레벨 + 확정 대기 단계를 읽는다. 다이아 스태미나 충전은 `stamina_refill`. |
| 출격·스태미나 회복 | `PlayerDataController.ReserveEntryAsync`, `SpendQueue.ReserveEntry`, `BattleRun.cs` | 내부 `entry_reserve`. 클라이언트가 만든 run ID(GUID)를 SignedPrefs에 두고 보낸다. 서버가 `DEV_OutgameBalance`의 `Stamina.*`로 서버 시각 회복(`economystate.staminaat`, 0이면 첫 출격 때 최대치)과 출격 비용 차감을 한 커밋에 쓴다. 같은 ID 재전송은 재차감하지 않고, 이미 정산된 ID는 `run_finished`로 거절한다. 전투 시작 시 기기 예약을 지운다. 경제 빌드는 `PlayerData.PendingEntryId`를 읽지 않는다. 화면의 스태미나는 서버 값 + 회복 예상치다. 2026-12-05 구현·로컬 검사. 배포·기기 검증 전. |
| 전투 결과·광고 보너스 | `GameManager.SettleOnServer`, `EconomyGateway.QueueSettlement`, `BattleRun.cs` | 내부 `battle_settle`·`battle_ad_bonus`. 클라이언트는 run ID·모드·보스 진행량(소수 6자리 문자열)만 보낸다. 서버는 해당 계정의 커밋된 출격 기록을 확인하고 런타임 `battleMaxBossProgress`(모드별, 2026-12-05 임시 100)로 진행량을 자른 뒤 `Battle.GoldPerBoss`·`EssencePerBoss` × 진행량 × (1 + `ResearchBalance`의 BattleGoldGain/BattleUpgradeTokenGain 합계)를 한 번 내려 지급하고 금액을 작업 원장 `result`에 남긴다. 광고 보너스는 그 금액을 run당 한 번 더 지급한다(광고 서버 검증은 P2). 기기 대기열이 응답 유실·앱 종료 후에도 재전송한다(1분마다, 로그인·복귀 시). 계정 경험치와 NORMAL 최고 라운드는 2026-12-07부터 같은 커밋에서 정산한다(아래 2026-12-07 절). 라운드 도달 보상은 `round_reward_claim`. 2026-12-05 구현·로컬 검사. 배포·기기 검증 전. |
| 업적·운영자·외부 지급 | 실제 출시 경로와 콘솔 설정 확인 필요 | 현재 공용 지급 RPC가 없다. 권한 있는 행위별 라우트와 승인·감사 계약 확보 후 연결한다. |

신규 경로를 열 때는 인증된 행동, 서버 산정 입력, 자연키 및 요청키, 트랜잭션 조건, 중복·유실 테스트, 로그 분류를 함께 검토한다. `npm test`의 경제 경계 검사가 보호 테이블에 대한 직접 쓰기와 Unity 허용 목록의 일부 회귀를 탐지한다. 보호 저장소에 대한 기존 앱 및 SDK 직접 쓰기의 거절은 DEV 콘솔에서도 검증한다.

## 신규 경로의 개발 규칙

- 서버 핸들러만 영구 보상·소비·회수 계획을 작성한다. 사용자, 가격, 수량, 테스트 환경은 인증·카탈로그·서버 설정에서 얻는다. Unity에 임의 지급 메서드를 추가하지 않는다.
- 인앱 구매 토큰, 기간별 수령 키, 범용 요청 ID는 각자의 중복 방지 단위다. 같은 요청 ID에 다른 행동이나 가격 조건이 들어오면 거절한다. 새 요청 ID로 일일 한도나 기존 지급 건을 우회할 수 없다.
- 처리 결과가 유실되면 같은 작업 키로 조회한다. 게임 정보 절대값이나 로컬 콜백에서 권위를 얻는 경로는 출시 후보에서 닫는다. 원본 영수증과 인증 키를 로깅하지 않는다.
- 지급과 차감에 필요한 모든 조건이 검증돼야 공통 서비스를 호출할 수 있다. 다른 뒤끝 시스템에서 먼저 소비하는 보상은 수령 정보의 복구 계약까지 확인 후 활성화한다.

## 구매 한도 저장 규칙

새 구매·수령 한도를 서버로 옮길 때 따른다. 저장은 계정당 한 행인 `economystate`에만 한다.

- 한도 횟수는 기능 단위 JSON 문자열 컬럼 하나에 `{"대상:기간키": 횟수}`로 쓴다. 예: `packagecounts`의 `{"package_first_adventure:account":1,"package_weekly_growth:2026-11-30":1}`.
- 기간키: 계정당 `account`, 일일 `yyyy-MM-dd`, 주간은 그 주 월요일 `yyyy-MM-dd`. 경계는 모두 KST 05시다. 서버가 기간을 정하며, 결제 상품은 Play 영수증의 구매 시각, 그 외는 서버 처리 시각을 쓴다. 클라이언트는 `DailyShopManager.GetPeriodKey`로 같은 키를 만든다.
- 기간이 지난 키는 그 컬럼에 쓰는 트랜잭션에서 정리한다(패키지는 8주 보존). `account` 키는 지우지 않는다. 컬럼은 UTF-8 4,000바이트를 넘기지 않으며 넘으면 지급하지 않고 거절한다.
- 컬럼은 기능마다 나눈다. 한 컬럼에 여러 기능을 섞지 않는다. 새 컬럼은 [DB 테이블 세팅](DB-SCHEMA.md)과 아래 스키마 표, 펑션 모델 `[Column]`, `EconomyService` 스냅샷 출력에 함께 추가한다.
- 기간 초기화를 위한 별도 날짜 컬럼이나 클라이언트 초기화 쓰기는 두지 않는다. 화면은 현재 기간키로 서버 횟수를 조회하므로 경계가 지나면 같은 세션에서도 자동으로 다시 열린다.
- 화면의 품절·남은 횟수는 서버 스냅샷 값만 쓴다. 결제·지급 성공 응답의 스냅샷으로 갱신하고, 기기 임시 기록으로 앞당겨 표시하지 않는다. 새 구매 직전에는 스냅샷을 다시 받아 서버 횟수로 판정한다.
- 예외: 일일 상점은 이 규칙 이전 방식(`dailyshopday` 날짜 + `dailyshoppurchases` 당일 횟수)을 쓴다. 바꿀지는 미정이며, 바꾸면 펑션 재배포가 필요하다.

## 2026-12-05 출격·정산 배포 순서

1. `DB-SCHEMA.md`의 `economystate.staminaat`(int64, NOT NULL, 기본값 0)을 DEV 콘솔에 먼저 추가하고 `db-table.mjs status --env DEV`로 일치를 확인한다. **열 없이 펑션을 배포하면 결제·출석·상점·강화를 포함한 모든 커밋이 실패한다.**
2. 기존 행이 0으로 읽히는지 `qa_status`·`economy_snapshot`으로 확인한다(`staminaAt` 필드).
3. `purchase-runtime.DEV.local.json`의 `battleMaxBossProgress`(`{"NORMAL":100,"HARD":100}`, 임시값)를 확인하고 펑션을 배포한다.
4. 기기에서 출격 차감, 같은 요청 재전송, 정산·광고 보너스 1회 지급, 앱 종료 후 재전송을 확인한다.

LIVE는 같은 순서로 `live_economystate`와 `purchase-runtime.LIVE.local.json`에 적용한다.

2026-12-05 DEV 적용: `db-table.mjs add-columns --env DEV --table economystate`로 열을 추가했고 `status` 일치, 기존 행 `staminaat=0`을 확인했다. 패키지 SHA-256 `8F0669A61CFEDBF4ED277C74466CEEB01F748F33AB58336A78ABE7B86B2AD725`를 OTP로 배포했다(CLI 종료 코드 1). 배포 후 `status`=ready, `qa_status`=qa_ready, 빈 `entry_reserve`·`battle_settle`·`battle_ad_bonus`·`upgrade_batch`=invalid_request로 새 펑션 반영을 확인했다. 실제 차감·정산은 기기 검증 전이다.

## 2026-12-05 소비 묶음 전송

- `economy_snapshot`이 `spendBatchVersion: 1`을 반환하는 환경에서 상점 교환·일일 상점·스태미나 충전·출격을 화면에 먼저 반영한다. 광고 상품은 시청 완료 또는 광고 제거 권한을 확인한 뒤 반영한다. 대기열은 환경과 계정별로 기기에 저장한다.
- `spend_batch`는 기존 인증 소비 핸들러 네 개만 최대 30건씩 순서대로 호출한다. 가격·수량·조건은 서버 차트에서 읽고, 항목별 요청 ID와 기존 원장으로 재전송을 처리한다. 첫 거절에서 멈추며 이미 확정된 거래는 유지한다. 호출 횟수는 줄고 DB 트랜잭션은 거래당 한 건이다. 스키마 변경은 없다.
- 첫 대기 항목을 기준으로 60초 뒤 전송한다. 전투 진입 직전과 백그라운드 전환에도 즉시 전송을 시작한다. 전투 정산은 출격 소비의 확인을 기다리고, 신규 Play 결제는 대기열 확인 뒤 시작한다. 이미 받은 Play 주문의 지급과 소비는 기존 경로에서 처리한다.
- 최종 거절은 확인 전까지 보관한다. 전투 중 거절된 경우 로비에 도착한 뒤만 팝업을 띄운다. 확인하면 계정 캐시와 차트를 비우고 현재 로그인 계정으로 데이터를 다시 불러와 로비를 연다.
- 대상은 `ggd-dev`의 `GgdGooglePurchase`다. 배포 확인은 빈 `spend_batch`의 `invalid_request`와 `qa_status`의 `qa_ready`를 사용한다. 지원을 알리지 않는 펑션에는 기존 단건 경로를 사용한다(2026-12-21에 제거, 지금은 행동을 받지 않는다).
- 로컬 C# 197건과 Node 30건을 통과했다. 독립 검증에서 확인한 출격 전환 경쟁, 재로딩 차트 캐시, 복구 결제 표시, 환경별 저널 격리 및 스태미나 시간 투영을 수정하고 재검증했다. DEV DB 3개 테이블의 스키마는 모두 일치한다.
- DEV 패키지를 빌드하고 dry-run을 마쳤다. 콘솔 로그인 세션을 갱신하지 못해 OTP 배포가 멈췄고, 원격 빈 `spend_batch`는 이전 버전의 `client_update_required`를 반환했다. 실기기 거래 검증은 남아 있다.
- 이후 콘솔 재로그인 뒤 OTP로 배포했다. 원격 빈 `spend_batch`=invalid_request, `qa_status`=qa_ready로 새 펑션 반영을 확인했다.
- DEV APK `Builds/Android/GaeGGUL-DevServerEconomy.apk` 1.01(8)을 빌드했다. SHA-256은 `77181d3108422c7d64785955780dad53cebc32993be1f7c9cd828b38781354fd`다.

## 2026-12-08 출석 즉시 수령

- 결정(사용자, 2026-12-08): 보호 빌드의 7일 출석 수령을 상점처럼 화면에 먼저 반영하고 서버 확정은 소비 묶음에서 한다. 클라이언트를 믿는 것이 아니라 낙관적 표시다. 미션·라운드 보상은 바꾸지 않는다.
- 서버: `spend_batch` 항목 `{"operation":"attendance_claim","requestId","claimNumber","day"}`를 받아 기존 `Attendance.ClaimAsync`(자연키 `HashParts("attendance_claim", owner, 회차)`, 입력 해시, `BindClaimRequestAsync`, 서버 `attendanceRewards` 금액)를 그대로 호출한다. 같은 묶음의 앞 항목부터 순서대로 확정하므로 출석 골드를 바로 상점에서 써도 순서가 유지된다. 거절 사유 `attendance_not_available`·`attendance_not_configured`는 묶음 거절(`rejected`, 인덱스, 서버 스냅샷)로 돌려준다.
- 날짜: 항목의 `day`는 화면에 표시한 서버 방문일이다. 서버는 `day`가 서버 기준 오늘 또는 전날이고 기록된 최신 방문일(`attendanceVisitDay`) 이하일 때 새 수령을 받는다. 05시 직전 수령이 리셋 뒤에 도착하거나, 그 사이 팝업·재시작이 새 날 방문을 먼저 기록해도 승인한다. 수령 수는 여전히 방문 수를 넘지 못하고, 마지막 수령일은 최신 방문일로 기록한다(단건 경로는 원래 둘이 같다). 이미 커밋된 회차는 날짜와 무관하게 원장으로 재생한다. 단건 `attendance_claim`은 기존처럼 요청 시각의 날짜만 쓴다.
- `economy_snapshot`이 `spendBatchAttendance: 1`을 함께 돌려줄 때만 클라이언트가 묶음 경로를 쓴다. 이 값이 없는 구 펑션에서는 출석 수령을 받지 않고(기존 단건 경로는 2026-12-21 제거), 구 클라이언트는 새 펑션에서도 단건 경로로 동작한다.
- 클라이언트: `SpendQueue.ClaimAttendance`가 서버 스냅샷의 출석 보상표로 다음 회차(서버 수령 수 + 대기 중 출석 항목 + 1)의 골드·다이아·스태미나를 투영하고, 수령 수·마지막 수령일도 투영해 팝업이 바로 수령 완료로 보인다. 요청 ID는 단건 경로와 같은 계정·회차 해시라 재전송·다른 경로 재시도가 한 번만 지급된다. 스태미나 보상은 서버처럼 회복 시각을 옮기지 않고 더하며, 첫 출격 전 계정은 최대치 채움보다 먼저 더한다. 거절되면 기존 소비 묶음 거절 처리(대기열 비움, 서버 스냅샷 반영, 확인 후 재로딩)를 따른다.
- 한계: 이틀 이상 지나 전송된 대기 출석 항목은 거절되고 뒤의 대기 항목도 함께 되돌린다(기존 거절 처리). 수령권(방문 수 − 수령 수)은 남으므로 다시 받을 수 있다. 대기열을 쓸 수 없는 순간(전송 중 투영 중단, 재로딩 대기)에는 수령 버튼이 "불러오는 중"으로 거절된다.
- 검사: `SpendBatchChecks`에 출석→구매 순서 확정, 구매→출석 순서 거절, 묶음 재전송, 같은 회차 다른 요청 ID 1회 지급, 이미 받은 회차 거절과 뒤 항목 중단, 05시 경계 뒤 도착 승인, 2일 전 날짜 거절, 새 날 방문 뒤 전날 수령 승인, 거절된 요청 ID의 재시도 성공, 요청 ID의 회차 고정, 방문 수 초과 거절, 단건 수령의 묶음 재전송 재생, 단건 경로의 당일 방문 요구 유지, 커밋 후 날짜가 지난 재전송 재생, 보상표 미설정 거절을 추가했다(소비 묶음 29건). 독립 검증에서 지적된 새 날 방문 선기록 시 거절과 첫 출격 전 스태미나 표시를 수정했다.
- 2026-12-09 DEV 배포됨(`spendBatchAttendance=1` 응답 확인). 남음: DEV 기기에서 수령 즉시 표시, 60초 뒤·백그라운드 전환 시 확정, 출석 골드로 바로 상점 구매, 두 기기 수령, 05시 경계를 확인한다.

## 2026-12-08 이벤트 미션·퀘스트(P2-b)

- 결정(사용자): 판정 근거는 `battle_settle`과 같은 수준(클라이언트 보고값을 서버 상한으로 자름). 진행은 서버 방문과 **최초 커밋된** `battle_settle`에서만 한 번 누적. 증빙이 있는 조건 유형만 열고 나머지는 보호 빌드에서 닫음. 레거시 미션 진행(`PlayerData.EventMissions`)은 이관하지 않음. 일반 퀘스트는 `MissionType.Normal`. 날짜는 KST 05시, 주간은 월요일.
- 정의: 서버가 `DEV_/LIVE_Events`(EventKey·StartAt·EndAt·ClaimEndAt·Enabled)와 `DEV_/LIVE_Missions`(MissionType·MissionKey·EventKey·DataKey·Period·Target·Rewards `Gold:100;Diamond:5`)를 읽는다. 검증은 클라이언트 `EventMissions.Configure`와 같고 하나라도 틀리면 전체 거절(`catalog_unavailable`). 추가로 날짜에 오프셋(`+09:00` 또는 `Z`)을 요구한다(기기 시간대 차이 방지). 열린 미션이 남길 수 있는 최대 항목(일·주간은 2개, 항목당 키 길이+100바이트)이 4,000바이트를 넘는 차트도 거절한다(일간 미션 약 15개 수준). **시즌마다 EventKey를 새로 쓴다**: `이벤트/미션/Event` 자연키는 한 번만 소비되므로 같은 키를 재사용하면 새 시즌에 받을 수 없다. 보상은 Gold·Diamond·Stamina, 스태미나는 서버 시각 회복을 먼저 반영한 뒤 지급한다.
- 열린 조건: `AttendanceDays`(서버 방문일. `economy_snapshot`·`mission_status`가 활성 미션마다 하루 한 번 기록, 그날 중간에 시작한 이벤트는 활성 중 첫 방문을 인정), `BattleCount_All`(출격 예약에 묶인 정산 1회당 1, 진행량 0인 정산도 스태미나를 썼으므로 센다), `BestRound_Normal`(NORMAL 정산의 `min(round, battleMaxRound)`, 라운드 보상과 같은 신뢰 수준, 기간별 최고값). 2026-12-15부터 `BattleCount_Normal`·`BattleCount_Hard`도 연다(위 2026-12-15 절). 닫힌 조건: `PlaySeconds_Normal`(서버가 검증한 플레이 시간 없음). 닫힌 미션은 상태 목록에 나오지 않고 수령은 `mission_not_supported`. 여는 조건: 서버 기준 플레이 시간 근거.
- 열: `economystate.missionprogress`(string, null 허용) `{"이벤트/미션/기간":{"progress":n,"visit":"yyyy-MM-dd"}}`. 기간은 일간 날짜·주간 월요일 날짜·`Event`(Total/Event). 쓸 때 정의가 사라졌거나 수령 기간이 끝난 이벤트, 직전 기간보다 오래된 일·주간 항목을 지운다. 깨진 JSON이나 4,000바이트 초과는 진행만 건너뛰고 정산·방문은 그대로 커밋한다. `economy_snapshot`의 방문 기록이 DB 오류로 실패해도 이미 읽은 스냅샷을 돌려준다. 수령 여부는 열이 아니라 원장이다.
- `mission_status`: 방문 기록 후 현재 수령 가능한 열린 미션(일반 미션, 또는 `Start ≤ now < ClaimEndAt`(없으면 EndAt)인 활성 이벤트 미션)마다 `claimTargetId`(`이벤트/미션/현재 기간`)·진행·목표·수령 여부(원장 자연키 조회)·보상과 스냅샷을 돌려준다.
- `mission_claim(claimTargetId, requestId)`: 자연키 `HashParts("mission_claim", owner, claimTargetId)`, 요청 ID는 `BindClaimRequestAsync`로 계정·행동·대상에 묶는다. 미달(`mission_not_complete`)은 커밋 시점 진행으로 판정하고 자연키를 소비하지 않는다. 대상 기간은 현재 또는 **직전 기간**까지 받는다(재시도 중 05시·월요일 경계를 넘어도 같은 대상 유지. 그 결과 받지 않은 어제 일간 미션도 하루 동안 수령 가능). 이벤트는 수령 종료 시각까지. 응답은 당시 결과와 최신 스냅샷으로 재생된다.
- 전투: `battle_settle`이 최초 커밋에만 미션 진행을 같은 트랜잭션에 쓴다(재생은 원장만). 발생 시각은 서버가 기록한 출격 예약 시각(`entry_reserve` 원장 `committedat`)이라 늦게 도착한 정산도 출격 당시 기간·이벤트에 들어간다. 05시 직전에 출격한 판은 전날로 센다. 미션 차트를 못 읽으면 진행 없이 정산한다. `round` 없는 구형 요청은 라운드 진행이 없다.
- LIVE `battleMaxRound`(2026-12-08 사용자 결정): `LIVE_RoundRewards`의 가장 높은 `Round` 값으로 둔다(NORMAL). DEV는 테스트용 1000. 쿠폰은 2026-12-15 DEV에서 켰고, 관리자 우편은 DEV에서도 아직 끈다(발송 도구가 생길 때 켬).
- 정책(2026-12-08 사용자 확정): 일·주간 미션은 직전 기간까지 수령 허용(경계 재시도 보호, 목록에는 현재 기간만 표시). 전투 진행은 출격 예약 시각(`entry_reserve` 커밋 시각) 기준으로 기간에 넣는다.
- 런타임 키: `missionClaimEnabled: true`(기본 꺼짐). 꺼지면 진행 기록·조회·신규 수령이 모두 닫히고(`mission_not_configured`) 이미 커밋된 수령만 재생한다. `BestRound_Normal`은 `battleMaxRound`도 필요하다.
- 클라이언트: 보호 빌드는 로컬 미션 진행(`VisitEventMissions`·`RecordEventBattle`)을 쓰지 않는다. 출석 팝업의 이벤트 미션 모드가 열릴 때·날짜가 바뀔 때 `EconomyGateway.LoadMissionStatusAsync`로 서버 진행을 받아 표시하고, 수령은 `AttendanceService.ClaimAsync(missionKey)` → `SpendQueue.Claim`(2026-12-21부터 대기열, 요청 ID는 계정·대상 해시라 재시도가 같은 ID)이다. 비경제 빌드는 기존 로컬 경로 그대로다. 출석 팝업 외 미션 UI는 저장소에 없다.
- 검사: `.NET` 신규 `MissionClaimChecks`(같은 날 여러 방문·05시 경계, 이벤트 중간 시작, 시작 전·종료 후 방문, 수령 유예와 종료, 늦은 정산의 출격 시각 사용, 재생 정산 미누적, HARD는 횟수만, 기간 최고 라운드·상한, 일·주 경계 초기화, 05시·월요일 넘어 직전 기간 수령, 두 기간 뒤 거절, 오래된 항목 정리, 05시 직전 출격, 응답 유실·동시 수령 1회, 계정·이벤트 격리, 닫힌 유형·비활성 이벤트 거절, 플래그 꺼짐, 차트 누락 시 정산 통과, 차트 검증). `npm test`의 스키마 열 수·커밋 열 목록 갱신.
- 2026-12-08 DEV 배포됨(`mission_status` `ready` 응답 확인, 기기 확인은 남음). LIVE 때 같은 순서: ① 콘솔에 `dev_economystate.missionprogress`(string, null 허용)를 먼저 추가(`node tools/backnd-mcp/db-table.mjs add-columns --env DEV`, **열 없이 배포하면 모든 커밋 실패**), ② `DEV_Events`·`DEV_Missions` 차트의 날짜에 오프셋이 있는지 확인·적용, ③ `purchase-runtime.DEV.local.json`에 `missionClaimEnabled: true`(필요하면 `battleMaxRound`), ④ 펑션 배포(OTP), ⑤ DEV Android에서 방문·정산 후 `mission_status` 진행, 수령, 재로그인·두 기기 수령, 원장과 스냅샷 대조. LIVE는 같은 순서.

## 2026-12-07 유닛 소지

- 원본: 보호 빌드의 유닛·족장 소지는 `economystate.items`의 `unit:<id>`·`chief:<id>` 보유권(0/1)이고 레벨은 `characters`다. `chief:0`은 기본 보유라 `items`에 쓰지 않는다. 클라이언트 표시 경로(`ApplyEconomySnapshot` → `RewardInventory` → `PlayerCharacterManager.GetCount`·`GetChiefCount`·`GetLevel` → 강화 화면·`PlayerChiefManager.Load`)는 이미 연결돼 있어 Unity 변경은 없다. 보호 빌드의 클라이언트 쓰기(`AddOwnedCharacter`, 상점 캐릭터 보상, 테스트 해금, 레거시 가져오기)는 막혀 있다.
- 공용 지급: `CharacterOwnership.Apply`와 `EconomyPlan.Ownership`. 이미 보유하면 그대로 두고(중복은 보유 유지), 없으면 1로 표시한다. 잘못된 키는 `invalid_item`, 4,000바이트 초과는 `inventory_limit`로 계획 전체를 거절한다. 게임에 있는 ID 확인은 `CharacterOwnership.KnownIds`(적용 `UnitBaseStats` 강화 비용 행)로 지급 출처가 한다.
- 시작 소지(2026-12-08 확정): 게임은 덱 단위로 지급한다. 시작 덱은 드론 덱 6명이다. 계정 개설(`CharacterOwnership.Starter`)이 유닛 5종(unit:1000·1004·1008·1012·1100)을 지급하고, 족장 알팡(chief:0)은 기본 보유다. 튜토리얼은 자체 파티라 로비에서 처음 보인다. 이미 개설된 계정에는 소급되지 않는다. 비경제 빌드는 여전히 빈 목록으로 시작한다. 다른 덱의 족장(1~3번)은 그 덱을 지급할 때 함께 연다.
- 상점 유닛 상품: 서버 상점 차트 파서가 보상을 Gold·Diamond·Essence로 제한하므로 유닛 상품이 없다. 범위에서 뺐다.
- 기존 테스트 지갑의 보정과 레거시 `PlayerCharacterData` 이관은 하지 않는다(G4 생략).
- 배포: 새 열은 없다. 우편 등 지급 출처가 이 헬퍼를 쓸 때 펑션을 다시 배포한다. 이번 변경만으로는 개설 동작이 바뀌지 않는다.

## 2026-12-07 라운드 도달 보상(P0-a)·계정 EXP 서버 정산(P0-b)

- 결정(사용자 2026-12-07): 판정 근거는 기존 `battle_settle`과 같은 수준. 클라이언트가 도달 라운드를 보내고 서버가 판당 상한으로 자른다. NORMAL만 최고 기록에 반영한다. 계정 EXP는 앱 내장 기준(레벨 1/EXP 0, 보스 진행량 1당 100)으로 같은 커밋에서 지급하고 만렙에서 자른다. 광고 2배에 EXP는 넣지 않는다. 기존 계정의 클라이언트 최고 기록 이관은 하지 않는다(G4 생략).
- 열: `economystate.accountprogress`(string, null 허용) `{"level":3,"exp":120,"bestRoundNormal":25}`. 없는 필드는 레벨 1·EXP 0·기록 0. 펑션은 항상 `{}` 이상을 쓰고 모르는 필드는 보존한다. 스냅샷 `accountProgress`에 세 값을 채워 보낸다.
- `battle_settle`: 요청에 선택 필드 `round`(정수 1~1,000,000)를 더했다. `round`가 있으면 입력 해시에 넣고, 없는 구형 대기열 요청은 기존 해시 그대로 재생된다. 서버는 `Account.RequiredExperience`(`|` 구분)·`Account.WinBossExperience`·`Account.LoseBossExperience`(`DEV_/LIVE_OutgameBalance`)로 EXP = floor(상한 적용 진행량 × 보스당 EXP)를 계산한다. 승패 계수가 다르면 서버가 승패를 검증하지 않으므로 작은 값을 쓴다(현재 둘 다 100). 레벨은 커밋 시점 상태로 다시 계산하며(리비전 경합 재시도 포함) 원장 `result`에 실제 지급 EXP `exp`와 정산 후 `level`, 기록한 `round`를 남긴다. 최고 라운드는 NORMAL이고 런타임 `battleMaxRound`가 있을 때만 min(round, 상한)으로 갱신한다. 곡선·계수 키가 없으면 `catalog_unavailable`(재시도).
- `round_reward_claim(rewardKey, requestId)`: `DEV_/LIVE_RoundRewards`에서 요구 라운드·재화·수량을 읽고 커밋 시점의 `bestRoundNormal`과 비교한다. 자연키 `HashParts("round_reward_claim", owner, rewardKey)`, 요청 ID는 출석처럼 계정·키로 만든 값을 `BindClaimRequestAsync`로 묶는다. 미달은 `round_not_reached`로 자연키를 소비하지 않는다. 차트를 바꿔도 같은 키는 다시 받지 못한다. 런타임 `battleMaxRound`가 없으면 신규 수령은 `round_reward_not_configured`(이미 커밋한 수령은 재생).
- `round_reward_status`: 서버 최고 기록, 현재 차트 키 중 수령한 키(원장 자연키 조회), 스냅샷을 돌려준다. 수령 목록용 열은 두지 않았다.
- 클라이언트: `GameManager.SettleOnServer`가 결과 라운드를 `EconomyGateway.QueueSettlement`에 넘기고 대기열 항목 `Round`로 저장한다. `AccountExperienceRun.Finish`가 서버와 같은 식으로 결과 화면 EXP 예상치를 만들고, `TryApplyAccountExperience`는 보호 빌드에서 영수증만 남기고 레벨을 바꾸지 않는다. 레벨·EXP·MaxExp는 `ApplyEconomySnapshot`의 `accountProgress`를 `RefreshUI`가 표시하며(MaxExp는 적용 곡선), 보호 빌드는 레거시 정규화를 건너뛴다. 로비 `LobbyBattleView`는 차트를 읽은 뒤 `round_reward_status`를 받아 서버 기록·수령 여부로 표시하고, 수령은 `PlayerDataController.ClaimRoundRewardAsync` → `EconomyGateway.ClaimRoundRewardAsync`다(2026-12-20에 `ClaimRoundReward` → `SpendQueue`로 대체). 결과 화면 금액·EXP는 기존 골드와 같이 예상치이며 실제 반영은 응답 스냅샷이다(상한 초과 판은 서버 값이 작다).
- 검사: `.NET` `BattleRunChecks`(EXP 내림·다단계 상승·만렙 절삭·HARD 격리·라운드 상한·구형 원장 재생·다른 run 동시 정산 누적·응답 유실 1회 반영·광고 보너스 EXP 제외), 신규 `RoundRewardClaimChecks`(미달 시 키 미소비, HARD 격리, 1회 지급, 응답 유실·재로그인 재생, 동시 수령, 차트 변경 후 재수령 방지, 미설정 차단).
- 2026-12-08 DEV 배포됨(`round_reward_status` `ready` 응답 확인, 기기 확인은 남음). 배포 순서: ① DEV 콘솔에 `dev_economystate.accountprogress`(string, null 허용)를 먼저 추가(`node tools/backnd-mcp/db-table.mjs add-columns --env DEV`), ② `purchase-runtime.DEV.local.json`에 `battleMaxRound`(예 `{"NORMAL":<값>,"HARD":<값>}`, 판당 상한은 기획 결정) 추가, ③ 펑션 배포(OTP), ④ `DEV_RoundRewards` 적용 확인, ⑤ DEV Android에서 정산 후 프로필 레벨·로비 보상 수령·재로그인 대조. LIVE는 같은 순서.

## 2026-12-07 쿠폰·관리자 우편

- 보호 앱의 조회는 `mail_list`·`coupon_list`를 보낸다. 개별·전체 수령은 기존 우편함에서 우편마다 `mail_claim` 또는 `coupon_claim`을 호출한다. 조회는 `operation`과 `economyVersion:1`, 수령은 여기에 `postId`와 `requestId`를 추가한다. 서버 인증에서 수신자를 확인한다.
- 자연키는 `HashParts(action, owner, postId)`다. 쿠폰 ID는 뒤끝 `inDate`를 UTC 형식으로 정규화해 같은 시각을 하나의 키로 쓴다. 요청 ID는 계정·행동·대상에 묶이고, 재생은 당시 지급 결과와 최신 보호 스냅샷을 반환한다. 스태미나 첨부는 서버 시각의 자연 회복을 먼저 반영한 뒤 지급한다. 지갑·보유권 결과와 성공 원장이 같은 DB 트랜잭션에 있다.
- `adminMailEnabled: true`를 설정하면 같은 환경의 `dev_adminmail`·`live_adminmail`에서 인증 계정의 발송 완료·미만료 우편을 읽는다. 운영에서 [보호 테이블 7열과 ACL](DB-SCHEMA.md)을 적용하고 승인된 발행 경로로 계정별 불변 행을 등록한다. Gold·Diamond·Stamina와 적용된 UnitBaseStats에 있는 `unit:<id>` 보유권을 지원한다. 우편 삭제·기간 경과 이후에도 기존 지급 결과는 원장으로 복구한다. 테스트 계정을 초기화할 때 아직 유효한 발행 원본까지 검토해, 원장만 지워 이미 지급한 우편이 다시 열리지 않도록 한다.
- `couponClaimEnabled: true`와 `couponCampaigns`를 함께 설정한다. 예시 DEV 설정은 `"couponCampaigns":{"DEV_Winter":"2026-12-07T00:00:00Z"}`다. 뒤끝에서 새 캠페인의 제목을 그대로 사용하고 발급 환경별 `DEV_`·`LIVE_` 제목을 서로 다르게 정한다. 설정한 시각부터 등록된 해당 제목의 쿠폰 우편만 수령 가능하다. 같은 제목 재사용은 금지한다. 인증 계정의 `PostType.Coupon` 목록에 있는 `COMMON_RewardItems`의 Gold·Diamond·Stamina 첨부만 지원한다. 서버의 지원 ID를 기존 `MailRewardConfig.asset` 매핑과 대조했다. 배포 전 DEV에서 현재 적용 차트와 실제 첨부 응답을 확인한다.
- 고정 펑션 SDK `Backend.dll` 5.18.17의 `UPost.GetPostList`와 `ReceivePostItem`은 Admin·Coupon을 지원하는 시그니처가 있다. 기본 수령은 우편을 삭제하고 쿠폰 수령 여부를 재조회할 API는 제공하지 않는다. 인증 목록 근거를 사용해 먼저 지급을 커밋하고, 뒤끝 표시를 못 끝내면 같은 요청 또는 우편함 조회 때 재시도한다. 기본 관리자 콘솔 우편을 보호 지갑으로 받는 경로는 서버 전용 발행 원본으로 대체했다. [펑션 SDK](https://docs.backnd.com/en/sdk-docs/function/backnd-features/call-features/) · [쿠폰 목록](https://docs.backnd.com/sdk-docs/backend/base/post/get-list/coupon/) · [관리자 목록](https://docs.backnd.com/sdk-docs/backend/base/post/get-list/adminstrator/) · [뒤끝 기본 수령](https://docs.backnd.com/sdk-docs/backend/base/post/get-one/console-post/)
- 두 플래그의 기본값은 꺼짐이다. DEV 전용 캠페인으로 실제 목록 응답과 뒤끝 수령 표시를 재검증하고, 보호 테이블 ACL·두 기기 동시 수령·응답 유실·Android 브라우저 복귀·전체받기 일부 실패 후 재시도를 대조한 뒤 출시 여부를 결정한다. 기존 앱이나 직접 SDK 호출이 먼저 소진한 쿠폰은 목록으로 복원할 수 없다. 혼용 계정의 기존 등록분은 운영 발행 기록으로 별도 대조한다. 쿠폰 수령 계약이 DEV에서 성립하지 않으면 발행 기록을 서버 전용 원본에 적재하는 방안이 필요하다.

## 2026-12-06 작업 마감과 남은 일

오늘 반영: 보상 팝업 수량 흰 글씨·띠 높이, 로비 라운드 보상 상태·클릭 수령, 출석 미표시 수정(런타임 `attendanceRewards` 보존), 캐릭터 성장 서버 이관(`character_upgrade`, `economystate.characters` 캐릭터별 JSON 객체), 배포 스크립트 `function-deploy.mjs`, 컬럼 삭제 `db-table.mjs drop-column`. DEV `characters` 열 추가·`characterlevels` 삭제 후 3테이블 스키마 일치. DEV 펑션 배포(사용자 OTP, CLI는 실패로 떠도 반영되는 경우가 있어 기기에서 확인), DEV APK `Builds/Android/GaeGGUL-DevServerEconomy.apk` 빌드 완료.

결정: 결제 복구·환불은 Google Play 정책을 따른다. 캐릭터 데이터는 열을 늘리지 않고 캐릭터 객체의 필드로 확장한다([DB-SCHEMA.md](DB-SCHEMA.md) "JSON 열 확장 규칙").

남은 일:

- [ ] DEV 배포 반영 확인: 기기에서 출석 7일 보상 표시·수령, 캐릭터 강화(1레벨 시작, 재화 차감, 전투 반영, 잔액 부족 거절)
- [ ] 기기 확인: 보상 팝업 수량·띠, 로비 라운드 보상 색·클릭 수령·체크 표시, 패키지 결제 직후 품절 표시
- [ ] 패키지 구매 제한 테스트용 `packagecounts` → `{"legacyImported":1}` 초기화(콘솔, 사용자. `{}`로 두면 전환 전 기록이 다시 이관된다)
- [ ] 소비 묶음 전송 실기기 검증(상점 교환·일일 상점·스태미나 충전·출격, 거절 팝업과 재로딩)
- [x] 배포 스크립트가 실제로는 반영된 배포를 실패로 표시하던 문제: 원격 `status`의 `build` 비교로 판정(2026-12-15). CLI가 실패로 끝나는 원인 자체는 미확인
- [ ] 한도 초과로 거절된 DEV 테스트 결제(`verified` 잔존, "구매 복구" 버튼 표시) 정리
- [x] 경제 전환 이전 `DiamondPurchases`에만 있는 패키지 구매의 서버 이관(2026-12-15 결정·구현, DEV 배포됨)
- [ ] 미이관 경로: 광고 상점·광고 보상(서버 검증), 이벤트·퀘스트, 우편·쿠폰(`mail_disabled`), 업적·운영자 지급
- [ ] LIVE 전: `live_economystate.characters` 열 추가(`db-table.mjs add-columns --env LIVE --confirm-live`), LIVE `attendanceRewards` 값 확정, 배포 스크립트로 LIVE 배포
- [ ] LIVE 전: 기존 유저 데이터 이관 기준·검산·롤백, 구형 앱 차단, 실기기 동시성(두 기기 동시 차감, 응답 유실) 검증, 실결제 활성화 승인

## 2026-12-06 출석 미표시 원인과 캐릭터 성장 서버 이관

- 출석 팝업이 비어 있던 원인: 펑션 런타임 설정(`purchase-runtime.*.local.json`)에 `attendanceRewards`가 없어서 `economy_snapshot`이 보상을 내려주지 않았다(클라이언트는 "서버 출석 보상을 확인하는 중" 표시, 수령은 `attendance_not_configured`). `configure_google_purchase_function`이 설정 파일을 다섯 키로 덮어써 수동 키가 사라지는 문제도 고쳤다(기존 키 유지). DEV 설정에 출석 에셋 시험값 7일치를 넣었다. LIVE 설정은 운영 값 승인 전이라 비워 둔다.
- 캐릭터 성장은 위 표의 `character_upgrade`로 옮겼다. DEV `dev_economystate.characterlevels` 열(이후 `characters`로 대체, DB-SCHEMA.md 변경 이력)을 `db-table.mjs add-columns`로 추가하고 스키마 일치를 확인했다. LIVE는 열 추가 전이며, LIVE 펑션을 이 코드로 배포하기 전에 먼저 열을 추가해야 한다.

## 2026-12-05 패키지 한도 표시와 남은 일

- 서버 경제 빌드의 패키지 품절 표시는 `economy_snapshot`의 `packageCounts`를 읽는다. 이전에는 서버가 쓰지 않는 `PlayerData.DiamondPurchases`로 세어 계정당 1회·주간 패키지가 계속 구매 가능으로 보였다. 서버 한도는 원래 동작했다(한도 초과 결제는 `purchase_limit`으로 지급 거절).
- (12-06 폐지, 아래 참고) 표시는 서버 횟수와 결제 완료 직후 기기 임시 기록 중 큰 값을 쓴다. 새 패키지 결제 직전에는 서버 스냅샷을 다시 받아 서버 횟수로만 한도를 판정한다.
- 2026-12-06: 기기 임시 기록을 없앴다. 지급이 거절된 주문이나 주가 바뀐 뒤 복구된 지난주 주문이 품절로 보이던 문제 때문이다. 표시는 서버 `packageCounts`만 쓰며, 지급 성공 응답의 스냅샷으로 바로 갱신된다. 지급 대기 중에는 결제 대기 화면과 같은 상품 미확정 주문 차단(`HasPendingProduct`)이 추가 결제를 막는다.
- 상점 보상 팝업이 기본 보상을 두 번 표시하던 문제(첫 모험 패키지의 "다이아 500 추가")를 고쳤다. 실제 지급량은 다이아 500·정수 60·골드 20,000으로 정상이었다.

남은 일:

- [x] 패키지 한도 변경(임시 기록·결제 직전 서버 확인)의 독립 재검증 결과 반영 후 커밋(2026-12-06). 결제 직전 확인이 `RefreshAttendanceAsync`를 써서 런타임에 `attendanceRewards`가 없으면 모든 패키지 결제가 막히던 문제를 `RefreshSnapshotAsync`로 고쳤다. 재검증 Low: 임시 기록의 주 키는 처리 시점 기준이라 주가 바뀐 뒤 복구된 지난주 주문이 그 세션 동안 품절로 보일 수 있고, 지급이 거절된 주문의 임시 기록도 세션 끝까지 남는다.
- [ ] DEV APK 재빌드 후 기기 확인: 보상 팝업 속도와 띠가 펼쳐지는 동안 슬롯 표시, 패키지 결제 직후 품절 표시, 다른 기기 구매 뒤 결제 시도 차단
- [ ] 소비 묶음 전송 실기기 거래 검증(상점 교환·일일 상점·스태미나 충전·출격, 거절 팝업과 재로딩)
- [ ] 한도 초과로 거절된 기존 DEV 테스트 결제 정리: `verified`로 남아 "구매 복구" 버튼이 계속 보이고 Play가 3일 뒤 자동 환불한다
- [x] 경제 전환 이전 `DiamondPurchases`에만 있는 패키지 구매는 서버 `packagecounts`에 없어 재구매가 가능하다. 2026-12-15 이관 구현
- [ ] 주간 경계(KST 월요일 05시) 직전 결제는 표시와 서버 판정이 한 번 어긋날 수 있다. 서버는 영수증 구매 시각 기준

## DEV 콘솔 스키마

보호 경제는 [DB 스키마](DB-SCHEMA.md)에 정의한 서버 전용 테이블을 사용한다. `qa_status`는 기본 경제 테이블 3개를 조회하며 관리자 우편은 기능 활성화 후 `mail_list`로 확인한다. 콘솔에서 만드는 테이블·컬럼 이름은 펑션 모델의 `[Table]`·`[Column]` 소문자 이름과 같아야 한다.

모두 자유 테이블이며 클라이언트 읽기·쓰기를 전부 해제한다. PK는 문자열이고 자동 증가는 해제한다. `items`, `dailyshoppurchases`, `packagecounts`는 필드당 UTF-8 4,000바이트를 넘기지 않는다. 재시도는 원장 리비전 이상의 보호 상태를 읽는다. [뒤끝 DB 자료형 한도](https://docs.backnd.com/sdk-docs/database/data-modeling/)

콘솔 세팅용 전체 표(기본값·설명 포함)는 [DB 테이블 세팅](DB-SCHEMA.md)을 기준으로 한다. 콘솔 C# 모델 코드 보기(`[Column(..., NotNull = true)]`)로 아래 표와 대조한다. **Nullable ✅ = 콘솔에서 NOT NULL(필수) 체크 해제**. 표에 없는 컬럼은 두지 않는다.

뒤끝 DB는 NOT NULL 문자열 컬럼에 빈 문자열 `""`을 넣으면 `column '...' cannot be empty (NOT NULL constraint)`로 트랜잭션 전체를 거절한다. 기본값을 `""`로 둬도 같다. 처음에 값이 없는 컬럼은 반드시 Nullable로 만든다.

**`economystate`** — 계정별 지갑

| 컬럼 | 타입 | Nullable |
| --- | --- | --- |
| `owner` (PK) | string | ❌ |
| `revision` | int64 | ❌ |
| `diamond`, `gold`, `essence`, `stamina` | int32 | ❌ |
| `removeads` | bool | ❌ |
| `items` | json (콘솔 한도 12KB, 펑션은 `string`으로 써서 4,000바이트 제한) | ❌ |
| `dailyshoppurchases`, `packagecounts` | string (JSON, 항상 `{}` 이상) | ❌ |
| `attendancevisits`, `attendanceclaims` | int32 | ❌ |
| `dailyshopday`, `attendancevisitday`, `attendanceclaimday` | string | ✅ |

**`iap_purchase`** — Play 결제 1건당 1행

| 컬럼 | 타입 | Nullable |
| --- | --- | --- |
| `receipt_id` (PK) | string | ❌ |
| `owner`, `product_id`, `order_hash`, `verification_nonce` | string | ❌ |
| `purchase_state`, `store_state`, `grant_payload` | string | ❌ |
| `package_period`, `verified_at`, `granted_at`, `revoked_at` | string | ✅ |

**`economyoperation`** — 중복 방지 작업 원장

| 컬럼 | 타입 | Nullable |
| --- | --- | --- |
| `operation_key` (PK) | string | ❌ |
| `owner`, `action`, `inputhash`, `outcome`, `result`, `committedat` | string | ❌ |
| `revision` | int64 | ❌ |

2026-12-02 DEV 콘솔 대조: `economystate`의 Nullable 3개가 NOT NULL이어서 DEV 지갑 개설이 실패했다. 이전 설계의 `economystate` 컬럼 `daily_shop_day`, `migration_version`, `attendance_claims`, `daily_shop_purchases`, `attendance_visits`, `remove_ads`, `attendance_visit_day`, `attendance_claim_day`와 `economyoperation` 컬럼 `committed_at`, `input_hash`가 남아 있어 삭제 대상이다. `iap_purchase`는 일치했다(`verification_nonce`만 Nullable이며 펑션은 항상 값을 넣는다).

DEV 펑션은 커밋 실패 시 응답에 `dbError`(DB 거절 사유, 요청 내용 없음)를 붙이고, `qa_cas_probe`로 조건부 갱신이 0행일 때 트랜잭션 전체가 취소되는지 확인한다. LIVE에서는 둘 다 비활성이다.

- `iap_purchase.purchase_state`는 `reserved` → `verified` → `granted` → (환불) `revoked`, 또는 지급 전 환불이면 `reserved`/`verified` → `voided`다. `revoked`는 회수 커밋과 같은 트랜잭션에서만, `voided`는 재화 변화 없이 조건부로 쓴다. 지급 경로는 `reserved`·`verified`만 받는다. `reserved`와 `verified`는 펑션이 조건부로 쓰고, `granted`·`revoked`는 `economystate` 갱신·`economyoperation` 기록과 같은 트랜잭션에서만 쓴다. `store_state`는 예약 시 `pending`이며 Play 확정·환불 연동 전까지 다른 값을 쓰지 않는다.
- `grant_payload`는 예약 시점의 서버 카탈로그 지급액 `{"diamond":0,"gold":0,"essence":0,"removeAds":false}`이다. 지급 단계는 이 값을 다시 읽어 쓰며, 형식이 맞지 않으면 `review_required`로 멈춘다.
- 패키지 한도는 `economystate.packagecounts` JSON에 `{"package_first_adventure:account":1,"package_weekly_growth:2026-11-30":1}`처럼 기록한다. 주 시작은 KST 월요일 05시다. 패키지 지급 시 8주보다 오래된 주간 키를 정리하고 `account` 키는 유지한다. 한도 초과 결제는 `verified`로 남아 운영 검토 대상이 된다. 보존 기간보다 오래된 주간 기간의 결제는 한도를 다시 셀 수 없으므로 `review_required`로 멈춘다. `verified` 행의 재시도는 영수증을 다시 검증하지 않으므로, LIVE 전에 오래된 `verified` 행의 재검증 또는 만료 처리를 추가한다.
- DEV는 지정 테스트 계정의 첫 `economy_snapshot`에서 빈 지갑(`revision` 1)을 자동 개설한다. LIVE는 `live_disabled`로 막혀 있으며 자동 개설하지 않는다. DEV 지갑을 초기화할 때는 해당 `owner`의 `economystate` 행, `economyoperation` 행 전부(개설·출석 방문·수령 키 포함), `granted` 상태의 `iap_purchase` 행을 함께 지운다. 원장 행이 남으면 새 지갑보다 리비전이 높아 재생 시 계속 `retry`를 반환한다. 기존 잔액·보유권·과거 주문을 넣는 이관 경로는 아직 없다.
- 이전 Play 지급 이력은 `PlayerData.DiamondPurchases`와 대조하고, 행이 있는 주문은 `review_required`로 넘긴다. `ReceiptId`는 `GooglePlay:`와 토큰의 소문자 SHA-256 해시를 이어 붙인다. 과거 레거시 데이터의 검산 원본, 운영 이력 적재, 전체 신규 로그인용 `PlayerData` 행 자동 개설은 출시 전 작업이다. [뒤끝 DB 트랜잭션 작업 수 한도](https://docs.backnd.com/sdk-docs/database/transaction/)
- 트랜잭션의 조건부 갱신(`economystate`의 `revision` 비교, `iap_purchase`의 `purchase_state` 비교)이 0행에 적용되면 커밋 전체가 실패한다는 전제로 구현했다. DEV 배포 후 이 동작을 실제 DB에서 먼저 확인한다.
- 내부 테스트는 별도 DEV 프로젝트에 기존 로그인용 `PlayerData` 행이 있는 계정을 사용한다. 스키마 지정 테이블에는 문자열 `EconomySettingsSaveId`를 허용해야 한다.
- 실제 사용자 이관은 DEV에서 쓰기 동결 하에 검산한 승인 스냅샷, 단일 원자적 이관 기록 및 과거 주문 토큰 대조가 필요하다. DEV 롤백은 먼저 플래그와 테스트 함수를 닫고 보호 원장을 보존한다. 원장이 이미 있는 계정에 다시 초기 값을 넣지 않는다.
- DEV와 LIVE는 분리된 프로젝트·권한으로 관리한다. JWT JSON·Play RSA와 패키지, Play 라이선스 테스터 설정은 [Google Play 운영 가이드](GOOGLE-PLAY-IAP.md)를 따른다.

## 관리자 유닛 우편과 7일 출석 검증

- 관리자 우편의 현행 원본·런타임 설정·DEV 확인 절차는 위의 **2026-12-07 쿠폰·관리자 우편** 기록을 따른다.
- `attendanceRewards`는 승인한 보상의 순서대로 `{"currency":"Stamina","amount":10}` 같은 항목 일곱 개를 입력한다. 통화는 Stamina, Gold, Diamond를 지원한다. 기존 출석 에셋의 값은 시험값이며 운영 값은 원본 승인과 전수 대조 후 설정한다. 클라이언트는 서버가 반환한 일곱 보상의 표시와 다음 수령 순번을 사용한다.
- DEV 로컬 펑션 호스트에서 지정 계정의 뒤끝 기본 관리자 우편 목록은 HTTP 200이었다. 시험용 우편이 없어서 수령 후 목록·수령 상태 재조회는 실행하지 못했다. 원격 검사용 펑션 배포는 HTTP 403 `explicit deny`였고, 기존 보호 DB 읽기 준비 호출은 뒤끝 `Validation`을 반환했다. DEV 보호 테이블 스키마·ACL, 다중 기기, 재로그인과 원격 유실 시험은 이 환경에서 아직 검증되지 않았다. [관리자 우편 수령 API](https://docs.backnd.com/sdk-docs/backend/base/post/get-one/console-post/)

## 기존 계정 모의 이관

`node tools/backnd-mcp/migration/dry-run.mjs tools/backnd-mcp/migration/sample.json`은 JSON 검산 결과를 표준 출력으로 보낸다. 입력은 계정 명부, 승인 및 레거시 잔액·보유권, 검증된 Play 주문 및 레거시 수령 이력을 제공한다. 주문에는 원본 토큰이나 영수증 대신 기존 원장 규칙과 동일한 토큰·주문 해시를 사용한다.

모의 실행 기준은 독립 검산한 잔액·보유권 승인본과 Play 증빙 및 지급 원장을 대조한 주문본이다. 레거시 데이터는 대조 자료로 사용한다. 중복·누락·불일치·미해결 주문·환불이 발견된 계정은 전체를 보류하고 후보 행에서 제외한다. 귀속 계정을 해석할 수 없는 행이 있으면 배치를 보류한다. 계정 전부의 승인 원본, 원본 동결 시점, 보류 사유별 재대조와 승인 담당자를 실제 이관 전에 확정한다. 샘플은 3개 계정 중 1개의 시작 잔액과 과거 주문 후보를 내보내고, 나머지 2개 계정은 4개 지적으로 보류한다. 도구에는 서버 연결이나 적재 동작이 없다.

## 빌드와 DEV 연동

저장소 루트 기준이다. DEV 배포는 프로필 프로젝트·인증·사용자 승인 확인 후에만 실행한다. 업로드 절차와 2단계 인증 문제 해결은 [펑션 배포 방법](FUNCTION-DEPLOY.md)을 따른다.

```powershell
$backendCli = "$env:LOCALAPPDATA/AFI/Function/bin/backend.exe"
$functionProject = (Resolve-Path 'tools/backnd-mcp/GgdGooglePurchase').Path
node tools/backnd-mcp/run-tests.mjs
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

### 2026-12-02 DEV 적용 검증

- 출석에서 계정별 요청 ID를 행동과 입력에 연결한다. 정상 수령은 기존 자연키로 복구되며, 다른 기기의 요청 ID로 재시도해도 재지급되지 않는다. `economyoperation`의 `request_bound` 행은 입력 일치 확인용이다. 관리자 우편은 현재 비활성이다. 수령 원장과 지갑 갱신은 기존 조건부 트랜잭션으로 확정한다.
- DEV 동시 첫 스냅샷은 같은 개설 작업 키로 빈 지갑을 한 번만 만든다. 일일 상점은 조건부 트랜잭션을 보내기 직전에 서버 시각으로 KST 05시 경계를 다시 확인한다. 전송과 실제 DB 확정 사이에 날짜가 바뀌는 경우는 DEV에서 확인해야 한다.
- 상점은 직접 구매와 보류 구매 복구에서 견적 변경을 감지하면 적용 중인 두 차트를 다시 읽는다. 새 상품 조건은 상점에 표시하고 다시 선택할 때 구매를 요청한다.
- `ggd-dev`의 함수 조회에서 `GgdGooglePurchase` 등록을 확인했다. 기존 원격 함수의 `qa_status`는 HTTP 200과 `retry`를 반환했다. 이 결과로 현재 후보 버전이나 DB 스키마를 확인할 수 없다. 콘솔 조회는 로그인 필요 상태였고 배포 dry-run은 콘솔 세션 만료와 2단계 코드 미등록을 반환했다.

| 관문 | 확인 결과 |
| --- | --- |
| G0 로컬 기준 | 3테이블 전환 후 C# Google Play 52개와 경제 72개를 통과했다(이전 스키마 기준 43개·81개 12회 연속 통과). Node 25개와 DEV 함수 로컬 빌드·배포 dry-run을 통과했다. 오프라인 미인증 호출은 `account_required`를 반환했다. Unity Bee 참조로 Editor·일반 Android·보호 Android C# 컴파일을 확인했다. 모의 이관 두 실행 결과가 같았고 시작 잔액·주문 후보 각 1건, 보류 계정 2건, 지적 4건을 확인했다. |
| G1 DEV 환경·권한 | `PARTIAL` (2026-12-03). DEV DB를 `dev_` 접두어 3테이블로 재생성하고 [DB-SCHEMA.md](DB-SCHEMA.md)와 대조해 차이가 없다(`db-table.mjs status --env DEV`). 런타임 DB UUID와 콘솔 DB가 일치한다. `dev_` 빌드를 배포했고, 업로더는 504를 냈지만 반영됐다. `qa_status`는 `qa_ready`, `economy_snapshot`은 `ready`(지갑 revision 1 개설)를 반환했다. `qa_cas_probe`에서 오래된 리비전 조건이 `ConditionalCheckFailed`로 거래 전체를 취소했다(원장 미기록, 리비전 불변). 다른 계정·인증 없는 호출·구형 SDK 직접 쓰기의 거절은 아직 확인하지 않았다. |
| G2 기기 검증 | `PARTIAL` (2026-12-03). 업로드 키 서명 Development APK로 BootScene Google·게스트 첫 로그인과 재실행 자동 로그인을 기기에서 확인했다(뒤끝 콘솔 Google 해시키에 업로드 키 해시 등록). Function Auth Key는 모든 빌드에 포함한다. 서버 경제(`GGD_SERVER_ECONOMY`) 빌드의 기기 확인과 두 기기 중복 로그인은 남았다. DEV 계정 제한을 제거해 아무 계정으로나 확인할 수 있다(재배포 후). |
| G3 Play 주문 | `BLOCKED`. 라이선스 테스트 주문의 지급·복구·승인·소비·환불 결과가 필요하다. |
| G4 전환·비용 | `PARTIAL`. 기존 유저가 모두 테스트 계정이라 이관은 하지 않는다(2026-12-03 사용자 결정). 실사용 지연·DB 사용량 측정과 출시 승인이 남았다. |

### 이전 확인 결과

2026-11-30에 재실행한 결과다.

- `dotnet run --project tools/backnd-mcp/test/GooglePurchaseChecks.csproj`에서 Google Play 59개와 경제 73개가 통과했다. 보호 경제 모의 저장소에서 우편의 응답 유실과 경합, 출석 날짜 경계와 순환을 검증했다.
- `npm --prefix tools/backnd-mcp test` 25개와 뒤끝 CLI DEV 로컬 빌드가 통과했다. 모의 이관 샘플 두 실행의 SHA-256이 같았다.
- 현재 Unity 소스와 Bee 참조로 Editor와 보호 Android 심볼 조합을 C# 컴파일했다. Unity Pipeline 연결이 없어 PlayMode와 실제 Android 패키지 빌드는 실행하지 못했다.
- 독립 검토의 지적 5건을 수정했다. 수정분 독립 재검토 및 Node 경계·이관 8개가 통과했다.
- 실제 DEV 테이블 ACL·경합·계정 적재, 기기 로그인, Play 주문 및 환불은 미검증이다. 원격 DEV 검사용 펑션 배포가 거절됐고 LIVE 배포는 실행하지 않았다. `qa_ready`는 테이블 조회만 확인한다.

| 범위 | 상태 |
| --- | --- |
| T02–T04, T06, T12–T14, T16, T22–T24 일부 | 로컬 서명·파서와 저장소 모형으로 계정·수량·재시도·PK 충돌·경합·상한 검증. Play·뒤끝 실제 결과는 미실행. |
| T01, T05, T07–T11, T15, T21, T27–T28 통합 | 실제 기기, JWT, 뒤끝 테이블 및 ACL, 테스트 주문 필요. 운영 모드의 신규 Play 확정은 비활성. |
| T17–T20, T25 및 데이터 이관 | 관리자 유닛 우편·7일 출석과 모의 이관은 로컬 검증. 그 밖의 지급·소비 증빙, 실제 이관·운영 승인 및 검산이 남아 있다. |
| T26 | 보호 빌드 저장 필드 허용 목록을 로컬 정적 검사. 구형 앱과 SDK의 보호 저장소 접근은 DEV에서 확인해야 한다. |

1. **P0**. 보호 저장소 권한, 조건부 커밋 및 독립된 DEV·LIVE 프로젝트를 실제 서버에서 확인해야 한다. 기존 운영 빌드의 게임 정보는 본인 쓰기가 허용된다.
2. **P0**. 유료 재화 이관 기준과 구형 주문 원장 출처를 확정해야 한다. 로컬 과거 지급 기록만으로 주문을 확정하는 경로는 중지했다.
3. **P0**. 뒤끝 공식 응답에 테스트 여부, 현재 승인·소비 상태·수량이 노출되지 않는다. Play 격리와 환불 정책, 실기기 미확정 주문 및 승인 기한을 검증해야 한다.
4. **P0**. 7일 출석의 DEV 권한과 원자적 지급을 먼저 확인한다. 관리자 유닛 우편은 서버 우편 원본을 다시 추가한 뒤 확인한다. 이벤트·퀘스트, 광고 상점, 기존 우편·쿠폰, 강화·성장·강화재료, 출격, 전투 영구 정산과 운영자 조정은 서버 검증 근거와 연결이 필요하다.
5. **P1**. 가격 확인에 CDN 목록·콘텐츠 호출이 필요하다. 신규 교환은 인증·원장·상태 읽기와 2작업 트랜잭션을 실행한다. 호출 한도, 원장 보존 정책, 실제 데이터 크기와 응답 지연은 DEV에서 측정한다.
6. **P0**. Play LIVE 활성화 때 `qaPurchasesFromUtc`를 실결제 서버 경로를 켜는 시각으로 갱신한다(지급과 광고 제거 복구의 기준, 2026-12-17). Play LIVE 활성화 전 결제 시작 시 구매 자격, 서버 한도 표시, 승인·소비 복구 작업을 연결한다. **환불 회수는 LIVE 결제를 켜기 전 필수다(2026-12-20).** 2026-12-26부터 펑션이 Google 무효 구매 목록을 직접 대조한다(PRO 요금제·웹훅 불필요, [12-26 절](#2026-12-26-환불-회수를-google-무효-구매-목록으로-전환-dev-배포)). DEV 배포 뒤 실주문 환불로 검증한다. 이미 쓴 상품, 광고 제거, 기존 주문과 거절된 결제의 운영 환불은 정책 및 실제 콘솔 권한 검증이 필요하다.

## 2026-12-09 환불 회수

결정: 환불하면 지급분을 회수하고 잔액이 모자라면 마이너스로 둔다. 광고 제거와 패키지 지급분도 회수한다.

- 경로: 앱이 세션 첫 `economy_snapshot`에 `refundCheck: 1`을 붙이고, 출석 보상이 설정돼 있으면 서버가 그날 첫 방문 스냅샷에서도 확인한다(앱이 플래그를 빼도 하루 1회). 별도 호출 없이 스냅샷에 얹는다(뒤끝 요금 규칙 R2). 펑션이 `Backend.Refund.GetRefundList`(펑션 SDK 5.18.17, 앱 SDK 5.18.3에는 없음)를 50건씩 최대 20쪽 읽고, 확인 뒤 스냅샷을 다시 읽는다. 스냅샷을 아예 부르지 않는 변조 앱은 확인되지 않는다. **(2026-12-17 변경: 앱 플래그·출석 설정과 무관하게 서버가 계정·날짜마다 1회 연다. 아래 2026-12-17 절.)**
- 대상: `orderStatus`가 `REFUNDED`·`NOTIFICATION_SENT`이고, 검증 때 `AddDetail`로 남긴 `ggdReceipt`·`ggdOwner`(호출 계정 해시)·`ggdEnvironment`가 맞으며, `iap_purchase.order_hash`가 `orderID` 해시와 같은 행만. **(2026-12-17 변경: 유저가 자기 행을 완료·제외·기타로 바꿀 수 있어 `PURCHASED`를 뺀 모든 상태를 회수 대상으로 본다. 완료 표시는 `REFUNDED`·`NOTIFICATION_SENT` 행에만 보낸다.)**
- 처리: `granted`는 `google_refund` 계획(`grant_payload`만큼 음수, `Refund: true`, 광고 제거는 다른 지급 결제가 광고 제거를 주지 않을 때만 해제)을 공통 커밋한다. 작업 키는 `google_refund` + 영수증 ID라 목록이 반복돼도 한 번만 회수한다. `reserved`·`verified`는 `voided`. 끝나면 `UpdateRefundStatus(orderID, REFUND_COMPLETED)`. 표시 실패는 다음 로그인 때 다시 표시만 한다.
- 마이너스 잔액: `EconomyService.Apply`는 환불만 음수를 허용한다. 음수 잔액에서는 그 재화의 차감을 막고 지급은 받는다. 앱 `ApplyEconomySnapshot`은 음수를 표시한다.
- 패키지 구매 횟수(`packagecounts`)는 되돌리지 않는다. 회수 결과는 다음 스냅샷으로 반영된다.
- 검사: `test/RefundChecks.cs` 17건(형식이 다른 행, 지급과 겹친 환불 포함). DEV 실제 환불 주문으로 목록 형식·`orderID`와 주문 해시 일치·완료 표시는 아직 미검증.

## 2026-12-13 Play 영수증 형식 변경과 광고 제거 구매 복구

- 영수증: 2026-12 Play가 서명 JSON의 `products`를 객체 배열로 보내기 시작해 `invalid_purchase`가 났다. 객체 원소는 `productId` 일치·`quantity` 1(있을 때)만 받는다(커밋 4d159868). DEV 펑션은 `invalid_purchase:<검사>`로 거절 사유를 돌려준다. **LIVE 펑션은 아직 이전 판정이라 재배포가 필요하다.**
- 결정(사용자, "보통 게임 방식"): 광고 제거는 Play 계정 보유 상품으로 보고, 같은 Play 계정이 보유하면 지금 게임 계정에도 복구한다.
- 경로: 앱이 Play 구매 내역의 확정된 `remove_ads` 주문을 보면(지금 계정에 없을 때만) `restore_remove_ads`를 호출한다. 결제 시 Play `ITEM_ALREADY_OWNED`(`DuplicateTransaction`)도 같은 조회를 시작한다. 확정 거절된 영수증은 세션당 1회만 보낸다.
- 서버: 서명·패키지·상태·수량은 그대로 검사하고 영수증 계정 해시만 보지 않는다(`requireOwner: false`). 상품은 `remove_ads`만. `iap_purchase` 행이 `revoked`·`voided`면 `refunded`. 작업 키 `remove_ads_restore`+계정+영수증, 결과에 영수증 ID를 남기고 `UnlockRemoveAds`만 연다(재화·`iap_purchase` 변화 없음). 온라인 검증(`ValidateReceipt`)은 하지 않는다.
- 환불: 일일 환불 확인 때 완료 표시된 행까지 읽어, 이 계정이 복구에 쓴 영수증이 환불됐으면 `remove_ads_restore_refund`로 광고 제거를 회수한다. 다른 복구 영수증이나 광고 제거 지급 결제가 남아 있으면 유지(기록하지 않음). **(2026-12-17 정정: 환불 목록은 호출 유저 단위라 원구매 계정의 환불 행은 복구 계정 목록에 오지 않는다. 그래서 복구 영수증의 `iap_purchase` 행이 `revoked`·`voided`인지도 확인한다.)**
- 비용: 광고 제거가 있는 계정의 환불 확인 때만 `economyoperation`을 계정·작업으로 1회 읽는다(최대 100행, DEV 읽기량 미측정). 이 단계 실패는 결제 환불 회수를 막지 않는다.
- 수용한 위험: 같은 Play 계정의 게임 계정 여러 개가 광고 제거를 받는다. 복구 뒤 같은 계정에 지급된 광고 제거 결제가 환불되면 복구분과 관계없이 해제된다(드묾). 캡처한 영수증으로 다른 Play 계정에 재전송하는 경우와 `iap_purchase` 행이 없는 이관 전 구매의 환불은 막지 못한다(재화 아님). **(2026-12-17 변경: 구매 계정이 아니면 영수증당 3계정까지만 복구한다.)**
- 검사: `GooglePurchaseChecks` 61건(복구용 계정 검사 생략 포함), `RefundChecks` 22건(복구 계정 회수·유지). DEV 기기 복구·환불 회수는 미검증.
