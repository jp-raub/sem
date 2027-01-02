'use strict';
// タイムテーブルの「代理で操作」モード（T28 PR28-1〜3：入口・対象者の選択・現状／空き枠の代理登録・対象者の枠の即時の代理解除／回答の更新）の実ブラウザー検査。
// SEM_FOCUSED_PROXY_TIMETABLE=1 で product-authentication-browser.cjs から呼ぶ。実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実volume・実メール・実Pushは使わない。
// 検索・現状読取・登録（POST /proxy/registrations）・解除（既存 POST /releases）・回答の更新（POST /proxy/answers）は実サーバー・合成DBへ本当に送って結果（枠・通知・監査）を確かめる。
// 各エラー・形式違いの200・404は page.route で応答を差し替える。役割（全体管理者／担当管理者／一般）は合成DBへ node:sqlite だけで直接作る。
// 通知は合成DBのoutbox行の有無だけを見る。実機・実メール・実Push・公開環境・人の受入はここでは確認しない（docs/ui/PROXY-TIMETABLE-CONNECTION.ja.md に記す）。
// 注意：このファイルはCIでだけ動かす検査として書いた。作成時点では一度も実行していない（作成した環境ではブラウザー検査を動かせない）。
const crypto = require('node:crypto');
const NAME = '合成タイムテーブル代理センチネル';
const ME = 'synthetic-user';
const REASON = '合成の代理理由センチネル<b>x</b>';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const MODE = '#proxy-mode', BAR = '#proxy-bar';

async function body({ page, context, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('代理で操作（タイムテーブル）: 役割別の入口・OFFの不変・読取回数・検索と対象者の選択・空き枠の代理登録・対象者の枠の即時の代理解除・対象者の切替・本人の登録の無効化と復元・回答の更新・各エラー・404・編集モード・自動再取得・幅・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const logs = []; page.on('console', m => logs.push(m.text()));
 await page.addInitScript(() => { window.__pxXss = 0; });

 // ---- 記録 ----
 const rec = { list: [], search: [], subject: [], reg: [], rel: [], ans: [], own: [] };
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base || r.method() !== 'POST') return;
  const e = { url: r.url(), body: r.postData() || '', at: Date.now() };
  if (/\/proxy\/subjects\/list$/.test(u.pathname)) rec.list.push(e);
  else if (/\/proxy\/subjects\/search$/.test(u.pathname)) rec.search.push(e);
  else if (/\/proxy\/subject$/.test(u.pathname)) rec.subject.push(e);
  else if (/\/proxy\/registrations$/.test(u.pathname)) rec.reg.push(e);
  else if (/\/proxy\/answers$/.test(u.pathname)) rec.ans.push(e);
  else if (/\/releases$/.test(u.pathname)) rec.rel.push(e);
  else if (/\/(registration|spectator|answers|comments)$/.test(u.pathname)) rec.own.push(e);
 });
 const reset = () => { for (const k of Object.keys(rec)) rec[k].length = 0; };
 const proxyCalls = () => rec.search.length + rec.subject.length + rec.reg.length + rec.rel.length + rec.ans.length;
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 const sbudget = async () => { for (;;) { const t = Date.now(); if (rec.subject.filter(x => t - x.at < 61000).length < 18) return; await sleep(1500); } };
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 応答の差し替え。キューの先頭から1回ずつ消費し、空なら実サーバーへ通す ----
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 const searchPlan = [], subjectPlan = [];
 const handler = plan => async route => { const a = plan.shift(); if (a === 'abort') return route.abort('failed'); if (typeof a === 'function') return a(route); if (a && a !== 'pass') return answer(route, a); return route.fallback(); };
 await page.route('**/api/ui/events/*/proxy/subjects/search', handler(searchPlan));
 await page.route(u => /\/proxy\/subject$/.test(u.pathname), handler(subjectPlan));

 // ---- 合成データ ----
 const mkEvent = async (title, songs, withQuestions, pair = false) => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, ...(pair ? [{ name: 'Cho', category: 'Sing' }] : [])] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: pair ? [D['Vo'], D['Cho']] : [D['Vo']] });
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: Array.from({ length: songs }, (_, i) => song('k' + i, String.fromCharCode(65 + i))), deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  let Q = {};
  if (withQuestions) {
   const qe = await apiGet('/api/ui/events/' + E + '/questions/editor');
   const qs = [{ text: '参加できますか', type: 'YesNo' }, { text: '見学を希望しますか', type: 'YesNo' }, { text: '一言', type: 'Text' }];
   const q = await apiPost('/api/ui/events/' + E + '/questions', { operationId: crypto.randomUUID(), expectedVersion: qe.questionVersion, questions: qs.map(x => ({ id: null, text: x.text, type: x.type, required: false, disabled: false, public: true, publicText: false })), deleted: [] });
   if (q.status() !== 200) throw Error('設問の用意に失敗 ' + q.status());
   Q = Object.fromEntries((await q.json()).questions.map(x => [x.text, x.id]));
  }
  // 作成直後のイベントは非表示フェーズで一般には404になるため、受付フェーズを有効にする。
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return { E, Q };
 };
 const me = get('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const addUser = (id, name) => { const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID() }; const keys = Object.keys(row); sql.prepare('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')').run(...keys.map(k => row[k])); };
 const asGlobal = () => { run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const asEventAdmin = E => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E, ME, '2031-01-01T00:00:00.000Z'); };
 const asGeneral = () => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const countOf = (q, ...a) => get(q, ...a).c;
 const assignedTo = (E, u) => countOf('SELECT COUNT(*) AS c FROM SongParts WHERE EventId = ? AND AssignedUserId = ?', E, u);
 const auditN = a => countOf('SELECT COUNT(*) AS c FROM Audits WHERE Action = ?', a);
 const notifyN = k => countOf('SELECT COUNT(*) AS c FROM BusinessNotifications WHERE Kind = ?', k);
 const dbAnswer = (qid, user) => get('SELECT Value FROM EventQuestionAnswers WHERE QuestionId = ? AND UserId = ?', qid, user);

 // ---- 画面操作 ----
 const open = async E => { await rbudget(); if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300); };
 const text = sel => page.locator(sel).first().evaluate(e => e.textContent.replace(/\s+/g, ' ').trim());
 const enter = async () => { await page.locator(MODE).click(); await page.waitForSelector(BAR); };
 const leave = async () => { await page.locator(MODE).click(); await page.waitForFunction(() => !document.querySelector('#proxy-bar')); };
 const cell = id => page.locator('[data-pm-slot="' + id + '"]');
 const search = async q => { await page.locator('#pm-query').fill(q); await page.locator('#pm-search').click(); };
 const cands = () => page.locator('#pm-candidates button').evaluateAll(bs => bs.map(b => b.textContent));
 const settledSubject = () => page.waitForFunction(() => document.querySelector('#pm-subject-name') && !document.querySelector('#pm-subject-status'));
 const selectCand = async id => { await sbudget(); await page.locator('[data-pm-user="' + id + '"]').click(); await settledSubject(); };
 const toastText = () => page.locator('#toast').evaluate(e => e.style.display === 'none' ? '' : e.textContent).catch(() => '');
 const idle = () => page.waitForFunction(() => { const s = document.querySelector('#modal-submit'); return s && !s.disabled && document.querySelector('#modal-form')?.getAttribute('aria-busy') !== 'true'; });
 const dialogClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open);
 const sendDialog = async reason => { await page.locator('#proxy-reason').fill(reason); await page.locator('#modal-submit').click(); };
 const snapshot = () => page.evaluate(() => ({ table: document.querySelector('.event-layout table.board').outerHTML, entry: document.querySelector('#entry-panel').outerHTML, side: document.querySelector('.side.entry-under').outerHTML, toolbar: [...document.querySelector('.event-layout > div > section.panel .toolbar').children].map(e => e.tagName + (e.id ? '#' + e.id : '')).join('|'), panel: [...document.querySelector('.event-layout > div > section.panel').children].filter(e => e.id !== 'auto-refresh-bar').map(e => e.tagName + (e.id ? '#' + e.id : '')).join('|') }));

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const { E: E2 } = await mkEvent(NAME + '（担当外）', 1, false);
 const { E: E3 } = await mkEvent(NAME + '（兼務）', 1, false, true); // 同じ曲に声が2枠
 const { E, Q } = await mkEvent(NAME, 4, true);
 addUser('pt-aaaa', '代理テスト山田'); addUser('pt-bbbb', '代理テスト佐藤'); addUser('pt-cccc', '代理テスト<b>鈴木</b><img src=x onerror="window.__pxXss++">');
 const detail = await apiGet('/api/ui/events/' + E);
 const slotOf = t => { const row = detail.timetable.rows.find(r => r.kind === 'Song' && r.title === t); return detail.slots.find(s => s.songId === row.songId).id; };
 const sA = slotOf('A'), sB = slotOf('B'), sC = slotOf('C'), sD = slotOf('D');
 asGlobal(); reset();
 lap('準備');

 // ---- 1 役割別の入口：一般・担当外にはボタンもバーも無く、代理のAPIも呼ばない ----
 asGeneral(); await open(E);
 check(await page.locator(MODE + ',' + BAR + ',[data-pm-slot]').count() === 0 && await page.locator('table.board .cell.empty[data-slot]').count() === 4, '一般の利用者：入口「代理で操作」もバーも無く、空き枠は本人の選択（＋ 選択）のまま');
 asEventAdmin(E); await open(E2);
 check(await page.locator(MODE + ',' + BAR).count() === 0, '担当管理者でも担当外のイベントには入口が無い');
 await open(E);
 check(proxyCalls() === 0, '一般・担当外では代理のAPIを一度も呼ばない');
 check(await page.locator(MODE).count() === 1 && await text(MODE) === '代理で操作' && await page.locator(MODE).getAttribute('aria-pressed') === 'false' && await page.locator(BAR).count() === 0, '担当管理者：入口は「代理で操作」（既定OFF）で、バーは無い');
 asGlobal(); await open(E);
 check(await page.locator(MODE).count() === 1 && await page.locator(BAR).count() === 0 && proxyCalls() === 0, '全体管理者：入口がある。開いただけでは代理のAPIを呼ばない');
 lap('役割');

 // ---- 2 OFFの不変・ONにしただけでは読まない・本人の登録の無効化と復元 ----
 await page.locator('table.board .cell.empty[data-slot="' + sC + '"]').click(); // 本人の選択（未送信）
 const off0 = await snapshot();
 check(off0.toolbar === 'H2|BUTTON#proxy-mode' && /selected/.test(off0.table) && !/proxy-bar/.test(off0.panel), 'OFF：見出し行は「タイムテーブル」と入口だけ。表に本人の選択が出る');
 check(await page.locator('[data-ops-tab="proxy"], [data-ops-pane="proxy"]').count() === 0 && await page.evaluate(() => ![...document.querySelectorAll('.event-tabs button')].some(b => b.textContent.trim() === '代理登録')), '運営タブ「代理登録」は管理者にも無い（T28 PR28-4で廃止。代理の操作は「代理で操作」から）');
 check(await page.locator('#detail-scope').textContent().then(t => t.includes('管理者による代理登録') && t.includes('「代理で操作」から')) && await page.locator('#entry-scope').textContent().then(t => t.includes('代理登録は接続済み') && t.includes('「代理で操作」から')), '案内文は「タイムテーブルの『代理で操作』から」を示す（既存の部分文字列も保つ）');
 await enter();
 check(proxyCalls() === 0, 'ONにしただけでは検索・現状読取を呼ばない');
 const on = await page.evaluate(() => { const bar = document.querySelector('#proxy-bar'), p = bar.closest('section.panel'); return { inPanel: !!p && p.querySelector('h2').textContent === 'タイムテーブル', beforeTable: !!(bar.compareDocumentPosition(p.querySelector('table.board')) & Node.DOCUMENT_POSITION_FOLLOWING), pressed: document.querySelector('#proxy-mode').getAttribute('aria-pressed'), label: document.querySelector('#proxy-mode').textContent, submit: [...document.querySelectorAll('#entry-panel .entry-actions button')].every(b => b.disabled), note: document.querySelector('#proxy-own-note')?.textContent || '', chips: document.querySelectorAll('#selection-list .chip').length, free: [...document.querySelectorAll('table.board [data-pm-slot]')].filter(b => /代理で選択/.test(b.textContent)).length, freeEnabled: [...document.querySelectorAll('table.board [data-pm-slot]')].filter(b => /代理で選択/.test(b.textContent) && !b.disabled).length, answers: [...document.querySelectorAll('#entry-panel [data-answer], #comment-input')].every(e => e.disabled) }; });
 check(on.inPanel && on.beforeTable && on.pressed === 'true' && on.label === '代理操作を終了', 'ON：バーはタイムテーブルの区画内・表の上。入口は「終了」に変わる');
 check(on.submit && /自分の登録はできません/.test(on.note) && on.answers && on.chips === 1, 'ON：本人の登録（送信・設問・コメント）は無効で理由を示す。本人の未送信の選択は消さない');
 check(on.free === 4 && on.freeEnabled === 0 && /対象の参加者を選ぶと/.test(await text('#pm-subject-empty')), '対象者を選ぶまで、空き枠の代理選択は無効');
 await page.waitForTimeout(500);
 check(proxyCalls() === 0 && rec.own.length === 0, 'ON中も対象者を選ぶまでは何も送らない');
 await leave();
 const off1 = await snapshot();
 check(off1.table === off0.table && off1.entry === off0.entry && off1.side === off0.side && off1.toolbar === off0.toolbar && off1.panel === off0.panel, 'ONにして終えると、表・本人の登録欄・見出し行・区画の並びがOFFのときと完全に同じ（本人の選択も元に戻る）');
 await page.locator('table.board .cell.empty[data-slot="' + sC + '"]').click(); // 本人の選択を戻す
 check(await page.locator('#selection-list .chip').count() === 0, '（後始末）本人の選択を外した');
 lap('OFFの不変');

 // ---- 3 検索と対象者の選択（実サーバー） ----
 await enter();
 // 入力が空のときは利用者の一覧から選べる（開いた直後に1回だけ一覧を読む）。入力に合わせて自動で絞り込む（ボタンを押さない）。
 await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button[data-pm-user]').length > 0);
 check(rec.list.length === 1 && JSON.parse(rec.list[0].body).offset === 0 && rec.search.length === 0 && /参加者の一覧です/.test(await text('#pm-search-status')), '入力が空：開いた直後に一覧を1回だけ読み、候補から選べる（検索は呼ばない）');
 await page.locator('#pm-query').pressSequentially('代理テスト', { delay: 30 });
 await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button[data-pm-user]').length === 3);
 check(rec.search.length === 1 && JSON.parse(rec.search[0].body).query === '代理テスト', 'インクリメンタルサーチ：入力が止まると自動で絞り込む（打鍵ごとには送らず、検索ボタン不要）');
 await page.locator('#pm-query').fill(''); await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button[data-pm-user]').length > 3);
 check(rec.list.length === 2, '入力を消すと一覧に戻る');
 reset();
 await search('a');
 check(rec.search.length === 0 && /2〜50文字/.test(await text('#pm-search-status')), '2文字未満は送らない');
 await search('代理テスト'); await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button').length === 3);
 check(rec.search.length === 1 && JSON.parse(rec.search[0].body).query === '代理テスト' && !rec.search[0].url.includes('pt-'), '検索は1回だけ。語はPOST本文だけ');
 check(await page.locator('#pm-candidates b, #pm-candidates img').count() === 0 && (await cands()).some(t => t.includes('<b>鈴木</b>')) && await page.evaluate(() => window.__pxXss) === 0, '候補の表示名は文字として表示する（HTMLにならない）');
 await selectCand('pt-aaaa');
 check(rec.subject.length === 1 && JSON.parse(rec.subject[0].body).userId === 'pt-aaaa' && !rec.subject[0].url.includes('pt-aaaa'), '候補を選ぶと現状読取は1回だけ。対象者のIDはPOST本文だけ');
 check(/代理テスト山田 さん：未参加/.test(await text('#pm-subject-name')) && await page.locator('#pm-register').isDisabled() && /選んだ空き枠：0/.test(await text('#pm-picked')), '現状（未参加）を表示し、枠を選ぶまで「選んだ枠を代理で登録」は押せない');
 lap('検索');

 // ---- 4 空き枠の代理選択→確認ダイアログ→代理登録（実サーバー） ----
 const before = { a: assignedTo(E, 'pt-aaaa'), audit: auditN('SongPartRegisteredByProxy'), notify: notifyN('Register') };
 await cell(sA).click(); await cell(sB).click();
 check(/選んだ空き枠：2/.test(await text('#pm-picked')) && await cell(sA).getAttribute('aria-pressed') === 'true' && await page.locator('#selection-list .chip').count() === 0 && await page.locator('#pm-register').isEnabled(), '空き枠を押すと代理の選択になる（本人の選択には入らない）');
 await page.locator('#pm-register').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="register"]');
 check(await page.locator('#proxy-pick-list input:checked').count() === 2 && /本人へメールとイベント画面で通知されます（省略できません）/.test(await text('#proxy-notify-note')), '確認ダイアログは選んだ2枠を選択済みで開き、本人へ通知される旨を示す');
 await page.locator('#modal-submit').click();
 check(rec.reg.length === 0 && /理由を入力してください/.test(await text('#modal-error')), '理由が空なら送らない');
 await sendDialog(REASON); await dialogClosed(); const toast4 = await toastText();
 const rb = JSON.parse(rec.reg[0].body);
 check(rec.reg.length === 1 && Object.keys(rb).sort().join(',') === 'operationId,phaseId,reason,slotIds,subjectId' && GUID.test(rb.operationId) && rb.subjectId === 'pt-aaaa' && rb.slotIds.length === 2 && rb.slotIds.includes(sA) && rb.slotIds.includes(sB) && rb.reason === REASON && !rec.reg[0].url.includes('pt-aaaa'), '登録の要求は5項目だけ（通知を省く項目なし）。対象者の枠だけが入り、対象者はPOST本文だけ');
 check(rec.own.length === 0, '本人の登録のAPIは呼ばない');
 check(assignedTo(E, 'pt-aaaa') === before.a + 2 && auditN('SongPartRegisteredByProxy') === before.audit + 2 && notifyN('Register') === before.notify + 1, '実サーバーで2枠が登録され、本人宛の通知は1通・監査は枠ごと');
 await page.waitForFunction(id => document.querySelector('[data-pm-slot="' + id + '"]')?.textContent.includes('✕'), sA);
 check(/代理で登録しました/.test(toast4) && /代理テスト山田 ✕/.test(await text('[data-pm-slot="' + sA + '"]')) && /選んだ空き枠：0/.test(await text('#pm-picked')), '成功は応答を確認してから表示。登録した枠は「名前 ✕」になり、選択は空に戻る');
 check(!(await page.evaluate(r => document.body.innerText.includes(r) || JSON.stringify({ ...localStorage, ...sessionStorage }).includes(r), REASON)), '理由は閉じた後に画面・端末ストレージへ残らない');
 lap('代理登録');

 // ---- 5 対象者の枠の即時の代理解除（実サーバー。編集モードの保存を待たない） ----
 const rel0 = { a: assignedTo(E, 'pt-aaaa'), audit: auditN('SongPartReleasedByAdmin') };
 await cell(sA).click(); await page.waitForSelector('#dialog[open][data-proxy-edit="release"]');
 check(/の登録を削除します。本人へ解除のメールが送られ/.test(await text('#proxy-notify-note')) && await page.locator('#release-panel').count() === 0, '解除の確認ダイアログ：本人へ通知される旨を示す。編集モードではない');
 await page.locator('#modal-submit').click();
 check(rec.rel.length === 0 && /理由を入力してください/.test(await text('#modal-error')), '理由が空なら送らない');
 await sendDialog(REASON); await dialogClosed(); const toast5 = await toastText();
 const lb = JSON.parse(rec.rel[0].body);
 check(rec.rel.length === 1 && lb.batches.length === 1 && lb.batches[0].reason === REASON && Object.keys(lb.batches[0].slots).join(',') === sA && lb.batches[0].slots[sA] === 'pt-aaaa' && lb.batches[0].spectators.length === 0, '解除は既存の /releases へ。枠1つ・対象者・理由が入る');
 check(assignedTo(E, 'pt-aaaa') === rel0.a - 1, '実サーバーで枠が解除される（編集モードの保存を待たない）');
 await page.waitForFunction(id => /代理で選択/.test(document.querySelector('[data-pm-slot="' + id + '"]')?.textContent || ''), sA);
 check(/登録を削除しました/.test(toast5), '解除の成功は応答を確認してから表示する');
 lap('代理解除');

 // ---- 5b 兼務の例外（QRQ19）：サーバーが断ったあとだけチェック欄が出て、チェックして送ると登録できる ----
 await open(E3); reset(); await enter(); await search('代理テスト'); await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button').length === 3);
 await selectCand('pt-cccc');
 const pairSlots = (await apiGet('/api/ui/events/' + E3)).slots.map(s => s.id), ex0 = auditN('SongPartRegisteredByProxy');
 for (const id of pairSlots) await cell(id).click();
 await page.locator('#pm-register').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="register"]');
 check(pairSlots.length === 2 && await page.locator('#proxy-part-exception').count() === 0, '兼務の例外：最初の確認ダイアログにはチェック欄が無い');
 await sendDialog(REASON); await page.waitForSelector('#proxy-part-exception');
 check(!('partException' in JSON.parse(rec.reg[0].body)) && /登録は実行していません/.test(await text('#modal-error')) && assignedTo(E3, 'pt-cccc') === 0 && !(await page.locator('#proxy-part-exception').isChecked()) && await page.locator('#proxy-reason').inputValue() === REASON && await page.locator('#proxy-pick-list input:checked').count() === 2, '兼務の例外：同じ曲の声2つは断られ、何も登録しない。チェック欄が出て（初期はオフ）、理由と選択は残る');
 await page.locator('#proxy-part-exception').check(); await page.locator('#modal-submit').click(); await dialogClosed();
 const ex1 = JSON.parse(rec.reg[1].body);
 check(rec.reg.length === 2 && ex1.partException === true && ex1.operationId !== JSON.parse(rec.reg[0].body).operationId && assignedTo(E3, 'pt-cccc') === 2 && auditN('SongPartRegisteredByProxy') === ex0 + 2, '兼務の例外：チェックして送ると、新しい操作番号で2枠とも登録される');
 lap('兼務の例外');

 // ---- 6 対象者の切替・本人の枠・回答の更新 ----
 const rr = await apiPost('/api/ui/events/' + E + '/proxy/registrations', { operationId: crypto.randomUUID(), subjectId: 'pt-bbbb', phaseId: detail.phaseId, reason: '合成の事前登録', slotIds: [sA] });
 if (rr.status() !== 200) throw Error('事前登録に失敗 ' + rr.status());
 const own = await apiPost('/api/ui/events/' + E + '/registration', { operationId: crypto.randomUUID(), phaseId: detail.phaseId, slotIds: [sC], answers: Object.fromEntries(Object.values(Q).map(id => [id, ''])) });
 if (own.status() !== 200) throw Error('本人の登録の用意に失敗 ' + own.status());
 await open(E); reset(); await enter();
 check(await cell(sC).isDisabled() && /mine/.test(await cell(sC).getAttribute('class')) && rec.subject.length === 0, '本人（操作者）の登録枠は押せない（対象にできない）');
 await sbudget(); await cell(sA).click(); await settledSubject();
 check(rec.subject.length === 1 && JSON.parse(rec.subject[0].body).userId === 'pt-bbbb' && /代理テスト佐藤 さん：演奏参加/.test(await text('#pm-subject-name')), '他の人の登録枠を押すと、その人が対象者になる（現状読取1回・IDはPOST本文だけ）');
 check(await page.locator('#pm-query').count() === 1, '検索欄は残る');
 // 回答の更新
 const aq = Q['参加できますか'], ab = { audit: auditN('EventAnswersUpdatedByProxy'), notify: notifyN('Answers') };
 await page.locator('#pm-answers-edit').click(); await page.waitForSelector('#pm-answers-form');
 check(await page.locator('#pm-answers-form fieldset').count() === 3 && await page.locator('#pm-register').isDisabled() && await cell(sA).isDisabled(), '下書き中：回答の欄は3設問。代理登録・削除は無効');
 await page.locator('#pm-answers-review').click();
 check(await page.locator('#dialog[open][data-proxy-edit="answers"]').count() === 0 && /変更がありません/.test(await text('#pm-answers-error')) && rec.ans.length === 0, '変更が無ければ確認へ進まず、送らない');
 await page.locator('#pm-ans-0-YES').check(); await page.locator('#pm-ans-2').fill('合成の一言');
 await page.locator('#pm-answers-review').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="answers"]');
 check(/変更前：未回答/.test(await text('#proxy-ans-diff')) && /変更後：YES/.test(await text('#proxy-ans-diff')) && /変更後：合成の一言/.test(await text('#proxy-ans-diff')), '確認ダイアログに変更前→変更後の差分を示す');
 await sendDialog(REASON); await dialogClosed(); const toast6 = await toastText();
 const ob = JSON.parse(rec.ans[0].body);
 check(rec.ans.length === 1 && Object.keys(ob).sort().join(',') === 'answers,operationId,phaseId,reason,subjectId' && ob.subjectId === 'pt-bbbb' && Object.keys(ob.answers).length === 2 && ob.answers[aq].value === 'YES', '回答の更新の要求は5項目だけ。変更した設問だけを送る');
 check(dbAnswer(aq, 'pt-bbbb')?.Value === 'YES' && auditN('EventAnswersUpdatedByProxy') === ab.audit + 1 && notifyN('Answers') === ab.notify + 1, '実サーバーで回答が更新され、本人宛の通知は1通・監査は1件');
 await page.waitForSelector('#pm-questions');
 check(/回答を更新しました。本人へ通知されます/.test(toast6) && await page.locator('#pm-answers-form').count() === 0 && /YES/.test(await text('#pm-questions')), '成功後は下書きを閉じ、現状を取り直す');
 // 下書き中の対象者の切替は破棄の確認
 await page.locator('#pm-answers-edit').click(); await page.waitForSelector('#pm-answers-form'); await page.locator('#pm-ans-1-NO').check();
 const subjN = rec.subject.length;
 await cell(sB).click();
 check(await page.locator('#pm-discard').count() === 1 && rec.subject.length === subjN, '下書きがあるとき他の人の枠を押すと、破棄の確認を出す（まだ読まない）');
 await page.locator('#pm-discard-no').click();
 check(await page.locator('#pm-discard').count() === 0 && await page.locator('#pm-answers-form').count() === 1 && await page.locator('#pm-ans-1-NO').isChecked(), '「このまま続ける」で下書きが残る');
 await sbudget(); await cell(sB).click(); await page.locator('#pm-discard-yes').click(); await settledSubject();
 check(rec.subject.length === subjN + 1 && /代理テスト山田 さん/.test(await text('#pm-subject-name')) && await page.locator('#pm-answers-form').count() === 0, '「破棄して切り替える」で対象者が切り替わり、下書きは消える');
 lap('切替・回答');

 // ---- 7 各エラー（応答の差し替え）：成功や「いない」に見せない ----
 await search('代理テスト'); await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button').length === 3);
 const failures = [
  { plan: { status: 500, body: { error: 'x' } }, re: /読み込めませんでした/, label: '500' },
  { plan: { status: 403, body: { error: 'x' } }, re: /権限を確認できませんでした/, label: '403' },
  { plan: { status: 429, body: { error: 'x' } }, re: /時間をおいて/, label: '429' },
  { plan: { status: 200, body: { userId: 'pt-bbbb' } }, re: /応答を確認できません/, label: '形式違いの200' },
  { plan: 'abort', re: /読み込めませんでした/, label: '通信失敗' },
 ];
 for (const f of failures) {
  subjectPlan.push(f.plan); await sbudget();
  await page.locator('[data-pm-user="pt-bbbb"]').click(); await page.waitForFunction(() => document.querySelector('#pm-subject-error'));
  check(await page.locator('#pm-subject-name').count() === 0 && f.re.test(await text('#pm-subject-error')) && await page.locator('#pm-register').count() === 0, '現状読取の失敗（' + f.label + '）は現状を出さず、登録・回答の操作も出さない');
 }
 searchPlan.push({ status: 429, body: { error: 'x' } });
 await search('代理テスト'); await page.waitForFunction(() => /時間をおいて/.test(document.querySelector('#pm-search-status').textContent));
 check(await page.locator('#pm-candidates button').count() === 0, '検索の429は候補を出さず、「該当なし」にもしない');
 lap('エラー');

 // ---- 8 他の人に枠を取られた選択は外して知らせる・自動再取得でモード・対象者・入力を保つ ----
 await search('代理テスト'); await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button').length === 3);
 await selectCand('pt-cccc');
 check(/代理テスト<b>鈴木<\/b>/.test(await text('#pm-subject-name')) && await page.locator('#pm-subject-name b').count() === 0, '対象者名も文字として表示する');
 await cell(sD).click();
 check(/選んだ空き枠：1/.test(await text('#pm-picked')), '空き枠を1つ選ぶ');
 const r2 = await apiPost('/api/ui/events/' + E + '/proxy/registrations', { operationId: crypto.randomUUID(), subjectId: 'pt-bbbb', phaseId: detail.phaseId, reason: '合成の先取り', slotIds: [sD] });
 if (r2.status() !== 200) throw Error('先取りの用意に失敗 ' + r2.status());
 const subjN2 = rec.subject.length;
 await page.waitForFunction(() => document.querySelector('#pm-notice'), null, { timeout: 40000 });
 check(/1枠は他の人に取られたか無くなったため、選択から外しました/.test(await text('#pm-notice')) && /選んだ空き枠：0/.test(await text('#pm-picked')), '自動再取得で枠が他の人に取られていたら、その選択だけを外して知らせる');
 check(await page.locator(MODE).getAttribute('aria-pressed') === 'true' && /代理テスト<b>鈴木<\/b>/.test(await text('#pm-subject-name')) && await page.locator('#pm-query').inputValue() === '代理テスト' && rec.subject.length === subjN2, '自動再取得で描き直しても、モード・対象者・検索語を保ち、対象者の現状は読み直さない');
 lap('自動再取得');

 // ---- 8b 観覧として代理申込み（QNT44=B。参加登録のない対象者・理由必須・本人へ通知） ----
 const spec0 = { aud: auditN('SpectatorRegisteredByProxy'), n: countOf('SELECT COUNT(*) AS c FROM EventSpectators WHERE EventId = ? AND UserId = ?', E, 'pt-cccc') };
 check(await page.locator('#pm-spectate').isEnabled(), '参加登録のない対象者には「観覧として代理で申込む」が使える');
 await page.locator('#pm-spectate').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="spectate"]');
 check(/観覧として申し込みます/.test(await text('#proxy-notify-note')) && await page.locator('#proxy-pick-list').count() === 0, '観覧の申込みの確認ダイアログ：本人へ通知される旨を示す');
 await page.locator('#modal-submit').click();
 check(/理由を入力してください/.test(await text('#modal-error')) && auditN('SpectatorRegisteredByProxy') === spec0.aud, '理由が空なら送らない');
 await sendDialog(REASON); await dialogClosed(); const toastSp = await toastText();
 check(/観覧として申し込みました/.test(toastSp), '観覧の申込みの成功は応答を確認してから表示する');
 check(auditN('SpectatorRegisteredByProxy') === spec0.aud + 1 && countOf('SELECT COUNT(*) AS c FROM EventSpectators WHERE EventId = ? AND UserId = ?', E, 'pt-cccc') === spec0.n + 1, '実サーバーで観覧者が1人増え、監査が1件増える');
 await page.waitForFunction(() => /観覧のみ/.test(document.querySelector('#pm-subject-name')?.textContent || ''), null, { timeout: 15000 });
 check(await page.locator('#pm-spectate').count() === 0, '申込み後は対象者の現状が観覧のみに更新され、申込みの操作は出ない');
 // 解除（既存 /releases の spectators。本人へ解除の通知）
 const rm0 = { aud: auditN('SpectatorRemoved') };
 await page.locator('#pm-spectate-release').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="release"]');
 check(/申込みを解除します。本人へ解除のメールが送られ/.test(await text('#proxy-notify-note')) && (await text('#proxy-notify-note')).includes('観覧の解除メールには、入力した理由は含まれません') && !(await text('#proxy-notify-note')).includes('入力した理由はそのメールに含まれます'), '観覧の解除の確認ダイアログ：本人へ通知される旨を示す');
 await sendDialog(REASON); await dialogClosed();
 check(/観覧の申込みを解除しました/.test(await toastText()) && auditN('SpectatorRemoved') === rm0.aud + 1 && countOf('SELECT COUNT(*) AS c FROM EventSpectators WHERE EventId = ? AND UserId = ?', E, 'pt-cccc') === spec0.n, '実サーバーで観覧者が元に戻り、解除の監査が1件増える');
 await page.waitForFunction(() => /未参加/.test(document.querySelector('#pm-subject-name')?.textContent || ''), null, { timeout: 15000 });
 lap('代理の観覧申込み');

 // ---- 9 幅・明暗 ----
 for (const w of [390, 1440]) for (const mode of ['light', 'dark']) {
  await page.setViewportSize({ width: w, height: 900 }); await page.emulateMedia({ colorScheme: mode }); await page.waitForTimeout(100);
  const m = await page.evaluate(() => { const bar = document.querySelector('#proxy-bar').getBoundingClientRect(); return { overflow: document.documentElement.scrollWidth > innerWidth + 1, inside: bar.left >= -1 && bar.right <= innerWidth + 1, small: [...document.querySelectorAll('#proxy-bar button, #proxy-mode')].filter(b => { const r = b.getBoundingClientRect(); return r.height < 24 || r.width < 24; }).length }; });
  check(!m.overflow && m.inside && m.small === 0, '幅' + w + '・' + mode + '：バーは横にはみ出さず、ボタンは押せる大きさ');
 }
 await page.setViewportSize({ width: 1280, height: 800 }); await page.emulateMedia({ colorScheme: 'light' });

 // ---- 10 編集モードでは入口もバーも無く、モードは終わる ----
 await page.locator('#edit-event').click(); await page.waitForSelector('.edit-bar');
 check(await page.locator(MODE + ',' + BAR + ',[data-pm-slot]').count() === 0, '編集モードでは入口もバーも出さない（ONのまま入ると、モードを終える）');
 await page.locator('#cancel-edit').click(); await page.waitForSelector(MODE);
 check(await text(MODE) === '代理で操作' && await page.locator(BAR).count() === 0, '編集モードを出ても、代理モードはOFFのまま');
 lap('編集モード');

 // ---- 11 404：モードを終えて通常表示へ戻す ----
 await enter(); await search('代理テスト'); await page.waitForFunction(() => document.querySelectorAll('#pm-candidates button').length === 3);
 subjectPlan.push({ status: 404, body: { error: 'x' } }); await sbudget();
 await page.locator('[data-pm-user="pt-aaaa"]').click();
 await page.waitForFunction(() => !document.querySelector('#proxy-bar') && !document.querySelector('#proxy-mode'));
 check(await page.locator('[data-pm-slot]').count() === 0 && await page.locator('table.board .cell.occupied[data-person]').count() === 4 && (await page.locator('table.board .cell.occupied[data-person]').allTextContents()).every(t => !/✕/.test(t)) && await page.locator('#proxy-own-note').count() === 0, '404：バーも入口も消え、表は通常表示（✕なし）へ戻り、本人の登録欄の無効表示も消える');

 // ---- 12 demoには入口もAPIも無い ----
 await page.goto(demoBase + '/#/events/managed'); await page.waitForSelector('.event-tabs, .hero', { timeout: 15000 }).catch(() => {});
 check(await page.locator(MODE + ',' + BAR).count() === 0, 'demo（固定mockの別ホスト）には入口がない');
 await page.goto(base + '/#/');

 check(errors.length === 0, 'ページ例外なし');
 check(!logs.some(l => /pt-aaaa|pt-bbbb|pt-cccc|example\.invalid|センチネル/.test(l)), 'コンソールに対象者のID・メール・理由を出さない');
 forget(/proxy|releases/);
 check(readLimits.filter(p => !/proxy|releases/.test(p)).length === 0, 'イベント系の読取に429は起きていない');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(代理で操作) ダイアログ=' + await page.locator('#dialog[open]').count().catch(() => '?') + ' / エラー=' + await pick('#modal-error') + ' / バー=' + await page.locator('#proxy-bar').count().catch(() => '?') + ' / 現状=' + await pick('#pm-subject'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
