'use strict';
// 日次バックアップの管理画面（イベント詳細の運営タブ「バックアップ」。PR6）の実ブラウザー検査。SEM_FOCUSED_BACKUP_SCREEN=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（バックアップ先は未構成＝disabled）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実volume・実機は使わない。
// 時刻設定（GET／POST /api/ui/admin/backup-schedule）は実サーバー・合成DBへ本当に保存して確かめる。手動バックアップ（GET／POST /api/ui/admin/backup-runs）は、実行部が未構成の製品ホストでは実行できないため、
// 成功・失敗・冷却・429・202・通信失敗などの応答を page.route で差し替えて画面の扱いを確かめる（実バックアップの作成・保持は tests/Sem.EventAdmin.Checks が検査する。ここでは作成しない）。
// 役割（全体管理者／担当管理者／一般）は合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。demo は固定mockの別ホストで、タブもAPIも無いことを確かめる。
// 確認できること／できないことは docs/ui/BACKUP-SCREEN-CONNECTION.ja.md に記す。実バックアップの作成・実volume・NAS・実機・人の受入はここでは確認しない。
const crypto = require('node:crypto');
const NAME = '合成バックアップ画面センチネル';
const ME = 'synthetic-user';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const TAB = '[data-ops-tab="backup"]', PANE = '[data-ops-pane="backup"]';

async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 // イベントページの非表示（修正事項に無い、サービス全体のバックアップの区画）を、この検査では外して、残してあるコードの動作を確かめる。既定で隠れていることは別に確かめる。
 await page.addInitScript(() => { document.addEventListener('DOMContentLoaded', () => { const st = document.createElement('style'); st.id = 'test-show-unlisted'; st.textContent = 'body #backup-retention, body #backup-auto, body #backup-list, body #backup-manual { display: revert !important; }'; document.head.append(st); }); });
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('日次バックアップ画面: 役割別のタブ・時刻設定（実保存）・手動実行（成功・失敗・冷却・429・202・冪等再送）・保管一覧と自動の最終結果（各state・失敗・読取回数）・未構成・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);

 // ---- 記録（通信・画面のログ） ----
 const calls = { runsGet: 0, runsPost: [], schedGet: 0, schedPost: [], listGet: 0, listOther: 0 };
 const logs = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (u.pathname === '/api/ui/admin/backup-runs') { if (r.method() === 'GET') calls.runsGet++; else calls.runsPost.push(r.postData() || ''); }
  else if (u.pathname === '/api/ui/admin/backups') { if (r.method() === 'GET') calls.listGet++; else calls.listOther++; }
  else if (u.pathname === '/api/ui/admin/backup-schedule') { if (r.method() === 'GET') calls.schedGet++; else calls.schedPost.push(r.postData() || ''); }
 });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { const real = Date.now.bind(Date); window.__skew = 0; Date.now = () => real() + window.__skew; }); // 冷却（10分）の経過は時計を進めて確かめる（実時間は待たない）
 const skew = ms => page.evaluate(m => { window.__skew += m; }, ms);
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、直近61秒の件数が上限に近いときだけ待つ（画面の読込みは詳細・表示設定・未読数・セッションなど約6件）。
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/') && !u.pathname.startsWith('/api/ui/admin/backup')) readStamps.push(Date.now()); });
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 const reset = () => { calls.runsGet = 0; calls.runsPost.length = 0; calls.schedGet = 0; calls.schedPost.length = 0; calls.listGet = 0; calls.listOther = 0; };
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 応答の差し替え。キューの先頭から1回ずつ消費し、空なら既定（runsDefault があればそれ・無ければ本物へ通す） ----
 const now = () => Math.floor(Date.now() / 1000);
 const idle = (cooldown = 0, last = null) => ({ status: 200, body: { state: 'idle', cooldownRemainingSeconds: cooldown, lastManual: last } });
 const okRun = { status: 200, body: { state: 'completed', result: 'ok', at: now(), name: 'manual-20261208-120000', bytes: 3145728, seconds: 4 } };
 const failRun = (code, status = 500) => ({ status, body: { error: 'x', code, state: 'failed', result: code, at: now() } });
 let runsDefault = null;
 // 保管一覧（GET /api/ui/admin/backups）。既定は全体管理者向けの「ready・空・nextAuto（翌日03:30 JST・当日分作成済み）」。'pass' で実サーバーへ通す（実サーバーはバックアップ先なし＝disabled）。
 const jstNext = minutes => (Math.floor((now() + 32400) / 86400) + 1) * 86400 - 32400 + minutes * 60;
 const nextAuto = (minutes = 210, at = jstNext(minutes), todayDone = true) => ({ at, timeOfDayMinutesJst: minutes, todayDone });
 const listOk = (over = {}) => ({ status: 200, body: { state: 'ready', items: [], truncated: false, lastAuto: null, consecutiveFailures: 0, nextAuto: nextAuto(), ...over } });
 const runsGetPlan = [], runsPostPlan = [], schedGetPlan = [], schedPostPlan = [], listGetPlan = [];
 let listDefault = listOk();
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 const handler = (getPlan, postPlan, dflt) => async route => {
  const plan = route.request().method() === 'GET' ? getPlan : postPlan, a = plan.shift();
  if (a === 'abort') return route.abort('failed');
  if (a === 'passThenAbort') { await route.fetch(); return route.abort('failed'); } // サーバーは処理したが応答が届かない
  if (a && a !== 'pass') return answer(route, a);
  const d = route.request().method() === 'GET' ? dflt() : null;
  if (d && a !== 'pass') return answer(route, d);
  return route.fallback();
 };
 await page.route('**/api/ui/admin/backup-runs', handler(runsGetPlan, runsPostPlan, () => runsDefault));
 await page.route('**/api/ui/admin/backup-schedule', handler(schedGetPlan, schedPostPlan, () => null));
 await page.route('**/api/ui/admin/backups', handler(listGetPlan, [], () => listDefault));

 // ---- 合成データ ----
 const mkEvent = async title => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] });
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [song('k0', 'A')], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 const asGlobal = () => { run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const asEventAdmin = E => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E, ME, '2031-01-01T00:00:00.000Z'); };
 const asGeneral = () => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const stored = () => get('SELECT TimeOfDayMinutesJst AS m, Version AS v FROM BackupSchedules WHERE Id = 1');

 // ---- 画面操作 ----
 const open = async E => { await rbudget(); await page.evaluate(() => { try { sessionStorage.removeItem('sem-event-tabs-v1'); } catch {} }); /* 運営タブの選択の記憶（T53）が読込み時にタブを開いて失敗の注入を消費しないよう、毎回消す */ if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(250); };
 const openTab = async () => { await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector(PANE + ':not([hidden])'); };
 const openTabAdmin = async () => { await openTab(); await page.waitForFunction(() => document.querySelector('#backup-schedule-form,#retry-backup-schedule,#backup-schedule-forbidden')); };
 const text = sel => page.locator(sel).first().evaluate(e => e.textContent.replace(/\s+/g, ' ').trim());
 const paneText = () => page.locator(PANE).evaluate(e => e.innerText.replace(/\s+/g, ' ').trim());
 const runStatus = () => text('#backup-run-status');
 const schedStatus = () => text('#backup-schedule-status');
 const click = async () => { await page.locator('#backup-run').click(); };
 const settled = () => page.waitForFunction(() => { const b = document.querySelector('#backup-run'); return b && b.textContent === '今すぐバックアップを作成'; });
 const noteWait = sel => page.waitForFunction(s => document.querySelector(s)?.textContent.length > 0, sel);
 const lastBody = () => JSON.parse(calls.runsPost[calls.runsPost.length - 1]);
 const lastSched = () => JSON.parse(calls.schedPost[calls.schedPost.length - 1]);

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const E = await mkEvent(NAME);
 lap('準備');

 // ---- 1 一般の利用者：タブを出さず、バックアップのAPIも呼ばない ----
 asGeneral(); reset(); runsDefault = idle();
 await open(E); await page.waitForTimeout(800);
 check(await page.locator(TAB + ',' + PANE + ',#backup-run').count() === 0 && calls.runsGet === 0 && calls.schedGet === 0 && calls.listGet === 0 && calls.runsPost.length === 0 && calls.schedPost.length === 0, '一般の利用者にはバックアップのタブを出さず、状態・時刻・一覧・実行のAPIも呼ばない');

 // ---- 2 未接続（実サーバー：バックアップ先なし＝disabled）：全体管理者にもタブを出さない ----
 asGlobal(); reset(); runsDefault = null;
 await open(E); await page.waitForFunction(() => document.querySelector('.event-tabs')); await page.waitForTimeout(800);
 check(calls.runsGet === 1 && await page.locator(TAB + ',' + PANE).count() === 0 && calls.schedGet === 0 && calls.listGet === 0, 'バックアップ先が未構成（実サーバーの disabled）ならタブを出さない（未接続を成功・待機に見せない）。状態GETは1回・時刻GETなし');
 const realGet = await (await context.request.get(base + '/api/ui/admin/backup-runs')).json();
 check(realGet.state === 'disabled', '実サーバーの状態は disabled（この検査の前提）');
 const realList = await (await context.request.get(base + '/api/ui/admin/backups')).json();
 check(realList.state === 'disabled' && Array.isArray(realList.items) && realList.items.length === 0 && realList.lastAuto === null && realList.consecutiveFailures === 0, '実サーバーの保管一覧は disabled・空・lastAuto なし（バックアップ先が未構成のとき nextAuto は無い。画面の前提）');
 runsGetPlan.push({ status: 200, body: { state: 'disabled', cooldownRemainingSeconds: 0, lastManual: null } }); await open(E); await page.waitForTimeout(500);
 check(await page.locator(TAB).count() === 0, '状態が disabled（未構成）ならタブを出さない');
 for (const s of [403, 404]) { runsGetPlan.push({ status: s, body: { error: 'x' } }); await open(E); await page.waitForTimeout(500); check(await page.locator(TAB).count() === 0, '状態の取得が' + s + 'ならタブを出さない'); }
 lap('未接続');

 // ---- 3 全体管理者：タブ・表示・文言（接続済み状態を注入） ----
 reset(); runsDefault = idle();
 await open(E);
 check(await page.locator(TAB).count() === 1 && (await page.locator(TAB).textContent()) === 'バックアップ' && calls.runsGet === 1 && calls.schedGet === 0 && calls.listGet === 0, '全体管理者にだけタブが出る。タブを開くまで時刻・一覧は読まない（時刻GET 0回・一覧GET 0回・状態GET 1回）');
 const meta = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="backup"]'), p = document.querySelector('[data-ops-pane="backup"]'); return { role: t.getAttribute('role'), sel: t.getAttribute('aria-selected'), ctl: document.getElementById(t.getAttribute('aria-controls')) === p, label: p.getAttribute('aria-labelledby') === t.id, hidden: p.hidden && p.getAttribute('aria-hidden') === 'true', role2: p.getAttribute('role'), cls: p.className, tag: t.tagName + p.tagName, last: t.parentElement.lastElementChild === t, nav: t.parentElement.className }; });
 check(meta.role === 'tab' && meta.sel === 'false' && meta.ctl && meta.label && meta.hidden && meta.role2 === 'tabpanel' && meta.cls === 'panel operations-pane' && meta.tag === 'BUTTONSECTION' && meta.last && /subtabs/.test(meta.nav), 'タブ・パネルは mock の運営タブ規約（button[role=tab][data-ops-tab]／section.panel.operations-pane[data-ops-pane]）のまま');
 await openTabAdmin();
 check(calls.schedGet === 1 && calls.listGet === 1, 'タブを開くと時刻と保管一覧を1回ずつだけ読む');
 const pane = await paneText();
 check(/自動バックアップは直近7回分を保管/.test(pane) && /手動バックアップは作成から180日で自動的に期限切れ/.test(pane) && /次回の自動実行：\d+月\d+日 03:30（JST）（当日分は作成済み）/.test(pane) && /初期値。まだ保存されていません/.test(pane) && /日次ダイジェスト（08:00 JST）と重ねない/.test(pane), '保持（自動7回分・手動180日）・次回の自動実行（一覧の nextAuto。JST）・注意文を出す');
 check(!/まだこの画面へ接続していません/.test(pane) && /自動バックアップの最終結果：記録はありません/.test(pane) && /保管中のバックアップはありません/.test(pane) && /最後の手動バックアップ：記録はありません/.test(pane) && !/成功/.test(pane), '自動の最終結果・保管一覧は接続済み。記録なし・空を成功にしない');
 check(await page.locator(PANE + ' button').evaluateAll(bs => bs.map(b => b.textContent)).then(t => JSON.stringify(t) === JSON.stringify(['時刻を保存', '一覧を再読み込み', '今すぐバックアップを作成'])), '操作は「時刻を保存」「一覧を再読み込み」「今すぐバックアップを作成」だけ（削除・復元・自動の停止を置かない）');
 check(!/localhost|https?:|\/|[A-Za-z]:\\|@example/.test(await page.locator(PANE).evaluate(e => e.innerText.replace(/\d{1,2}\/\d{1,2}\/\d{4}|\d{4}\/\d{2}\/\d{2}/g, '').replace(/\d+\/\d+/g, ''))), '画面にパス・URL・メールを出さない');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForTimeout(200);
 check(calls.schedGet === 1 && calls.runsGet === 1 && calls.listGet === 1, 'タブの切替・再選択では取り直さない（時刻・状態・一覧）');
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('.stats, #new-event, table'); await page.evaluate(e => { location.hash = '#/events/' + e; }, E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300);
 check(await page.locator(TAB).count() === 1 && calls.runsGet === 1 && calls.listGet === 1, 'イベント詳細を開き直しても状態・一覧は読み直さない（イベント系の読取の窓を使わない。同じページの間はメモリで使い回す）');
 await openTab(); await page.waitForSelector('#backup-time');
 check(calls.listGet === 1 && /自動バックアップの最終結果：記録はありません/.test(await paneText()), '開き直してタブを開いても（約60秒以内は）一覧を読み直さず、メモリの内容を出す'); // 以降は時刻の保存の検査のため、時刻（GET）を読み直してタブを開いておく
 lap('表示');

 // ---- 4 時刻の保存（実サーバー・合成DB） ----
 await page.locator('#backup-time').fill('04:15'); await page.locator('#backup-schedule-save').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(calls.schedPost.length === 1 && lastSched().timeOfDayMinutesJst === 255 && lastSched().expectedVersion === 0 && GUID.test(lastSched().operationId) && JSON.stringify(Object.keys(lastSched()).sort()) === '["expectedVersion","operationId","timeOfDayMinutesJst"]', '保存：分（04:15＝255）・版0・GUIDの操作番号だけを送る');
 check(stored().m === 255 && stored().v === 1 && /次回の自動実行：\d+月\d+日 04:15（JST）/.test(await text('#backup-next')) && /（最終更新 /.test(await text('#backup-current')) && !/初期値/.test(await text('#backup-current')), '合成DBへ保存され（255分・版1）、次回の自動実行（JST）と最終更新を更新する');
 await open(E); await openTabAdmin();
 check((await page.locator('#backup-time').inputValue()) === '04:15' && /04:15（JST）/.test(await text('#backup-next')), '再読み込みしても保存した時刻が出る（偽の既定に戻らない）');
 await page.locator('#backup-time').fill('00:00'); await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /00:00 JST/.test(document.querySelector('#backup-schedule-status')?.textContent));
 await page.locator('#backup-time').fill('23:59'); await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /23:59 JST/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(stored().m === 1439 && stored().v === 3, '両端（00:00・23:59）も保存できる');
 await page.locator('#backup-time').fill(''); await page.locator('#backup-schedule-save').click(); const posts4 = calls.schedPost.length;
 check(/時:分/.test(await schedStatus()) && calls.schedPost.length === posts4, '空の時刻は送らずに入力を促す');
 lap('保存');

 // ---- 5 時刻の保存の失敗：409 version・結果不明（同じ操作番号で再送→冪等）・各エラー ----
 await page.locator('#backup-time').fill('05:00'); run('UPDATE BackupSchedules SET Version = Version + 1 WHERE Id = 1'); const v5 = stored().v;
 await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /先に変更しました/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(stored().m === 1439 && stored().v === v5 && (await page.locator('#backup-time').inputValue()) === '05:00' && /\d+月\d+日 23:59（JST）/.test(await text('#backup-next')), '他の管理者が先に変更（409 version）：保存せず、最新を読み直し、入力は残す');
 await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /05:00 JST/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(stored().m === 300 && stored().v === v5 + 1, '読み直した後の再保存は成功する（版を最新へ）');
 schedPostPlan.push('passThenAbort'); await page.locator('#backup-time').fill('06:00'); const before = calls.schedPost.length; await page.locator('#backup-schedule-save').click();
 await page.waitForFunction(() => /保存されたかどうかを確認できません/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(stored().m === 360, '（前提）サーバーは保存済みだが応答が届かない');
 const op1 = lastSched().operationId, ev = lastSched().expectedVersion; await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /保存しました/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(calls.schedPost.length === before + 2 && lastSched().operationId === op1 && lastSched().expectedVersion === ev && stored().m === 360, '結果不明の再試行は同じ操作番号・同じ版で再送し、二重に保存しない（成功と断定せず、再送で確認）');
 for (const [s, re, label] of [[500, /サーバーでエラー/, '500'], [429, /操作が多すぎます/, '429'], [400, /受け付けられませんでした/, '400'], [409, /操作番号が重複/, '409 operationId']]) {
  schedPostPlan.push({ status: s, body: s === 409 ? { error: 'x', code: 'operationId' } : { error: 'x' } }); await page.locator('#backup-time').fill('07:00'); await page.locator('#backup-schedule-save').click();
  await page.waitForFunction(r => new RegExp(r).test(document.querySelector('#backup-schedule-status')?.textContent), re.source);
  check(stored().m === 360 && (await page.locator('#backup-time').inputValue()) === '07:00' && await page.locator('#backup-schedule-status[role=alert]').count() === 1 && !/保存しました/.test(await schedStatus()), '保存の失敗（' + label + '）：成功と表示せず、入力を残し、alertで示す');
 }
 forget(/backup-schedule/);
 schedPostPlan.push('abort'); await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /通信できませんでした/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(stored().m === 360, '通信失敗：保存したと表示しない');
 schedPostPlan.push({ status: 200, body: { nonsense: true } }); await page.locator('#backup-schedule-save').click(); await page.waitForFunction(() => /応答を確認できませんでした/.test(document.querySelector('#backup-schedule-status')?.textContent));
 check(await page.locator('#backup-schedule-status[role=alert]').count() === 1, '形式違いの200は成功にしない');
 const n5 = calls.schedPost.length; await page.locator('#backup-time').fill('07:00'); await page.locator('#backup-schedule-save').dblclick(); await page.waitForFunction(() => /07:00 JST/.test(document.querySelector('#backup-schedule-status')?.textContent)); await page.waitForTimeout(300);
 check(calls.schedPost.length === n5 + 1 && stored().m === 420, '二重クリックでも保存の送信は1回（送信中はボタン無効）');
 lap('保存失敗');

 // ---- 6 時刻の取得失敗は偽の既定を出さず再読み込み／権限なし（403）／401 ----
 schedGetPlan.push({ status: 500, body: { error: 'x' } }); await open(E); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector('#retry-backup-schedule');
 check((await text('#backup-schedule-error')).includes('既定の時刻とは限りません') && await page.locator('#backup-time,#backup-next').count() === 0, '時刻の取得に失敗したら偽の既定を出さず再読み込みを出す');
 await page.locator('#retry-backup-schedule').click(); await page.waitForSelector('#backup-time');
 check(await page.locator('#backup-time').inputValue() === '07:00', '再読み込みで時刻が出る');
 schedGetPlan.push({ status: 200, body: { timeOfDayMinutesJst: 5000, version: 1, isDefault: false, updatedAt: 1, defaultTimeOfDayMinutesJst: 210 } }); await open(E); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector('#retry-backup-schedule');
 check(await page.locator('#backup-time').count() === 0, '範囲外・形式違いの時刻は失敗として扱う');
 schedGetPlan.push({ status: 403, body: { error: 'x' } }); await open(E); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector('#backup-schedule-forbidden');
 check(await page.locator('#backup-time,#backup-schedule-save').count() === 0 && await page.locator('#backup-run').count() === 1, '時刻の読取が403なら編集を出さない（手動実行は使える）');
 forget(/backup-schedule/);
 await open(E); await openTabAdmin(); schedPostPlan.push({ status: 403, body: { error: 'x' } }); await page.locator('#backup-time').fill('08:30'); await page.locator('#backup-schedule-save').click(); await page.waitForSelector('#backup-schedule-forbidden');
 check(await page.locator('#backup-time,#backup-schedule-save').count() === 0, '保存が403（全体管理者でなくなった）なら編集を消す');
 await open(E); await openTabAdmin(); schedPostPlan.push({ status: 401, body: { error: 'x' } }); await page.locator('#backup-time').fill('08:30'); await page.locator('#backup-schedule-save').click(); await page.waitForSelector('#login-form');
 check(await page.locator(PANE).count() === 0, '保存が401：ログインへ戻し、バックアップ画面を残さない');
 await page.reload(); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 lap('時刻の失敗');

 // ---- 7 手動実行：成功（200）・冷却・冪等 ----
 reset(); runsDefault = idle(); runsPostPlan.push(okRun);
 await open(E); await openTab(); check(await page.locator('#backup-run').isEnabled(), '冷却中でなければ「今すぐバックアップを作成」は押せる');
 await page.locator('#backup-run').dblclick(); await page.waitForFunction(() => /作成しました/.test(document.querySelector('#backup-run-status')?.textContent));
 check(calls.runsPost.length === 1 && GUID.test(lastBody().operationId) && JSON.stringify(Object.keys(lastBody())) === '["operationId"]', '二重クリックでもPOSTは1回。本文は operationId だけ');
 check(/検証済み/.test(await runStatus()) && /最後の手動バックアップ：成功/.test(await text('#backup-last')) && /3\.0 MB/.test(await text('#backup-last')) && /所要 4秒/.test(await text('#backup-last')) && await page.locator('#backup-run').isDisabled() && /次の手動バックアップまで 9分5\d秒|次の手動バックアップまで 10分00秒/.test(await text('#backup-cooldown')), '成功：検証済みと最後の結果（成功・サイズ・所要）を示し、10分の冷却を表示して無効にする');
 check(/\d{4}\/\d{2}\/\d{2} \d{2}:\d{2}:\d{2}（JST）/.test(await text('#backup-last')), '時刻はJSTで表示する');
 runsDefault = idle(5, { result: 'ok', at: now(), name: null, bytes: null, seconds: null }); await open(E); await openTab();
 check(await page.locator('#backup-run').isDisabled() && /次の手動バックアップまで 0分0[1-5]秒|次の手動バックアップまで 0分0[1-5]秒/.test(await text('#backup-cooldown')) && /最後の手動バックアップ：成功/.test(await text('#backup-last')), '再読み込み後も冷却と最後の結果を取り戻す（記録から復元：サイズ・所要は出さない）');
 await page.waitForFunction(() => document.querySelector('#backup-run') && !document.querySelector('#backup-run').disabled, null, { timeout: 12000 });
 check((await text('#backup-cooldown')) === '', '冷却が終わると自動で押せるようになり、表示は消える');
 lap('成功');

 // ---- 8 手動実行：失敗・冷却429・流量429・busy・400・503 ----
 runsDefault = idle();
 const cases = [
  [failRun('copy'), /バックアップに失敗しました：失敗（コピーを作れませんでした）/, '500 copy', true],
  [failRun('verify'), /作成後の検証に通りませんでした/, '500 verify', true],
  [failRun('space'), /空き容量が足りません/, '500 space', true],
  [failRun('mark'), /完了の記録を残せませんでした/, '500 mark', true],
  [failRun('cancelled'), /途中で止まりました/, '500 cancelled', true],
  [failRun('unavailable', 503), /バックアップ先に書き込めません/, '503 unavailable', true],
  [{ status: 409, body: { error: 'x', code: 'busy' } }, /別のバックアップが実行中です。作成していません/, '409 busy', false],
  [{ status: 429, body: { error: 'x', code: 'cooldown', retryAfterSeconds: 3 } }, /10分以内のため、作成していません/, '429 cooldown', false],
  [{ status: 429, body: { error: 'x' } }, /操作が多すぎます。.*作成していません/, '429 流量', false],
  [{ status: 400, body: { error: 'x', code: 'operationId' } }, /受け付けられませんでした。作成していません/, '400', false]
 ];
 await open(E); await openTab();
 for (const [plan, re, label, failed] of cases) {
  runsPostPlan.push(plan); const n = calls.runsPost.length; await click();
  await page.waitForFunction(r => new RegExp(r).test(document.querySelector('#backup-run-status')?.textContent), re.source);
  check(calls.runsPost.length === n + 1 && await page.locator('#backup-run-status[role=alert]').count() === 1 && !/作成しました/.test(await runStatus()) && (!failed || /最後の手動バックアップ：(失敗|中断)/.test(await text('#backup-last'))), '手動の失敗（' + label + '）：成功と表示せずalertで示す' + (failed ? '。最後の結果も失敗として出す' : ''));
  if (label === '429 cooldown') { check(await page.locator('#backup-run').isDisabled() && /次の手動バックアップまで 0分0[1-3]秒/.test(await text('#backup-cooldown')), '冷却の429：残り時間を表示してボタンを無効にする'); await page.waitForFunction(() => !document.querySelector('#backup-run').disabled, null, { timeout: 10000 }); }
  if (label === '429 流量') check(await page.locator('#backup-run').isEnabled() && (await text('#backup-cooldown')) === '', '流量の429は冷却ではない（すぐ再試行できる）');
  if (failed) { check(await page.locator('#backup-run').isDisabled(), '失敗も10分の冷却に含める（ボタン無効）'); await skew(601000); await page.waitForFunction(() => !document.querySelector('#backup-run').disabled, null, { timeout: 5000 }); }
 }
 forget(/backup-runs/);
 lap('失敗');

 // ---- 9 手動実行：通信失敗の再送は同じ操作番号／形式違い／202（実行中→完了） ----
 runsPostPlan.push('abort'); await open(E); await openTab(); await click(); await page.waitForFunction(() => /作成されたかどうかを確認できません/.test(document.querySelector('#backup-run-status')?.textContent));
 const op9 = lastBody().operationId; check(await page.locator('#backup-run').isEnabled() && await page.locator('#backup-run-status[role=alert]').count() === 1, '通信失敗：成功と表示せず、再送できる');
 runsPostPlan.push(okRun); await click(); await page.waitForFunction(() => /作成しました/.test(document.querySelector('#backup-run-status')?.textContent));
 check(lastBody().operationId === op9 && calls.runsPost.length >= 2, '結果不明の再試行は同じ操作番号で再送する（二重には作られない）');
 runsPostPlan.push({ status: 200, body: { state: 'completed', result: 'ok' } }); await open(E); await openTab(); await click(); await page.waitForFunction(() => /応答を確認できませんでした/.test(document.querySelector('#backup-run-status')?.textContent));
 check(!/最後の手動バックアップ：成功/.test(await text('#backup-last')), '形式違いの200は成功にしない（最後の結果も更新しない）');
 runsPostPlan.push({ status: 500, body: { error: 'x' } }); await click(); await page.waitForFunction(() => /サーバーでエラー/.test(document.querySelector('#backup-run-status')?.textContent));
 check(/確認できません/.test(await runStatus()), '本文のない500は「作成されたか確認できない」と示す');
 await open(E); await openTab();
 runsPostPlan.push({ status: 202, body: { state: 'running' } }); runsGetPlan.push({ status: 200, body: { state: 'running', cooldownRemainingSeconds: 0, lastManual: null } }); runsGetPlan.push({ status: 200, body: { state: 'idle', cooldownRemainingSeconds: 590, lastManual: { result: 'ok', at: now(), name: null, bytes: null, seconds: null } } });
 await click(); await page.waitForFunction(() => /実行しています/.test(document.querySelector('#backup-cooldown')?.textContent));
 check(await page.locator('#backup-run').isDisabled() && await page.locator('#refresh-backup').count() === 1, '202：実行中を示し、ボタンを無効にして結果の再確認を出す（成功と表示しない）');
 await page.waitForFunction(() => /バックアップを作成しました/.test(document.querySelector('#backup-run-status')?.textContent), null, { timeout: 20000 });
 check(/最後の手動バックアップ：成功/.test(await text('#backup-last')) && await page.locator('#refresh-backup').count() === 0, '実行中は数秒おきに状態を確かめ、完了したら結果を示す');
 runsDefault = { status: 200, body: { state: 'running', cooldownRemainingSeconds: 0, lastManual: null } }; await open(E); await openTab();
 check(await page.locator('#backup-run').isDisabled() && /実行しています/.test(await text('#backup-cooldown')), '再読み込み時に実行中（running）なら、ボタンを無効にして実行中を示す');
 runsDefault = idle(); forget(/backup-runs/);
 lap('再送・202');

 // ---- 10 権限の喪失と失効：403／503 disabled でタブを消す・401でログインへ ----
 for (const [plan, label] of [[{ status: 403, body: { error: 'x' } }, '403'], [{ status: 503, body: { error: 'x', code: 'disabled' } }, '503 disabled']]) {
  runsPostPlan.push(plan); await open(E); await openTab(); await click(); await page.waitForFunction(() => !document.querySelector('[data-ops-tab="backup"]'));
  check(await page.locator(PANE).count() === 0 && await page.locator('[data-event-tab="main"].active').count() === 1, '実行が' + label + 'ならタブを消して概要へ戻す（成功と表示しない）');
 }
 runsPostPlan.push({ status: 401, body: { error: 'x' } }); await open(E); await openTab(); await click(); await page.waitForSelector('#login-form');
 check(await page.locator(PANE).count() === 0, '実行が401：ログインへ戻し、バックアップ画面を残さない');
 await page.reload(); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 runsGetPlan.push({ status: 500, body: { error: 'x' } }); await open(E); await page.waitForSelector('#retry-backup', { state: 'attached' }); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click());
 check((await text('#backup-error')).includes('未実施とは限りません') && await page.locator('#backup-run').count() === 0, '状態の取得に失敗したら偽の「未実施」を出さず再読み込みを出す');
 await page.locator('#retry-backup').click(); await page.waitForSelector('#backup-run');
 check(await page.locator('#backup-run').isEnabled(), '再読み込みで画面が出る');
 runsGetPlan.push({ status: 200, body: { state: 'idle' } }); await open(E); await page.waitForSelector('#retry-backup', { state: 'attached' });
 check(await page.locator('#backup-run').count() === 0, '形式違いの状態は失敗として扱う');
 forget(/backup-runs/);
 lap('権限');

 // ---- 11 担当管理者：タブと手動実行はあるが、時刻の読取・編集は出さない ----
 asEventAdmin(E); reset(); runsDefault = idle(); runsPostPlan.push(okRun);
 await open(E); await openTab();
 check(await page.locator(TAB).count() === 1 && calls.schedGet === 0 && calls.listGet === 1 && await page.locator('#backup-time,#backup-schedule-save,#backup-next').count() === 0 && /自動実行の時刻は全体管理者が設定します/.test(await text('#backup-schedule-admin-only')), '担当管理者：時刻は読まず・編集も出さない（全体管理者が設定すると案内）');
 listDefault = listOk({ nextAuto: undefined }); delete listDefault.body.nextAuto; await click(); await page.waitForFunction(() => /作成しました/.test(document.querySelector('#backup-run-status')?.textContent));
 check(calls.runsPost.length === 1 && calls.schedGet === 0 && calls.schedPost.length === 0, '担当管理者も手動実行できる（時刻のAPIは呼ばない）');
 asGeneral(); reset(); await open(E); await page.waitForTimeout(500);
 check(await page.locator(TAB).count() === 0 && calls.runsGet === 0, '権限を外すと（一般）タブもAPI呼出しも無い');
 asGlobal();
 lap('担当管理者');

 // ---- 11b 保管一覧と自動の最終結果（GET /api/ui/admin/backups。応答の注入＋実サーバー1回） ----
 const li = () => page.locator('#backup-list-items tbody tr').evaluateAll(a => a.map(x => x.textContent.replace(/\s+/g, ' ').trim()));
 const listTab = async () => { await open(E); await openTab(); await page.waitForFunction(() => document.querySelector('#backup-list-items,#backup-list-empty,#backup-list-error,#backup-list-disabled,#backup-list-unavailable,#backup-list-forbidden')); };
 // ページを開き直さず、画面の「再読み込み」で一覧だけを読み直す（読取の窓と所要時間を節約。1回の操作で一覧GETは1回）
 const swap = async () => { const n = calls.listGet; await page.locator('#reload-backup-list,#retry-backup-list').first().click(); await page.waitForFunction(() => !document.querySelector('#backup-list-loading,#reload-backup-list[disabled]')); await page.waitForTimeout(120); if (calls.listGet !== n + 1) throw Error('一覧の読取が1回ではない ' + (calls.listGet - n)); };
 asGlobal(); runsDefault = idle(); reset();
 const t0 = now(), hm = m => String(Math.floor(m / 60)).padStart(2, '0') + ':' + String(m % 60).padStart(2, '0');
 listDefault = listOk({
  items: [{ kind: 'auto', at: t0 - 3600, verified: true, bytes: 3145728 }, { kind: 'manual', at: t0 - 7200, verified: true, bytes: null }, { kind: 'auto', at: t0 - 90000, verified: false, bytes: null }, { kind: 'manual', at: t0 - 100000, verified: true, bytes: 2048 }],
  truncated: true, lastAuto: { result: 'space', at: t0 - 3600, bytes: null, seconds: null }, consecutiveFailures: 3, nextAuto: nextAuto(stored().m)
 });
 await listTab();
 const rows = await li();
 check(rows.length === 4 && /^自動 \d{4}\/\d{2}\/\d{2} \d{2}:\d{2}:\d{2}（JST） 検証済み 3\.0 MB$/.test(rows[0]) && /^手動 .*（JST） 検証済み サイズなし$/.test(rows[1]) && /^自動 .*（JST） 未検証（作成途中の残骸） サイズなし$/.test(rows[2]) && /^手動 .*検証済み 2 KB$/.test(rows[3]), '保管一覧：種類（自動／手動）・作成時刻（JST）・検証済み／未検証（残骸）・サイズを新しい順に出す（残骸を検証済みに見せない）');
 check(await page.locator('#backup-list-items tbody tr[data-verified=false]').count() === 1 && await page.locator('#backup-list-truncated').count() === 1 && /上限まで表示/.test(await text('#backup-list-truncated')), '上限に達したとき（truncated）は、全部ではないと注意する');
 check(/自動バックアップの最終結果：失敗（保存先の空き容量が足りません）\s\d{4}\/\d{2}\/\d{2} .*（JST）/.test(await text('#backup-auto-last')) && await page.locator('#backup-auto-last.error').count() === 1 && !/成功/.test(await text('#backup-auto-last')), '自動の最終結果が失敗：固定語を日本語にして出し、成功に見せない');
 check(await page.locator('#backup-consecutive[role=alert]').count() === 1 && /3 回続けて失敗/.test(await text('#backup-consecutive')), '連続失敗（consecutiveFailures）を注意として出す');
 check(new RegExp('次回の自動実行：\\d+月\\d+日 ' + hm(stored().m) + '（JST）（当日分は作成済み）').test(await text('#backup-next')) && calls.listGet === 1 && calls.schedGet === 1, '全体管理者：次回の自動実行は一覧の nextAuto を使い、読取は時刻1回・一覧1回のまま');
 const pane11 = await paneText();
 check(!/localhost|https?:|[A-Za-z]:\\|@example|verified\.json|sha256|manual-2026|auto-2026/.test(pane11) && await page.locator('#backup-list button').evaluateAll(b => b.length === 1 && b[0].textContent === '一覧を再読み込み'), '一覧にパス・コピー名・内部の項目を出さない。操作は再読み込みだけ（削除・復元を置かない）');
 // 自動の最終結果：成功・未知でない固定語・記録なし
 listDefault = listOk({ lastAuto: { result: 'ok', at: t0 - 600, bytes: 5242880, seconds: 12.4 } }); await swap();
 check(/自動バックアップの最終結果：成功\s.*（JST）\s所要 12秒\s5\.0 MB/.test(await text('#backup-auto-last')) && await page.locator('#backup-consecutive,#backup-auto-last.error').count() === 0 && await page.locator('#backup-list-empty').count() === 1, '自動の最終結果が成功：時刻・所要秒・サイズを出す（連続失敗0なら注意なし・空は「ありません」）');
 listDefault = listOk({ lastAuto: { result: 'failed-attempts-limit', at: t0 - 600, bytes: null, seconds: null }, consecutiveFailures: 1 }); await swap();
 check(/失敗（再試行の上限に達しました）/.test(await text('#backup-auto-last')) && /1 回続けて失敗/.test(await text('#backup-consecutive')), '固定語 failed-attempts-limit も日本語にする');
 // 状態：disabled／unavailable
 for (const [st, re, role] of [['disabled', /バックアップ先が未構成のため、一覧と自動の最終結果はありません/, 'status'], ['unavailable', /バックアップ先を読めません/, 'alert']]) {
  listDefault = listOk({ state: st }); await swap();
  check(re.test(await text('#backup-list-' + st)) && await page.locator('#backup-list-' + st + '[role=' + role + ']').count() === 1 && await page.locator('#backup-list-items,#backup-list-empty').count() === 0 && /確認できません/.test(await text('#backup-auto-last')) && !/成功/.test(await paneText().then(t => t.replace('成功を確認できませんでした', ''))), '保管一覧の state=' + st + '：空・成功に見せず、確認できないと示す');
 }
 // 実サーバー（disabled）をそのまま画面へ
 listGetPlan.push('pass'); await swap();
 check(await page.locator('#backup-list-disabled').count() === 1 && calls.listOther === 0, '実サーバーの応答（disabled）も画面が受け付け、未構成と示す');
 // 失敗：500・429・403・通信失敗・形式違い（キー不足・余計なキー・型違い・範囲外）
 const bad = [
  [{ status: 500, body: { error: 'x' } }, 'error', '500'], [{ status: 429, body: { error: 'x' } }, 'error', '429'], [{ status: 404, body: { error: 'x' } }, 'error', '404'], ['abort', 'error', '通信失敗'],
  [{ status: 200, body: { state: 'ready' } }, 'error', '形式違い（キー不足）'], [{ status: 200, body: { ...listOk().body, extra: 1 } }, 'error', '形式違い（余計なキー）'],
  [{ status: 200, body: { ...listOk().body, items: [{ kind: 'weird', at: 1, verified: true, bytes: null }] } }, 'error', '形式違い（未知の種類）'],
  [{ status: 200, body: { ...listOk().body, items: [{ kind: 'auto', at: 1, verified: 'yes', bytes: null }] } }, 'error', '形式違い（型違い）'],
  [{ status: 200, body: { ...listOk().body, lastAuto: { result: 'mystery', at: 1, bytes: null, seconds: null } } }, 'error', '形式違い（未知の語）'],
  [{ status: 200, body: { ...listOk().body, consecutiveFailures: -1 } }, 'error', '形式違い（範囲外）'],
  [{ status: 200, body: { ...listOk().body, nextAuto: { at: 1 } } }, 'error', '形式違い（nextAuto）'],
  [{ status: 403, body: { error: 'x' } }, 'forbidden', '403']
 ];
 listDefault = listOk({ items: [{ kind: 'auto', at: t0 - 3600, verified: true, bytes: 1048576 }], lastAuto: { result: 'ok', at: t0 - 3600, bytes: 1048576, seconds: 3 } });
 for (const [plan, kind, label] of bad) {
  if (await page.locator('#retry-backup-list').count() === 1) await swap();
  listGetPlan.push(plan); await swap();
  const sel = kind === 'forbidden' ? '#backup-list-forbidden' : '#backup-list-error';
  check(await page.locator(sel + '[role=alert]').count() === 1 && await page.locator('#backup-list-items,#backup-list-empty,#backup-consecutive').count() === 0 && !/成功\s/.test(await text('#backup-auto-last')) && /確認できません/.test(await text('#backup-auto-last')) && (kind === 'forbidden' || await page.locator('#retry-backup-list').count() === 1), '保管一覧の取得が' + label + '：偽の一覧・成功を出さず、読めなかったと示す' + (kind === 'forbidden' ? '' : '（再読み込みを出す）'));
  if (label === '429') check(/しばらく待って/.test(await text('#backup-list-error')), '429：混雑の案内を出す（読めなかったことを隠さない）');
 }
 forget(/backups/);
 // 失敗からの回復：再読み込みで1回だけ読み直す
 listGetPlan.push({ status: 500, body: { error: 'x' } }); await listTab(); const nErr = calls.listGet;
 await page.locator('#retry-backup-list').click(); await page.waitForSelector('#backup-list-items');
 check(calls.listGet === nErr + 1 && /成功/.test(await text('#backup-auto-last')), '失敗後の「再読み込み」で1回だけ読み直し、回復する');
 // 担当管理者：nextAuto が無く（応答注入）、時刻の案内のまま。万一 nextAuto が付いても出さない
 asEventAdmin(E); listDefault = listOk({ items: [{ kind: 'manual', at: t0 - 60, verified: true, bytes: 4096 }] }); delete listDefault.body.nextAuto; reset(); await listTab();
 check(await page.locator('#backup-next,#backup-time').count() === 0 && /全体管理者が設定します/.test(await text('#backup-schedule-admin-only')) && (await li()).length === 1 && calls.listGet === 1 && calls.schedGet === 0, '担当管理者：一覧は出し、次回の自動実行は出さず「全体管理者が設定します」のまま（時刻は読まない）');
 listDefault = listOk({ items: [] }); await listTab();
 check(await page.locator('#backup-next').count() === 0 && /全体管理者が設定します/.test(await text('#backup-schedule-admin-only')), '担当管理者の画面には、応答に nextAuto が付いても次回の自動実行を出さない');
 asGlobal();
 // 読取回数：開き直し・タブ切替では増えず、再読み込みボタン・約60秒後のタブ・手動実行の完了後だけ読む
 listDefault = listOk({ items: [{ kind: 'auto', at: t0 - 3600, verified: true, bytes: 1048576 }] }); reset(); await listTab();
 check(calls.listGet === 1, '（前提）タブを開いて一覧を1回読む');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForTimeout(200);
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('.stats, #new-event, table'); await page.evaluate(e => { location.hash = '#/events/' + e; }, E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300);
 await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector('#backup-list-items'); await page.waitForTimeout(200);
 check(calls.listGet === 1, 'タブの切替・イベント詳細の開き直し・タブの選び直しでは一覧を読み直さない（約60秒以内）');
 await page.locator('#reload-backup-list').click(); await page.waitForTimeout(400);
 check(calls.listGet === 2 && await page.locator('#backup-list-items').count() === 1, '「一覧を再読み込み」で1回読み直す');
 await skew(61000); await page.locator('[data-event-tab="main"]').click(); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForTimeout(400);
 check(calls.listGet === 3, '約60秒を過ぎてタブを開き直すと1回読み直す');
 runsPostPlan.push(okRun); await page.waitForFunction(() => !document.querySelector('#backup-run').disabled, null, { timeout: 5000 });
 const nRun = calls.listGet; listDefault = listOk({ items: [{ kind: 'manual', at: now(), verified: true, bytes: 3145728 }, { kind: 'auto', at: t0 - 3600, verified: true, bytes: 1048576 }] });
 await click(); await page.waitForFunction(() => /作成しました/.test(document.querySelector('#backup-run-status')?.textContent)); await page.waitForFunction(() => document.querySelectorAll('#backup-list-items tbody tr').length === 2);
 check(calls.listGet === nRun + 1 && (await li())[0].startsWith('手動'), '手動実行の完了後に一覧を1回読み直し、作成されたコピーが出る');
 // 202 → 完了でも1回
 await skew(601000); runsPostPlan.push({ status: 202, body: { state: 'running' } }); runsGetPlan.push({ status: 200, body: { state: 'idle', cooldownRemainingSeconds: 590, lastManual: { result: 'ok', at: now(), name: null, bytes: null, seconds: null } } });
 const n202 = calls.listGet; await page.waitForFunction(() => !document.querySelector('#backup-run').disabled, null, { timeout: 5000 }); await click();
 await page.waitForFunction(() => /バックアップを作成しました/.test(document.querySelector('#backup-run-status')?.textContent), null, { timeout: 20000 }); await page.waitForTimeout(300);
 check(calls.listGet === n202 + 1, '実行中（202）から完了を確認したときも、一覧は1回だけ読み直す');
 // 保存先の失敗の後の一覧
 await skew(601000); runsPostPlan.push(failRun('copy')); listDefault = listOk({ lastAuto: { result: 'copy', at: now(), bytes: null, seconds: null }, consecutiveFailures: 2 });
 const nFail = calls.listGet; await page.waitForFunction(() => !document.querySelector('#backup-run').disabled, null, { timeout: 5000 }); await click(); await page.waitForFunction(() => /バックアップに失敗しました/.test(document.querySelector('#backup-run-status')?.textContent)); await page.waitForTimeout(300);
 check(calls.listGet === nFail + 1 && /2 回続けて失敗/.test(await text('#backup-consecutive')), '手動実行の失敗の後も一覧を1回読み直す');
 // 401：ログインへ戻し、画面を残さない
 listGetPlan.push({ status: 401, body: { error: 'x' } }); await skew(61000); await page.locator('[data-event-tab="main"]').click(); await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector('#login-form');
 check(await page.locator(PANE).count() === 0, '一覧の取得が401：ログインへ戻し、バックアップ画面を残さない');
 await page.reload(); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 // 以降（レイアウト）は、多件・失敗・上限の一覧で確かめる
 listDefault = listOk({ items: [{ kind: 'auto', at: t0 - 3600, verified: true, bytes: 3145728 }, { kind: 'manual', at: t0 - 7200, verified: true, bytes: null }, { kind: 'auto', at: t0 - 90000, verified: false, bytes: null }], truncated: true, lastAuto: { result: 'verify', at: t0 - 3600, bytes: null, seconds: null }, consecutiveFailures: 12 });
 lap('保管一覧');

 // ---- 12 レイアウト：幅320・390・768・1440 × 明暗で横はみ出しなし・ボタンが画面内 ----
 runsDefault = idle(0, { result: 'ok', at: now(), name: null, bytes: null, seconds: null }); await open(E); await openTabAdmin(); await page.waitForSelector('#backup-list-items');
 for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await page.emulateMedia({ colorScheme: scheme }); await page.waitForTimeout(40);
  check(await page.evaluate(() => { const r = s => document.querySelector(s).getBoundingClientRect(); return document.documentElement.scrollWidth <= innerWidth && r('#backup-run').right <= innerWidth && r('#reload-backup-list').right <= innerWidth && [...document.querySelectorAll('#backup-list-items tbody tr')].every(x => x.getBoundingClientRect().right <= innerWidth) && r('#backup-consecutive').right <= innerWidth && r('#backup-schedule-save').right <= innerWidth && r('#backup-time').right <= innerWidth; }), '幅' + width + '・' + scheme + 'で横はみ出しなし');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await page.emulateMedia({ colorScheme: 'light' });
 const keyboard = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="backup"]'); t.focus(); return document.activeElement === t && t.getAttribute('aria-selected') === 'true'; });
 check(keyboard, 'タブはキーボードで選択できる（選択中は aria-selected）');
 check(await page.evaluate(() => { document.getElementById('test-show-unlisted')?.remove(); return ['#backup-retention', '#backup-auto', '#backup-list', '#backup-manual'].every(s => getComputedStyle(document.querySelector(s)).display === 'none'); }), '修正事項に無いサービス全体のバックアップ（自動・一覧・手動）は、イベントのバックアップタブで既定では非表示（コードとAPIは残す）');
 lap('レイアウト');

 // ---- 13 demo：固定mockにはタブもAPIも無い ----
 const demoCalls = []; reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoCalls.push(r.method() + ' ' + u.pathname); });
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1]'); await reference.evaluate(() => login('u3')); await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('[data-ops-tab="checkin"]'); await reference.waitForTimeout(300);
 const mock = await reference.evaluate(() => { const t = document.querySelector('[data-ops-tab="checkin"]'), p = document.querySelector('[data-ops-pane="checkin"]'); return { tabAttrs: [...t.attributes].map(a => a.name).sort(), paneAttrs: [...p.attributes].map(a => a.name).sort(), tabCls: t.className, paneCls: p.className, tabs: [...document.querySelectorAll('[data-ops-tab]')].map(b => b.dataset.opsTab), backup: document.querySelectorAll('[data-ops-tab="backup"],[data-ops-pane="backup"]').length, text: /バックアップ/.test(document.body.innerText) }; });
 await page.locator('[data-event-tab="main"]').click(); // 非選択の状態で比べる（mock の運営タブも非選択）
 const mine = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="backup"]'), p = document.querySelector('[data-ops-pane="backup"]'); return { tabAttrs: [...t.attributes].map(a => a.name).sort(), paneAttrs: [...p.attributes].map(a => a.name).sort(), tabCls: t.className, paneCls: p.className }; });
 check(mock.backup === 0 && !mock.text && demoCalls.filter(c => /backup/.test(c)).length === 0, 'demo（固定mock）にはバックアップのタブ・文言・APIが無い');
 if (JSON.stringify([mine.tabAttrs.filter(x => x !== 'class'), mine.paneAttrs, mine.paneCls]) !== JSON.stringify([mock.tabAttrs, mock.paneAttrs, mock.paneCls])) console.log('  骨格の差分 mock=' + JSON.stringify({ a: mock.tabAttrs, b: mock.paneAttrs, c: mock.tabCls, d: mock.paneCls }) + ' 製品=' + JSON.stringify(mine));
 check(JSON.stringify(mine.tabAttrs.filter(a => a !== 'class')) === JSON.stringify(mock.tabAttrs.filter(a => a !== 'class')) && JSON.stringify(mine.paneAttrs) === JSON.stringify(mock.paneAttrs) && mine.paneCls === mock.paneCls && mine.tabCls.replace(/\bactive\b/, '').trim() === mock.tabCls.replace(/\bactive\b/, '').trim(), '足したタブ・パネルは mock の運営タブと同じ属性・class の骨格（wwwroot は変更しない）');
 lap('demo');

 // ---- 13b サービス全体の復旧画面（#/admin/backups。応答の注入＋実サーバーの未構成）。実際の復旧・再起動は行わない ----
 {
  const NM = 'manual-20261228T010203004-' + '0123456789abcdef'.repeat(2);
  const cand = { name: NM, kind: 'manual', at: 1798419723, migrations: 'match' };
  const ready = o => ({ state: 'ready', candidates: [cand, { name: 'pre-migrate-20261220T000000001-' + 'a'.repeat(32), kind: 'pre-migrate', at: 1797724800, migrations: 'mismatch' }], last: null, reservation: null, preRestoreCount: 0, preRestoreLimit: 10, ...o });
  const sr = { posts: [], gets: 0, plan: null };
  const handler = async r => {
   if (r.request().method() === 'GET' && new URL(r.request().url()).pathname === '/api/ui/admin/service-restore') { sr.gets++; const p = sr.plan; return r.fulfill({ status: p.status ?? 200, contentType: 'application/json', body: JSON.stringify(p.body ?? ready()) }); }
   sr.posts.push(new URL(r.request().url()).pathname); return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  };
  const srUrl = /\/api\/ui\/admin\/service-restore(\/.*)?$/;
  await page.route(srUrl, handler);
  // バックアップ一覧（全保管）・実行時刻・設定の戻す操作の応答の注入
  const ID1 = '0123456789abcdef'.repeat(2), IDA = 'a'.repeat(32), IDS = 'b'.repeat(32), IDX = 'c'.repeat(32);
  const catBody = o => ({ state: 'ready', truncated: false, items: [{ id: ID1, reason: 'manual', at: 1798419723, valid: true, bytes: 4096 }, { id: IDA, reason: 'pre-migrate', at: 1797724800, valid: true, bytes: 100 }, { id: IDS, reason: 'settings', at: 1798419000, valid: true, bytes: 2048 }, { id: IDX, reason: 'auto', at: 1798418000, valid: false, bytes: null }], ...o });
  const ct = { plan: {}, gets: 0, dels: [], delPlan: { body: { deleted: true } } };
  const catHandler = r => {
   if (r.request().method() === 'GET') { ct.gets++; return r.fulfill({ status: ct.plan.status ?? 200, contentType: 'application/json', body: JSON.stringify(ct.plan.body ?? catBody()) }); }
   ct.dels.push(r.request().postData()); return r.fulfill({ status: ct.delPlan.status ?? 200, contentType: 'application/json', body: JSON.stringify(ct.delPlan.body ?? {}) });
  };
  const CATU = /\/api\/ui\/admin\/backup-catalog(\/delete)?$/;
  await page.route(CATU, catHandler);
  const sc = { plan: { body: { timeOfDayMinutesJst: 180, version: 3, isDefault: false, updatedAt: 1798000000, defaultTimeOfDayMinutesJst: 180 } }, posts: [], gets: 0 };
  const schHandler = r => {
   if (r.request().method() === 'GET') { sc.gets++; return r.fulfill({ status: sc.plan.status ?? 200, contentType: 'application/json', body: JSON.stringify(sc.plan.body ?? {}) }); }
   const b = JSON.parse(r.request().postData()); sc.posts.push(b); return r.fulfill({ status: sc.post?.status ?? 200, contentType: 'application/json', body: JSON.stringify(sc.post?.body ?? { timeOfDayMinutesJst: b.timeOfDayMinutesJst, version: b.expectedVersion + 1, isDefault: false, updatedAt: 1798000100, defaultTimeOfDayMinutesJst: 180 }) });
  };
  await page.route(/\/api\/ui\/admin\/backup-schedule$/, schHandler);
  const openSr = async plan => { sr.plan = plan; sr.gets = 0; sr.posts.length = 0; await page.goto('about:blank'); await page.goto(base + '/#/admin/backups'); await page.waitForSelector('#service-restore'); await page.waitForFunction(() => !document.querySelector('#service-restore [role=status]')?.textContent.includes('読み込んでいます')); };
  asGlobal(); reset();
  await openSr({});
  check(await page.locator('h1').first().textContent() === 'バックアップ管理' && await page.locator('#backup-manual-info').count() === 1 && sr.gets === 1, '全体管理者：バックアップ管理（手動バックアップの説明＋復旧）を開く。GETは1回');
  const t = await page.locator('#service-restore').innerText();
  check(/サービス全体/.test(t) && /イベント1件だけを戻したいとき/.test(t) && /バックアップ・ロールバック/.test(t) && /個人情報は.*自動で再び消去/.test(t) && /全員がログアウト/.test(t), '説明：サービス全体を戻す／イベントは各イベントから個別に戻す／削除済みアカウントの再消去／全員ログアウト');
  check(await page.locator('#cat-list tbody tr').count() === 3 && await page.locator('[data-rollback="' + ID1 + '"]').isEnabled() && await page.locator('[data-rollback="' + IDA + '"]').isDisabled() && /今のイメージでは戻せません/.test(await page.locator('[data-rollback="' + IDA + '"]').getAttribute('title')) && await page.locator('[data-rollback="' + IDS + '"]').isEnabled(), '一覧は有効な保管だけ（無効は既定で非表示）。版が異なるコピーはロールバックできない');
  check(sr.posts.length === 0 && await page.locator('#sr-confirm').count() === 0, '開くだけでは何も送らず、確認欄も出ない');
  await page.locator('[data-rollback="' + ID1 + '"]').click();
  check(await page.locator('#sr-confirm').count() === 1 && await page.locator('#sr-submit').isDisabled(), '「このコピーへ戻す」で確認欄。名前と同意が揃うまで送信できない');
  await page.locator('#sr-confirm-name').fill(NM.slice(0, -1) + 'x'); await page.locator('#sr-ack').check();
  check(await page.locator('#sr-submit').isDisabled(), '名前が違うと送信できない');
  await page.locator('#sr-confirm-name').fill(NM);
  check(await page.locator('#sr-submit').isEnabled() === await page.evaluate(() => isSecureContext && !!window.PublicKeyCredential && typeof PublicKeyCredential.parseRequestOptionsFromJSON === 'function'), '名前一致＋同意で（パスキー対応環境なら）送信できる。ここでは送信しない');
  await page.locator('#sr-ack').uncheck();
  check(await page.locator('#sr-submit').isDisabled(), '同意を外すと送信できない');
  await page.locator('#sr-back').click();
  check(await page.locator('#sr-confirm').count() === 0 && sr.posts.length === 0, '「やめる」で確認欄を閉じる。送信なし');
  // 予約あり・前回結果
  await openSr({ body: ready({ reservation: { name: NM, requestedAt: 1798419800, expiresAt: 1798420700 }, last: { at: 1798419000, erasedAccounts: 2, result: 'ok', source: NM, stage: null } }) });
  check(await page.locator('#sr-reserved').count() === 1 && await page.locator('[data-rollback="' + ID1 + '"]').isDisabled() && /削除済みアカウント2件/.test(await page.locator('#sr-last').textContent()), '予約中は新しい予約ができない・取り消しを出す。前回結果に再消去の件数');
  await page.locator('#sr-cancel').click(); await page.waitForTimeout(400);
  check(sr.posts.join() === '/api/ui/admin/service-restore/cancel' || sr.posts.some(x => x.endsWith('/cancel')), '取り消しは cancel だけを呼ぶ');
  // 未構成・読取失敗・権限
  await openSr({ body: { state: 'disabled', candidates: [], last: null, reservation: null, preRestoreCount: 0, preRestoreLimit: 10 } });
  check(await page.locator('#sr-disabled').count() === 1 && await page.locator('#cat-list').count() === 0 && !/復旧しました/.test(await page.locator('#service-restore').innerText()), 'バックアップ先が未構成なら復旧は使えない表示（失敗・成功に見せない）');
  await openSr({ status: 503, body: {} });
  check(await page.locator('#sr-retry').count() === 1 && await page.locator('#cat-list').count() === 0, '読取失敗は候補を出さず、再読み込みを出す');
  await openSr({ body: { state: 'ready', candidates: [{ name: '../x', kind: 'manual', at: 1, migrations: 'match' }] } });
  check(await page.locator('#sr-retry').count() === 1 && await page.locator('#cat-list').count() === 0, '形の合わない応答は採用しない');
  // 時刻設定・一覧・ロールバック（設定）・削除（応答の注入）
  const openBk = async (cp, f) => { ct.plan = cp ?? {}; ct.gets = 0; ct.dels.length = 0; sc.gets = 0; sc.posts.length = 0; sr.plan = {}; sr.posts.length = 0; await page.goto('about:blank'); await page.goto(base + '/#/admin/backups' + (f ? '?f=' + f : '')); await page.waitForSelector('#service-restore', { state: 'attached' }); await page.waitForFunction(() => !document.querySelector('#cat-loading,#sch-loading,#sr-loading') && !document.querySelector('#service-restore [role=status]')?.textContent.includes('読み込んでいます')); };
  {
   await openBk();
   check(await page.locator('#backup-schedule').count() === 1 && await page.locator('#sch-time').inputValue() === '03:00' && await page.locator('#sch-save').isDisabled() && sc.gets === 1, 'バックアップ設定：実行時刻を読み込む。変更するまで保存ボタンは押せない');
   await page.locator('#sch-time').fill('04:30');
   check(await page.locator('#sch-save').isEnabled() && sc.posts.length === 0, '時刻を変えると保存ボタンが押せる（まだ送らない）');
   await page.locator('#sch-time').fill('03:00');
   check(await page.locator('#sch-save').isDisabled(), '元の値へ戻すと保存ボタンは押せなくなる');
   await page.locator('#sch-time').fill('04:30'); await page.locator('#sch-save').click(); await page.waitForSelector('#sch-note');
   check(sc.posts.length === 1 && sc.posts[0].timeOfDayMinutesJst === 270 && sc.posts[0].expectedVersion === 3 && /^[0-9a-f-]{36}$/.test(sc.posts[0].operationId) && /保存しました（04:30 JST）/.test(await page.locator('#sch-note').textContent()) && await page.locator('#sch-time').inputValue() === '04:30', '保存：版つき・操作番号つきで1回送り、結果を示す');
   sc.post = { status: 409, body: { code: 'version' } }; await page.locator('#sch-time').fill('05:00'); await page.locator('#sch-save').click(); await page.waitForSelector('#sch-note[role=alert]');
   check(/ほかの操作で先に変更/.test(await page.locator('#sch-note').textContent()) && await page.locator('#sch-time').inputValue() === '05:00', '版の食い違いは保存せず、入力を残して知らせる');
   sc.post = null;
   // 一覧
   check(await page.locator('#cat-list thead th').allInnerTexts().then(a => a.join() === '取得時刻,取得理由,サイズ,操作') && /手動/.test(await page.locator('#cat-list tbody tr').nth(0).innerText()) && /4\.0 KB/.test(await page.locator('#cat-list tbody tr').nth(0).innerText()) && /migration適用の直前/.test(await page.locator('#cat-list tbody tr').nth(1).innerText()) && /サービス設定の保存/.test(await page.locator('#cat-list tbody tr').nth(2).innerText()), '一覧の列は「取得時刻・取得理由・サイズ・操作」。取得理由を日本語で表示する');
   check(/保管中：3件（無効 1件は非表示）/.test(await page.locator('#cat-count').textContent()), '無効なものは既定で非表示（件数は知らせる）');
   await page.locator('#cat-invalid').check();
   check(await page.locator('#cat-list tbody tr').count() === 4 && /無効：作成途中/.test(await page.locator('#cat-list tbody tr').nth(3).innerText()) && await page.locator('[data-rollback="' + IDX + '"]').isDisabled() && await page.locator('[data-delete="' + IDX + '"]').isEnabled(), '「無効なデータも表示する」で無効も出る。ロールバックはできず、削除はできる');
   await page.locator('#cat-invalid').uncheck();
   // 設定のロールバック
   const PV = /\/api\/ui\/admin\/service-settings-backups\/.+/; const rs = { restores: [], previewPlan: null, restorePlan: { body: null } };
   const NOT = 'メール送信設定（SMTP）・組込みのテーマ・イベント・アカウント・回答などは戻しません。';
   const pv = o => ({ tables: [{ table: '共通設定', changed: 1 }, { table: 'メール文面', changed: 0 }], total: 1, notRestored: NOT, ...o });
   rs.previewPlan = { body: pv() }; rs.restorePlan = { body: { restored: true, ...pv() } };
   const rsHandler = r => { if (r.request().method() === 'GET') return r.fulfill({ status: rs.previewPlan.status ?? 200, contentType: 'application/json', body: JSON.stringify(rs.previewPlan.body ?? {}) }); rs.restores.push(r.request().postData()); return r.fulfill({ status: rs.restorePlan.status ?? 200, contentType: 'application/json', body: JSON.stringify(rs.restorePlan.body ?? {}) }); };
   await page.route(PV, rsHandler);
   await page.locator('[data-rollback="' + IDS + '"]').click(); await page.waitForSelector('#ssr-run');
   const pt = await page.locator('#ssb-restore').innerText();
   check(rs.restores.length === 0 && /共通設定：1件/.test(pt) && !/メール文面：/.test(pt) && /SMTP/.test(pt) && /戻す前の状態も自動で保管/.test(pt) && await page.locator('#ssr-run').isDisabled(), 'ロールバック（設定）：まず試算（変更のある項目・戻さないもの）。入力するまで実行できない');
   await page.locator('#ssr-word').fill('もどす'); check(await page.locator('#ssr-run').isDisabled(), '違う語では実行できない');
   await page.locator('#ssr-word').fill('戻す'); await page.locator('#ssr-run').click(); await page.waitForSelector('#ssr-done');
   check(rs.restores.length === 1 && JSON.stringify(JSON.parse(rs.restores[0])) === JSON.stringify({ id: IDS, confirm: '戻す' }) && /戻しました（1件）/.test(await page.locator('#ssr-done').textContent()) && ct.gets >= 2, '実行：id と確認語だけを1回送る。終わったら一覧を読み直す');
   rs.previewPlan = { status: 409, body: {} }; await page.locator('#ssr-close').click(); await page.locator('[data-rollback="' + IDS + '"]').click(); await page.waitForSelector('#ssr-error');
   check(/今は戻せません/.test(await page.locator('#ssr-error').textContent()) && await page.locator('#ssr-run').count() === 0, '試算の失敗は理由を示し、実行は出さない');
   await page.locator('#ssr-close').click(); await page.unroute(PV, rsHandler);
   // 削除
   await page.locator('[data-delete="' + ID1 + '"]').click();
   check(await page.locator('#cat-del-run').isDisabled() && /元に戻せません/.test(await page.locator('#cat-delete').innerText()) && ct.dels.length === 0, '削除：確認の欄が出る。入力するまで実行できない。まだ何も送らない');
   await page.locator('#cat-del-word').fill('消す'); check(await page.locator('#cat-del-run').isDisabled(), '違う語では削除できない');
   await page.locator('#cat-del-cancel').click(); check(await page.locator('#cat-delete').count() === 0 && ct.dels.length === 0, 'やめるで閉じる。送らない');
   await page.locator('[data-delete="' + ID1 + '"]').click(); await page.locator('#cat-del-word').fill('削除'); ct.plan = { body: catBody({ items: catBody().items.slice(1) }) }; await page.locator('#cat-del-run').click();
   await page.waitForFunction(() => !document.querySelector('#cat-delete'));
   check(ct.dels.length === 1 && JSON.stringify(JSON.parse(ct.dels[0])) === JSON.stringify({ id: ID1, confirm: '削除' }) && await page.locator('[data-delete="' + ID1 + '"]').count() === 0, '削除：id と確認語だけを1回送り、一覧を読み直して消えたことを示す');
   ct.delPlan = { status: 409, body: {} }; await page.locator('[data-delete="' + IDA + '"]').click(); await page.locator('#cat-del-word').fill('削除'); await page.locator('#cat-del-run').click(); await page.waitForSelector('#cat-del-note');
   check(/いまは消せません/.test(await page.locator('#cat-del-note').textContent()) && ct.dels.length === 2, '削除の失敗（409）は成功に見せない');
   ct.delPlan = { body: { deleted: true } };
   // 予約中は消せない
   await page.unroute(srUrl, handler);
   const hr2 = r => (r.request().method() === 'GET' ? r.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(ready({ reservation: { name: NM, requestedAt: 1798419800, expiresAt: 1798420700 } })) }) : r.fulfill({ status: 404, contentType: 'application/json', body: '{}' }));
   await page.route(srUrl, hr2); await page.goto('about:blank'); await page.goto(base + '/#/admin/backups'); await page.waitForSelector('#cat-list');
   check(await page.locator('[data-delete="' + IDA + '"]').isDisabled() && await page.locator('[data-rollback="' + IDS + '"]').isDisabled(), '復旧の予約中は、削除もロールバックもできない');
   await page.unroute(srUrl, hr2);
   // 一覧の失敗・未構成・形の合わない応答
   await page.route(srUrl, handler);
   await openBk({ body: catBody({ state: 'disabled', items: [] }) }); check(await page.locator('#cat-disabled').count() === 1 && await page.locator('#cat-list').count() === 0, '未構成は保管されない旨（一覧なし）');
   await openBk({ status: 503, body: {} }); check(await page.locator('#cat-retry').count() === 1 && /保管されていないという意味ではありません/.test(await page.locator('#cat-error').textContent()), '読取失敗は再読み込みを出し、未保管とは言わない');
   await openBk({ body: catBody({ items: [{ id: 'x', reason: 'auto', at: 1, valid: true, bytes: 1 }] }) }); check(await page.locator('#cat-retry').count() === 1 && await page.locator('#cat-list').count() === 0, '形の合わない応答は採用しない');
   // メニューの枠：?f=settings／?f=list
   await openBk({}, 'settings');
   check(await page.locator('#backup-schedule').isVisible() && await page.locator('#backup-manual-info').isVisible() && await page.locator('#service-settings-backup').count() === 0 && !(await page.locator('#service-restore').isVisible()), 'バックアップ設定の枠：時刻設定・手動の説明だけ（サービス設定の自動保管の説明は出さない。2026-12-30 指示）');
   await openBk({}, 'list');
   check(await page.locator('#service-restore').isVisible() && !(await page.locator('#backup-schedule').isVisible()), 'バックアップ一覧の枠：一覧と復旧だけ');
  }
  await page.unroute(srUrl, handler); await page.unroute(CATU, catHandler); await page.unroute(/\/api\/ui\/admin\/backup-schedule$/, schHandler);
  // 実サーバー（未構成＝disabled）
  const real = await (await context.request.get(base + '/api/ui/admin/service-restore')).json();
  check(real.state === 'disabled' && real.candidates.length === 0 && real.reservation === null, '実サーバーの状態は disabled（バックアップ先なし）');
  await page.goto('about:blank'); await page.goto(base + '/#/admin/backups'); await page.waitForSelector('#sr-disabled');
  // 一般の利用者
  asGeneral();
  await page.goto('about:blank'); await page.goto(base + '/#/admin/backups'); await page.waitForSelector('#app [role=alert]'); await page.waitForTimeout(300);
  check(await page.locator('#sr-candidates,#sr-submit,#service-restore,#service-settings-backup,#backup-schedule,#cat-list').count() === 0 && /全体管理者の権限が必要です/.test(await page.locator('#app').innerText()), '一般の利用者には復旧の操作を出さない（権限が必要と表示）');
  asGlobal();
  lap('サービス全体の復旧');
 }

 // ---- 14 秘密・操作番号を端末・URL・console へ残さない ----
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 const leak = await page.evaluate(() => { const s = []; for (const st of [localStorage, sessionStorage]) for (let i = 0; i < st.length; i++) s.push(st.key(i) + '=' + st.getItem(st.key(i))); return s.join('\n') + '\n' + location.href; });
 const ops = [...calls.runsPost, ...calls.schedPost].map(b => { try { return JSON.parse(b).operationId; } catch { return null; } }).filter(Boolean);
 check(!ops.some(x => leak.includes(x) || logs.some(l => l.includes(x))) && !secret.some(x => leak.includes(x) || logs.some(l => l.includes(x))), '操作番号・メール等を、端末ストレージ・URL・consoleへ残さない');
 check(errors.length === 0, 'ページ例外なし');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(バックアップ画面) タブ=' + await page.locator(TAB).count().catch(() => '?') + ' / 実行状態=' + await pick('#backup-run-status') + ' / 冷却=' + await pick('#backup-cooldown') + ' / 時刻状態=' + await pick('#backup-schedule-status') + ' / 最後=' + await pick('#backup-last'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
