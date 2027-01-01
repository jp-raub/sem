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
 const fakeSent = (count = 4, pushMode = 'on', pushAdmitted = false, mail = true) => ({ status: 200, body: { id: 'mno:' + crypto.randomBytes(8).toString('hex'), recipientCount: count, sentAt: new Date().toISOString(), pushMode, pushAdmitted, mail } });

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
 check(/受信箱へ届けます/.test(pane) && /Push通知は下の指定に従い、受信者が端末を登録し、サイト全体のPush配信が有効な場合に限り送られます/.test(pane) && /メールは、下の指定でオンにしたときだけ、受け取りを有効にしている宛先に送られます/.test(pane) && /既読や到達は保証しません/.test(pane) && !/デモ|模擬|必ず届|既読になります|Push通知は送りません|Push通知・メールは送りません/.test(pane) && /通知ルール（ON\/OFF）は「通知管理」画面で設定します/.test(pane) && /予約に基づき、端末の登録とサーバーの送信設定がある場合だけPush通知が送られます（到達は保証されません）/.test(pane) && !/順次接続/.test(pane), '文言は受信箱へ届けることを述べ、Pushは条件付きで別途送られ得る・メールは送らない・既読や到達は保証しない・ルールがONの開催・準備の通知は予約に基づき条件付きでPush通知が送られる旨を明示（旧「Push通知は送りません」を出さない。デモ・模擬を出さない）');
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
 check(/メール：送る。件名と本文がそのままメールに載ります/.test(m.whole) && /Push通知：オン。受信者が端末を登録し、オプトアウトしておらず、サイト全体のPush配信が有効な場合に限り、別途送られることがあります/.test(m.whole) && !/Push通知・メールは送りません/.test(m.whole) && /既読や到達は保証しません/.test(m.whole) && m.cancel === '戻る' && m.attr === 'confirm' && (await submitText()) === '受信箱へ送る', 'モーダルは受信箱へ届けるだけと明示し、既読・到達を保証しない。「戻る」「受信箱へ送る」');
 lap('確認');

 // ---- 5 送信：二重クリックでPOST1回・requestId・トースト・履歴へ即時反映・入力のクリア ----
 const before = { ops: ops(E), rec: recips(E), hist: histories.length };
 await page.locator('#modal-submit').dblclick();
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await page.waitForFunction(() => document.querySelectorAll('#manual-notify-table tbody tr').length === 1);
 const s1 = lastSend();
 check(sends.length === 1 && Object.keys(s1).sort().join() === 'body,mail,pushMode,requestId,title' && s1.pushMode === 'on' && s1.mail === true && GUID.test(s1.requestId) && s1.title === EVIL && s1.body === '1行目\n2行目', '二重クリックでもPOSTは1回。本文は {title, body, requestId, pushMode:on}（前後の空白を除く・requestIdはGUID）');
 check(ops(E) === before.ops + 1 && recips(E) === before.rec + 4, '実サーバーに保存されたのは1件・宛先4人');
 const tst = await page.evaluate(() => ({ t: document.querySelector('#toast').textContent, d: getComputedStyle(document.querySelector('#toast')).display }));
 check(tst.t === '4人の受信箱へ届けました' && tst.d !== 'none' && (await status()).includes('メールの配信を受け付けました') && (await status()).includes('Pushの配信は受け付けていません') && !(await status()).includes('Push通知・メールは送っていません') && (await fields()).every(x => x === ''), '成功を応答で確認してからトースト・状態を表示し、入力を空に戻す');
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


 // ---- 10b 通知ごとのPush指定・強制送信（オフ／オン／強制・理由・注意文・全体スイッチOFFの表示・履歴のPush列・流量制限） ----
 const switchGets = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && u.pathname === '/api/ui/admin/push-service' && r.method() === 'GET') switchGets.push(u.pathname); });
 const modeRadio = v => page.locator('#manual-notify-push-' + v);
 const visible = sel => page.locator(sel).evaluate(el => el.getClientRects().length > 0 && getComputedStyle(el).visibility !== 'hidden' && el.checkVisibility()).catch(() => false);
 const FORCE_NOTE = '利用者がオプトアウトしていても送ります。実行理由は記録されます。';
 const reason = v => page.locator('#manual-notify-force-reason').fill(v);
 // T59：強制送付は送信ボタンの下のサブメニュー（折りたたまない）。理由→専用ボタン→確認モーダルで対象人数を入力。
 const forceMenu = async () => { await page.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)))); };
 const forceOpen = () => page.locator('#manual-notify-force-open').click();
 const typeCount = async () => { await page.waitForFunction(() => /宛先：\d+人/.test(document.querySelector('#manual-notify-count')?.textContent || '') && document.querySelector('#manual-notify-force-count')); const n = (await page.locator('#manual-notify-count').textContent()).match(/宛先：(\d+)人/)[1]; await page.locator('#manual-notify-force-count').fill(n); await submitLabelWait('強制して送る'); };
 const forceReady = async () => { await forceOpen(); await typeCount(); };
 await page.setViewportSize({ width: 1440, height: 900 }); await page.emulateMedia({ colorScheme: 'light' });
 fakePreview = false; switchGets.length = 0;
 await open(E, NAME); await openTab();
 check(await modeRadio('on').isChecked() && !(await modeRadio('off').isChecked()) && (await page.locator('#manual-notify-push-force').count()) === 0 && (await page.locator('input[name="manual-notify-push-mode"]').count()) === 2, 'Push通知の選択は オフ／オン の2つで、既定は「オン」（強制は送信ボタンの下のサブメニューへ移した）');
 check(await visible('#manual-notify-force') && await visible('#manual-notify-force-open'), '強制送付の理由の入力と専用ボタンは、折りたたまず常に出す');
 await page.waitForFunction(() => document.querySelector('#manual-notify-push-switch') !== null);
 check(switchGets.length === 1 && await visible('#manual-notify-push-switch') && (await page.locator('#manual-notify-push-switch').textContent()).includes('Pushは送られません'), '全体管理者：Push配信が無効（実サーバーはVAPID未設定）なら、Pushが送られない旨を表示する（既存のGETを1回だけ読む）');
 await modeRadio('off').check();
 check(await visible('#manual-notify-push-switch') && await visible('#manual-notify-force'), '強制送付の欄は折りたたまず常に出すので、オフを選んでも全体スイッチの注意は強制送付の欄に出し続ける');
 await forceMenu();
 check(await visible('#manual-notify-force') && (await page.locator('#manual-notify-force-notice').textContent()) === FORCE_NOTE && await visible('#manual-notify-push-switch') && await visible('#manual-notify-force-open'), '強制送付のメニューを開くと、理由の入力と注意文「' + FORCE_NOTE + '」と専用ボタンが出る（Push配信が無効の注意も出る）');
 await page.locator(TAB).click(); await page.locator('[data-event-tab="main"]').click(); await page.locator(TAB).click(); await page.waitForTimeout(200);
 check(switchGets.length === 1, 'タブの切替では全体スイッチを読み直さない（読取枠を使わない）');
 // 強制の入力検査（理由が空・空白・201字は送らず、理由の欄へ案内。プレビューも送らない）
 const np = previews.length;
 await field('強制の件名', '強制の本文'); await reason(''); await forceOpen(); await page.waitForTimeout(120);
 check((await status()).includes('強制送信の理由を入力') && previews.length === np && await page.evaluate(() => document.activeElement.id) === 'manual-notify-force-reason', '強制：理由が空なら送らず、理由の欄へ案内する');
 await reason('   '); await forceOpen(); await page.waitForTimeout(120);
 check((await status()).includes('強制送信の理由を入力') && previews.length === np, '強制：空白だけの理由は送らない');
 await reason('あ'.repeat(201)); await forceOpen(); await page.waitForTimeout(120);
 check((await status()).includes('200文字まで') && previews.length === np && (await page.locator('#manual-notify-force-reason-count').textContent()).startsWith('201 / 200'), '強制：理由201字は送らず案内する（文字数表示つき）');
 // 強制の確認モーダル（理由・注意文・送信ボタン・Push配信が無効の旨）。ここでは送らない（実サーバーへの送信は後段の1回だけ。送信の流量制限5回/分を超えないため）
 await reason('  合成の強制理由 緊急の連絡  '); await forceOpen();
 await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#dialog-title').textContent === '参加者への通知の確認' && document.querySelector('#modal-submit').textContent === '強制して送る' && document.querySelector('#manual-notify-force-count'));
 const fm = await dialogText();
 check(fm.includes('Push通知：強制。' + FORCE_NOTE) && fm.includes('強制の理由：合成の強制理由 緊急の連絡') && fm.includes('サイト全体のPush配信が無効（送信設定のVAPIDが未設定）のため、Pushは送られません') && fm.includes('宛先：4人'), '確認モーダルに 強制・注意文・理由（前後の空白を除く）・Push配信が無効の旨・宛先人数を出す');
 check(await page.locator('#modal-submit').isDisabled() && (await dialogText()).includes('対象人数（4人。Pushをオプトアウトした人を含みます）と同じ数字を入力'), '強制の確認モーダル：対象人数の入力が空のあいだは送れない');
 await page.locator('#manual-notify-force-count').fill('3'); check(await page.locator('#modal-submit').isDisabled(), '強制の確認モーダル：違う数字（3）では送れない');
 await page.locator('#manual-notify-force-count').fill('4'); check(await page.locator('#modal-submit').isEnabled(), '強制の確認モーダル：宛先と同じ数字（4）で送れる');
 await closeDialog();
 // 受付なしの成功応答（注入）：履歴は「強制（Push未受付）」・理由は出さず、状態に未受付を明示し、指定はオンへ戻る
 const ns10 = sends.length; fakePreview = true; await forceReady(); sendPlan.push(fakeSent(4, 'force', false));
 await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 const f1 = lastSend();
 check(sends.length === ns10 + 1 && Object.keys(f1).sort().join() === 'body,forceReason,mail,pushMode,requestId,title' && f1.pushMode === 'force' && f1.forceReason === '合成の強制理由 緊急の連絡', '強制の送信本文は pushMode:force と前後の空白を除いた forceReason を含む');
 const fRow = (await rows())[0];
 check(fRow.includes('強制の件名') && fRow.includes('強制（Push未受付）') && !fRow.includes('緊急の連絡') && (await status()).includes('Pushの配信は受け付けていません') && (await modeRadio('on').isChecked()) && (await page.locator('#manual-notify-force-reason').inputValue()) === '', '成功後：履歴に「強制（Push未受付）」（理由は出さない）・状態に未受付を明示し、指定はオンへ・理由は空に戻る');
  // Push配信が有効（注入：GET push-service が enabled:true）のときは注意を出さない。実サーバー（VAPID未設定）へ強制を送る（実送信はこの1回だけ）。
 // 実サーバーはVAPID未設定なのでPushは受け付けない（受付ありの経路は合成の C# 検査〔Notification／EventAdmin〕で確認する）。
 await page.route('**/api/ui/admin/push-service', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify({ enabled: true }) }));
 fakePreview = false; await open(E, NAME); await openTab(); await forceMenu();
 await page.waitForTimeout(300);
 check(!(await visible('#manual-notify-push-switch')), 'Push配信が有効（enabled=true）なら、Pushが送られない旨を出さない');
 await field('強制の件名2', '強制の本文2'); await reason('  VAPID未設定での強制  '); await forceReady();
 await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await page.waitForFunction(() => /強制（Push未受付）/.test(document.querySelector('#manual-notify-table tbody tr td:nth-child(3)')?.textContent || ''));
 const stored = get("SELECT PushMode, ForceReason FROM ManualNotificationOperations WHERE Subject = '強制の件名2'");
 check((await status()).includes('Pushの配信は受け付けていません') && stored.PushMode === 'Forced' && stored.ForceReason === 'VAPID未設定での強制' && get("SELECT COUNT(*) AS n FROM ManualNotificationPushAdmissions").n === 0, '実サーバー（VAPID未設定）：Forced と理由（前後の空白を除く）が保存され、Push受付なし。履歴は「強制（Push未受付）」');
 check(!get("SELECT group_concat(Id || Action || EntityId || ActorId) AS t FROM Audits").t.includes('VAPID未設定での強制') && ops(E) >= 1, '実サーバー：監査には強制の理由が入らない');
 const apiHist = await apiGet('/api/ui/events/' + E + '/notifications/manual');
 check(apiHist.notifications.some(x => x.title === '強制の件名2' && x.pushMode === 'force' && x.pushAdmitted === false) && !JSON.stringify(apiHist).includes('VAPID未設定での強制'), '実サーバーの履歴API：pushMode=force・pushAdmitted=false。理由は返さない');
 await page.unroute('**/api/ui/admin/push-service');
 // オフ（注入した成功応答）：本文は pushMode:off だけ（理由なし）。受付なしの表示
 fakePreview = true; await open(E, NAME); await openTab(); await modeRadio('off').check(); await field('オフの件名', 'オフの本文'); await ready();
 sendPlan.push(fakeSent(4, 'off', false)); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 const fo = lastSend();
 check(Object.keys(fo).sort().join() === 'body,mail,pushMode,requestId,title' && fo.pushMode === 'off' && (await rows())[0].includes('オフ') && (await status()).includes('Pushは送りません（オフ）'), 'オフ：本文は pushMode:off だけ（forceReason なし）。履歴は「オフ」');
 // 確認モーダルの文言（オフ）
 await modeRadio('off').check(); await field('オフ確認', '本文'); await page.locator('#manual-notify-open').click(); await submitLabelWait('受信箱へ送る');
 check((await dialogText()).includes('Push通知：オフ（Pushは送りません。受信箱へだけ届けます）'), '確認モーダル（オフ）：Pushを送らず受信箱へだけ届けると明示する');
 await closeDialog();
 // メールの選択（T58 PR-4）：初期オン（既定は「両方」）。外すと mail:false を送り、確認・成功・履歴に「送らない」と出る（注入した成功応答。実メールは送らない）
 check(await page.locator('#manual-notify-mail').isChecked() && /メールでも送る/.test(await page.locator(PANE).innerText()), 'メールの選択は初期オンで、画面にも出る');
 await modeRadio('on').check(); await page.locator('#manual-notify-mail').uncheck(); await field('メールなしの件名', 'メールなしの本文');
 await page.locator('#manual-notify-open').click(); await submitLabelWait('受信箱へ送る');
 check((await dialogText()).includes('メール：送りません。') && !(await dialogText()).includes('メール：送る。'), '確認モーダル：メールを外すと「メール：送りません」と明示する');
 sendPlan.push(fakeSent(4, 'on', false, false)); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 const fn = lastSend();
 check(Object.keys(fn).sort().join() === 'body,mail,pushMode,requestId,title' && fn.mail === false && (await rows())[0].includes('送らない') && (await status()).includes('メールは送りません。') && await page.locator('#manual-notify-mail').isChecked(), 'メールを外すと本文は mail:false。履歴は「送らない」、成功後は初期（オン）へ戻る');
 // 要求と違う mail の成功応答は成功扱いにしない
 await field('メール不一致', '本文'); await ready(); sendPlan.push(fakeSent(4, 'on', false, false)); await page.locator('#modal-submit').click(); await errWait();
 check((await submitText()) === '結果を確認して再送する' && (await err()).includes('送信されたかどうかを確認できません') && (await fields()).join() === 'メール不一致,本文', '要求（mail:true）と違う mail の200は成功扱いにしない（結果不明・入力を残す）');
 await closeDialog();
 await field('', ''); await page.locator('#manual-notify-title').fill(''); await page.locator('#manual-notify-body').fill('');
 // 強制の流量制限（429 forceLimit）：専用の文言・入力を残す・成功扱いにしない
 await forceMenu(); await field('流量の件名', '流量の本文'); await reason('流量の理由'); await forceReady();
 sendPlan.push({ status: 429, body: { error: 'x', code: 'forceLimit' } }); const ns429 = ops(E);
 await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('強制送信は24時間に3回まで') && (await err()).includes('送信していません') && (await fields()).join() === '流量の件名,流量の本文' && (await page.locator('#manual-notify-force-reason').inputValue()) === '流量の理由' && ops(E) === ns429, '429 forceLimit：専用の案内・入力と理由を残す・何も送らない');
 await closeDialog();
 // 要求と違う指定の成功応答は成功扱いにしない（結果不明として再送を案内）
 await forceReady(); sendPlan.push(fakeSent(4, 'on', true));
 await page.locator('#modal-submit').click(); await errWait();
 check((await submitText()) === '結果を確認して再送する' && (await err()).includes('送信されたかどうかを確認できません') && (await fields()).join() === '流量の件名,流量の本文', '要求（force）と違う pushMode の200は成功扱いにしない（結果不明・入力を残す）');
 await closeDialog();
 // 履歴の形：pushAdmitted 欠落・pushMode 不明・off なのに受付済みは履歴の読取失敗にする
 for (const bad of [{ pushMode: 'on', mail: false }, { pushMode: 'x', pushAdmitted: false, mail: false }, { pushMode: 'off', pushAdmitted: true, mail: false }, { pushMode: 'on', pushAdmitted: 1, mail: false }, { pushMode: 'on', pushAdmitted: false }, { pushMode: 'on', pushAdmitted: false, mail: 1 }]) {
  histPlan.push({ status: 200, body: { notifications: [{ id: 'h1', title: '件名', body: '本文', recipientCount: 2, sentAt: new Date().toISOString(), ...bad }], truncated: false } });
  await open(E, NAME); await page.locator(TAB).click(); await page.waitForSelector('#retry-manual-notify-history');
  check(await page.locator('#manual-notify-table').count() === 0, '履歴の形が不正（' + JSON.stringify(bad) + '）なら失敗として扱う');
 }
 // 担当管理者（全体管理者ではない）：全体スイッチのGETを呼ばず、注意も出さない。強制の入力は使える
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run("INSERT OR IGNORE INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)", E, ME, '2031-01-01T00:00:00.000Z');
 switchGets.length = 0; await open(E, NAME); await openTab(); await forceMenu(); await page.waitForTimeout(300);
 check(switchGets.length === 0 && !(await visible('#manual-notify-push-switch')) && await visible('#manual-notify-force'), '担当管理者（全体管理者ではない）は全体スイッチを読まず（権限がないため）、注意も出さない。強制の入力は使える');
 run("DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?", E, ME); run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 fakePreview = false;
 lap('Push指定');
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
 const many = Array.from({ length: 50 }, (_, i) => ({ id: 'h' + i, title: '件名' + i, body: '本文', recipientCount: 2, sentAt: new Date(Date.now() - i * 1000).toISOString(), pushMode: 'on', pushAdmitted: false, mail: false, confirm: 'none', confirmedCount: 0 }));
 histPlan.push({ status: 200, body: { notifications: many, truncated: true } });
 await open(E, NAME); await page.locator(TAB).click(); await page.waitForFunction(() => document.querySelectorAll('#manual-notify-table tbody tr').length === 50);
 check((await page.locator('#manual-notify-history').textContent()).includes('最大50件'), '履歴が50件のときは「最大50件」の注記を出す');
 // V32：設問つきの通知の履歴行に「回答を見る」が出ない不具合（確認欄のセルの子要素が捨てられていた）。確認方法ごとの表示と、押したときに回答一覧を読むことを見る。
 const mk = (id, confirm, n) => ({ id, title: '確認' + id, body: '本文', recipientCount: 2, sentAt: new Date().toISOString(), pushMode: 'on', pushAdmitted: false, mail: false, confirm, confirmedCount: n });
 histPlan.push({ status: 200, body: { notifications: [mk('hq', 'question', 1), mk('hb', 'button', 0), mk('hv', 'view', 2), mk('hn', 'none', 0)], truncated: false } });
 await open(E, NAME); await page.locator(TAB).click(); await page.waitForFunction(() => document.querySelectorAll('#manual-notify-table tbody tr').length === 4);
 const cf = id => page.locator('tr:has(td strong:text-is("確認' + id + '")) [data-manual-notify-confirm]');
 check((await cf('hq').textContent()).startsWith('設問へ回答：1/2人') && (await cf('hq').locator('button[data-manual-notify-answers="hq"]').textContent()) === '回答を見る' && (await cf('hb').textContent()) === 'ボタン：0/2人' && (await cf('hv').textContent()) === '表示で既読：2/2人' && (await cf('hn').textContent()) === '求めない' && (await page.locator('[data-manual-notify-answers]').count()) === 1, '履歴の確認欄：設問の通知だけに「回答を見る」が出て、ほかは件数だけ');
 const ansReq = page.waitForRequest(r => /\/notifications\/manual\/hq\/answers$/.test(new URL(r.url()).pathname));
 await cf('hq').locator('button').click(); await ansReq;
 check(true, '「回答を見る」を押すと、その通知の回答一覧を読む');
 histPlan.push({ status: 200, body: { notifications: [], truncated: 'x' } });
 await open(E, NAME); await page.locator(TAB).click(); await page.waitForSelector('#retry-manual-notify-history');
 check(await page.locator('#manual-notify-table').count() === 0, '形式違いの履歴は失敗として扱う');
 lap('履歴');

 // ---- 12b 設問セットの編集：見出しと入力欄が実際に出て、入力でき、保存できる（実サーバー・合成DB） ----
 await open(E, NAME); await openTab();
 await page.locator('input[name="manual-notify-confirm"][value="question"]').check();
 await page.waitForFunction(() => !document.querySelector('#manual-notify-question-box').hidden && [...document.querySelectorAll('#manual-notify-question-box button')].some(b => b.textContent === '新しいセット'));
 await page.locator('#manual-notify-question-box button', { hasText: '新しいセット' }).click();
 await page.waitForSelector('#notice-set-questions input[type="text"]');
 const qs = await page.evaluate(() => { const i = document.querySelector('#notice-set-questions input[type="text"]'); const l = i.closest('label'); return { text: document.querySelector('#manual-notify-question-box').textContent, label: l ? l.querySelector('span')?.textContent : '', ph: i.placeholder, vis: i.offsetWidth > 0 && i.offsetHeight > 0 }; });
 check(!/\[object /.test(qs.text) && /^設問1（受け手に表示する文）$/.test(qs.label) && qs.ph.length > 0 && qs.vis, '設問セットの編集：設問の見出し「設問1（受け手に表示する文）」と入力欄（入力例つき）が実際に表示され、「[object …]」が混ざらない');
 await page.locator('#notice-set-questions input[type="text"]').fill('合成設問：集合場所を確認しましたか？');
 await page.locator('#notice-set-name').fill('合成設問セット');
 const saveBtn = page.locator('#notice-set-save');
 check(await saveBtn.count() >= 1, '設問セットの編集：保存ボタンがある');
 await saveBtn.first().click();
 await page.waitForFunction(() => !document.querySelector('#notice-set-questions') && /合成設問セット/.test(document.querySelector('#manual-notify-question-box').textContent), null, { timeout: 8000 }).then(() => check(true, '設問セットの編集：入力して保存すると、セットが選べる状態になる'), () => check(false, '設問セットの編集：入力して保存すると、セットが選べる状態になる'));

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
