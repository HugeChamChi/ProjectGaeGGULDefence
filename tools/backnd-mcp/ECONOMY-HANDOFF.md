# 출시 경제 작업 인수인계

2026-11-29 기준. `Develop`의 기준 커밋은 `162e2b49`이며 이번 경제 구현은 그 위의 미커밋 작업이다. 다음 세션에서 “출시 경제 작업 이어서”라고 하면 이 문서를 먼저 읽는다.

**출시 설계 방향은 서버 권한화로 유지한다. 실행 상태는 `LIVE_BLOCKED`다.** 보호할 재화·아이템은 뒤끝의 서버 전용 DB가 원본이고, `PlayerData`는 기존 화면과의 호환에 사용한다. 영구 지급·차감은 인증된 행동 핸들러와 공통 `EconomyService`를 통해 처리한다. 전투 중 임시 재화와 아이템은 클라이언트에서 처리한다. DEV와 LIVE에 실제 배포하지 않았고 운영 데이터를 변경하지 않았다.

## 이어볼 파일

| 파일 | 역할 |
| --- | --- |
| [출시 경제 구현 기록](ECONOMY-RELEASE.md) | 지급 경로별 진행 상태, DEV DB 스키마와 권한, CLI, QA, 롤백 |
| [Google Play 결제 운영 가이드](GOOGLE-PLAY-IAP.md) | 공식 API 비교, 콘솔 인증 설정, 영수증 검증과 미확정 주문 복구 |
| [EconomyService.cs](GgdGooglePurchase/EconomyService.cs) | 보호 상태, 리비전 조건부 커밋, 멱등 원장 |
| [Function.cs](GgdGooglePurchase/Function.cs) · [ShopExchange.cs](GgdGooglePurchase/ShopExchange.cs) | 인증된 DEV 함수 진입점, 결제 QA, 고정 교환 및 일일 구매 |
| [EconomyGateway.cs](../../Assets/WorkSpace/USW/Scripts/OutGame/EconomyGateway.cs) · [BackendGameData.cs](../../Assets/WorkSpace/USW/Scripts/OutGame/BackendGameData.cs) | Unity 요청 재시도와 스냅샷, 비경제 저장 허용 목록 |

사용자 원본 명세는 이 PC의 `C:\Users\Administrator\Downloads\GGD_Economy_Release_Implementation.md`에 있다. 재개 시 `git status --short`를 먼저 확인한다. 경제 변경 외에 기존 씬 삭제와 Android 설정·생성 파일 변경 등이 섞여 있었다.

## 완료된 구현과 검증

- `GgdGooglePurchase`는 Google Play 서명으로 토큰·SKU·계정을 결합하고 뒤끝 공식 영수증 검증을 실행한다. `UsedReceipt` 복구는 서버가 미리 저장한 최초 검증 정보와 일치할 때만 진행한다. QA 지급 결과로 Play 주문을 확정하지 않는다.
- `buy_exchange`와 `buy_daily`는 서버 차트에서 가격·수량을 확인한다. 차감, 지급, 구매 횟수와 작업 기록은 함께 커밋된다. 최종 거절도 같은 작업 키로 기록한다. 검증한 결제의 일시적 잔액 상한은 해소 후 같은 토큰으로 복구할 수 있다.
- 보호 모드는 `GGD_SERVER_ECONOMY`와 `INTERNAL_TEST_BUILD`가 적용된 Android 내부 빌드다. 설정 저장용 `EconomySettingsSaveId`와 재시도 기록을 구형 경제 저장에서 분리했다. 일반 결제 시작과 운영용 지급·확정은 닫혀 있다.
- 11월 29일 로컬 결과는 Google Play 검사 **43개**, 경제 검사 **31개**, Node 검사 **20개** 통과다. 독립 검토와 수정분 재검증을 완료했다. Unity Editor 및 내부 Android 심볼 조합의 C# 컴파일, 뒤끝 CLI 빌드와 DEV 배포 dry-run도 통과했다. PlayMode, 서명 Android 빌드, 실제 뒤끝 DB 권한·경합, Play 테스트 주문은 미실행이다.

## 재개 순서

1. 변경 범위와 로컬 기준을 다시 확인한다. 아래 검사를 실행하고 결과가 달라졌으면 원인을 먼저 확인한다. 함수와 테스트 프로젝트의 빌드는 같은 빌드 산출물을 사용할 수 있으므로 순서대로 실행한다.

   ```powershell
   git status --short
   dotnet run --project tools/backnd-mcp/test/GooglePurchaseChecks.csproj
   npm --prefix tools/backnd-mcp test
   ```

2. **먼저 DEV에서 권한과 트랜잭션을 검증한다.** 11월 30일 `GaeGGULDefence`를 DEV 테스트 대상으로 지정했고, `ggd-dev`의 인증·테스트 로그인과 로컬 런타임 설정을 확인했다. `GgdGooglePurchase` 배포는 뒤끝 배포 API의 `403 explicit deny`로 거절됐으며 서버 함수 목록은 비어 있었다. 배포 접근 문제를 확인하고 보호 테이블과 클라이언트 읽기·쓰기 차단을 설정한다. 실제 명령과 테이블은 [DEV 연동 절차](ECONOMY-RELEASE.md#빌드와-dev-연동)를 사용한다.
3. **실기기에서 결제와 저장 복구를 검증한다.** 동일 토큰·요청 ID 반복, 두 기기 동시 차감, 권한 우회, 검증 직후 종료, 커밋 응답 유실, Play 미확정 주문을 검사한다. 테스트 주문은 지정 계정과 Play 라이선스 테스터로 격리한다. 일반 구매 버튼은 QA 주문 생성용으로 열려 있지 않다.
4. **남은 획득·소비 경로를 이관한다.** 출석·이벤트·퀘스트, 광고, 우편·쿠폰, 강화·성장·스태미나, 전투 영구 정산, 운영자 조정은 보호 빌드에서 차단돼 있다. 각 경로의 서버 검증 근거와 자연키, 복구 계약이 확보되면 공통 커밋에 연결한다.
5. **데이터 이관과 출시를 별도로 승인한다.** 기존 잔액·아이템·주문 중 신뢰할 원본, 구형 앱 차단, 이관·검산·롤백, 환불과 미지급 처리 정책을 확정한다. LIVE 배포와 실결제 활성화에는 별도 승인이 필요하다.

## 우선 확인할 위험

| 우선순위 | 내용 |
| --- | --- |
| P0 | 기존 게임 정보의 `Where`는 행 선택 조건이다. 보호 재화 쓰기를 기존 `PlayerData`로 되돌리면 지연 저장이 지급을 덮을 수 있다. 보호 DB의 실행 시점 조건과 권한을 DEV에서 검증한다. |
| P0 | 뒤끝 공식 응답은 테스트 여부·구매 수량·현재 승인 및 소비 상태를 공개하지 않는다. 공식 검증 응답과 서명된 영수증 검사를 결합하고, 테스트 환경 격리·Play 승인 기한·환불 복구는 실제 주문으로 확인한다. |
| P0 | 구형 앱이 쓸 수 있는 잔액과 지급 이력은 그대로 신뢰할 수 없다. 운영 이관 원본 및 과거 미확정 주문 처리 기준을 승인받는다. |
| P1 | 실제 차트·DB 지연, 요청 한도, 원장 보존 정책과 비용은 DEV에서 측정해야 한다. |
