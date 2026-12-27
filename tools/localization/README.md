# 화면 문구(다국어)

화면에 나오는 글자는 코드나 프리팹에 직접 쓰지 않고 **키**로 읽는다. 번역은 CSV 한곳에 모은다.

| 파일 | 내용 |
|---|---|
| `Assets/WorkSpace/HSD/Localization/Common.csv` | 코드·프리팹 문구. 한국어(`ko`)도 여기서 고친다 |
| `Assets/WorkSpace/HSD/Localization/Data.csv` | 에셋·차트가 가진 문구(유닛 이름, 선택지 설명 등)의 번역. 한국어는 에셋·차트에서 고친다 |
| `Assets/Localization/Common`, `Data` | 위 CSV를 넣은 Unity String Table. 직접 고치지 않는다 |

머리글은 `Key,ko,en,ja`. 엑셀로 열고 저장해도 된다(UTF-8 CSV). **번역이 비어 있으면 한국어가 나온다.**

## 문구를 추가하거나 고칠 때

1. `Common.csv`에 줄을 추가하거나 고친다. 키는 영어 소문자·숫자·밑줄이고 화면 이름으로 시작한다(`mail_box_empty`, `time_hours_minutes`).
2. 쓰는 곳을 연결한다.
   - 코드: `L10n.Get("mail_box_empty")`, 값이 들어가면 `L10n.GetFormatted("time_hours_minutes", hours, minutes)`. CSV에는 `{0}시간 {1}분`처럼 쓴다.
   - 프리팹·씬의 고정 글자: TMP 오브젝트에 `LocalizedText`를 붙이고 키를 적는다. 코드가 글자를 바꾸는 TMP에는 붙이지 않는다.
   - 이름표 에셋(파티, 족장, 재화, 프로필 등): `NameKey`·`TextKey` 칸에 글자 대신 키를 적는다.
3. Unity 메뉴 `Tools > Localization > Import CSV`를 실행한다.
4. `node tools/backnd-mcp/run-tests.mjs --only client:`로 확인한다.

번역은 `en`, `ja` 열만 채우고 3~4를 하면 된다.

## 에셋·차트가 가진 문구

선택지, 유닛, 토템, 용어 사전, 디버프, 패널티, 튜토리얼 안내, 레벨 보너스는 기획자가 에셋이나 엑셀에서 한국어를 고친다. 그 한국어가 원문이고 키는 ID로 정해진다(`card_9101_desc`, `unit_1000_name`, `term_food_brief`).

- 한국어를 고쳤으면 `Import CSV`를 실행한다. `Data.csv`의 `ko` 열이 에셋에 맞춰지고 새 줄이 생긴다. `ko` 열을 직접 고쳐도 다음 실행 때 에셋의 글로 돌아간다. 번역이 있는 줄의 한국어가 바뀌면 콘솔에 알려 준다.
- 코드는 원문 필드(`chooseName`, `unitName`)가 아니라 표시용 속성(`DisplayName`, `DisplayDescription`)을 읽는다. 원문 필드는 저작 도구와 비교용이다.
- 화면 글자를 가진 새 데이터 종류는 `ILocalizedContent`를 구현하고 표시용 속성에서 `L10n.GetData`로 읽는다.
- 서버 차트에만 있는 글은 `Data.csv`에 손으로 쓴다: 강화 보너스 `unit_bonus_{BonusId}`, 상점 `shop_{ShopID}_name`·`shop_{ShopID}_tag`(소문자). 한국어 화면은 차트의 글을 그대로 쓰므로 줄이 없어도 나온다. 차트에서 글을 바꾸면 여기도 고친다.

## 번역할 때

- `{0}`, `{value}`, `{공격속도효과}`처럼 중괄호 안의 글자와 `Data.csv`의 `[해킹]`처럼 대괄호 안의 글자는 게임이 바꿔 넣는 표시다. 번역문에도 글자 그대로 둔다. 다르면 `Import CSV`가 그 번역을 넣지 않고 오류로 알려 준다.
- `…_aliases`는 설명에서 용어를 찾는 낱말이다. 번역문에서 쓰는 표기를 `|`로 이어 쓴다.

## 지킬 것

- 화면 글자로 상태를 비교하지 않는다(`text == "저장 중"`). 키나 상태 값으로 비교한다. 모델은 글자 대신 키를 들고 있고 화면이 `L10n.Get`으로 바꾼다.
- 필드·정적 초기화식에서 `L10n`을 부르지 않는다. Unity가 막는다. `Awake` 이후나 함수 안에서 부른다.
- `Lv.`, `MAX` 같은 영어 낱말도 키로 만든다. `x`, `s`, `%` 같은 기호는 그대로 쓴다.
- 로그, 예외, 인스펙터 이름, 에디터·실험실 화면은 키로 만들지 않는다. 이런 글자가 검사에 걸리면 `localization.test.mjs`의 `TEXT_IN_CODE`에 이유와 함께 적는다.

## 언어를 바꾸면

처음에는 휴대폰 언어를 따르고(한국어·영어·일본어가 아니면 영어), 설정 화면의 `언어` 줄에서 고르면 그 언어를 기기에 저장한다(`DeviceSettingsService.StepLanguage`). 로비에서 바꾸면 설정을 닫을 때 로비를 다시 열어 모든 글자를 바꾼다.

`LocalizedText`는 바로 바뀐다. 코드가 쓴 글자는 그 화면이 다음에 새로 그려질 때 바뀐다. 열린 채로 바로 바뀌어야 하면 `L10n.OnLocaleChanged`를 구독해 다시 그린다.

설정 화면은 UI 제작 도구가 만든 화면(`Generated/UiAuthoring/Baked`)이라 키를 직접 붙일 수 없다. 원본 `InGame_Setting_Popup`의 같은 경로에 있는 글자에서 키를 가져온다. 오브젝트 이름이나 위치를 바꿔 게시하면 검사가 알려 준다.

`언어` 줄은 12-20에 `Settings.asset` 안의 XML에 더해 구웠다. UI 제작 도구 원본(`Data/UI/Authoring`, git에 없음)을 가진 PC에서 그 전 원본을 다시 게시·설치하면 이 줄이 사라지고 4번 검사가 실패한다. 예전 폴더를 다른 곳으로 옮기고 `SettingsAuthoringExporter.Export`로 새로 뽑은 뒤 게시한다(`kit.xml`이 있으면 내보내기가 멈춘다).

새로 뽑은 XML에는 제작실에서 넣은 화면 자체 캔버스(`canvas="own"`)와 그림 아틀라스(`atlas="UI3030"`)가 없다. 그래서 설정 화면 글자 칸만 고칠 때는 이렇게 한다(12-25 넘침 수정).
1. 원본 프리팹과 `Settings.asset`의 `Documents`에 설치된 XML에서 같은 요소를 같은 값으로 고친다.
2. 그 XML 6개를 `Data/UI/Authoring`에 같은 경로로 두고, 그림은 `Export`가 만든 `Images/`를 쓴다.
3. `SettingsAuthoringBridge.InstallInitial`로 게시하고 굽는다.
4. 끝나면 `Data/UI/Authoring` 폴더를 다른 곳으로 옮긴다. `kit.xml`이 남아 있으면 빌드 전 게시 검사(`SettingsAuthoringBridge.OnPreprocessBuild`)가 켜진다.
5. 새 구운 폴더(`Generated/UiAuthoring/Baked/<해시>-<id>/`와 `.meta`)는 `Settings.asset`과 함께 커밋한다.
