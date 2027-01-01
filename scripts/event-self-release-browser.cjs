'use strict';
const waitUntil = require('./wait-helper.cjs');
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
 console.log('本人の取り消しUI: イベントごとの許可設定（既定は許可しない・管理者の切替）・自分の登録欄・確認モーダル・理由つきの申請・取り下げ・承認と却下・各エラー・結果不明の再送・受付期間外（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録 ----
 const bodies = [], logs = [];
 const setBodies = [], ovPostBodies = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && MINE.test(u.pathname)) bodies.push(JSON.parse(r.postData())); if (u.origin === base && r.method() === 'POST' && SETRX.test(u.pathname)) setBodies.push(r.postData()); if (u.origin === base && r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/overview$/.test(u.pathname)) ovPostBodies.push(r.postData()); });
 page.on('console', m => logs.push(m.text()));
 let detailGets = 0;
 context.on('response', r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'GET' && /^\/api\/ui\/events\/[^/]+$/.test(u.pathname)) detailGets++; });
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 合成データの用意 ----
 // 自分自身の申請は、ほかに承認できる管理者がいるあいだだけ承認・却下できない（QEX3=B）。全体管理者のときは、ほかにもう1人（OTHER）を有効な全体管理者にして従来の場面を保つ。
 const asAdmin = () => { sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME); sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1, Enabled = 1, EmailConfirmed = 1 WHERE Id = ?').run(OTHER); };
 const asNormal = () => { sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME); sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(OTHER); };
 const mkEvent = async (title, cho = false) => {
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }, ...(cho ? [{ name: 'Cho', category: 'Sing' }] : [])] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: ['A', 'B', 'C'].map((s, i) => ({ key: 'k' + i, kind: 'Song', title: s, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo'], D['Gt'], ...(cho ? [D['Cho']] : [])] })), deleted: [] });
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
 const items = () => page.locator('#self-release tbody tr').allTextContents();
 const btn = id => page.locator('#self-release [data-self-slot="' + id + '"]');
 const sClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.selfRelease);
 const openRel = async locator => { await locator.click(); await page.waitForFunction(() => document.querySelector('#dialog').dataset.selfRelease === 'true' && document.querySelector('#dialog-title').textContent === '登録の取り消し'); };
 const mErr = async () => (await page.locator('#modal-error').textContent()).trim();
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && getComputedStyle(t).display !== 'none' ? t.textContent : ''; });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });
 const refetched = async n => { await waitUntil(() => detailGets > n, '詳細の再取得', 20000); await sleep(250); };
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
 const ng0 = guard(E), ngApi = await apiPost('/api/ui/events/' + E + '/my-releases', { operationId: crypto.randomUUID(), phaseId: ev.phaseId, slotIds: [m['A/Vo']], spectator: false, reason: '合成の理由です' });
 check(ngApi.status() === 409 && (await ngApi.json()).code === 'selfReleaseDisabled' && guard(E) === ng0 && owner(m['A/Vo']) === ME, '許可しないイベントでは、APIを直接呼んでも409 selfReleaseDisabled で何も書かない');
 const ngSet = await apiPost('/api/ui/events/' + E + '/self-release-setting', { allowed: true });
 check(ngSet.status() === 404 && allowedDb(E) === 0, '一般の参加者は許可設定を変えられない（404・存在を漏らさない）');

 // ---- 管理者の設定UI（「概要を編集」の「本人による登録の取り消し」：許可しない／許可する。概要と同じ「変更を保存」で保存）----
 const setBy = async (value, expectedAudits) => { // 概要の編集画面で値を選び、「下書きに反映」→「変更を保存」
  asAdmin();
  await open(E, T1);
  await page.locator('#edit-event').click(); await page.waitForSelector('#overview');
  await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
  await page.locator('[name=SelfReleaseAllowed]').selectOption(value ? 'true' : 'false');
  await mSubmit.click(); await sClosed2();
  const before = detailGets;
  await page.locator('#commit-edit').click();
  await page.waitForFunction(() => document.querySelector('#dirty-label')?.textContent.includes('変更はありません'));
  await refetched(before);
 };
 const sClosed2 = () => page.waitForFunction(() => !document.querySelector('#dialog').open);
 asAdmin();
 await open(E, T1);
 check(await page.locator('#self-release-setting').count() === 0 && await page.locator('[data-self-release-setting]').count() === 0, '登録欄には許可の切替ボタンを置かない（概要の編集へ移した）');
 await page.locator('#edit-event').click(); await page.waitForSelector('#overview');
 await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
 const sel = page.locator('[name=SelfReleaseAllowed]');
 check(await page.locator('[data-overview-row="selfRelease"] .compact-caption').textContent().then(t => t.includes('本人による登録の取り消し')) && await sel.inputValue() === 'false' && (await sel.locator('option').allTextContents()).join() === '許可しない,許可する', '概要の編集に「本人による登録の取り消し」（現在：許可しない。許可しない／許可する）');
 const bodies0 = ovPostBodies.length, g0s = guard(E);
 await sel.selectOption('true'); await mCancel.click(); await sClosed2();
 check(ovPostBodies.length === bodies0 && allowedDb(E) === 0 && guard(E) === g0s, '選んでキャンセルで閉じても保存しない（DB不変・POSTなし）');
 await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
 check(await sel.inputValue() === 'false', 'キャンセルした選択は残らない');
 await sel.selectOption('true'); await mSubmit.click(); await sClosed2();
 check(allowedDb(E) === 0 && ovPostBodies.length === bodies0 && await page.locator('#commit-edit').isEnabled(), '「下書きに反映」だけでは保存されない（DB不変）。「変更を保存」が有効になる');
 const dgA = detailGets;
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#dirty-label')?.textContent.includes('変更はありません'));
 await refetched(dgA);
 const sa = settingAudits(E);
 check(allowedDb(E) === 1 && JSON.parse(ovPostBodies[ovPostBodies.length - 1]).selfReleaseAllowed === true && sa.length === 1 && sa[0].ActorId === ME && sa[0].Detail === '本人による登録の取り消し：許可しない → 許可する', 'DB：許可になり、概要の保存の本文は selfReleaseAllowed=true、監査 EventSelfReleaseSettingChanged（許可しない → 許可する）');
 await open(E, T1);
 check(await page.locator('#self-release').count() === 1, '許可すると、管理者自身の「自分の登録」にも申請ボタンが出る');
 asNormal();

 // ================= 1. 演奏者：自分の登録欄・理由つきの申請モーダル・申請の取り下げ =================
 assign(ev, m['A/Vo'], ME); assign(ev, m['B/Gt'], ME); assign(ev, m['A/Gt'], OTHER);
 const reqs = E => rows('SELECT Id, UserId, Target, Reason, Status, DecidedBy FROM SelfReleaseRequests WHERE EventId = ? ORDER BY CreatedAt, Id', E);
 const slfOps = E => rows("SELECT Id, Kind, ActorId, SubjectId, Reason FROM RegistrationOperations WHERE EventId = ? AND Id LIKE 'slf:%'", E);
 await open(E, T1);
 const list1 = await items();
 check(await page.locator('#self-release h3').textContent() === '自分の登録' && list1.length === 2 && list1.some(t => t.includes('A / Vo')) && list1.some(t => t.includes('B / Gt')) && list1.every(t => t.includes('取り消しを申請')) && !list1.join('').includes('A / Gt') && !(await page.locator('#self-release').innerHTML()).includes('@'),
  '演奏者：「自分の登録」に自分の2枠だけ。ボタンは「取り消しを申請」（メールを出さない）');
 const scope = await page.locator('#entry-scope').textContent();
 check(scope.includes('理由を書いて申請') && scope.includes('承認') && !scope.includes('運営へご相談'), '案内文は申請と承認の流れを示す');
 const g0 = guard(E), n0 = bodies.length;
 await openRel(btn(m['A/Vo']));
 const body1 = await page.locator('#dialog-body').textContent();
 check(body1.includes('「A / Vo」の参加登録の取り消しを申請しますか？') && body1.includes('承認したときに取り消されます') && await page.locator('#sr-reason').count() === 1 && await mSubmit.textContent() === '申請する', '申請モーダル：対象・承認で取り消される旨・理由欄・「申請する」');
 await mSubmit.click(); await waitErr('理由は3〜500字');
 await page.locator('#sr-reason').fill('あ');
 await mSubmit.click(); await waitErr('理由は3〜500字');
 check(bodies.length === n0 && guard(E) === g0, '理由が空・短いときは送らない（POSTなし・DB不変）');
 for (const how of ['cancel', 'close', 'escape']) {
  if (how === 'escape') await page.keyboard.press('Escape'); else await page.locator(how === 'cancel' ? '#cancel' : '#dialog-close').click();
  await sClosed();
  check(bodies.length === n0 && guard(E) === g0, `モーダルを${how === 'cancel' ? 'キャンセル' : how === 'close' ? '×' : 'Escape'}で閉じてもPOSTせず、DBは不変`);
  await openRel(btn(m['A/Vo']));
 }
 await page.locator('#sr-reason').fill('合成の理由：都合がつかなくなりました');
 let release; const gate = new Promise(r => { release = r; });
 await page.route(MINEGLOB, async route => { await gate; await route.continue(); });
 const dg = detailGets;
 await mSubmit.dblclick();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 await waitUntil(() => bodies.length >= n0 + 1, '取り消しの要求', 20000);
 await page.keyboard.press('Escape'); await sleep(250);
 check(await dlg.evaluate(d => d.open) && await mSubmit.isDisabled() && bodies.length === n0 + 1, '送信中：Escapeで閉じず、二重クリックでも要求は1回');
 release(); await sClosed(); await page.unroute(MINEGLOB); await refetched(dg);
 const b1 = bodies[n0];
 check(Object.keys(b1).sort().join() === 'operationId,phaseId,reason,slotIds,spectator' && GUID.test(b1.operationId) && b1.phaseId === ev.phaseId && JSON.stringify(b1.slotIds) === JSON.stringify([m['A/Vo']]) && b1.spectator === false && b1.reason === '合成の理由：都合がつかなくなりました', '本文は operationId・phaseId・slotIds（1枠）・spectator・reason だけ');
 const r1 = reqs(E);
 check(r1.length === 1 && r1[0].Status === 'Pending' && r1[0].UserId === ME && r1[0].Target === m['A/Vo'] && r1[0].Reason.includes('都合') && owner(m['A/Vo']) === ME && slfOps(E).length === 0, 'DB：申請は承認待ちで保存され、登録（枠）はまだ変わらない');
 check(await toastText() === '取り消しを申請しました', '成功のトースト「取り消しを申請しました」');
 await page.waitForFunction(() => document.querySelector('#self-release')?.textContent.includes('承認待ち'));
 const li1 = await items();
 check(li1.some(t => t.includes('A / Vo') && t.includes('承認待ち') && t.includes('申請を取り下げ')) && li1.some(t => t.includes('B / Gt') && t.includes('取り消しを申請')) && !(await page.locator('#self-release').innerHTML()).includes('都合'), '申請した枠は「承認待ち」と「申請を取り下げ」に変わり、他の枠はそのまま（理由は本人欄に出さない）');
 // 申請の取り下げ → もう一度申請
 await page.locator('#self-release button:has-text("申請を取り下げ")').click();
 await page.waitForFunction(() => !document.querySelector('#self-release')?.textContent.includes('承認待ち'));
 const r1b = reqs(E);
 check(r1b.length === 1 && r1b[0].Status === 'Cancelled' && r1b[0].Reason === '' && owner(m['A/Vo']) === ME, '申請を取り下げると Cancelled になり、理由は消え、登録は残る');
 await openRel(btn(m['A/Vo'])); await page.locator('#sr-reason').fill('合成の理由：もう一度申請します'); await mSubmit.click(); await sClosed();
 await page.waitForFunction(() => document.querySelector('#self-release')?.textContent.includes('承認待ち'));
 check(reqs(E).filter(x => x.Status === 'Pending').length === 1, '取り下げ後に、同じ枠をもう一度申請できる');
 // 注入：確定した失敗はモーダルを開いたまま表示し、成功を出さない。
 const stub = (status, data) => page.route(MINEGLOB, route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(data) }));
 const gB = guard(E);
 for (const [status, data, text] of [[409, { error: 'x', code: 'requestPending' }, 'すでに取り消しを申請'], [429, { error: 'x' }, '操作が多すぎます'], [403, { error: 'x' }, '権限']]) {
  await openRel(btn(m['B/Gt'])); await page.locator('#sr-reason').fill('合成の理由：失敗の確認'); await clearToast();
  await stub(status, data); await mSubmit.click(); await waitErr(text); await page.unroute(MINEGLOB);
  check((await mErr()).includes('申請は送っていません') && await dlg.evaluate(d => d.open) && await toastText() !== '取り消しを申請しました' && guard(E) === gB, `${status}${data.code ? ' ' + data.code : ''}：モーダルを開いたまま失敗を表示し、成功を出さない（DB不変）`);
  await mCancel.click(); await sClosed(); await sleep(300);
 }
 await openRel(btn(m['B/Gt'])); await page.locator('#sr-reason').fill('合成の理由：結果不明の確認'); const nU = bodies.length;
 await stub(500, { error: 'x' }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(MINEGLOB);
 await stub(200, { ok: true }); await mSubmit.click(); await waitErr('確認できません'); await page.unroute(MINEGLOB);
 check(bodies.length === nU + 2 && bodies[nU].operationId === bodies[nU + 1].operationId && reqs(E).filter(x => x.Target === m['B/Gt']).length === 0, '結果不明（500・形式違いの200）は成功と表示せず、同じ operationId で再送する');
 await mSubmit.click(); await sClosed();
 await page.waitForFunction(() => (document.querySelector('#self-release')?.textContent.match(/承認待ち/g) || []).length === 2);
 check(bodies[nU + 2].operationId === bodies[nU].operationId && reqs(E).filter(x => x.Target === m['B/Gt'] && x.Status === 'Pending').length === 1, '実サーバーへの再送は成功し、申請が1件保存される（同じ operationId）');

 // ================= 2. 担当管理者：申請の一覧・承認・却下 =================
 asAdmin();
 await open(E, T1);
 await page.waitForFunction(() => document.querySelector('#self-release-requests')?.textContent.includes('理由：'));
 const boxText = await page.locator('#self-release-requests').textContent();
 check(boxText.includes('取り消しの申請') && boxText.includes('合成の理由：もう一度申請します') && boxText.includes('合成の理由：結果不明の確認') && await page.locator('#self-release-requests button:has-text("承認して取り消す")').count() === 0 && await page.locator('#self-release-requests [data-self-decision="blocked"]').count() === 2, '管理者：自分自身の申請（理由つき2件）には、承認・却下のボタンを出さず断りの文だけを出す');
 // 自分の申請は判断できない（サーバーも断る）。以降の承認・却下の流れは、申請者と登録を別の人（OTHER）へ替えて、ほかの管理者の画面として検査する。
 sql.prepare('UPDATE SelfReleaseRequests SET UserId = ? WHERE EventId = ? AND UserId = ?').run(OTHER, E, ME);
 assign(ev, m['B/Gt'], OTHER); assign(ev, m['A/Vo'], OTHER);
 await open(E, T1);
 await page.waitForFunction(() => document.querySelector('#self-release-requests')?.textContent.includes('理由：') && document.querySelectorAll('#self-release-requests button').length === 4);
 const inboxBefore = get('SELECT COUNT(*) AS c FROM Messages').c;
 await page.locator('#self-release-requests tbody tr', { hasText: '結果不明の確認' }).locator('button:has-text("却下")').click();
 await page.waitForFunction(() => !document.querySelector('#self-release-requests')?.textContent.includes('結果不明の確認'));
 const rj = reqs(E).find(x => x.Target === m['B/Gt']);
 check(rj.Status === 'Rejected' && rj.Reason === '' && rj.DecidedBy === ME && owner(m['B/Gt']) === OTHER && slfOps(E).length === 0, '却下：状態は Rejected、理由は消え、登録は残る（枠・操作記録は不変）');
 await page.locator('#self-release-requests tbody tr', { hasText: 'もう一度申請します' }).locator('button:has-text("承認して取り消す")').click();
 await page.waitForFunction(() => !document.querySelector('#self-release-requests')?.textContent.includes('もう一度申請します'));
 const ap = reqs(E).find(x => x.Target === m['A/Vo'] && x.Status !== 'Cancelled') || {};
 const op = slfOps(E), au = rows("SELECT Action, ActorId FROM Audits WHERE Action = 'SongPartReleased' AND EntityId LIKE ?", '%' + m['A/Vo'] + '%');
 check(ap.Status === 'Approved' && ap.Reason === '' && owner(m['A/Vo']) === null && owner(m['B/Gt']) === OTHER && op.length === 1 && op[0].Kind === 'Release' && op[0].SubjectId === OTHER, '承認：その枠だけが空き、Approved・理由消去・操作記録（Release）が1件');
 check(get('SELECT COUNT(*) AS c FROM Messages').c >= inboxBefore + 2, '承認・却下の結果を申請者の受信箱へ入れる');
 asNormal();
 assign(ev, m['B/Gt'], null);

 // ================= 3. 受付期間外：申請ボタンを出さない =================
 assign(ev, m['A/Vo'], ME);
 sql.prepare('UPDATE Phases SET IsActive = 0 WHERE EventId = ?').run(E);
 sql.prepare("UPDATE Phases SET IsActive = 1 WHERE Id = (SELECT Id FROM Phases WHERE EventId = ? AND Kind = 'View' LIMIT 1)").run(E);
 await open(E, T1);
 check(await page.locator('#self-release').count() === 1 && await page.locator('#self-release [data-self-release]').count() === 0 && (await page.locator('#self-release-note').textContent()).includes('取り消しは申請できません'), '閲覧フェーズ：自分の登録は読めるが、申請ボタンは出さない');
 sql.prepare('UPDATE Phases SET IsActive = 0 WHERE EventId = ?').run(E);
 sql.prepare("UPDATE Phases SET IsActive = 1 WHERE Id = (SELECT Id FROM Phases WHERE EventId = ? AND Kind = 'Custom' ORDER BY SortOrder LIMIT 1)").run(E);

 // ================= 3a. 観覧のみ：承認なしで即時に取り消される =================
 assign(ev, m['A/Vo'], null);
 sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, ME, '2031-01-01T00:00:00.000Z', ME);
 await open(E, T1);
 check((await items()).length === 1 && (await items())[0].includes('観覧のみの申込み') && (await items())[0].includes('取り消す'), '観覧者：「観覧のみの申込み」と「取り消す」');
 await openRel(page.locator('#self-release [data-self-release="spectator"]'));
 check((await page.locator('#dialog-body').textContent()).includes('観覧のみの申込みを取り消しますか？') && (await page.locator('#dialog-body').textContent()).includes('承認なしで'), '取り消しモーダル：観覧のみの申込みは承認なしで取り消される旨');
 check(await page.locator('#sr-reason').count() === 0 && !(await page.locator('#dialog-body').textContent()).includes('理由'), '観覧のみの取り消しは、承認する人がいないので理由の入力を求めない');
 const nS = bodies.length;
 await mSubmit.click(); await sClosed();
 const bS = bodies[nS];
 check(bS.spectator === true && bS.slotIds.length === 0 && bS.reason === '' && specs(E).length === 0 && !reqs(E).some(x => x.Target === 'spectator' && x.Status === 'Pending')
   && rows("SELECT Kind FROM RegistrationOperations WHERE EventId = ? AND Id LIKE 'slf:%' AND Kind = 'RemoveSpectator'", E).length === 1, '観覧の取り消し：本文は spectator=true。承認なしで観覧の申込みが消え、承認待ちは残らず、RemoveSpectator の操作記録が1件');
 asNormal();

 // ---- 本人の画面の注意書き：何が起きたかがそのまま分かる文（代理の登録・回答は操作した管理者の名前、解除・承認された取り消しは名前なし） ----
 {
  const ph = get('SELECT Id FROM Phases WHERE EventId = ? AND Kind = ? LIMIT 1', E, 'Custom').Id, at = n => '2031-01-0' + n + 'T00:00:00.0000000+00:00';
  const ins = sql.prepare('INSERT INTO RegistrationOperations (Id, EventId, ActorId, SubjectId, PhaseId, Kind, Reason, At, RequestHash, ResultJson) VALUES (?,?,?,?,?,?,?,?,?,?)');
  ins.run('pn-register', E, OTHER, ME, ph, 'Register', '', at(1), 'h1', '{}'); ins.run('pn-answers', E, OTHER, ME, ph, 'Answers', '', at(2), 'h2', '{"changed":1}');
  ins.run('pn-release', E, OTHER, ME, ph, 'Release', '', at(3), 'h3', '{}'); ins.run('pn-spec', E, OTHER, ME, ph, 'RemoveSpectator', '', at(4), 'h4', '{}');
  asNormal(); await open(E, T1);
  const t = await page.locator('#proxy-changes').innerText().catch(() => '');
  const other = get('SELECT DisplayName FROM AspNetUsers WHERE Id = ?', OTHER).DisplayName;
  check(t.includes('管理者（' + other + '）が、あなたの代わりに設問の回答を更新しました') && !t.includes('演奏パートを登録しました'), '本人の注意書きは最新3件まで（古い代理の登録は外れる）。代理の回答は操作した管理者の名前つき');
  sql.prepare("DELETE FROM RegistrationOperations WHERE Id IN ('pn-register','pn-answers')").run(); await open(E, T1);
  const t2 = await page.locator('#proxy-changes').innerText().catch(() => '');
  check(t2.includes('管理者が、あなたの演奏パートの登録を解除しました') && t2.includes('管理者が、あなたの観覧のみの申込みを解除しました') && !t2.includes(other) && !t2.includes('変更しました'), '本人の注意書き：管理者の解除は名前を出さず、演奏パート・観覧のみを区別して書く');
  sql.prepare("DELETE FROM RegistrationOperations WHERE Id IN ('pn-release','pn-spec')").run();
  ins.run('pn-self', E, OTHER, ME, ph, 'Release', '', at(5), 'h5', '{}'); sql.prepare("UPDATE RegistrationOperations SET Id = 'slf:pn-self/0' WHERE Id = 'pn-self'").run();
  ins.run('pn-ans2', E, OTHER, ME, ph, 'Answers', '', at(6), 'h6', '{"changed":1}'); await open(E, T1);
  const t3 = await page.locator('#proxy-changes').innerText().catch(() => '');
  check(t3.includes('あなたの取り消しの申請が承認され、登録を取り消しました') && t3.includes('管理者（' + other + '）が、あなたの代わりに設問の回答を更新しました'), '本人の注意書き：承認された取り消しは「申請が承認され、登録を取り消しました」。代理の回答は操作した管理者の名前つき');
  sql.prepare("DELETE FROM RegistrationOperations WHERE Id IN ('slf:pn-self/0','pn-ans2')").run();
 }

 // ================= 3b. 画面を開いた後に許可が外された：実サーバーの409 selfReleaseDisabled =================
 sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, ME, '2031-01-01T00:00:00.000Z', ME);
 await open(E, T1);
 await openRel(page.locator('#self-release [data-self-release="spectator"]'));
 sql.prepare('UPDATE SessionEvents SET SelfReleaseAllowed = 0 WHERE Id = ?').run(E);
 const gD = guard(E), nD = bodies.length, rq = reqs(E).length;
 await mSubmit.click(); await waitErr('運営へご相談ください');
 check((await mErr()).includes('申請は送っていません') && await mSubmit.isDisabled() && specs(E).length === 1 && guard(E) === gD && reqs(E).length === rq && bodies.length === nD + 1, '実サーバー409 selfReleaseDisabled：「運営へご相談ください」。申請は作らず、再送ボタンは無効');
 const dgD = detailGets;
 await mCancel.click(); await sClosed(); await refetched(dgD);
 check(await page.locator('#self-release').count() === 0 && (await page.locator('#entry-scope').textContent()).includes('登録後のキャンセルは運営へご相談ください'), '閉じると詳細を取り直し、申請ボタンが消えて「運営へご相談ください」の案内に戻る');
 sql.prepare('UPDATE SessionEvents SET SelfReleaseAllowed = 1 WHERE Id = ?').run(E);
 await setBy(false);
 const sa2 = settingAudits(E);
 check(allowedDb(E) === 0 && sa2.length === 2 && sa2[1].Detail === '本人による登録の取り消し：許可する → 許可しない', 'DB：概要の保存で許可しないへ戻り、監査（許可する → 許可しない）');
 await open(E, T1);
 check(await page.locator('#self-release').count() === 0 && (await page.locator('#entry-scope').textContent()).includes('運営へご相談ください'), '許可しないにすると、自分の登録の申請ボタンが消え、案内が戻る');
 asNormal();
 sql.prepare('DELETE FROM EventSpectators WHERE EventId = ? AND UserId = ?').run(E, ME);

 // ================= 3z. 承認待ちボックス（全体管理者）：本人による取り消しの申請が出て、そこから承認できる =================
 {
  const ID = 'sr-box-request-1', now = Math.floor(Date.now() / 1000);
  sql.prepare("UPDATE SelfReleaseRequests SET Status = 'Cancelled', Reason = '', DecidedAt = 1 WHERE Status = 'Pending'").run();
  sql.prepare('INSERT INTO SelfReleaseRequests (Id, EventId, UserId, Target, Reason, Status, CreatedAt) VALUES (?,?,?,?,?,?,?)').run(ID, E, OTHER, 'spectator', '合成の理由<b>です</b>', 'Pending', now - 30);
  asAdmin();
  const api = await apiGet('/api/ui/administration/approvals'), cnt = await apiGet('/api/ui/administration/approvals/count');
  const it = api.items.find(x => x.id === ID);
  check(!!it && it.kind === 'selfRelease' && it.eventId === E && it.what === '観覧の申込み' && it.text === '合成の理由<b>です</b>' && cnt.count >= 1, '承認待ちボックスのAPIに、本人による取り消しの申請（イベント・対象・理由つき）が出て、件数にも入る');
  await page.goto(base + '/#/admin/approvals'); await page.reload(); await page.waitForSelector('#approval-list');
  const row = page.locator('#approval-list .approval-open[data-id="' + ID + '"]');
  check(await row.count() === 1 && (await page.locator('#approval-list li[data-id="' + ID + '"] .badge').innerText()) === '登録の取り消しの申請', '承認待ちボックスの一覧に出る（種類の表示つき）');
  await row.click(); await page.locator('#approval-dialog').waitFor();
  const dt = await page.locator('#approval-dialog').innerText();
  check(dt.includes('観覧の申込み') && dt.includes('合成の理由<b>です</b>') && await page.locator('#approval-dialog b').count() === 0, 'モーダルに対象と理由をテキストとして表示する（HTMLとして解釈しない）');
  await page.locator('#approval-dialog [data-decision="approve"]').click();
  await page.waitForSelector('#approval-notice');
  const st = get('SELECT Status, Reason, DecidedBy FROM SelfReleaseRequests WHERE Id = ?', ID);
  check(st.Status === 'Approved' && st.Reason === '' && st.DecidedBy === ME && await page.locator('#approval-list .approval-open[data-id="' + ID + '"]').count() === 0, 'ボックスから承認でき、申請は承認済み（理由は消去）になり一覧から消える');
  // 自分自身の申請：一覧には出るが、承認も却下もできない（ボタンを出さず、サーバーも409 selfDecision）。
  {
   const OWN = 'sr-box-request-own';
   // ほかに承認できる管理者（有効な全体管理者）がいるあいだは、自分の申請は承認も却下もできない。
   sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1, Enabled = 1, EmailConfirmed = 1 WHERE Id = ?').run(OTHER);
   sql.prepare('INSERT INTO SelfReleaseRequests (Id, EventId, UserId, Target, Reason, Status, CreatedAt) VALUES (?,?,?,?,?,?,?)').run(OWN, E, ME, 'spectator', '自分の合成の理由', 'Pending', now - 25);
   await page.reload(); await page.waitForSelector('#approval-list');
   const ownApi = (await apiGet('/api/ui/administration/approvals')).items.find(x => x.id === OWN);
   await page.locator('#approval-list .approval-open[data-id="' + OWN + '"]').click(); await page.locator('#approval-dialog').waitFor();
   check(ownApi && ownApi.own === true && await page.locator('#approval-dialog [data-decision]').count() === 0 && await page.locator('#approval-dialog [data-self-decision="blocked"]').count() === 1, '自分自身の取り消しの申請は、承認待ちボックスのモーダルに承認・却下を出さず断りの文だけを出す');
   const dr = await apiPost('/api/ui/events/' + E + '/my-release-requests/' + OWN + '/decision', { approve: true }), direct = { s: dr.status(), b: await dr.json().catch(() => null) };
   check(direct.s === 409 && direct.b && direct.b.code === 'selfDecision' && get('SELECT Status FROM SelfReleaseRequests WHERE Id = ?', OWN).Status === 'Pending', '直接APIを呼んでも自分の申請は判断できない（409 selfDecision・申請は確認待ちのまま）');
   await page.keyboard.press('Escape');
   // QEX3=B：ほかに承認できる管理者がいなければ、承認だけ自分でできる（却下はできない）。履歴に「自己承認（ほかに承認者なし）」。
   sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(OTHER);
   await page.reload(); await page.waitForSelector('#approval-list');
   const soleApi = (await apiGet('/api/ui/administration/approvals')).items.find(x => x.id === OWN);
   await page.locator('#approval-list .approval-open[data-id="' + OWN + '"]').click(); await page.locator('#approval-dialog').waitFor();
   check(soleApi && soleApi.own === true && soleApi.selfApprovable === true && await page.locator('#approval-dialog [data-self-decision="sole"]').count() === 1 && await page.locator('#approval-dialog [data-decision="approve"]').count() === 1 && await page.locator('#approval-dialog [data-decision="reject"]').count() === 0, 'ほかに承認できる管理者がいなければ、自分の取り消しの申請は「自己承認して取り消す」だけが出る（却下は出ない）');
   const rj = await apiPost('/api/ui/events/' + E + '/my-release-requests/' + OWN + '/decision', { approve: false });
   check(rj.status() === 409 && get('SELECT Status FROM SelfReleaseRequests WHERE Id = ?', OWN).Status === 'Pending', '自己承認の例外でも、自分の申請の却下は409 selfDecision（確認待ちのまま）');
   await page.locator('#approval-dialog [data-decision="approve"]').click();
   await page.waitForSelector('#approval-notice');
   const soleRec = get("SELECT Summary, ApplicantId, ReviewerId, Result FROM ApprovalRecords WHERE RequestId = ?", OWN);
   check(get('SELECT Status FROM SelfReleaseRequests WHERE Id = ?', OWN).Status === 'Approved' && soleRec && soleRec.Result === 'Approved' && soleRec.ApplicantId === ME && soleRec.ReviewerId === ME && soleRec.Summary.includes('自己承認（ほかに承認者なし）'), '自己承認すると、申請は承認済みになり、承認の履歴に「自己承認（ほかに承認者なし）」と残る');
  }
  // 担当管理者（全体管理者でない）：自分が担当するイベントの取り消しの申請だけが見える。
  const ID2 = 'sr-box-request-2';
  sql.prepare("INSERT INTO SelfReleaseRequests (Id, EventId, UserId, Target, Reason, Status, CreatedAt) VALUES (?,?,?,?,?,?,?)").run(ID2, E, OTHER, 'spectator', '二件目の理由', 'Pending', now - 20);
  sql.prepare("INSERT INTO AccountDeletionRequests (Id, UserId, Reason, Status, CreatedAt) VALUES (?,?,?,?,?)").run('sr-box-del', OTHER, '削除の理由', 'Pending', now - 10);
  asNormal();
  sql.prepare('DELETE FROM EventAdmins WHERE UserId = ?').run(ME);
  sql.prepare('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)').run(E, ME, '2026-12-29T00:00:00.0000000+00:00');
  const isMgr = sql.prepare('SELECT COUNT(*) AS n FROM EventAdmins WHERE EventId = ? AND UserId = ?').get(E, ME).n === 1;
  const mApi = await apiGet('/api/ui/administration/approvals'), mCnt = await apiGet('/api/ui/administration/approvals/count');
  check(isMgr && mApi.items.length === 1 && mApi.items[0].id === ID2 && mApi.items[0].kind === 'selfRelease' && mCnt.count === 1, '担当管理者には、担当イベントの取り消しの申請だけが一覧・件数に出る（アカウント削除など全体管理者だけの申請は出ない）');
  const sess = await apiGet('/api/auth/session');
  check(sess.isAdmin === false && sess.managesEvents === true, 'セッションに「担当するイベントがある」ことだけを示す（権限の詳細は出さない）');
  await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
  check(await page.locator('#header-drawer a[href="#/admin/approvals"]').count() === 1, '担当管理者のメニューに承認待ちボックスが出る');
  // 担当でなくなると、一覧も件数も403（存在を見せない）。
  sql.prepare('DELETE FROM EventAdmins WHERE UserId = ?').run(ME);
  await page.waitForTimeout(61000); // 承認待ちボックスのAPIの頻度制限（1分あたり）を、ここまでの操作で使い切らないようにする
  const noApi = await page.evaluate(async () => { const a = await fetch('/api/ui/administration/approvals', { credentials: 'same-origin' }), b = await fetch('/api/ui/administration/approvals/count', { credentials: 'same-origin' }); return [a.status, b.status]; });
  check(noApi.join() === '403,403', '担当イベントが無い通常の利用者は、承認待ちボックスのAPIが403');
  sql.prepare("UPDATE SelfReleaseRequests SET Status = 'Cancelled', Reason = '', DecidedAt = 1 WHERE Id = ?").run(ID2);
  sql.prepare("DELETE FROM AccountDeletionRequests WHERE Id = 'sr-box-del'").run();
  asNormal();
 }

 // ================= 3y. 兼務の例外の申請（QRQ19）：本人が理由を書いて申請し、管理者が承認する =================
 {
  asNormal();
  // 承認待ちボックスの読取は1分20回まで。件数は 3z で実サーバーの値を確かめ済みなので、ここではメニューの件数の読取だけ固定の応答にして回数を使わない。
  const COUNT = '**/api/ui/administration/approvals/count';
  await page.route(COUNT, route => route.fulfill({ status: 200, contentType: 'application/json', body: '{"count":0}' }));
  const T = NAME + '兼務', X = await mkEvent(T, true), pe = id => get('SELECT * FROM PartExceptionRequests WHERE Id = ?', id), all = () => rows('SELECT * FROM PartExceptionRequests WHERE EventId = ? ORDER BY CreatedAt, rowid', X.E);
  assign(X, X.m['A/Vo'], ME); assign(X, X.m['B/Vo'], OTHER);
  const REASON = '合成の兼務理由<b>です</b>';
  const askFor = async slot => { await page.locator('.cell.empty[data-slot="' + slot + '"]').click(); await page.locator('#apply-parts').click(); await page.locator('#part-exception-open').waitFor(); };
  await open(X.E, T);
  check(await page.locator('#part-exception-open').count() === 0 && await page.locator('#part-exception-requests h4').count() === 0, '兼務の例外：断られる前は申請のボタンを出さず、申請が無ければ参加者に欄を出さない');
  await askFor(X.m['A/Cho']);
  check((await page.locator('#entry-error').textContent()).includes('楽器1つ＋VoまたはCho') && owner(X.m['A/Cho']) === null, '兼務の制限で断られたあとに「理由を書いて兼務を申請」が出る（登録はされていない）');
  await page.locator('#part-exception-open').click(); await page.locator('#part-exception-dialog[open]').waitFor();
  await page.locator('#part-exception-reason').fill('短い'); await page.locator('#part-exception-submit').click();
  check((await page.locator('#part-exception-error').textContent()).includes('3〜500字') && all().length === 0, '理由が短いと送らない');
  await page.locator('#part-exception-reason').fill(REASON);
  // 結果不明（応答だけ失われる）→同じ操作として再送し、二重に申請しない
  await page.route('**/part-exception-requests', async route => { if (route.request().method() !== 'POST') return route.continue(); await route.fetch(); await route.abort(); }, { times: 1 });
  await page.locator('#part-exception-submit').click(); await page.waitForFunction(() => document.querySelector('#part-exception-error').textContent.includes('確認できません'));
  const g1 = guard(X.E);
  await page.locator('#part-exception-submit').click(); await page.locator('#part-exception-dialog').waitFor({ state: 'detached' });
  await page.locator('#part-exception-requests tbody tr').waitFor();
  const own = page.locator('#part-exception-requests tbody tr');
  check(all().length === 1 && all()[0].Status === 'Pending' && all()[0].Reason === REASON && guard(X.E) === g1 && (await own.textContent()).includes('A / Cho') && (await own.textContent()).includes('申請中（承認待ち）'), '結果不明の再送でも申請は1件。登録・枠・操作記録は変わらず、自分の申請として表示する');
  await own.getByRole('button', { name: /申請を取り下げ/ }).click(); await waitUntil(() => all()[0].Status === 'Cancelled', '取り下げ', 20000);
  await page.waitForFunction(() => !document.querySelector('#part-exception-requests tbody tr'));
  check(all()[0].Reason === '' && owner(X.m['A/Cho']) === null, '取り下げると一覧から消え、理由も消える');

  // 管理者：イベントの画面（ほかの人の申請を却下・自分の申請は判断できない）と、承認待ちボックス（承認）
  const now = Math.floor(Date.now() / 1000), put = (id, user, slot, at) => sql.prepare('INSERT INTO PartExceptionRequests (Id, EventId, UserId, SlotId, Reason, Status, CreatedAt) VALUES (?,?,?,?,?,?,?)').run(id, X.E, user, slot, REASON, 'Pending', now - at);
  put('per-ui-1', OTHER, X.m['B/Cho'], 30); put('per-ui-own', ME, X.m['A/Cho'], 20);
  asAdmin(); await open(X.E, T); await page.locator('#part-exception-requests tbody tr').first().waitFor();
  const tr1 = page.locator('[data-part-exception="per-ui-1"]'), trOwn = page.locator('[data-part-exception="per-ui-own"]');
  check((await tr1.textContent()).includes(REASON) && await page.locator('#part-exception-requests b').count() === 0 && await tr1.getByRole('button').count() === 2 && (await trOwn.textContent()).includes('承認も却下もできません') && await trOwn.getByRole('button').count() === 1, '管理者の一覧：理由は文字のまま表示し、自分の申請には承認・却下を出さない（取り下げだけ）');
  await tr1.getByRole('button', { name: /却下/ }).click(); await waitUntil(() => pe('per-ui-1').Status === 'Rejected', '却下', 20000);
  check(owner(X.m['B/Cho']) === null && pe('per-ui-1').Reason === '', '却下すると登録は変わらず、理由は消える');
  put('per-ui-2', OTHER, X.m['B/Cho'], 10);
  await page.goto(base + '/#/admin/approvals/partException/per-ui-2'); await page.locator('#approval-dialog').waitFor();
  const boxText = await page.locator('#approval-dialog').innerText();
  check(boxText.includes('兼務の例外の申請') && boxText.includes('B：Cho') && boxText.includes(REASON) && await page.locator('#approval-list .approval-open[data-kind="partException"]').count() === 2, '通知のリンクから承認待ちボックスの該当の申請が直接開き、曲・パート・理由が出る');
  await page.locator('#approval-dialog [data-decision="approve"]').click(); await page.waitForSelector('#approval-notice');
  check((await page.locator('#approval-notice').textContent()).includes('パートを登録しました') && owner(X.m['B/Cho']) === OTHER && owner(X.m['B/Vo']) === OTHER && pe('per-ui-2').Status === 'Approved' && pe('per-ui-2').DecidedBy === ME, 'ボックスから承認すると、申請した人に登録される');
  await page.locator('#approval-list .approval-open[data-id="per-ui-own"]').click(); await page.locator('#approval-dialog').waitFor();
  check(await page.locator('#approval-dialog [data-decision]').count() === 0 && await page.locator('#approval-dialog [data-self-decision="blocked"]').count() === 1, 'ボックスでも自分の申請は承認・却下できない');
  await page.keyboard.press('Escape');
  sql.prepare("UPDATE PartExceptionRequests SET Status = 'Cancelled', Reason = '', DecidedAt = 1 WHERE Id = 'per-ui-own'").run();
  await page.unroute(COUNT); asNormal(); await open(E, T1);
 }

 // ================= 4. 保存・表示の安全 =================
 const html = await page.locator('#app').innerHTML();
 check(!html.includes(meRow.Email) && !html.includes(otherRow.Email) && !logs.some(t => t.includes(meRow.Email) || t.includes(otherRow.Email)), '画面・ログにメールを出さない');
 const store = await page.evaluate(() => JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage), document.cookie]));
 check(!bodies.some(b => store.includes(b.operationId) || (b.reason !== '' && store.includes(b.reason))) && !store.includes('slf:') && !store.includes('srr:') && !store.includes('合成の理由'), '端末ストレージ（localStorage・sessionStorage・Cookie）へ操作番号・申請の理由・申請IDを残さない（イベントIDは選択タブの記憶に使うので対象外）');
}
module.exports = run;
