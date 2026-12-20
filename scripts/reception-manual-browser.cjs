'use strict';
// 管理者の「手動受付」UI（WP19 PR⑨）の実ブラウザー検査。SEM_FOCUSED_RECEPTION_MANUAL=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/receptions。method Manual）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実カメラは使わない。
// 検査専用の状態（参加者・受付QRの行・競合の再現）は、合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。受付QRのトークンは合成の乱数で、ハッシュだけをDBへ入れる。
// 失敗の注入（403／429／500・通信失敗・形式違いの200）は page.route で応答を差し替える。競合（alreadyReceived・versionChanged・qrReissued・readExpired）は合成DBの変更で本物のサーバー応答を得る。
// 確認できること／できないことは docs/ui/RECEPTION-CONNECTION.ja.md の「UI接続（WP19 PR⑨）」に記す。
const crypto = require('node:crypto');
const NAME = '合成手動受付センチネル';
const ME = 'synthetic-user';
const XA = 'mn-a', XB = 'mn-b', XC = 'mn-c', XD = 'mn-d', XE = 'mn-e', XF = 'mn-f', XG = 'mn-g';
const EVIL = '<img src=x onerror=window.__xss=1>危険', NOTE = 'メモ<b>太字</b>の本文';
const tokenOf = () => crypto.randomBytes(32).toString('base64url');
const hashOf = t => crypto.createHash('sha256').update('event-checkin-qr:' + t).digest('hex').toUpperCase();
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

async function body({ page, context, base, check, database, errors, readLimits }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('管理者の手動受付UI: 行の手動受付→確認→受付完了・各失敗・競合・二重送信防止・再送の操作ID・メモを残さない（実製品ホスト・合成DB・仮想認証器）');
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
 const TAB = '[data-ops-tab="checkin"]', PANE = '[data-ops-pane="checkin"], [data-participants-reception]', TITLE = '手動チェックインの確認';
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const clickTab = async () => { const old = await page.locator('[data-ops-tab="checkin"]').count(); await page.locator(old ? '[data-ops-tab="checkin"]' : '[data-event-tab="roster"]').click(); };
 const receptionGone = async () => (await page.locator('[data-ops-tab="checkin"]').count()) === 0 && (await page.locator('[data-participants-reception]').count()) === 0;
 const openTab = async () => { await clickTab(); await page.waitForFunction(() => document.querySelector('[data-ops-pane="checkin"] .checkin-table tbody tr') || (rows => rows.length > 0 && !rows.some(r => /読み込み中/.test(r.textContent)))([...document.querySelectorAll('[data-participants-reception] #roster-content tbody tr')])); };
 const rowOf = name => page.evaluate(n => { const tr = [...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr')].find(r => r.children[0]?.textContent.includes(n)); return tr ? (a => a.length === 7 ? [a[0], a[1] + ' ' + a[2], ...a.slice(3)] : a)([...tr.children].map(td => td.innerText.replace(/\s+/g, ' ').trim())) : null; }, name);
 const btnOf = name => page.evaluate(n => { const tr = [...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr')].find(r => r.children[0]?.textContent.includes(n)); const b = tr?.querySelector('[data-manual-checkin]'); return b ? { text: b.textContent, off: b.disabled, id: b.dataset.manualCheckin } : null; }, name);
 const clickRow = async name => { await page.evaluate(n => { const tr = [...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr')].find(r => r.children[0]?.textContent.includes(n)); tr.querySelector('[data-manual-checkin]').click(); }, name); await page.waitForFunction(t => document.querySelector('#dialog').open && document.querySelector('#dialog-title').textContent === t && document.querySelector('#reception-done'), TITLE); };
 const title = () => page.locator('#dialog-title').textContent();
 const err = () => page.locator('#modal-error').textContent();
 const dialogText = () => page.locator('#dialog-body').evaluate(b => b.innerText.replace(/\s+/g, ' ').trim());
 const submitText = () => page.locator('#modal-submit').textContent();
 const errWait = () => page.waitForFunction(() => document.querySelector('#modal-error')?.textContent.length > 0 && !document.querySelector('#modal-form').getAttribute('aria-busy')?.includes('true'));
 const closeDialog = async () => { await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').close()); await page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.receptionManual); };
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.receptionManual);
 const tick = async (note = '') => { await page.locator('#reception-done').check(); if (note) await page.locator('#reception-note').fill(note); };
 const JSONS = list => list.map(p => JSON.parse(p.data));

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person'); // CSP監視の初期化スクリプトを現在の文書へも効かせる
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const E = await mkEvent(NAME);
 mkUser(XA, 'ＡＢＣ太郎', 'たろう'); mkUser(XB, '花子', 'ハナコ'); mkUser(XC, EVIL, 'へんな'); mkUser(XD, '二重受付さん', 'にじゅう'); mkUser(XE, '版違いさん', 'はんちがい'); mkUser(XF, '解除さん', 'かいじょ'); mkUser(XG, '受付済みさん', 'うけつけずみ'); mkUser('mn-h', '保留さん', 'ほりゅう');
 await assign(E, 'A', XA); await assign(E, 'B', XB); spectate(E, XC); spectate(E, XD); spectate(E, XE); spectate(E, XF); spectate(E, XG); spectate(E, 'mn-h');
 run('INSERT INTO EventReceptions (Id, ActorId, At, CancelledAt, CancelledBy, EventId, Method, Note, ReadId, UserId) VALUES (?,?,?,?,?,?,?,?,?,?)', 'mn-rc-g', ME, new Date().toISOString(), null, null, E, 'Manual', '', null, XG);
 run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,1)', E, XG);
 lap('準備');

 await open(E, NAME); await openTab();
 const before = { recs: count('EventReceptions', E), reads: count('EventQrReads', E) };

 // ---- 1 入口：行ごとの手動受付ボタン（受付済みは無効・「模擬」を出さない） ----
 const bA = await btnOf('ＡＢＣ太郎'), bG = await btnOf('受付済みさん');
 check(bA && bA.text === '手動受付' && !bA.off && bA.id === XA && bG && bG.off, '各行に [data-manual-checkin]「手動受付」。未受付は有効・受付済みは無効');
 const paneText = (await page.locator(PANE).evaluate(p => p.textContent));
 check(!/模擬|デモ|まだ接続されていません/.test(paneText) && await page.locator('[data-scan-user]').count() === 0, 'タブに「模擬」「デモ」を出さず、模擬読取りも無い');

 // ---- 2 モーダルの内容（観覧者・名前はテキスト） ----
 await clickRow('危険');
 const m = await page.evaluate(() => ({ h3: document.querySelector('#dialog-body h3').textContent, imgs: document.querySelectorAll('#dialog-body img').length, xss: window.__xss === 1, text: document.querySelector('#dialog-body').innerText.replace(/\s+/g, ' ').trim(), name: document.querySelector('#reception-done').name, req: document.querySelector('#reception-done').required, ta: document.querySelector('#reception-note').maxLength, taName: document.querySelector('#reception-note').name, submit: document.querySelector('#modal-submit').textContent, whole: document.querySelector('#dialog').textContent, attr: document.querySelector('#dialog').dataset.receptionManual }));
 check(m.h3 === EVIL && m.imgs === 0 && !m.xss && m.text.includes('観覧のみ') && m.text.includes('へんな') && m.text.includes('QRを使用しない管理者による手動受付です') && !/模擬/.test(m.whole), '確認モーダル「手動チェックインの確認」：名前は文字として表示（HTMLを実行しない）・観覧のみ・QRを使わない手動受付の案内');
 check(m.req && m.name === 'ReceptionDone' && m.ta === 500 && m.taName === 'ReceptionNote' && m.submit === '受付確認してチェックイン完了' && m.attr === 'confirm', 'ReceptionDone（必須）・ReceptionNote（500字まで）・「受付確認してチェックイン完了」');
 await page.locator('#modal-submit').click(); await page.waitForTimeout(150);
 check(donePosts().length === 0 && (await title()) === TITLE, 'ReceptionDone が未チェックなら送らない（required）');
 lap('モーダル');

 // ---- 3 失敗の注入：403／429／500／形式違いの200／通信失敗。成功と表示せず、同じ内容の再送は同じ operationId ----
 await tick(NOTE);
 for (const [mode, expect, label] of [[{ status: 403, body: { error: 'x' } }, '権限がありません', '403'], [{ status: 429, body: { error: 'x' } }, '操作が多すぎます', '429']]) {
  modeDone = mode; const n = donePosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  check((await err()).includes(expect) && (await err()).includes('完了していません') && donePosts().length === n + 1 && (await title()) === TITLE && await page.locator('#reception-done').isChecked() && await page.locator('#reception-note').inputValue() === NOTE, '手動受付 ' + label + '：失敗を表示し、成功と表示しない（チェック・メモは保持）');
 }
 modeDone = null; forget(/\/receptions$/);
 for (const [mode, expect, label] of [[{ status: 500, body: { error: 'x' } }, 'サーバーでエラー', '500'], [{ status: 200, body: { ok: true } }, 'サーバーの応答を確認できません', '形式違いの200'], ['abort', '通信できませんでした', '通信失敗']]) {
  modeDone = mode; const n = donePosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  check((await err()).includes(expect) && (await err()).includes('二重には登録されません') && (await submitText()) === '結果を確認して再送する' && donePosts().length === n + 1 && count('EventReceptions', E) === before.recs, '手動受付 ' + label + '：結果不明として案内（成功と表示しない・登録されていない）。「結果を確認して再送する」');
 }
 modeDone = null;
 const unknownOps = JSONS(donePosts().slice(-3)).map(x => x.operationId);
 check(new Set(unknownOps).size === 1 && GUID.test(unknownOps[0]), '結果不明（500・形式違いの200・通信失敗）の再送は同じ operationId（GUID）');
 lap('失敗');

 // ---- 4 成功：同じ operationId で再送 → 1件だけ登録・トースト・一覧再読込 ----
 await page.locator('#modal-submit').click(); await closed();
 const last = JSONS(donePosts()).slice(-1)[0];
 check(last.operationId === unknownOps[0] && last.method === 'Manual' && last.readId === null && last.userId === XC && last.expectedVersion === 0 && last.identityConfirmed === true && last.note === NOTE && Object.keys(last).sort().join() === 'expectedVersion,identityConfirmed,method,note,operationId,readId,userId', '本文は method Manual・readId null・expectedVersion（行の版）・identityConfirmed:true・note（7項目）。再送は同じ operationId');
 const toast = await page.evaluate(() => ({ t: document.querySelector('#toast').textContent, d: getComputedStyle(document.querySelector('#toast')).display }));
 check(toast.t === '受付対応を確認してチェックインを登録しました' && toast.d !== 'none', '成功トースト「受付対応を確認してチェックインを登録しました」');
 const recC = get('SELECT Method, Note, ReadId FROM EventReceptions WHERE EventId = ? AND UserId = ?', E, XC);
 check(count('EventReceptions', E) === before.recs + 1 && recC.Method === 'Manual' && recC.Note === NOTE && recC.ReadId === null && count('EventQrReads', E) === before.reads, '受付は1件だけ登録（Manual・メモ・読取IDなし）。読取りは作らない');
 await page.waitForFunction(() => [...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr')].some(r => r.children[0].textContent.includes('危険') && (r.children[[...r.closest('table').tHead.rows[0].cells].findIndex(h => h.textContent.trim() === '受付')] || { textContent: '' }).textContent.includes('チェックイン済み')));
 const rc = await rowOf('危険'), bc = await btnOf('危険');
 check(rc[2].startsWith('チェックイン済み') && rc[4].includes('手動') && rc[4].includes(NOTE) && bc.off, '一覧が再読込され、チェックイン済み（手動・メモ）が反映され、手動ボタンは無効になる');
 check(await page.evaluate(() => !window.__xss), 'メモ・名前のHTMLは実行されない');
 lap('成功');

 // ---- 5 演奏者：曲と担当パート・二重クリックでPOST1回 ----
 await clickRow('ＡＢＣ太郎');
 const a = await dialogText();
 check(a.includes('たろう') && a.includes('曲参加：A / Vo'), '演奏者：表示名・読み・曲と担当パートを表示');
 await tick();
 const nDone = donePosts().length;
 await page.locator('#modal-submit').dblclick(); await closed(); await page.waitForTimeout(200);
 check(donePosts().length === nDone + 1 && count('EventReceptions', E) === before.recs + 2 && JSONS(donePosts()).slice(-1)[0].note === '', '二重クリックでもPOSTは1回（登録は1件・メモなしは空文字）');
 await page.waitForFunction(() => [...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr')].some(r => r.children[0].textContent.includes('ＡＢＣ') && (r.children[[...r.closest('table').tHead.rows[0].cells].findIndex(h => h.textContent.trim() === '受付')] || { textContent: '' }).textContent.includes('チェックイン済み')));
 lap('演奏者');

 // ---- 6 メモの検査（長すぎる・制御文字は送らない） ----
 await clickRow('花子'); await tick();
 await page.evaluate(() => { const t = document.querySelector('#reception-note'); t.removeAttribute('maxlength'); t.value = 'あ'.repeat(501); });
 const n6 = donePosts().length;
 await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('500文字まで') && donePosts().length === n6, 'メモが501字なら送らずに案内する（POSTなし）');
 await page.evaluate(() => { document.querySelector('#reception-note').value = 'a\u0007b'; });
 await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('使えない文字') && donePosts().length === n6, '制御文字のメモは送らずに案内する（POSTなし）');
 await closeDialog();

 // ---- 7 競合（本物のサーバー応答）：alreadyReceived・versionChanged・notParticipant ----
 const stale = async (name, label, expect, mutate) => {
  await clickRow(name); await tick(); mutate(); const n = donePosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  const msg = await err();
  check(msg.includes(expect) && (label === 'alreadyReceived' || msg.includes('完了していません')) && donePosts().length === n + 1 && (await submitText()) === '閉じる' && await page.locator('#reception-done').count() === 0, label + '：「' + expect + '」を表示し、成功と表示しない。受付対応の確認欄は消え「閉じる」だけを出す');
  await page.locator('#modal-submit').click(); await closed();
 };
 await stale('二重受付さん', 'alreadyReceived', 'すでに受付済みです', () => { run('INSERT INTO EventReceptions (Id, ActorId, At, CancelledAt, CancelledBy, EventId, Method, Note, ReadId, UserId) VALUES (?,?,?,?,?,?,?,?,?,?)', 'mn-rc-d', ME, new Date().toISOString(), null, null, E, 'Manual', '', null, XD); run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,1)', E, XD); });
 check(count('EventReceptions', E) === before.recs + 3, 'alreadyReceived：二重登録されない');
 await page.waitForFunction(() => [...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr')].some(r => r.children[0].textContent.includes('二重受付') && (r.children[[...r.closest('table').tHead.rows[0].cells].findIndex(h => h.textContent.trim() === '受付')] || { textContent: '' }).textContent.includes('チェックイン済み')));
 check((await btnOf('二重受付さん')).off, 'alreadyReceived の後、一覧を取り直して行の手動ボタンも無効になる');
 await stale('版違いさん', 'versionChanged', '他の操作で更新されています', () => { run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,3)', E, XE); });
 check(count('EventReceptions', E) === before.recs + 3 && JSONS(donePosts()).slice(-1)[0].expectedVersion === 0, 'versionChanged：登録しない（送った版は一覧の版）');
 await stale('解除さん', 'notParticipant', '参加者ではなくなっています', () => { run('DELETE FROM EventSpectators WHERE EventId = ? AND UserId = ?', E, XF); });
 await page.waitForFunction(() => ![...document.querySelectorAll('[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] #roster-content tbody tr')].some(r => r.children[0].textContent.includes('解除さん') && !(r.closest('#roster-content') && (r.children[3]?.textContent.trim() === '—')))); // 新UIでは詳細の参加者が残るため、受付一覧に居なくなった行は「—」（操作なし）になる
 check(count('EventReceptions', E) === before.recs + 3, 'notParticipant：登録しない。一覧から参加者が消える');
 lap('競合');

 // ---- 8 一覧の取り直し後は新しい版で送って登録できる ----
 const nowVer = get('SELECT RowVersion AS v FROM EventReceptionStates WHERE EventId = ? AND UserId = ?', E, XE).v;
 await clickRow('版違いさん'); await tick();
 await page.locator('#modal-submit').click(); await closed();
 check(JSONS(donePosts()).slice(-1)[0].expectedVersion === nowVer && count('EventReceptions', E) === before.recs + 4, '一覧の取り直し後は新しい版（' + nowVer + '）で送って登録できる');
 lap('版');

 // ---- 9 送信中は閉じられない／入力も無効 ----
 await clickRow('保留さん'); await tick();
 let release; const held = new Promise(r => { release = r; });
 await page.route('**/api/ui/events/*/receptions', async route => { if (route.request().method() !== 'POST') return route.fallback(); await held; await route.fallback(); }, { times: 1 });
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 check(await page.locator('#modal-submit').isDisabled() && await page.locator('#cancel').isDisabled() && await page.locator('#reception-done').isDisabled() && await page.locator('#reception-note').isDisabled(), '送信中は送信・キャンセル・入力とも無効（二重送信防止）');
 release(); await closed();
 lap('送信中');

 // ---- 10 メモを残さない（DOM属性・URL・console・端末ストレージ） ----
 const resid = await page.evaluate(n => { const st = JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage) }); const attrs = [...document.querySelectorAll('*')].flatMap(e => [...e.attributes].map(a => a.value)).join('\n'); return { url: location.href.includes(n), st: st.includes(n), attrs: attrs.includes(n), dialog: document.querySelector('#dialog-body').textContent.includes(n) }; }, NOTE);
 check(!resid.url && !resid.st && !resid.attrs && !resid.dialog && !logs.some(l => l.includes(NOTE)), 'メモをURL・DOM属性・localStorage／sessionStorage・consoleに残さない（モーダルを閉じた後）');
 check(!secret.some(s => logs.some(l => l.includes(s))), 'consoleに管理者の氏名・メールを出さない');

 // ---- 11 編集mode中は無効 ----
 await open(E, NAME); await openTab();
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit'); await page.waitForTimeout(300);
 await clickTab(); await page.waitForTimeout(400);
 const ed = await page.evaluate(() => [...document.querySelectorAll('[data-manual-checkin]')].map(b => b.disabled));
 check(ed.length > 0 && ed.every(x => x), '編集mode中は手動受付ボタンがすべて無効');
 const nEd = donePosts().length;
 await page.evaluate(() => document.querySelector('[data-manual-checkin]').click()); await page.waitForTimeout(200);
 check(!(await page.evaluate(() => document.querySelector('#dialog').open)) && donePosts().length === nEd, '編集mode中は無効ボタンを操作してもモーダルを開かず、送信もしない');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 lap('編集mode');

 // ---- 12 画面を離れると破棄 ----
 await openTab();
 mkUser('mn-i', '離脱さん', 'りだつ'); spectate(E, 'mn-i');
 await page.evaluate(() => document.querySelector('#retry-reception-list')?.click());
 await page.waitForFunction(() => [...document.querySelectorAll('[data-manual-checkin]')].some(b => !b.disabled));
 await page.evaluate(() => document.querySelector('[data-manual-checkin]:not([disabled])').click());
 await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#reception-done'));
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForTimeout(500);
 check(!(await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').dataset.receptionManual)), '別の画面へ移るとモーダルを破棄する');
 const dn = donePosts().length;

 // ---- 13 権限を失った管理者：404は「操作できなくなりました」と案内し、成功と表示しない ----
 await open(E, NAME); await openTab();
 await page.waitForFunction(() => [...document.querySelectorAll('[data-manual-checkin]')].some(b => !b.disabled));
 await page.evaluate(() => document.querySelector('[data-manual-checkin]:not([disabled])').click());
 await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#reception-done')); await tick();
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const nrec = count('EventReceptions', E);
 await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('操作できなくなりました') && (await err()).includes('登録していません') && count('EventReceptions', E) === nrec && donePosts().length === dn + 1, '権限を失った後：404を「操作できなくなりました」と案内（受付は登録しない）');
 await closeDialog();
 await page.waitForFunction(() => !document.querySelector('[data-ops-tab="checkin"], [data-participants-reception]'), null, { timeout: 25000 });
 check(await receptionGone(), '閉じると画面を更新し、権限のないタブは消える');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 lap('権限');

 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 check(!posts.some(p => /\/receptions\/cancel$|\/checkin-qr$|\/checkin\/reads$/.test(p.path)) && JSONS(donePosts()).every(x => x.method === 'Manual'), '取消・発行・読取りは呼ばず、受付完了は method Manual だけ');
 console.log('  （受付完了POST ' + donePosts().length + '）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(手動受付) ダイアログ=' + await page.evaluate(() => document.querySelector('#dialog')?.open).catch(() => '?') + ' / タイトル=' + await pick('#dialog-title') + ' / 本文=' + await pick('#dialog-body') + ' / エラー=' + await pick('#modal-error') + ' / 一覧=' + await pick('[data-ops-pane="checkin"] .checkin-table') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
