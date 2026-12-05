'use strict';
// 管理者の「参加者への通知」（任意通知）UI（WP25 PR④）の実ブラウザー検査。SEM_FOCUSED_MANUAL_NOTIFY=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET／POST /api/ui/events/{id}/notifications/manual・POST …/manual/preview）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態（参加者・停止中／メール未確認の利用者・全体管理者の付け外し）は、合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。
// 失敗の注入（400／401／403／404／409／429／500・通信失敗・形式違いの200）は page.route で応答を差し替える。送信の流量（ユーザー別5回/分）を超えないよう、実サーバーへ届く送信は4回に抑える（残りは注入）。
// 確認できること／できないことは docs/ui/MANUAL-NOTIFICATION-CONNECTION.ja.md の「UI接続（WP25 PR④）」に記す。受信箱への到達・Push・メールの実送信・実機・人の受入はここでは確認しない。
const crypto = require('node:crypto');
const NAME = '合成任意通知センチネル';
const ME = 'synthetic-user';
const XA = 'nt-a', XB = 'nt-b', XC = 'nt-c', XD = 'nt-d', XS = 'nt-suspended', XU = 'nt-unconfirmed', XN = 'nt-nonparticipant';
const EVIL = '<img src=x onerror=window.__xss=1>危険', GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const TAB = '[data-ops-tab="messages"]', PANE = '[data-ops-pane="messages"]', CONFIRM = '参加者への通知の確認';

async function body({ page, context, base, check, database, errors, readLimits }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('管理者の任意通知UI: タブ・入力検査・確認モーダル（宛先人数）・送信・連打・冪等再送・各エラー・権限・履歴（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（通信・画面のログ） ----
 const sends = [], previews = [], histories = [], logs = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base || !/\/notifications\/manual(\/preview)?$/.test(u.pathname)) return;
  if (r.method() === 'GET') histories.push(u.pathname + u.search);
  else if (/\/preview$/.test(u.pathname)) previews.push(r.postData() || '');
  else sends.push(r.postData() || '');
 });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 送信・プレビュー・履歴の応答を差し替える。キューの先頭から1回ずつ消費し、空なら本物へ通す（プレビューは fakePreview のとき既定で偽の4人） ----
 const sendPlan = [], histPlan = [], previewPlan = [];
 let fakePreview = false;
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 await page.route('**/api/ui/events/*/notifications/manual', async route => {
  const req = route.request();
  const plan = req.method() === 'GET' ? histPlan : sendPlan, a = plan.shift();
  if (!a || a === 'pass') return route.fallback();
  if (a === 'abort') return route.abort('failed');
  if (a === 'passThenAbort') { await route.fetch(); return route.abort('failed'); } // サーバーは処理したが応答が届かない
  return answer(route, a);
 });
 await page.route('**/api/ui/events/*/notifications/manual/preview', async route => {
  const a = previewPlan.shift();
  if (a === 'abort') return route.abort('failed');
  if (a && a !== 'pass') return answer(route, a);
  if (fakePreview && !a) return answer(route, { status: 200, body: { recipientCount: 4, recipientMax: 1000 } });
  return route.fallback();
 });
 const fakeSent = (count = 4) => ({ status: 200, body: { id: 'mno:' + crypto.randomBytes(8).toString('hex'), recipientCount: count, sentAt: new Date().toISOString() } });

 // ---- 合成データ ----
 const mkEvent = async title => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] });
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [song('k0', 'A'), song('k1', 'B')], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 const mkUser = (id, name, enabled = 1, confirmed = 1) => {
  run('INSERT INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)', id, name, enabled, 0, 0, confirmed, 0, 0, 0, 0);
  run("INSERT INTO UserProfiles (UserId, CallName, Icon, Reading, RowVersion, SocialJson) VALUES (?,?,?,?,0,'[]')", id, name, '🎵', name);
 };
 const assign = async (E, title, user) => run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT p.Id FROM SongParts p JOIN Songs s ON s.Id = p.SongId WHERE p.EventId = ? AND s.Title = ?)', user, (await apiGet('/api/ui/events/' + E)).phaseId, E, title);
 const spectate = (E, user) => run('INSERT OR IGNORE INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, user, '2031-01-01T00:00:00.000Z', user);
 const ops = E => get('SELECT COUNT(*) AS n FROM ManualNotificationOperations WHERE EventId = ?', E).n;
 const recips = E => get('SELECT COUNT(*) AS n FROM ManualNotificationRecipients WHERE EventId = ?', E).n;

 // ---- 画面操作 ----
 const open = async (E, title) => { await page.goto(base + '/#/'); await page.waitForTimeout(100); await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const openTab = async () => { await page.locator(TAB).click(); await page.waitForFunction(() => { const h = document.querySelector('#manual-notify-history'); return h && !/読み込んでいます|開くと送信履歴/.test(h.textContent); }); };
 const field = async (t, b) => { if (t !== null) await page.locator('#manual-notify-title').fill(t); if (b !== null) await page.locator('#manual-notify-body').fill(b); };
 const status = () => page.locator('#manual-notify-status').textContent();
 const title = () => page.locator('#dialog-title').textContent();
 const submitText = () => page.locator('#modal-submit').textContent();
 const err = () => page.locator('#modal-error').textContent();
 const dialogText = () => page.locator('#dialog-body').evaluate(b => b.innerText.replace(/\s+/g, ' ').trim());
 const isOpen = () => page.evaluate(() => document.querySelector('#dialog').open);
 const openConfirm = async () => { await page.locator('#manual-notify-open').click(); await page.waitForFunction(t => document.querySelector('#dialog').open && document.querySelector('#dialog-title').textContent === t, CONFIRM); };
 const submitLabelWait = label => page.waitForFunction(l => document.querySelector('#modal-submit').textContent === l && !document.querySelector('#modal-submit').disabled, label);
 const ready = async () => { await openConfirm(); await submitLabelWait('受信箱へ送る'); };
 const errWait = () => page.waitForFunction(() => (document.querySelector('#modal-error')?.textContent.length > 0 || document.querySelector('#modal-submit').textContent === '閉じる') && !document.querySelector('#modal-form').getAttribute('aria-busy')?.includes('true'));
 const closeDialog = async () => { await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').close()); await page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.manualNotify); };
 const fields = () => page.evaluate(() => [document.querySelector('#manual-notify-title').value, document.querySelector('#manual-notify-body').value]);
 const rows = () => page.evaluate(() => [...document.querySelectorAll('#manual-notify-table tbody tr')].map(r => r.innerText.replace(/\s+/g, ' ').trim()));
 const lastSend = () => JSON.parse(sends[sends.length - 1]);

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person'); // CSP監視の初期化スクリプトを現在の文書へも効かせる
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const E = await mkEvent(NAME);
 mkUser(XA, '演奏者A'); mkUser(XB, '演奏者B'); mkUser(XC, '観覧者C'); mkUser(XD, '観覧者D'); mkUser(XS, '停止中', 0, 1); mkUser(XU, 'メール未確認', 1, 0); mkUser(XN, '非参加者');
 await assign(E, 'A', XA); await assign(E, 'B', XB); spectate(E, XC); spectate(E, XD); spectate(E, XS); spectate(E, XU);
 lap('準備');

 // ---- 1 権限のない利用者：タブを出さず、APIも呼ばない ----
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 await open(E, NAME); await page.waitForTimeout(800);
 check(await page.locator(TAB + ', ' + PANE + ', #manual-notify-open').count() === 0 && histories.length === 0 && sends.length === 0 && previews.length === 0, '一般の利用者には「参加者への通知」タブを出さず、履歴・プレビュー・送信のAPIも呼ばない');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);

 // ---- 2 管理者：タブ・履歴1回・文言（Push／メールを送らない・既読や到達を保証しない） ----
 await open(E, NAME);
 check(await page.locator(TAB).count() === 1 && (await page.locator(TAB).textContent()) === '参加者への通知' && histories.length === 0, '管理者にだけタブが出る。タブを開くまで履歴は読まない（GET 0回）');
 await openTab();
 check(histories.length === 1 && histories[0].endsWith('/notifications/manual') && (await page.locator('#manual-notify-history').textContent()).includes('送信履歴はまだありません'), 'タブを開くと履歴を1回だけ読み、0件は「まだありません」（偽の成功・件数を出さない）');
 const pane = await page.locator(PANE).innerText();
 check(/受信箱へ届けます/.test(pane) && /Push通知は、受信者が端末を登録し、サイト全体のPush配信が有効な場合に限り、別途送られることがあります/.test(pane) && /メールは送りません/.test(pane) && /既読や到達は保証しません/.test(pane) && !/デモ|模擬|必ず届|既読になります|Push通知は送りません|Push通知・メールは送りません/.test(pane) && /通知ルール（ON\/OFF）は「通知管理」画面で設定します/.test(pane) && /予約に基づき、端末の登録とサーバーの送信設定がある場合だけPush通知が送られます（到達は保証されません）/.test(pane) && !/順次接続/.test(pane), '文言は受信箱へ届けることを述べ、Pushは条件付きで別途送られ得る・メールは送らない・既読や到達は保証しない・ルールがONの開催・準備の通知は予約に基づき条件付きでPush通知が送られる旨を明示（旧「Push通知は送りません」を出さない。デモ・模擬を出さない）');
 await page.locator('[data-event-tab="main"]').click(); await page.locator(TAB).click(); await page.locator(TAB).click(); await page.waitForTimeout(200);
 check(histories.length === 1, 'タブの切替・再選択では履歴を取り直さない（画面表示ごとの新規GETは1回）');
 lap('タブ');

 // ---- 3 入力検査（送らない・入力を残す・前後空白・文字数はコードポイント） ----
 const tryOpen = async (t, b) => { await field(t, b); await page.locator('#manual-notify-open').click(); await page.waitForTimeout(120); };
 await tryOpen('', ''); check((await status()).includes('件名を入力') && !(await isOpen()) && previews.length === 0 && sends.length === 0, '空の件名は送らず案内する（プレビュー・送信なし）');
 await tryOpen('   ', 'x'); check((await status()).includes('件名を入力') && previews.length === 0, '空白だけの件名は送らない');
 await tryOpen('件名', '  '); check((await status()).includes('本文を入力') && previews.length === 0, '空白だけの本文は送らない');
 await tryOpen('あ'.repeat(81), 'x'); check((await status()).includes('80文字まで') && previews.length === 0 && (await fields())[0].length === 81, '件名81字は送らず案内し、入力を残す');
 await tryOpen('件名', 'あ'.repeat(2001)); check((await status()).includes('2000文字まで') && previews.length === 0, '本文2001字は送らず案内する');
 await tryOpen('件名', 'a\u0007b'); check((await status()).includes('使えない文字') && previews.length === 0 && (await page.locator('#manual-notify-status').getAttribute('role')) === 'alert', '制御文字の本文は送らず案内する（role=alert）');
 await field('abcde', '日本語'); check((await page.locator('#manual-notify-title-count').textContent()).startsWith('5 / 80') && (await page.locator('#manual-notify-body-count').textContent()).startsWith('3 / 2000'), '文字数の表示');
 await tryOpen('😀'.repeat(80), 'x');
 check(await isOpen() && (await title()) === CONFIRM && previews.length === 1, '絵文字80個（UTF-16で160）はコードポイントで数えるため80字として通る（プレビューへ進む）');
 await submitLabelWait('受信箱へ送る'); await closeDialog();
 check(sends.length === 0 && (await fields())[0] === '😀'.repeat(80), '確認を「戻る」で閉じても送信せず、入力が残る');
 lap('入力検査');

 // ---- 4 確認モーダル：宛先人数（有効・メール確認済みの現在の参加登録者だけ）と文言 ----
 await field(' ' + EVIL + ' ', ' 1行目\n2行目 ');
 await ready();
 const m = await page.evaluate(() => ({ imgs: document.querySelectorAll('#dialog-body img').length, xss: window.__xss === 1, whole: document.querySelector('#dialog').textContent, attr: document.querySelector('#dialog').dataset.manualNotify, strong: document.querySelector('#manual-notify-confirm-text strong').textContent, cancel: document.querySelector('#cancel').textContent }));
 const t4 = await dialogText();
 check(previews.length === 2 && previews[1] === '{}', '確認を開いたときだけ宛先人数のプレビューを送る（本文は {} だけ）');
 check(t4.includes('宛先：4人') && m.strong === EVIL && m.imgs === 0 && !m.xss && t4.includes('1行目') && t4.includes('2行目'), '宛先は4人（停止中・メール未確認・非参加者を含めない）。件名は前後の空白を除いた文字として表示（HTMLを実行しない）');
 check(/メールは送りません/.test(m.whole) && /Push通知は、受信者が端末を登録し、サイト全体のPush配信が有効な場合に限り、別途送られることがあります/.test(m.whole) && !/Push通知・メールは送りません/.test(m.whole) && /既読や到達は保証しません/.test(m.whole) && m.cancel === '戻る' && m.attr === 'confirm' && (await submitText()) === '受信箱へ送る', 'モーダルは受信箱へ届けるだけと明示し、既読・到達を保証しない。「戻る」「受信箱へ送る」');
 lap('確認');

 // ---- 5 送信：二重クリックでPOST1回・requestId・トースト・履歴へ即時反映・入力のクリア ----
 const before = { ops: ops(E), rec: recips(E), hist: histories.length };
 await page.locator('#modal-submit').dblclick();
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await page.waitForFunction(() => document.querySelectorAll('#manual-notify-table tbody tr').length === 1);
 const s1 = lastSend();
 check(sends.length === 1 && Object.keys(s1).sort().join() === 'body,requestId,title' && GUID.test(s1.requestId) && s1.title === EVIL && s1.body === '1行目\n2行目', '二重クリックでもPOSTは1回。本文は {title, body, requestId}（前後の空白を除く・requestIdはGUID）');
 check(ops(E) === before.ops + 1 && recips(E) === before.rec + 4, '実サーバーに保存されたのは1件・宛先4人');
 const tst = await page.evaluate(() => ({ t: document.querySelector('#toast').textContent, d: getComputedStyle(document.querySelector('#toast')).display }));
 check(tst.t === '4人の受信箱へ届けました' && tst.d !== 'none' && (await status()).includes('メールは送っていません') && (await status()).includes('別途送られることがあります（到達は保証しません）') && !(await status()).includes('Push通知・メールは送っていません') && (await fields()).every(x => x === ''), '成功を応答で確認してからトースト・状態を表示し、入力を空に戻す');
 const r1 = await rows();
 check(r1.length === 1 && r1[0].includes(EVIL) && r1[0].includes('4人') && histories.length === before.hist && await page.evaluate(() => !window.__xss && document.querySelectorAll('#manual-notify-table img').length === 0), '履歴へ応答から即時に反映（履歴の再取得なし・HTMLは文字として表示）');
 lap('送信');

 // ---- 6 冪等再送：サーバーは処理したが応答が届かない → 同じ requestId で再送しても1件 ----
 await field('冪等テスト', '本文X');
 await ready(); sendPlan.push('passThenAbort');
 await page.locator('#modal-submit').click(); await errWait();
 const s2 = lastSend();
 check((await err()).includes('通信できませんでした') && (await err()).includes('二重には送られません') && (await submitText()) === '結果を確認して再送する' && ops(E) === before.ops + 2 && (await fields()).join() === '冪等テスト,本文X' && (await rows()).length === 1, '応答が届かないときは結果不明として案内（成功と表示しない・入力を残す・履歴へ足さない）');
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await page.waitForFunction(() => document.querySelectorAll('#manual-notify-table tbody tr').length === 2);
 check(sends.length === 3 && lastSend().requestId === s2.requestId && ops(E) === before.ops + 2 && recips(E) === before.rec + 8 && (await rows()).filter(x => x.includes('冪等テスト')).length === 1, '同じ requestId で再送すると保存済みの結果が返り、1件のまま（二重送信にならない・履歴も1行）');
 lap('冪等');

 // ---- 7 失敗の注入（入力を残す・履歴へ足さない・成功と表示しない）。以降は偽のプレビューを使い、サーバーの流量を使わない ----
 fakePreview = true; forget(/\/notifications\/manual/);
 const nrows = (await rows()).length;
 const fail = async (a, expect, label, lbl) => {
  await field('失敗テスト', '本文F'); const n = sends.length;
  await ready(); sendPlan.push(a); await page.locator('#modal-submit').click(); await errWait();
  const e = (await err()) + (await dialogText()), l = await submitText();
  check(e.includes(expect) && sends.length === n + 1 && (await fields()).join() === '失敗テスト,本文F' && (await rows()).length === nrows && (lbl ? l === lbl : true), label + '：' + expect + '（入力を残し、履歴へ足さない）');
  return l;
 };
 await fail({ status: 500, body: { error: 'x' } }, 'サーバーでエラー', '500', '結果を確認して再送する'); await closeDialog();
 const idUnknown = lastSend().requestId;
 await field('失敗テスト', '本文F'); await ready(); sendPlan.push({ status: 200, body: { ok: true } }); await page.locator('#modal-submit').click(); await errWait();
 check(lastSend().requestId === idUnknown && (await err()).includes('応答を確認できません') && (await err()).includes('二重には送られません'), '結果不明（500）の後、モーダルを開き直しても同じ requestId で再送し、形式違いの200は成功と表示しない');
 await closeDialog();
 await field(null, '本文F2'); await ready(); sendPlan.push('abort'); await page.locator('#modal-submit').click(); await errWait(); await closeDialog();
 check(lastSend().requestId !== idUnknown && lastSend().body === '本文F2', '内容を変えたら新しい requestId を使う');
 await field('失敗テスト', '本文F');
 await fail({ status: 400, body: { error: 'x', code: 'noRecipients' } }, '宛先がいません', '400 noRecipients', '閉じる'); await closeDialog();
 await fail({ status: 400, body: { error: 'x', code: 'body' } }, '入力内容を受け付けられませんでした', '400', null); await closeDialog();
 await fail({ status: 409, body: { error: 'x', code: 'recipientLimit' } }, '上限', '409 recipientLimit', '閉じる'); await closeDialog();
 const idBefore409 = lastSend().requestId;
 await fail({ status: 409, body: { error: 'x', code: 'requestId' } }, '送信番号が重複', '409 requestId', null); await closeDialog();
 await field('失敗テスト', '本文F'); await ready(); sendPlan.push({ status: 500, body: { error: 'x' } }); await page.locator('#modal-submit').click(); await errWait(); await closeDialog();
 check(lastSend().requestId !== idBefore409 && lastSend().requestId !== undefined, '409 requestId の後は新しい requestId で送り直す');
 await fail({ status: 429, body: { error: 'x' } }, '送信回数が多すぎます', '429', null); await closeDialog(); forget(/\/notifications\/manual/);
 await fail({ status: 403, body: { error: 'x' } }, '権限', '403', null); await closeDialog();
 lap('失敗');

 // ---- 8 プレビューの失敗・0人・上限超過（送らない） ----
 await field('失敗テスト', '本文F'); const ns = sends.length;
 previewPlan.push({ status: 429, body: { error: 'x' } }); await page.locator('#manual-notify-open').click(); await page.waitForFunction(() => document.querySelector('#modal-submit').textContent === '宛先の人数を確認し直す'); forget(/\/notifications\/manual\/preview/);
 check((await err()).includes('送信していません') && (await dialogText()).includes('確認できませんでした'), 'プレビューが失敗したら送信せず、確認し直しを案内する');
 await page.locator('#modal-submit').click(); await submitLabelWait('受信箱へ送る'); check((await dialogText()).includes('宛先：4人'), '「宛先の人数を確認し直す」で再取得して送信へ進める'); await closeDialog();
 previewPlan.push({ status: 200, body: { recipientCount: 0, recipientMax: 1000 } }); await page.locator('#manual-notify-open').click(); await submitLabelWait('閉じる');
 check((await dialogText()).includes('宛先がいません') && sends.length === ns, '宛先0人は送信できない（送信ボタンは「閉じる」）'); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 previewPlan.push({ status: 200, body: { recipientCount: 1001, recipientMax: 1000 } }); await page.locator('#manual-notify-open').click(); await submitLabelWait('閉じる');
 check((await dialogText()).includes('上限（1000人）を超えています') && sends.length === ns, '宛先が上限超過なら送信できない'); await closeDialog();
 previewPlan.push({ status: 200, body: { recipientCount: 'x', recipientMax: 1000 } }); await page.locator('#manual-notify-open').click(); await page.waitForFunction(() => document.querySelector('#modal-submit').textContent === '宛先の人数を確認し直す'); await closeDialog();
 check(sends.length === ns, '形式違いのプレビューは失敗として扱う（送らない）');
 lap('プレビュー');

 // ---- 9 注入した成功の反映（上限50件・履歴の件数） ----
 await field('注入成功', '本文S'); await ready(); sendPlan.push(fakeSent(3)); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 const r9 = await rows();
 check(r9.length === nrows + 1 && r9[0].includes('注入成功') && r9[0].includes('3人') && (await page.evaluate(() => document.querySelector('#toast').textContent)) === '3人の受信箱へ届けました', '成功の応答から履歴の先頭へ反映する（新しい順）');

 // ---- 10 編集mode中は無効 ----
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit'); await page.waitForTimeout(300);
 await page.locator(TAB).click();
 check(await page.locator('#manual-notify-open').isDisabled(), '編集mode中は「内容を確認して送信」が無効');
 await page.locator('#cancel-edit').click(); await page.waitForFunction(() => !document.querySelector('#cancel-edit')); await page.waitForTimeout(200);
 lap('編集');

 // ---- 11 幅・明暗（横はみ出しなし） ----
 await page.locator(TAB).click();
 for (const width of [320, 390, 768, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await page.emulateMedia({ colorScheme: scheme }); await page.waitForTimeout(60);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth && document.querySelector('#manual-notify-open').getBoundingClientRect().right <= innerWidth), '幅' + width + '・' + scheme + 'で横はみ出しなし');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await page.emulateMedia({ colorScheme: 'light' });

 // ---- 12 履歴の失敗：偽の空を出さず再読み込みできる／50件の注記 ----
 histPlan.push({ status: 500, body: { error: 'x' } }); const h0 = histories.length;
 await open(E, NAME); await page.locator(TAB).click(); await page.waitForSelector('#retry-manual-notify-history');
 check((await page.locator('#manual-notify-history').textContent()).includes('空とは限りません') && histories.length === h0 + 1 && await page.locator('#manual-notify-table').count() === 0, '履歴の取得に失敗したら偽の空を出さず再読み込みを出す');
 await page.locator('#retry-manual-notify-history').click(); await page.waitForSelector('#manual-notify-table');
 check(histories.length === h0 + 2 && (await rows()).length >= 2, '再読み込みで履歴が出る（GETは操作ごとに1回）');
 const many = Array.from({ length: 50 }, (_, i) => ({ id: 'h' + i, title: '件名' + i, body: '本文', recipientCount: 2, sentAt: new Date(Date.now() - i * 1000).toISOString() }));
 histPlan.push({ status: 200, body: { notifications: many, truncated: true } });
 await open(E, NAME); await page.locator(TAB).click(); await page.waitForFunction(() => document.querySelectorAll('#manual-notify-table tbody tr').length === 50);
 check((await page.locator('#manual-notify-history').textContent()).includes('最大50件'), '履歴が50件のときは「最大50件」の注記を出す');
 histPlan.push({ status: 200, body: { notifications: [], truncated: 'x' } });
 await open(E, NAME); await page.locator(TAB).click(); await page.waitForSelector('#retry-manual-notify-history');
 check(await page.locator('#manual-notify-table').count() === 0, '形式違いの履歴は失敗として扱う');
 lap('履歴');

 // ---- 13 権限を失った管理者：404は「送信していません」と案内し、タブは消える（実サーバー） ----
 await open(E, NAME); await openTab(); await field('権限テスト', '本文P'); fakePreview = false;
 await ready();
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const o13 = ops(E);
 await page.locator('#modal-submit').click(); await page.waitForFunction(() => document.querySelector('#modal-submit').textContent === '閉じる' && !document.querySelector('#modal-form').getAttribute('aria-busy')?.includes('true'));
 check((await dialogText()).includes('送れなくなりました') && (await dialogText()).includes('送信していません') && ops(E) === o13, '権限を失った後：404を「送れなくなりました」と案内（送信しない）');
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => !document.querySelector('[data-ops-tab="messages"]'), null, { timeout: 25000 });
 check(await page.locator(TAB).count() === 0, '閉じるとタブは消える');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 lap('権限');

 // ---- 14 401：ログインへ戻し、成功と表示しない（サーバーのセッションは有効なので再読込で戻る） ----
 fakePreview = true;
 await open(E, NAME); await openTab(); await field('失効テスト', '本文K'); await ready(); sendPlan.push({ status: 401, body: { error: 'x' } });
 await page.locator('#modal-submit').click(); await page.waitForSelector('#login-form'); forget(/\/notifications\/manual/);
 check(!(await isOpen()) && await page.locator(PANE).count() === 0, '401：モーダルを閉じてログインへ戻し、通知画面を残さない');
 fakePreview = false; await page.reload();

 // ---- 15 秘密・通知内容を端末・URL・console へ残さない／外部通信・例外なし ----
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 const leak = await page.evaluate(() => { const s = []; for (const st of [localStorage, sessionStorage]) for (let i = 0; i < st.length; i++) s.push(st.key(i) + '=' + st.getItem(st.key(i))); return s.join('\n') + '\n' + location.href; });
 const sentTexts = ['冪等テスト', '失敗テスト', '権限テスト', '失効テスト', '本文X', '本文F', EVIL];
 check(!sentTexts.some(x => leak.includes(x) || logs.some(l => l.includes(x))) && !secret.some(x => leak.includes(x) || logs.some(l => l.includes(x))), '通知の件名・本文・メール等を、端末ストレージ・URL・consoleへ残さない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （送信POST ' + sends.length + '・プレビューPOST ' + previews.length + '・履歴GET ' + histories.length + '）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(任意通知) ダイアログ=' + await page.evaluate(() => document.querySelector('#dialog')?.open).catch(() => '?') + ' / タイトル=' + await pick('#dialog-title') + ' / 本文=' + await pick('#dialog-body') + ' / エラー=' + await pick('#modal-error') + ' / 状態=' + await pick('#manual-notify-status') + ' / 履歴=' + await pick('#manual-notify-history') + ' / 入力=' + JSON.stringify(await page.evaluate(() => [document.querySelector('#manual-notify-title')?.value, document.querySelector('#manual-notify-body')?.value]).catch(() => '?')) + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
