'use strict';
// イベント詳細の自動再取得UI（WP18）の実ブラウザー検査。SEM_FOCUSED_EVENT_REFRESH=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id} ほか既存の読取）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。サーバー側は変更していない。
// 検査専用の状態操作（イベント・曲・設問・フェーズ・他の人の登録・コメントの用意）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 待ち方：間隔そのもの（5〜10秒）と非表示中の停止は実時間（自然なタイマー）で観測する。それ以外は、画面が表示へ戻ったとき（visibilitychange）に即時に1回取得する経路で「今すぐ1回」を起こし、固定待ちでなく状態（取得の完了・画面の変化）を待つ。
// 入力欄の「30秒操作がない」は Date.now を進めて表す（init script の __skew）。非表示は document.hidden／visibilityState を上書きして表す（__hidden）。
// 確認できること／できないことは docs/ui/EVENT-REFRESH-CONNECTION.ja.md に記す。
const NAME = '合成再取得センチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const WATCHER = 'synthetic-watcher';

async function run(args) {
 try { await body(args); } catch (e) {
  // 再実行で消える不安定さの形が分かるよう、失敗時の画面の状態（固定語だけ。利用者名・メールは含まれない合成データ）を出す。
  const { page } = args; const pick = async (sel, attr) => (await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)')).toString().slice(0, 200);
  const st = await page.evaluate(() => ({ hidden: window.__hidden, skew: window.__skew, notices: window.__notices, open: document.querySelector('#dialog')?.open, editing: window.SemEventView?.editing?.() })).catch(() => null);
  console.log('診断(自動再取得UI) 状態=' + JSON.stringify(st) + ' / 選択数=' + await page.locator('#selection-list .chip').count().catch(() => '?') + ' / ダイアログ見出し=' + await pick('#dialog-title') + ' / 古い表示の案内=' + await page.locator('#refresh-stale').count().catch(() => '?') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  throw e;
 }
}
async function body({ page, context, reference, base, check, database, errors, readLimits }) {
 const startedAt = Date.now(), waited = { read: 0, make: 0 }, lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒。流量待ち 読取' + Math.round(waited.read / 1000) + '・用意' + Math.round(waited.make / 1000) + '秒。読取累計 ' + readStamps.length + '回）');
 console.log('自動再取得UI: 間隔・非表示で停止／表示復帰で即時取得・入力と選択の保持・他の人の確保の通知・失敗時・編集mode（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_REFRESH_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（全要求・書込み・詳細の取得・画面のログ） ----
 const ipStamps = [], logs = [], allRequests = [], readStamps = [], mkStamps = [], regBodies = [];
 const detailAt = [], detailAtTab = new Map(); // ページ別の詳細の取得開始時刻
 const DETAIL = /^\/api\/ui\/events\/[^/]+$/;
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  allRequests.push(r.method() + ' ' + u.pathname + u.search + ' ' + (r.postData() || ''));
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); if (/\/registration$/.test(u.pathname)) regBodies.push(JSON.parse(r.postData())); }
  else if (r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now());
  if (r.method() === 'GET' && DETAIL.test(u.pathname)) { const pg = r.frame().page(); if (!detailAtTab.has(pg)) detailAtTab.set(pg, []); detailAtTab.get(pg).push(Date.now()); if (pg === page) detailAt.push(Date.now()); }
 });
 page.on('console', m => logs.push(m.text()));
 let detailGets = 0; // 詳細の取得の完了（page 分）。状態待ち用。
 page.on('response', r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'GET' && DETAIL.test(u.pathname) && r.status() === 200) detailGets++; });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const apiGet = async path => { readStamps.push(Date.now()); return (await context.request.get(base + path)).json(); };
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、画面を開く・即時取得を起こす前に直近61秒の読取が上限に近いときだけ待つ（自動再取得は1回で4件読む）。
 const rbudget = async (n = 16) => { for (;;) { const now = Date.now(); if (readStamps.filter(x => now - x < 61000).length + n <= 150) return; waited.read += 1500; await sleep(1500); } };

 // ---- 時計・可視状態の上書き（以降のページ読込みすべてへ入る） ----
 await context.addInitScript(() => {
  const real = Date.now.bind(Date); window.__skew = 0; window.__hidden = false; window.__notices = 0; Date.now = () => real() + window.__skew;
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => window.__hidden });
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => (window.__hidden ? 'hidden' : 'visible') });
  // 確認用ダイアログが「開いた回数」と見出し・本文を数える（同じ内容を繰り返し出さないことの観測）。
  window.__noticeLog = [];
  document.addEventListener('DOMContentLoaded', () => { const d = document.querySelector('#dialog'); if (!d) return; new MutationObserver(() => { if (d.open) { window.__notices++; window.__noticeLog.push(document.querySelector('#dialog-title')?.textContent + '｜' + document.querySelector('#dialog-body')?.textContent); } }).observe(d, { attributes: true, attributeFilter: ['open'] }); });
 });

 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const phaseSet = async (E, list, activeName) => {
  asAdmin();
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const custom = list.map((c, i) => { const ex = ed.phases.find(p => p.kind === 'Custom' && p.name === c.name); return { ...(ex ? { id: ex.id } : { key: 'p' + i }), name: c.name, maxPicks: c.maxPicks, activateAt: null, deactivateAt: null }; });
  const act = custom.find(c => c.name === activeName);
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: act.id ?? null, activePhaseKey: act.key ?? null, custom, deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status() + ' ' + await r.text());
 };
 const mkEntry = async (title, { songs = ['A', 'B', 'C'], parts = ['Vo', 'Gt'], questions = [], phases = [{ name: '受付', maxPicks: 3 }], capacity = null } = {}) => {
  for (;;) { const now = Date.now(); if (mkStamps.filter(t => now - t < 61000).length + 8 <= 48) break; waited.make += 1500; await sleep(1500); }
  mkStamps.push(...Array(8).fill(Date.now()));
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: parts.map(n => ({ name: n, category: n === 'Vo' ? 'Sing' : 'Play' })) });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: songs.map((s, i) => ({ key: 'k' + i, kind: 'Song', title: s, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: parts.map(n => D[n]) })), deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status() + ' ' + await t.text());
  let Q = {};
  if (questions.length) {
   const qe = await apiGet('/api/ui/events/' + E + '/questions/editor');
   const q = await apiPost('/api/ui/events/' + E + '/questions', { operationId: crypto.randomUUID(), expectedVersion: qe.questionVersion, questions: questions.map(x => ({ id: null, text: x.text, type: x.type, required: !!x.required, disabled: false, public: x.public !== false, publicText: !!x.publicText })), deleted: [] });
   if (q.status() !== 200) throw Error('設問の用意に失敗 ' + q.status());
   Q = Object.fromEntries((await q.json()).questions.map(x => [x.text, x.id]));
  }
  await phaseSet(E, phases, phases[0].name);
  if (capacity !== null) sql.prepare('UPDATE SessionEvents SET Capacity = ? WHERE Id = ?').run(capacity, E);
  asNormal();
  return { E, Q, D };
 };
 const slotMap = async E => { const d = await apiGet('/api/ui/events/' + E), m = {}; for (const s of d.slots) { const row = d.timetable.rows.find(r => r.songId === s.songId), def = d.definitions.find(x => x.id === s.definitionId); m[row.title + '/' + def.name] = s.id; } return { m, d }; };
 const assignTo = async (E, id, user) => sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?').run(user, user === null ? null : (await apiGet('/api/ui/events/' + E)).phaseId, id);
 const addSpectator = (E, user) => sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, user, '2031-01-01T00:00:00.000Z', user);
 const putAnswer = (qid, user, value) => sql.prepare('INSERT OR REPLACE INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES (?,?,?,?)').run(qid, user, value, '2031-01-01T00:00:00.000Z');
 const seedComment = (E, user, body, at) => sql.prepare('INSERT INTO EventComments (Id, EventId, UserId, Body, CreatedAt) VALUES (?,?,?,?,?)').run(crypto.randomUUID(), E, user, body, at);
 const owner = id => get('SELECT AssignedUserId AS u FROM SongParts WHERE Id = ?', id);
 const writesOf = E => JSON.stringify([rows('SELECT Id, AssignedUserId, PhaseId FROM SongParts WHERE EventId = ? ORDER BY Id', E), rows('SELECT UserId FROM EventSpectators WHERE EventId = ? ORDER BY UserId', E), rows('SELECT UserId, Body FROM EventComments WHERE EventId = ? ORDER BY Id', E), rows('SELECT COUNT(*) AS c FROM RegistrationOperations WHERE EventId = ?', E)]);

 // ---- 画面操作 ----
 const open = async (pg, E, title) => { await rbudget(); await pg.goto(base + '/#/events/' + E); await pg.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); };
 const cell = id => page.locator('[data-slot="' + id + '"]');
 const { submit, dismiss } = require('./entry-flow-helpers.cjs')(page);
 const field = id => page.locator('[data-answer="' + id + '"]');
 const commentBox = page.locator('#comment-input');
 const chips = () => page.locator('#selection-list .chip').count();
 const dlg = page.locator('#dialog');
 const dlgOpen = () => page.evaluate(() => document.querySelector('#dialog').open);
 const notices = () => page.evaluate(() => window.__notices);
 const noticeLog = () => page.evaluate(() => window.__noticeLog);
 const closeNotice = async () => { await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const waitDetail = async (n, ms = 12000) => { const end = Date.now() + ms; while (detailGets <= n) { if (Date.now() > end) throw Error('詳細の取得が来ません（待ち ' + ms + 'ms・取得数 ' + detailGets + '）'); await sleep(20); } await sleep(150); };
 // 「画面が表示へ戻った」ときの即時取得を起こす（自動再取得と同じ経路・同じ保留条件）。取得が完了（または保留で起きなかった）するまで状態を待つ。
 const resume = () => page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
 const nudge = async () => { await dismiss(); await rbudget(); const n = detailGets; await resume(); await waitDetail(n); };
 const idle = async () => { await page.waitForFunction(() => !document.querySelector('#dialog').open); await sleep(120); };
 const setHidden = async v => { await page.evaluate(h => { window.__hidden = h; document.dispatchEvent(new Event('visibilitychange')); }, v); };
 const skew = ms => page.evaluate(m => { window.__skew += m; }, ms);

 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person'); // reload：同じURLへの移動は文書を作り直さないので、init script（時計・可視状態の上書き）をこの文書へ入れるために必要
 await page.waitForFunction(() => window.__skew === 0 && window.__hidden === false);
 asNormal();
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email, ...rows('SELECT DisplayName, Email FROM AspNetUsers WHERE Id IN (?, ?)', OTHER, WATCHER).flatMap(r => [r.DisplayName, r.Email])].filter(x => x && x.length >= 3);

 // ================= 〔1〕間隔（実時間）・他の人の操作の反映・選択と入力の保持 =================
 const T1 = NAME + '１';
 const e1 = await mkEntry(T1, { questions: [{ text: '参加できますか', type: 'YesNo' }, { text: '一言', type: 'Text', publicText: true }], phases: [{ name: '受付', maxPicks: 3 }] });
 const s1 = await slotMap(e1.E);
 await open(page, e1.E, T1); // 以降の読込みで init script（時計・可視状態）が有効
 const YN = e1.Q['参加できますか'], TX = e1.Q['一言'];
 await cell(s1.m['B/Vo']).click(); await cell(s1.m['C/Gt']).click();
 await field(YN).selectOption('YES'); await field(TX).fill('入力途中の回答'); await commentBox.fill('書きかけのコメント');
 await page.locator('body').click({ position: { x: 1, y: 1 } }); // フォーカスを外す（フォーカス中は別の保留条件〔4〕）
 check(await chips() === 2 && !(await page.evaluate(() => window.SemEventView.editing())), '用意：2枠を選択・設問とコメントを入力、フォーカスは外れて保留条件に当たらない');
 // 同じイベントを別タブでも開く（複数タブの読取量を見る）。
 const page2 = await context.newPage();
 await open(page2, e1.E, T1);
 // 他の人の操作（画面を開いた後）：枠の確保・観覧の申込み・コメント・公開回答
 await assignTo(e1.E, s1.m['A/Vo'], OTHER); addSpectator(e1.E, WATCHER);
 seedComment(e1.E, OTHER, '他の人のコメントです', '2031-05-01T00:00:00.000Z');
 putAnswer(YN, OTHER, 'NO');
 const readsFrom = readStamps.length, noticesBefore = await notices();
 const startTick = Date.now(), n0 = detailAt.length;
 // 自然なタイマーで3回分の取得を観測する。
 await page.waitForFunction(() => document.querySelector('#event-comments')?.textContent.includes('他の人のコメントです'), null, { timeout: 12000 });
 check(await page.locator('.cell.occupied').count() === 1 && /参加人数 2 \//.test(await page.locator('.attendance-summary').textContent()) && /観覧のみ 1 人/.test(await page.locator('.attendance-summary').textContent()), '他の人の枠の確保・観覧の申込みが自動再取得で反映される（参加人数・占有表示）');
 const chartText = await page.locator('.public-question-results').first().textContent();
 check(chartText.includes('NO') && chartText.includes('1'), '公開集計も同じ再取得で更新される');
 while (detailAt.length < n0 + 4) { if (Date.now() - startTick > 40000) throw Error('定期取得が4回来ません'); await sleep(100); }
 const gaps = detailAt.slice(n0).slice(0, 4).map((t, i, a) => i ? t - a[i - 1] : null).slice(1);
 console.log('  間隔(ms) ' + JSON.stringify(gaps));
 check(gaps.length === 3 && gaps.every(g => g >= 5000 && g <= 10000), '定期取得の間隔は5〜10秒の範囲（3回）');
 check(await chips() === 2 && await field(YN).inputValue() === 'YES' && await field(TX).inputValue() === '入力途中の回答' && await commentBox.inputValue() === '書きかけのコメント', '複数回の再取得でも、選択（増減なし）・設問回答・コメント下書きは保持される');
 check(await cell(s1.m['B/Vo']).getAttribute('aria-pressed') === 'true' && await cell(s1.m['C/Gt']).getAttribute('aria-pressed') === 'true' && await cell(s1.m['A/Gt']).getAttribute('aria-pressed') === 'false', '選択した2枠だけが選択のまま（他の枠は増えない）');
 check(await notices() === noticesBefore && !(await dlgOpen()), '有効な選択が残る再取得ではダイアログを出さない');
 // 2タブ分の読取量（3回分の自然な取得）：このあいだの読取を1分あたりへ換算する。
 const span = Date.now() - startTick, perMin = Math.round((readStamps.length - readsFrom) * 60000 / Math.max(span, 1));
 console.log('  2タブ同時表示の読取（検査自身の読取を含む）' + (readStamps.length - readsFrom) + '回 / ' + Math.round(span / 1000) + '秒 ＝ 約' + perMin + '回/分');
 check(perMin < 120 && readLimits.length === 0, '2タブを同時に表示しても読取は流量制限（IP別180回/分）に触れない');
 const page2Gaps = (detailAtTab.get(page2) || []).length;
 check(page2Gaps >= 3, '2つ目のタブも自分のタイマーで取得する');
 await page2.close(); await page.bringToFront(); await sleep(1200); // ウィンドウのフォーカス復帰の再取得（従来の挙動）が終わるのを待つ
 await dismiss(); // 申込みのモーダルを開いたままだと、入力中として再取得を保留する
 await page.waitForFunction(() => document.querySelector('#entry-panel') && !document.querySelector('#dialog').open);
 lap('〔1〕');

 // ================= 〔2〕他の人の確保：当該の選択だけを解除してモーダルで通知（1回だけ） =================
 await assignTo(e1.E, s1.m['B/Vo'], OTHER);
 await nudge();
 await page.waitForFunction(() => document.querySelector('#dialog').open);
 const title2 = await page.locator('#dialog-title').textContent(), body2 = await page.locator('#dialog-body').textContent();
 check(title2 === '選択を解除しました' && body2.includes('他の人が先に登録したため') && body2.includes('B / Vo') && !body2.includes('C / Gt') && body2.includes('そのまま残しています'), '他の人が確保した枠の選択だけを解除し、枠名つきでモーダル通知する');
 check(await chips() === 1 && await cell(s1.m['C/Gt']).getAttribute('aria-pressed') === 'true' && await cell(s1.m['B/Vo']).count() === 0, '解除は当該の枠だけ。他の選択は残り、確保された枠は占有表示になる');
 check(await page.locator('#entry-note').count() === 0 && await page.locator('.side .result').count() === 0, '先着負けの結果表示（.result）や旧インラインの注記と重複しない');
 const n2 = await notices();
 { const g = detailAt.length; await resume(); await sleep(500); check(await notices() === n2 && await dlgOpen() && detailAt.length === g, '確認するまでダイアログは出し直さず、取得も保留する'); }
 await closeNotice(); await nudge();
 check(await notices() === n2 && !(await dlgOpen()) && await chips() === 1, '確認した後は同じ通知を繰り返さない（取得は再開）');
 check(await field(YN).inputValue() === 'YES' && await field(TX).inputValue() === '入力途中の回答' && await commentBox.inputValue() === '書きかけのコメント', '他者確保の通知後も設問回答とコメント下書きは保持される');
 // 確認後の送信で、残した選択・回答・コメントが正しく送られる。
 await rbudget();
 await submit.click(); await page.waitForSelector('.side .result');
 const last = regBodies[regBodies.length - 1];
 check(regBodies.length === 1 && JSON.stringify(last.slotIds) === JSON.stringify([s1.m['C/Gt']]) && last.answers[YN] === 'YES' && last.answers[TX] === '入力途中の回答' && last.comment === '書きかけのコメント', '残した選択だけが、保持した設問回答・コメントとともに送信される');
 check(owner(s1.m['C/Gt']).u === ME && owner(s1.m['B/Vo']).u === OTHER, 'DB：残した枠は本人、解除した枠は他の人のまま');
 lap('〔2〕');

 // ================= 〔3〕フェーズ・受付終了・人数上限・枠の本人登録済みで選べなくなった場合 =================
 const T3 = NAME + '３';
 const e3 = await mkEntry(T3, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 2 }] });
 const s3 = await slotMap(e3.E);
 await open(page, e3.E, T3);
 await cell(s3.m['A/Vo']).click(); await cell(s3.m['B/Gt']).click(); await commentBox.fill('下書き三'); await page.locator('body').click({ position: { x: 1, y: 1 } });
 await phaseSet(e3.E, [{ name: '受付', maxPicks: 2 }, { name: '別の受付', maxPicks: 2 }], '別の受付');
 await nudge(); await page.waitForFunction(() => document.querySelector('#dialog').open);
 let b3 = await page.locator('#dialog-body').textContent();
 check(b3.includes('フェーズが切り替わったため') && b3.includes('A / Vo') && b3.includes('B / Gt') && await chips() === 0, 'フェーズの切替：旧フェーズの選択を解除して通知し、コメント下書きは保持する');
 await closeNotice();
 check(await commentBox.inputValue() === '下書き三', 'お知らせを閉じた後も、コメント下書きは保持される');
 await cell(s3.m['A/Gt']).click(); await page.locator('body').click({ position: { x: 1, y: 1 } });
 await phaseSet(e3.E, [{ name: '受付', maxPicks: 2 }, { name: '別の受付', maxPicks: 0 }], '別の受付');
 await nudge(); await page.waitForFunction(() => document.querySelector('#dialog').open);
 b3 = await page.locator('#dialog-body').textContent();
 check(b3.includes('受付が終了したため') && b3.includes('A / Gt') && await chips() === 0, '受付の終了：選択を解除して通知し、コメント下書きは保持する');
 await closeNotice();
 check(await commentBox.inputValue() === '下書き三', 'お知らせを閉じた後も、コメント下書きは保持される');
 await phaseSet(e3.E, [{ name: '受付', maxPicks: 2 }, { name: '別の受付', maxPicks: 2 }], '別の受付');
 await nudge();
 // 本人が別の画面（別タブ・別端末）で同じ枠を登録済みになった。
 await cell(s3.m['B/Vo']).click(); await page.locator('body').click({ position: { x: 1, y: 1 } });
 await assignTo(e3.E, s3.m['B/Vo'], ME);
 await nudge(); await page.waitForFunction(() => document.querySelector('#dialog').open);
 b3 = await page.locator('#dialog-body').textContent();
 check(b3.includes('すでにあなたが登録済み') && b3.includes('B / Vo') && !b3.includes('他の人が先に'), '本人がすでに登録した枠は「他の人が先に」と言わず、別の文言で通知する');
 await closeNotice();
 // 人数上限：画面を開いた後に埋まったときだけ、未登録の本人の選択を外す。
 const T4 = NAME + '４';
 const e4 = await mkEntry(T4, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 2 }], capacity: 2 });
 const s4 = await slotMap(e4.E);
 await open(page, e4.E, T4);
 await cell(s4.m['B/Gt']).click(); await page.locator('body').click({ position: { x: 1, y: 1 } });
 await assignTo(e4.E, s4.m['A/Vo'], OTHER); addSpectator(e4.E, WATCHER); // 参加者が2人になり上限（2）に達した。選んだ枠そのものは空いたまま
 await nudge(); await page.waitForFunction(() => document.querySelector('#dialog').open);
 b3 = await page.locator('#dialog-body').textContent();
 check(b3.includes('参加人数の上限に達したため') && b3.includes('B / Gt') && await chips() === 0, '人数上限に新しく達した：未登録の本人の選択を外して通知する');
 await closeNotice();
 lap('〔3〕');

 // ================= 〔4〕入力欄にフォーカスがあるあいだの扱い =================
 // 操作の直後は再取得を遅らせる（打鍵・変換を壊さない）。30秒操作がなく変換中でもなければ、カーソル位置を戻して再取得する。
 const T5 = NAME + '５';
 const e5 = await mkEntry(T5, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 3 }] });
 const s5 = await slotMap(e5.E);
 await open(page, e5.E, T5);
 await cell(s5.m['A/Gt']).click(); await cell(s5.m['B/Gt']).click();
 await commentBox.fill('あいうえお'); await commentBox.focus();
 await commentBox.evaluate(el => el.setSelectionRange(2, 2)); await commentBox.type('XY'); // カーソルは「あいXY」の後
 check(await commentBox.inputValue() === 'あいXYうえお' && await page.evaluate(() => window.SemEventView.editing()), '入力直後のフォーカス中は保留（editing）');
 await assignTo(e5.E, s5.m['A/Gt'], OTHER);
 const g1 = detailAt.length, notices5 = await notices();
 await sleep(8500); // 自然なタイマーが1回以上通る
 check(detailAt.length === g1 && await notices() === notices5 && await commentBox.evaluate(el => document.activeElement === el && el.selectionStart === 4) && await chips() === 2, '操作直後（30秒未満）のフォーカス中は、自然なタイマーが通っても取得せず、入力・カーソル・選択を壊さない');
 await commentBox.evaluate(el => el.dispatchEvent(new CompositionEvent('compositionstart', { bubbles: true }))); await skew(31000);
 await resume(); await sleep(400);
 check(detailAt.length === g1 && await page.evaluate(() => window.SemEventView.editing()), '文字の変換中は、30秒を過ぎていても取得しない');
 await commentBox.evaluate(el => el.dispatchEvent(new CompositionEvent('compositionend', { bubbles: true }))); await skew(31000);
 check(!(await page.evaluate(() => window.SemEventView.editing())), '変換が終わり30秒操作がなければ、フォーカス中でも保留しない');
 const nf = detailGets; await resume(); await waitDetail(nf);
 await page.waitForFunction(() => document.querySelector('#dialog').open);
 const body5 = await page.locator('#dialog-body').textContent();
 check(body5.includes('他の人が先に登録したため') && body5.includes('A / Gt') && !body5.includes('B / Gt') && await chips() === 1, 'フォーカス中でも、30秒の操作なしの後は再取得し、他の人が確保した枠だけを解除して通知する');
 await closeNotice();
 // dialog の close イベントは非同期で届くため、カーソル位置の復元を待ってから読む（待っても戻らなければ下の診断と検査で失敗にする）。
 await page.waitForFunction(() => { const el = document.querySelector('#comment-input'); return el && document.activeElement === el && el.selectionStart === 4 && el.selectionEnd === 4; }, null, { timeout: 3000 }).catch(() => {});
 const after = await commentBox.evaluate(el => ({ focused: document.activeElement === el, active: document.activeElement?.id || document.activeElement?.tagName, s: el.selectionStart, e: el.selectionEnd }));
 if (!(after.focused && after.s === 4 && after.e === 4)) console.log('  診断：確認後の入力欄 ' + JSON.stringify(after));
 check(await commentBox.inputValue() === 'あいXYうえお' && after.focused && after.s === 4 && after.e === 4, 'その再取得の後も、コメントの内容・フォーカス・カーソル位置は元のまま（確認後に入力欄へ戻る）');
 await commentBox.type('Z');
 check(await commentBox.inputValue() === 'あいXYZうえお', 'そのまま打鍵を続けられる');
 await page.locator('body').click({ position: { x: 1, y: 1 } });
 lap('〔4〕');

 // ================= 〔5〕非表示で停止・表示へ戻ったら即時に1回取得 =================
 const T6 = NAME + '６';
 const e6 = await mkEntry(T6, { songs: ['A'], parts: ['Vo'], phases: [{ name: '受付', maxPicks: 3 }] });
 await open(page, e6.E, T6);
 await setHidden(true);
 await sleep(300);
 const h0 = detailAt.length, r0 = readStamps.length;
 seedComment(e6.E, OTHER, '非表示中に届いたコメント', '2031-05-02T00:00:00.000Z');
 await sleep(8500); // 自然なタイマーが1回以上通る間、非表示なら取得しない
 check(detailAt.length === h0 && readStamps.length === r0, '非表示の間は取得しない（自然なタイマーが通っても読取0）');
 check(await page.locator('#event-comments').textContent().then(t => !t.includes('非表示中に届いたコメント')), '非表示の間は画面を更新しない');
 const t0 = Date.now(), nh = detailGets;
 await setHidden(false);
 await waitDetail(nh, 4000);
 check(Date.now() - t0 < 4000 && detailAt.length === h0 + 1, '表示へ戻ったら即時に1回だけ取得する（次のタイマーを待たない）');
 await page.waitForFunction(() => document.querySelector('#event-comments')?.textContent.includes('非表示中に届いたコメント'));
 check(true, '表示へ戻った取得で、非表示中の他の人の変更が反映される');
 // 取得の直後にタイマーが重ねて取りに行かない（5秒の最短間隔）。
 const r1 = detailAt.length; await sleep(1500);
 check(detailAt.length === r1, '即時取得の直後に、続けてもう1回取りに行かない');
 lap('〔5〕');

 // ================= 〔6〕失敗は黙って次回へ（通信断・429・5xx）／連続失敗は壊さない案内だけ／認証消失は従来どおり =================
 const T7 = NAME + '７';
 const e7 = await mkEntry(T7, { songs: ['A', 'B'], parts: ['Vo'], phases: [{ name: '受付', maxPicks: 3 }] });
 const s7 = await slotMap(e7.E);
 await open(page, e7.E, T7);
 await cell(s7.m['A/Vo']).click(); await commentBox.fill('失敗中も残す下書き'); await page.locator('body').click({ position: { x: 1, y: 1 } });
 // 下書きは観覧のモーダルでも同じ欄に出る（仮申し込みの通信が起きない流れで読む。書込みの回数に数えない）。
 const spectatorComment = async () => { await dismiss(); await page.locator('#apply-spectator').click(); await page.locator('#entry-dialog #comment-input').waitFor(); return page.evaluate(() => document.querySelector('#entry-dialog #comment-input').value); };
 const keep = async label => { check(await page.locator('.hero h1').count() === 1 && await page.locator('#retry-detail').count() === 0 && await page.locator('#login-form').count() === 0 && await chips() === 1 && await spectatorComment() === '失敗中も残す下書き' && !(await dlgOpen()), label); await dismiss(); };
 let hits = 0; const hit = () => { hits++; };
 const failTick = async (glob, handler, label) => {
  await rbudget(); hits = 0; await page.route(glob, handler);
  await resume();
  const end = Date.now() + 8000; while (hits === 0 && Date.now() < end) await sleep(20); await sleep(400);
  await page.unroute(glob, handler);
  check(hits >= 1, label + '：注入した失敗に当たった');
 };
 const abort = r => { hit(); r.abort(); }, s429 = r => { hit(); r.fulfill({ status: 429, contentType: 'application/json', body: '{"error":"x"}' }); }, s500 = r => { hit(); r.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"x"}' }); }, s503 = r => { hit(); r.fulfill({ status: 503, body: '' }); };
 await failTick('**/api/ui/events/' + e7.E, abort, '詳細の通信断（1回目）'); await keep('通信断：画面・選択・下書きを壊さず、失敗の表示も出さない（1回目）');
 check(await page.locator('#refresh-stale').count() === 0, '1回の失敗では案内も出さない');
 await failTick('**/api/ui/events/' + e7.E, s429, '詳細の429（2回目）'); await keep('429：画面・選択・下書きを壊さない（2回目）');
 check(await page.locator('#refresh-stale').count() === 0, '2回の連続失敗でも案内は出さない');
 await failTick('**/api/ui/events/' + e7.E + '/appearance', s500, '表示設定の500（3回目）'); await keep('5xx（表示設定）：画面・選択・下書きを壊さない（3回目）');
 check(await page.locator('#refresh-stale').count() === 1 && (await page.locator('#refresh-stale').getAttribute('role')) === 'status' && (await page.locator('#refresh-stale').textContent()).includes('最新の情報を取得できていません'), '3回連続の失敗で、壊さない案内（#refresh-stale・role=status）だけを足す');
 await failTick('**/api/auth/session', s503, 'セッション確認の503（4回目）'); await keep('セッション確認の失敗でもログイン画面へ戻さない（4回目）');
 check(await page.locator('#refresh-stale').count() === 1, '案内は連続失敗のあいだ1つだけ');
 seedComment(e7.E, OTHER, '復旧後に反映するコメント', '2031-05-03T00:00:00.000Z');
 await nudge();
 check(await page.locator('#refresh-stale').count() === 0 && await page.locator('#event-comments').textContent().then(t => t.includes('復旧後に反映するコメント')), '成功すると案内は消え、最新の内容へ更新される');
 await keep('復旧後も選択・下書きは保持される');
 forget(new RegExp('^/api/ui/events/' + e7.E + '$'));
 // 認証消失（401）は従来どおり：ログイン画面へ戻し、取得を止め、状態を捨てる。
 await rbudget();
 const sessionStub = r => r.fulfill({ status: 401, contentType: 'application/json', body: '{"error":"x"}' });
 await page.route('**/api/auth/session', sessionStub);
 await resume(); await page.waitForSelector('#login-form', { timeout: 8000 });
 await page.unroute('**/api/auth/session', sessionStub);
 check(await page.locator('#auth-status').textContent().then(t => t.includes('セッションが終了しました')) && await page.locator('#entry-panel').count() === 0, '認証消失（401）は従来どおりログイン画面へ戻り、イベントの画面と入力を残さない');
 const a0 = detailAt.length; await resume(); await sleep(500);
 check(detailAt.length === a0 && await page.evaluate(() => !window.SemEventView.editing()), '認証消失の後は取得しない');
 lap('〔6〕');

 // ================= 〔7〕編集modeは止める・画面離脱で止めて捨てる =================
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 await open(page, e1.E, T1);
 asAdmin(); await page.reload(); await page.waitForSelector('#edit-event');
 await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit');
 const ed0 = detailAt.length;
 await resume(); await sleep(500);
 check(await page.evaluate(() => window.SemEventView.editing()) && detailAt.length === ed0, '編集modeでは再取得しない（下書きを壊さない）');
 await sleep(8500);
 check(detailAt.length === ed0 && await page.locator('#cancel-edit').count() === 1, '編集modeでは、自然なタイマーが通っても取得しない');
 await page.locator('#cancel-edit').click(); asNormal();
 await page.waitForSelector('#edit-event');
 const ed1 = detailGets; await resume(); await waitDetail(ed1);
 check(true, '編集modeを抜けると再取得が再開する');
 // ウィンドウへ戻った直後の1回のクリックで編集が開く（フォーカスでの全体再描画がボタンを差し替えて空振りさせない。2026-12-28 実機検証V22）。
 { asAdmin(); const r0 = detailGets; await resume(); await waitDetail(r0); await page.waitForSelector('#edit-event'); await sleep(300); const g0 = detailGets;
   await page.evaluate(() => { window.dispatchEvent(new Event('focus')); document.querySelector('#edit-event').click(); });
   await page.waitForSelector('#cancel-edit', { timeout: 4000 });
   await sleep(400); check(await page.locator('#cancel-edit').count() === 1 && detailGets === g0, 'ウィンドウのフォーカス復帰と同時の1回のクリックで編集modeに入り、フォーカスでは再取得しない');
   await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
   // 編集中でなければ、ウィンドウへ戻ると（0.5秒後に）最新の詳細を取り直す（申し込みタブの最新化は残す）
   const f0 = detailGets; await page.evaluate(() => window.dispatchEvent(new Event('focus'))); await waitDetail(f0);
   check(detailGets > f0, 'イベント詳細は、ウィンドウへ戻ると最新を取り直す');
   // 自動更新のオン・オフ：既定はオン。各タブの内容の上部にトグルが1つ出る。オフにすると戻っても取り直さない。設定は開き直しても残る。
   const sw = page.locator('#auto-refresh-switch');
   await page.waitForSelector('#auto-refresh-switch');
   check(await sw.count() === 1 && await sw.getAttribute('aria-checked') === 'true' && await page.locator('#refresh-now').count() === 0, '自動更新は既定でオン。スイッチ（role=switch・aria-checked）が申し込みタブに1つ出る（「今すぐ更新」はない）');
   check(await page.evaluate(() => { const bar = document.querySelector('#auto-refresh-bar'), t = bar.nextElementSibling, br = bar.querySelector('#auto-refresh-switch').getBoundingClientRect(), tr = t.getBoundingClientRect(); return t.classList.contains('table-wrap') && br.bottom <= tr.top + 1 && Math.abs(br.right - tr.right) <= 6 && getComputedStyle(bar.querySelector('.auto-refresh-track')).width === '42px'; }), 'スイッチは主要な表（タイムテーブル）の右上にあり、オン・オフは見た目のスイッチで示す');
   await sw.click(); await sleep(300);
   check(await sw.getAttribute('aria-checked') === 'false' && await page.evaluate(() => (localStorage.getItem('sem-auto-refresh-v1') || '').includes('false')), 'オフにすると、スイッチの状態（aria-checked）が変わり、この端末へ保存される');
   const o0 = detailGets; await resume(); await page.evaluate(() => window.dispatchEvent(new Event('focus'))); await sleep(1500);
   check(detailGets === o0, '自動更新がオフなら、戻っても詳細を取り直さない');
   await page.reload(); await page.waitForSelector('#auto-refresh-switch');
   check(await sw.getAttribute('aria-checked') === 'false', 'オフの設定は、開き直しても残る');
   await sw.click(); await sleep(300);
   const o1 = detailGets; await resume(); await waitDetail(o1);
   check(detailGets > o1 && !(await page.evaluate(() => localStorage.getItem('sem-auto-refresh-v1'))), 'オンへ戻すと自動更新が再開し、保存は消える（既定に戻る）');
   // 参加者タブにも同じトグル（設定は共通）
   const rt = page.locator('[data-event-tab="roster"]');
   if (await rt.count()) { await rt.click(); await sleep(400); check(await sw.count() === 1 && await sw.getAttribute('aria-checked') === 'true', '参加者タブにも同じトグルが出る（設定は共通）'); check(await page.evaluate(() => { const bar = document.querySelector('#auto-refresh-bar'), t = bar.nextElementSibling; if (!t || !t.classList.contains('table-wrap')) return false; const br = bar.querySelector('#auto-refresh-switch').getBoundingClientRect(), tr = t.getBoundingClientRect(); return br.bottom <= tr.top + 1 && Math.abs(br.right - tr.right) <= 6; }), '参加者タブでも、スイッチは主要な表（名簿）の右上にある'); await page.locator('[data-event-tab="main"]').click(); await sleep(300); }
   // 通知タブなど、申し込み・受付・当日進行以外のタブでは更新しない（2026-12-28 実機検証V22）
   const nt = page.locator('[data-ops-tab="my-notifications"]');
   if (await nt.count()) { await nt.click(); await sleep(300); const n0 = detailGets; await resume(); await page.evaluate(() => window.dispatchEvent(new Event('focus'))); await sleep(1500);
     check(detailGets === n0 && await page.locator('#auto-refresh-bar').count() === 0, '通知タブでは、戻っても詳細を取り直さず、自動更新のトグルも出さない'); await page.locator('[data-event-tab="main"]').click(); await sleep(300); }
   asNormal(); }
 // 画面離脱（pagehide）：画面と状態を捨て、取得を止める。
 await cell((await slotMap(e1.E)).m['A/Gt']).click();
 await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
 const p0 = detailAt.length; await resume(); await sleep(600);
 check(detailAt.length === p0 && await page.locator('#entry-panel').count() === 0, '画面離脱（pagehide）の後は取得せず、画面を捨てる');
 lap('〔7〕');

 // ================= 〔8〕秘匿・端末保存・流量 =================
 const reqText = allRequests.join('\n');
 check(secret.every(s => !reqText.includes(s) && !reqText.includes(encodeURIComponent(s))) && !logs.some(l => secret.some(s => l.includes(s))), '名前・メールを要求（URL・本文）にも console にも出さない');
 check(!logs.some(l => /slotIds|operationId|選択を解除|入力途中|書きかけ/.test(l)), 'console へ選択・本文・操作番号を出さない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), 'localStorage／sessionStorage（タブ選択以外）は使わない');
 check(!allRequests.some(r => /^(PUT|PATCH|DELETE) /.test(r)) && allRequests.filter(r => /^POST /.test(r) && /\/registration/.test(r)).length === 1, '再取得は読取だけで、書込みは検査自身の登録1件のみ');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0');
 lap('完了');
 console.log('  （詳細の取得 ' + detailAt.length + '回・読取 ' + readStamps.length + '回・書込み要求 ' + ipStamps.length + '）');
}

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
