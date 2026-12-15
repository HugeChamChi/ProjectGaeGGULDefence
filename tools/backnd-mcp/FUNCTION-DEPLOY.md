# 뒤끝펑션 `GgdGooglePurchase` DEV 배포 방법

DEV(`ggd-dev`) 기준이다. LIVE는 아래 [LIVE](#live-ggdgooglepurchaselive) 절을 따른다.

## 준비물

- 뒤끝 CLI: `%LOCALAPPDATA%/AFI/Function/bin/backend.exe`
- 프로필 `ggd-dev` (`backend.exe config --profile ggd-dev`로 한 번 설정)
- 로컬 런타임 설정 `GgdGooglePurchase/purchase-runtime.DEV.local.json` (Git 제외). 없으면 관리 MCP `configure_google_purchase_function`으로 만든다.
- 브라우저 콘솔 로그인 계정과 **같은 계정**의 2단계 인증(OTP) 앱

## 한 번에 배포 (권장)

저장소 루트의 터미널에서 실행한다. 로컬 검사 → 런타임 설정(`attendanceRewards` 7개 포함) 확인 → DB 스키마 대조(콘솔 세션이 만료됐으면 로그인 창을 띄우고, DEV는 md에만 있는 열을 자동 추가) → 빌드 → 배포 계획 → CLI 콘솔 세션 확인(로그인은 1시간 유효. 만료·없음이면 기본 브라우저 로그인 후 재확인, 실패·시간 초과 시 Enter로 재시도) → OTP 입력(화면에 표시 안 됨) → 업로드 순서로 진행한다.

```powershell
node tools/backnd-mcp/function-deploy.mjs --env DEV
node tools/backnd-mcp/function-deploy.mjs --env LIVE --confirm-live
```

`--skip-checks`는 로컬 검사를 생략한다. 출석을 의도적으로 끈 채 배포할 때만 `--allow-no-attendance`를 붙인다. 아래 절차는 단계별 수동 배포다.

## 1. 검사와 빌드

저장소 루트에서 실행한다.

```powershell
node tools/backnd-mcp/run-tests.mjs --only cs:,node:   # 펑션·도구 단위 테스트, 결과 outputs/backend-tests/latest/summary.md
node --input-type=module -e "import {functionBuild} from './tools/backnd-mcp/functions.mjs'; console.log(await functionBuild('DEV'))"
```

결과물은 `tools/backnd-mcp/GgdGooglePurchase/.backend/publish.zip`이다. ZIP 안에는 `BackendFunction.dll`, `deps.json`, `runtimeconfig.json`과 `backend-sdk.json`에 해시로 고정된 SDK DLL 6개(`Backend`, `LitJson`, `Newtonsoft.Json`, `Amazon.Lambda.*` 3개)만 들어가야 한다. NuGet 패키지를 추가하지 않는다.

```powershell
tar -tf tools/backnd-mcp/GgdGooglePurchase/.backend/publish.zip
```

## 2. 콘솔 로그인 확인

```powershell
cd tools/backnd-mcp/GgdGooglePurchase
$backend = "$env:LOCALAPPDATA/AFI/Function/bin/backend.exe"
& $backend deploy GgdGooglePurchase .backend/publish.zip --project . --profile ggd-dev --dry-run --non-interactive
```

`consoleSession`이 `expired`면 `& $backend login --profile ggd-dev`로 브라우저 로그인한다.

## 3. 업로드 (대화형 권장)

**별도 PowerShell 창**에서 실행한다. 승인 후 업로드 직전에 OTP를 묻기 때문에 코드를 본 뒤 바로 전송된다.

```powershell
& $backend deploy GgdGooglePurchase .backend/publish.zip --project . --profile ggd-dev
```

1. `Approve?`에 `y`
2. 코드 입력 칸이 뜨면 인증 앱에서 **막 바뀐** 6자리 코드를 입력

코드는 한 번만 쓸 수 있고 약 30초 뒤 만료된다. 배포마다 새 코드가 필요하다.

자동화가 필요하면 빌드를 먼저 끝낸 뒤 코드를 읽자마자 실행한다.

```powershell
$env:BACKEND_CONSOLE_OTP = '123456'; & $backend deploy GgdGooglePurchase .backend/publish.zip --project . --profile ggd-dev --yes --non-interactive; Remove-Item Env:BACKEND_CONSOLE_OTP
```

## 4. 배포 확인

```powershell
'{"operation":"qa_status","receiptVersion":2}' | & $backend invoke GgdGooglePurchase --project . --profile ggd-dev --data - --json --non-interactive --yes
'{"operation":"mail_list","economyVersion":1}' | & $backend invoke GgdGooglePurchase --project . --profile ggd-dev --data - --json --non-interactive --yes
```

`function-deploy.mjs`는 업로드 뒤 `status` 응답의 `build`가 로컬 소스·설정 식별값과 같은지 최대 4번 확인해 성공 여부를 정한다. 업로드 명령의 성공·실패만으로 판단하지 않는다. 직접 확인할 때는 아래 두 값이 같아야 한다.

```powershell
node --input-type=module -e "import {sourceBuildId,remoteBuildId} from './tools/backnd-mcp/functions.mjs'; console.log(sourceBuildId('DEV'), await remoteBuildId('DEV'))"
```

`functionResult`가 각각 `qa_ready`, `mail_disabled`이면 기본 DEV 경로가 응답하는 상태다. `qa_status`가 `retry`면 이전 버전이거나 DB 테이블·컬럼 이름이 [경제 스키마](ECONOMY-RELEASE.md#dev-콘솔-스키마)와 다르다.

영구 강화가 포함된 배포는 빈 요청으로 진입점을 확인한다. 이 요청은 단계와 배치 ID가 없어 강화 처리 전에 거절된다.

```powershell
'{"operation":"upgrade_batch","economyVersion":1,"steps":[]}' | & $backend invoke GgdGooglePurchase --project . --profile ggd-dev --data - --json --non-interactive --yes
```

`invalid_request`가 오면 강화 핸들러가 요청을 받았다. 2026-12-03 업로드 전 원격 함수는 `qa_ready`에 응답하면서도 이 요청에는 `client_update_required`를 반환했다. 실제 골드 차감·강화 확정은 지정 DEV 계정에서 별도로 확인한다.

## LIVE (`GgdGooglePurchaseLive`)

같은 프로필 `ggd-dev`에 이름만 다르게 배포한다. 빌드한 ZIP을 이름과 함께 명시해야 DEV 산출물이 올라가지 않는다. DEV를 다시 빌드하면 같은 `publish.zip`을 덮어쓰므로 LIVE 빌드 직후 배포한다.

```powershell
node --input-type=module -e "import {functionBuild} from './tools/backnd-mcp/functions.mjs'; console.log(await functionBuild('LIVE'))"
cd tools/backnd-mcp/GgdGooglePurchase
& $backend deploy GgdGooglePurchaseLive .backend/publish.zip --project . --profile ggd-dev
'{"operation":"qa_status","receiptVersion":2}' | & $backend invoke GgdGooglePurchaseLive --project . --profile ggd-dev --data - --json --non-interactive --yes
'{"operation":"status","receiptVersion":2}' | & $backend invoke GgdGooglePurchaseLive --project . --profile ggd-dev --data - --json --non-interactive --yes
```

`qa_status`가 `live_disabled`, `status`가 `ready`면 LIVE 산출물이다. `qa_ready`가 오면 DEV 산출물이 올라간 것이다.

## 문제 해결

| 증상 | 원인과 조치 |
| --- | --- |
| `consoleSession: expired` | `backend.exe login --profile ggd-dev` |
| `two-step verification code (HTTP 403)` | 코드 만료·재사용, 또는 OTP 앱 계정과 로그인 계정이 다름. 대화형으로 새 코드 입력. 계속되면 `logout` 후 OTP 등록 계정으로 `login` |
| `twoStepCode: missing` (dry-run) | 정상. dry-run은 코드를 묻지 않는다 |
| `CONFIRMATION_REQUIRED` (invoke) | `--yes` 추가 |
| PC 시계 의심 | `curl -sI https://api.thebackend.io/`의 `Date`와 PC UTC 시각 비교 |

인증 키·OTP·영수증 원문을 명령 기록, 로그, 저장소 파일에 남기지 않는다.
