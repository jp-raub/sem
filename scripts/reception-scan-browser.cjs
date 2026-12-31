'use strict';
// 管理者の「QR読取り→受付対応の確認→受付完了」UI（WP19 PR⑧）の実ブラウザー検査。SEM_FOCUSED_RECEPTION_SCAN=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/checkin/reads・POST …/receptions）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実カメラは使わない。
// 検査専用の状態（参加者・受付QRの行・競合の再現）は、合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。受付QRのトークンは合成の乱数で、ハッシュだけをDBへ入れる。
// 失敗の注入（403／429／500・通信失敗・形式違いの200）は page.route で応答を差し替える。競合（alreadyReceived・versionChanged・qrReissued・readExpired）は合成DBの変更で本物のサーバー応答を得る。
// 確認できること／できないことは docs/ui/RECEPTION-CONNECTION.ja.md の「UI接続（WP19 PR⑧）」に記す。
const crypto = require('node:crypto');
const NAME = '合成受付読取センチネル';
const ME = 'synthetic-user';
const XA = 'sc-a', XB = 'sc-b', XC = 'sc-c', XD = 'sc-d', XE = 'sc-e', XF = 'sc-f';
const EVIL = '<img src=x onerror=window.__xss=1>危険', NOTE = 'メモ<b>太字</b>の本文';
const tokenOf = () => crypto.randomBytes(32).toString('base64url');
const codeOf = (e, t) => String(crypto.createHmac('sha256', t).update('event-checkin-code:' + e).digest().readUInt32BE(0) % 100000000).padStart(8, '0');
const codeHash = (e, c) => crypto.createHash('sha256').update('event-checkin-code:' + e + ':' + c).digest('hex').toUpperCase();
const hashOf = t => crypto.createHash('sha256').update('event-checkin-qr:' + t).digest('hex').toUpperCase();
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

async function body({ page, context, base, check, database, errors, readLimits }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('管理者のQR読取りUI: 貼付→読取→確認→受付完了・各失敗・競合・二重送信防止・再送の操作ID・トークンを残さない・直接リンク（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（POST・画面のログ） ----
 const posts = [], logs = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin !== base || r.method() !== 'POST') return; posts.push({ path: u.pathname, data: r.postData() || '' }); });
 page.on('console', m => logs.push(m.text()));
 const readPosts = () => posts.filter(p => /\/checkin\/reads$/.test(p.path)), donePosts = () => posts.filter(p => /\/receptions$/.test(p.path));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 読取・受付完了のPOSTを差し替える（null なら本物へ通す。'abort-once' は1回だけ通信失敗） ----
 let modeRead = null, modeDone = null;
 const handler = getMode => async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  const mode = getMode();
  if (!mode) return route.fallback();
  if (mode === 'abort-once') { if (route.request().url().includes('/receptions')) modeDone = null; else modeRead = null; return route.abort('failed'); }
  if (mode === 'abort') return route.abort('failed');
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 };
 await page.route('**/api/ui/events/*/checkin/reads', handler(() => modeRead));
 await page.route('**/api/ui/events/*/receptions', handler(() => modeDone));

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
 const mkUser = (id, name, reading) => {
  run('INSERT INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)', id, name, 1, 0, 0, 1, 0, 0, 0, 0);
  run("INSERT INTO UserProfiles (UserId, CallName, Icon, Reading, RowVersion, SocialJson) VALUES (?,?,?,?,0,'[]')", id, name, '🎵', reading);
 };
 const assign = async (E, title, user) => run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT p.Id FROM SongParts p JOIN Songs s ON s.Id = p.SongId WHERE p.EventId = ? AND s.Title = ?)', user, (await apiGet('/api/ui/events/' + E)).phaseId, E, title);
 const spectate = (E, user) => run('INSERT OR IGNORE INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, user, '2031-01-01T00:00:00.000Z', user);
 const issue = (E, user, version = 1) => { const t = tokenOf(); run('INSERT INTO EventParticipantQrs (EventId, UserId, RowVersion, TokenHash, ProtectedToken) VALUES (?,?,?,?,?)', E, user, version, hashOf(t), 'PROTECTED_SENTINEL'); return t; };
 const count = (table, E) => get('SELECT COUNT(*) AS n FROM ' + table + ' WHERE EventId = ?', E).n;

 // ---- 画面操作 ----
 const TAB = '[data-event-tab="checkin"]', PANE = '[data-participants-reception]', TITLE_IN = '受付QRの読取り', TITLE_OK = 'QR読取り・受付対応の確認';
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const clickTab = async () => { await page.locator('[data-event-tab="checkin"]').click(); };
 const receptionGone = async () => (await page.locator('[data-participants-reception]').count()) === 0;
 const openTab = async () => { await clickTab(); await page.waitForFunction(() => (rows => rows.length > 0 && !rows.some(r => /読み込み中/.test(r.textContent)))([...document.querySelectorAll('[data-participants-reception] #checkin-content tbody tr')])); };
 const openScan = async () => { await page.locator('#scan-checkin').click(); await page.waitForFunction(t => document.querySelector('#dialog').open && document.querySelector('#dialog-title').textContent === t && document.querySelector('#scan-token'), TITLE_IN); };
 const paste = async text => { await page.locator('#scan-token').fill(text); await page.locator('#modal-submit').click(); };
 const title = () => page.locator('#dialog-title').textContent();
 const err = () => page.locator('#modal-error').textContent();
 const dialogText = () => page.locator('#dialog-body').evaluate(b => b.innerText.replace(/\s+/g, ' ').trim());
 const submitText = () => page.locator('#modal-submit').textContent();
 const confirmShown = () => page.waitForFunction(t => document.querySelector('#dialog-title')?.textContent === t && document.querySelector('#dialog-body h3'), TITLE_OK);
 const errWait = () => page.waitForFunction(() => document.querySelector('#modal-error')?.textContent.length > 0 && !document.querySelector('#modal-form').getAttribute('aria-busy')?.includes('true'));
 const errClear = () => page.waitForFunction(() => document.querySelector('#modal-error')?.textContent === '');
 const closeDialog = async () => { await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').close()); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open);
 const rowOf = name => page.evaluate(n => { const tr = [...document.querySelectorAll('#checkin-content tbody tr')].find(r => r.children[0]?.textContent.includes(n)); return tr ? (a => a.length === 7 ? [a[0], a[1] + ' ' + a[2], ...a.slice(3)] : a)([...tr.children].map(td => td.innerText.replace(/\s+/g, ' ').trim())) : null; }, name);
 const tick = async (note = '') => { await page.locator('#reception-done').check(); if (note) await page.locator('#reception-note').fill(note); };
 const lastOp = list => JSON.parse(list[list.length - 1].data).operationId;
 const JSONS = list => list.map(p => JSON.parse(p.data));
 const reread = async (token, who) => { await openScan(); await paste(token); await confirmShown(); check((await dialogText()).includes(who), '読み取り直した確認モーダルに ' + who + ' を表示'); };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const E = await mkEvent(NAME);
 mkUser(XA, 'ＡＢＣ太郎', 'たろう'); mkUser(XB, '花子', 'ハナコ'); mkUser(XC, EVIL, 'へんな'); mkUser(XD, 'QR再発行さん', 'さいはっこう'); mkUser(XE, '版違いさん', 'はんちがい'); mkUser(XF, '期限切れさん', 'きげんぎれ');
 await assign(E, 'A', XA); await assign(E, 'B', XB); spectate(E, XC); spectate(E, XD); spectate(E, XE); spectate(E, XF);
 const T = { A: issue(E, XA), B: issue(E, XB), C: issue(E, XC), D: issue(E, XD), E: issue(E, XE), F: issue(E, XF) };
 const codeA = codeOf(E, T.A); run('UPDATE EventParticipantQrs SET ShortCodeHash = ? WHERE EventId = ? AND UserId = ?', codeHash(E, codeA), E, XA);
 const stray = tokenOf(); // 発行していないトークン（形式は正しい）
 lap('準備');

 await open(E, NAME); await openTab();
 const before = { reads: count('EventQrReads', E), recs: count('EventReceptions', E) };

 // ---- 1 入口：読取ボタン・モーダル（「模擬」を出さない・模擬読取りは無い） ----
 const entry = await page.locator(PANE).evaluate(p => ({ scan: p.querySelector('#scan-checkin').textContent, off: p.querySelector('#scan-checkin').disabled, sim: p.querySelectorAll('[data-scan-user]').length, text: p.textContent }));
 check(entry.scan === 'QRリンクを読み取る' && !entry.off && entry.sim === 0 && !/模擬|デモ|画面デモ/.test(entry.text), '#scan-checkin は有効（編集mode外）。[data-scan-user] の模擬読取りは無く、「模擬」「デモ」を出さない');
 await openScan();
 const inputInfo = await page.evaluate(() => { const i = document.querySelector('#scan-token'); return { name: i.name, required: i.required, max: i.maxLength, ac: i.autocomplete, label: i.closest('label').textContent, title: document.querySelector('#dialog-title').textContent, submit: document.querySelector('#modal-submit').textContent, whole: document.querySelector('#dialog').textContent }; });
 check(inputInfo.title === '受付QRの読取り' && inputInfo.name === 'CheckinToken' && inputInfo.required && inputInfo.max === 1000 && inputInfo.ac === 'off' && inputInfo.label.includes('QR内のリンク／トークン') && inputInfo.submit === '読み取って申込状況を表示' && !/模擬/.test(inputInfo.whole), 'モーダル「受付QRの読取り」：CheckinToken（必須・1000字・autocomplete off）・「読み取って申込状況を表示」（「（模擬）」なし）');

 // ---- 2 入力の検査（送らない）・無効QR（404 code qr）・読取りは記録されない ----
 await page.locator('#scan-token').fill('abc'); await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('43文字のトークン') && readPosts().length === 0, '形式違い（短い文字列）は送らずに案内する（POSTなし）');
 await paste('https://example.test/#/checkin?token=' + stray.slice(0, 40)); await errWait();
 check(readPosts().length === 0, 'リンクのtokenが43文字未満なら送らない');
 await paste('https://example.test/#/checkin?token=' + stray); await errWait();
 check(readPosts().length === 1 && (await err()).includes('有効な参加者QRではありません') && (await err()).includes('記録していません') && count('EventQrReads', E) === before.reads, '無効QR（発行されていないトークン）は404 code qr：日本語の案内・読取りは記録されない');
 check(await page.locator('#scan-token').inputValue() === 'https://example.test/#/checkin?token=' + stray && (await title()) === TITLE_IN, '無効QRの後も入力欄の内容を残し、確認モーダルへは進まない');
 lap('無効QR');

 // ---- 2b 受付コード（8桁）：QRの代わりに入力して読み取る。サーバーへは code だけを送る（トークンは送らない） ----
 await closeDialog(); await openScan();
 const nBefore = readPosts().length;
 await page.locator('#scan-token').fill(codeA.slice(0, 4) + ' ' + codeA.slice(4)); await page.locator('#modal-submit').click(); await confirmShown();
 const codePost = JSONS(readPosts()).slice(nBefore);
 check((await dialogText()).includes('ＡＢＣ太郎') && codePost.length === 1 && codePost[0].code === codeA && !('token' in codePost[0]), '受付コード（空白入りの8桁）で読み取れる：確認モーダルに参加者を出し、code だけを送る');
 await closeDialog(); await openScan();
 await page.locator('#scan-token').fill('1234567'); await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('8桁の受付コード') && readPosts().length === nBefore + 1 && (await title()) === TITLE_IN, '7桁の数字は形式違いとして、送らずに案内する（読取りを記録しない）');
 await closeDialog(); await openScan();
 before.reads = count('EventQrReads', E); // 受付コードの読取り1件を基準に含める
 lap('受付コード');

 // ---- 3 読取りの失敗（本物の応答ではなく注入）：403／429／500／形式違いの200／通信失敗。成功と表示せず、同じトークンの再送は同じ operationId ----
 const linkC = 'https://example.test/#/checkin?token=' + T.C;
 const nReads = () => readPosts().length;
 for (const [mode, expect, label] of [[{ status: 403, body: { error: 'x' } }, '権限がありません', '403'], [{ status: 429, body: { error: 'x' } }, '操作が多すぎます', '429'], [{ status: 500, body: { error: 'x' } }, 'サーバーでエラー', '500'], [{ status: 200, body: { ok: true } }, 'サーバーの応答を確認できません', '形式違いの200'], ['abort', '通信できませんでした', '通信失敗']]) {
  modeRead = mode; const n = nReads();
  await page.locator('#scan-token').fill(linkC); await page.locator('#modal-submit').click();
  await errWait();
  check((await err()).includes(expect) && (await title()) === TITLE_IN && nReads() === n + 1, '読取り ' + label + '：「' + expect + '」を表示し、確認モーダルへは進まない（成功と表示しない）');
 }
 modeRead = null; forget(/\/checkin\/reads$/);
 const unknownOps = JSONS(readPosts().slice(-3)).map(x => x.operationId);
 check((await err()).includes('二重には記録されません') && new Set(unknownOps).size === 1 && GUID.test(unknownOps[0]), '結果不明（500・形式違いの200・通信失敗）の再送は同じ operationId（GUID）');
 lap('読取りの失敗');

 // ---- 4 読取り成功→確認モーダル（観覧のみ・名前は textContent。HTMLを実行しない） ----
 await page.locator('#modal-submit').click(); await confirmShown();
 const okOps = JSONS(readPosts()).slice(-1)[0];
 check(okOps.operationId === unknownOps[0] && okOps.token === T.C && Object.keys(okOps).sort().join() === 'operationId,token', '読取りの成功も同じ operationId・本文は operationId と token だけ');
 const cfm = await page.evaluate(() => ({ h3: document.querySelector('#dialog-body h3').textContent, imgs: document.querySelectorAll('#dialog-body img').length, xss: window.__xss === 1, text: document.querySelector('#dialog-body').innerText.replace(/\s+/g, ' ').trim(), cb: !!document.querySelector('#reception-done')?.required, name: document.querySelector('#reception-done')?.name, ta: document.querySelector('#reception-note')?.maxLength, taName: document.querySelector('#reception-note')?.name, submit: document.querySelector('#modal-submit').textContent, token: document.querySelector('#scan-token') }));
 check(cfm.h3 === EVIL && cfm.imgs === 0 && !cfm.xss && cfm.text.includes('観覧のみ') && cfm.text.includes('へんな') && cfm.text.includes('読取りを記録しました。受付完了とは別の記録です。') && cfm.token === null, '確認モーダル：参加者名は文字として表示（HTMLを実行しない）・観覧のみ・読取りは受付完了とは別の記録');
 check(cfm.cb && cfm.name === 'ReceptionDone' && cfm.ta === 500 && cfm.taName === 'ReceptionNote' && cfm.submit === '受付確認してチェックイン完了' && !/模擬/.test(cfm.text), 'ReceptionDone（必須）・ReceptionNote（500字まで）・「受付確認してチェックイン完了」');
 check(count('EventQrReads', E) === before.reads + 1 && count('EventReceptions', E) === before.recs && donePosts().length === 0, '読取りだけでは受付は完了しない（EventQrReads +1・EventReceptions 変化なし・受付完了のPOSTなし）');
 await page.waitForFunction(n => [...document.querySelectorAll('#checkin-content tbody tr')].some(r => r.children[0].textContent.includes(n) && !(r.children[[...r.closest('table').tHead.rows[0].cells].findIndex(h => h.textContent.trim() === '直近QR読取り')] || { textContent: '—' }).textContent.includes('—')), '危険');
 check((await rowOf('危険'))[2] === '未受付', '読取り後に一覧を取り直し、「直近QR読取り」に反映（受付は未受付のまま）');

 // ---- 5 受付完了の失敗（注入）→再送。同じ内容は同じ operationId で、1回だけ登録される ----
 await page.locator('#modal-submit').click(); // 未チェックはブラウザーが止める
 await page.waitForTimeout(150);
 check(donePosts().length === 0 && (await title()) === TITLE_OK, 'ReceptionDone が未チェックなら受付完了を送らない（required）');
 await tick(NOTE);
 for (const [mode, expect, label] of [[{ status: 403, body: { error: 'x' } }, '権限がありません', '403'], [{ status: 429, body: { error: 'x' } }, '操作が多すぎます', '429']]) {
  modeDone = mode; const n = donePosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  check((await err()).includes(expect) && (await err()).includes('完了していません') && donePosts().length === n + 1 && (await title()) === TITLE_OK && await page.locator('#reception-done').isChecked() && await page.locator('#reception-note').inputValue() === NOTE, '受付完了 ' + label + '：失敗を表示し、成功と表示しない（チェック・メモは保持）');
 }
 modeDone = null; forget(/\/receptions$/);
 modeDone = 'abort-once';
 await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('通信できませんでした') && (await err()).includes('二重には登録されません') && (await submitText()) === '結果を確認して再送する' && count('EventReceptions', E) === before.recs, '受付完了が通信失敗：結果不明として案内（登録は確認できていない）。「結果を確認して再送する」');
 await page.locator('#modal-submit').click(); await closed();
 const ops = JSONS(donePosts()).map(x => x.operationId), last = JSONS(donePosts()).slice(-1)[0];
 check(new Set(ops.slice(-2)).size === 1 && GUID.test(ops[ops.length - 1]) && last.method === 'QR' && last.userId === XC && last.expectedVersion === 0 && last.identityConfirmed === true && last.note === NOTE && GUID.test(last.readId) && Object.keys(last).sort().join() === 'expectedVersion,identityConfirmed,method,note,operationId,readId,userId', '再送は同じ operationId。本文は method QR・readId・expectedVersion・identityConfirmed:true・note（7項目）');
 const toast = await page.evaluate(() => ({ t: document.querySelector('#toast').textContent, d: getComputedStyle(document.querySelector('#toast')).display }));
 check(toast.t === '受付対応を確認してチェックインを登録しました' && toast.d !== 'none', '成功トースト「受付対応を確認してチェックインを登録しました」');
 const recC = get('SELECT Method, Note, ReadId FROM EventReceptions WHERE EventId = ? AND UserId = ?', E, XC);
 check(count('EventReceptions', E) === before.recs + 1 && recC.Method === 'QR' && recC.Note === NOTE && recC.ReadId === last.readId, '受付は1件だけ登録（QR・メモ・読取ID）。通信失敗後の再送で二重にならない');
 await page.waitForFunction(() => [...document.querySelectorAll('#checkin-content tbody tr')].some(r => r.children[0].textContent.includes('危険') && (r.children[[...r.closest('table').tHead.rows[0].cells].findIndex(h => h.textContent.trim() === '受付')] || { textContent: '' }).textContent.includes('チェックイン済み')));
 const rc = await rowOf('危険');
 check(rc[2].startsWith('チェックイン済み') && rc[4].includes('QR') && rc[4].includes(NOTE), '一覧が再読込され、チェックイン済み（QR・メモ）が反映される');
 check(await page.evaluate(() => !window.__xss), 'メモ・名前のHTMLは実行されない');
 lap('受付完了（観覧者）');

 // ---- 6 URL全文で貼付→演奏者の確認→二重クリックでPOST1回 ----
 await openScan(); await paste('  https://example.test/#/checkin?token=' + T.A + '  '); await confirmShown();
 const a = await dialogText();
 check(a.includes('ＡＢＣ太郎') && a.includes('たろう') && a.includes('曲参加：A / Vo'), '演奏者：表示名・読み・曲と担当パートを表示（前後の空白つきURLを受け付ける）');
 await tick();
 const nDone = donePosts().length;
 await page.locator('#modal-submit').dblclick(); await closed();
 await page.waitForTimeout(200);
 check(donePosts().length === nDone + 1 && count('EventReceptions', E) === before.recs + 2, '二重クリックでも受付完了のPOSTは1回（登録は1件）');
 // 受付済みを読み直す：チェックイン済みを表示し、受付完了は送れない
 await openScan(); await paste(T.A); await confirmShown();
 const done = await page.evaluate(() => ({ text: document.querySelector('#dialog-body').innerText.replace(/\s+/g, ' ').trim(), cb: !!document.querySelector('#reception-done'), submit: document.querySelector('#modal-submit').textContent }));
 check(done.text.includes('チェックイン済み：') && done.text.includes('二重登録しません') && !done.cb && done.submit === '閉じる', '受付済みの参加者を読み取ると「チェックイン済み」を表示し、受付完了の操作は出さない（43文字のトークンだけの貼付も可）');
 await page.locator('#modal-submit').click(); await closed();
 lap('演奏者');

 // ---- 7 競合（本物のサーバー応答）：alreadyReceived・qrReissued・versionChanged・readExpired ----
 const staleCheck = async (expect, label, then) => {
  await tick(); const n = donePosts().length;
  if (then) then();
  await page.locator('#modal-submit').click(); await errWait();
  const msg = await err();
  check(msg.includes(expect) && msg.includes('完了していません') || label === 'alreadyReceived' && msg.includes(expect), label + '：「' + expect + '」を表示');
  check(donePosts().length === n + 1 && (await submitText()) === '読み取り直す', label + '：失敗を成功と表示せず、「読み取り直す」だけを出す');
 };
 await openScan(); await paste(T.B); await confirmShown();
 run('INSERT INTO EventReceptions (Id, ActorId, At, CancelledAt, CancelledBy, EventId, Method, Note, ReadId, UserId) VALUES (?,?,?,?,?,?,?,?,?,?)', 'sc-rc-b', ME, new Date().toISOString(), null, null, E, 'Manual', '', null, XB);
 run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,1)', E, XB);
 await staleCheck('すでに受付済みです', 'alreadyReceived');
 check(count('EventReceptions', E) === before.recs + 3, 'alreadyReceived：二重登録されない');
 await page.locator('#modal-submit').click(); // 読み取り直す
 await page.waitForFunction(t => document.querySelector('#dialog-title').textContent === t && document.querySelector('#scan-token'), TITLE_IN);
 check(await page.locator('#scan-token').inputValue() === '' && (await err()) === '' && await page.locator('#modal-submit').textContent() === '読み取って申込状況を表示', '「読み取り直す」で入力に戻り、トークン欄は空・エラーも消える');
 await closeDialog();

 await openScan(); await paste(T.D); await confirmShown();
 run('UPDATE EventParticipantQrs SET RowVersion = 2 WHERE EventId = ? AND UserId = ?', E, XD);
 await staleCheck('再発行されています', 'qrReissued');
 await closeDialog();

 await openScan(); await paste(T.E); await confirmShown();
 run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,3)', E, XE);
 await staleCheck('他の操作で更新されています', 'versionChanged');
 await closeDialog();

 await openScan(); await paste(T.F); await confirmShown();
 run('UPDATE EventQrReads SET At = ? WHERE EventId = ? AND UserId = ?', new Date(Date.now() - 3600e3).toISOString(), E, XF);
 await staleCheck('時間が経っています', 'readExpired');
 check(count('EventReceptions', E) === before.recs + 3 && count('EventReceptionStates', E) >= 1, '競合では受付を登録しない');
 await closeDialog();
 lap('競合');

 // ---- 8 操作中は閉じられない／別イベントへ移ると破棄 ----
 await openScan(); await paste(T.F); await confirmShown(); await tick();
 let release; const held = new Promise(r => { release = r; });
 await page.route('**/api/ui/events/*/receptions', async route => { if (route.request().method() !== 'POST') return route.fallback(); await held; await route.fallback(); }, { times: 1 });
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 check(await page.locator('#modal-submit').isDisabled() && await page.locator('#cancel').isDisabled(), '送信中は送信・キャンセルとも無効（二重送信防止）');
 release(); await closed();

 // ---- 9 トークンを残さない（URL・DOM属性・console・端末ストレージ・ページ全体） ----
 const allTokens = Object.values(T).concat(stray);
 const resid = await page.evaluate(toks => { const html = document.documentElement.outerHTML, st = JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage) }); const attrs = [...document.querySelectorAll('*')].flatMap(e => [...e.attributes].map(a => a.value)).join('\n'); return { url: toks.some(t => location.href.includes(t)), html: toks.some(t => html.includes(t)), st: toks.some(t => st.includes(t)), attrs: toks.some(t => attrs.includes(t)) }; }, allTokens);
 check(!resid.url && !resid.html && !resid.st && !resid.attrs && !allTokens.some(t => logs.some(l => l.includes(t))), 'トークンをURL・DOM・DOM属性・localStorage／sessionStorage・consoleに残さない（モーダルを閉じた後）');
 check(!secret.some(s => logs.some(l => l.includes(s))) && !logs.some(l => /PROTECTED_SENTINEL/.test(l)), 'consoleに管理者の氏名・メール・保護トークンを出さない');
 lap('トークン残留');

 // ---- 9b カメラ読取り：カメラの映像を模擬（canvas）して、読めたリンクが入力欄へ入るだけで自動送信されないこと／拒否時は手入力へ案内／閉じると止まること ----
 {
  const CAM_PNG = 'data:image/png;base64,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', CAM_LINK = 'https://example.test/#/checkin?token=SYNTHETICcameraSCANtokenAAAAAAAAAAAAAAAAAAAA';
  const installCam = async mode => page.evaluate(async ([png, mode]) => {
   if (!window.__camCv) {
    const img = new Image(); img.src = png; await img.decode();
    const cv = window.__camCv = document.createElement('canvas'); cv.width = cv.height = 480; const cx = cv.getContext('2d');
    window.__camDraw = setInterval(() => { cx.fillStyle = '#fff'; cx.fillRect(0, 0, 480, 480); cx.drawImage(img, 20, 20, 440, 440); }, 80);
    window.__camStops = 0; window.__camAsked = 0;
   }
   navigator.mediaDevices.getUserMedia = async c => {
    window.__camAsked++; window.__camConstraint = JSON.stringify(c);
    if (mode === 'deny') { const e = new Error('denied'); e.name = 'NotAllowedError'; throw e; }
    const s = window.__camCv.captureStream(10); s.getTracks().forEach(t => { const o = t.stop.bind(t); t.stop = () => { window.__camStops++; o(); }; }); return s;
   };
  }, [CAM_PNG, mode]);
  const reads0 = readPosts().length;
  await installCam('ok'); await openScan();
  check(await page.locator('#scan-camera-toggle').textContent() === 'カメラで読み取る' && await page.locator('#scan-token').count() === 1, '入力の画面に「カメラで読み取る」があり、貼付の欄も残る');
  await page.locator('#scan-camera-toggle').click();
  await page.waitForFunction(l => document.querySelector('#scan-token')?.value === l, CAM_LINK, { timeout: 30000 });
  check(await page.evaluate(() => document.querySelector('#dialog-title').textContent) === TITLE_IN && readPosts().length === reads0, 'QRを読み取ると入力欄へ入るだけで、自動では送らない（読取りPOSTなし）');
  check(await page.evaluate(() => window.__camStops >= 1 && document.querySelector('#scan-camera')?.hidden === true && document.querySelector('#scan-camera-toggle').textContent === 'カメラで読み取る'), '読み取れたらカメラ（トラック）を止める');
  check((await page.locator('#dialog-body').innerText()).includes('QRを読み取りました') && (await page.evaluate(() => JSON.parse(window.__camConstraint))).audio === false, '読取りの案内を出し、音声は要求しない');
  await page.locator('#scan-token').fill(''); await closeDialog();
  await installCam('deny'); await openScan(); await page.locator('#scan-camera-toggle').click();
  await page.waitForFunction(() => document.querySelector('#scan-camera')?.innerText.includes('許可されていません'));
  check(await page.locator('#scan-token').isEnabled() && await page.locator('#modal-submit').isEnabled(), 'カメラを拒否されても、貼付・手入力へ案内し、操作は続けられる');
  await closeDialog();
  await installCam('ok'); const stops0 = await page.evaluate(() => window.__camStops); await openScan(); await page.locator('#scan-camera-toggle').click();
  await page.waitForFunction(() => document.querySelector('#scan-token')?.value !== undefined && window.__camAsked >= 3);
  await page.locator('#scan-token').fill(''); await page.locator('#scan-camera-toggle').click().catch(() => {});
  await closeDialog();
  check(await page.evaluate(n => window.__camStops >= n, stops0), 'モーダルを閉じるとカメラが止まる');
  await page.evaluate(() => { clearInterval(window.__camDraw); });
 }
 // ---- 10 直接リンク：自動で読み取らず、tokenをURLから消し、「受付担当者に提示してください」だけを表示 ----
 const nr = readPosts().length, nd = donePosts().length;
 await page.goto(base + '/#/checkin?token=' + T.A);
 await page.waitForFunction(() => document.querySelector('#app')?.textContent.includes('受付担当者に提示してください') || document.body.textContent.includes('受付担当者に提示してください'));
 await page.waitForTimeout(800);
 const link = await page.evaluate(toks => ({ href: location.href, hash: location.hash, html: toks.some(t => document.documentElement.outerHTML.includes(t)), text: document.querySelector('#app').innerText.replace(/\s+/g, ' ').trim(), st: toks.some(t => JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage)]).includes(t)), dialog: document.querySelector('#dialog').open }), allTokens);
 check(link.hash === '#/checkin' && !allTokens.some(t => link.href.includes(t)) && !link.html && !link.st && !link.dialog, '直接リンクはtokenをURL（replaceState）・DOM・storageへ残さず、モーダルも開かない');
 check(link.text.startsWith('受付 受付担当者に提示してください。') && link.text.includes('自分のチェックインQR') && link.text.endsWith('イベント一覧へ') && readPosts().length === nr && donePosts().length === nd, '直接リンクは見出し・「受付担当者に提示してください」と案内・一覧への入口だけを表示し、自動では読み取らない（POSTなし）');
 await page.reload(); await page.waitForTimeout(500);
 check((await page.evaluate(() => location.hash)) === '#/checkin' && readPosts().length === nr, '再読み込みしても読み取らない（tokenは消えている）');
 check(!allTokens.some(t => logs.some(l => l.includes(t))), '直接リンクでもtokenをconsoleへ出さない');
 lap('直接リンク');

 // ---- 11 権限を失った管理者：404は「操作できなくなりました」と案内し、成功と表示しない ----
 await open(E, NAME); await openTab();
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const nrec = count('EventReceptions', E);
 await openScan(); await paste(T.F); await errWait();
 check((await err()).includes('操作できなくなりました') && (await err()).includes('記録していません') && count('EventReceptions', E) === nrec, '権限を失った後の読取り：404を「操作できなくなりました」と案内（読取りは記録しない）');
 await closeDialog();
 await page.waitForFunction(() => !document.querySelector('[data-participants-reception]'), null, { timeout: 25000 });
 check(await receptionGone(), '閉じると画面を更新し、権限のないタブは消える');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 lap('権限');

 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 check(rows('SELECT Id FROM EventQrReads WHERE EventId = ?', E).length >= before.reads + 3, '読取りが記録されている（合成DB）');
 console.log('  （読取POST ' + readPosts().length + '・受付完了POST ' + donePosts().length + '）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(管理者のQR読取り) ダイアログ=' + await page.evaluate(() => document.querySelector('#dialog')?.open).catch(() => '?') + ' / タイトル=' + await pick('#dialog-title') + ' / 本文=' + await pick('#dialog-body') + ' / エラー=' + await pick('#modal-error') + ' / 一覧=' + await pick('#checkin-content table') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…').replace(/token=[^&]*/, 'token=…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
