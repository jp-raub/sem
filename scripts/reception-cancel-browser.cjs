'use strict';
// 管理者の「受付の取消」UI（WP19 PR⑩）の実ブラウザー検査。SEM_FOCUSED_RECEPTION_CANCEL=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/receptions/cancel。取消後の手動の再受付は POST …/receptions）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実カメラは使わない。
// 検査専用の状態（参加者・受付行・競合の再現）は、合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。
// 失敗の注入（403／429／500・通信失敗・形式違いの200・receptionChanged）は page.route で応答を差し替える。already・versionChanged は合成DBの変更で本物のサーバー応答を得る。
// 確認できること／できないことは docs/ui/RECEPTION-CONNECTION.ja.md の「UI接続（WP19 PR⑩）」に記す。
const crypto = require('node:crypto');
const NAME = '合成受付取消センチネル';
const ME = 'synthetic-user';
const XA = 'cn-a', XB = 'cn-b', XC = 'cn-c', XD = 'cn-d', XE = 'cn-e', XF = 'cn-f', XG = 'cn-g', XH = 'cn-h', XI = 'cn-i';
const EVIL = '<img src=x onerror=window.__xss=1>危険';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

async function body({ page, context, base, check, database, errors, readLimits }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('管理者の受付取消UI: 受付済み行の「受付を取消」→確認→取消・取消後の再受付・各失敗・競合・二重送信防止・再送の操作ID・編集mode・権限喪失（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);

 // ---- 記録（POST・画面のログ） ----
 const posts = [], logs = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin !== base || r.method() !== 'POST') return; posts.push({ path: u.pathname, data: r.postData() || '' }); });
 page.on('console', m => logs.push(m.text()));
 const cancelPosts = () => posts.filter(p => /\/receptions\/cancel$/.test(p.path)), donePosts = () => posts.filter(p => /\/receptions$/.test(p.path));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 取消のPOSTを差し替える（null なら本物へ通す） ----
 let modeCancel = null;
 await page.route('**/api/ui/events/*/receptions/cancel', async route => {
  if (route.request().method() !== 'POST') return route.fallback();
  const mode = modeCancel;
  if (!mode) return route.fallback();
  if (mode === 'abort') return route.abort('failed');
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });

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
 const mkUser = (id, name, reading) => {
  run('INSERT INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)', id, name, 1, 0, 0, 1, 0, 0, 0, 0);
  run("INSERT INTO UserProfiles (UserId, CallName, Icon, Reading, RowVersion, SocialJson) VALUES (?,?,?,?,0,'[]')", id, name, '🎵', reading);
 };
 const assign = async (E, title, user) => run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT p.Id FROM SongParts p JOIN Songs s ON s.Id = p.SongId WHERE p.EventId = ? AND s.Title = ?)', user, (await apiGet('/api/ui/events/' + E)).phaseId, E, title);
 const spectate = (E, user) => run('INSERT OR IGNORE INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, user, '2031-01-01T00:00:00.000Z', user);
 const RC = {};
 const receive = (E, user, cancelled = false) => {
  const id = RC[user] = crypto.randomUUID(); // 受付IDはGUID（APIが形式を検査する）
  run('INSERT INTO EventReceptions (Id, ActorId, At, CancelledAt, CancelledBy, EventId, Method, Note, ReadId, UserId) VALUES (?,?,?,?,?,?,?,?,?,?)', id, ME, '2031-06-01T10:00:00.000Z', cancelled ? '2031-06-01T10:30:00.000Z' : null, cancelled ? ME : null, E, 'Manual', '', null, user);
  run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,?)', E, user, cancelled ? 2 : 1);
 };
 const count = (table, E) => get('SELECT COUNT(*) AS n FROM ' + table + ' WHERE EventId = ?', E).n;
 const live = (E, user) => get('SELECT COUNT(*) AS n FROM EventReceptions WHERE EventId = ? AND UserId = ? AND CancelledAt IS NULL', E, user).n;
 const all = (E, user) => get('SELECT COUNT(*) AS n FROM EventReceptions WHERE EventId = ? AND UserId = ?', E, user).n;

 // ---- 画面操作 ----
 const TAB = '[data-ops-tab="checkin"]', PANE = '[data-ops-pane="checkin"], [data-participants-reception]', TITLE = '受付の取消の確認', ROWS = '[data-ops-pane="checkin"] .checkin-table tbody tr, [data-participants-reception] table tbody tr';
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const clickTab = async () => { const old = await page.locator('[data-ops-tab="checkin"]').count(); await page.locator(old ? '[data-ops-tab="checkin"]' : '[data-event-tab="roster"]').click(); };
 const receptionGone = async () => (await page.locator('[data-ops-tab="checkin"]').count()) === 0 && (await page.locator('[data-participants-reception]').count()) === 0;
 const openTab = async () => { await clickTab(); await page.waitForFunction(() => document.querySelector('[data-ops-pane="checkin"] .checkin-table tbody tr') || (rows => rows.length > 0 && !rows.some(r => /読み込み中/.test(r.textContent)))([...document.querySelectorAll('[data-participants-reception] #roster-content tbody tr')])); };
 const rowOf = name => page.evaluate(([n, s]) => { const tr = [...document.querySelectorAll(s)].find(r => r.children[0]?.textContent.includes(n)); return tr ? (a => a.length === 7 ? [a[0], a[1] + ' ' + a[2], ...a.slice(3)] : a)([...tr.children].map(td => td.innerText.replace(/\s+/g, ' ').trim())) : null; }, [name, ROWS]);
 const btns = name => page.evaluate(([n, s]) => { const tr = [...document.querySelectorAll(s)].find(r => r.children[0]?.textContent.includes(n)); const c = tr?.querySelector('[data-cancel-reception]'), m = tr?.querySelector('[data-manual-checkin]'); return { cancel: c ? { text: c.textContent, off: c.disabled, id: c.dataset.cancelReception, inActions: !!c.closest('.reception-actions') } : null, manual: m ? { off: m.disabled } : null }; }, [name, ROWS]);
 const waitCell = (name, idx, text) => page.waitForFunction(([n, i, t, s]) => { const tr = [...document.querySelectorAll(s)].find(r => r.children[0]?.textContent.includes(n)); return !!tr && !!tr.children[i + (tr.closest('table').tHead.rows[0].cells.length === 7 ? 1 : 0)]?.textContent.includes(t); }, [name, idx, text, ROWS]);
 const clickCancel = async name => { await page.evaluate(([n, s]) => { const tr = [...document.querySelectorAll(s)].find(r => r.children[0]?.textContent.includes(n)); tr.querySelector('[data-cancel-reception]').click(); }, [name, ROWS]); await page.waitForFunction(t => document.querySelector('#dialog').open && document.querySelector('#dialog-title').textContent === t && document.querySelector('#dialog').dataset.receptionCancel === 'confirm', TITLE); };
 const clickManual = async name => { await page.evaluate(([n, s]) => { const tr = [...document.querySelectorAll(s)].find(r => r.children[0]?.textContent.includes(n)); tr.querySelector('[data-manual-checkin]').click(); }, [name, ROWS]); await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#dialog-title').textContent === '手動チェックインの確認' && document.querySelector('#reception-done')); };
 const title = () => page.locator('#dialog-title').textContent();
 const err = () => page.locator('#modal-error').textContent();
 const submitText = () => page.locator('#modal-submit').textContent();
 const errWait = () => page.waitForFunction(() => document.querySelector('#modal-error')?.textContent.length > 0 && !document.querySelector('#modal-form').getAttribute('aria-busy')?.includes('true'));
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.receptionCancel && !document.querySelector('#dialog').dataset.receptionManual);
 const closeDialog = async () => { await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').close()); await closed(); };
 const JSONS = list => list.map(p => JSON.parse(p.data));
 const toastNow = () => page.evaluate(() => ({ t: document.querySelector('#toast').textContent, d: getComputedStyle(document.querySelector('#toast')).display }));

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const E = await mkEvent(NAME);
 mkUser(XA, 'ＡＢＣ太郎', 'たろう'); mkUser(XB, '花子', 'ハナコ'); mkUser(XC, EVIL, 'へんな'); mkUser(XD, '取消済み競合さん', 'とりけし'); mkUser(XE, '版違いさん', 'はんちがい'); mkUser(XF, '変更済みさん', 'へんこう'); mkUser(XG, '送信中さん', 'そうしん'); mkUser(XH, '未受付さん', 'みうけつけ'); mkUser(XI, '取消済みさん', 'とりけしずみ');
 await assign(E, 'A', XA);
 for (const u of [XB, XC, XD, XE, XF, XG, XH, XI]) spectate(E, u);
 receive(E, XA); receive(E, XB); receive(E, XC); receive(E, XD); receive(E, XE); receive(E, XF); receive(E, XG); receive(E, XI, true);
 lap('準備');

 await open(E, NAME); await openTab();
 const before = { recs: count('EventReceptions', E), reads: count('EventQrReads', E) };

 // ---- 1 入口：受付済みの行だけに「受付を取消」（.reception-actions 内）。「模擬」「未接続」を出さない ----
 const bA = await btns('ＡＢＣ太郎'), bH = await btns('未受付さん'), bI = await btns('取消済みさん');
 check(bA.cancel && bA.cancel.text === '受付を取消' && !bA.cancel.off && bA.cancel.id === XA && bA.cancel.inActions && bA.manual.off, '受付済みの行の .reception-actions に「受付を取消」（有効）。手動受付は無効のまま');
 check(bH.cancel === null && !bH.manual.off && bI.cancel === null && !bI.manual.off, '未受付・取消済みの行には取消ボタンが無く、手動受付が有効（取消後は再受付できる）');
 const rI = await rowOf('取消済みさん');
 check(rI[2] === '未受付' && rI[4].includes('取消：') && rI[4].includes(meRow.DisplayName) && rI[4].includes('手動'), '取消済みは「受付完了の記録」欄に「取消：時刻 ／ 管理者」を表示');
 const paneText = await page.locator(PANE).evaluate(p => p.textContent);
 check(!/模擬|デモ|まだ接続されていません/.test(paneText) && (paneText.includes('受付の取消ができます') || await page.locator('[data-participants-reception]').count() > 0), 'タブに「模擬」「デモ」「まだ接続されていません」を出さない');

 // ---- 2 モーダルの内容（理由入力なし・名前はテキスト）と、送らずに閉じる ----
 await clickCancel('危険');
 const m = await page.evaluate(() => ({ h3: document.querySelector('#dialog-body h3').textContent, imgs: document.querySelectorAll('#dialog-body img').length, xss: window.__xss === 1, text: document.querySelector('#dialog-body').innerText.replace(/\s+/g, ' ').trim(), inputs: document.querySelectorAll('#dialog-body input, #dialog-body textarea').length, submit: document.querySelector('#modal-submit').textContent, whole: document.querySelector('#dialog').textContent }));
 check(m.h3 === EVIL && m.imgs === 0 && !m.xss && m.inputs === 0 && m.submit === '受付を取消す' && m.text.includes('へんな') && m.text.includes('受付：') && m.text.includes('取消すると未受付に戻') && !/模擬/.test(m.whole), '確認モーダル「受付の取消の確認」：名前は文字として表示・理由などの入力欄は無い・「受付を取消す」');
 await page.locator('#cancel').click(); await closed();
 check(cancelPosts().length === 0 && live(E, XC) === 1, '閉じるだけなら送らない（取消されない）');
 lap('モーダル');

 // ---- 3 失敗の注入：403／429／500／形式違いの200／通信失敗。成功と表示せず、再送は同じ operationId ----
 await clickCancel('ＡＢＣ太郎');
 for (const [mode, expect, label] of [[{ status: 403, body: { error: 'x' } }, '権限がありません', '403'], [{ status: 429, body: { error: 'x' } }, '操作が多すぎます', '429']]) {
  modeCancel = mode; const n = cancelPosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  check((await err()).includes(expect) && (await err()).includes('取消は完了していません') && cancelPosts().length === n + 1 && (await title()) === TITLE && live(E, XA) === 1, '取消 ' + label + '：失敗を表示し、取消済みと表示しない（受付は有効のまま）');
 }
 modeCancel = null; forget(/\/receptions\/cancel$/);
 for (const [mode, expect, label] of [[{ status: 500, body: { error: 'x' } }, 'サーバーでエラー', '500'], [{ status: 200, body: { ok: true } }, 'サーバーの応答を確認できません', '形式違いの200'], ['abort', '通信できませんでした', '通信失敗']]) {
  modeCancel = mode; const n = cancelPosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  check((await err()).includes(expect) && (await err()).includes('二重には取消されません') && (await submitText()) === '結果を確認して再送する' && cancelPosts().length === n + 1 && live(E, XA) === 1, '取消 ' + label + '：結果不明として案内（成功と表示しない）。「結果を確認して再送する」');
 }
 modeCancel = null;
 const ops = JSONS(cancelPosts()).map(x => x.operationId);
 check(new Set(ops).size === 1 && GUID.test(ops[0]), '再送（403・429・500・形式違いの200・通信失敗）は同じ operationId（GUID）');
 lap('失敗');

 // ---- 4 成功：同じ operationId で再送 → 取消（行は残る）・トースト・一覧再読込 ----
 await page.locator('#modal-submit').click(); await closed();
 const last = JSONS(cancelPosts()).slice(-1)[0];
 check(last.operationId === ops[0] && last.receptionId === RC[XA] && last.expectedVersion === 1 && Object.keys(last).sort().join() === 'expectedVersion,operationId,receptionId', '本文は operationId・receptionId・expectedVersion（行の版）の3項目だけ。理由は送らない');
 const t1 = await toastNow();
 check(t1.t === '受付を取消しました' && t1.d !== 'none', '成功トースト「受付を取消しました」');
 const dbA = get('SELECT CancelledAt, CancelledBy FROM EventReceptions WHERE Id = ?', RC[XA]);
 check(dbA.CancelledAt !== null && dbA.CancelledBy === ME && count('EventReceptions', E) === before.recs && count('EventQrReads', E) === before.reads && live(E, XA) === 0, '取消は1件だけ（受付行・QR読取りは削除されず、取消済みとして残る）');
 await waitCell('ＡＢＣ太郎', 2, '未受付');
 const rA = await rowOf('ＡＢＣ太郎'), bA2 = await btns('ＡＢＣ太郎');
 check(rA[4].includes('取消：') && rA[4].includes(meRow.DisplayName) && bA2.cancel === null && !bA2.manual.off, '一覧が再読込され、未受付・取消の記録が出て、取消ボタンは消え手動受付が再び有効になる');
 check(await page.evaluate(() => !window.__xss), '名前のHTMLは実行されない');
 lap('成功');

 // ---- 5 取消後の再受付（手動）→新しい行・取消ボタンが再び出る → もう一度取消 ----
 await clickManual('ＡＢＣ太郎');
 await page.locator('#reception-done').check();
 await page.locator('#modal-submit').click(); await closed();
 await waitCell('ＡＢＣ太郎', 2, 'チェックイン済み');
 const lastDone = JSONS(donePosts()).slice(-1)[0];
 check(all(E, XA) === 2 && live(E, XA) === 1 && lastDone.method === 'Manual' && lastDone.userId === XA && lastDone.expectedVersion === 2, '取消後に手動受付で再受付できる（新しい受付行。取消済みの行も残る。行の版は取消後の版）');
 const bA3 = await btns('ＡＢＣ太郎');
 check(bA3.cancel && !bA3.cancel.off && bA3.manual.off, '再受付後は取消ボタンが再び出て、手動受付は無効になる');
 await clickCancel('ＡＢＣ太郎'); await page.locator('#modal-submit').click(); await closed();
 await waitCell('ＡＢＣ太郎', 2, '未受付');
 check(live(E, XA) === 0 && all(E, XA) === 2 && get('SELECT COUNT(*) AS n FROM EventReceptions WHERE EventId = ? AND UserId = ? AND CancelledAt IS NOT NULL', E, XA).n === 2, '再受付した行も取消せる（取消済みの行が2件残る）');
 lap('再受付');

 // ---- 6 二重クリックでPOST1回 ----
 await clickCancel('花子');
 const nDbl = cancelPosts().length;
 await page.locator('#modal-submit').dblclick(); await closed(); await page.waitForTimeout(200);
 check(cancelPosts().length === nDbl + 1 && live(E, XB) === 0 && all(E, XB) === 1, '二重クリックでもPOSTは1回（取消は1件）');
 await waitCell('花子', 2, '未受付');

 // ---- 7 競合：already（本物）・versionChanged（本物）・receptionChanged（注入） ----
 const stale = async (name, expect, label, mutate) => {
  await clickCancel(name); mutate(); const n = cancelPosts().length;
  await page.locator('#modal-submit').click(); await errWait();
  const msg = await err();
  check(msg.includes(expect) && msg.includes('取消は実行していません') && cancelPosts().length === n + 1 && (await submitText()) === '閉じる', label + '：「' + expect + '」を表示し、取消済みと表示しない。「閉じる」だけを出す');
  await page.locator('#modal-submit').click(); await closed();
 };
 // already：画面は受付済みのまま、別の管理者が先に取消した
 await clickCancel('取消済み競合さん');
 run('UPDATE EventReceptions SET CancelledAt = ?, CancelledBy = ? WHERE Id = ?', '2031-06-01T11:00:00.000Z', ME, RC[XD]); run('UPDATE EventReceptionStates SET RowVersion = 2 WHERE EventId = ? AND UserId = ?', E, XD);
 const nA = cancelPosts().length;
 await page.locator('#modal-submit').click(); await closed();
 const t2 = await toastNow(), lastAlready = JSONS(cancelPosts()).slice(-1)[0];
 check(cancelPosts().length === nA + 1 && lastAlready.receptionId === RC[XD] && t2.t === 'すでに取消されています（変更はありません）' && !t2.t.includes('取消しました') && all(E, XD) === 1, 'already：「すでに取消されています」と中立に表示（成功の取消とは区別。何も書き換えない）');
 await waitCell('取消済み競合さん', 2, '未受付');
 check((await btns('取消済み競合さん')).cancel === null, 'already の後、一覧を取り直して取消ボタンが消える');
 await stale('版違いさん', '他の操作で更新されています', 'versionChanged', () => run('UPDATE EventReceptionStates SET RowVersion = 5 WHERE EventId = ? AND UserId = ?', E, XE));
 check(live(E, XE) === 1 && JSONS(cancelPosts()).slice(-1)[0].expectedVersion === 1, 'versionChanged：取消しない（送った版は一覧の版）');
 modeCancel = { status: 409, body: { error: 'x', code: 'receptionChanged' } };
 await stale('変更済みさん', 'すでに変更されています', 'receptionChanged（注入）', () => {});
 modeCancel = null; forget(/\/receptions\/cancel$/);
 check(live(E, XF) === 1, 'receptionChanged：取消しない');
 // 一覧の取り直し後は新しい版で取消できる
 const verNow = get('SELECT RowVersion AS v FROM EventReceptionStates WHERE EventId = ? AND UserId = ?', E, XE).v;
 await page.waitForTimeout(600);
 await clickCancel('版違いさん'); await page.locator('#modal-submit').click(); await closed();
 check(JSONS(cancelPosts()).slice(-1)[0].expectedVersion === verNow && live(E, XE) === 0, '一覧の取り直し後は新しい版（' + verNow + '）で送って取消できる');
 lap('競合');

 // ---- 8 送信中は閉じられない ----
 await clickCancel('送信中さん');
 let release; const held = new Promise(r => { release = r; });
 await page.route('**/api/ui/events/*/receptions/cancel', async route => { if (route.request().method() !== 'POST') return route.fallback(); await held; await route.fallback(); }, { times: 1 });
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 check(await page.locator('#modal-submit').isDisabled() && await page.locator('#cancel').isDisabled(), '送信中は送信・キャンセルとも無効（二重送信防止）');
 release(); await closed();
 lap('送信中');

 // ---- 9 端末ストレージ・URL・DOM属性・consoleへ操作IDを残さない ----
 const opId = JSONS(cancelPosts())[0].operationId;
 const resid = await page.evaluate(n => { const st = JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage) }); const attrs = [...document.querySelectorAll('*')].flatMap(e => [...e.attributes].map(a => a.value)).join('\n'); return { url: location.href.includes(n), st: st.includes(n), attrs: attrs.includes(n) }; }, opId);
 check(!resid.url && !resid.st && !resid.attrs && !logs.some(l => l.includes(opId)), '操作IDをURL・DOM属性・localStorage／sessionStorage・consoleに残さない');
 check(!secret.some(s => logs.some(l => l.includes(s))), 'consoleに管理者の氏名・メールを出さない');

 // ---- 10 編集mode中は無効 ----
 receive(E, XH);
 await open(E, NAME); await openTab(); await waitCell('未受付さん', 2, 'チェックイン済み');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit'); await page.waitForTimeout(300);
 await clickTab(); await page.waitForTimeout(400);
 const ed = await page.evaluate(() => [...document.querySelectorAll('[data-cancel-reception]')].map(b => b.disabled));
 check(ed.length > 0 && ed.every(x => x), '編集mode中は取消ボタンがすべて無効');
 const nEd = cancelPosts().length;
 await page.evaluate(() => document.querySelector('[data-cancel-reception]').click()); await page.waitForTimeout(200);
 check(!(await page.evaluate(() => document.querySelector('#dialog').open)) && cancelPosts().length === nEd, '編集mode中は無効ボタンを操作してもモーダルを開かず、送信もしない');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 lap('編集mode');

 // ---- 11 画面を離れると破棄 ----
 await openTab(); await page.waitForFunction(() => document.querySelector('[data-cancel-reception]'));
 await page.evaluate(() => document.querySelector('[data-cancel-reception]').click());
 await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#dialog').dataset.receptionCancel);
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForTimeout(500);
 check(!(await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').dataset.receptionCancel)), '別の画面へ移るとモーダルを破棄する');
 const dn = cancelPosts().length;

 // ---- 12 権限を失った管理者：404は「操作できなくなりました」と案内し、取消済みと表示しない ----
 await open(E, NAME); await openTab();
 await page.waitForFunction(() => document.querySelector('[data-cancel-reception]:not([disabled])'));
 await page.evaluate(() => document.querySelector('[data-cancel-reception]:not([disabled])').click());
 await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#dialog').dataset.receptionCancel);
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const liveBefore = get('SELECT COUNT(*) AS n FROM EventReceptions WHERE EventId = ? AND CancelledAt IS NULL', E).n;
 await page.locator('#modal-submit').click(); await errWait();
 check((await err()).includes('操作できなくなりました') && (await err()).includes('実行していません') && get('SELECT COUNT(*) AS n FROM EventReceptions WHERE EventId = ? AND CancelledAt IS NULL', E).n === liveBefore && cancelPosts().length === dn + 1, '権限を失った後：404を「操作できなくなりました」と案内（取消は実行しない）');
 await closeDialog();
 await page.waitForFunction(() => !document.querySelector('[data-ops-tab="checkin"], [data-participants-reception]'), null, { timeout: 25000 });
 check(await receptionGone(), '閉じると画面を更新し、権限のないタブは消える');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 lap('権限');

 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 check(!posts.some(p => /\/checkin-qr$|\/checkin\/reads$/.test(p.path)) && JSONS(donePosts()).every(x => x.method === 'Manual'), '発行・読取りは呼ばず、受付完了は取消後の手動の再受付（method Manual）だけ');
 console.log('  （取消POST ' + cancelPosts().length + '・受付完了POST ' + donePosts().length + '）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(受付取消) ダイアログ=' + await page.evaluate(() => document.querySelector('#dialog')?.open).catch(() => '?') + ' / タイトル=' + await pick('#dialog-title') + ' / 本文=' + await pick('#dialog-body') + ' / エラー=' + await pick('#modal-error') + ' / 一覧=' + await pick('[data-ops-pane="checkin"] .checkin-table') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
