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
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('日次バックアップ画面: 役割別のタブ・時刻設定（実保存）・手動実行（成功・失敗・冷却・429・202・冪等再送）・未接続・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);

 // ---- 記録（通信・画面のログ） ----
 const calls = { runsGet: 0, runsPost: [], schedGet: 0, schedPost: [] };
 const logs = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (u.pathname === '/api/ui/admin/backup-runs') { if (r.method() === 'GET') calls.runsGet++; else calls.runsPost.push(r.postData() || ''); }
  else if (u.pathname === '/api/ui/admin/backup-schedule') { if (r.method() === 'GET') calls.schedGet++; else calls.schedPost.push(r.postData() || ''); }
 });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { const real = Date.now.bind(Date); window.__skew = 0; Date.now = () => real() + window.__skew; }); // 冷却（10分）の経過は時計を進めて確かめる（実時間は待たない）
 const skew = ms => page.evaluate(m => { window.__skew += m; }, ms);
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、直近61秒の件数が上限に近いときだけ待つ（画面の読込みは詳細・表示設定・未読数・セッションなど約6件）。
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 const reset = () => { calls.runsGet = 0; calls.runsPost.length = 0; calls.schedGet = 0; calls.schedPost.length = 0; };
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
 const runsGetPlan = [], runsPostPlan = [], schedGetPlan = [], schedPostPlan = [];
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
 const open = async E => { await rbudget(); if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(250); };
 const openTab = async () => { await page.locator(TAB).click(); await page.waitForSelector(PANE + ':not([hidden])'); };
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
 check(await page.locator(TAB + ',' + PANE + ',#backup-run').count() === 0 && calls.runsGet === 0 && calls.schedGet === 0 && calls.runsPost.length === 0 && calls.schedPost.length === 0, '一般の利用者にはバックアップのタブを出さず、状態・時刻・実行のAPIも呼ばない');

 // ---- 2 未接続（実サーバー：バックアップ先なし＝disabled）：全体管理者にもタブを出さない ----
 asGlobal(); reset(); runsDefault = null;
 await open(E); await page.waitForFunction(() => document.querySelector('.event-tabs')); await page.waitForTimeout(800);
 check(calls.runsGet === 1 && await page.locator(TAB + ',' + PANE).count() === 0 && calls.schedGet === 0, 'バックアップ先が未構成（実サーバーの disabled）ならタブを出さない（未接続を成功・待機に見せない）。状態GETは1回・時刻GETなし');
 const realGet = await (await context.request.get(base + '/api/ui/admin/backup-runs')).json();
 check(realGet.state === 'disabled', '実サーバーの状態は disabled（この検査の前提）');
 runsGetPlan.push({ status: 200, body: { state: 'disabled', cooldownRemainingSeconds: 0, lastManual: null } }); await open(E); await page.waitForTimeout(500);
 check(await page.locator(TAB).count() === 0, '状態が disabled（未構成）ならタブを出さない');
 for (const s of [403, 404]) { runsGetPlan.push({ status: s, body: { error: 'x' } }); await open(E); await page.waitForTimeout(500); check(await page.locator(TAB).count() === 0, '状態の取得が' + s + 'ならタブを出さない'); }
 lap('未接続');

 // ---- 3 全体管理者：タブ・表示・文言（接続済み状態を注入） ----
 reset(); runsDefault = idle();
 await open(E);
 check(await page.locator(TAB).count() === 1 && (await page.locator(TAB).textContent()) === 'バックアップ' && calls.runsGet === 1 && calls.schedGet === 0, '全体管理者にだけタブが出る。タブを開くまで時刻は読まない（時刻GET 0回・状態GET 1回）');
 const meta = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="backup"]'), p = document.querySelector('[data-ops-pane="backup"]'); return { role: t.getAttribute('role'), sel: t.getAttribute('aria-selected'), ctl: document.getElementById(t.getAttribute('aria-controls')) === p, label: p.getAttribute('aria-labelledby') === t.id, hidden: p.hidden && p.getAttribute('aria-hidden') === 'true', role2: p.getAttribute('role'), cls: p.className, tag: t.tagName + p.tagName, last: t.parentElement.lastElementChild === t, nav: t.parentElement.className }; });
 check(meta.role === 'tab' && meta.sel === 'false' && meta.ctl && meta.label && meta.hidden && meta.role2 === 'tabpanel' && meta.cls === 'panel operations-pane' && meta.tag === 'BUTTONSECTION' && meta.last && /event-tabs/.test(meta.nav), 'タブ・パネルは mock の運営タブ規約（button[role=tab][data-ops-tab]／section.panel.operations-pane[data-ops-pane]）のまま');
 await openTabAdmin();
 check(calls.schedGet === 1, 'タブを開くと時刻を1回だけ読む');
 const pane = await paneText();
 check(/自動バックアップは直近7回分を保管/.test(pane) && /手動バックアップは作成から180日で自動的に期限切れ/.test(pane) && /次回の自動実行：\d+月\d+日 03:30（JST）/.test(pane) && /初期値。まだ保存されていません/.test(pane) && /日次ダイジェスト（08:00 JST）と重ねない/.test(pane), '保持（自動7回分・手動180日）・次回の自動実行（JST。行なしは既定の03:30）・注意文を出す');
 check(/自動バックアップの最終結果と、保管中のバックアップの一覧は、まだこの画面へ接続していません/.test(pane) && /最後の手動バックアップ：記録はありません/.test(pane), '未接続の範囲（自動の最終結果・一覧）を明記し、記録なしを成功にしない');
 check(await page.locator(PANE + ' button').evaluateAll(bs => bs.map(b => b.textContent)).then(t => JSON.stringify(t) === JSON.stringify(['時刻を保存', '今すぐバックアップを作成'])), '操作は「時刻を保存」「今すぐバックアップを作成」だけ（削除・復元・自動の停止・一覧の操作を置かない）');
 check(!/localhost|https?:|\/|[A-Za-z]:\\|@example/.test(await page.locator(PANE).evaluate(e => e.innerText.replace(/\d{1,2}\/\d{1,2}\/\d{4}|\d{4}\/\d{2}\/\d{2}/g, '').replace(/\d+\/\d+/g, ''))), '画面にパス・URL・メールを出さない');
 await page.locator('[data-event-tab="main"]').click(); await page.locator(TAB).click(); await page.waitForTimeout(200);
 check(calls.schedGet === 1 && calls.runsGet === 1, 'タブの切替・再選択では取り直さない');
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('.stats, #new-event, table'); await page.evaluate(e => { location.hash = '#/events/' + e; }, E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300);
 check(await page.locator(TAB).count() === 1 && calls.runsGet === 1, 'イベント詳細を開き直しても状態は読み直さない（イベント系の読取の窓を使わない。同じページの間はメモリで使い回す）');
 await openTab(); await page.waitForSelector('#backup-time'); // 以降は時刻の保存の検査のため、時刻（GET）を読み直してタブを開いておく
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
 schedGetPlan.push({ status: 500, body: { error: 'x' } }); await open(E); await page.locator(TAB).click(); await page.waitForSelector('#retry-backup-schedule');
 check((await text('#backup-schedule-error')).includes('既定の時刻とは限りません') && await page.locator('#backup-time,#backup-next').count() === 0, '時刻の取得に失敗したら偽の既定を出さず再読み込みを出す');
 await page.locator('#retry-backup-schedule').click(); await page.waitForSelector('#backup-time');
 check(await page.locator('#backup-time').inputValue() === '07:00', '再読み込みで時刻が出る');
 schedGetPlan.push({ status: 200, body: { timeOfDayMinutesJst: 5000, version: 1, isDefault: false, updatedAt: 1, defaultTimeOfDayMinutesJst: 210 } }); await open(E); await page.locator(TAB).click(); await page.waitForSelector('#retry-backup-schedule');
 check(await page.locator('#backup-time').count() === 0, '範囲外・形式違いの時刻は失敗として扱う');
 schedGetPlan.push({ status: 403, body: { error: 'x' } }); await open(E); await page.locator(TAB).click(); await page.waitForSelector('#backup-schedule-forbidden');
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
 runsGetPlan.push({ status: 500, body: { error: 'x' } }); await open(E); await page.waitForSelector('#retry-backup', { state: 'attached' }); await page.locator(TAB).click();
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
 check(await page.locator(TAB).count() === 1 && calls.schedGet === 0 && await page.locator('#backup-time,#backup-schedule-save,#backup-next').count() === 0 && /自動実行の時刻は全体管理者が設定します/.test(await text('#backup-schedule-admin-only')), '担当管理者：時刻は読まず・編集も出さない（全体管理者が設定すると案内）');
 await click(); await page.waitForFunction(() => /作成しました/.test(document.querySelector('#backup-run-status')?.textContent));
 check(calls.runsPost.length === 1 && calls.schedGet === 0 && calls.schedPost.length === 0, '担当管理者も手動実行できる（時刻のAPIは呼ばない）');
 asGeneral(); reset(); await open(E); await page.waitForTimeout(500);
 check(await page.locator(TAB).count() === 0 && calls.runsGet === 0, '権限を外すと（一般）タブもAPI呼出しも無い');
 asGlobal();
 lap('担当管理者');

 // ---- 12 レイアウト：幅320・390・768・1440 × 明暗で横はみ出しなし・ボタンが画面内 ----
 runsDefault = idle(0, { result: 'ok', at: now(), name: null, bytes: null, seconds: null }); await open(E); await openTabAdmin();
 for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await page.emulateMedia({ colorScheme: scheme }); await page.waitForTimeout(40);
  check(await page.evaluate(() => { const r = s => document.querySelector(s).getBoundingClientRect(); return document.documentElement.scrollWidth <= innerWidth && r('#backup-run').right <= innerWidth && r('#backup-schedule-save').right <= innerWidth && r('#backup-time').right <= innerWidth; }), '幅' + width + '・' + scheme + 'で横はみ出しなし');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await page.emulateMedia({ colorScheme: 'light' });
 const keyboard = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="backup"]'); t.focus(); return document.activeElement === t && t.getAttribute('aria-selected') === 'true'; });
 check(keyboard, 'タブはキーボードで選択できる（選択中は aria-selected）');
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
