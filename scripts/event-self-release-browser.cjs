'use strict';
// 本人による登録の取り消しUIの実ブラウザー検査。SEM_FOCUSED_SELF_RELEASE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/my-releases）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（イベント・曲・利用者の用意、別人による先取り、フェーズの切替）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 確認できること／できないことは docs/ui/EVENT-SELF-RELEASE-CONNECTION.ja.md に記す。
const NAME = '合成取消センチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const MINE = /\/api\/ui\/events\/[^/]+\/my-releases$/;
const MINEGLOB = '**/api/ui/events/*/my-releases';
const SETRX = /\/api\/ui\/events\/[^/]+\/self-release-setting$/;
const SETGLOB = '**/api/ui/events/*/self-release-setting';

async function run(args) {
 try { await body(args); } catch (e) {
  console.log('失敗の元: ' + String(e && e.message).slice(0, 400));
  const { page } = args; const pick = async (sel, attr) => (await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)') ?? '(属性なし)').toString().slice(0, 300);
  console.log('診断(本人の取り消しUI) ダイアログ=' + await pick('#dialog', 'data-self-release') + ' / モーダルのエラー=' + await pick('#modal-error') + ' / 自分の登録=' + await pick('#self-release') + ' / 許可設定=' + await pick('#self-release-setting') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  throw e;
 }
}
async function body({ page, context, base, check, database }) {
 console.log('本人の取り消しUI: イベントごとの許可設定（既定は許可しない・管理者の切替）・自分の登録欄・確認モーダル・即時取り消し・各エラー・結果不明の再送・受付期間外（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録 ----
 const bodies = [], logs = [];
 const setBodies = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && MINE.test(u.pathname)) bodies.push(JSON.parse(r.postData())); if (u.origin === base && r.method() === 'POST' && SETRX.test(u.pathname)) setBodies.push(r.postData()); });
 page.on('console', m => logs.push(m.text()));
 let detailGets = 0;
 context.on('response', r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'GET' && /^\/api\/ui\/events\/[^/]+$/.test(u.pathname)) detailGets++; });
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const mkEvent = async title => {
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: ['A', 'B', 'C'].map((s, i) => ({ key: 'k' + i, kind: 'Song', title: s, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo'], D['Gt']] })), deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 3, activateAt: null, deactivateAt: null }], deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  const d = await apiGet('/api/ui/events/' + E), m = {};
  for (const s of d.slots) { const row = d.timetable.rows.find(x => x.songId === s.songId), def = d.definitions.find(x => x.id === s.definitionId); m[row.title + '/' + def.name] = s.id; }
  return { E, m, phaseId: d.phaseId };
 };
 const assign = (ev, slot, user) => sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ?, RowVersion = RowVersion + 1 WHERE Id = ?').run(user, user === null ? null : ev.phaseId, slot);
 const owner = slot => get('SELECT AssignedUserId AS u FROM SongParts WHERE Id = ?', slot).u;
 const specs = E => rows('SELECT UserId FROM EventSpectators WHERE EventId = ? ORDER BY UserId', E).map(x => x.UserId);
 const guard = E => JSON.stringify([rows('SELECT Id, AssignedUserId, PhaseId, RowVersion FROM SongParts WHERE EventId = ? ORDER BY Id', E), specs(E), rows('SELECT Id FROM RegistrationOperations WHERE EventId = ?', E), get('SELECT COUNT(*) AS c FROM Audits').c, get('SELECT COUNT(*) AS c FROM BusinessNotifications').c]);
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

 // ---- 画面操作 ----
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title);; await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {}); // 開いた直後は再描画が続けて走る（hashchangeと認証の再取得）。落ち着いてから操作する（CIで選択直後の再描画に当たり押せなくなる競合を防ぐ）
 };
 const dlg = page.locator('#dialog'), mSubmit = page.locator('#modal-submit'), mCancel = page.locator('#cancel');
 const items = () => page.locator('#self-release li').allTextContents();
 const btn = id => page.locator('#self-release [data-self-slot="' + id + '"]');
 const sClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.selfRelease);
 const openRel = async locator => { await locator.click(); await page.waitForFunction(() => document.querySelector('#dialog').dataset.selfRelease === 'true' && document.querySelector('#dialog-title').textContent === '登録の取り消し'); };
 const mErr = async () => (await page.locator('#modal-error').textContent()).trim();
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && getComputedStyle(t).display !== 'none' ? t.textContent : ''; });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });
 const refetched = async n => { while (detailGets <= n) await sleep(20); await sleep(250); };
 const waitErr = text => page.waitForFunction(t => document.querySelector('#modal-error').textContent.includes(t), text);

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const otherRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', OTHER);
 const T1 = NAME + '１';
 const ev = await mkEvent(T1), E = ev.E, m = ev.m;
 const allowedDb = E => get('SELECT SelfReleaseAllowed AS a FROM SessionEvents WHERE Id = ?', E).a;
 const settingAudits = E => rows("SELECT ActorId, Detail FROM Audits WHERE Action = 'EventSelfReleaseSettingChanged' AND EntityId = ? ORDER BY At, Id", E);

 // ================= 0. イベントごとの許可設定：既定は許可しない（採用mockの「登録後のキャンセルは運営へご相談ください」） =================
 assign(ev, m['A/Vo'], ME);
 await open(E, T1);
 const scope0 = await page.locator('#entry-scope').textContent();
 check(allowedDb(E) === 0 && await page.locator('#self-release').count() === 0 && await page.locator('[data-self-release]').count() === 0 && scope0.includes('登録後のキャンセルは運営へご相談ください') && !scope0.includes('取り消せます'),
  '既定（許可しない）：自分の登録があっても「取り消す」は出さず、案内は採用mockと同じ「登録後のキャンセルは運営へご相談ください」');
 check(await page.locator('#self-release-setting').count() === 0 && await page.locator('[data-self-release-setting]').count() === 0, '一般の参加者には許可設定を出さない');
 const ng0 = guard(E), ngApi = await apiPost('/api/ui/events/' + E + '/my-releases', { operationId: crypto.randomUUID(), phaseId: ev.phaseId, slotIds: [m['A/Vo']], spectator: false });
 check(ngApi.status() === 409 && (await ngApi.json()).code === 'selfReleaseDisabled' && guard(E) === ng0 && owner(m['A/Vo']) === ME, '許可しないイベントでは、APIを直接呼んでも409 selfReleaseDisabled で何も書かない');
 const ngSet = await apiPost('/api/ui/events/' + E + '/self-release-setting', { allowed: true });
 check(ngSet.status() === 404 && allowedDb(E) === 0, '一般の参加者は許可設定を変えられない（404・存在を漏らさない）');

 // ---- 管理者の設定UI（登録欄の「本人による登録の取り消し」：許可する／許可しない）----
 asAdmin();
 await open(E, T1);
 const ssState = () => page.locator('#self-release-setting-state').textContent();
 const ssBtn = v => page.locator('#self-release-setting [data-self-release-setting="' + v + '"]');
 const openSet = async v => { await ssBtn(v).click(); await page.waitForFunction(() => document.querySelector('#dialog').dataset.selfRelease === 'true' && document.querySelector('#dialog-title').textContent === '本人による登録の取り消し'); };
 check(await page.locator('#self-release-setting h3').textContent() === '本人による登録の取り消し' && (await ssState()).includes('許可しない') && await ssBtn('false').isDisabled() && await ssBtn('false').getAttribute('aria-pressed') === 'true' && await ssBtn('true').isEnabled() && await ssBtn('true').getAttribute('aria-pressed') === 'false',
  '管理者：登録欄に「本人による登録の取り消し」（現在：許可しない。「許可する」だけ押せる）');
 check(await page.locator('#self-release').count() === 0, '管理者でも、許可しないイベントでは自分の登録の「取り消す」を出さない');
 const s0 = setBodies.length, gS = guard(E);
 await openSet('true');
 const setBody = await page.locator('#dialog-body').textContent();
 check(setBody.includes('参加者本人による登録の取り消しを許可しますか？') && setBody.includes('「自分の登録」欄') && await mSubmit.textContent() === '許可する' && await mCancel.isVisible(), '確認モーダル：許可の内容と「許可する」・キャンセル');
 for (const how of ['cancel', 'escape']) {
  if (how === 'escape') await page.keyboard.press('Escape'); else await mCancel.click();
  await sClosed();
  check(setBodies.length === s0 && allowedDb(E) === 0 && guard(E) === gS, `許可設定の確認を${how === 'cancel' ? 'キャンセル' : 'Escape'}で閉じてもPOSTせず、DBは不変`);
  await openSet('true');
 }
 // 確定した失敗・結果不明（注入）：成功と表示しない。結果不明は同じ本文で再送できる。
 const stubSet = (status, data) => page.route(SETGLOB, route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(data) }));
 await clearToast();
 await stubSet(429, { error: 'x' }); await mSubmit.click(); await waitErr('操作が多すぎます'); await page.unroute(SETGLOB);
 check((await mErr()).includes('設定は変更していません') && await dlg.evaluate(d => d.open) && await mSubmit.isEnabled() && allowedDb(E) === 0 && await toastText() === '', '429：モーダルを開いたまま「設定は変更していません」（再送できる）');
 await stubSet(500, { error: 'x' }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(SETGLOB);
 await page.route(SETGLOB, route => route.abort('failed')); await mSubmit.click(); await waitErr('通信に失敗'); await page.unroute(SETGLOB);
 await stubSet(200, { allowed: false, changed: true }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(SETGLOB);
 await stubSet(200, { allowed: true }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(SETGLOB);
 check(setBodies.length === s0 + 5 && setBodies.slice(s0).every(x => x === '{"allowed":true}') && allowedDb(E) === 0 && await dlg.evaluate(d => d.open) && await toastText() === '',
  '結果不明（500・通信失敗・値違い／形式違いの200）は成功と表示せず、同じ本文 {allowed:true} だけで再送する');
 // 実サーバーへ：送信中は閉じず、二重クリックでも1要求。成功後に詳細を取り直す。
 let releaseSet; const gateSet = new Promise(r => { releaseSet = r; });
 await page.route(SETGLOB, async route => { await gateSet; await route.continue(); });
 const dgSet = detailGets, nSet = setBodies.length;
 await mSubmit.dblclick();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 while (setBodies.length < nSet + 1) await sleep(20);
 await page.keyboard.press('Escape'); await sleep(250);
 check(await dlg.evaluate(d => d.open) && await mSubmit.isDisabled() && await mCancel.isDisabled() && setBodies.length === nSet + 1, '許可設定の送信中：Escapeで閉じず、ボタンは無効。二重クリックでも要求は1回');
 releaseSet(); await sClosed(); await page.unroute(SETGLOB); await refetched(dgSet);
 const sa = settingAudits(E);
 check(allowedDb(E) === 1 && sa.length === 1 && sa[0].ActorId === ME && sa[0].Detail === '本人による登録の取り消し：許可しない → 許可する' && await toastText() === '本人による登録の取り消しを「許可する」にしました',
  'DB：許可になり、監査 EventSelfReleaseSettingChanged（許可しない → 許可する）。トースト');
 await page.waitForFunction(() => document.querySelector('#self-release-setting-state')?.textContent.includes('許可する（'));
 check(await ssBtn('true').isDisabled() && await ssBtn('false').isEnabled() && (await page.locator('#entry-panel .result').textContent()).includes('「許可する」にしました') && await page.locator('#self-release').count() === 1,
  '詳細を取り直して設定欄が「許可する」になり、管理者自身の「自分の登録」も表示される');
 // 注入の404は再送しても同じなので再送ボタンを無効にし、閉じると詳細を取り直す。
 await openSet('false');
 await stubSet(404, { error: 'x' }); await mSubmit.click(); await waitErr('権限がありません'); await page.unroute(SETGLOB);
 check(await mSubmit.isDisabled() && allowedDb(E) === 1, '404：再送ボタンを無効にし、設定は変えない');
 const dg404 = detailGets; await mCancel.click(); await sClosed(); await refetched(dg404);
 asNormal();

 // ================= 1. 演奏者：自分の登録欄・確認モーダル・取り消し =================
 assign(ev, m['A/Vo'], ME); assign(ev, m['B/Gt'], ME); assign(ev, m['A/Gt'], OTHER);
 await open(E, T1);
 const list1 = await items();
 check(await page.locator('#self-release h3').textContent() === '自分の登録' && list1.length === 2 && list1.some(t => t.includes('A / Vo')) && list1.some(t => t.includes('B / Gt')) && list1.every(t => t.includes('取り消す')) && !list1.join('').includes('A / Gt'), '演奏者：登録欄に「自分の登録」（自分の2枠だけ。他人の枠は出さない）と各「取り消す」');
 check(await btn(m['A/Vo']).evaluate(b => b.type === 'button' && b.classList.contains('danger')) && (await btn(m['A/Vo']).getAttribute('aria-label')).includes('A / Vo') && !(await page.locator('#self-release').innerHTML()).includes('@'), '取り消すボタンは button.danger（読み上げ名つき）で、メールを出さない');
 const scope = await page.locator('#entry-scope').textContent();
 check(scope.includes('自分の登録') && scope.includes('取り消せます') && !scope.includes('運営へご相談') && scope.includes('代理登録'), '案内文（#entry-scope）は取り消しの接続を示し、「運営へご相談」を外す');
 const g0 = guard(E), n0 = bodies.length;
 await openRel(btn(m['A/Vo']));
 const body1 = (await page.locator('#dialog-body').textContent());
 check(body1.includes('「A / Vo」の参加登録を取り消しますか？') && body1.includes('枠が空き') && await mSubmit.textContent() === '取り消す' && await mSubmit.isEnabled() && await mCancel.isVisible(), '確認モーダル：「登録の取り消し」／対象の曲・パート／「取り消す」・キャンセル');
 for (const how of ['cancel', 'close', 'escape']) {
  if (how === 'escape') await page.keyboard.press('Escape'); else await page.locator(how === 'cancel' ? '#cancel' : '#dialog-close').click();
  await sClosed();
  check(bodies.length === n0 && guard(E) === g0, `確認モーダルを${how === 'cancel' ? 'キャンセル' : how === 'close' ? '×' : 'Escape'}で閉じてもPOSTせず、DBは不変`);
  await openRel(btn(m['A/Vo']));
 }
 // 送信中：×・Escapeで閉じず、二重クリックでも要求は1回。
 let release; const gate = new Promise(r => { release = r; });
 await page.route(MINEGLOB, async route => { await gate; await route.continue(); });
 const dg = detailGets;
 await mSubmit.dblclick();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 while (bodies.length < n0 + 1) await sleep(20);
 await page.locator('#dialog-close').click({ force: true }); await page.keyboard.press('Escape'); await sleep(250);
 check(await dlg.evaluate(d => d.open) && await mSubmit.isDisabled() && await mCancel.isDisabled() && bodies.length === n0 + 1, '送信中：×・Escapeで閉じず、キャンセルとボタンは無効。二重クリックでも要求は1回');
 release(); await sClosed(); await page.unroute(MINEGLOB); await refetched(dg);
 const b1 = bodies[n0];
 check(Object.keys(b1).sort().join() === 'operationId,phaseId,slotIds,spectator' && GUID.test(b1.operationId) && b1.phaseId === ev.phaseId && JSON.stringify(b1.slotIds) === JSON.stringify([m['A/Vo']]) && b1.spectator === false, '本文は operationId・phaseId・slotIds（対象の1枠）・spectator=false だけ（理由・対象者・名前なし）');
 check(owner(m['A/Vo']) === null && owner(m['B/Gt']) === ME && owner(m['A/Gt']) === OTHER, 'DB：指定した自分の枠だけが空き、自分の別の枠・他人の枠は残る');
 const op1 = rows("SELECT Id, Kind, ActorId, SubjectId, Reason FROM RegistrationOperations WHERE EventId = ? AND Id LIKE 'slf:%'", E), au1 = rows("SELECT Action, ActorId, EntityId, Detail FROM Audits WHERE Id LIKE 'slf:%'");
 check(op1.length === 1 && op1[0].Kind === 'Release' && op1[0].ActorId === ME && op1[0].SubjectId === ME && au1.length === 1 && au1[0].Action === 'SongPartReleased' && au1[0].ActorId === ME && au1[0].Detail === '本人による枠の取り消し：理由＝本人の操作' && !JSON.stringify([op1, au1]).includes(meRow.DisplayName), 'DB：操作記録 slf:（Release・操作者＝対象者＝本人）と監査（本人による取り消し）。名前なし');
 check(get('SELECT COUNT(*) AS c FROM BusinessNotifications WHERE EventId = ?', E).c === 0, 'DB：解除メール・通知を積まない（本人の操作）');
 check(await toastText() === '登録を取り消しました', '成功のトースト「登録を取り消しました」');
 await page.waitForFunction(() => document.querySelectorAll('#self-release li').length === 1);
 const res1 = await page.locator('#entry-panel .result').textContent();
 check(await dlg.evaluate(d => !d.open) && (await items()).length === 1 && await page.locator('.cell.empty[data-slot="' + m['A/Vo'] + '"]').count() === 1 && res1.includes('A / Vo') && res1.includes('登録を取り消しました'), '詳細を取り直して自分の登録が1件になり、枠は空き（選択可能）に戻る。結果を登録欄に表示する');
 // 再登録できる（既存の登録APIとの整合）
 await page.locator('.cell.empty[data-slot="' + m['A/Vo'] + '"]').click();
 await page.locator('#submit-entry').click();
 await page.waitForFunction(() => document.querySelectorAll('#self-release li').length === 2);
 check(owner(m['A/Vo']) === ME, '取り消した枠へ、同じ本人が再び登録できる');

 // 注入：確定した失敗はモーダルを開いたまま表示し、成功・トーストを出さない。次は新しい operationId。
 const stub = (status, data) => page.route(MINEGLOB, route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(data) }));
 const cases = [
  [400, { error: 'x', code: 'body' }, '入力内容を受け付けられません', false],
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録', false],
  [422, { error: 'x' }, '判定できない', true],
  [403, { error: 'x' }, '権限', true],
  [409, { error: 'x', code: 'phaseClosed' }, '受け付けていません', true],
 ];
 const gB = guard(E); let prevOp = null;
 for (const [status, data, text, dead] of cases) {
  await openRel(btn(m['B/Gt'])); const n = bodies.length; await clearToast();
  await stub(status, data); await mSubmit.click(); await waitErr(text); await page.unroute(MINEGLOB);
  const o = bodies[n].operationId;
  check((await mErr()).includes('何も取り消していません') && await dlg.evaluate(d => d.open) && await toastText() !== '登録を取り消しました' && await mSubmit.isDisabled() === dead && o !== prevOp && guard(E) === gB, `${status}${data.code ? ' ' + data.code : ''}：モーダルを開いたまま「何も取り消していません」（成功・トーストなし${dead ? '。再送ボタンは無効' : ''}）`);
  prevOp = o;
  await mCancel.click(); await sClosed(); await sleep(300);
 }
 // 結果不明：500・通信失敗・形式違いの200・operationIdの違う200は成功と表示せず、同じ operationId で再送する。
 await openRel(btn(m['B/Gt']));
 const nU = bodies.length; await clearToast();
 await stub(500, { error: 'x' }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(MINEGLOB);
 await page.route(MINEGLOB, route => route.abort('failed')); await mSubmit.click(); await waitErr('通信に失敗'); await page.unroute(MINEGLOB);
 await stub(200, { operationId: crypto.randomUUID(), results: [{ kind: 'slot', slotId: m['B/Gt'], status: 'released' }], released: 1, removed: 0 }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(MINEGLOB);
 await stub(200, { ok: true }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(MINEGLOB);
 const sameOp = bodies.slice(nU).every(x => x.operationId === bodies[nU].operationId && JSON.stringify(x.slotIds) === JSON.stringify([m['B/Gt']]));
 check(bodies.length === nU + 4 && sameOp && guard(E) === gB && owner(m['B/Gt']) === ME && await toastText() !== '登録を取り消しました' && await dlg.evaluate(d => d.open), '結果不明（500・通信失敗・operationId違い／形式違いの200）は成功と表示せず、同じ operationId・同じ内容で再送でき、DBは不変');
 const dgU = detailGets;
 await mSubmit.click(); await sClosed(); await refetched(dgU);
 check(bodies[nU + 4].operationId === bodies[nU].operationId && owner(m['B/Gt']) === null && (await items()).length === 1, '実サーバーへの再送は成功し、取り消される（同じ operationId）');

 // 実サーバーの 409 assignmentChanged：開いた後に他人が先に取得した枠は取り消せない（自分の枠ではなくなっている）
 await open(E, T1);
 await openRel(btn(m['A/Vo']));
 assign(ev, m['A/Vo'], OTHER);
 const gC = guard(E), nC = bodies.length;
 await mSubmit.click(); await waitErr('登録の状況が変わっています');
 check((await mErr()).includes('何も取り消していません') && owner(m['A/Vo']) === OTHER && guard(E) === gC && bodies.length === nC + 1 && await mSubmit.isDisabled(), '実サーバー409 assignmentChanged：他人の枠は取り消せず、DBは不変。再送ボタンは無効');
 const dgC = detailGets;
 await mCancel.click(); await sClosed(); await refetched(dgC);
 check((await items()).length === 0 || !(await items()).join('').includes('A / Vo'), '閉じると詳細を取り直し、自分の登録欄から消える');
 assign(ev, m['A/Vo'], null);

 // ================= 2. 受付期間外：取り消しボタンを出さない =================
 assign(ev, m['A/Vo'], ME);
 sql.prepare('UPDATE Phases SET IsActive = 0 WHERE EventId = ?').run(E);
 sql.prepare("UPDATE Phases SET IsActive = 1 WHERE Id = (SELECT Id FROM Phases WHERE EventId = ? AND Kind = 'View' LIMIT 1)").run(E);
 await open(E, T1);
 check(await page.locator('#self-release').count() === 1 && await page.locator('#self-release [data-self-release]').count() === 0 && (await page.locator('#self-release-note').textContent()).includes('取り消しはできません') && await page.locator('#self-release li').count() >= 1, '閲覧フェーズ：自分の登録は表示するが、取り消すボタンは出さず「取り消しはできません」と案内する');
 sql.prepare('UPDATE Phases SET IsActive = 0 WHERE EventId = ?').run(E);
 sql.prepare("UPDATE Phases SET IsActive = 1 WHERE Id = (SELECT Id FROM Phases WHERE EventId = ? AND Kind = 'Custom' ORDER BY SortOrder LIMIT 1)").run(E);

 // ================= 3. 観覧のみ =================
 assign(ev, m['A/Vo'], null); assign(ev, m['B/Gt'], null); assign(ev, m['A/Gt'], null);
 sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, ME, '2031-01-01T00:00:00.000Z', ME);
 await open(E, T1);
 const spItems = await items();
 check(spItems.length === 1 && spItems[0].includes('観覧のみの申込み') && spItems[0].includes('取り消す') && await page.locator('#submit-entry').getAttribute('data-entry-mode') !== 'spectator', '観覧者：「観覧のみの申込み」と「取り消す」（観覧のみで申し込むボタンは出さない）');
 await openRel(page.locator('#self-release [data-self-release="spectator"]'));
 check((await page.locator('#dialog-body').textContent()).includes('観覧のみの申込みを取り消しますか？'), '確認モーダル：観覧のみの申込みを取り消しますか？');
 const nS = bodies.length, dgS = detailGets;
 await mSubmit.click(); await sClosed(); await refetched(dgS);
 const bS = bodies[nS];
 check(Object.keys(bS).sort().join() === 'operationId,phaseId,slotIds,spectator' && bS.spectator === true && bS.slotIds.length === 0 && specs(E).length === 0 && await page.locator('#self-release').count() === 0 && await page.locator('#submit-entry').getAttribute('data-entry-mode') === 'spectator', '観覧の取り消し：本文は spectator=true・slotIds=[]。DBの観覧が消え、登録欄は「観覧のみで申し込む」へ戻る');
 const opS = rows("SELECT Kind, ActorId, SubjectId FROM RegistrationOperations WHERE EventId = ? AND Id LIKE 'slf:%' AND Kind = 'RemoveSpectator'", E);
 check(opS.length === 1 && opS[0].ActorId === ME && opS[0].SubjectId === ME && rows("SELECT Action FROM Audits WHERE Action = 'SpectatorRemoved' AND ActorId = ?", ME).length === 1, 'DB：RemoveSpectator の操作記録と SpectatorRemoved の監査（操作者＝本人）');

 // ================= 3b. 画面を開いた後に許可が外された：実サーバーの409 selfReleaseDisabled =================
 sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, ME, '2031-01-01T00:00:00.000Z', ME);
 await open(E, T1);
 await openRel(page.locator('#self-release [data-self-release="spectator"]'));
 sql.prepare('UPDATE SessionEvents SET SelfReleaseAllowed = 0 WHERE Id = ?').run(E);
 const gD = guard(E), nD = bodies.length;
 await mSubmit.click(); await waitErr('運営へご相談ください');
 check((await mErr()).includes('何も取り消していません') && await mSubmit.isDisabled() && specs(E).length === 1 && guard(E) === gD && bodies.length === nD + 1, '実サーバー409 selfReleaseDisabled：「運営へご相談ください」「何も取り消していません」。再送ボタンは無効で、DBは不変');
 const dgD = detailGets;
 await mCancel.click(); await sClosed(); await refetched(dgD);
 check(await page.locator('#self-release').count() === 0 && (await page.locator('#entry-scope').textContent()).includes('登録後のキャンセルは運営へご相談ください'), '閉じると詳細を取り直し、「取り消す」が消えて「運営へご相談ください」の案内に戻る');
 // 管理者が画面から「許可しない」にする（許可する→許可しない）
 sql.prepare('UPDATE SessionEvents SET SelfReleaseAllowed = 1 WHERE Id = ?').run(E);
 asAdmin();
 await open(E, T1);
 const dgOff = detailGets;
 await openSet('false');
 check((await page.locator('#dialog-body').textContent()).includes('運営へご相談ください') && await mSubmit.textContent() === '許可しない', '確認モーダル：許可しないにすると「運営へご相談ください」と表示される旨');
 await mSubmit.click(); await sClosed(); await refetched(dgOff);
 const sa2 = settingAudits(E);
 check(allowedDb(E) === 0 && sa2.length === 2 && sa2[1].Detail === '本人による登録の取り消し：許可する → 許可しない' && setBodies[setBodies.length - 1] === '{"allowed":false}', 'DB：許可しないへ戻り、監査（許可する → 許可しない）');
 await page.waitForFunction(() => document.querySelector('#self-release-setting-state')?.textContent.includes('許可しない（'));
 check(await page.locator('#self-release').count() === 0 && (await page.locator('#entry-scope').textContent()).includes('運営へご相談ください'), '許可しないにすると、自分の登録の「取り消す」が消え、案内が戻る');
 asNormal();
 sql.prepare('DELETE FROM EventSpectators WHERE EventId = ? AND UserId = ?').run(E, ME);

 // ================= 4. 保存・表示の安全 =================
 const html = await page.locator('#app').innerHTML();
 check(!html.includes(meRow.Email) && !html.includes(otherRow.Email) && !logs.some(t => t.includes(meRow.Email) || t.includes(otherRow.Email)), '画面・ログにメールを出さない');
 const store = await page.evaluate(() => JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage), document.cookie]));
 check(!store.includes(E) && !bodies.some(b => store.includes(b.operationId)) && !store.includes('slf:'), '端末ストレージ（localStorage・sessionStorage・Cookie）へイベント・操作番号を残さない');
}
module.exports = run;
