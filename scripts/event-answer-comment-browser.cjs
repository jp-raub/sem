'use strict';
// 設問回答だけの更新UI（WP17 PR②）・コメントのみの投稿UI（WP17 PR④）の実ブラウザー検査。SEM_FOCUSED_EVENT_ANSWER_COMMENT=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/answers）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（イベント・曲・設問・フェーズ・他の利用者の回答の用意）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// セクション構成：〔1〕モード条件 〔2〕回答だけの更新（必須ブロック・本文・DB・公開集計の即時更新・未送信コメント）〔3〕実サーバーの409 〔4〕注入した応答と再送 〔5〕秘匿・demo
// 〔6〕コメントのみの投稿（WP17 PR④：主ボタンcommentモード・独立モーダル・各エラー・再送・期限切れ・秘匿）。
// 管理者によるコメント削除（WP17 PR⑥）は、同じ読取の流量制限（IP別180回/分）で所要が延びないよう、別ファイル scripts/event-comment-delete-browser.cjs（SEM_FOCUSED_EVENT_COMMENT_DELETE）へ分けた。
// 確認できること／できないことは docs/ui/EVENT-ANSWER-COMMENT-CONNECTION.ja.md の「UI接続（WP17 PR②）」に記す。
const NAME = '合成回答センチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const WATCHER = 'synthetic-watcher';
const ANS = /\/api\/ui\/events\/[^/]+\/answers$/;

async function run(args) {
 try { await body(args); } catch (e) {
  // 再実行で消える不安定さの形が分かるよう、失敗時の画面の状態（固定語だけ。利用者名・メールは含まれない合成データ）を出す。
  const { page } = args; const pick = async (sel, attr) => (await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)')).toString().slice(0, 300);
  console.log('診断(回答だけの更新UI) モード=' + await pick('#submit-entry', 'data-entry-mode') + ' / ボタン=' + await pick('#submit-entry') + ' / エラー=' + await pick('#entry-error') + ' / 結果=' + await pick('.side .result') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  throw e;
 }
}
async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), waited = { read: 0, comment: 0, answer: 0, make: 0 }, lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒。流量待ち 読取' + Math.round(waited.read / 1000) + '・コメント' + Math.round(waited.comment / 1000) + '・回答' + Math.round(waited.answer / 1000) + '・用意' + Math.round(waited.make / 1000) + '秒。読取累計 ' + (typeof readStamps === 'undefined' ? 0 : readStamps.length) + '回）');
 console.log('設問回答だけの更新UI: 回答の更新・公開集計の即時反映・コメント同時投稿（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_ANSWER_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（書込み・回答更新の送信本文と時刻・全要求・画面のログ） ----
 const bodies = [], stamps = [], ipStamps = [], logs = [], allRequests = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  allRequests.push(r.method() + ' ' + u.pathname + u.search + ' ' + (r.postData() || ''));
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  if (r.method() === 'POST' && ANS.test(u.pathname)) { bodies.push(JSON.parse(r.postData())); stamps.push(Date.now()); }
 });
 page.on('console', m => logs.push(m.text()));
 let detailGets = 0; // 詳細の取り直し（成功・一部の409の後に画面が行う）の完了を待つための計数。取り直しの途中で検査がDBやフェーズを変えて競合しないようにする。
 context.on('response', r => { const u = new URL(r.url()); if (u.origin === base && r.request().method() === 'GET' && /^\/api\/ui\/events\/[^/]+$/.test(u.pathname)) detailGets++; });
 const lastBody = () => bodies[bodies.length - 1];
 const dropped = () => { stamps.pop(); ipStamps.pop(); bodies.pop(); }; // 注入した応答・中断した要求はサーバーへ届かないので流量に数えない
 // 回答更新（利用者別20/分）・管理系（IP別）の流量に触れないよう、直近61秒の送信が上限に近いときだけ待つ。
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), a = stamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (a.length + n <= 15 && ip.length + n <= 100) return; waited.answer += 1500; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); };
 const mkStamps = [];
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const readStamps = []; // 読取の流量（画面の読取とこの検査の読取）。〔6〕で読取制限（IP別180回/分）を使い切らないための目安
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const apiGet = async path => { readStamps.push(Date.now()); return (await context.request.get(base + path)).json(); };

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
 const viewPhase = async E => {
  asAdmin();
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor'), view = ed.phases.find(p => p.kind === 'View');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: view.id, activePhaseKey: null, custom: ed.phases.filter(p => p.kind === 'Custom').map(p => ({ id: p.id, name: p.name, maxPicks: p.maxPicks, activateAt: null, deactivateAt: null })), deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('閲覧フェーズへの切替に失敗 ' + r.status());
 };
 // questions: [{text, type, required, public, publicText}]（public は既定で公開）。
 const mkEntry = async (title, { songs = ['A', 'B', 'C'], parts = ['Vo', 'Gt'], questions = [], phases = [{ name: '受付', maxPicks: 2 }] } = {}) => {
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
  asNormal();
  return { E, Q, D };
 };
 const slotMap = async E => { const d = await apiGet('/api/ui/events/' + E), m = {}; for (const s of d.slots) { const row = d.timetable.rows.find(r => r.songId === s.songId), def = d.definitions.find(x => x.id === s.definitionId); m[row.title + '/' + def.name] = s.id; } return { m, d }; };
 const assignTo = async (E, id, user) => sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?').run(user, user === null ? null : (await apiGet('/api/ui/events/' + E)).phaseId, id);
 const addSpectator = (E, user) => sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(E, user, '2031-01-01T00:00:00.000Z', user);
 const dropSpectator = (E, user) => sql.prepare('DELETE FROM EventSpectators WHERE EventId = ? AND UserId = ?').run(E, user);
 const putAnswer = (qid, user, value) => sql.prepare('INSERT OR REPLACE INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES (?,?,?,?)').run(qid, user, value, '2031-01-01T00:00:00.000Z');
 const answerRows = E => rows('SELECT QuestionId, Value FROM EventQuestionAnswers WHERE UserId = ? AND QuestionId IN (SELECT Id FROM EventQuestions WHERE EventId = ?) ORDER BY QuestionId', ME, E);
 const filled = E => answerRows(E).filter(r => r.Value !== null && r.Value !== '').map(r => r.QuestionId + '=' + r.Value).sort();
 const commentRows = E => rows('SELECT Body FROM EventComments WHERE EventId = ? AND UserId = ?', E, ME);
 const opRows = E => rows('SELECT Kind, PhaseId, Reason, ResultJson FROM RegistrationOperations WHERE EventId = ? ORDER BY Id', E);
 const parts = E => JSON.stringify([rows('SELECT Id, AssignedUserId, PhaseId, RowVersion FROM SongParts WHERE EventId = ? ORDER BY Id', E), rows('SELECT UserId FROM EventSpectators WHERE EventId = ? ORDER BY UserId', E)]);
 const guard = E => JSON.stringify([parts(E), answerRows(E), commentRows(E), opRows(E).length]);

 // ---- 画面操作 ----
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {}); // 開いた直後は再描画が続けて走る（hashchangeと認証の再取得）。落ち着いてから操作する（CIで選択直後の再描画に当たり押せなくなる競合を防ぐ）
 };
 const reopen = async (E, title) => { await open(E, title); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); };
 const submit = page.locator('#submit-entry');
 const mode = () => submit.getAttribute('data-entry-mode');
 const btnText = async () => (await submit.textContent()).trim();
 const errText = async () => (await page.locator('#entry-error').count()) ? await page.locator('#entry-error').textContent() : '';
 const resultText = async () => (await page.locator('.side .result').count()) ? await page.locator('.side .result').textContent() : '';
 const field = id => page.locator('[data-answer="' + id + '"]');
 const cell = id => page.locator('[data-slot="' + id + '"]');
 const commentBox = page.locator('#comment-input');
 const refetched = async n => { while (detailGets <= n) await sleep(20); await sleep(250); };
 const send = async () => { const n = detailGets; await budget(); await submit.click(); await page.waitForSelector('.side .result'); await refetched(n); };
 const waitMode = m => page.waitForFunction(x => document.querySelector('#submit-entry')?.getAttribute('data-entry-mode') === x, m);
 const waitIdle = () => page.waitForFunction(() => document.querySelector('#submit-entry') && !document.querySelector('#submit-entry').disabled && (document.querySelector('#entry-error') || document.querySelector('.side .result')));
 // 公開集計：設問の見出しに対応する記事の、グラフ区間（YES/NO）または本文別の行を文字列で返す。
 const chart = async text => page.locator('.public-question-results article', { has: page.locator('h3', { hasText: text }) }).first().evaluate(a => [...a.querySelectorAll('.answer-segment')].map(b => b.textContent.trim().replace(/\s+/g, ' '))).catch(() => null);
 const chartRows = async text => page.locator('.public-question-results article', { has: page.locator('h3', { hasText: text }) }).first().evaluate(a => [...a.querySelectorAll('.text-chart-row')].map(r => r.querySelector('.answer-label-text').textContent.trim() + '=' + r.querySelector('.answer-segment').textContent.trim())).catch(() => null);
 const waitChart = (text, expected, timeout = 8000) => page.waitForFunction(([t, e]) => { const a = [...document.querySelectorAll('.public-question-results article')].find(x => x.querySelector('h3')?.textContent.includes(t)); return !!a && JSON.stringify([...a.querySelectorAll('.answer-segment')].map(b => b.textContent.trim().replace(/\s+/g, ' '))) === JSON.stringify(e); }, [text, expected], { timeout });
 const waitRows = (text, expected, timeout = 8000) => page.waitForFunction(([t, e]) => { const a = [...document.querySelectorAll('.public-question-results article')].find(x => x.querySelector('h3')?.textContent.includes(t)); return !!a && JSON.stringify([...a.querySelectorAll('.text-chart-row')].map(r => r.querySelector('.answer-label-text').textContent.trim() + '=' + r.querySelector('.answer-segment').textContent.trim())) === JSON.stringify(e); }, [text, expected], { timeout });

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);

 // ================= 〔1〕モード条件 =================
 const T1 = NAME + '１';
 const e1 = await mkEntry(T1, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], questions: [{ text: '参加できますか', type: 'YesNo', required: true }, { text: '一言', type: 'Text', publicText: true }], phases: [{ name: '受付', maxPicks: 2 }] });
 const s1 = await slotMap(e1.E);
 await open(e1.E, T1);
 check(await mode() === 'spectator' && await btnText() === '観覧のみで申し込む', 'モード：未参加は従来どおり観覧のみの申込み（answers にしない）');
 addSpectator(e1.E, ME);
 await reopen(e1.E, T1);
 check(await mode() === 'answers' && await btnText() === '設問回答を更新' && await submit.isEnabled() && await field(e1.Q['参加できますか']).isEnabled() && await commentBox.isEnabled(), 'モード：観覧者は「設問回答を更新」（data-entry-mode=answers）で有効、設問・コメント欄も有効');
 await commentBox.fill('あい');
 check(await btnText() === '設問回答を更新', 'モード：3文字未満のコメントでは「・コメント投稿」を出さない');
 await commentBox.fill('  あいう  ');
 check(await btnText() === '設問回答を更新・コメント投稿', 'モード：コメント3文字以上で「設問回答を更新・コメント投稿」');
 await cell(s1.m['A/Vo']).click();
 check(await mode() === 'parts' && (await btnText()).startsWith('選択したパートに参加登録（観覧から変更）') && await submit.isEnabled(), 'モード：枠を選べば従来の parts モード（観覧から変更）');
 await page.locator('#selection-list [data-remove="' + s1.m['A/Vo'] + '"]').click();
 check(await mode() === 'answers' && await btnText() === '設問回答を更新・コメント投稿', 'モード：選択を外すと answers へ戻る（コメント欄の内容は残る）');
 check(!(await page.locator('#entry-scope').textContent()).includes('設問回答だけの更新') && !(await page.locator('#detail-scope').textContent()).includes('設問回答だけの更新・コメントのみの投稿'), '未接続の一覧から「設問回答だけの更新」を外している');
 dropSpectator(e1.E, ME); await assignTo(e1.E, s1.m['A/Vo'], ME);
 await reopen(e1.E, T1);
 check(await mode() === 'answers' && await submit.isEnabled(), 'モード：演奏者も answers');
 await phaseSet(e1.E, [{ name: '受付', maxPicks: 0 }], '受付');
 await reopen(e1.E, T1);
 check(await mode() === 'answers' && await submit.isEnabled() && await page.locator('.side h2').textContent().then(t => t.includes('受付していません')) && await page.locator('.cell.empty').evaluateAll(bs => bs.length > 0 && bs.every(b => b.disabled)) && await field(e1.Q['参加できますか']).isEnabled(), 'モード：MaxPicks=0（演奏登録の受付なし）でも answers は有効（枠の選択は無効のまま）');
 await phaseSet(e1.E, [{ name: '受付', maxPicks: 2 }], '受付');
 await viewPhase(e1.E);
 await reopen(e1.E, T1);
 check(await mode() === 'parts' && await submit.isDisabled() && await commentBox.isEnabled() && await page.locator('[data-answer]').evaluateAll(fs => fs.every(f => f.disabled)), 'モード：Custom以外（閲覧）のフェーズでは answers にせず、設問欄は無効（コメント欄は受付中なので有効）');
 await phaseSet(e1.E, [{ name: '受付', maxPicks: 2 }], '受付');
 asAdmin();
 await reopen(e1.E, T1);
 await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel');
 check(await mode() === 'parts' && await submit.isDisabled() && (await btnText()) === '編集を保存してから参加登録', 'モード：編集modeでは answers にせず無効');
 asNormal();
 const T2 = NAME + '２';
 const e2 = await mkEntry(T2, { songs: ['A'], parts: ['Vo'], questions: [], phases: [{ name: '受付', maxPicks: 2 }] });
 await assignTo(e2.E, (await slotMap(e2.E)).m['A/Vo'], ME);
 await reopen(e2.E, T2);
 check(await mode() === 'parts' && await submit.isDisabled() && await page.locator('#questionnaire').count() === 0, 'モード：使用中の設問がなければ演奏者でも answers にしない（設問欄なし・枠を選ぶまで無効）');
 // 無効化した設問は「使用中の設問」に数えない。
 const T2b = NAME + '２ｂ';
 const e2b = await mkEntry(T2b, { songs: ['A'], parts: ['Vo'], questions: [{ text: '休止中の設問', type: 'YesNo' }], phases: [{ name: '受付', maxPicks: 2 }] });
 sql.prepare('UPDATE EventQuestions SET Disabled = 1 WHERE EventId = ?').run(e2b.E);
 await assignTo(e2b.E, (await slotMap(e2b.E)).m['A/Vo'], ME);
 await reopen(e2b.E, T2b);
 check(await mode() === 'parts' && await submit.isDisabled(), 'モード：無効にした設問だけなら answers にしない');

 // ================= 〔2〕回答だけの更新 =================
 const T3 = NAME + '３';
 const e3 = await mkEntry(T3, { songs: ['A', 'B', 'C'], parts: ['Vo', 'Gt'], questions: [{ text: 'Q必須', type: 'YesNo', required: true }, { text: 'Q任意', type: 'YesNo' }, { text: '一言', type: 'Text', publicText: true }], phases: [{ name: '受付', maxPicks: 2 }, { name: '別受付', maxPicks: 2 }] });
 const [QR, QO, QT] = [e3.Q['Q必須'], e3.Q['Q任意'], e3.Q['一言']];
 const s3 = await slotMap(e3.E);
 await assignTo(e3.E, s3.m['A/Vo'], ME);
 putAnswer(QR, OTHER, 'YES'); putAnswer(QR, WATCHER, 'NO'); putAnswer(QO, OTHER, 'NO'); putAnswer(QT, OTHER, '他者の一言');
 await open(e3.E, T3);
 check(await waitChart('Q必須', ['YES 50%：1', 'NO 50%：1']).then(() => true, () => false) && JSON.stringify(await chart('Q任意')) === JSON.stringify(['NO 100%：1']) && JSON.stringify(await chartRows('一言')) === JSON.stringify(['他者の一言=1 人']), '公開集計：更新前は他の人の回答だけ');
 await page.evaluate(() => { window.__noReload = 1; });
 const g0 = guard(e3.E), p0 = bodies.length;
 await submit.click();
 check(await errText().then(t => t.includes('必須の設問に回答してください') && t.includes('Q必須')) && bodies.length === p0 && guard(e3.E) === g0 && await page.locator('.side .result').count() === 0, '必須の設問が未入力なら送信前にブロックする（POSTなし・DB不変・成功表示なし）');
 await field(QR).selectOption('YES');
 check(await page.locator('#entry-error').count() === 0, '回答すると必須エラーが消える');
 await commentBox.fill('  あい  ');
 await budget();
 await page.route('**/api/ui/events/*/answers', async route => { await sleep(700); await route.continue(); });
 await submit.dblclick();
 await page.waitForSelector('.side .result');
 await page.unroute('**/api/ui/events/*/answers');
 check(bodies.length === p0 + 1, '二重クリックでも回答更新の要求は1回だけ');
 const b1 = lastBody(), det3 = await apiGet('/api/ui/events/' + e3.E);
 check(Object.keys(b1).sort().join() === 'answers,operationId,phaseId' && !('comment' in b1) && !('slotIds' in b1), '本文は operationId・phaseId・answers だけ（slotIds なし・3文字未満の comment なし）');
 check(Object.keys(b1.answers).sort().join() === [QR, QO, QT].sort().join() && b1.answers[QR] === 'YES' && b1.answers[QO] === '' && b1.answers[QT] === '', 'answers は使用中の全設問をキー付きで送る（空欄は空文字）');
 check(b1.phaseId === det3.phaseId && /^[0-9a-f-]{36}$/.test(b1.operationId), 'phaseId（実効フェーズ）・operationId（GUID）を送る');
 check((await resultText()).includes('設問回答を更新しました（登録パートと登録数は変更していません）') && !(await resultText()).includes('コメントを投稿しました'), '結果に「設問回答を更新しました（登録パートと登録数は変更していません）」を示す');
 check(filled(e3.E).join() === [QR + '=YES'].join() && commentRows(e3.E).length === 0, 'DB：回答1件（YES）・コメントなし');
 check(JSON.stringify(opRows(e3.E)) === JSON.stringify([{ Kind: 'Answers', PhaseId: det3.phaseId, Reason: '', ResultJson: '[]' }]) && det3.slots.filter(s => s.isOwn).length === 1 && det3.ownPhaseSongs === 1, 'DB：操作記録は Kind=Answers 1件。登録パート・登録数は変わらない');
 check(await waitChart('Q必須', ['YES 67%：2', 'NO 33%：1']).then(() => true, () => false) && JSON.stringify(await chart('Q任意')) === JSON.stringify(['NO 100%：1']), '公開集計：保存直後にグラフが再描画される（YES 1→2・手動の再読込なし）');
 check(await page.evaluate(() => window.__noReload === 1) && await commentBox.inputValue() === '  あい  ', '未送信のコメント（3文字未満）は成功後も残り、ページも再読込していない');
 check(await mode() === 'answers' && await submit.isEnabled() && await field(QR).inputValue() === 'YES', '成功後も answers モードで入力値が残る');
 const posts1 = JSON.stringify(parts(e3.E));
 // YES→NO の移動、任意の YesNo と公開テキストの追加。
 await field(QR).selectOption('NO'); await field(QO).selectOption('YES'); await field(QT).fill('私の一言');
 await send();
 check(await waitChart('Q必須', ['YES 33%：1', 'NO 67%：2']).then(() => true, () => false) && await waitChart('Q任意', ['YES 50%：1', 'NO 50%：1']).then(() => true, () => false) && await waitRows('一言', ['他者の一言=1 人', '私の一言=1 人']).then(() => true, () => false), '公開集計：YES→NO の移動、任意設問・公開テキストの追加が即時に反映（グラフ・行）');
 check(filled(e3.E).join() === [QR + '=NO', QO + '=YES', QT + '=私の一言'].sort().join() && JSON.stringify(parts(e3.E)) === posts1 && opRows(e3.E).length === 2, 'DB：回答3件。登録パート・参加状態は不変（操作記録は2件）');
 // 空欄で未回答へ。
 await field(QO).selectOption(''); await field(QT).fill('');
 await send();
 check(await waitChart('Q任意', ['NO 100%：1']).then(() => true, () => false) && await waitRows('一言', ['他者の一言=1 人']).then(() => true, () => false) && filled(e3.E).join() === [QR + '=NO'].join(), '空欄で送った回答は消え、公開集計も未回答へ戻る（送った空文字が回答を消す）');
 check(Object.keys(lastBody().answers).length === 3 && lastBody().answers[QO] === '' && lastBody().answers[QT] === '', '空欄は空文字として全設問に含めて送る');
 // コメント同時投稿：3文字以上は comment を送り、投稿できたら欄を空にする。
 await commentBox.fill('三文字以上の更新コメント');
 check(await btnText() === '設問回答を更新・コメント投稿', 'コメント3文字以上で主ボタンに「・コメント投稿」');
 await send();
 check(lastBody().comment === '三文字以上の更新コメント' && (await resultText()).includes('コメントを投稿しました') && commentRows(e3.E).length === 1 && commentRows(e3.E)[0].Body === '三文字以上の更新コメント', 'コメント同時投稿：comment を送り、DBへ1件、結果に表示');
 await page.waitForFunction(() => document.querySelector('#event-comments')?.textContent.includes('三文字以上の更新コメント'));
 check(await commentBox.inputValue() === '' && await mode() === 'answers', 'コメントが投稿されたときだけ欄を空にする（投稿していない回答更新では空にしない）');
 check(JSON.stringify(parts(e3.E)) === posts1 && opRows(e3.E).length === 4 && opRows(e3.E).every(o => o.Kind === 'Answers'), 'DB：4回の更新を通じて登録パート・参加状態は不変（操作記録はすべて Answers）');

 // ================= 〔3〕実サーバーの409 =================
 // 入力欄へフォーカスを置くと定期再取得が止まる（enHold）ので、画面を開いた後のDB変更を確実に「古い画面」から送れる。
 const g3 = () => guard(e3.E);
 // 3-1 phaseChanged：画面を開いた後にフェーズが切り替わった。
 await field(QO).selectOption('YES'); await commentBox.fill('あい');
 await phaseSet(e3.E, [{ name: '受付', maxPicks: 2 }, { name: '別受付', maxPicks: 2 }], '別受付');
 const gp = g3(); await budget();
 const n31 = detailGets;
 await submit.click(); await page.waitForSelector('#entry-error'); await refetched(n31);
 check((await errText()).includes('フェーズが切り替わったため、何も更新していません') && await page.locator('.side .result').count() === 0 && g3() === gp, '409 phaseChanged（実サーバー）：「何も更新していません」を示し、成功を表示せず、DBは不変');
 check(await commentBox.inputValue() === 'あい' && await mode() === 'answers' && (await apiGet('/api/ui/events/' + e3.E)).phaseId !== lastBody().phaseId, 'phaseChanged：画面を更新しても入力（回答・コメント）は残り、再送は新しいフェーズで行う');
 await send();
 check(lastBody().phaseId === (await apiGet('/api/ui/events/' + e3.E)).phaseId && filled(e3.E).includes(QO + '=YES'), 'phaseChanged の後の再送は新しい phaseId で成功してDBへ反映');
 // 3-2 notParticipant：画面を開いた後に参加が外れた。
 await commentBox.fill('あい'); await field(QO).selectOption('NO');
 await assignTo(e3.E, s3.m['A/Vo'], null);
 const gn = g3(); await budget();
 const n32 = detailGets;
 await submit.click(); await page.waitForSelector('#entry-error'); await refetched(n32);
 check((await errText()).includes('参加していない') && (await errText()).includes('何も更新していません') && await page.locator('.side .result').count() === 0 && g3() === gn, '409 notParticipant（実サーバー）：参加していない旨を示し、成功を表示せず、DBは不変');
 await waitMode('spectator');
 check(await btnText() === '観覧のみで申し込む' && await commentBox.inputValue() === 'あい', 'notParticipant：画面を更新して未参加（観覧のみの申込み）へ戻る。未送信コメントは残る');
 await assignTo(e3.E, s3.m['A/Vo'], ME); await reopen(e3.E, T3);
 check(await mode() === 'answers', '（準備）参加を戻して answers へ');
 // 〔4〕の注入は、期限を閉じる前に行う。
 // ================= 〔4〕注入した応答と再送 =================
 const g4 = g3();
 await field(QO).selectOption('NO'); await commentBox.fill('あい');
 const stub = (status, body) => page.route('**/api/ui/events/*/answers', route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body ?? { error: 'x' }) }));
 const cases = [
  [409, { error: 'x', code: 'commentClosed' }, 'コメントの受付期限'],
  [409, { error: 'x', code: 'phaseClosed' }, '現在は設問回答を更新できません'],
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録'],
  [409, { error: 'x', code: 'notParticipant' }, '参加していない'],
  [400, { error: 'x', code: 'answers' }, '設問への回答'],
  [400, { error: 'x', code: 'comment' }, 'コメントは3文字以上'],
  [400, { error: 'x', code: 'body' }, '入力内容を受け付けられません'],
  [403, { error: 'x' }, '権限'],
  [404, { error: 'x' }, '見つからない'],
  [422, { error: 'x' }, '判定できない'],
  [429, { error: 'x' }, '操作が多すぎます'],
 ];
 for (const [status, bodyJson, text] of cases) {
  await stub(status, bodyJson);
  const nc = detailGets;
  await submit.click(); await page.waitForSelector('#entry-error'); dropped();
  await page.unroute('**/api/ui/events/*/answers');
  if (['phaseClosed', 'notParticipant'].includes(bodyJson.code)) await refetched(nc); // この2つは画面が詳細を取り直す
  check((await errText()).includes(text) && await page.locator('.side .result').count() === 0, `注入 ${status}${bodyJson.code ? ' ' + bodyJson.code : ''}：エラーを表示し、成功・結果を表示しない`);
  forget(/\/answers$/);
 }
 check(g3() === g4, '注入したエラーの間、DBは変わらない');
 await stub(500, { error: 'x' }); await submit.click(); await page.waitForSelector('#entry-error'); const op500 = lastBody().operationId; dropped(); await page.unroute('**/api/ui/events/*/answers');
 check((await errText()).includes('確認できません') && await page.locator('.side .result').count() === 0, '注入 500：更新されたか確認できないことを示し、成功と表示しない');
 await page.route('**/api/ui/events/*/answers', route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const opNet = lastBody().operationId; dropped(); await page.unroute('**/api/ui/events/*/answers');
 check(opNet === op500 && (await errText()).includes('再送'), '結果不明（500→通信失敗）の再送は同じ operationId を使う');
 await commentBox.fill('内容を変えます');
 await page.route('**/api/ui/events/*/answers', route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const opChanged = lastBody().operationId; dropped(); await page.unroute('**/api/ui/events/*/answers');
 check(opChanged !== op500 && g3() === g4, '内容を変えたら新しい operationId（結果不明の間もDBは変わらない）');
 // 形式違いの200は成功と表示しない（operationId不一致・status違い・answersSavedが整数でない・commentPostedが真偽値でない）。
 const malformed = [
  ['operationId 不一致', () => ({ operationId: 'x', status: 'updated', answersSaved: 1, commentPosted: false })],
  ['status 違い', op => ({ operationId: op, status: 'registered', answersSaved: 1, commentPosted: false })],
  ['answersSaved が整数でない', op => ({ operationId: op, status: 'updated', answersSaved: 'x', commentPosted: false })],
  ['commentPosted が真偽値でない', op => ({ operationId: op, status: 'updated', answersSaved: 1, commentPosted: 'no' })],
  ['本文なし', () => null],
 ];
 for (const [label, make] of malformed) {
  await page.route('**/api/ui/events/*/answers', route => { const op = JSON.parse(route.request().postData()).operationId, b = make(op); route.fulfill({ status: 200, contentType: 'application/json', body: b === null ? '' : JSON.stringify(b) }); });
  await submit.click(); await page.waitForSelector('#entry-error'); dropped(); await page.unroute('**/api/ui/events/*/answers');
  check((await errText()).includes('確認できませんでした') && await page.locator('.side .result').count() === 0, `形式違いの200（${label}）は成功と表示しない`);
 }
 check(g3() === g4, '形式違いの200の間もDBは変わらない');
 await send();
 check(lastBody().operationId === opChanged && filled(e3.E).includes(QO + '=NO') && commentRows(e3.E).length === 2 && commentRows(e3.E)[1].Body === '内容を変えます' && (await resultText()).includes('コメントを投稿しました'), '結果不明の後の再送は同じ operationId で成功し、DBへ回答とコメント1件が反映');
 check(opRows(e3.E).length === 6 && await commentBox.inputValue() === '', '再送の成功で操作記録は1件だけ増える（重複なし）');

 // 3-3 commentClosed：画面を開いた後に開催日が過去になった（期限が閉じた）。コメントを含む更新は全体が受け付けられない。
 await commentBox.fill('期限切れのコメント'); await field(QO).selectOption('YES');
 sql.prepare('UPDATE SessionEvents SET ScheduledDate = ?, PlannedEndAt = NULL WHERE Id = ?').run('2020-06-01T19:00:00+09:00', e3.E);
 const gc = g3(); await budget();
 await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('コメントの受付期限') && (await errText()).includes('何も更新していません') && await page.locator('.side .result').count() === 0 && g3() === gc, '409 commentClosed（実サーバー）：回答も保存せず、DBは不変');
 await reopen(e3.E, T3);
 check(await commentBox.isDisabled() && await mode() === 'answers' && await submit.isEnabled(), 'コメント受付終了後：コメント欄は無効だが、回答だけの更新は受け付ける');
 await field(QO).selectOption('YES'); await send();
 check(filled(e3.E).includes(QO + '=YES') && commentRows(e3.E).length === 2, 'コメント受付終了後も回答だけの更新は成功（コメントは増えない）');

 // ================= 〔5〕秘匿・端末ストレージ・demo =================
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), 'localStorage／sessionStorage（タブ選択以外）は使わない');
 const secret = [meRow.DisplayName, meRow.Email, ...rows('SELECT DisplayName, Email FROM AspNetUsers WHERE Id IN (?, ?)', OTHER, WATCHER).flatMap(r => [r.DisplayName, r.Email])].filter(x => x && x.length >= 3);
 const posted = allRequests.filter(r => /^(POST|PUT|PATCH|DELETE) /.test(r)).join('\n') + '\n' + allRequests.map(r => r.split(' ').slice(0, 2).join(' ')).join('\n');
 check(secret.length >= 2 && !secret.some(x => posted.includes(x)), '名前・メールを通信（送信本文・URL）に含めない');
 check(!logs.some(l => /answers|operationId|phaseId/.test(l)), 'consoleへ回答の内容を出さない');
 // demo：製品APIを呼ばない。
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/answers', { data: {} })).status()), 'demoに回答だけの更新APIは存在しない');
 const demoCalls = []; reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoCalls.push(r.method() + ' ' + u.pathname); });
 await reference.evaluate(() => { login('u1'); }); await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('[data-slot]');
 check(demoCalls.filter(c => /answers|registration|\/api\/ui\//.test(c)).length === 0, 'demoは従来のmock動作で、製品APIを呼ばない');
 // ================= 〔6〕コメントのみの投稿（WP17 PR④）。POST /api/ui/events/{id}/comments =================
 // 主ボタンの comment モード（枠未選択でコメント3文字以上・受付中）と独立モーダル「コメントを投稿」。本文は {operationId, comment} だけ。
 console.log('コメントのみの投稿UI: 主ボタンcommentモード・独立モーダル・各エラー・結果不明の再送・期限切れ（実製品ホスト・合成DB）');
 const CMT = /\/api\/ui\/events\/[^/]+\/comments$/, CMTGLOB = '**/api/ui/events/*/comments';
 const cbodies = [], cstamps = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && CMT.test(u.pathname)) { cbodies.push(JSON.parse(r.postData())); cstamps.push(Date.now()); } });
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、画面を開く・読み直す前に直近61秒の読取が上限に近いときだけ待つ。
 const rbudget = async (n = 12) => { for (;;) { const now = Date.now(); if (readStamps.filter(x => now - x < 61000).length + n <= 160) return; waited.read += 1500; await sleep(1500); } };
 const ropen = async (E, title) => { await rbudget(); await open(E, title); }, rreopen = async (E, title) => { await rbudget(); await reopen(E, title); };
 const clast = () => cbodies[cbodies.length - 1];
 const cdropped = () => { cstamps.pop(); ipStamps.pop(); cbodies.pop(); };
 const cbudget = async (n = 1) => { for (;;) { const now = Date.now(), a = cstamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (a.length + n <= 15 && ip.length + n <= 100) return; waited.comment += 1500; await sleep(1500); } };
 const cmtRows = E => rows('SELECT Id, Body, UserId FROM EventComments WHERE EventId = ? ORDER BY rowid', E);
 const cmtOps = E => rows('SELECT Id, Kind, ActorId, CommentId, length(RequestHash) AS HashLength FROM CommentOperations WHERE EventId = ? ORDER BY rowid', E);
 const cmtAudits = E => rows("SELECT Action, EntityId, ActorId FROM Audits WHERE EntityId = ? AND Action = 'CommentCreated'", E);
 const cguard = E => JSON.stringify([parts(E), answerRows(E), cmtRows(E), cmtOps(E), opRows(E)]);
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
 const dlg = page.locator('#dialog'), mField = page.locator('#dialog-body [name=Comment]'), mSubmit = page.locator('#modal-submit'), mCancel = page.locator('#cancel');
 const openCm = async () => { await rbudget(5); await page.locator('[data-event-tab="roster"]').click(); await page.locator('#comment-only').click(); await page.waitForSelector('#dialog-body [name=Comment]'); await page.evaluate(() => document.querySelector('[data-event-tab="main"]').click()); };
 const dialogClosed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && !document.querySelector('#dialog').dataset.commentEditor);
 const closeCm = async how => { if (how === 'escape') await page.keyboard.press('Escape'); else await page.locator(how === 'cancel' ? '#cancel' : '#dialog-close').click(); await dialogClosed(); };
 const mErr = async () => (await page.locator('#modal-error').textContent()).trim();
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && getComputedStyle(t).display !== 'none' ? t.textContent : ''; });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });
 const csend = async () => { const n = detailGets; await cbudget(); await rbudget(5); await submit.click(); await page.waitForSelector('.side .result'); await refetched(n); };
 const stubC = (status, body) => page.route(CMTGLOB, route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body ?? { error: 'x' }) }));
 const mClick = async () => { await cbudget(); await rbudget(5); await mSubmit.click(); };
 const mWaitErr = text => page.waitForFunction(t => document.querySelector('#modal-error').textContent.includes(t), text);

 lap('〔6〕開始');
 // ---- 6-1 主ボタンの comment モード（演奏者・設問なし）。投稿の本文・DB・一覧 ----
 const T6 = NAME + '６';
 const e6 = await mkEntry(T6, { songs: ['A', 'B'], parts: ['Vo'], questions: [], phases: [{ name: '受付', maxPicks: 2 }] });
 const s6 = await slotMap(e6.E);
 await assignTo(e6.E, s6.m['A/Vo'], ME);
 await rreopen(e6.E, T6);
 check(await mode() === 'parts' && await submit.isDisabled() && await commentBox.isEnabled(), 'comment：設問なしの演奏者は、コメントなしでは parts（無効）のまま。コメント欄は有効');
 await commentBox.fill('あい');
 check(await mode() === 'parts' && await submit.isDisabled() && await btnText() === '選択したパートに参加登録', 'comment：3文字未満では comment にしない');
 await commentBox.fill('  あいう  ');
 check(await mode() === 'comment' && await btnText() === 'コメントを投稿' && await submit.isEnabled(), 'comment：枠未選択でコメント3文字以上なら主ボタンは「コメントを投稿」（data-entry-mode=comment）');
 await cell(s6.m['B/Vo']).click();
 check(await mode() === 'parts' && (await btnText()) === '選択したパートに参加登録・コメント投稿', 'comment：枠を選べば parts（コメント同時投稿）が優先');
 await page.locator('#selection-list [data-remove="' + s6.m['B/Vo'] + '"]').click();
 check(await mode() === 'comment' && await btnText() === 'コメントを投稿', 'comment：選択を外すと comment へ戻る');
 const p6 = JSON.stringify([parts(e6.E), answerRows(e6.E)]), a0 = bodies.length, c0 = cbodies.length;
 await cbudget();
 await page.route(CMTGLOB, async route => { await sleep(700); await route.continue(); });
 const n61 = detailGets;
 await submit.dblclick();
 await page.waitForSelector('.side .result'); await refetched(n61);
 await page.unroute(CMTGLOB);
 check(cbodies.length === c0 + 1 && bodies.length === a0, '二重クリックでもコメントの要求は1回だけ（回答・登録のAPIは呼ばない）');
 const cb1 = clast();
 check(Object.keys(cb1).sort().join() === 'comment,operationId' && cb1.comment === 'あいう' && GUID.test(cb1.operationId), '本文は operationId と trim 済みの comment だけ（phaseId・slotIds・answers なし）');
 const cm1 = cmtRows(e6.E), co1 = cmtOps(e6.E);
 check(cm1.length === 1 && cm1[0].Body === 'あいう' && cm1[0].UserId === ME, 'DB：コメント1件（trim済み・本人）');
 check(co1.length === 1 && co1[0].Kind === 'Post' && co1[0].ActorId === ME && co1[0].CommentId === cm1[0].Id && co1[0].HashLength === 64 && co1[0].Id.startsWith('cmt:'), 'DB：操作記録は Kind=Post・本人・CommentId・64桁のハッシュ');
 check(cmtAudits(e6.E).length === 1 && cmtAudits(e6.E)[0].ActorId === ME, 'DB：監査 CommentCreated は1件');
 check(JSON.stringify([parts(e6.E), answerRows(e6.E)]) === p6 && opRows(e6.E).length === 0, 'DB：登録パート・参加状態・回答・登録の操作記録は変わらない');
 check((await resultText()).includes('コメントを投稿しました') && await commentBox.inputValue() === '' && await errText() === '', '結果に「コメントを投稿しました」。コメント欄は空になる');
 await page.waitForFunction(() => document.querySelector('#event-comments')?.textContent.includes('あいう'));
 check(await mode() === 'parts' && await submit.isDisabled(), '投稿後は comment モードを抜ける（コメント欄が空）');

 lap('6-1完了');
 // ---- 6-2 Viewフェーズでも投稿できる（演奏者）。モーダルでも。編集modeでは不可 ----
 await viewPhase(e6.E);
 await rreopen(e6.E, T6);
 check(await commentBox.isEnabled() && await mode() === 'parts' && await submit.isDisabled(), 'View：コメントなしでは無効、コメント欄は有効');
 await commentBox.fill('ビューフェーズの投稿');
 check(await mode() === 'comment' && await submit.isEnabled() && await btnText() === 'コメントを投稿', 'View：コメント3文字以上で comment モード');
 await csend();
 check(clast().comment === 'ビューフェーズの投稿' && cmtRows(e6.E).length === 2 && cmtRows(e6.E)[1].Body === 'ビューフェーズの投稿' && cmtAudits(e6.E).length === 2, 'View：コメントがDBへ（監査も1件増える）');
 await openCm();
 await mField.fill('ビューのモーダル投稿');
 check(await mSubmit.isEnabled(), 'View：モーダルの「コメントを投稿」が有効');
 { const n = detailGets; await mClick(); await dialogClosed(); await refetched(n); }
 check(cmtRows(e6.E).length === 3 && cmtRows(e6.E)[2].Body === 'ビューのモーダル投稿' && clast().comment === 'ビューのモーダル投稿', 'View：モーダルからも投稿できる');
 asAdmin();
 await rreopen(e6.E, T6);
 await page.locator('#edit-event').click(); await page.waitForSelector('#release-panel');
 check(await mode() === 'parts' && await submit.isDisabled() && await commentBox.isDisabled() && await page.locator('#comment-only').isDisabled(), '編集mode：主ボタン・コメント欄・「コメントのみ投稿」とも無効');
 asNormal();
 await phaseSet(e6.E, [{ name: '受付', maxPicks: 2 }], '受付');

 lap('6-2完了');
 // ---- 6-3 主ボタン（inline）の注入エラーと再送 ----
 await rreopen(e6.E, T6);
 await commentBox.fill('インラインの注入');
 const gi = cguard(e6.E);
 const injectI = [
  [409, { error: 'x', code: 'commentClosed' }, 'コメントの受付期限を過ぎています'],
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録'],
  [400, { error: 'x', code: 'comment' }, 'コメントは3文字以上2000文字以内'],
  [404, { error: 'x' }, '見つからない'],
  [429, { error: 'x' }, '操作が多すぎます'],
 ];
 for (const [status, bodyJson, text] of injectI) {
  await stubC(status, bodyJson);
  const nc = detailGets;
  await submit.click(); await page.waitForSelector('#entry-error'); cdropped();
  await page.unroute(CMTGLOB);
  if (bodyJson.code === 'commentClosed') await refetched(nc);
  check((await errText()).includes(text) && await page.locator('.side .result').count() === 0 && await commentBox.inputValue() === 'インラインの注入', `inline 注入 ${status}${bodyJson.code ? ' ' + bodyJson.code : ''}：エラーを表示し、成功を表示せず、入力は残る`);
  forget(/\/comments$/);
 }
 check(cguard(e6.E) === gi, 'inline：注入したエラーの間、DBは変わらない');
 await stubC(500, { error: 'x' }); await submit.click(); await page.waitForSelector('#entry-error'); const iop = clast().operationId; cdropped(); await page.unroute(CMTGLOB);
 check((await errText()).includes('確認できません') && await page.locator('.side .result').count() === 0, 'inline 500：投稿されたか確認できない旨を示し、成功と表示しない');
 await page.route(CMTGLOB, route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const iopNet = clast().operationId; cdropped(); await page.unroute(CMTGLOB);
 check(iopNet === iop, 'inline 結果不明（500→通信失敗）の再送は同じ operationId');
 await csend();
 check(clast().operationId === iop && cmtRows(e6.E).length === 4 && cmtRows(e6.E)[3].Body === 'インラインの注入' && cmtOps(e6.E).length === 4, 'inline 再送の成功：同じ operationId でコメント1件だけ増える');

 lap('6-3完了');
 // ---- 6-4 独立モーダル（参加していない人・設問あり） ----
 const T7 = NAME + '７';
 const e7 = await mkEntry(T7, { songs: ['A'], parts: ['Vo'], questions: [{ text: '参加できますか', type: 'YesNo' }], phases: [{ name: '受付', maxPicks: 2 }] });
 await rreopen(e7.E, T7);
 check(await mode() === 'spectator' && await page.locator('#comment-only').isEnabled(), 'モーダル：本人は参加していない（観覧のみの申込みモード）。「コメントのみ投稿」は有効');
 await openCm();
 check(await mSubmit.isDisabled() && (await mSubmit.textContent()) === 'コメントを投稿' && !(await page.locator('#dialog-body').textContent()).includes('投稿保存は未接続'), 'モーダル：空では「コメントを投稿」が無効。「未接続」の注記は出さない');
 for (const [value, ok, label] of [['   \n  ', false, '空白と改行だけ'], [' あい ', false, 'trim後2文字'], ['🎹🎸', false, '絵文字2つ（コードポイントで数える）'], ['🎹🎸🎻', true, '絵文字3つ'], ['  あいう  ', true, 'trim後3文字']]) {
  await mField.fill(value);
  check(await mSubmit.isEnabled() === ok, `モーダル：${label}は${ok ? '有効' : '無効'}`);
 }
 const c4 = cbodies.length, g7 = cguard(e7.E);
 await mField.fill('保持する下書き');
 for (const how of ['close', 'escape']) { await closeCm(how); await openCm(); check(await mField.inputValue() === '保持する下書き', `モーダル：${how === 'close' ? '×' : 'Escape'}ではPOSTせず本文を保持`); }
 await closeCm('cancel'); await openCm();
 check(await mField.inputValue() === '' && await mSubmit.isDisabled() && cbodies.length === c4 && cguard(e7.E) === g7, 'モーダル：キャンセルは本文を破棄（POSTなし・DB不変）');
 // 送信中：×・Escape・キャンセルでは閉じず、二重クリックでも1回。
 await mField.fill('  モーダルからの投稿  ');
 let release; const gate = new Promise(r => { release = r; });
 await page.route(CMTGLOB, async route => { await gate; await route.continue(); });
 await cbudget();
 const n64 = detailGets;
 await mSubmit.dblclick();
 await page.waitForFunction(() => document.querySelector('#modal-form').getAttribute('aria-busy') === 'true');
 while (cbodies.length < c4 + 1) await sleep(20); // 要求の発行（CSRF取得の後）を待つ。送信中表示はその前から始まる
 await page.locator('#dialog-close').click({ force: true }); await page.keyboard.press('Escape'); await sleep(250); // dialog の cancel／close は非同期なので、閉じないことを少し待って確かめる
 const busyState = { open: await dlg.evaluate(d => d.open), submitDisabled: await mSubmit.isDisabled(), cancelDisabled: await mCancel.isDisabled(), readOnly: await mField.evaluate(f => f.readOnly), posts: cbodies.length - c4 };
 if (!(busyState.open && busyState.submitDisabled && busyState.cancelDisabled && busyState.readOnly && busyState.posts === 1)) console.log('診断(送信中の状態) ' + JSON.stringify(busyState));
 check(busyState.open && busyState.submitDisabled && busyState.cancelDisabled && busyState.readOnly && busyState.posts === 1, '送信中：×・Escape で閉じず、キャンセルとボタンは無効、本文は固定。二重クリックでも要求は1回');
 release(); await dialogClosed(); await page.unroute(CMTGLOB); await refetched(n64);
 const cb7 = clast();
 check(cbodies.length === c4 + 1 && Object.keys(cb7).sort().join() === 'comment,operationId' && cb7.comment === 'モーダルからの投稿' && GUID.test(cb7.operationId), 'モーダル：本文は operationId と trim 済みの comment だけ');
 check(cmtRows(e7.E).length === 1 && cmtRows(e7.E)[0].Body === 'モーダルからの投稿' && cmtRows(e7.E)[0].UserId === ME && cmtOps(e7.E).length === 1 && cmtOps(e7.E)[0].Kind === 'Post' && cmtAudits(e7.E).length === 1 && opRows(e7.E).length === 0 && answerRows(e7.E).length === 0 && !JSON.parse(parts(e7.E))[0].some(r => r.AssignedUserId) && JSON.parse(parts(e7.E))[1].length === 0, 'DB：参加していない人のコメント1件・操作記録 Post・監査1件。登録・回答は書かれない');
 check(await toastText() === 'コメントを投稿しました', '成功のトースト「コメントを投稿しました」');
 await page.waitForFunction(() => document.querySelector('#event-comments')?.textContent.includes('モーダルからの投稿'));
 await openCm();
 check(await mField.inputValue() === '' && await mSubmit.isDisabled(), '成功で下書きを破棄（開き直すと空）');
 lap('6-4 送信中・成功まで');
 // 注入：確定的なエラーはモーダルを開いたまま表示し、成功を表示しない。
 const mCases = [
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録'],
  [400, { error: 'x', code: 'comment' }, 'コメントは3文字以上2000文字以内'],
  [400, { error: 'x', code: 'body' }, '入力内容を受け付けられません'],
  [403, { error: 'x' }, '権限'],
  [404, { error: 'x' }, '見つからない'],
  [422, { error: 'x' }, '判定できない'],
  [429, { error: 'x' }, '操作が多すぎます'],
  [409, { error: 'x', code: 'commentClosed' }, 'コメントの受付期限を過ぎています'],
 ];
 const g7b = cguard(e7.E);
 let opPrev = null;
 for (const [status, bodyJson, text] of mCases) {
  await mField.fill('注入テスト本文'); await clearToast();
  await stubC(status, bodyJson);
  await mSubmit.click(); await mWaitErr(text); const opNow = clast().operationId; cdropped();
  await page.unroute(CMTGLOB);
  check((await mErr()).includes(text) && await dlg.evaluate(d => d.open) && await toastText() === '' && (opPrev === null || opNow !== opPrev), `モーダル 注入 ${status}${bodyJson.code ? ' ' + bodyJson.code : ''}：エラーを表示し、閉じず、トーストも出さない。確定した失敗の次は新しい operationId`);
  opPrev = opNow;
  if (bodyJson.code === 'commentClosed') check(await mSubmit.isDisabled() && await mField.inputValue() === '注入テスト本文', 'モーダル commentClosed：受付終了を示し、投稿ボタンを無効にして本文は残す');
  forget(/\/comments$/);
 }
 check(cguard(e7.E) === g7b, 'モーダル：注入したエラーの間、DBは変わらない');
 lap('6-4 注入エラーまで');
 // 結果不明：同じ本文なら同じ operationId で再送。本文を変えたら新しい operationId。
 await mField.fill('結果不明の本文'); await clearToast();
 await stubC(500, { error: 'x' }); await mClick(); await mWaitErr('確認できません'); const cop500 = clast().operationId; cdropped(); await page.unroute(CMTGLOB);
 check((await mErr()).includes('再送') && await toastText() === '' && await dlg.evaluate(d => d.open) && await mSubmit.isEnabled(), '注入 500：投稿されたか確認できない旨と再送の案内。成功と表示しない');
 await page.route(CMTGLOB, route => route.abort('failed'));
 await mClick(); await mWaitErr('通信に失敗'); const copNet = clast().operationId; cdropped(); await page.unroute(CMTGLOB);
 check(copNet === cop500, '結果不明（500→通信失敗）の再送は同じ operationId');
 const cmalformed = [
  ['operationId 不一致', () => ({ operationId: 'x', status: 'posted' })],
  ['status 違い', op => ({ operationId: op, status: 'updated' })],
  ['余分な項目', op => ({ operationId: op, status: 'posted', extra: 1 })],
  ['status なし', op => ({ operationId: op })],
  ['本文なし', () => null],
 ];
 for (const [label, make] of cmalformed) {
  await page.route(CMTGLOB, route => { const op = JSON.parse(route.request().postData()).operationId, b = make(op); route.fulfill({ status: 200, contentType: 'application/json', body: b === null ? '' : JSON.stringify(b) }); });
  await mClick(); await mWaitErr('確認できませんでした'); const o = clast().operationId; cdropped(); await page.unroute(CMTGLOB);
  check(o === cop500 && await toastText() === '' && await dlg.evaluate(d => d.open), `形式違いの200（${label}）は成功と表示せず、同じ operationId で再送できる`);
 }
 check(cguard(e7.E) === g7b, '結果不明の間もDBは変わらない');
 await mField.fill('内容を変えます');
 await page.route(CMTGLOB, route => route.abort('failed'));
 await mClick(); await mWaitErr('通信に失敗'); const copChanged = clast().operationId; cdropped(); await page.unroute(CMTGLOB);
 check(copChanged !== cop500 && cguard(e7.E) === g7b, '本文を変えたら新しい operationId');
 { const n = detailGets; await mClick(); await dialogClosed(); await refetched(n); }
 check(clast().operationId === copChanged && cmtRows(e7.E).length === 2 && cmtRows(e7.E)[1].Body === '内容を変えます' && cmtOps(e7.E).length === 2 && cmtAudits(e7.E).length === 2, '結果不明の後の再送は同じ operationId で成功し、コメント1件だけ増える');
 lap('6-4 結果不明まで');
 // 401：本人入力とモーダルを消してログインへ。サーバーのセッションは有効なので再読込で戻る。
 await openCm(); await mField.fill('失効時に消す下書き'); await clearToast();
 await stubC(401, { error: 'x' }); await mClick(); await page.waitForSelector('#login-form'); cdropped(); await page.unroute(CMTGLOB); forget(/\/comments$/);
 check(await dlg.evaluate(d => !d.open) && await toastText() === '' && cmtRows(e7.E).length === 2, '401：モーダルを閉じてログインへ戻し、成功を表示しない（DB不変）');
 await rbudget(); await page.reload(); await page.waitForSelector('.hero h1');
 await ropen(e7.E, T7); await openCm();
 check(await mField.inputValue() === '', '401の後に旧本人の下書きを復活させない');
 // 実サーバーの 409 commentClosed：モーダルを開いた後に期限が閉じた。
 await mField.fill('期限切れのコメント'); await clearToast();
 sql.prepare('UPDATE SessionEvents SET ScheduledDate = ?, PlannedEndAt = NULL WHERE Id = ?').run('2020-06-01T19:00:00+09:00', e7.E);
 const g7c = cguard(e7.E);
 await mClick(); await mWaitErr('コメントの受付期限');
 check((await mErr()).includes('何も投稿していません') && await toastText() === '' && cguard(e7.E) === g7c && await mSubmit.isDisabled(), '409 commentClosed（実サーバー）：投稿せず、受付終了を示し、DBは不変');
 await closeCm('cancel');
 await rreopen(e7.E, T7);
 check(await commentBox.isDisabled() && await page.locator('#comment-only').isDisabled() && await mode() === 'spectator', '受付終了後：コメント欄と「コメントのみ投稿」は無効（観覧のみの申込みは別の受付）');

 lap('6-4完了');
 // ---- 6-5 秘匿・端末ストレージ ----
 const posted6 = JSON.stringify(cbodies) + '\n' + allRequests.filter(r => / \/api\/ui\/events\/[^/]+\/comments/.test(r)).join('\n');
 check(cbodies.length >= 7 && !secret.some(x => posted6.includes(x)), 'コメントの通信（送信本文・URL）に名前・メールを含めない');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), 'コメント：localStorage／sessionStorage（タブ選択以外）は使わない');
 check(!logs.some(l => /comments|operationId/.test(l)), 'consoleへコメントの内容を出さない');
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/comments', { data: {} })).status()), 'demoにコメントのみの投稿APIは存在しない');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0');
 lap('完了');
 console.log('  （回答更新の要求 ' + stamps.length + '・書込み要求 ' + ipStamps.length + '）');
}

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
