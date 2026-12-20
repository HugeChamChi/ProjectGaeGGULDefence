// 화면 문구 검사: 코드가 쓰는 키가 CSV에 있고, String Table이 CSV와 같고, 화면에 나오는 한글이 코드에 새로 생기지 않는지 본다.
// 사용법은 같은 폴더의 README.md.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { assemblyCSharpSources } from '../backnd-mcp/run-tests.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const read = file => fs.readFileSync(path.join(root, file), 'utf8').replace(/^﻿/, '').replaceAll('\r\n', '\n');
const line = (text, index) => text.slice(0, index).split('\n').length;
// 게임이 값이나 링크로 바꾸는 표시. 짝이 맞지 않는 괄호도 세어 원문과 달라지게 한다.
const tokens = (text, pattern = /\{[^{}]*\}|[{}]/g) => [...new Set(text.match(pattern))].sort();
const placeholders = text => tokens(text.replace(/\{\{|\}\}/g, '').replace(/\{([^{}:]*):[^{}]*\}/g, '{$1}')); // {0:N0}의 형식은 언어마다 달라도 된다
const markers = text => tokens(text, /\{[^{}]*\}|\[[^\]]*\]|[{}[\]]/g); // 에셋·차트 문구는 {value}, [해킹]을 글자 그대로 찾아 바꾼다

function parseCsv(text) {
  const rows = [[]];
  for (const [, quoted, plain, end] of text.matchAll(/(?:"((?:[^"]|"")*)"|([^,\n]*))(,|\n|$)/g)) {
    rows.at(-1).push(quoted === undefined ? plain : quoted.replaceAll('""', '"'));
    if (end === '\n') rows.push([]);
    if (end === '') break;
  }
  return rows.filter(row => row[0]);
}

function readTable(name) {
  const [header, ...rows] = parseCsv(read(`Assets/WorkSpace/HSD/Localization/${name}.csv`));
  assert.deepEqual(header, ['Key', 'ko', 'en', 'ja'], `${name}.csv 머리글`);
  return new Map(rows.map(([key, ko, en, ja]) => [key, { ko, en, ja }]));
}

/** C# 문자열 리터럴. 보간 구멍 안의 문자열도 따로 돌려준다. body는 원문 그대로다. */
function* literals(code, from = 0, to = code.length) {
  for (let i = from; i < to;) {
    if (code.startsWith('//', i)) { const end = code.indexOf('\n', i); i = end < 0 ? to : end; continue; }
    if (code.startsWith('/*', i)) { const end = code.indexOf('*/', i + 2); i = end < 0 ? to : end + 2; continue; }
    if (code[i] === "'") { i++; while (i < to && code[i] !== "'") i += code[i] === '\\' ? 2 : 1; i++; continue; }
    const open = /^(\$@|@\$|\$|@)?"/.exec(code.slice(i, i + 3));
    if (!open) { i++; continue; }
    const start = i, verbatim = open[0].includes('@'), holes = [];
    i += open[0].length;
    const bodyStart = i;
    while (i < to) {
      if (open[0].includes('$') && code[i] === '{') {
        if (code[i + 1] === '{') { i += 2; continue; }
        const hole = i;
        i = skipBraces(code, i);
        holes.push([hole + 1, i - 1]);
        continue;
      }
      if (verbatim && code.startsWith('""', i)) { i += 2; continue; }
      if (!verbatim && code[i] === '\\') { i += 2; continue; }
      if (code[i] === '"') break;
      i++;
    }
    yield { start, end: ++i, body: code.slice(bodyStart, i - 1) };
    for (const [a, b] of holes) yield* literals(code, a, b);
  }
}

// '{'에서 시작해 짝이 맞는 '}' 다음 위치. 안쪽 문자열의 괄호는 세지 않는다.
function skipBraces(code, i) {
  for (let depth = 0; i < code.length;) {
    if (code[i] === "'") { i++; while (code[i] !== "'") i += code[i] === '\\' ? 2 : 1; i++; continue; }
    if (/^(\$@|@\$|\$|@)?"/.test(code.slice(i, i + 3))) { i = literals(code, i).next().value.end; continue; }
    if ('{(['.includes(code[i])) depth++;
    if ('})]'.includes(code[i]) && --depth === 0) return i + 1;
    i++;
  }
  throw new Error('짝이 맞지 않는 괄호');
}

// 같은 길이의 공백으로 지운다. 위치와 줄 번호가 그대로 남는다.
function erase(code, ranges) {
  let result = '', last = 0;
  for (const [start, end] of ranges.sort((x, y) => x[0] - y[0])) {
    if (start < last) continue;
    result += code.slice(last, start) + code.slice(start, end).replace(/[^\n]/g, ' ');
    last = end;
  }
  return result + code.slice(last);
}
const stringRanges = code => [...literals(code)].map(({ start, end }) => [start, end]);
function withoutComments(code) {
  const strings = stringRanges(code);
  return erase(code, [...code.matchAll(/\/\/[^\n]*|\/\*[\s\S]*?\*\//g)].map(match => [match.index, match.index + match[0].length])
    .filter(([start]) => !strings.some(([a, b]) => a <= start && start < b)));
}

const common = readTable('Common');
const data = readTable('Data');
const sources = assemblyCSharpSources(path.join(root, 'Assets/WorkSpace'), 'Assets/WorkSpace')
  .map(file => ({ file, code: withoutComments(read(file)) }));

test('번역표: 원문이 있고 번역의 자리표시가 원문과 같다', () => {
  for (const [name, table] of [['Common', common], ['Data', data]]) {
    for (const [key, { ko, en, ja }] of table) {
      assert.match(key, /^[a-z][a-z0-9_]*$/, `${name}.csv 키 이름: ${key}`);
      assert.ok(ko, `${name}.csv ${key}: 한국어가 비었습니다.`);
      for (const text of [en, ja]) {
        if (!text) continue;
        const marks = table === data ? markers : placeholders;
        assert.deepEqual(marks(text), marks(ko), `${name}.csv ${key}: 번역의 표시({..}, [..])가 한국어와 다릅니다. 안의 글자도 그대로 둡니다.`);
      }
    }
  }
  // 강화 화면은 이 낱말에 설명 링크를 건다(DeckUpgradeBonusView). 번역문에도 번역한 낱말이 그대로 있어야 한다.
  for (const word of ['deck_link_hack_production', 'deck_link_hack_consumption'])
    for (const [key, row] of data)
      for (const locale of ['en', 'ja'])
        if (key.startsWith('unit_bonus_') && row.ko.includes(common.get(word).ko) && row[locale])
          assert.ok(row[locale].includes(common.get(word)[locale] || common.get(word).ko), `Data.csv ${key} ${locale}: Common.csv ${word}의 번역이 들어 있어야 합니다.`);
});

test('Data.csv의 한국어가 지금 에셋과 같다(다르면 Unity 메뉴 Tools/Localization/Import CSV)', () => {
  const bonuses = read('Assets/WorkSpace/USW/Resources/UnitTotemLevelBonuses.json');
  const texts = new Set([...bonuses.matchAll(/"Description": *("(?:[^"\\]|\\.)*")/g)].map(match => JSON.parse(match[1])));
  const classes = sources.filter(({ code }) => /\bclass \w+ : ScriptableObject\b[^{]*\bILocalizedContent\b/.test(code)).map(({ file }) => file);
  for (const file of [...classes, ...sources.map(source => source.file).filter(file => file.endsWith('/SkillData.cs'))])
    for (const asset of filesWith(guidOf(file), '*.asset'))
      for (const [, value] of unfold(read(asset)).matchAll(/^ *(?:- )*(?:\w+: )?(\S.*)$/gm)) texts.add(yamlText(value).replaceAll('\r\n', '\n'));
  const stale = [...data].filter(([key, { ko }]) => !/^(shop|unit_bonus)_/.test(key) && !texts.has(ko) && !ko.split('|').every(text => texts.has(text)));
  assert.deepEqual(stale.map(([key, { ko }]) => `${key}: ${ko}`), []);
});

test('코드의 L10n 호출: 키가 Common.csv에 있고 값의 개수가 맞다', () => {
  const problems = [];
  for (const { file, code } of sources) {
    for (const call of code.matchAll(/\bL10n\.(Get|GetFormatted)\(/g)) {
      const open = call.index + call[0].length - 1, close = skipBraces(code, open);
      const args = splitArguments(code, open + 1, close - 1);
      for (const { body } of literals(args[0])) {
        const at = `${file}:${line(code, call.index)} ${body}`;
        const entry = common.get(body);
        if (!entry) { problems.push(`${at}: Common.csv에 없는 키`); continue; }
        const needed = placeholders(entry.ko).length, given = args.length - 1;
        if (needed !== given) problems.push(`${at}: 문구의 자리는 ${needed}개, 넘긴 값은 ${given}개`);
      }
    }
  }
  assert.deepEqual(problems, []);
});

// 게임 화면에 나오지 않는 글이 남아 있는 파일과 개수. 화면 문구는 여기에 넣지 말고 키로 만든다.
const TEXT_IN_CODE = {
  'HSD/Scripts/CoreSystem/AppInitialization.cs': 3, // 로그인 예외. 개발 빌드만 이유를 보여 준다
  'HSD/Scripts/CoreSystem/AppLoadingScreen.cs': 1, // 상점 테스트 빌드
  'HSD/Scripts/IAP/IAPManager.cs': 45, // 결제 진단 기록, 결제 시험 씬
  'HSD/Scripts/UI/Boot/AppStartupPresenter.cs': 3, // 상점 테스트 빌드
  'USW/DeckUpgrade/DeckSelectorConcept.cs': 8,
  'USW/DeckUpgrade/DeckUpgradeBonusView.cs': 7, // 차트 문구에 든 표시
  'USW/Scripts/Boss,Enemy/BossManager.cs': 1,
  'USW/Scripts/Combat/Fx/Lab/HackGaugeOrbit.cs': 3, // 실험실에서 고르는 이름
  'USW/Scripts/Combat/Fx/StatBuffFxStyle.cs': 1,
  'USW/Scripts/Endless/Configuration/EndlessConfigurationValidator.cs': 24, // 설정 오류 목록
  'USW/Scripts/Events/EventDataCatalog.cs': 12, // 기획 툴에 내보내는 이름
  'USW/Scripts/IngameUI/BossClearNoticeLab/BossClearNoticeLab.cs': 1, // 실험실 화면
  'USW/Scripts/IngameUI/BossClearNoticeLab/NoticeGoldBanner.cs': 1, // 실험실에서 고르는 이름
  'USW/Scripts/IngameUI/HudLabels/HudLabelSettings.cs': 4,
  'USW/Scripts/IngameUI/TermGlossary/TermLinkTapTarget.cs': 3, // 로그
  'USW/Scripts/OutGame/BackendGameData.cs': 2, // 서버에 저장하는 첫 닉네임
  'USW/Scripts/OutGame/CouponManager.cs': 2, // 서버 오류 글 비교
  'USW/Scripts/OutGame/Post.cs': 3, // 로그
  'USW/Scripts/OutGame/Research/ResearchBackground.cs': 6, // 테스트 빌드 버튼
  'USW/Scripts/OutGame/Research/ResearchViewSettings.cs': 2, // 테스트 빌드 버튼
  'USW/Scripts/Selection/ChoiceDescriptionContent.cs': 40, // 에디터가 카드를 만들 때 쓴다
  'USW/Scripts/Unit/UnitBonusChart.cs': 38, // 문구가 없는 예전 차트
  'USW/Scripts/Unit/UnitBonusTableV2.cs': 2, // 차트 문구에 든 표시
  'USW/Tutorial/Scripts/IngameTutorialLesson.cs': 5, // 설정 오류 목록
  'USW/Tutorial/Scripts/IngameTutorialPlan.cs': 6, // 설정 오류 목록
};

test('코드에 화면 문구를 바로 쓰지 않는다(Common.csv에 쓰고 L10n.Get으로 읽는다)', () => {
  const hangul = /[ㄱ-ㆎ가-힣]|\\u(?:1[01]|3[1-9a-f]|[a-d][0-9a-f])[0-9a-f]{2}/i;
  const intoLabel = /\.text\s*\+?=(?!=)|\bSetText\(/;
  const problems = [];
  for (const { file, code } of sources) {
    // 실험실·디버그 화면은 키를 쓰지 않아도 된다. 게임이 함께 쓰는 화면은 그 폴더에 있어도 L10n을 쓰므로 본다.
    if (!hangul.test(code) && !intoLabel.test(code) || /\/\w*(Lab|Debug|Test|Preview|Demo)\w*(\/|\.cs$)/.test(file) && !code.includes('L10n.')) continue;
    const plain = erase(code, stringRanges(code)), found = [];
    for (const { start, body } of literals(code)) {
      const from = statementStart(plain, start), head = plain.slice(from, start);
      // 글자 칸에 바로 넣는 영어 낱말(Lv., MAX). 태그와 값 자리는 빼고 본다. x, s 같은 한 글자 기호는 그대로 쓴다.
      const english = intoLabel.test(head) && /[A-Za-z]{2}/.test(body.replace(/<[^>]*>|\{[^{}]*\}|\\./g, ''))
        && !/\.(?!SetText\(|Format\()\w+\([^()]*$|[=!]=\s*$/.test(code.slice(from, start)); // L10n.Get("키"), ToString("형식"), 비교하는 값
      if (english || hangul.test(body) && !/\bDebug\.\w+\s*\(|\bthrow\b|\bnew \w*Exception\s*\(|(^|[(,\]])\s*\[[^\]]*$/.test(head)) found.push(`${file}:${line(code, start)} ${body}`);
    }
    if (found.length > (TEXT_IN_CODE[file.replace('Assets/WorkSpace/', '')] ?? 0)) problems.push(...found);
  }
  assert.deepEqual(problems, []);
});

function statementStart(plain, index) {
  for (let depth = 0; index-- > 0;) {
    if (')]'.includes(plain[index])) depth++;
    else if ('(['.includes(plain[index])) depth--;
    else if (depth <= 0 && ';{}'.includes(plain[index])) break;
  }
  return index + 1;
}

function splitArguments(code, start, end) {
  const result = [];
  let from = start;
  for (let i = start; i < end;) {
    if (/^(\$@|@\$|\$|@)?"/.test(code.slice(i, i + 3))) { i = literals(code, i).next().value.end; continue; }
    if ('{(['.includes(code[i])) { i = skipBraces(code, i); continue; }
    if (code[i] === ',') { result.push(code.slice(from, i)); from = i + 1; }
    i++;
  }
  return [...result, code.slice(from, end)];
}

test('필드·정적 초기화식에서 L10n을 부르지 않는다(Unity가 Resources 읽기를 막는다)', () => {
  const problems = [];
  for (const { file, code } of sources) {
    if (!code.includes('L10n.')) continue;
    const plain = erase(code, stringRanges(code)), types = [];
    let statement = 0;
    for (let i = 0; i < plain.length; i++) {
      const inType = types.at(-1) === true;
      if (plain[i] === '{') {
        const head = plain.slice(statement, i);
        // 형식 본문에서 '='로 시작한 중괄호는 초기화식이다. 문장이 끝날 때까지 이어서 본다.
        if (inType && /(^|[^=!<>])=(?![=>])/.test(withoutParentheses(head))) { i = skipBraces(plain, i) - 1; continue; }
        types.push(/\b(class|struct|interface|namespace)\s+[\w.]+/.test(head));
        statement = i + 1;
      } else if (plain[i] === '}') { types.pop(); statement = i + 1; }
      else if (plain[i] === ';') {
        const text = plain.slice(statement, i);
        if (inType && /(^|[^=!<>])=(?![=>])[\s\S]*\bL10n\./.test(text) && !/=>/.test(text.slice(0, text.indexOf('L10n.'))))
          problems.push(`${file}:${line(plain, statement + text.indexOf('L10n.'))}`);
        statement = i + 1;
      }
    }
  }
  assert.deepEqual(problems, []);
});

function withoutParentheses(text) {
  for (let next; (next = text.replace(/\([^()]*\)/g, '')) !== text; text = next);
  return text;
}

// Unity YAML의 문자열 값. unfold는 긴 문자열이 접힌 줄을 한 줄로 편다.
// 작은따옴표 값의 빈 줄(= 줄바꿈)은 \u0001로 남겨 한 줄을 유지하고 yamlText가 되돌린다(영어처럼 ASCII만 있는 여러 줄 값).
const yamlText = value => value.startsWith('"') ? JSON.parse(value.replace(/\\x([0-9A-Fa-f]{2})/g, '\\u00$1').replaceAll('\\0', '\\u0000').replaceAll('\\e', '\\u001b'))
  : value.startsWith("'") ? value.slice(1, -1).replaceAll("''", "'").replaceAll('\u0001', '\n') : value;
const unfold = yaml => yaml.replace(/: "(?:[^"\\]|\\[\s\S])*"/g, value => value.replace(/\\\n\s*/g, '').replace(/\n\s*/g, ' '))
  // 줄 끝 공백은 지우지 않는다. Unity는 공백 하나를 줄바꿈으로 바꾸고 앞 공백을 줄 끝에 남긴다(표준 YAML 접기와 다름).
  .replace(/: '(?:[^']|'')*'/g, value => value.replace(/\n((?:[ \t]*\n)+)[ \t]*/g, (_, blanks) => '\u0001'.repeat(blanks.split('\n').length - 1))
    .replace(/\n[ \t]*/g, ' '))
  .replace(/^( *)(m_(?:Localized|text): [^"'\n][^\n]*)((?:\n\1 {2,}[^\n]+)+)/gm, (_, indent, first, rest) => indent + first + rest.replace(/\n\s*/g, ' '));
const guidOf = file => /guid: (\w+)/.exec(read(`${file}.meta`))[1];
const filesWith = (text, ...patterns) => spawnSync('git', ['-c', 'core.quotepath=false', 'grep', '-l', '--untracked', '-F', text, '--', ...patterns], { cwd: root, encoding: 'utf8' })
  .stdout.split('\n').filter(Boolean);

/** 프리팹·씬의 오브젝트. path는 파일 안 최상위 오브젝트부터의 이름이다. */
function readObjects(file) {
  const objects = new Map(), transforms = new Map();
  for (const [, type, id, body] of unfold(read(file)).matchAll(/^--- !u!(\d+) &(-?\d+)[^\n]*\n([\s\S]*?)(?=^--- |$(?![\s\S]))/gm)) {
    const owner = /m_GameObject: \{fileID: (-?\d+)\}/.exec(body)?.[1];
    if (type === '1') objects.set(id, { name: yamlText(/m_Name: ?(.*)/.exec(body)?.[1] ?? ''), scripts: objects.get(id)?.scripts ?? [] });
    else if (type === '224' || type === '4') transforms.set(id, { owner, parent: /m_Father: \{fileID: (-?\d+)\}/.exec(body)?.[1] });
    else if (type === '114') {
      if (!objects.has(owner)) objects.set(owner, { scripts: [] });
      objects.get(owner).scripts.push(body);
    }
  }
  for (let { owner, parent } of transforms.values()) {
    if (!objects.has(owner)) continue;
    const names = [objects.get(owner).name];
    for (let up; (up = transforms.get(parent)); parent = up.parent) names.unshift(objects.get(up.owner)?.name);
    objects.get(owner).path = names.join('/');
  }
  return [...objects.values()];
}

const labelGuid = guidOf('Assets/WorkSpace/HSD/Scripts/Localization/LocalizedText.cs');
const keyOf = object => object.scripts.map(script => script.includes(labelGuid) && /^  _key: (.*)$/m.exec(script)?.[1]).find(Boolean);

test('프리팹·씬의 LocalizedText: 키가 있고 편집기에 보이는 글자가 한국어와 같다', () => {
  const problems = [];
  for (const file of filesWith(labelGuid, '*.prefab', '*.unity')) {
    for (const object of readObjects(file)) {
      const key = keyOf(object);
      if (!key) continue;
      const shown = object.scripts.map(script => /^  m_text: ?(.*)$/m.exec(script)?.[1]).find(value => value !== undefined);
      if (!common.has(key)) problems.push(`${file} ${object.path}: Common.csv에 없는 키 ${key}`);
      else if (shown === undefined || yamlText(shown) !== common.get(key).ko) problems.push(`${file} ${object.path}: ${key}의 한국어와 글자가 다름`);
    }
  }
  // 글자 대신 키를 들고 있는 칸: 확인 창의 버튼, 설정 에셋의 이름
  for (const [field, ...patterns] of [['_yesKey', '*.prefab', '*.unity'], ['NameKey', '*.asset'], ['nameKey', '*.asset'], ['TextKey', '*.asset']])
    for (const file of filesWith(`${field}: `, ...patterns))
      for (const [, key] of read(file).matchAll(new RegExp(`^[ -]*${field}: (.*)$`, 'gm'))) if (!common.has(key)) problems.push(`${file}: Common.csv에 없는 키 ${key}`);
  assert.deepEqual(problems, []);
});

test('설정 화면: 원본 프리팹의 키가 게시된(구운) 화면의 같은 경로로 옮겨진다', () => {
  const baked = /BakedScreen: \{fileID: -?\d+, guid: (\w+)/.exec(read('Assets/WorkSpace/HSD/Resources/UiAuthoring/Settings.asset'))[1];
  const [meta] = filesWith(`guid: ${baked}`, 'Assets/WorkSpace/HSD/Generated/UiAuthoring/Baked/*.prefab.meta');
  const inner = path => path.split('/').slice(1).join('/');
  const targets = new Set(readObjects(meta.replace(/\.meta$/, '')).map(object => inner(inner(object.path ?? ''))));
  const missing = readObjects('Assets/WorkSpace/HSD/Prefab/UI/InGame/InGame_Setting_Popup.prefab').filter(keyOf).map(object => inner(object.path))
    .filter(path => !path.startsWith('Confirm_Popup/') && !targets.has(path));
  assert.deepEqual(missing, []);
});

test('String Table이 CSV와 같다(다르면 Unity 메뉴 Tools/Localization/Import CSV)', () => {
  for (const [name, table] of [['Common', common], ['Data', data]]) {
    const folder = `Assets/Localization/${name}/${name}`;
    const ids = new Map([...read(`${folder} Shared Data.asset`).matchAll(/- m_Id: (\d+)\n\s+m_Key: (.+)/g)].map(([, id, key]) => [id, key]));
    assert.deepEqual([...ids.values()].sort(), [...table.keys()].sort(), `${name} 키 목록`);
    for (const locale of ['ko', 'en', 'ja']) {
      const actual = {}, expected = {};
      for (const [, id, value] of unfold(read(`${folder}_${locale}.asset`)).matchAll(/- m_Id: (\d+)\n\s+m_Localized: ?([^\n]*)/g))
        if (value) actual[ids.get(id)] = yamlText(value);
      for (const [key, entry] of table) if (entry[locale]) expected[key] = entry[locale];
      assert.deepEqual(actual, expected, `${name}_${locale}`);
    }
  }
});
