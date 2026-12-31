'use strict';
const waitUntil = require('./wait-helper.cjs');
// 管理者によるコメント削除UI（WP17 PR⑥）の実ブラウザー検査。SEM_FOCUSED_EVENT_COMMENT_DELETE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/comment-deletions）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（イベント・曲・フェーズ・コメント・担当管理者の用意）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// event-answer-comment-browser.cjs（回答更新・コメント投稿）は読取の流量制限（IP別180回/分）の待ちで所要が3分の上限に近いため、削除は別ファイル・別stepにした。
// 補助関数（用意・流量待ち）は event-answer-comment-browser.cjs の同名のものと同じ形（二重管理を避けるため、変えるときは両方）。
// 確認できること／できないことは docs/ui/EVENT-ANSWER-COMMENT-CONNECTION.ja.md の「UI接続（WP17 PR⑥：管理者によるコメント削除）」に記す。
const NAME = '合成削除センチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const WATCHER = 'synthetic-watcher';

async function run(args) {
 try { await body(args); } catch (e) {
  // 再実行で消える不安定さの形が分かるよう、失敗時の画面の状態（固定語だけ。利用者名・メールは含まれない合成データ）を出す。
  console.log('失敗の元: ' + String(e && e.message).slice(0, 400));
  const { page } = args; const pick = async (sel, attr) => (await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)') ?? '(属性なし)').toString().slice(0, 300);
  console.log('診断(コメント削除UI) ダイアログ=' + await pick('#dialog', 'data-comment-delete') + ' / モーダルのエラー=' + await pick('#modal-error') + ' / 削除ボタン数=' + await page.locator('#event-comments [data-delete-comment]').count().catch(() => '?') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  throw e;
 }
}
async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), waited = { read: 0, comment: 0, make: 0 }, lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒。流量待ち 読取' + Math.round(waited.read / 1000) + '・削除' + Math.round(waited.comment / 1000) + '・用意' + Math.round(waited.make / 1000) + '秒。読取累計 ' + readStamps.length + '回）');
 console.log('管理者によるコメント削除UI: 削除ボタンの条件・確認モーダル・即時削除・各エラー・結果不明の再送・already（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（書込み・全要求・画面のログ・詳細の取り直しの計数） ----
 const ipStamps = [], logs = [], allRequests = [], readStamps = [], mkStamps = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  allRequests.push(r.method() + ' ' + u.pathname + u.search + ' ' + (r.postData() || ''));
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  else if (r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now());
 });
 page.on('console', m => logs.push(m.text()));
 let detailGets = 0; // 詳細の取り直し（成功の後に画面が行う）の完了を待つための計数。取り直しの途中で検査がDBや権限を変えて競合しないようにする。
 context.on('response', r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'GET' && /^\/api\/ui\/events\/[^/]+$/.test(u.pathname)) detailGets++; });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const apiGet = async path => { readStamps.push(Date.now()); return (await context.request.get(base + path)).json(); };
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、画面を開く・読み直す前に直近61秒の読取が上限に近いときだけ待つ。
 const rbudget = async (n = 12) => { for (;;) { const now = Date.now(); if (readStamps.filter(x => now - x < 61000).length + n <= 160) return; waited.read += 1500; await sleep(1500); } };

 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const mkEntry = async title => {
  for (;;) { const now = Date.now(); if (mkStamps.filter(t => now - t < 61000).length + 8 <= 48) break; waited.make += 1500; await sleep(1500); }
  mkStamps.push(...Array(8).fill(Date.now()));
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [{ key: 'k0', kind: 'Song', title: 'A', artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] }], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status() + ' ' + await t.text());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status() + ' ' + await r.text());
  return { E };
 };
 const parts = E => JSON.stringify([rows('SELECT Id, AssignedUserId, PhaseId, RowVersion FROM SongParts WHERE EventId = ? ORDER BY Id', E), rows('SELECT UserId FROM EventSpectators WHERE EventId = ? ORDER BY UserId', E)]);
 const cmtOps = E => rows('SELECT Id, Kind, ActorId, CommentId FROM CommentOperations WHERE EventId = ? ORDER BY rowid', E);
 const opRows = E => rows('SELECT Kind, PhaseId, Reason, ResultJson FROM RegistrationOperations WHERE EventId = ? ORDER BY Id', E);
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

 // ---- 画面操作 ----
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); await page.locator('[data-event-tab="roster"]').click(); await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {}); // 開いた直後は再描画が続けて走る（hashchangeと認証の再取得）。落ち着いてから操作する（CIで選択直後の再描画に当たり押せなくなる競合を防ぐ）
 };
 const ropen = async (E, title) => { await rbudget(); await open(E, title); };
 const refetched = async n => { await waitUntil(() => detailGets > n, '詳細の再取得', 20000); await sleep(250); };
 const dlg = page.locator('#dialog'), mSubmit = page.locator('#modal-submit'), mCancel = page.locator('#cancel');
 const mErr = async () => (await page.locator('#modal-error').textContent()).trim();
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && getComputedStyle(t).display !== 'none' ? t.textContent : ''; });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email, ...rows('SELECT DisplayName, Email FROM AspNetUsers WHERE Id IN (?, ?)', OTHER, WATCHER).flatMap(r => [r.DisplayName, r.Email])].filter(x => x && x.length >= 3);

 // ================= 管理者によるコメント削除（WP17 PR⑥）。POST /api/ui/events/{id}/comment-deletions =================
 // 削除ボタンは詳細の canManage（全体管理者・担当管理者）のときだけ。確認モーダルの「削除する」で即時に1回。本文は {operationId, commentId} だけ。
 const DEL = /\/api\/ui\/events\/[^/]+\/comment-deletions$/, DELGLOB = '**/api/ui/events/*/comment-deletions';
 const dbodies = [], dstamps = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && DEL.test(u.pathname)) { dbodies.push(JSON.parse(r.postData())); dstamps.push(Date.now()); } });
 const dlast = () => dbodies[dbodies.length - 1];
 const ddropped = () => { dstamps.pop(); ipStamps.pop(); dbodies.pop(); };
 const dbudget = async (n = 1) => { for (;;) { const now = Date.now(), a = dstamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (a.length + n <= 24 && ip.length + n <= 100) return; waited.comment += 1500; await sleep(1500); } };
 const seedComment = (E, user, body, at) => { const id = crypto.randomUUID(); sql.prepare('INSERT INTO EventComments (Id, EventId, UserId, Body, CreatedAt) VALUES (?,?,?,?,?)').run(id, E, user, body, at); return id; };
 const dCmts = E => rows('SELECT Id FROM EventComments WHERE EventId = ? ORDER BY Id', E).map(r => r.Id);
 const dOps = E => rows("SELECT Id, Kind, ActorId, CommentId, length(RequestHash) AS HashLength FROM CommentOperations WHERE EventId = ? AND Kind = 'Delete' ORDER BY rowid", E);
 const dAudits = E => rows("SELECT Action, EntityId, ActorId FROM Audits WHERE EntityId = ? AND Action = 'CommentDeleted'", E);
 const dguard = E => JSON.stringify([parts(E), dCmts(E), cmtOps(E), opRows(E), dAudits(E)]);
 const delBtns = page.locator('#event-comments [data-delete-comment]');
 const delBtn = id => page.locator('#event-comments [data-delete-comment="' + id + '"]');
 const articleCount = () => page.locator('#event-comments article.comment').count();
 const dClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.commentDelete);
 const openDel = async id => { await rbudget(5); await delBtn(id).click(); await page.waitForFunction(() => document.querySelector('#dialog').dataset.commentDelete === 'true' && document.querySelector('#dialog-body').textContent.includes('このコメントを削除しますか？')); };
 const closeDel = async how => { if (how === 'escape') await page.keyboard.press('Escape'); else await page.locator(how === 'cancel' ? '#cancel' : '#dialog-close').click(); await dClosed(); };
 const dSubmit = async () => { await dbudget(); await rbudget(12); await mSubmit.click(); };
 const stubD = (status, body) => page.route(DELGLOB, route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body ?? { error: 'x' }) }));
 const dWaitErr = text => page.waitForFunction(t => document.querySelector('#modal-error').textContent.includes(t), text);
 const rload = async title => { await rbudget(8); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); await page.locator('[data-event-tab="roster"]').click(); };
 const makeAdmin = (E, user) => sql.prepare('INSERT OR REPLACE INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?, ?, ?)').run(E, user, '2031-01-01T00:00:00.000Z');
 const dropAdmin = (E, user) => sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(E, user);

 lap('開始');
 const T8 = NAME + '８';
 const e8 = await mkEntry(T8);
 const T9 = NAME + '９';
 const eO = await mkEntry(T9);
 const SEEN = 'sentinel-comment-delete-';
 const cA = seedComment(e8.E, OTHER, SEEN + 'A本文', '2031-01-01T05:00:00.000Z'), cB = seedComment(e8.E, ME, SEEN + 'B本文', '2031-01-01T04:00:00.000Z'), cC = seedComment(e8.E, OTHER, SEEN + 'C本文', '2031-01-01T03:00:00.000Z'), cD = seedComment(e8.E, OTHER, SEEN + 'D本文', '2031-01-01T02:00:00.000Z'), cE = seedComment(e8.E, ME, SEEN + 'E本文', '2031-01-01T01:00:00.000Z');
 const cX = seedComment(eO.E, OTHER, SEEN + '別イベントの本文', '2031-01-01T05:00:00.000Z');
 const sameSet = list => dCmts(e8.E).join() === [...list].sort().join();
 const all8 = [cA, cB, cC, cD, cE];

 // ---- 7-1 削除ボタンが出る条件（全体管理者・担当管理者だけ。一般・非担当には出さず、直接APIも404） ----
 asAdmin(); dropAdmin(e8.E, ME);
 await ropen(e8.E, T8);
 check(await delBtns.count() === 5 && await delBtn(cA).textContent() === '削除' && await delBtn(cA).evaluate(b => b.classList.contains('danger') && b.type === 'button') && await articleCount() === 5, '全体管理者：各コメントに「削除」ボタン（button.danger[data-delete-comment]）');
 await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel'); await page.locator('[data-event-tab="roster"]').click();
 check(await delBtns.count() === 5 && await delBtn(cA).isEnabled(), '編集modeでも「削除」ボタンを出す（mock準拠）');
 asNormal(); makeAdmin(e8.E, ME);
 await rload(T8);
 check(await delBtns.count() === 5 && await page.locator('#edit-event').count() === 1, '担当管理者：各コメントに「削除」ボタン');
 dropAdmin(e8.E, ME);
 await rload(T8);
 check(await delBtns.count() === 2 && await delBtn(cB).count() === 1 && await delBtn(cE).count() === 1 && await delBtn(cA).count() === 0 && await articleCount() === 5 && await page.locator('#edit-event').count() === 0, '一般利用者：他人のコメントに削除ボタンを出さない（自分のコメントcB・cEだけ。WP17 PR⑦。コメントは全て読める）');
 const gdeny = dguard(e8.E);
 await dbudget(); const rGeneral = await apiPost('/api/ui/events/' + e8.E + '/comment-deletions', { operationId: crypto.randomUUID(), commentId: cA }); dstamps.push(Date.now());
 check(rGeneral.status() === 404 && dguard(e8.E) === gdeny && sameSet(all8), '一般利用者の直接API：404でコメントは消えない');
 makeAdmin(eO.E, ME);
 await rload(T8);
 check(await delBtns.count() === 2 && await delBtn(cA).count() === 0, '非担当（別イベントの担当管理者）：他人のコメントに削除ボタンを出さない（自分のコメントだけ）');
 await dbudget(); const rOther = await apiPost('/api/ui/events/' + e8.E + '/comment-deletions', { operationId: crypto.randomUUID(), commentId: cA }); dstamps.push(Date.now());
 check(rOther.status() === 404 && dguard(e8.E) === gdeny && sameSet(all8), '非担当の直接API：404でコメントは消えない');
 dropAdmin(eO.E, ME);
 lap('7-1完了');

 // ---- 7-2 担当管理者：確認モーダル・キャンセル・送信中・削除の本文とDB ----
 makeAdmin(e8.E, ME);
 await rload(T8);
 const d0 = dbodies.length, g8 = dguard(e8.E);
 await openDel(cA);
 check((await page.locator('#dialog-title').textContent()) === 'コメントを削除' && (await page.locator('#dialog-body').textContent()).trim() === 'このコメントを削除しますか？' && (await mSubmit.textContent()) === '削除する' && await mSubmit.isEnabled() && await mCancel.isVisible(), '確認モーダル：「コメントを削除」／「このコメントを削除しますか？」／「削除する」');
 for (const how of ['cancel', 'close', 'escape']) {
  await closeDel(how);
  check(dbodies.length === d0 && dguard(e8.E) === g8 && sameSet(all8), `確認モーダルを${how === 'cancel' ? 'キャンセル' : how === 'close' ? '×' : 'Escape'}で閉じてもPOSTせず、DBは不変`);
  await openDel(cA);
 }
 // 送信中：×・Escape・キャンセルでは閉じず、二重クリックでも1回。
 let releaseD; const gateD = new Promise(r => { releaseD = r; });
 await page.route(DELGLOB, async route => { await gateD; await route.continue(); });
 await dbudget(); await rbudget(12);
 const n72 = detailGets;
 await mSubmit.dblclick();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 await waitUntil(() => dbodies.length >= d0 + 1, '削除の要求', 20000);
 await page.locator('#dialog-close').click({ force: true }); await page.keyboard.press('Escape'); await sleep(250);
 const busyD = { open: await dlg.evaluate(d => d.open), submitDisabled: await mSubmit.isDisabled(), cancelDisabled: await mCancel.isDisabled(), posts: dbodies.length - d0 };
 if (!(busyD.open && busyD.submitDisabled && busyD.cancelDisabled && busyD.posts === 1)) console.log('診断(削除の送信中の状態) ' + JSON.stringify(busyD));
 check(busyD.open && busyD.submitDisabled && busyD.cancelDisabled && busyD.posts === 1, '送信中：×・Escape で閉じず、キャンセルとボタンは無効。二重クリックでも要求は1回');
 releaseD(); await dClosed(); await page.unroute(DELGLOB); await refetched(n72);
 const db1 = dlast();
 check(dbodies.length === d0 + 1 && Object.keys(db1).sort().join() === 'commentId,operationId' && db1.commentId === cA && GUID.test(db1.operationId), '本文は operationId と commentId だけ（理由・本文・名前なし）');
 check(sameSet([cB, cC, cD, cE]) && dCmts(eO.E).includes(cX), 'DB：該当コメントだけが消え、同じイベントの他のコメント・他のイベントのコメントは残る');
 const o1 = dOps(e8.E);
 check(o1.length === 1 && o1[0].Kind === 'Delete' && o1[0].ActorId === ME && o1[0].CommentId === cA && o1[0].HashLength === 64 && o1[0].Id.startsWith('cmd:'), 'DB：操作記録は Kind=Delete・操作者・CommentId・64桁のハッシュ');
 const au1 = dAudits(e8.E), auText = JSON.stringify(rows('SELECT * FROM Audits WHERE Action = ?', 'CommentDeleted'));
 check(au1.length === 1 && au1[0].ActorId === ME && !auText.includes(SEEN) && !auText.includes(meRow.DisplayName) && rows("SELECT Detail FROM Audits WHERE Action = 'CommentDeleted'")[0].Detail === 'コメント1件の削除', 'DB：監査 CommentDeleted は1件（本文・名前なし。Detailは固定語彙「コメント1件の削除」だけ）');
 check(await toastText() === 'コメントを削除しました', '成功のトースト「コメントを削除しました」');
 await page.waitForFunction(() => !document.querySelector('#event-comments')?.textContent.includes('sentinel-comment-delete-A本文'));
 check(await articleCount() === 4 && await delBtns.count() === 4 && await delBtn(cA).count() === 0 && await dlg.evaluate(d => !d.open), '一覧を取り直し、削除したコメントが消えて4件になる。モーダルは閉じる');
 lap('7-2 削除まで');

 // 注入：確定した失敗はモーダルを開いたまま表示し、成功・トーストを出さない。次は新しい operationId。
 const dCases = [
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録', false],
  [400, { error: 'x', code: 'commentId' }, '入力内容を受け付けられません', false],
  [400, { error: 'x', code: 'body' }, '入力内容を受け付けられません', false],
  [422, { error: 'x' }, '判定できない', false],
  [429, { error: 'x' }, '操作が多すぎます', false],
  [403, { error: 'x' }, '権限', true],
  [404, { error: 'x' }, '見つからない', true],
 ];
 const gB = dguard(e8.E);
 await openDel(cB);
 let opPrevD = null;
 for (const [status, bodyJson, text, dead] of dCases) {
  await clearToast();
  await stubD(status, bodyJson);
  const nd = detailGets;
  await dSubmit(); await dWaitErr(text); const opNow = dlast().operationId, cid = dlast().commentId; ddropped();
  await page.unroute(DELGLOB);
  check((await mErr()).includes(text) && await dlg.evaluate(d => d.open) && await toastText() === '' && cid === cB && (opPrevD === null || opNow !== opPrevD), `削除 注入 ${status}${bodyJson.code ? ' ' + bodyJson.code : ''}：エラーを表示し、閉じず、トーストも出さない。確定した失敗の次は新しい operationId`);
  opPrevD = opNow;
  if (dead) { check(await mSubmit.isDisabled() && await mCancel.isEnabled(), `削除 注入 ${status}：権限がないとき「削除する」を無効にする`); await closeDel('cancel'); await refetched(nd); if (status !== 404) await openDel(cB); }
  forget(/\/comment-deletions$/);
 }
 check(dguard(e8.E) === gB, '注入したエラーの間、DBは変わらない');
 lap('7-2 注入エラーまで');
 // 結果不明：同じコメントなら同じ operationId で再送（確認モーダルを開き直しても同じ）。別のコメントは新しい operationId。
 await openDel(cB); await clearToast();
 await stubD(500, { error: 'x' }); await dSubmit(); await dWaitErr('確認できません'); const op500D = dlast().operationId; ddropped(); await page.unroute(DELGLOB);
 check((await mErr()).includes('もう一度「削除する」') && await toastText() === '' && await dlg.evaluate(d => d.open) && await mSubmit.isEnabled(), '注入 500：削除されたか確認できない旨と再送の案内。成功と表示しない');
 await page.route(DELGLOB, route => route.abort('failed'));
 await dSubmit(); await dWaitErr('通信に失敗'); const opNetD = dlast().operationId; ddropped(); await page.unroute(DELGLOB);
 check(opNetD === op500D, '結果不明（500→通信失敗）の再送は同じ operationId');
 const dMalformed = [
  ['operationId 不一致', () => ({ operationId: 'x', status: 'deleted' })],
  ['status 違い', op => ({ operationId: op, status: 'removed' })],
  ['余分な項目', op => ({ operationId: op, status: 'deleted', extra: 1 })],
  ['status なし', op => ({ operationId: op })],
  ['本文なし', () => null],
 ];
 for (const [label, make] of dMalformed) {
  await page.route(DELGLOB, route => { const op = JSON.parse(route.request().postData()).operationId, b = make(op); route.fulfill({ status: 200, contentType: 'application/json', body: b === null ? '' : JSON.stringify(b) }); });
  await dSubmit(); await dWaitErr('確認できませんでした'); const o = dlast().operationId; ddropped(); await page.unroute(DELGLOB);
  check(o === op500D && await toastText() === '' && await dlg.evaluate(d => d.open) && await articleCount() === 4, `形式違いの200（${label}）は成功と表示せず、同じ operationId で再送できる`);
 }
 check(dguard(e8.E) === gB, '結果不明の間もDBは変わらない');
 await closeDel('cancel'); await openDel(cB);
 { const n = detailGets; await dSubmit(); await dClosed(); await refetched(n); }
 check(dlast().operationId === op500D && dlast().commentId === cB && sameSet([cC, cD, cE]) && dOps(e8.E).length === 2 && dOps(e8.E)[1].CommentId === cB && dAudits(e8.E).length === 2, '確認モーダルを開き直しても同じ operationId で再送でき、成功でコメント1件だけ消える（操作記録・監査は1件ずつ増える）');
 check(await toastText() === 'コメントを削除しました' && await articleCount() === 3, '結果不明の後の再送の成功：トーストと一覧の更新');
 // 別のコメントは新しい operationId
 await openDel(cC);
 await page.route(DELGLOB, route => route.abort('failed'));
 await dSubmit(); await dWaitErr('通信に失敗'); const opC = dlast().operationId, cidC = dlast().commentId; ddropped(); await page.unroute(DELGLOB);
 check(opC !== op500D && cidC === cC, '別のコメントの削除は新しい operationId');
 // already：他の管理者が先に削除した
 await closeDel('cancel'); await openDel(cC);
 sql.prepare('DELETE FROM EventComments WHERE Id = ?').run(cC);
 const gAlready = JSON.stringify([dOps(e8.E).length, dAudits(e8.E).length]);
 await clearToast();
 { const n = detailGets; await dSubmit(); await dClosed(); await refetched(n); }
 check(dlast().operationId === opC && dlast().commentId === cC && await toastText() === '既に削除されています' && JSON.stringify([dOps(e8.E).length, dAudits(e8.E).length]) === gAlready && sameSet([cD, cE]), 'already（他の管理者が先に削除）：「既に削除されています」。何も記録せず、他のコメントは残る');
 check(await articleCount() === 2 && await delBtn(cC).count() === 0, 'already の後も一覧を取り直し、削除済みのコメントを表示しない');
 lap('7-2 結果不明・alreadyまで');
 // 401：モーダルを閉じてログインへ。サーバーのセッションは有効なので再読込で戻る。
 await openDel(cE); await clearToast();
 await stubD(401, { error: 'x' }); await dSubmit(); await page.waitForSelector('#login-form'); ddropped(); await page.unroute(DELGLOB); forget(/\/comment-deletions$/);
 check(await dlg.evaluate(d => !d.open) && await toastText() === '' && sameSet([cD, cE]), '401：モーダルを閉じてログインへ戻し、成功を表示しない（DB不変）');
 await rbudget(); await page.reload(); await page.waitForSelector('.hero h1');
 lap('7-2完了');

 // ---- 7-3 全体管理者：編集modeでも削除できる ----
 dropAdmin(e8.E, ME); asAdmin();
 await ropen(e8.E, T8);
 await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel'); await page.locator('[data-event-tab="roster"]').click();
 check(await delBtns.count() === 2 && await delBtn(cD).isEnabled(), '全体管理者（編集mode）：残りのコメントに「削除」ボタン');
 await openDel(cD);
 { const n = detailGets; await dSubmit(); await dClosed(); await refetched(n); }
 check(dlast().commentId === cD && sameSet([cE]) && dCmts(eO.E).includes(cX) && dOps(e8.E).at(-1).CommentId === cD && dOps(e8.E).at(-1).ActorId === ME && await toastText() === 'コメントを削除しました', '全体管理者（編集mode）：削除でき、他のコメント・他のイベントのコメントは残る');
 check(await delBtns.count() === 1 && await page.locator('#release-panel').count() === 1, '削除後も編集modeのまま、一覧は1件');
 asNormal();
 lap('7-3完了');

 // ---- 7-3b 本人によるコメント削除（WP17 PR⑦）。POST /api/ui/events/{id}/my-comment-deletions。一般利用者の本人は自分のコメントだけ削除できる ----
 const OWN = /\/api\/ui\/events\/[^/]+\/my-comment-deletions$/, obodies = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && OWN.test(u.pathname)) { obodies.push(JSON.parse(r.postData())); dstamps.push(Date.now()); } });
 const cF = seedComment(e8.E, OTHER, SEEN + 'F本文', '2031-01-01T00:30:00.000Z');
 await rload(T8);
 await page.waitForFunction(() => document.querySelectorAll('#event-comments article.comment').length === 2, null, { timeout: 15000 }).catch(() => {});
 const art3b = await articleCount();
 check(art3b === 2 && await delBtns.count() === 1 && await delBtn(cE).count() === 1 && await delBtn(cF).count() === 0, '本人削除：一般利用者には自分のコメント（cE）だけに「削除」ボタン。他人のコメントには出さない（コメント件数=' + art3b + '）');
 const gOwn = dguard(e8.E);
 await dbudget(); const rOwnForeign = await apiPost('/api/ui/events/' + e8.E + '/my-comment-deletions', { operationId: crypto.randomUUID(), commentId: cF }); dstamps.push(Date.now());
 check(rOwnForeign.status() === 200 && (await rOwnForeign.json()).status === 'already' && dguard(e8.E) === gOwn && sameSet([cE, cF]), '本人削除の直接API：他人のコメントは200 alreadyで消えず、何も書かない');
 const n3b = detailGets; const o0 = obodies.length;
 await openDel(cE);
 await dSubmit(); await dClosed(); await refetched(n3b);
 const ob = obodies[obodies.length - 1];
 check(obodies.length === o0 + 1 && Object.keys(ob).sort().join() === 'commentId,operationId' && ob.commentId === cE && GUID.test(ob.operationId), '本人削除：本文は operationId と commentId だけで、本人用のAPI（my-comment-deletions）へ送る');
 check(sameSet([cF]) && dCmts(eO.E).includes(cX) && await toastText() === 'コメントを削除しました', '本人削除：自分のコメントだけが消え、他人・他イベントのコメントは残る。成功のトースト');
 const oOps = rows("SELECT Id, Kind, ActorId, CommentId, length(RequestHash) AS HashLength FROM CommentOperations WHERE EventId = ? AND Id LIKE 'cmo:%'", e8.E);
 const oAud = rows("SELECT Action, ActorId, Detail FROM Audits WHERE EntityId = ? AND Action = 'CommentOwnDeleted'", e8.E);
 check(oOps.length === 1 && oOps[0].Kind === 'Delete' && oOps[0].ActorId === ME && oOps[0].CommentId === cE && oOps[0].HashLength === 64, '本人削除：操作記録は cmo:・Kind=Delete・操作者・CommentId・64桁のハッシュ');
 check(oAud.length === 1 && oAud[0].ActorId === ME && oAud[0].Detail === '本人によるコメント1件の削除' && !JSON.stringify(oAud).includes(SEEN) && !JSON.stringify(oAud).includes(meRow.DisplayName), '本人削除：監査 CommentOwnDeleted は1件（Detailは固定語彙だけ。本文・名前なし）');
 check(await articleCount() === 1 && await delBtns.count() === 0, '本人削除：一覧を取り直し、自分のコメントが消えて他人のコメントだけが残る（削除ボタンなし）');
 lap('7-3b完了');

 // ---- 7-4 秘匿・端末ストレージ ----
 const posted7 = JSON.stringify(dbodies) + '\n' + allRequests.filter(r => / \/api\/ui\/events\/[^/]+\/(my-)?comment-deletions/.test(r)).join('\n');
 check(dbodies.length >= 4 && !secret.some(x => posted7.includes(x)) && !posted7.includes(SEEN), '削除の通信（送信本文・URL）に名前・メール・コメント本文を含めない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '削除：localStorage／sessionStorage（タブ選択以外）は使わない');
 check(!logs.some(l => /comment-deletions|commentId|operationId/.test(l)), 'consoleへ削除の内容を出さない');
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/comment-deletions', { data: {} })).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/my-comment-deletions', { data: {} })).status()), 'demoにコメント削除API（管理者・本人）は存在しない');


 // コメントが多いイベント（規模検査で、200件で画面高さ約2万px・2000件で約20万pxになると分かった）。新しい順に50件だけ描画し、押すと50件ずつ足す。
 {
  const T10 = NAME + '１０', eP = await mkEntry(T10), PAGE = 50, TOTAL = 120;
  const ids = [];
  for (let i = 0; i < TOTAL; i++) ids.push(seedComment(eP.E, i % 2 ? OTHER : ME, 'paging-comment-' + String(i).padStart(3, '0'), '2031-02-01T00:' + String(Math.floor(i / 60)).padStart(2, '0') + ':' + String(i % 60).padStart(2, '0') + '.000Z'));
  makeAdmin(eP.E, ME); await rbudget(14); await open(eP.E, T10);
  check(await articleCount() === PAGE, 'コメントが' + TOTAL + '件あっても、最初は新しい' + PAGE + '件だけを描画する');
  check(await page.locator('#event-comments article.comment').first().textContent().then(t => t.includes('paging-comment-119')) && !(await page.locator('#event-comments').textContent()).includes('paging-comment-069') && (await page.locator('#event-comments').textContent()).includes('paging-comment-070'), '表示は新しい順で、' + PAGE + '件目（070）まで・それより古い（069）はまだ出さない');
  check((await page.locator('#comments-more-note').textContent()).includes('全' + TOTAL + '件') && await page.locator('#comments-more').count() === 1, '全件数と「さらに' + PAGE + '件を表示」を出す');
  await page.locator('#comments-more').click();
  check(await articleCount() === PAGE * 2 && (await page.locator('#comments-more-note').textContent()).includes(PAGE * 2 + '件を表示') && (await page.locator('#event-comments').textContent()).includes('paging-comment-020'), '押すと、さらに' + PAGE + '件が古い方へ足される');
  await page.locator('#comments-more').click();
  check(await articleCount() === TOTAL && await page.locator('#comments-more').count() === 0 && await page.locator('#comments-more-note').count() === 0, '全件を出すと、ボタンと件数の案内は消える');
  check(await delBtns.count() === TOTAL, '後から足したコメントにも削除の操作が付く');
  await page.locator('#comment-only').focus(); await sleep(9500); // 7.5秒ごとの再取得を1回またぐ
  check(await articleCount() === TOTAL && await page.evaluate(() => document.activeElement?.id) === 'comment-only', '定期の再取得で描き直しても、「さらに表示」の件数とキーボードの位置を保つ');
  check(await page.evaluate(() => document.getElementById('dialog').getAttribute('aria-labelledby') === 'dialog-title'), '読み上げ：ダイアログに名前（見出し）を付ける');
  // 公開の設問回答（本文公開の設問に、回答の種類が60件ある）。1設問は20件ずつ、表は50行ずつ足す。
  const QN = 60, insUser = sql.prepare("INSERT INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,1,0,0,?,?,?,?,1,'s','c',0,0,0,0)");
  sql.prepare("INSERT INTO EventQuestions (Id, EventId, Text, Type, Required, Disabled, Public, PublicText, SortOrder, DeletedAt) VALUES (?,?,?,'Text',0,0,1,1,0,NULL)").run('paging-q', eP.E, '回答が多い設問');
  for (let i = 0; i < QN; i++) { const u = 'paging-u' + String(i).padStart(2, '0'); insUser.run(u, '合成回答者' + i, u, u.toUpperCase(), u + '@example.invalid', (u + '@example.invalid').toUpperCase()); sql.prepare("INSERT INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES ('paging-q', ?, ?, '2031-01-01T00:00:00Z')").run(u, '答え' + String(i).padStart(2, '0')); }
  await rbudget(14); await page.goto(base + '/#/'); await open(eP.E, T10); // 同じhashへのgotoは再描画しないため、一覧を挟む
  const chartRows = () => page.locator('.public-question-results .text-chart-row').count(), tableRows = () => page.locator('.public-question-results .answer-summary-table tbody tr').count();
  check(await chartRows() === 20 && await tableRows() === 50, '公開の回答が' + QN + '種類あっても、最初は設問ごとに20件・表は50行だけ描画する');
  check((await page.locator('[data-answer-more="q0"]').count()) === 1 && (await page.locator('[data-answer-more="table"]').count()) === 1 && (await page.locator('.public-question-results').textContent()).includes('全' + QN + '件のうち20件'), '回答の種類の全件数と、設問ごと・表の「さらに表示」を出す');
  await page.locator('[data-answer-more="q0"]').click(); await page.locator('[data-answer-more="q0"]').click();
  check(await chartRows() === QN && await page.locator('[data-answer-more="q0"]').count() === 0, '押すと20件ずつ足され、全件でボタンは消える');
  await page.locator('[data-answer-more="table"]').click();
  check(await tableRows() === QN && await page.locator('[data-answer-more="table"]').count() === 0 && await page.locator('.answer-summary-table').isVisible(), '表も50行ずつ足され、折りたたまず全行を出せる');
  await page.locator('.public-question-results [data-answer-group="0:59"]').focus(); check(await page.locator('#public-answer-respondents').count() === 1 && (await page.locator('#public-answer-respondents').textContent()).includes('合成回答者'), '後から足した回答の棒でも回答者を開ける');
  await rbudget(14); await page.goto(base + '/#/'); await open(eP.E, T10); await page.locator('#comments-more').click(); await page.locator('#comments-more').click();
  await openDel(ids[0]); check(true, '最後に足した最古のコメントの削除確認も開ける'); await closeDel('cancel');
  check(await articleCount() === TOTAL && dCmts(eP.E).length === TOTAL, '確認を閉じても、コメントは削除されない');
 }

 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0');
 lap('完了');
 console.log('  （削除の要求 ' + dbodies.length + '・書込み要求 ' + ipStamps.length + '）');
}

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
