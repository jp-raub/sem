'use strict';
// 本人の演奏登録UI（WP15 PR③b）と観覧のみの申込みUI（WP16 PR②）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_ENTRY=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（POST /api/ui/events/{id}/registration）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（イベント・曲・設問・フェーズの用意、他の人による先取り）は、合成DBへ node:sqlite と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 確認できること／できないことは docs/ui/EVENT-ENTRY-CONNECTION.ja.md の「UI接続（WP15 PR③b）」に記す。
const NAME = '合成登録センチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const REG = /\/api\/ui\/events\/[^/]+\/registration$/;
const SPE = /\/api\/ui\/events\/[^/]+\/spectator$/;

async function run({ page, context, reference, base, check, database, readLimits, errors, demoBase }) {
 console.log('演奏登録UI: 空き枠の選択・設問回答・コメント同時投稿（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_ENTRY_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（書込み・送信本文・時刻） ----
 const writes = [], bodies = [], stamps = [], ipStamps = [], logs = [], sbodies = [], sstamps = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push(r.method() + ' ' + u.pathname); if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  if (r.method() === 'POST' && REG.test(u.pathname)) { bodies.push(JSON.parse(r.postData())); stamps.push(Date.now()); }
  if (r.method() === 'POST' && SPE.test(u.pathname)) { sbodies.push(JSON.parse(r.postData())); sstamps.push(Date.now()); }
 });
 page.on('console', m => logs.push(m.text()));
 const regPosts = () => bodies.length;
 // 登録の流量制限（利用者別20/分・IP別120/分）に触れないよう、直近61秒の送信が上限に近いときだけ待つ。
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), a = stamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (a.length + n <= 15 && ip.length + n <= 100) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); };
 const mkStamps = [];
 const dropped = () => { stamps.pop(); ipStamps.pop(); bodies.pop(); };
 const sdropped = () => { sstamps.pop(); ipStamps.pop(); sbodies.pop(); };
 const sbudget = async (n = 1) => { for (;;) { const now = Date.now(), a = sstamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (a.length + n <= 14 && ip.length + n <= 100) return; await sleep(1500); } }; // 注入した応答はサーバーへ届かないので流量に数えない
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 合成データの用意 ----
 const asAdmin = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 const asNormal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 const phaseSet = async (E, list, activeName) => {
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const custom = list.map((c, i) => { const ex = ed.phases.find(p => p.kind === 'Custom' && p.name === c.name); return { ...(ex ? { id: ex.id } : { key: 'p' + i }), name: c.name, maxPicks: c.maxPicks, activateAt: null, deactivateAt: null }; });
  const act = custom.find(c => c.name === activeName);
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: act.id ?? null, activePhaseKey: act.key ?? null, custom, deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status() + ' ' + await r.text());
 };
 const mkEntry = async (title, { songs = ['A', 'B', 'C'], parts = ['Vo', 'Gt'], questions = [], phases = [{ name: '受付', maxPicks: 2 }], capacity = null } = {}) => {
  for (;;) { const now = Date.now(); if (mkStamps.filter(t => now - t < 61000).length + 8 <= 48) break; await sleep(1500); } // 用意の要求（作成・タイムテーブル・設問・フェーズ。1回あたり6〜8件）もIP別 60/分・作成 10/分の流量に触れないよう数える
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
   const q = await apiPost('/api/ui/events/' + E + '/questions', { operationId: crypto.randomUUID(), expectedVersion: qe.questionVersion, questions: questions.map(x => ({ id: null, text: x.text, type: x.type, required: !!x.required, disabled: false, public: false, publicText: false })), deleted: [] });
   if (q.status() !== 200) throw Error('設問の用意に失敗 ' + q.status());
   Q = Object.fromEntries((await q.json()).questions.map(x => [x.text, x.id]));
  }
  await phaseSet(E, phases, phases[0].name);
  if (capacity !== null) sql.prepare('UPDATE SessionEvents SET Capacity = ? WHERE Id = ?').run(capacity, E);
  asNormal();
  return { E, Q, D };
 };
 const slotMap = async E => { const d = await apiGet('/api/ui/events/' + E), m = {}; for (const s of d.slots) { const row = d.timetable.rows.find(r => r.songId === s.songId), def = d.definitions.find(x => x.id === s.definitionId); m[row.title + '/' + def.name] = s.id; } return { m, d }; };
 const owner = id => get('SELECT AssignedUserId AS u, PhaseId AS p FROM SongParts WHERE Id = ?', id);
 const assignTo = async (E, id, user) => sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?').run(user, (await apiGet('/api/ui/events/' + E)).phaseId, id);
 const mine = E => rows('SELECT Id FROM SongParts WHERE EventId = ? AND AssignedUserId = ?', E, ME).length;
 const answerRows = E => rows('SELECT QuestionId, Value FROM EventQuestionAnswers WHERE UserId = ? AND QuestionId IN (SELECT Id FROM EventQuestions WHERE EventId = ?) ORDER BY QuestionId', ME, E);
 const commentRows = E => rows('SELECT Body FROM EventComments WHERE EventId = ? AND UserId = ?', E, ME);
 const guard = E => JSON.stringify([rows('SELECT Id, AssignedUserId, PhaseId FROM SongParts WHERE EventId = ? ORDER BY Id', E), answerRows(E), commentRows(E), get('SELECT COUNT(*) AS c FROM RegistrationOperations WHERE EventId = ?', E).c]);

 // ---- 画面操作 ----
 const open = async (E, title) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title);; await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {}); // 開いた直後は再描画が続けて走る（hashchangeと認証の再取得）。落ち着いてから操作する（CIで選択直後の再描画に当たり押せなくなる競合を防ぐ）
 };
 const cell = id => page.locator('[data-slot="' + id + '"]');
 const { subLoc, applyOn, dismiss, go, submit } = require('./entry-flow-helpers.cjs')(page);
 const errText = async () => (await page.locator('#entry-error').count()) ? await page.locator('#entry-error').textContent() : '';
 const resultText = async () => (await page.locator('.side .result').count()) ? await page.locator('.side .result').textContent() : '';
 const waitDone = () => page.waitForFunction(() => document.querySelector('.side .result') || document.querySelector('#entry-error') || !document.querySelector('#entry-dialog'));
 const answerField = id => page.locator('[data-answer="' + id + '"]');
 const lastBody = () => bodies[bodies.length - 1];

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();

 // ================= 1. 画面の骨格・設問・必須ブロック・コメント3文字未満・成功 =================
 const T1 = NAME + '１';
 const e1 = await mkEntry(T1, { songs: ['A', 'B', 'C'], parts: ['Vo', 'Gt'], questions: [{ text: '参加できますか', type: 'YesNo', required: true }, { text: '一言', type: 'Text' }], phases: [{ name: '受付', maxPicks: 2 }] });
 sql.prepare('INSERT INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES (?,?,?,?)').run(e1.Q['一言'], ME, '保存済みの一言', '2031-01-01T00:00:00.000Z');
 const s1 = await slotMap(e1.E);
 await open(e1.E, T1);
 check(await page.locator('#entry-panel #questionnaire').count() === 0 && await page.locator('#apply-parts').isDisabled() && await page.locator('#apply-spectator').isEnabled() && (await page.locator('#apply-parts').textContent()) === '演奏パート参加を申し込み' && (await page.locator('#apply-spectator').textContent()) === '観覧のみ参加を申し込み', '表の下に2つの申込みボタン（枠未選択ならパート参加は押せず、観覧のみは押せる）。設問は申込み欄に出さない');
 await page.locator('#apply-spectator').click(); await subLoc.waitFor();
 check(await page.locator('#entry-dialog #questionnaire label').count() === 2 && await page.locator('#entry-dialog #questionnaire .error', { hasText: '必須' }).count() === 1, '設問フォームは申込みのモーダルに entryQuestions から描き、必須・任意を表示');
 check(await answerField(e1.Q['一言']).inputValue() === '保存済みの一言' && await answerField(e1.Q['参加できますか']).inputValue() === '', '保存済みの回答（ownAnswers）を初期表示');
 check(await subLoc.getAttribute('data-entry-mode') === 'spectator' && (await subLoc.textContent()) === '申し込み', '観覧のみのモーダルの確定ボタンは「申し込み」（WP16）');
 await dismiss();
 check(await page.locator('.cell.empty[data-slot]').evaluateAll(bs => bs.length === 6 && bs.every(b => !b.disabled && b.getAttribute('aria-pressed') === 'false')), '受付中は空き枠を選べる（6枠）');
 await page.locator('#apply-spectator').click(); await subLoc.waitFor();
 check(await page.locator('#comment-input').isEnabled() && (await page.locator('label:has(#comment-input)').textContent()).includes('コメント（任意・3文字以上）'), 'コメント入力欄（#comment-input）を申込みのモーダルに表示');
 await dismiss();
 await cell(s1.m['A/Vo']).click(); await cell(s1.m['B/Gt']).click();
 check(await page.locator('#selection-list .chip').count() === 2 && await cell(s1.m['A/Vo']).getAttribute('aria-pressed') === 'true' && await cell(s1.m['A/Vo']).evaluate(b => b.classList.contains('selected')) && await page.locator('#apply-parts').isEnabled(), '選択した枠は候補（chip）と選択状態に出る');
 await cell(s1.m['C/Vo']).click();
 check(await page.locator('#entry-warning').count() === 1 && await page.locator('#apply-parts').isDisabled() && await page.locator('#entry-warning').textContent().then(t => t.includes('2曲')), '曲数上限を超える選択は警告して送信を防ぐ');
 await page.locator('#selection-list [data-remove="' + s1.m['C/Vo'] + '"]').click();
 check(await page.locator('#entry-warning').count() === 0 && await page.locator('#apply-parts').isEnabled() && await page.locator('#selection-list .chip').count() === 2, '候補の×で選択を外すと警告が消える');
 const before = regPosts(), guardBefore = guard(e1.E);
 await submit.click();
 check(await errText().then(t => t.includes('必須の設問に回答してください') && t.includes('参加できますか')) && regPosts() === before && guard(e1.E) === guardBefore, '必須の設問が未入力なら送信前にブロックする（POSTなし・DB不変）');
 check(await page.locator('.side .result').count() === 0, 'ブロックを成功と表示しない');
 await answerField(e1.Q['参加できますか']).selectOption('YES');
 check(await page.locator('#entry-error').count() === 0, '回答すると必須エラーが消える');
 // 3文字未満のコメントは送らない（trim後）。
 await page.locator('#comment-input').fill('  あい  ');
 // 二重クリック防止：応答を遅らせて2回押す。
 await budget();
 await page.route('**/api/ui/events/*/registration', async route => { await sleep(700); await route.continue(); });
 const posts0 = regPosts();
 await submit.dblclick();
 await page.waitForSelector('.side .result');
 await page.unroute('**/api/ui/events/*/registration');
 check(regPosts() === posts0 + 1, '二重クリックでも登録要求は1回だけ');
 const b1 = lastBody();
 check(Object.keys(b1).sort().join() === 'answers,operationId,phaseId,requireLock,slotIds' && !('comment' in b1), '3文字未満のコメントは comment を送らない');
 check(Object.keys(b1.answers).sort().join() === [e1.Q['参加できますか'], e1.Q['一言']].sort().join() && b1.answers[e1.Q['参加できますか']] === 'YES' && b1.answers[e1.Q['一言']] === '保存済みの一言', 'answers は有効な全設問をキー付きで送る（保存済みの回答も含む）');
 const det1 = await apiGet('/api/ui/events/' + e1.E);
 check(b1.phaseId === det1.phaseId && /^[0-9a-f-]{36}$/.test(b1.operationId) && b1.slotIds.length === 2, 'phaseId（実効フェーズ）・operationId（GUID）・slotIds を送る');
 const res1 = await resultText();
 check(res1.includes('処理結果') && res1.includes('A / Vo：登録完了') && res1.includes('B / Gt：登録完了') && res1.includes('設問への回答を保存しました') && !res1.includes('コメントを投稿しました'), '行別の結果と回答の保存を表示（コメントは投稿していない）');
 check(await page.evaluate(() => document.activeElement?.matches('#entry-panel .result') === true), '登録の送信後、キーボードの位置は処理結果へ移る（登録欄の描き直しで失われない）');
 check(mine(e1.E) === 2 && answerRows(e1.E).length === 2 && commentRows(e1.E).length === 0, 'DB：2枠が本人へ・回答保存・コメントなし');
 await page.waitForFunction(() => document.querySelector('.quota strong')?.textContent.trim().startsWith('2'));
 check(await page.locator('.quota strong').textContent().then(t => t.replace(/\s+/g, '') === '2/2') && await cell(s1.m['A/Vo']).count() === 0 && await page.locator('.cell.mine').count() >= 2, '成功後に詳細を再読込（曲数 2/2・自分の枠が表示）');
 check(await page.locator('.side .result').count() === 1 && await page.locator('#selection-list .chip').count() === 0, '再読込後も結果を残し、選択は空');
 // 上限に達した後はUIが選択を防ぐ。
 await cell(s1.m['C/Vo']).click();
 check(await page.locator('#entry-warning').count() === 1 && await page.locator('#apply-parts').isDisabled(), '上限到達後の新しい曲の選択は警告して送信を防ぐ');
 await page.locator('#selection-list [data-remove]').click();

 // ================= 2. コメント同時投稿・先着負け（taken）・別の曲への追加 =================
 const T2 = NAME + '２';
 const e2 = await mkEntry(T2, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 3 }] });
 const s2 = await slotMap(e2.E);
 await open(e2.E, T2);
 check(await page.locator('#questionnaire').count() === 0, '設問がないイベントは設問フォームを出さない');
 await cell(s2.m['A/Vo']).click(); await cell(s2.m['A/Gt']).click();
 await page.locator('#comment-input').fill('よろしくお願いします');
 await assignTo(e2.E, s2.m['A/Vo'], OTHER); // 画面を開いた後に他の人が先に確保した
 await budget();
 await submit.click(); await page.waitForSelector('.side .result');
 const b2 = lastBody();
 if (!(b2.comment === 'よろしくお願いします' && b2.slotIds.length === 2)) console.log('  診断：直近の登録要求の形 ' + JSON.stringify({ keys: Object.keys(b2), slots: b2.slotIds.length, comment: b2.comment, posts: bodies.length }) + ' 結果=' + await resultText());
 check(b2.comment === 'よろしくお願いします' && b2.slotIds.length === 2 && JSON.stringify(b2.answers) === '{}', '3文字以上のコメントは comment に入れて送る（設問なしは answers {}）');
 const res2 = await resultText();
 check(res2.includes('A / Vo：競合のため除外') && res2.includes('A / Gt：登録完了') && res2.includes('コメントを投稿しました'), '先着負け（taken）は行別に表示し、残りは登録完了');
 check(await page.locator('.side .result li.error').count() === 1 && await page.locator('.side .result li:not(.error)').count() >= 2, '先着負けの行だけエラー表示');
 check(owner(s2.m['A/Vo']).u === OTHER && owner(s2.m['A/Gt']).u === ME && commentRows(e2.E).length === 1, 'DB：先に確保した人の枠は変わらず、コメントは1件');
 await page.waitForFunction(() => document.querySelector('#event-comments')?.textContent.includes('よろしくお願いします'));
 check(await page.locator('#entry-dialog').count() === 0 && await page.locator('#entry-toast').count() === 1, '申込みが済むとモーダルを閉じ、非モーダルの通知を出す（コメント欄も空に戻る）');
 check(await page.locator('.cell.occupied', { hasText: '合成参加者' }).count() === 1, '他の人の枠は占有表示のまま');

 // ================= 3. サーバーの409（pickLimit／compatibility／capacity／phaseChanged）と再送 =================
 // pickLimit：旧フェーズで持つ曲があると、画面は新しい曲だけを数えるが、サーバーは曲の集合で判定する。
 const T3 = NAME + '３';
 const e3 = await mkEntry(T3, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 1 }, { name: '前の受付', maxPicks: 5 }] });
 const s3 = await slotMap(e3.E);
 asAdmin(); const oldPhase = (await apiGet('/api/ui/events/' + e3.E + '/phases/editor')).phases.find(p => p.name === '前の受付').id; asNormal();
 sql.prepare('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?').run(ME, oldPhase, s3.m['A/Vo']);
 await open(e3.E, T3);
 await cell(s3.m['A/Gt']).click(); await cell(s3.m['B/Vo']).click();
 const g3 = guard(e3.E);
 await budget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('上限を超える') && (await errText()).includes('上限1曲') && await page.locator('.side .result').count() === 0 && guard(e3.E) === g3, 'pickLimit（409）：全件拒否・上限を表示・何も書かない');
 check(await page.locator('#selection-list .chip').count() === 2 && await page.locator('#apply-parts').isEnabled(), 'pickLimit後も選択を残して修正できる');
 await page.locator('#selection-list [data-remove="' + s3.m['B/Vo'] + '"]').click();
 await budget(); await submit.click(); await page.waitForSelector('.side .result');
 check(!(await resultText()).includes('エラー') && owner(s3.m['A/Gt']).u === ME && lastBody().operationId !== bodies[bodies.length - 2].operationId, '選択を直して再送すると新しい operationId で成功');

 // compatibility：同じ曲のGt＋Ba（楽器2つ）。
 const T4 = NAME + '４';
 const e4 = await mkEntry(T4, { songs: ['A', 'B'], parts: ['Vo', 'Gt', 'Ba'], phases: [{ name: '受付', maxPicks: 5 }] });
 const s4 = await slotMap(e4.E);
 await open(e4.E, T4);
 await cell(s4.m['A/Gt']).click(); await cell(s4.m['A/Ba']).click(); await cell(s4.m['B/Vo']).click();
 const g4 = guard(e4.E);
 await budget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('兼務') && (await errText()).includes('A') && await page.locator('.side .result').count() === 0 && guard(e4.E) === g4, 'compatibility（409）：兼務違反の曲を示し、全件拒否・何も書かない');

 // capacity：人数上限に達している。
 const T5 = NAME + '５';
 const e5 = await mkEntry(T5, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 2 }], capacity: 1 });
 const s5 = await slotMap(e5.E);
 await assignTo(e5.E, s5.m['B/Vo'], OTHER);
 await open(e5.E, T5);
 await cell(s5.m['A/Vo']).click();
 const g5 = guard(e5.E);
 await budget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('参加人数上限') && await page.locator('.side .result').count() === 0 && guard(e5.E) === g5, 'capacity（409）：人数上限を表示し、何も書かない');

 // phaseChanged：画面を開いた後にフェーズが切り替わる。
 const T6 = NAME + '６';
 const e6 = await mkEntry(T6, { songs: ['A', 'B'], parts: ['Vo', 'Gt'], phases: [{ name: '第一', maxPicks: 2 }, { name: '第二', maxPicks: 2 }] });
 const s6 = await slotMap(e6.E);
 await open(e6.E, T6);
 await cell(s6.m['A/Vo']).click();
 asAdmin(); await phaseSet(e6.E, [{ name: '第一', maxPicks: 2 }, { name: '第二', maxPicks: 2 }], '第二'); asNormal();
 const g6 = guard(e6.E);
 await budget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('フェーズが切り替わった') && guard(e6.E) === g6 && await page.locator('.side .result').count() === 0, 'phaseChanged（409）：再読込を促し、何も書かない');
 await page.waitForFunction(() => document.querySelector('.side .badge')?.textContent.includes('第二') && document.querySelectorAll('#selection-list .chip').length === 0);
 check(await submit.getAttribute('data-entry-mode') === 'spectator', '再読込後は旧フェーズの選択を解除する（枠未選択は観覧のみモードへ戻る）');
 await cell(s6.m['A/Vo']).click(); await budget(); await submit.click(); await page.waitForSelector('.side .result');
 check(lastBody().phaseId === (await apiGet('/api/ui/events/' + e6.E)).phaseId && owner(s6.m['A/Vo']).u === ME, '新しいフェーズでは登録できる（phaseId は新しい実効フェーズ）');

 // ================= 4. 注入した応答（エラーを成功表示しない・再送の operationId） =================
 const T7 = NAME + '７';
 const e7 = await mkEntry(T7, { songs: ['A', 'B', 'C', 'D', 'E', 'F', 'G', 'H'], parts: ['Vo'], phases: [{ name: '受付', maxPicks: -1 }] });
 const s7 = await slotMap(e7.E);
 await open(e7.E, T7);
 await cell(s7.m['A/Vo']).click();
 const g7 = guard(e7.E);
 const stub = (status, body) => page.route('**/api/ui/events/*/registration', route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body ?? { error: 'x' }) }));
 const cases = [
  [409, { error: 'x', code: 'commentClosed' }, 'コメントの受付期限'],
  [409, { error: 'x', code: 'phaseClosed' }, '受け付けていません'],
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録'],
  [400, { error: 'x', code: 'answers' }, '設問への回答'],
  [400, { error: 'x', code: 'comment' }, 'コメントは3文字以上'],
  [403, { error: 'x' }, '権限'],
  [404, { error: 'x' }, '見つからない'],
  [422, { error: 'x' }, '判定できない'],
  [429, { error: 'x' }, '操作が多すぎます'],
 ];
 for (const [status, body, text] of cases) {
  await stub(status, body); const n = regPosts();
  await submit.click(); await page.waitForSelector('#entry-error'); dropped();
  await page.unroute('**/api/ui/events/*/registration');
  check((await errText()).includes(text) && await page.locator('.side .result').count() === 0 && regPosts() === n, `${status}${body.code ? ' ' + body.code : ''}：エラーを表示し、成功・結果を表示しない`);
  forget(/\/registration$/);
  if (await page.locator('#selection-list .chip').count() === 0) await cell(s7.m['A/Vo']).click();
 }
 check(guard(e7.E) === g7, '注入したエラーの間、DBは変わらない');
 // 結果不明（5xx・通信失敗）は同じ内容なら同じ operationId で再送し、内容を変えたら新しい operationId。
 await stub(500, { error: 'x' }); await submit.click(); await page.waitForSelector('#entry-error'); const op500 = lastBody().operationId; dropped(); await page.unroute('**/api/ui/events/*/registration');
 check((await errText()).includes('確認できません') && await page.locator('.side .result').count() === 0, '500：登録されたか確認できないことを示し、成功と表示しない');
 await page.route('**/api/ui/events/*/registration', route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const opNet = lastBody().operationId; dropped(); await page.unroute('**/api/ui/events/*/registration');
 check(opNet === op500, '結果不明の再送は同じ operationId を使う');
 await cell(s7.m['B/Vo']).click();
 await page.route('**/api/ui/events/*/registration', route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const opChanged = lastBody().operationId; dropped(); await page.unroute('**/api/ui/events/*/registration');
 check(opChanged !== op500, '内容を変えたら新しい operationId');
 check(guard(e7.E) === g7, '結果不明の間もDBは変わらない');
 // 実際の再送：同じ内容なら同じ操作として成功する。
 await budget(); await submit.click(); await page.waitForSelector('.side .result');
 check(lastBody().operationId === opChanged && mine(e7.E) === 2, '結果不明の後の再送は同じ operationId で成功する');
 // 不正な成功応答（形式違い）は成功と表示しない。
 await cell(s7.m['C/Vo']).click();
 await stub(200, { operationId: 'x', results: [] }); await submit.click(); await page.waitForSelector('#entry-error'); dropped(); await page.unroute('**/api/ui/events/*/registration');
 check((await errText()).includes('確認できませんでした') && await page.locator('.side .result').count() === 0, '形式違いの200は成功と表示しない');

 // ================= 5. 受付なし・Hidden・編集モード・保存場所・demo =================
 const T8 = NAME + '８';
 const e8 = await mkEntry(T8, { songs: ['A'], parts: ['Vo'], phases: [{ name: '受付', maxPicks: 0 }] });
 await open(e8.E, T8);
 check(await page.locator('.side h2').textContent().then(t => t.includes('受付していません')) && await page.locator('.cell.empty').evaluateAll(bs => bs.length > 0 && bs.every(b => b.disabled)) && await submit.getAttribute('data-entry-mode') === 'spectator', '受付なし（MaxPicks=0）は枠の選択・演奏登録を無効のまま（観覧のみは別途検査）');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), 'localStorage は使わず、sessionStorage は既存のタブ選択だけ');
 check(await page.locator('#detail-scope').textContent().then(t => t.includes('演奏登録') && t.includes('観覧のみの申込みは接続済み') && t.includes('演奏枠の解除と観覧申込みの削除') && t.includes('管理者による代理登録') && !t.includes('管理者による解除') && t.includes('管理者の受付（チェックイン）・参加者への通知・当日進行は、それぞれのタブから接続済み') && !t.includes('管理者の受付・通知・当日進行はまだ') && t.includes('本人のコメントの編集は、まだ接続していません')), '案内文は演奏登録・観覧のみ・管理者の受付／通知／当日進行の接続済みと、未接続の範囲（ヘッダー画像・本人のコメント編集）を示す');
 check(await page.locator('#entry-scope').textContent().then(t => !t.includes('未接続') && t.includes('代理登録は接続済み') && !t.includes('観覧') && !t.includes('登録の解除・') && !t.includes('設問回答だけの更新') && !t.includes('コメントのみの投稿') && t.includes('代理登録')), '登録欄は代理登録が接続済みと明示（観覧・回答のみの更新・コメントのみの投稿・解除は外れた）');
 // 編集モードでは登録しない。
 asAdmin();
 await page.reload(); await page.waitForSelector('#edit-event'); await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit');
 check(await page.locator('#apply-parts').isDisabled() && (await page.locator('.entry-reason').first().textContent()).includes('編集を保存してから参加登録') && await page.locator('.cell.empty').evaluateAll(bs => bs.every(b => b.disabled)), '編集モード中は登録を無効にする');
 await page.locator('#cancel-edit').click(); asNormal();
 // 定期再取得で入力が消えない（フォーカス中は再描画しない・状態はメモリに保持）。
 await open(e1.E, T1);
 await answerField(e1.Q['一言']).fill('入力途中'); await answerField(e1.Q['一言']).focus();
 check(await page.evaluate(() => window.SemEventView.editing()), '入力欄にフォーカス中は定期再取得を止める（editing）');
 await page.locator('body').click({ position: { x: 1, y: 1 } });
 check(await answerField(e1.Q['一言']).inputValue() === '入力途中', '入力値は再描画しても保持される');
 // ================= 6. 観覧のみの申込み（WP16 PR②）：POST /api/ui/events/{id}/spectator =================
 const spec = E => rows('SELECT UserId FROM EventSpectators WHERE EventId = ?', E).map(x => x.UserId);
 const sguard = E => JSON.stringify([spec(E), rows('SELECT Id, AssignedUserId FROM SongParts WHERE EventId = ? ORDER BY Id', E), answerRows(E), commentRows(E), get('SELECT COUNT(*) AS c FROM RegistrationOperations WHERE EventId = ?', E).c]);
 const lastS = () => sbodies[sbodies.length - 1];
 const mode = () => submit.getAttribute('data-entry-mode');
 const sstub = (status, body) => page.route('**/api/ui/events/*/spectator', route => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body ?? { error: 'x' }) }));
 const toParts = () => page.waitForFunction(() => document.querySelector('#apply-parts') && !document.querySelector('#apply-spectator') && !document.querySelector('#entry-dialog'));

 // 6-1. MaxPicks=0（演奏登録は受付なし）でも観覧のみは受け付ける。必須ブロック・二重クリック・3文字未満のコメント。
 const T9 = NAME + '９';
 const e9 = await mkEntry(T9, { songs: ['A', 'B'], parts: ['Vo'], questions: [{ text: '参加できますか', type: 'YesNo', required: true }, { text: '一言', type: 'Text' }], phases: [{ name: '受付', maxPicks: 0 }] });
 await open(e9.E, T9);
 check(await page.locator('.side h2').textContent().then(t => t.includes('受付していません')) && await page.locator('.cell.empty').evaluateAll(bs => bs.length === 2 && bs.every(b => b.disabled)), '観覧：MaxPicks=0では枠の選択は無効のまま');
 check(await mode() === 'spectator' && await submit.isEnabled() && (await page.locator('#apply-spectator').textContent()) === '観覧のみ参加を申し込み', '観覧：MaxPicks=0でも「観覧のみ参加を申し込み」を有効にする（data-entry-mode=spectator）');
 check(await page.locator('#questionnaire label').count() === 2 && await answerField(e9.Q['参加できますか']).isEnabled() && await page.locator('#comment-input').isEnabled() && await page.locator('#spectator-note').count() === 1, '観覧：設問フォームとコメント欄を観覧のみ受付状態で描く');
 let sb = sbodies.length;
 const sg = sguard(e9.E);
 await submit.click();
 check(await errText().then(t => t.includes('必須の設問に回答してください') && t.includes('参加できますか')) && sbodies.length === sb && sguard(e9.E) === sg && await page.locator('.side .result').count() === 0, '観覧：必須の設問が未入力なら送信前にブロック（POSTなし・成功表示なし）');
 await answerField(e9.Q['参加できますか']).selectOption('YES');
 await page.locator('#comment-input').fill('  あい  ');
 await sbudget();
 await page.route('**/api/ui/events/*/spectator', async route => { await sleep(700); await route.continue(); });
 sb = sbodies.length;
 const regBefore = regPosts();
 await submit.dblclick();
 await page.waitForSelector('.side .result');
 await page.unroute('**/api/ui/events/*/spectator');
 check(sbodies.length === sb + 1 && regPosts() === regBefore, '観覧：二重クリックでも観覧要求は1回だけ（登録APIは呼ばない）');
 const sb9 = lastS();
 check(Object.keys(sb9).sort().join() === 'answers,operationId,phaseId' && !('slotIds' in sb9) && !('comment' in sb9), '観覧：本文は operationId・phaseId・answers だけ（slotIds なし・3文字未満の comment なし）');
 check(Object.keys(sb9.answers).sort().join() === [e9.Q['参加できますか'], e9.Q['一言']].sort().join() && sb9.answers[e9.Q['参加できますか']] === 'YES' && sb9.answers[e9.Q['一言']] === '', '観覧：answers は有効な全設問をキー付きで送る');
 check(sb9.phaseId === (await apiGet('/api/ui/events/' + e9.E)).phaseId && /^[0-9a-f-]{36}$/.test(sb9.operationId), '観覧：phaseId（実効フェーズ）・operationId（GUID）を送る');
 const r9 = await resultText();
 check(r9.includes('処理結果') && r9.includes('観覧のみで申し込みました') && r9.includes('設問への回答を保存しました') && !r9.includes('コメントを投稿しました'), '観覧：結果に観覧・回答保存を示す（コメントなし）');
 check(spec(e9.E).join() === ME && answerRows(e9.E).length === 1 && commentRows(e9.E).length === 0 && mine(e9.E) === 0, 'DB：観覧の1行・回答1件・コメントなし・演奏枠なし');
 await page.waitForFunction(() => document.querySelector('#apply-answers') && !document.querySelector('#apply-answers').disabled); // 設問がある観覧者は設問回答の更新モード（WP17 PR②）
 check((await apiGet('/api/ui/events/' + e9.E)).selfState === 'spectator' && await mode() === 'answers' && await submit.isEnabled() && await page.locator('#spectator-note').count() === 0 && await page.locator('.side .result').count() === 1, '観覧：成功後に詳細を再読込（selfState=spectator）。もう観覧は申し込めず（設問回答の更新モードへ切り替わる）、結果は残る');
 check(await answerField(e9.Q['一言']).isEnabled() && await page.locator('#comment-input').isEnabled() && await page.locator('.cell.empty').evaluateAll(bs => bs.every(b => b.disabled)), '観覧：申込み済み（MaxPicks=0）は設問・コメント欄を回答更新のため有効にし、枠の選択は無効のまま（WP17 PR②）');

 // 以降は1つのイベント（eB）を、合成DBの状態を戻しながら使い回す（イベント作成は流量制限があるため）。
 const T10 = NAME + '１０';
 const eB = await mkEntry(T10, { songs: ['A', 'B'], parts: ['Vo'], phases: [{ name: '受付', maxPicks: 2 }, { name: '予備', maxPicks: 2 }] });
 const sB = await slotMap(eB.E);
 const reset = E => {
  sql.prepare('DELETE FROM EventSpectators WHERE EventId = ?').run(E);
  sql.prepare('DELETE FROM EventComments WHERE EventId = ?').run(E);
  sql.prepare('DELETE FROM EventQuestionAnswers WHERE QuestionId IN (SELECT Id FROM EventQuestions WHERE EventId = ?)').run(E);
  sql.prepare('UPDATE SongParts SET AssignedUserId = NULL, PhaseId = NULL WHERE EventId = ?').run(E);
  sql.prepare('UPDATE SessionEvents SET Capacity = NULL WHERE Id = ?').run(E);
 };
 const reopen = async (E, title) => { await open(E, title); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('#entry-panel'), title); };

 // 6-2. コメント同時投稿（MaxPicksあり）。観覧後は「観覧から変更」で演奏登録へ切り替えられる。
 await reopen(eB.E, T10);
 check(await page.locator('#questionnaire').count() === 0 && await mode() === 'spectator', '観覧：設問がなければフォームを出さず、MaxPicksありでも枠未選択なら観覧モード');
 await page.locator('#comment-input').fill('観覧で参加します');
 await cell(sB.m['A/Vo']).click();
 check(await mode() === 'parts', '観覧：枠を選ぶと演奏登録の申込みボタンが押せる');
 await page.locator('#selection-list [data-remove]').click();
 check(await mode() === 'spectator' && await page.locator('#comment-input').inputValue() === '観覧で参加します', '観覧：選択を外すと観覧のみの申込みへ戻り、コメントは保持');
 await sbudget(); await submit.click(); await page.waitForSelector('.side .result');
 check(lastS().comment === '観覧で参加します' && Object.keys(lastS().answers).length === 0, '観覧：3文字以上のコメントは trim して送り、設問がなければ answers は {}');
 const r10 = await resultText();
 check(r10.includes('観覧のみで申し込みました') && r10.includes('コメントを投稿しました') && !r10.includes('設問への回答') && commentRows(eB.E).length === 1 && spec(eB.E).join() === ME, '観覧：コメント投稿の結果とDB（コメント1件・観覧1行）');
 await toParts();
 await cell(sB.m['B/Vo']).click();
 check(await page.locator('#apply-parts').isEnabled() && await page.locator('#apply-parts').isEnabled(), '観覧：申込み済みの本人も枠を選べば演奏登録へ進める');
 await page.locator('#selection-list [data-remove]').click();

 // 6-3. 満員は無効。
 reset(eB.E);
 sql.prepare('UPDATE SessionEvents SET Capacity = 1 WHERE Id = ?').run(eB.E);
 await assignTo(eB.E, sB.m['B/Vo'], OTHER);
 await reopen(eB.E, T10);
 sb = sbodies.length;
 check(await mode() === null && await page.locator('#apply-spectator').isDisabled() && (await page.locator('.entry-reason').allTextContents()).join().includes('参加人数上限に達しています'), '観覧：満員は「参加人数上限に達しています」で無効');
 await submit.click({ force: true, timeout: 1000 }).catch(() => {});
 check(sbodies.length === sb && spec(eB.E).length === 0, '観覧：満員では押しても送信しない');

 // 6-4. 無効：演奏者・編集モード・Custom以外。
 reset(eB.E);
 await assignTo(eB.E, sB.m['A/Vo'], ME);
 await reopen(eB.E, T10);
 check((await apiGet('/api/ui/events/' + eB.E)).selfState === 'performer' && await mode() === null && await page.locator('#apply-spectator').count() === 0, '観覧：演奏者には観覧のみの申込みを出さない');
 reset(eB.E);
 asAdmin(); await reopen(eB.E, T10); await page.waitForSelector('#edit-event'); await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit');
 check(await mode() === null && await page.locator('#apply-spectator').isDisabled() && (await page.locator('.entry-reason').first().textContent()).includes('編集を保存してから'), '観覧：編集モード中は観覧のみを申し込めない');
 await page.locator('#cancel-edit').click(); asNormal();
 check(spec(eB.E).length === 0, '観覧：無効な状態ではDBに観覧が書かれない');

 // 6-5. 実サーバーの409（capacity／performer／already／phaseChanged）。
 reset(eB.E);
 sql.prepare('UPDATE SessionEvents SET Capacity = 1 WHERE Id = ?').run(eB.E);
 await reopen(eB.E, T10);
 await assignTo(eB.E, sB.m['B/Vo'], OTHER);
 const g15 = sguard(eB.E);
 await sbudget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('参加人数上限') && await page.locator('.side .result').count() === 0 && sguard(eB.E) === g15, '観覧 capacity（409）：人数上限を表示し、成功とせず何も書かない');
 reset(eB.E);
 await reopen(eB.E, T10);
 await assignTo(eB.E, sB.m['A/Vo'], ME);
 const g16 = sguard(eB.E);
 await sbudget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('すでに演奏パートに参加登録') && await page.locator('.side .result').count() === 0 && sguard(eB.E) === g16 && spec(eB.E).length === 0, '観覧 performer（409）：演奏者は観覧へ変更できないと表示し、何も書かない');
 await toParts();
 check((await apiGet('/api/ui/events/' + eB.E)).selfState === 'performer', '観覧 performer：画面を更新して本人の状態（演奏者）を反映');
 reset(eB.E);
 await reopen(eB.E, T10);
 sql.prepare('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)').run(eB.E, ME, '2031-01-01T00:00:00.000Z', ME);
 const g17 = sguard(eB.E);
 await sbudget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('観覧を申し込み済み') && await page.locator('.side .result').count() === 0 && sguard(eB.E) === g17, '観覧 already（409）：申込み済みと表示し、何も書かない');
 reset(eB.E);
 await reopen(eB.E, T10);
 asAdmin(); await phaseSet(eB.E, [{ name: '受付', maxPicks: 2 }, { name: '予備', maxPicks: 2 }], '予備'); asNormal();
 const g18 = sguard(eB.E);
 await sbudget(); await submit.click(); await page.waitForSelector('#entry-error');
 check((await errText()).includes('フェーズが切り替わった') && sguard(eB.E) === g18 && await page.locator('.side .result').count() === 0, '観覧 phaseChanged（409）：再読込を促し、何も書かない');
 await page.waitForFunction(() => document.querySelector('.side .badge')?.textContent.includes('予備'));
 await sbudget(); await submit.click(); await page.waitForSelector('.side .result');
 check(lastS().phaseId === (await apiGet('/api/ui/events/' + eB.E)).phaseId && spec(eB.E).join() === ME, '観覧：新しいフェーズでは申し込める（phaseId は新しい実効フェーズ）');

 // 6-6. 注入した応答（エラーを成功表示しない・再送の operationId）。
 reset(eB.E);
 await reopen(eB.E, T10);
 const g19 = sguard(eB.E);
 const scases = [
  [409, { error: 'x', code: 'commentClosed' }, 'コメントの受付期限'],
  [409, { error: 'x', code: 'phaseClosed' }, '観覧の申込みを受け付けていません'],
  [409, { error: 'x', code: 'operationId' }, '別の内容で記録'],
  [400, { error: 'x', code: 'answers' }, '設問への回答'],
  [400, { error: 'x', code: 'comment' }, 'コメントは3文字以上'],
  [400, { error: 'x', code: 'body' }, '入力内容を受け付けられません'],
  [403, { error: 'x' }, '権限'],
  [404, { error: 'x' }, '見つからない'],
  [422, { error: 'x' }, '判定できない'],
  [429, { error: 'x' }, '操作が多すぎます'],
 ];
 for (const [status, body, text] of scases) {
  await sstub(status, body);
  await submit.click(); await page.waitForSelector('#entry-error'); sdropped();
  await page.unroute('**/api/ui/events/*/spectator');
  check((await errText()).includes(text) && await page.locator('.side .result').count() === 0, `観覧 ${status}${body.code ? ' ' + body.code : ''}：エラーを表示し、成功・結果を表示しない`);
  forget(/\/spectator$/);
 }
 check(sguard(eB.E) === g19, '観覧：注入したエラーの間、DBは変わらない');
 await sstub(500, { error: 'x' }); await submit.click(); await page.waitForSelector('#entry-error'); const sop500 = lastS().operationId; sdropped(); await page.unroute('**/api/ui/events/*/spectator');
 check((await errText()).includes('確認できません') && await page.locator('.side .result').count() === 0, '観覧 500：申し込まれたか確認できないことを示し、成功と表示しない');
 await page.route('**/api/ui/events/*/spectator', route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const sopNet = lastS().operationId; sdropped(); await page.unroute('**/api/ui/events/*/spectator');
 check(sopNet === sop500, '観覧：結果不明の再送は同じ operationId を使う');
 await page.locator('#comment-input').fill('内容を変えます');
 await page.route('**/api/ui/events/*/spectator', route => route.abort('failed'));
 await submit.click(); await page.waitForFunction(() => document.querySelector('#entry-error')?.textContent.includes('通信に失敗')); const sopChanged = lastS().operationId; sdropped(); await page.unroute('**/api/ui/events/*/spectator');
 check(sopChanged !== sop500 && sguard(eB.E) === g19, '観覧：内容を変えたら新しい operationId（結果不明の間もDBは変わらない）');
 await sstub(200, { operationId: 'x', status: 'registered' }); await submit.click(); await page.waitForSelector('#entry-error'); sdropped(); await page.unroute('**/api/ui/events/*/spectator');
 check((await errText()).includes('確認できませんでした') && await page.locator('.side .result').count() === 0, '観覧：形式違いの200は成功と表示しない');
 await sbudget(); await submit.click(); await page.waitForSelector('.side .result');
 check(spec(eB.E).join() === ME && commentRows(eB.E).length === 1 && commentRows(eB.E)[0].Body === '内容を変えます', '観覧：注入の後の実送信は成功してDBへ観覧1行・コメント1件');

 // 6-7. 閲覧フェーズ（Custom以外）では観覧のみを出さない。
 reset(eB.E);
 asAdmin();
 const ph13 = await apiGet('/api/ui/events/' + eB.E + '/phases/editor');
 const view13 = ph13.phases.find(p => p.kind === 'View');
 const sw = await apiPost('/api/ui/events/' + eB.E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ph13.phaseVersion, mode: 'manual', activePhaseId: view13.id, activePhaseKey: null, custom: ph13.phases.filter(p => p.kind === 'Custom').map(p => ({ id: p.id, name: p.name, maxPicks: p.maxPicks, activateAt: null, deactivateAt: null })), deleted: [] });
 asNormal();
 check(sw.status() === 200, '（準備）閲覧フェーズへ切り替え');
 await reopen(eB.E, T10);
 check(await mode() === null && await page.locator('#apply-spectator').count() === 0 && await page.locator('#apply-answers').count() === 0 && await page.locator('#apply-parts').isDisabled() && spec(eB.E).length === 0, '観覧：Custom以外のフェーズでは観覧のみ・設問回答の申込みを出さず、パート参加も押せない（DBも書かれない。コメントのみの投稿は参加者タブから）');
 check(await page.evaluate(() => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1')), '観覧：localStorage／sessionStorage（タブ選択以外）は使わない');


 // ================= 仮申し込み（5分のロック）：確保・残り時間・他の人の手続き中・時間切れ・開き直し =================
 const TL = NAME + 'ロック';
 const eL = await mkEntry(TL, { songs: ['A', 'B', 'C'], parts: ['Vo', 'Gt'], phases: [{ name: '受付', maxPicks: 2 }] });
 const sL = await slotMap(eL.E);
 const lockRows = () => rows('SELECT SlotId, UserId, LockedAt, ExpiresAt FROM EventSlotLocks WHERE EventId = ?', eL.E);
 const lockPosts = [], releasePosts = [];
 page.on('request', r => { const u = new URL(r.url()); if (r.method() !== 'POST') return; if (/\/entry-locks$/.test(u.pathname)) lockPosts.push(JSON.parse(r.postData())); if (/\/entry-lock-release$/.test(u.pathname)) releasePosts.push(r.postData()); });
 const pick = async id => { if ((await cell(id).getAttribute('aria-pressed')) !== 'true') await cell(id).click(); };
 const waitRows = async n => { const end = Date.now() + 6000; while (lockRows().length !== n && Date.now() < end) await sleep(100); return lockRows().length === n; };
 const reload = async () => { await page.reload(); await page.waitForSelector('.hero h1'); await page.waitForSelector('#entry-panel'); };
 const secs = t => { const m = /^(\d+):(\d\d)$/.exec(t.trim()); return m ? Number(m[1]) * 60 + Number(m[2]) : -1; };
 await open(eL.E, TL);
 await cell(sL.m['A/Vo']).click();
 await page.locator('#apply-parts').click(); await subLoc.waitFor();
 check(lockPosts.length === 1 && Object.keys(lockPosts[0]).sort().join() === 'phaseId,slotIds' && lockPosts[0].slotIds.join() === sL.m['A/Vo'] && lockPosts[0].phaseId.length > 0, '「演奏パート参加を申し込み」で、選んだ枠だけを仮申し込み（phaseId・slotIds）として送る');
 const lk0 = lockRows();
 check(lk0.length === 1 && lk0[0].SlotId === sL.m['A/Vo'] && lk0[0].UserId === ME && Date.parse(lk0[0].ExpiresAt) - Date.parse(lk0[0].LockedAt) === 300000 && !owner(sL.m['A/Vo']).u, '押した時点で枠を5分だけ確保する（期限＝確保＋300秒）。枠はまだ誰のものにもならない');
 const left0 = secs(await page.locator('#entry-lock-left').textContent());
 check(left0 >= 295 && left0 <= 300 && (await page.locator('#entry-lock-note').textContent()).includes('期限は5分'), 'モーダルに残り時間（約5:00）と、期限が5分である旨を出す');
 await sleep(2300);
 const left1 = secs(await page.locator('#entry-lock-left').textContent());
 check(left1 < left0 && left0 - left1 <= 4, '残り時間は1秒ごとに減る（画面のタイマー）');
 check(await page.locator('#entry-dialog #submit-entry').isEnabled() && (await page.locator('#entry-dialog #entry-modal-parts li').count()) === 1, 'モーダルには選んだパートと確定ボタンがある');
 await page.locator('#entry-cancel').click();
 check(await waitRows(0) && releasePosts.length >= 1 && await page.locator('#entry-dialog').count() === 0 && await page.locator('#selection-list .chip').count() === 1, 'キャンセルで確保を手放し（サーバーの行が消える）、モーダルを閉じる。選択は残る');
 // 他の人が手続き中の枠
 sql.prepare('INSERT INTO EventSlotLocks (SlotId, EventId, UserId, LockedAt, ExpiresAt) VALUES (?,?,?,?,?)').run(sL.m['B/Gt'], eL.E, OTHER, new Date().toISOString(), new Date(Date.now() + 300000).toISOString());
 await reload();
 check(await page.locator('.cell.locked').count() === 1 && (await page.locator('.cell.locked').textContent()).includes('他ユーザーが手続き中') && await cell(sL.m['B/Gt']).count() === 0 && await cell(sL.m['A/Vo']).count() === 1, '他の人が確保中の枠は「他ユーザーが手続き中」と表示し、選べない');
 sql.prepare('DELETE FROM EventSlotLocks WHERE EventId = ?').run(eL.E);
 await reload();
 check(await page.locator('.cell.locked').count() === 0 && await cell(sL.m['B/Gt']).count() === 1, '確保が外れた（期限切れ・手放し）枠はまた選べる');
 // 画面を開き直しても、サーバーの期限から続きを数える
 await pick(sL.m['A/Vo']); await page.locator('#apply-parts').click(); await subLoc.waitFor();
 const posts1 = lockPosts.length; await sleep(3000);
 await reload();
 await page.waitForSelector('#entry-dialog[open] #entry-lock-left');
 const left2 = secs(await page.locator('#entry-lock-left').textContent());
 check(lockPosts.length === posts1 && left2 >= 270 && left2 <= 297 && await page.locator('#selection-list .chip').count() === 1 && lockRows().length === 1, '画面を開き直すと、サーバーの確保から選択とモーダルを戻し、残り時間はサーバーの期限から数える（確保を取り直さない）');
 await page.locator('#entry-cancel').click(); await waitRows(0);
 // 時間切れ（画面のタイマー：応答の期限を2.5秒に縮めて確かめる）
 await page.route('**/api/ui/events/*/entry-locks', async route => { const r = await route.fetch(); const j = await r.json(); const now = Date.parse(j.serverNow); const exp = new Date(now + 2500).toISOString(); sql.prepare('UPDATE EventSlotLocks SET ExpiresAt = ? WHERE EventId = ?').run(exp, eL.E); await route.fulfill({ response: r, body: JSON.stringify({ ...j, serverNow: new Date(now).toISOString(), expiresAt: exp }) }); });
 await pick(sL.m['A/Vo']); await page.locator('#apply-parts').click(); await subLoc.waitFor();
 await page.waitForSelector('#entry-dialog', { state: 'detached', timeout: 8000 });
 await page.unroute('**/api/ui/events/*/entry-locks');
 const regsT = regPosts();
 await page.waitForFunction(() => document.querySelector('#dialog')?.open && document.querySelector('#dialog-title')?.textContent === '確保の期限が過ぎました');
 check(await page.locator('#selection-list .chip').count() === 0 && regPosts() === regsT && !owner(sL.m['A/Vo']).u && (await page.locator('#dialog-body').textContent()).includes('入力した回答・コメントは残しています'), '時間切れになると、モーダルを自動で閉じて選択を解除し、期限切れをモーダルで案内する（登録はしない）');
 await page.locator('#dialog #modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 sql.prepare('DELETE FROM EventSlotLocks WHERE EventId = ?').run(eL.E);
 // 時間切れ（サーバーの期限：確定を押した時点で拒否）
 await pick(sL.m['A/Vo']); await page.locator('#apply-parts').click(); await subLoc.waitFor();
 sql.prepare("UPDATE EventSlotLocks SET ExpiresAt = '2000-01-01T00:00:00.000Z' WHERE EventId = ?").run(eL.E);
 await budget();
 await page.locator('#entry-dialog #submit-entry').click();
 await page.waitForSelector('#entry-lock-expired');
 check(!owner(sL.m['A/Vo']).u && (await page.locator('#entry-dialog #entry-error').textContent()).includes('期限（5分）が過ぎました') && await page.locator('#entry-dialog #submit-entry').isDisabled(), '期限が切れた確保のまま確定を押すと、サーバーが拒否し（lockExpired）、何も登録せず、もう一度選ぶよう案内する');
 await page.locator('#entry-cancel').click();
 sql.prepare('DELETE FROM EventSlotLocks WHERE EventId = ?').run(eL.E);
 // 確定：登録され、確保は役目を終える。確定の通知は非モーダル
 await pick(sL.m['A/Vo']); await page.locator('#apply-parts').click(); await subLoc.waitFor();
 await budget();
 await page.locator('#entry-dialog #submit-entry').click();
 await page.waitForSelector('#entry-toast');
 check(owner(sL.m['A/Vo']).u === ME && lockRows().length === 0 && (await page.locator('#entry-toast').textContent()).includes('申し込みを確定') && await page.locator('#entry-dialog').count() === 0, '確定すると登録され、確保の行は消え、非モーダルの通知を出す');
 check(!(await page.locator('.cell.locked').count()), 'ロックの検査を終えても、他の枠は手続き中の表示にならない');

 // demo：製品APIを呼ばず、従来のmock動作のまま。
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/registration', { data: {} })).status()), 'demoに演奏登録APIは存在しない');
 const demoCalls = []; reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoCalls.push(r.method() + ' ' + u.pathname); });
 await reference.evaluate(() => { login('u1'); }); await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('[data-slot].empty');
 await reference.locator('[data-slot].empty').first().click(); await reference.locator('#submit-entry').click();
 await reference.waitForSelector('.result');
 check((await reference.locator('.result').textContent()).includes('登録完了') && demoCalls.filter(c => /registration|\/api\/ui\//.test(c)).length === 0, 'demoは従来のmock動作で、製品APIを呼ばない');
 check([404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/spectator', { data: {} })).status()), 'demoに観覧申込みAPIは存在しない');
 await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('[data-slot]');
 if (await reference.locator('#spectator-register').count()) { await reference.locator('#spectator-register').click(); await sleep(500); }
 check(demoCalls.filter(c => /spectator|registration|\/api\/ui\//.test(c)).length === 0, 'demoの観覧のみの申込みも従来のmock動作で、製品APIを呼ばない');

 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0');
 check(!logs.some(l => /registration|operationId|slotIds/.test(l)), 'consoleへ登録の内容を出さない');
 console.log('  （登録要求 ' + stamps.length + '・書込み要求 ' + ipStamps.length + '）');
};

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
