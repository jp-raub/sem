'use strict';
// イベント単位のロールバック画面（T57 PR④。イベント詳細の運営タブ「バックアップ」の「このイベントのスナップショット」区画）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_ROLLBACK=1 で product-authentication-browser.cjs から呼ぶ。実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実volume・実メール・実Pushは使わない。
// 製品ホストはバックアップ先が未構成（スナップショットAPIは state=disabled）で、ロールバックの実行系は EventRollbackExecuteEnabled=false（404）のため、
// 一覧・プレビュー・再認証のoptions・実行の応答は page.route で差し替えて「画面の扱い」を確かめる（実ロールバックの置き換え・通知の積み方は tests/Sem.EventAdmin.Checks が検査する。ここでは実行しない）。
// 再認証は仮想認証器で navigator.credentials.get を実際に通し、実行APIへ渡る本文（6項目・checks・credential）を確かめる。
// 役割（全体管理者／担当管理者／一般）は合成DBへ node:sqlite だけで直接作る。実機・実メール・実Push・実volume・公開環境・人の受入はここでは確認しない。
const crypto = require('node:crypto');
const NAME = '合成ロールバック画面センチネル';
const ME = 'synthetic-user';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const TAB = '[data-ops-tab="backup"]', PANE = '[data-ops-pane="backup"]', SEC = '#snapshot-section';
const hex = (n, seed) => crypto.createHash('sha256').update(String(seed)).digest('hex').slice(0, n);

async function body({ page, context, base, check, database, errors }) {
 // イベントページの非表示（修正事項に無い、サービス全体のバックアップの区画）を、この検査では外して、残してあるコードの動作を確かめる。既定で隠れていることは別に確かめる。
 await page.addInitScript(() => { document.addEventListener('DOMContentLoaded', () => { const st = document.createElement('style'); st.id = 'test-show-unlisted'; st.textContent = 'body #backup-manual { display: revert !important; }'; document.head.append(st); }); });
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('イベントのロールバック画面: 役割別の表示・一覧・手動取得・影響の確認・全員チェック・理由・再認証つき実行・通知状況・無効（404）・各エラー・冪等の再送（実製品ホスト・合成DB・仮想認証器。応答は注入）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const logs = [];
 page.on('console', m => logs.push(m.text()));
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 応答の差し替え。計画（キュー）の先頭から1回ずつ消費し、空なら既定。'abort'＝通信失敗、'pass'＝実サーバーへ通す ----
 const now = () => Math.floor(Date.now() / 1000);
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 const rec = { snapGet: 0, snapPost: [], preview: [], reauth: [], rollbacks: [] };
 const plans = { snapGet: [], snapPost: [], preview: [], reauth: [], rollbacks: [] };
 const dflt = {};
 const mount = (glob, key, method) => page.route(glob, async route => {
  const req = route.request(), isGet = req.method() === 'GET';
  if (method === 'GET' && !isGet) return route.fallback();
  if (method === 'POST' && isGet) return route.fallback();
  if (isGet) rec.snapGet++; else rec[key === 'snapPost' ? 'snapPost' : key].push(JSON.parse(req.postData() || '{}'));
  const a = plans[key].shift() ?? dflt[key];
  if (a === 'abort') return route.abort('failed');
  if (a === 'pass' || !a) return route.fallback();
  return answer(route, typeof a === 'function' ? a(req) : a);
 });
 await page.route('**/api/ui/admin/backup-runs', route => route.request().method() === 'GET' ? answer(route, { status: 200, body: { state: 'idle', cooldownRemainingSeconds: 0, lastManual: null } }) : route.fallback());
 await page.route('**/api/ui/admin/backups', route => route.request().method() === 'GET' ? answer(route, { status: 200, body: { state: 'ready', items: [], truncated: false, lastAuto: null, consecutiveFailures: 0 } }) : route.fallback());
 await mount('**/api/ui/events/*/snapshots', 'snapGet', 'GET');
 await mount('**/api/ui/events/*/snapshots', 'snapPost', 'POST');
 await mount('**/api/ui/events/*/rollback-previews', 'preview', 'POST');
 await mount('**/api/ui/events/*/rollback-reauth-options', 'reauth', 'POST');
 await mount('**/api/ui/events/*/rollbacks', 'rollbacks', 'POST');
 const reset = () => { rec.snapGet = 0; for (const k of ['snapPost', 'preview', 'reauth', 'rollbacks']) rec[k].length = 0; for (const k of Object.keys(plans)) plans[k].length = 0; };

 // ---- 合成の応答 ----
 const item = (kind, seed, over = {}) => ({ snapshotId: hex(32, seed), kind, at: now() - 3600, restorable: true, reason: kind === 'auto' ? null : '合成理由' + seed, takenBy: kind === 'auto' ? null : '合成管理者', bytes: 2048, ...over });
 const ITEMS = [item('auto', 'a1'), item('manual', 'm1'), item('prerb', 'p1'), item('manual', 'old', { restorable: false, reason: '古い版の保存', bytes: null })];
 const listOk = (items = ITEMS, state = 'idle') => ({ status: 200, body: { state, snapshots: items, truncated: false } });
 const slot = (song, part) => ({ kind: 'part', song, part, phase: null });
 const EVIL = '<img src=x onerror=window.__pwn=1>';
 const USERS = [
  { key: hex(32, 'u1'), profileId: 'p-u1', displayName: '合成さんA', status: 'active', change: 'removed', before: [slot('曲A', 'Vo')], after: [], changeHash: hex(64, 'c1') },
  { key: hex(32, 'u2'), profileId: 'p-u2', displayName: EVIL, status: 'disabled', change: 'added', before: [], after: [slot('曲A', 'Vo'), { kind: 'spectator', song: null, part: null, phase: '本番' }], changeHash: hex(64, 'c2') },
  { key: hex(32, 'u3'), profileId: 'p-u3', displayName: null, status: 'active', change: 'changed', before: [slot('曲B', 'Gt')], after: [slot('曲B', 'Ba')], changeHash: hex(64, 'c3') }];
 const FP = hex(64, 'fp');
 const previewOk = (snap, users = USERS, fp = FP) => ({ status: 200, body: { snapshot: snap, previewFingerprint: fp, keptTables: [], users, counts: { users: users.length, answersChangedUsers: 1, commentsAdded: 0, commentsRemoved: 2, commentsChanged: 0, songsAdded: 0, songsRemoved: 1 } } });
 const reauthOk = req => ({ status: 200, body: { options: { challenge: crypto.randomBytes(32).toString('base64url'), rpId: new URL(base).hostname, allowCredentials: [], userVerification: 'required', timeout: 60000 }, expiresAt: now() + 300 } });
 const doneOk = (notify, over = {}) => req => { const b = JSON.parse(req.postData()); return { status: 200, body: { state: 'completed', replayed: false, rollback: { operationId: b.operationId, at: now(), snapshot: { snapshotId: b.snapshotId, kind: 'auto', at: now() - 3600 }, preRollback: { snapshotId: hex(32, 'pre'), at: now() }, affectedUsers: 3, counts: { users: 3, answersChangedUsers: 1, commentsAdded: 0, commentsRemoved: 2, commentsChanged: 0, songsAdded: 0, songsRemoved: 1 }, notification: { state: notify } }, ...over } }; };
 const err = (status, code) => ({ status, body: { error: 'x', code } });

 // ---- 合成データ ----
 const mkEvent = async title => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  if (created.status() !== 200 && created.status() !== 201) throw Error('イベントの用意に失敗 ' + created.status());
  const E = (await created.json()).id;
  // 作成直後のイベントは非表示フェーズで、一般の利用者には404。一般の利用者の画面も確かめるため、受付フェーズを有効にして見える状態にする（backup-screen-browser.cjs と同じ手順）
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 const asGlobal = () => { run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const asEventAdmin = E => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E, ME, '2031-01-01T00:00:00.000Z'); };
 const asGeneral = () => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };

 // ---- 画面操作 ----
 const open = async E => { await rbudget(); if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(250); };
 const openTab = async () => { await page.locator('[data-group-tab="other"]').click().then(() => page.locator(TAB).click()); await page.waitForSelector(PANE + ':not([hidden])'); await page.waitForFunction(() => document.querySelector('#snap-items,#snap-empty,#snap-disabled,#snap-error,#snap-forbidden,#snap-unavailable')); };
 const text = sel => page.locator(sel).first().evaluate(e => e.textContent.replace(/\s+/g, ' ').trim());
 const secText = () => page.locator(SEC).evaluate(e => e.innerText.replace(/\s+/g, ' ').trim());
 const preview = async (n = 0) => { await page.locator('[data-snap-preview]').nth(n).click(); await page.waitForFunction(() => document.querySelector('#snap-users,#snap-no-users,#snap-preview-blocked,#snap-preview-stale')); };
 const checkAll = async () => { const n = await page.locator('#snap-users input[type=checkbox]').count(); for (let i = 0; i < n; i++) await page.locator('#snap-chk-' + i).check(); };
 const runNote = () => text('#snap-run-note');
 const waitNote = () => page.waitForFunction(() => document.querySelector('#snap-run-note')?.textContent.length > 0 && !document.querySelector('#snap-rb-run')?.textContent.includes('実行しています'));
 const clickRun = async () => { await page.locator('#snap-rb-run').click(); await page.locator('#snap-rb-confirm-yes').click(); };
 const noRealRollback = () => !/ロールバックを実行しました/.test(document.body.innerText);

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const E = await mkEvent(NAME);
 lap('準備');

 // ---- 1 一般の利用者：区画もAPI呼出しも無い ----
 asGeneral(); reset(); dflt.snapGet = listOk();
 await open(E); await page.waitForTimeout(800);
 check(await page.locator(TAB + ',' + SEC).count() === 0 && rec.snapGet === 0 && rec.snapPost.length === 0, '一般の利用者にはスナップショットの区画も、そのAPI呼出しも無い');

 // ---- 2 実サーバー（バックアップ先なし）：スナップショットは disabled で、操作を出さない ----
 asGlobal(); reset(); dflt.snapGet = 'pass';
 await open(E); await openTab();
 check(await page.locator('#snap-disabled').count() === 1 && await page.locator(SEC + ' button').count() === 0 && /未構成/.test(await text('#snap-disabled')), '実サーバーの state=disabled では「未構成」と出し、保存・影響確認の操作を出さない（未接続を成功・空に見せない）');
 const realList = await (await context.request.get(base + '/api/ui/events/' + E + '/snapshots')).json();
 check(realList.state === 'disabled' && Array.isArray(realList.snapshots) && realList.snapshots.length === 0, '実サーバーの一覧は disabled・空（この検査の前提）');
 lap('未構成');

 // ---- 3 全体管理者：一覧の表示 ----
 reset(); dflt.snapGet = listOk();
 await open(E); await openTab();
 check(rec.snapGet === 1, 'タブを開くとスナップショット一覧を1回だけ読む');
 const meta = await page.evaluate(() => ({ title: document.querySelector('#snap-title')?.tagName, items: [...document.querySelectorAll('#snap-items li')].map(l => ({ k: l.dataset.snapshotKind, r: l.dataset.restorable, t: l.textContent.replace(/\s+/g, ' ') })), btn: [...document.querySelectorAll('[data-snap-preview]')].length, ops: [...document.querySelectorAll('[data-ops-tab]')].map(b => b.dataset.opsTab) }));
 check(meta.title === 'H3' && meta.items.length === 4 && meta.btn === 3 && meta.items.map(i => i.k).join() === 'auto,manual,prerb,manual', '一覧は4件（自動・手動・直前の退避・戻せない手動）。「影響を確認」は戻せる3件だけ');
 check(/自動/.test(meta.items[0].t) && /手動.*取得者：合成管理者.*理由：合成理由m1/.test(meta.items[1].t) && /直前の退避/.test(meta.items[2].t) && /戻せません（取ったあとに保存の形が変わりました）/.test(meta.items[3].t) && meta.items[3].r === 'false', '種類・取得日時・取得者・理由を出し、戻せないものは理由つきで「この版では戻せません」と出す');
 check(/受付（チェックイン）の記録が1件でもあると、ロールバックはできません/.test(await text('#snap-reception-note')) && /サーバーの設定で有効になっているときだけ/.test(await text('#snap-enable-note')), '受付の記録があるイベントは戻せないこと・実行が無効のことがあることを一覧の前に明示する');
 check(meta.ops.includes('backup') && (await page.locator('#backup-run').count()) === 1 && (await page.locator('#backup-schedule-form,#backup-list,#backup-auto').count()) === 0, '既存のバックアップ区画：今すぐバックアップは残り、時刻・保管一覧・自動バックアップは削除済み');
 check(!/@|localhost|https?:/.test(await secText()), '区画にメール・URL・パスを出さない');

 // ---- 4 手動取得（理由つき）----
 check(await page.locator('#snap-take').isDisabled(), '理由が空の間は「今の状態を保存」を押せない');
 await page.locator('#snap-take-reason').fill('   ');
 check(await page.locator('#snap-take').isDisabled(), '空白だけの理由でも押せない');
 await page.locator('#snap-take-reason').fill('合成の手動取得');
 check(await page.locator('#snap-take').isEnabled(), '理由があれば押せる');
 plans.snapPost.push({ status: 200, body: { state: 'completed', replayed: false, snapshot: item('manual', 'new') } });
 const before = rec.snapGet;
 await page.locator('#snap-take').dblclick();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#snap-take-note')?.textContent));
 check(rec.snapPost.length === 1 && Object.keys(rec.snapPost[0]).sort().join() === 'operationId,reason' && GUID.test(rec.snapPost[0].operationId) && rec.snapPost[0].reason === '合成の手動取得', '手動取得は {operationId, reason} だけを1回送る（二重クリックでも1回）');
 await sleep(400);
 check(rec.snapGet === before + 1, '保存後に一覧を読み直す');
 for (const [a, re] of [[err(409, 'busy'), /別のバックアップを実行中/], [err(429, 'cooldown'), /1分に1件/], [err(503, 'disabled'), /設定されていません/], [{ status: 500, body: { error: 'x', code: 'space', state: 'failed' } }, /空き容量が足りません/]]) {
  plans.snapPost.push(a); await page.locator('#snap-take-reason').fill('合成の手動取得2'); await page.locator('#snap-take').click();
  await page.waitForFunction(() => document.querySelector('#snap-take-note')?.textContent.length > 0);
  check(re.test(await text('#snap-take-note')) && !/保存しました/.test(await text('#snap-take-note')) && await page.locator('#snap-take-note.error').count() === 1, '手動取得の失敗（' + a.status + ' ' + a.body.code + '）を成功に見せず、固定語で出す');
 }
 plans.snapPost.push('abort'); plans.snapPost.push({ status: 200, body: { state: 'completed', replayed: true, snapshot: item('manual', 'new2') } });
 rec.snapPost.length = 0; await page.locator('#snap-take-reason').fill('合成の再送'); await page.locator('#snap-take').click();
 await page.waitForFunction(() => /確認できません/.test(document.querySelector('#snap-take-note')?.textContent));
 await page.locator('#snap-take').click(); await page.waitForFunction(() => /記録済み/.test(document.querySelector('#snap-take-note')?.textContent));
 check(rec.snapPost.length === 2 && rec.snapPost[0].operationId === rec.snapPost[1].operationId, '通信失敗の後の再送は同じ operationId（二重には保存されない）');
 lap('手動取得');

 // ---- 5 プレビュー：影響ユーザー・全員チェック・理由・実行 ----
 reset(); dflt.snapGet = listOk(); await open(E); await openTab();
 plans.preview.push(previewOk(ITEMS[0]));
 await preview(0);
 check(rec.preview.length === 1 && JSON.stringify(rec.preview[0]) === JSON.stringify({ snapshotId: ITEMS[0].snapshotId }), 'プレビューは {snapshotId} だけを送る');
 const pv = await page.evaluate(() => ({ users: [...document.querySelectorAll('#snap-users li')].map(l => l.textContent.replace(/\s+/g, ' ')), imgs: document.querySelectorAll('#snap-preview img').length, pwn: !!window.__pwn, btns: [...document.querySelectorAll('#snap-preview button')].map(b => b.textContent), checks: document.querySelectorAll('#snap-users input[type=checkbox]').length, labelled: [...document.querySelectorAll('#snap-users input[type=checkbox]')].every(i => i.closest('label')) }));
 check(pv.users.length === 3 && /合成さんA.*参加登録が減ります.*今：曲A・Vo.*戻した後：なし/.test(pv.users[0]) && /停止中のため通知しません.*戻した後：曲A・Vo、観覧（本番）/.test(pv.users[1]) && /（表示名なし）.*曲B・Gt.*曲B・Ba/.test(pv.users[2]), '影響ユーザーは1人1行（表示名・変更内容・今→戻した後）。停止中は通知しないと出す');
 check(pv.imgs === 0 && !pv.pwn && /<img/.test(pv.users[1]), '表示名のHTMLは実行せず文字として出す（textContent）');
 check(pv.checks === 3 && pv.labelled && !pv.btns.some(t => /全員/.test(t)), '各ユーザーにチェック欄（label付き）があり、「全員チェック」のボタンは無い');
 check(await page.locator('#snap-rb-run').isDisabled() && /3 人|3人/.test(await text('#snap-rb-hint')) && /0人を確認済み/.test(await text('#snap-rb-count')), '全員を確認するまで実行ボタンは無効（残り人数を出す）');
 await page.locator('#snap-rb-reason').fill('合成の戻し理由');
 await page.locator('#snap-chk-0').check(); await page.locator('#snap-chk-1').check();
 check(await page.locator('#snap-rb-run').isDisabled() && /2人を確認済み/.test(await text('#snap-rb-count')), '1人でも未確認なら、理由があっても実行できない');
 await page.locator('#snap-chk-1').uncheck(); await page.locator('#snap-chk-2').check(); await page.locator('#snap-chk-1').check();
 await page.locator('#snap-rb-reason').fill('');
 check(await page.locator('#snap-rb-run').isDisabled() && /理由/.test(await text('#snap-rb-hint')), '全員確認済みでも、理由が空なら実行できない');
 await page.locator('#snap-rb-reason').fill('合成の戻し理由');
 check(await page.locator('#snap-rb-run').isEnabled(), '全員確認済み・理由ありで実行ボタンが有効になる');
 await page.locator('#snap-chk-0').focus(); await page.keyboard.press('Space');
 check(!(await page.locator('#snap-chk-0').isChecked()) && await page.locator('#snap-rb-run').isDisabled(), 'チェック欄はキーボード（Space）で操作でき、外すと実行が無効に戻る');
 await page.keyboard.press('Space');

 // ---- 6 実行：確認→再認証→実行→結果（通知の3状態）----
 for (const [notify, re, cls] of [['queued', /積みました.*送信の完了や到達を意味しません/, ''], ['not-required', /通知は積んでいません/, ''], ['not-connected', /通知を積めませんでした.*送られていません/, 'error']]) {
  if (notify !== 'queued') { plans.preview.push(previewOk(ITEMS[0])); await page.locator('[data-snap-preview]').first().click(); await page.waitForSelector('#snap-users'); await checkAll(); await page.locator('#snap-rb-reason').fill('合成の戻し理由'); }
  rec.reauth.length = 0; rec.rollbacks.length = 0;
  plans.reauth.push(reauthOk); plans.rollbacks.push(doneOk(notify));
  await page.locator('#snap-rb-run').click();
  check(/3人の参加登録が変わり、メールとPushと受信箱で知らせます/.test(await text('#snap-rb-confirm-text')) && rec.reauth.length === 0 && rec.rollbacks.length === 0, '押すと確認（人数・知らせる旨）を出し、確認するまでAPIを呼ばない');
  await page.locator('#snap-rb-confirm-yes').click();
  await page.waitForSelector('#snap-run-result');
  const rb = rec.rollbacks[0], ra = rec.reauth[0];
  check(rec.reauth.length === 1 && Object.keys(ra).sort().join() === 'operationId,previewFingerprint,snapshotId' && ra.snapshotId === ITEMS[0].snapshotId && ra.previewFingerprint === FP && GUID.test(ra.operationId), '再認証のoptionsは {operationId, snapshotId, previewFingerprint} だけを送る');
  const cred = (() => { try { return JSON.parse(rb.credential); } catch { return null; } })();
  check(rec.rollbacks.length === 1 && Object.keys(rb).sort().join() === 'checks,credential,operationId,previewFingerprint,reason,snapshotId' && rb.operationId === ra.operationId && rb.reason === '合成の戻し理由' && rb.checks.length === 3 && rb.checks.every((c, i) => c.key === USERS[i].key && c.changeHash === USERS[i].changeHash) && cred && typeof cred.id === 'string' && cred.response && cred.response.authenticatorData && cred.response.signature, '実行は6項目・全員分の checks（key と changeHash）・仮想認証器の assertion（credential）を同じ操作番号で送る');
  check(re.test(await text('#snap-run-notify')) && (await text('#snap-run-result')).includes('参加登録が変わった人：3人') && /直前の状態を保存しました/.test(await text('#snap-run-result')) && (await page.locator('#snap-run-notify').getAttribute('data-notification')) === notify && ((await page.locator('#snap-run-notify').getAttribute('class')) || '') === cls, '結果に通知の状況（' + notify + '）を正直に出す。' + (notify === 'not-connected' ? '積めなかったと明示' : ''));
  check(await page.locator('#snap-preview').count() === 0, '実行後はプレビューを閉じ、同じ内容を再実行できない');
  check(await page.locator('#snap-run-requeue').count() === (notify === 'not-connected' ? 1 : 0), '「通知を積み直す」は積めなかった（not-connected）ときだけ出す（' + notify + '）');
  if (notify === 'not-connected') {
   // 積み直し：同じ本文を再送（再認証なし）。1回目は失敗（500でなく通信不能）→ 同じ画面に残る、2回目は成功。
   const first = JSON.stringify(rb), nReauth = rec.reauth.length, nRb = rec.rollbacks.length;
   plans.rollbacks.push(doneOk('not-connected', { replayed: true }));
   await page.locator('#snap-run-requeue').click();
   await page.waitForFunction(() => /まだ積めませんでした/.test(document.querySelector('#snap-run-requeue-note')?.textContent || ''));
   check(rec.rollbacks.length === nRb + 1 && JSON.stringify(rec.rollbacks[nRb]) === first && rec.reauth.length === nReauth && await page.locator('#snap-run-requeue').count() === 1 && (await page.locator('#snap-run-notify').getAttribute('data-notification')) === 'not-connected', '積み直しは同じ本文を再認証なしで再送し、まだ積めなければ積んだように見せない');
   plans.rollbacks.push(doneOk('queued', { replayed: true }));
   await page.locator('#snap-run-requeue').click();
   await page.waitForFunction(() => document.querySelector('#snap-run-notify')?.getAttribute('data-notification') === 'queued');
   check(rec.rollbacks.length === nRb + 2 && JSON.stringify(rec.rollbacks[nRb + 1]) === first && /積みました/.test(await text('#snap-run-notify')) && await page.locator('#snap-run-requeue').count() === 0 && rec.reauth.length === nReauth, '積み直しに成功したら通知の状況を「積みました」へ更新し、ボタンを消す（再認証・再実行なし）');
  }
 }
 check(rec.snapGet >= 3, '実行後に一覧を読み直す（直前の退避が出る）');
 lap('実行');

 // ---- 7 無効（404）：失敗でも成功でもなく「無効」として出す ----
 reset(); dflt.snapGet = listOk(); await open(E); await openTab();
 plans.preview.push(previewOk(ITEMS[0])); await preview(0); await checkAll(); await page.locator('#snap-rb-reason').fill('合成の戻し理由');
 plans.reauth.push(err(404, 'x')); await clickRun(); await page.waitForSelector('#snap-off');
 check(/ロールバックは現在無効です/.test(await text('#snap-off')) && /何も実行していません/.test(await runNote()) && rec.rollbacks.length === 0 && await page.locator('#snap-run-result').count() === 0 && await page.evaluate(noRealRollback), '再認証のoptionsが404なら「ロールバックは現在無効」と出し、実行APIを呼ばず、成功に見せない');
 check(await page.locator('#snap-rb-run').isDisabled() && /現在無効/.test(await text('#snap-rb-hint')), '無効と分かった後は実行ボタンを無効にする');
 await open(E); await openTab(); plans.preview.push(previewOk(ITEMS[0])); await preview(0); await checkAll(); await page.locator('#snap-rb-reason').fill('合成の戻し理由');
 plans.reauth.push(reauthOk); plans.rollbacks.push(err(404, 'x')); await clickRun(); await page.waitForSelector('#snap-off');
 check(rec.rollbacks.length === 1 && /ロールバックは現在無効です/.test(await runNote()) && await page.evaluate(noRealRollback), '実行APIが404のときも「無効」として出す');
 lap('無効');

 // ---- 8 各エラー：成功に見せない・固定語 ----
 const startRun = async (users = USERS) => { await open(E); await openTab(); plans.preview.push(previewOk(ITEMS[0], users)); await preview(0); await checkAll(); await page.locator('#snap-rb-reason').fill('合成の戻し理由'); };
 const cases = [
  [err(409, 'busy'), /別のバックアップまたはロールバックを実行中/], [err(409, 'incompatible'), /保存の形が変わった/], [err(409, 'conflict'), /衝突/], [err(409, 'too-many-users'), /多すぎる/], [err(409, 'reception-exists'), /受付（チェックイン）の記録/],
  [err(429, 'reauth-locked'), /ロックされています/], [err(429, 'throttled'), /操作が多すぎます/], [err(400, 'reauthentication'), /本人確認を確認できませんでした/], [err(400, 'checks'), /一致しません/], [err(503, 'disabled'), /設定されていません/],
  [{ status: 500, body: { error: 'x', code: 'verify', state: 'failed' } }, /検証に通りませんでした/], [{ status: 500, body: { error: 'x', code: 'failed', state: 'failed' } }, /ロールバックに失敗しました/]];
 await startRun();
 for (const [a, re] of cases) {
  if (await page.locator('#snap-rb-run').count() === 0) await startRun();
  if (await page.locator('#snap-preview-stale,#snap-preview-blocked').count()) await startRun();
  plans.reauth.push(reauthOk); plans.rollbacks.push(a);
  await clickRun(); await waitNote();
  const t = await runNote();
  check(re.test(t) && !/ロールバックを実行しました/.test(await secText()) && await page.locator('#snap-run-note.error').count() === 1 && !/@|localhost|rollback|exception|Exception/.test(t), '実行の失敗（' + a.status + ' ' + a.body.code + '）を成功に見せず、固定語だけで出す（理由・内部情報を出さない）');
 }
 // changed：再確認へ
 plans.reauth.push(reauthOk); plans.rollbacks.push(err(409, 'changed'));
 if (await page.locator('#snap-rb-run').count() === 0) await startRun();
 await clickRun(); await page.waitForSelector('#snap-preview-stale');
 check(/その間に登録が変わりました.*もう一度確認してください/.test(await text('#snap-preview-stale')) && await page.locator('#snap-rb-run').count() === 0, '409 changed は「その間に登録が変わりました」と出して実行を閉じ、再確認へ誘導する');
 plans.preview.push(previewOk(ITEMS[0], USERS, hex(64, 'fp2'))); await page.locator('#snap-preview-again').click(); await page.waitForSelector('#snap-users');
 check(await page.locator('#snap-users input:checked').count() === 0 && await page.locator('#snap-rb-run').isDisabled(), '再確認の後はチェックがすべて外れ、もう一度1人ずつ確認する必要がある');
 // 受付あり：プレビューが409 reception-exists
 await open(E); await openTab(); plans.preview.push(err(409, 'reception-exists')); await preview(0);
 check(/受付（チェックイン）の記録があるため戻せません/.test(await text('#snap-preview-blocked')) && await page.locator('#snap-rb-run,#snap-users,#snap-rb-reason').count() === 0 && await page.locator('#snap-preview-blocked[role=alert]').count() === 1, '受付の記録があるイベントは 409 reception-exists を明示し、影響一覧も実行ボタンも出さない');
 plans.preview.push(err(409, 'incompatible')); await page.locator('#snap-preview-close').click(); await preview(0);
 check(/保存の形が変わった/.test(await text('#snap-preview-blocked')) && await page.locator('#snap-rb-run').count() === 0, '版が違う（incompatible）なら実行を出さない');
 { const ok = previewOk(ITEMS[0]); ok.body.keptTables = ['チェックイン項目'];
   plans.preview.push(ok); await page.locator('#snap-preview-close').click(); await preview(0);
   check(/この項目は保管に無いため、今のまま残ります：チェックイン項目/.test(await text('#snap-kept')), '保管に無く今のまま残る項目を、戻す前の画面に出す'); }
 plans.preview.push('abort'); await page.locator('#snap-preview-close').click(); await preview(0);
 check(/通信できませんでした/.test(await text('#snap-preview-blocked')) && await page.locator('#snap-users,#snap-no-users').count() === 0, 'プレビューの通信失敗を「影響なし」に見せない');
 lap('エラー');

 // ---- 9 結果不明の再送は同じ operationId（再認証はやり直す）----
 await startRun(); rec.reauth.length = 0; rec.rollbacks.length = 0;
 plans.reauth.push(reauthOk); plans.rollbacks.push('abort'); plans.reauth.push(reauthOk); plans.rollbacks.push(doneOk('queued', { replayed: true }));
 await clickRun(); await waitNote();
 check(/実行されたかどうかを確認できません/.test(await runNote()) && await page.locator('#snap-run-result').count() === 0, '通信失敗は「実行されたか確認できない」と出し、成功に見せない');
 await clickRun(); await page.waitForSelector('#snap-run-result');
 check(rec.reauth.length === 2 && rec.rollbacks.length === 2 && rec.rollbacks[0].operationId === rec.rollbacks[1].operationId && rec.reauth[0].operationId === rec.reauth[1].operationId && rec.rollbacks[0].credential !== rec.rollbacks[1].credential && /二重には実行していません/.test(await text('#snap-run-result')), '再送は同じ operationId で、再認証をやり直し（credential は別）、再送の結果と分かる表示にする');
 // 二重クリック
 await startRun(); rec.reauth.length = 0; rec.rollbacks.length = 0; plans.reauth.push(reauthOk); plans.rollbacks.push(doneOk('queued'));
 await page.locator('#snap-rb-run').click(); await page.locator('#snap-rb-confirm-yes').dblclick(); await page.waitForSelector('#snap-run-result');
 check(rec.reauth.length === 1 && rec.rollbacks.length === 1, '実行の二重クリックでもAPIは1回ずつ（二重送信を防ぐ）');
 // 形式違いの200
 await startRun(); plans.reauth.push(reauthOk); plans.rollbacks.push({ status: 200, body: { state: 'completed' } }); await clickRun(); await waitNote();
 check(/確認できません/.test(await runNote()) && await page.locator('#snap-run-result').count() === 0, '形式違いの200は成功にしない');
 lap('冪等');

 // ---- 10 影響0人 ----
 await open(E); await openTab(); plans.preview.push(previewOk(ITEMS[0], [])); await preview(0);
 check(/参加登録が変わる人はいません/.test(await text('#snap-no-users')) && await page.locator('#snap-rb-run').isDisabled(), '影響0人は「変わる人はいません」と出し、理由を入れるまで実行できない');
 await page.locator('#snap-rb-reason').fill('合成の戻し理由'); plans.reauth.push(reauthOk); plans.rollbacks.push(doneOk('not-required'));
 check(await page.locator('#snap-rb-run').isEnabled(), '影響0人は全員チェック無しで、理由があれば実行できる');

 // ---- 11 担当管理者（全体管理者ではない）にも出る。一般は出ない ----
 asEventAdmin(E); reset(); dflt.snapGet = listOk(); await open(E); await openTab();
 check(await page.locator('[data-snap-preview]').count() === 3 && rec.snapGet === 1, '担当管理者にも区画が出る');
 asGeneral(); await open(E); await page.waitForTimeout(500);
 check(await page.locator(SEC).count() === 0, '権限を失うと区画は出ない');
 asGlobal();
 // 一覧の失敗
 reset(); dflt.snapGet = listOk(); plans.snapGet.push({ status: 500, body: { error: 'x' } }); await open(E); await openTab();
 check(/読み込めませんでした/.test(await text('#snap-error')) && await page.locator('#snap-items,#snap-empty,[data-snap-preview]').count() === 0 && await page.locator('#snap-retry').count() === 1, '一覧の取得失敗を「スナップショットなし」に見せず、再読み込みを出す');
 await page.locator('#snap-retry').click(); await page.waitForSelector('#snap-items');
 plans.snapGet.length = 0;

 // ---- 12 幅・明暗・キーボード ----
 await open(E); await openTab(); plans.preview.push(previewOk(ITEMS[0])); await preview(0);
 for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await page.emulateMedia({ colorScheme: scheme }); await page.waitForTimeout(40);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth && [...document.querySelectorAll('#snapshot-section button,#snapshot-section input')].every(e => e.getBoundingClientRect().right <= innerWidth + 1)), '幅' + width + '・' + scheme + 'で区画が横にあふれない');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await page.emulateMedia({ colorScheme: 'light' });
 const aria = await page.evaluate(() => ({ live: !!document.querySelector('#snap-run-note[aria-live]'), group: document.querySelector('#snap-rb-confirm') === null, lab: [...document.querySelectorAll('#snapshot-section button[data-snap-preview]')].every(b => b.getAttribute('aria-label')) }));
 check(aria.live && aria.lab, '結果欄は aria-live、各「影響を確認」は aria-label を持つ');

 // ---- 13 端末・URL・consoleへ秘密を残さない ----
 const leak = await page.evaluate(() => { const s = []; for (const st of [localStorage, sessionStorage]) for (let i = 0; i < st.length; i++) s.push(st.key(i) + '=' + st.getItem(st.key(i))); return s.join('\n') + '\n' + location.href; });
 const ops = [...rec.snapPost, ...rec.reauth, ...rec.rollbacks].map(b => b.operationId).filter(Boolean);
 check(!ops.some(x => leak.includes(x) || logs.some(l => l.includes(x))) && !logs.some(l => /credential|authenticatorData|合成の戻し理由/.test(l)), '操作番号・credential・理由を、端末ストレージ・URL・consoleへ残さない');
 check(errors.length === 0, 'ページ例外なし');
}

module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(ロールバック画面) 区画=' + await page.locator(SEC).count().catch(() => '?') + ' / 実行状態=' + await pick('#snap-run-note') + ' / 保存状態=' + await pick('#snap-take-note') + ' / 結果=' + await pick('#snap-run-result'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
