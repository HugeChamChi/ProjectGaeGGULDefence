# 뒤끝 Database 테이블 세팅 (보호 경제)

뒤끝 콘솔 → 데이터베이스 → 테이블 에디터에서 아래 4개 테이블을 만든다. 이름은 **소문자 그대로** 입력한다. 표에 없는 컬럼은 만들지 않는다.

**DEV/LIVE 분리**: 뒤끝 DB는 프로젝트당 하나라 콘솔 테이블 이름에 환경 접두어를 붙인다. 아래 표의 이름은 접두어를 뺀 기본 이름이다. DEV는 `dev_economystate`, LIVE는 `live_economystate` 식이다. 펑션은 같은 코드를 쓰며, `GgdGooglePurchase/DbTables.cs`가 빌드 전처리로 접두어를 고른다. `GGD_PURCHASE_ENVIRONMENT=LIVE`로 빌드하면 `GGD_LIVE`가 정의되어 `live_`를 쓰고, 그 외 빌드(DEV·로컬·테스트)는 `dev_`를 쓴다.

자동 생성: `node Tools/backnd-mcp/db-table.mjs create --env DEV`(LIVE는 `--env LIVE --confirm-live`, MCP `create_db_tables`)가 이 표를 읽어 없는 테이블을 만들고 대조한다. `status`는 콘솔과 이 표의 차이만 본다. 이 표에 없는 컬럼은 `drop-column --table <표> --column <이름>`으로 지운다(값이 든 행이 있으면 거절, LIVE는 `--confirm-live`). 표 형식(`## N. 이름` 제목, 🔑, ✅/❌, `—`)을 바꾸면 `db-schema.mjs` 파서도 맞춘다.

## 공통 설정 (4개 테이블 모두)

| 항목 | 값 |
| --- | --- |
| 테이블 유형 | 자유 테이블 (FlexibleTable) |
| 클라이언트 접근 | 해제 (`ClientAccess = false`) |
| 클라이언트 읽기 권한 | 없음 |
| 클라이언트 쓰기 권한 | 없음 |
| PK | 문자열, 자동 증가 해제 |

## 컬럼 표 읽는 법

- **Nullable ✅** = null 허용. **Nullable ❌** = 필수 값(NOT NULL).
- **기본값 `—`** = 기본값을 비워 둔다.
- Nullable ❌ 문자열 컬럼에 기본값 `""`을 넣지 않는다. 뒤끝 DB는 NOT NULL 컬럼의 빈 문자열을 `cannot be empty (NOT NULL constraint)`로 거절하고 트랜잭션 전체를 실패시킨다.
- 펑션은 행을 넣을 때 모든 컬럼에 값을 채운다. 기본값은 안전장치일 뿐이다.

---

## 1. `economystate` — 계정별 지갑 (20개 컬럼)

| # | 컬럼 | 타입 | Nullable | 기본값 | 설명 |
| --- | --- | --- | --- | --- | --- |
| 1 | `owner` 🔑 | string | ❌ | — | 뒤끝 유저 inDate (PK) |
| 2 | `revision` | int64 | ❌ | `0` | 지갑 버전. 커밋마다 1 증가 |
| 3 | `diamond` | int32 | ❌ | `0` | 다이아 |
| 4 | `gold` | int32 | ❌ | `0` | 골드 |
| 5 | `essence` | int32 | ❌ | `0` | 정수 |
| 6 | `stamina` | int32 | ❌ | `0` | 스태미나 |
| 7 | `removeads` | bool | ❌ | `false` | 광고 제거 권한 |
| 8 | `items` | **json** | ❌ | — | 보유권 `{"unit:42":1,"chief:3":1}`. 콘솔 json 열 한도는 12KB지만 펑션 모델은 `string`(뒤끝 문자열 최대 4KB)으로 쓰므로 `StringColumnByteLimit` 4,000바이트를 넘으면 `inventory_limit`로 거절 |
| 9 | `dailyshoppurchases` | string | ❌ | `{}` | 오늘 일일상점 구매 수 `{"61":1}` |
| 10 | `packagecounts` | string | ❌ | `{}` | 패키지 한도 `{"package_first_adventure:account":1}`. `legacyImported`는 전환 전 구매 이관 완료 표시(상품 키 아님) |
| 11 | `attendancevisits` | int32 | ❌ | `0` | 누적 방문 일수 |
| 12 | `attendanceclaims` | int32 | ❌ | `0` | 누적 출석 수령 횟수 |
| 13 | `dailyshopday` | string | ✅ | — | 일일상점 기준 날짜 `2026-12-02` |
| 14 | `attendancevisitday` | string | ✅ | — | 마지막 방문 날짜 |
| 15 | `attendanceclaimday` | string | ✅ | — | 마지막 출석 수령 날짜 |
| 16 | `upgrades` | string | ✅ | — | 영구 강화 레벨 `{"BASIC":{"1-1":3}}`. `$batch`는 마지막 확정 묶음 ID(트리 아님). 펑션은 항상 `{}` 이상을 쓴다 |
| 17 | `staminaat` | int64 | ❌ | `0` | 스태미나 회복 기준 서버 시각(Unix 초). `0`은 첫 출격 전이며 첫 출격 때 최대치로 채운다 |
| 18 | `characters` | string | ✅ | — | 캐릭터별 성장 상태 `{"unit:1000":{"level":3},"chief:0":{"level":2}}`. 없는 캐릭터·필드는 기본값(레벨 1). 펑션은 항상 `{}` 이상을 쓴다. 확장 규칙은 아래 참고 |
| 19 | `accountprogress` | string | ✅ | — | 계정 진행 `{"level":3,"exp":120,"bestRoundNormal":25}`. `battle_settle`이 계정 EXP·레벨과 서버 검증 NORMAL 최고 라운드를 같은 커밋에 쓰고 `round_reward_claim`이 최고 라운드로 수령을 판정한다. 없는 필드는 기본값(레벨 1, EXP 0, 기록 0). 펑션은 항상 `{}` 이상을 쓴다. JSON 열 확장 규칙을 따른다 |
| 20 | `missionprogress` | string | ✅ | — | 미션 진행 `{"ev1/att3/Event":{"progress":2,"visit":"2026-12-08"},"/daily_battle/2026-12-08":{"progress":1}}`. 키는 `이벤트/미션/기간`(일간 날짜·주간 월요일·`Event`). 서버 방문과 최초 커밋된 `battle_settle`이 쓰고 `mission_claim`이 판정한다. 수령 여부는 원장 자연키. 쓸 때 정의가 사라졌거나 수령 기간이 끝난 이벤트, 직전 기간보다 오래된 일·주간 항목을 지운다. 4,000바이트를 넘으면 진행만 건너뛴다. 펑션은 항상 `{}` 이상을 쓴다 |

## 2. `iap_purchase` — Play 결제 1건당 1행 (12개 컬럼)

| # | 컬럼 | 타입 | Nullable | 기본값 | 설명 |
| --- | --- | --- | --- | --- | --- |
| 1 | `receipt_id` 🔑 | string | ❌ | — | `GooglePlay:` + 구매 토큰 SHA-256 (PK) |
| 2 | `owner` | string | ❌ | — | 뒤끝 유저 inDate |
| 3 | `product_id` | string | ❌ | — | Play 상품 ID |
| 4 | `order_hash` | string | ❌ | — | 주문 ID SHA-256 |
| 5 | `verification_nonce` | string | ❌ | — | 영수증 검증 대조용 서버 난수 |
| 6 | `purchase_state` | string | ❌ | — | `reserved` → `verified` → `granted` (`revoked`) |
| 7 | `store_state` | string | ❌ | — | 예약 시 `pending` |
| 8 | `grant_payload` | string | ❌ | — | 지급액 `{"diamond":100,"gold":0,"essence":0,"removeAds":false}` |
| 9 | `package_period` | string | ✅ | — | 패키지 기간 `account` 또는 주 시작 월요일. 일반 상품은 비움 |
| 10 | `verified_at` | string | ✅ | — | 검증 시각 |
| 11 | `granted_at` | string | ✅ | — | 지급 시각 |
| 12 | `revoked_at` | string | ✅ | — | 환불 회수 시각 |

## 3. `economyoperation` — 중복 방지 작업 원장 (9개 컬럼)

| # | 컬럼 | 타입 | Nullable | 기본값 | 설명 |
| --- | --- | --- | --- | --- | --- |
| 1 | `operation_key` 🔑 | string | ❌ | — | 작업 고유 키 (PK) |
| 2 | `owner` | string | ❌ | — | 뒤끝 유저 inDate |
| 3 | `action` | string | ❌ | — | 행동 종류 (`shop_exchange`, `google_purchase` 등) |
| 4 | `inputhash` | string | ❌ | — | 요청 입력 해시 |
| 5 | `outcome` | string | ❌ | — | `committed` 또는 거절 사유 |
| 6 | `result` | string | ❌ | `{}` | 당시 결과 JSON. 우편·쿠폰은 지급한 재화와 유닛 첨부를 기록 |
| 7 | `committedat` | string | ❌ | — | 기록 시각 (UTC ISO-8601) |
| 8 | `revision` | int64 | ❌ | `0` | 커밋 직후 지갑 버전 |
| 9 | `expiresat` | int64 | ❌ | `0` | 지워도 되는 UTC Unix 초. `0`은 영구. 날짜 표시 행(`refund_check`·`attendance_visit`·`mission_visit`)은 그날 종료 7일 뒤, v2 요청 ID(`v2.<영업일>.<hex>`)가 남기는 행은 발급 영업일 시작 + 31일(2026-12-26 2단계). 수령 자연키·결제·v1 요청 행은 `0` |

예약 owner `system:google_void_sync`: 환경별 Google 환불 대조 진행 행 하나(action `google_void_sync`, 영구). 지갑이 없고 재화를 바꾸지 않는다. `result`에 진행 위치를 담고 `revision`은 이 행의 조건부 갱신 버전이다(2026-12-26).

## 4. `adminmail` — 지정 계정 관리자 우편 원본 (7개 컬럼)

| # | 컬럼 | 타입 | Nullable | 기본값 | 설명 |
| --- | --- | --- | --- | --- | --- |
| 1 | `postid` 🔑 | string | ❌ | — | 우편별 고유 소문자 GUID 32자리(N 형식, PK) |
| 2 | `owner` | string | ❌ | — | 수신 계정의 뒤끝 inDate |
| 3 | `sentat` | int64 | ❌ | — | 발송 시각(Unix 초) |
| 4 | `expiresat` | int64 | ❌ | — | 만료 시각(Unix 초) |
| 5 | `title` | string | ❌ | — | 제목 |
| 6 | `content` | string | ✅ | — | 본문 |
| 7 | `rewards` | string | ❌ | — | 첨부 JSON 배열. 예 `[{"itemId":"Gold","amount":100},{"itemId":"unit:1000","amount":1}]` |

발송을 승인한 운영 주체만 환경에 맞는 테이블에 행을 넣고, 발송 후 원본과 ID를 고정한다. 수령 상태는 `economyoperation`에서 읽는다. 빈 첨부나 지원하지 않는 항목이 포함된 우편은 수령 불가로 표시된다. 발행과 수령 검증 절차는 [쿠폰·관리자 우편](ECONOMY-RELEASE.md#2026-12-07-쿠폰관리자-우편)을 따른다.

---

## 세팅 후 확인

1. 각 테이블의 **C# 코드 보기**에서 컬럼 수(20 / 12 / 8 / 7), 이름, 타입, `NotNull` 여부가 위 표와 같은지 본다.
2. [배포 방법](FUNCTION-DEPLOY.md)의 배포 확인 명령으로 `qa_status`가 `qa_ready`인지 본다.
3. `economy_snapshot`이 `ready`를 반환하면 지갑 개설까지 통과한 것이다. 실패하면 응답의 `dbError`에 거절된 컬럼 이름이 나온다(DEV 전용).

## JSON 열 확장 규칙

`characters`처럼 키별 객체를 담는 JSON 열은 열을 늘리지 않고 필드를 더해 확장한다.

- 필드 추가: 읽는 쪽(펑션·클라이언트)은 없는 필드를 기본값으로 본다. 기존 행을 고치는 이관이 필요 없다.
- 쓰는 쪽은 자기가 바꾸는 필드만 바꾸고 모르는 필드는 그대로 둔다(구버전 펑션이 새 필드를 지우지 않게).
- 필드 의미를 바꾸거나 지울 때만 새 이름의 필드를 쓰고, 읽기 시 옛 필드를 변환한다. 같은 이름의 의미를 바꾸지 않는다.
- 문자열 열 한도(`StringColumnByteLimit`)를 넘으면 커밋을 거절한다. 캐릭터 수·필드가 크게 늘면 그때 테이블 분리를 검토한다.

## 변경 이력

- 2026-12-08: `economystate.missionprogress` 추가(이벤트 미션·퀘스트 `mission_status`·`mission_claim`). 기존 행이 있는 테이블에 붙이므로 null 허용으로 만든다. **열을 먼저 추가한 뒤 펑션을 배포한다**(열 없이 배포하면 모든 커밋이 실패).

- 2026-12-07: `adminmail` 추가(지정 계정에 발행한 관리자 우편 원본). 쿠폰과 관리자 우편은 공통 수령 원장을 사용한다.

- 2026-12-07: `economystate.accountprogress` 추가(계정 EXP 서버 정산·라운드 도달 보상). 기존 행이 있는 테이블에 붙이므로 null 허용으로 만든다. **열을 먼저 추가한 뒤 펑션을 배포한다**(열 없이 배포하면 모든 커밋이 실패).

- 2026-12-06: 같은 날 추가했던 `characterlevels`(캐릭터→레벨 숫자)를 데이터가 쌓이기 전에 `characters`(캐릭터→객체)로 바꿨다. 레벨 외 성장 필드를 열 추가·이관 없이 더하기 위해서다. DEV 콘솔의 `characterlevels` 열은 `drop-column`으로 삭제했다(값 없음, 스키마 일치 확인).

- 2026-12-06: `economystate.characterlevels` 추가(위에서 `characters`로 대체)(캐릭터 강화 `character_upgrade`). 기존 행이 있는 테이블에 붙이므로 null 허용으로 만든다. **열을 먼저 추가한 뒤 펑션을 배포한다**(열 없이 배포하면 모든 커밋이 실패).
- 2026-12-03: `economystate.upgrades` 추가(영구 강화 묶음 확정 `upgrade_batch`). 기존 행이 있는 테이블에 붙이므로 null 허용으로 만든다.
- 2026-12-02: 3테이블 구조 확정. `items`를 json(12KB)으로 변경(출시 후 보유 항목 증가 대비). 날짜 3개와 결제 시각 4개를 null 허용으로 지정. 이전 설계의 snake_case 컬럼(`daily_shop_day`, `remove_ads`, `committed_at`, `input_hash` 등)은 사용하지 않는다.
