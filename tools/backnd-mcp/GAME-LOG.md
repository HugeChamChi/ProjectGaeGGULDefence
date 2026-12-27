# 분석용 게임 로그

> 유지 원본. 2026-12-27 소프트런칭 지표용으로 도입. 로그 종류를 더하거나 키를 바꿀 때 이 표를 먼저 고친다. `node tools/backnd-mcp/run-tests.mjs --only node:game-log`가 코드의 `GameLog.Send`와 이 표를 대조한다.

## 무엇을 어디서 보나

| 지표 | 보는 곳 |
|---|---|
| DAU·MAU, 신규 가입, 가입일별 리텐션, 매출·결제 유저 수·ARPPU·ARPDAU | 뒤끝 콘솔 대시보드(로그 불필요) |
| 튜토리얼 단계별 이탈 | 콘솔 로그 관리 → 퍼널 분석: `LIVE_tutorial_step`, 열 `step` |
| 막히는 라운드·편성·선택지, 강제 종료 | 콘솔 로그 관리에서 `LIVE_battle_start`·`LIVE_battle_end` CSV를 받아 `run`으로 묶는다. start만 있고 end가 없는 run = 전투 중 앱이 강제 종료됨(설정의 로비로·다시하기, 세션 교체는 result=quit) |
| 광고 노출 실패·시청 포기 | `LIVE_ad_show` |
| 결제 직전 이탈·실패 원인 | `LIVE_iap_flow` (성공 매출은 대시보드) |
| 앱이 복구 절차를 탄 횟수 | `LIVE_client_error` |
| 크래시·ANR | Play Console Android vitals |

## 보내는 방법

- `GameLog.Send(종류, Param)` 한 곳(`Assets/WorkSpace/HSD/Scripts/CoreSystem/GameLog.cs`). `Backend.GameLog.InsertLogV2`를 한 번만 부르고 실패하면 버린다. 로그인 전에는 보내지 않는다.
- 종류 이름 앞에 차트와 같은 `DEV_`/`LIVE_`가 붙는다(`ChartEnvironment.Prefix`): 에디터·개발·내부 테스트 빌드는 `DEV_`. 한 뒤끝 프로젝트라 섞이지 않게 나눈다.
- 보관 60일(`GameLog.ExpirationDays`). 뒤끝은 종류별 **첫 로그**의 값으로 고정하고 바꿀 수 없다. 바꾸려면 종류 이름을 바꾼다. 콘솔은 3개월 넘은 로그를 보여 주지 않는다.
- 모든 로그에 `app_ver`(Application.version)가 붙는다.
- 묶어서 보내지 않는다: 뒤끝은 호출 1건마다 과금되어 묶어도 요금이 같고, 한 줄에 여러 이벤트를 넣으면 퍼널·CSV가 깨진다. 대신 전투처럼 이벤트가 많은 곳은 끝날 때 한 줄로 요약한다.
- 키는 종류마다 고정한다. 키 묶음이 바뀌면 뒤끝이 새 스키마를 만들고, CSV는 최근 키 묶음만 내려받는다. 값이 없어도 키는 빈 문자열로 보낸다.
- 요금(2026-12-27 요금표): 월 5만 건 무료, 이후 건당 $0.0000167. FREE 요금제는 다 쓰면 그 달은 로그 기능이 멈춘다. 대략 DAU 1,000 × 하루 10건 = 월 30만 건 ≈ $4.

## 로그 종류

| 종류 | 보내는 때 | 키 | 보내는 곳 |
|---|---|---|---|
| `tutorial_step` | 튜토리얼 시작(step 0)과 단계마다 끝날 때 | `step`(int, 1부터 단계 순서), `lesson`(단계 에셋 이름, 시작은 start) | IngameTutorialDirector.RunAsync |
| `battle_start` | 정식 전투(NORMAL·HARD) 시작 확정 | `run`(출격 예약 ID), `mode`(NORMAL/HARD), `deck`(PartyDataSO.DeckId), `chief`(ChieftainId) | GameManager.StartGameAsync |
| `battle_end` | 승리·패배(시간 초과)·실행 오류·끝나기 전에 씬을 떠남 | `run`, `mode`, `result`(win/lose/fault/quit), `round`, `sec`(생존 초), `boss_kills`, `picks`(레벨업 선택 chooseId를 고른 순서대로 쉼표로) | GameManager.SendBattleEnd |
| `ad_show` | 보상형 광고 시도 한 번 | `placement`(shop_daily/battle_bonus), `result`(rewarded/closed/failed/no_ad/canceled/error) | ShopAds.ShowAsync |
| `iap_flow` | 결제창 열기·결제 실패·서버 지급 실패·지급 완료 | `product`, `step`(start/fail/grant_fail/granted), `reason`(fail은 Unity IAP 실패 사유, grant_fail은 서버 답) | IAPManager |
| `client_error` | 복구 절차 진입 | `code`(economy_reboot/spend_reload/tutorial_failed/tutorial_finish_failed), `detail` | AppStartupPresenter, IngameTutorialDirector |

`client_error`의 `detail`: economy_reboot은 다시 받은 뒤에도 막혔으면 `stuck`, 풀렸으면 `recovered`. spend_reload는 같은 계정에서 처음이면 `first`, 다시면 `again`. tutorial_failed는 단계번호:예외이름, tutorial_finish_failed는 예외 이름.

`ad_show`의 closed는 보상 없이 닫음(표시 제한 180초 초과 포함), failed는 광고 표시 실패, no_ad는 받은 광고 없음, canceled는 화면을 떠나 취소, error는 그 밖의 예외. `iap_flow`의 grant_fail·granted는 스토어가 미확정 주문을 넘길 때 남는다: 결제 직후, 그리고 앱을 다시 켠 세션에서 남아 있던 주문을 처음 받을 때(이때는 start가 없다). 45초마다 도는 복구 재시도는 남기지 않는다. 거래 ID는 남기지 않으므로 같은 주문의 granted가 세션마다 한 번씩 겹칠 수 있다. 매출 집계는 대시보드를 쓴다. grant_fail의 reason은 서버 답(LastGrantStatus), 지급됐지만 그사이 계정이 바뀌었으면 account_changed.

키 칸에는 키 이름만 백틱으로 쓴다. `node:game-log`가 코드의 키 묶음과 이 칸을 대조한다.

재화 지급·차감 기록은 서버 펑션 원장에 있으므로 클라이언트 로그로 중복하지 않는다(클라이언트 로그는 조작될 수 있다).
