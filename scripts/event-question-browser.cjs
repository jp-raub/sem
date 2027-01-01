'use strict';
// 担当管理者によるイベント設問の編集UI（WP13 PR②）の実ブラウザー検査。
// SEM_FOCUSED_EVENT_QUESTIONS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET .../questions/editor・POST .../questions）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。
// 検査専用の状態操作（全体管理者への昇格・担当管理者の追加・回答の行の作成・別画面の保存の代わりのAPI保存）は、合成DBへ node:sqlite（読取と検査用の書込み）と製品の公開APIだけで行う（製品コードに検査専用の経路を足さない）。
// 設問の編集用取得・保存は回答の値を扱わない。回答一覧（管理者のみ）は別API（GET .../questions/answers）で、末尾の「14.」が表示・失敗・非管理者・監査を検査する（docs/ui/EVENT-ANSWER-LIST-CONNECTION.ja.md）。確認できること／できないことは docs/ui/EVENT-QUESTION-CONNECTION.ja.md の「UI接続（WP13 PR②）」に記す。
const NAME = '合成設問センチネル';
const ME = 'synthetic-user';
const SECRET = 'SENT設問';

async function run({ page, context, reference, base, check, appearanceReady, database, readLimits, errors, demoBase }) {
 console.log('イベント設問UI: 担当管理者・全体管理者の編集・保存（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 // 固定mockとの色比較の前に、マウスを退避し、CSS transition／animation の完了を条件待ちする（固定時間のsleepに頼らない）。
 const settle = async (...ps) => { for (const p of ps) { await p.mouse.move(0, 0); await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending')); } };
 const report = check; check = (value, label) => { if (process.env.SEM_EVENT_QUESTION_VERBOSE === '1') console.log('  ' + (value ? 'ok' : 'NG') + ': ' + label); report(value, label); };

 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const count = table => get(`SELECT COUNT(*) AS c FROM "${table}"`).c;
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（書込み・URL・console・送信本文） ----
 const writes = [], urls = [], logs = [], bodies = [], stamps = [], ipStamps = [], readStamps = [];
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  urls.push(r.url()); if (r.method() === 'GET' && u.pathname.startsWith('/api/ui/')) readStamps.push(Date.now());
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push(r.method() + ' ' + u.pathname); if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  if (r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/questions$/.test(u.pathname)) { bodies.push(r.postData()); stamps.push(Date.now()); }
 });
 page.on('console', m => logs.push(m.text()));
 const dialogs = []; page.on('dialog', d => { dialogs.push(d.message()); return d.accept(); });
 const qPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/questions$/.test(w)).length;
 const ovPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/overview$/.test(w)).length;
 const phPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/phases$/.test(w)).length;
 const ttPosts = () => writes.filter(w => /^POST \/api\/ui\/events\/[^/]+\/timetable$/.test(w)).length;
 // 書込みの流量制限（IP別60/分・設問保存は利用者別30/分）に触れないよう、直近61秒の送信が上限に近いときだけ待つ（明示の窓待ち。429は意図した注入以外では出さない）。
 let waited = 0;
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), q1 = stamps.filter(t => now - t < 61000), ip = ipStamps.filter(t => now - t < 61000); if (q1.length + n <= 29 && ip.length + n <= 57) return; const oldest = Math.min(...(q1.length + n > 29 ? q1 : ip)); const wait = Math.max(500, 61000 - (now - oldest) + 200); waited += wait; await sleep(wait); } };
 // 読取の流量制限（IP共通の固定窓180回/分）に届かないよう、直近61秒の読取が上限（150）に近いときだけ待つ（明示の窓待ち。routeで固定応答にした読取も数える＝多めに数える）。
 const rawGet = context.request.get.bind(context.request); context.request.get = (url, ...rest) => { if (String(url).startsWith(base + '/api/ui/')) readStamps.push(Date.now()); return rawGet(url, ...rest); }; // ブラウザー外（APIRequestContext）の読取も数える
 const readRoom = async (n = 1) => { for (;;) { const now = Date.now(), recent = readStamps.filter(t => now - t < 61000); if (recent.length + n <= 150) return; const wait = Math.max(500, 61000 - (now - Math.min(...recent)) + 200); waited += wait; await sleep(wait); } };
 // 共通の流量制限（CSRF取得もIP別に数える）を避けるため、取得済みのCSRFトークン（同じCookie・同じ利用者で有効）を再利用する。
 let tokenText = null;
 // 監査ログの閲覧（WP14 PR③）は event-admin-browser.cjs が実サーバーで確認する。この検査は読取制限（IP共通の固定窓180回/分）の余裕が小さく、編集modeへ入るたびの読取が1回増えると届くため、空の固定応答を返してサーバーへ送らない。
 // 同じ理由で、ヘッダー用のサイト情報の読取（ページ読込ごとに1回。実動作は service-settings-browser.cjs が確認する）も既定の固定応答にしてサーバーへ送らない。
 await page.route('**/api/ui/site', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify({ name: 'SESSION ROOM', description: 'セッションイベント管理' }) }));
 // 「あなたへの通知」タブ（T65 PR-4）の取得も、イベントを開くたびの読取を増やすため同じ理由で固定応答（旧方式）にする。タブの検査は event-notification-tab-browser.cjs が実サーバーで行う。
 await page.route('**/api/ui/events/*/notification-settings', route => route.request().method() === 'GET' ? route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: '{"mode":"legacy"}' }) : route.fallback());
 await page.route('**/api/ui/events/*/audit', route => route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: '{"actors":[],"next":null,"rows":[],"truncated":false}' }));
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, body) => { ipStamps.push(Date.now()); if (path.endsWith('/questions')) stamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data: body }); };
 const qGet = async id => { for (let i = 0; i < 12; i++) { const r = await context.request.get(base + '/api/ui/events/' + id + '/questions/editor'); if (r.status() !== 429) return r.json(); /* ページの定期読取と合わせて読取の固定窓（180/分）を超えたときだけ、窓が空くまで待って再試行する */ waited += 7000; await sleep(7000); } throw new Error('設問の編集用読取が429のまま回復しない'); };
 const qIn = q => ({ id: q.id, text: q.text, type: q.type, required: q.required, disabled: q.disabled, public: q.public, publicText: q.publicText });
 const nq = (text, type = 'YesNo', extra = {}) => ({ id: null, text, type, required: false, disabled: false, public: false, publicText: false, ...extra });
 // 別画面・別の管理者の保存の代わり（製品の公開APIだけを使う）。edit(ed, body) で本文を書き換える。
 const qApi = async (id, edit) => { await budget(); const ed = await qGet(id), body = { operationId: crypto.randomUUID(), expectedVersion: ed.questionVersion, questions: ed.questions.map(qIn), deleted: [] }; edit?.(ed, body); const r = await apiPost('/api/ui/events/' + id + '/questions', body); return { status: r.status(), body: await r.json().catch(() => null), sent: body }; };
 const createStamps = [];
 const mkEvent = async (title, date = '2031-06-01T19:00:00+09:00') => {
  // イベントの作成は書込みと同じIP別60/分に加えて作成10/分の流量がある。budget()を通さず作ると429（本文なし）になり、下の r.json() が「Unexpected end of JSON input」で落ちた。
  for (;;) { const now = Date.now(); if (createStamps.filter(t => now - t < 61000).length < 9) break; await sleep(1500); }
  await budget(); createStamps.push(Date.now());
  sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
  const editor = await (await context.request.get(base + '/api/ui/event-creation/editor')).json();
  const r = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: date, opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }] });
  if (r.status() !== 200 && r.status() !== 201) throw Error('イベントの作成に失敗 ' + r.status() + ' ' + (await r.text()).slice(0, 200));
  return (await r.json()).id;
 };
 const asAssigned = id => { sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME); if (!get('SELECT 1 AS x FROM EventAdmins WHERE EventId = ? AND UserId = ?', id, ME)) { const template = get('SELECT * FROM EventAdmins LIMIT 1'); const row = { ...template, EventId: id, UserId: ME }; sql.prepare('INSERT INTO EventAdmins (' + Object.keys(row).map(k => '"' + k + '"').join(',') + ') VALUES (' + Object.keys(row).map(() => '?').join(',') + ')').run(...Object.values(row)); } };
 const asGlobal = () => sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);

 // ---- DB読取 ----
 const evt = id => get('SELECT RowVersion, Title, ScheduledDate, OpensAt, PlannedEndAt, DefaultPrepSeconds, ClockFormat, DurationFormat, RoundStarts, SongIcon, ManualPhaseOverride, PhaseKind FROM SessionEvents WHERE Id = ?', id);
 const qrows = (id, all = false) => rows('SELECT Id, Text, Type, Required, Disabled, Public, PublicText, SortOrder, DeletedAt FROM EventQuestions WHERE EventId = ?' + (all ? '' : ' AND DeletedAt IS NULL') + ' ORDER BY SortOrder, Id', id);
 const answersOf = id => JSON.stringify(rows('SELECT QuestionId, UserId, Value, UpdatedAt FROM EventQuestionAnswers WHERE QuestionId IN (SELECT Id FROM EventQuestions WHERE EventId = ?) ORDER BY QuestionId, UserId', id));
 const addAnswer = (qid, value) => sql.prepare('INSERT INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES (?,?,?,?)').run(qid, ME, value, '2031-01-01T00:00:00.000Z');
 const tparts = id => rows('SELECT Id, Kind, SongId, Name, DurationSeconds, Icon, SortOrder, DeletedAt FROM TimeParts WHERE EventId = ? ORDER BY SortOrder, Id', id);
 const songs = id => rows('SELECT Id, Title, Artist, PerformanceSeconds, PrepSeconds, SortOrder, DeletedAt FROM Songs WHERE EventId = ? ORDER BY SortOrder, Id', id);
 const sparts = id => rows('SELECT Id, SongId, PartDefinitionId, AssignedUserId, PhaseId FROM SongParts WHERE EventId = ? ORDER BY Id', id);
 const phases = id => rows('SELECT * FROM Phases WHERE EventId = ? ORDER BY Id', id);
 const auditQ = () => rows("SELECT Action, EntityId FROM Audits WHERE Action LIKE 'EventQuestion%' ORDER BY rowid");
 const others = id => JSON.stringify([tparts(id), songs(id), sparts(id), evt(id), phases(id)]);
 const guard = id => JSON.stringify([qrows(id, true), answersOf(id), others(id), count('Audits')]);
 const publicTexts = async id => ((await (await context.request.get(base + '/api/ui/events/' + id)).json()).publicAnswers || []).map(q => q.text);

 // ---- 画面操作 ----
 const enter = async id => { await page.goto(base + '/#/events/' + id); await page.reload(); await page.waitForFunction(() => document.querySelector('#edit-event,.hero')); await page.locator('#edit-event').click(); await page.locator('[data-event-tab=manage]').click(); await page.waitForSelector('#question-section #add-question'); };
 const texts = () => page.locator('#question-section .question-definition strong').allTextContents();
 const item = text => page.locator('#question-section .question-definition', { hasText: text });
 const dirtyText = () => page.locator('#dirty-label').textContent();
 const statusText = () => page.locator('#edit-status').textContent();
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const apply = async () => { await page.locator('#modal-submit').click(); await closed(); };
 const field = name => page.locator('#dialog-body [name="' + name + '"]');
 const setBox = async (name, on) => { const el = field(name); if ((await el.isChecked()) !== on) await el.click(); };
 // 設問の追加（モーダル）。type は新規だけ選べる。
 const addQ = async ({ text, type = 'YesNo', required = false, pub = false, pubText = false }) => {
  await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]');
  await field('text').fill(text); await field('type').selectOption(type); await setBox('required', required); await setBox('Public', pub); if (pubText) await setBox('PublicText', true);
  await apply();
 };
 const editQ = async (text, map) => { await item(text).locator('[data-question-edit]').click(); await page.waitForSelector('#dialog-body [name=text]'); if (map.text !== undefined) await field('text').fill(map.text); for (const [k, n] of [['required', 'required'], ['pub', 'Public'], ['pubText', 'PublicText']]) if (map[k] !== undefined) await setBox(n, map[k]); await apply(); };
 const waitStatus = async (...fragments) => { try { await page.waitForFunction(fs => { const t = document.querySelector('#edit-status').textContent; return fs.every(f => t.includes(f)) && !document.querySelector('#dirty-label').textContent.includes('保存しています'); }, fragments); } catch (e) { console.log('  現在の表示: ' + (await statusText()) + ' / ' + (await dirtyText())); throw e; } };
 const savedWait = text => page.waitForFunction(t => document.querySelector('#edit-status').textContent.includes(t) && document.querySelector('#commit-edit').disabled, text);
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); };
 const seqOf = from => writes.slice(from).filter(w => /\/(overview|phases|timetable|questions)$/.test(w)).map(w => w.replace(/^POST \/api\/ui\/events\/[^/]+\//, ''));
 const tamper = async mutate => { await page.route('**/api/ui/events/*/questions', route => { if (route.request().method() !== 'POST') return route.fallback(); const b = JSON.parse(route.request().postData()); mutate(b); return route.continue({ postData: JSON.stringify(b) }); }); };
 const untamper = () => page.unroute('**/api/ui/events/*/questions');
 const fulfillQ = (status, body) => page.route('**/api/ui/events/*/questions', route => route.request().method() === 'POST' ? route.fulfill({ status, contentType: 'application/json', body: typeof body === 'string' ? body : JSON.stringify(body ?? { error: 'x' }) }) : route.fallback());
 const dropped = () => { stamps.pop(); ipStamps.pop(); }; // 注入した応答はサーバーへ届かないので流量に数えない

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // ================= 1. 編集モード：イベント設問の区画（担当管理者） =================
 const E1 = await mkEvent(NAME + 'A');
 const seed = await qApi(E1, (ed, b) => { b.questions = [nq(SECRET + 'A', 'YesNo', { required: true }), nq(SECRET + 'B', 'Text', { public: true }), nq(SECRET + 'C', 'YesNo', { public: true }), nq(SECRET + 'D', 'Text')]; });
 check(seed.status === 200 && seed.body.questions.length === 4, '（前提）合成の設問4件（YES/NO・自由記述・公開・必須）を製品APIで作成');
 const Q = Object.fromEntries(seed.body.questions.map(q => [q.text.slice(-1), q.id]));
 addAnswer(Q.C, 'YES'); addAnswer(Q.D, null); // 回答の行（値あり・値なし）。値は読まない・表示しない
 const answers0 = answersOf(E1);
 asAssigned(E1);
 const getsBefore = urls.length;
 await enter(E1);
 check(urls.slice(getsBefore).some(u => u.endsWith('/api/ui/events/' + E1 + '/questions/editor')), '編集modeでイベント設問の編集用取得（GET .../questions/editor）を使う');
 const sections = await page.locator('.manage-panel > section:not(#manage-edit-frame):not(#manage-proxy-frame):not(#event-checkin-items):not(#event-notification-rules)').evaluateAll(ss => ss.map(s => s.querySelector('h2')?.textContent));
 check(sections.join(',') === 'フェーズ設定,イベント設問,イベント限定管理者設定' && await page.locator('.event-layout > div > section #question-section').count() === 0, 'イベント設問の区画が編集modeにイベント管理のタブへ出る（フェーズ設定・イベント設問・イベント限定管理者設定の順。監査ログは「監査」タブ）');
 check((await texts()).join(',') === ['A', 'B', 'C', 'D'].map(x => SECRET + x).join(','), '編集用取得の設問（保存順）を描画する');
 const smalls = await page.locator('#question-section .question-definition small').allTextContents();
 check(smalls[0].includes('YES / NO') && smalls[0].includes('必須') && smalls[0].includes('使用中') && smalls[0].includes('非公開') && smalls[1].includes('自由記述') && smalls[1].includes('任意') && smalls[1].includes('集計を公開') && smalls[2].includes('回答あり'), '形式・必須・使用状況・公開設定・回答の有無を表示');
 const del = i => page.locator('#question-section .question-definition').nth(i).locator('[data-question-delete]');
 check(await del(0).isEnabled() && await del(1).isEnabled() && await del(2).isDisabled() && await del(3).isDisabled() && (await del(2).getAttribute('title')).includes('使用停止を利用'), '回答がある設問（値なしの行を含む）は削除ボタンが無効（使用停止の案内）');
 check(await page.locator('#question-section .answer-list-section h3').textContent() === '回答一覧（管理者のみ）' && !(await page.locator('#question-section .answer-list-section').textContent()).includes('未接続') && await page.locator('#question-section #answers-fetch').count() === 1 && !urls.some(u => u.includes('/questions/answers')), '回答一覧（管理者のみ）は「最新を取得」だけを出し、開く前も編集modeへ入っても自動では取得しない（回答の値・回答者は表示しない）');
 check(await page.locator('#commit-edit').isDisabled() && (await dirtyText()).includes('変更はありません') && (await statusText()).includes('設問・登録の解除・担当管理者を保存') && (await statusText()).includes('ヘッダー画像は概要の編集画面で選ぶ・削除すると下書きになり') && !(await statusText()).includes('設問は未接続') && !(await statusText()).includes('担当管理者は未接続'), '変更が無ければ「変更を保存」は無効（案内に設問・担当管理者を含み、ヘッダー画像などは未接続と明記）');
 check(await page.locator('#detail-scope').textContent().then(t => t.includes('設問') && t.includes('設問の回答一覧〔管理者のみ') && t.includes('接続済み') && t.includes('監査ログ') && (t.includes('未接続') || t.includes('一部のみ接続')) && !t.includes('担当管理者の割当')), '設問の回答一覧は接続済み・未接続の範囲（監査ログの変更内容の記録・ヘッダー画像など）を画面に明記');
 const baseGuard = guard(E1), baseOthers = others(E1);

 // ================= 2. 下書き（保存しない） =================
 const P0 = qPosts();
 // モーダル：新規の初期値（YES/NO・非公開）と、本文公開の連動
 await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]');
 check(await page.locator('#dialog-title').textContent() === '設問を追加' && await field('type').inputValue() === 'YesNo' && await field('type').isEnabled() && !(await field('Public').isChecked()) && !(await field('required').isChecked()) && await field('PublicText').isDisabled() && await page.locator('#modal-submit').textContent() === '下書きに反映', '新規設問の初期値：YES/NO・任意・非公開・本文公開は選べない');
 await field('type').selectOption('Text');
 check(await field('PublicText').isEnabled(), '自由記述なら、集計を公開しなくても本文公開を選べる（QRQ15：集計の公開と別）');
 await setBox('Public', true); await setBox('PublicText', true);
 check(await field('PublicText').isEnabled() && await field('PublicText').isChecked(), '自由記述では集計公開と本文公開を一緒に選べる');
 await setBox('Public', false);
 check(await field('PublicText').isEnabled() && await field('PublicText').isChecked() && !(await field('Public').isChecked()), '集計の公開を外しても本文公開はそのまま（連動しない。QRQ15）');
 await setBox('Public', true); await setBox('PublicText', true); await field('type').selectOption('YesNo');
 check(await field('PublicText').isDisabled() && !(await field('PublicText').isChecked()), 'YES/NOへ変えると本文公開は連動して無効＋OFFになる');
 await field('text').fill(SECRET + '新規YN'); await field('type').selectOption('Text'); await setBox('Public', true); await setBox('PublicText', true); await setBox('required', true); await apply();
 check((await texts()).at(-1) === SECRET + '新規YN' && (await item(SECRET + '新規YN').locator('small').textContent()).includes('集計を公開・本文を公開') && (await item(SECRET + '新規YN').locator('small').textContent()).includes('新規（未保存）'), '追加は末尾へ下書きとして並ぶ（新規は未保存と表示）');
 await addQ({ text: SECRET + '新規既定' });
 check((await item(SECRET + '新規既定').locator('small').textContent()).includes('YES / NO') && (await item(SECRET + '新規既定').locator('small').textContent()).includes('任意') && (await item(SECRET + '新規既定').locator('small').textContent()).includes('非公開'), '既定のまま追加すると YES/NO・任意・非公開（集計は初期値が非公開）');
 check((await dirtyText()).includes('設問に未保存の変更があります') && await page.locator('#commit-edit').isEnabled() && qPosts() === P0 && guard(E1) === baseGuard, '追加は下書きだけ（POSTなし・DB不変）で、編集barに未保存を表示');
 // 既存の設問の編集：形式は変更できない
 await item(SECRET + 'A').locator('[data-question-edit]').click(); await page.waitForSelector('#dialog-body [name=text]');
 check(await page.locator('#dialog-title').textContent() === '設問を編集' && await field('type').isDisabled() && await field('text').inputValue() === SECRET + 'A' && await field('required').isChecked(), '既存設問の形式の選択欄は無効（作成後の形式変更は不可）。質問文・必須を表示');
 await field('text').fill(SECRET + 'A改名'); await setBox('required', false); await apply();
 check((await texts())[0] === SECRET + 'A改名' && (await item(SECRET + 'A改名').locator('small').textContent()).includes('任意'), '改名・必須の変更を下書きへ反映');
 await item(SECRET + 'B').locator('[data-question-edit]').click(); await page.waitForSelector('#dialog-body [name=text]');
 check(await field('PublicText').isEnabled() && !(await field('PublicText').isChecked()) && await field('Public').isChecked(), '既存の自由記述（集計公開）では本文公開を選べる（初期値は本文非公開）');
 await setBox('PublicText', true); await apply();
 check((await item(SECRET + 'B').locator('small').textContent()).includes('集計を公開・本文を公開'), '本文の公開を下書きへ反映');
 await item(SECRET + 'B').locator('[data-question-edit]').click(); await page.waitForSelector('#dialog-body [name=text]'); await setBox('Public', false);
 check(await field('PublicText').isEnabled() && await field('PublicText').isChecked(), '既存設問でも集計の公開を外して本文公開はそのまま（連動しない。QRQ15）');
 await apply();
 check((await item(SECRET + 'B').locator('small').textContent()).includes('本文を公開') && !(await item(SECRET + 'B').locator('small').textContent()).includes('集計を公開'), '集計を非公開にしても、本文の公開だけが下書きに残る（QRQ15）');
 // 使用停止／再開・並べ替え・削除
 await item(SECRET + 'C').locator('[data-question-toggle]').click();
 check(await item(SECRET + 'C').locator('[data-question-toggle]').textContent() === '再開' && (await item(SECRET + 'C').locator('small').textContent()).includes('停止中'), '使用停止は下書きで「再開」に切り替わり、停止中と表示');
 await item(SECRET + 'C').locator('[data-question-toggle]').click();
 check(await item(SECRET + 'C').locator('[data-question-toggle]').textContent() === '使用停止' && (await item(SECRET + 'C').locator('small').textContent()).includes('使用中'), '再開で使用中へ戻る');
 await item(SECRET + 'D').locator('[data-question-move$=",-1"]').click();
 check((await texts()).slice(0, 4).join(',') === [SECRET + 'A改名', SECRET + 'B', SECRET + 'D', SECRET + 'C'].join(','), '↑で上へ移動する');
 await item(SECRET + 'D').locator('[data-question-move$=",1"]').click();
 check((await texts()).slice(0, 4).join(',') === [SECRET + 'A改名', SECRET + 'B', SECRET + 'C', SECRET + 'D'].join(',') && await page.locator('#question-section .question-definition').first().locator('[data-question-move$=",-1"]').isDisabled() && await page.locator('#question-section .question-definition').last().locator('[data-question-move$=",1"]').isDisabled(), '↓で下へ戻せる（先頭の↑・末尾の↓は無効）');
 await item(SECRET + '新規既定').locator('[data-question-delete]').click();
 check(!(await texts()).includes(SECRET + '新規既定'), '未保存の新規設問の削除は下書きから外すだけ');
 await item(SECRET + 'B').locator('[data-question-delete]').click();
 check(!(await texts()).includes(SECRET + 'B') && qPosts() === P0 && guard(E1) === baseGuard, '削除は下書きで設問を外す（POSTなし・DB不変）');
 // ---- 入力検査（クライアント。項目別の固定文言・入力値をエコーしない・下書きは増えない） ----
 const before = (await texts()).length;
 const invalid = async (label, text, fragment) => {
  await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]'); await field('text').evaluate((e, v) => { e.value = v; }, text); await page.locator('#modal-submit').click(); // maxlength を超える入力は直接設定する（貼り付け・DOM操作を想定）
  const msg = await page.locator('#modal-error').textContent();
  const ok = msg.includes(fragment) && !msg.includes('SENT') && await page.locator('#dialog').evaluate(d => d.open) && (await texts()).length === before;
  await page.keyboard.press('Escape'); await closed(); check(ok, label);
 };
 await invalid('質問文が空（空白だけ）は項目別に拒否', '   ', '質問文は1〜200文字');
 await invalid('質問文が201文字は拒否', 'あ'.repeat(201), '質問文は1〜200文字');
 await invalid('質問文に制御文字（タブ）は拒否', 'a\tb', '質問文は1〜200文字');
 check(qPosts() === P0 && guard(E1) === baseGuard, '不正入力ではPOSTせずDBも不変');
 await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]'); await field('text').fill('あ'.repeat(200)); await apply();
 check((await texts()).at(-1) === 'あ'.repeat(200), '質問文200文字ちょうどは受け付ける'); await item('あ'.repeat(200)).locator('[data-question-delete]').click();
 // ---- キャンセルで破棄 ----
 await page.locator('#cancel-edit').click();
 check(await page.locator('.edit-bar,#question-section').count() === 0 && qPosts() === P0 && guard(E1) === baseGuard, '編集barのキャンセルで下書きを破棄し、DBは不変（POSTなし）');
 await page.locator('#edit-event').click(); await page.locator('[data-event-tab=manage]').click(); await page.waitForSelector('#question-section #add-question');
 check((await texts()).join(',') === ['A', 'B', 'C', 'D'].map(x => SECRET + x).join(',') && (await dirtyText()).includes('変更はありません'), '再び編集modeに入っても下書きは残らない');

 // ================= 3. 保存（設問だけ）：改名・必須・停止・公開・順序・論理削除。回答は不変 =================
 await addQ({ text: SECRET + '保存新規', type: 'Text', pub: true, pubText: true, required: true });
 await editQ(SECRET + 'A', { text: SECRET + 'A改名', required: false });
 await item(SECRET + 'B').locator('[data-question-toggle]').click(); // B（公開・回答なし）を停止
 await item(SECRET + 'C').locator('[data-question-toggle]').click(); // C（公開・回答あり）を停止
 await item(SECRET + 'D').locator('[data-question-move$=",-1"]').click(); // D↑（C と入替）
 await editQ(SECRET + 'D', { pub: true, pubText: true });
 await item(SECRET + 'A改名').locator('[data-question-delete]').click(); // 回答がない設問を削除
 const pubBefore = await publicTexts(E1), ev3 = evt(E1), au3 = count('Audits'), o3 = qPosts(), ph3 = phPosts(), ov3 = ovPosts(), tt3 = ttPosts();
 check(pubBefore.includes(SECRET + 'B') && pubBefore.includes(SECRET + 'C'), '（前提）停止前は公開設問B・Cが公開側の集計に出る');
 await budget();
 await page.locator('#commit-edit').dblclick();
 await savedWait('設問を保存しました');
 check(qPosts() === o3 + 1 && ovPosts() === ov3 && phPosts() === ph3 && ttPosts() === tt3, '確認して保存すると送信は1回（二重クリックでも1回）で、概要・フェーズ・タイムテーブルは送らない');
 const live = qrows(E1), all = qrows(E1, true), byText = t => live.find(r => r.Text === t);
 check(live.map(r => r.Text).join(',') === [SECRET + 'B', SECRET + 'D', SECRET + 'C', SECRET + '保存新規'].join(',') && live.every((r, i) => r.SortOrder === i), 'EventQuestionsは保存後の並び順（SortOrder 0から連番）');
 check(byText(SECRET + 'B').Disabled === 1 && byText(SECRET + 'C').Disabled === 1 && byText(SECRET + 'D').Disabled === 0 && byText(SECRET + 'D').Public === 1 && byText(SECRET + 'D').PublicText === 1 && byText(SECRET + 'D').Type === 'Text' && byText(SECRET + '保存新規').Required === 1 && byText(SECRET + '保存新規').Public === 1 && byText(SECRET + '保存新規').PublicText === 1 && byText(SECRET + 'B').Public === 1 && byText(SECRET + 'B').PublicText === 0, '停止（Disabled）・集計公開（Public）・本文公開（PublicText）・必須・形式を保存（形式は変えない）');
 check(!live.some(r => r.Text.startsWith(SECRET + 'A')) && all.some(r => r.Text === SECRET + 'A' && r.DeletedAt !== null) && all.length === live.length + 1, '削除は論理削除（行は DeletedAt つきで残り、物理削除されない。削除する設問の下書き上の改名は保存しない）');
 check(answersOf(E1) === answers0, '回答の行は不変（停止・改名・公開設定の変更でも回答テーブルに書かない）');
 const evA = evt(E1);
 check(evA.RowVersion === ev3.RowVersion && JSON.stringify(evA) === JSON.stringify(ev3) && others(E1) === baseOthers, '概要の版（SessionEvent.RowVersion）・概要・フェーズ・タイムテーブル・登録は不変');
 const acts = auditQ();
 check(['EventQuestionUpdated', 'EventQuestionEnabledChanged', 'EventQuestionMoved', 'EventQuestionDeleted', 'EventQuestionVisibilityChanged', 'EventQuestionBodyVisibilityChanged'].every(a => acts.some(x => x.Action === a)) && count('Audits') > au3 && !JSON.stringify(rows('SELECT Id, ActorId, Action, EntityId, At, Detail FROM Audits')).includes('SENT'), '監査は操作の事実だけ（質問文などの内容は書かない）');
 check((await statusText()).includes('設問を保存しました') && !(await statusText()).includes('概要を保存しました') && (await dirtyText()).includes('変更はありません') && (await texts()).join(',') === live.map(r => r.Text).join(','), '成功の表示は保存した設問だけ。保存後の画面はサーバーの状態（並び）と一致');
 const pubAfter = await publicTexts(E1);
 check(!pubAfter.includes(SECRET + 'B') && !pubAfter.includes(SECRET + 'C') && pubAfter.includes(SECRET + 'D'), '停止すると公開側（イベント詳細の公開集計）から隠れる（公開のDは出る）');
 // 再開で戻る
 await item(SECRET + 'C').locator('[data-question-toggle]').click(); await budget(); await page.locator('#commit-edit').click(); await savedWait('設問を保存しました');
 const pubBack = await publicTexts(E1);
 check(pubBack.includes(SECRET + 'C') && !pubBack.includes(SECRET + 'B') && answersOf(E1) === answers0 && byTextAfter(E1, SECRET + 'C').Disabled === 0, '再開すると公開側へ戻る（回答の行は不変）');
 function byTextAfter(id, t) { return qrows(id).find(r => r.Text === t); }
 // 再読込後も保持
 await page.locator('#cancel-edit').click(); await page.locator('#edit-event').click(); await page.locator('[data-event-tab=manage]').click(); await page.waitForSelector('#question-section #add-question');
 check((await texts()).join(',') === qrows(E1).map(r => r.Text).join(',') && (await item(SECRET + 'B').locator('[data-question-toggle]').textContent()) === '再開', '再読込後の編集用取得も保存順・停止状態を保持');

 // ================= 4. 回答がある設問の削除不可：UIは無効、サーバーは409。回答の行は不変 =================
 const E2 = await mkEvent(NAME + 'B');
 const s2 = await qApi(E2, (ed, b) => { b.questions = [nq(SECRET + 'X'), nq(SECRET + 'Y', 'Text'), nq(SECRET + 'Z')]; });
 const Q2 = Object.fromEntries(s2.body.questions.map(q => [q.text.slice(-1), q.id]));
 addAnswer(Q2.X, 'YES');
 asAssigned(E2); await enter(E2);
 check(await item(SECRET + 'X').locator('[data-question-delete]').isDisabled() && await item(SECRET + 'Y').locator('[data-question-delete]').isEnabled(), '回答がある設問の削除ボタンは無効');
 // APIを直接叩いても409（questionAnswered）。何も消えない。
 const gAns = guard(E2); await budget();
 const r409 = await qApi(E2, (ed, b) => { b.questions = b.questions.filter(q => q.id !== Q2.X); b.deleted = [Q2.X]; });
 check(r409.status === 409 && r409.body.code === 'questionAnswered' && guard(E2) === gAns && !JSON.stringify(r409.body).includes(SECRET), 'サーバーも回答がある設問の削除は409（questionAnswered）で拒否し、何も書かない');
 // 画面を開いた後に回答が付いた設問を削除して保存する → 409。下書きは保たれ、最新を取得すると削除が取り消される
 await page.locator('#cancel-edit').click(); await page.locator('#edit-event').click(); await page.locator('[data-event-tab=manage]').click(); await page.waitForSelector('#question-section #add-question');
 await item(SECRET + 'Y').locator('[data-question-delete]').click(); await addQ({ text: SECRET + '重ね追加' }); await item(SECRET + 'Z').locator('[data-question-toggle]').click();
 addAnswer(Q2.Y, '回答本文は表示しない'); // 別の画面で回答が付いた
 const gStale = guard(E2), pS = qPosts(); await budget();
 await page.locator('#commit-edit').click();
 await waitStatus('回答がある設問は削除できません');
 const stale = await statusText();
 check(qPosts() === pS + 1 && guard(E2) === gStale && stale.includes('設問は未保存です') && stale.includes('下書きは保持しています') && stale.includes('使用停止') && !stale.includes('SENT') && !stale.includes('回答本文') && (await dirtyText()).includes('設問に未保存') && await page.locator('#question-reload').isVisible() && await page.locator('#edit-status').getAttribute('role') === 'alert', '回答が付いた設問の削除は409。下書きを保ち、使用停止を案内する（回答の値は出さない・DB不変）');
 await page.locator('#question-reload').click(); await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await texts()).includes(SECRET + 'Y') && await item(SECRET + 'Y').locator('[data-question-delete]').isDisabled() && (await texts()).includes(SECRET + '重ね追加') && (await item(SECRET + 'Z').locator('small').textContent()).includes('停止中') && (await dirtyText()).includes('設問に未保存'), '最新を取得すると、回答が付いた設問は残り（削除ボタンは無効）、他の下書き（追加・停止）は重なる');
 await budget(); await page.locator('#commit-edit').click(); await savedWait('設問を保存しました');
 check(qrows(E2).some(r => r.Text === SECRET + 'Y') && qrows(E2).some(r => r.Text === SECRET + '重ね追加') && qrows(E2).find(r => r.Text === SECRET + 'Z').Disabled === 1, '重ねた下書きを保存し直すと成功（回答がある設問は残る）');
 // 別画面が同じ設問の「必須」を変え、自分は設問文だけを変えた場合：重ねると両方残る。別画面が削除した設問への編集は反映せず、設問文を知らせる。
 await editQ(SECRET + '重ね追加', { text: SECRET + '重ね追加改' });
 sql.prepare("UPDATE EventQuestions SET Required = 1 WHERE EventId = ? AND Text = ?").run(E2, SECRET + '重ね追加');
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('他の操作で更新されています');
 await page.locator('#question-reload').click(); await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 await item(SECRET + '重ね追加改').locator('[data-question-edit]').click(); await page.waitForSelector('#dialog-body [name=text]');
 check(await page.locator('#dialog-body [name=required]').isChecked(), '別画面が変えた「必須」は残り、自分が変えた設問文だけが重なる');
 await page.keyboard.press('Escape'); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await budget(); await page.locator('#commit-edit').click(); await savedWait('設問を保存しました');
 check(qrows(E2).some(r => r.Text === SECRET + '重ね追加改' && r.Required === 1), '保存すると、設問文（自分）と必須（別画面）の両方が残る');
 await editQ(SECRET + '重ね追加改', { text: SECRET + '重ね追加乙' });
 sql.prepare("UPDATE EventQuestions SET DeletedAt = '2031-01-01T00:00:00.0000000+00:00' WHERE EventId = ? AND Text = ?").run(E2, SECRET + '重ね追加改');
 await budget(); await page.locator('#commit-edit').click(); await waitStatus('他の操作で更新されています');
 await page.locator('#question-reload').click(); await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 check((await statusText()).includes('反映していない編集があります：「' + SECRET + '重ね追加乙」') && !(await texts()).includes(SECRET + '重ね追加乙'), '別画面が削除した設問への編集は、反映せず設問文を知らせる');
 await page.locator('#cancel-edit').click();

 // ================= 5. サーバーの検証400（クライアントを迂回した要求）：項目別の固定文言・DB不変・下書きを保つ =================
 await enter(E1); await addQ({ text: SECRET + '検証' });
 const g400 = guard(E1);
 const bad = async (code, fragment, mutate) => {
  await budget(); const p = qPosts(); await tamper(mutate);
  await page.locator('#commit-edit').click();
  await page.waitForFunction(f => document.querySelector('#edit-status').textContent.includes(f), fragment);
  const text = await statusText();
  check(qPosts() === p + 1 && guard(E1) === g400 && text.includes('設問は未保存です') && !text.includes('SENT') && (await dirtyText()).includes('設問に未保存') && await page.locator('#commit-edit').isEnabled() && await page.locator('#edit-status').getAttribute('role') === 'alert', 'サーバーの400（' + code + '）を項目別に表示し、下書きを保ち、DBは不変');
  await untamper();
 };
 await bad('text', '質問文は1〜200文字', b => { b.questions.at(-1).text = ''; });
 await bad('type', '回答形式を確認', b => { b.questions[0].type = b.questions[0].type === 'Text' ? 'YesNo' : 'Text'; });
 await bad('publicText', '本文の公開は、自由記述の設問だけ', b => { b.questions.at(-1).publicText = true; });
 await bad('count', '設問は合計50件まで', b => { for (let i = 0; i < 50; i++) b.questions.push({ id: null, text: 't' + i, type: 'YesNo', required: false, disabled: false, public: false, publicText: false }); });
 await bad('questionId', '設問の指定を確認', b => { b.questions.shift(); });
 await bad('body', '入力内容を確認', b => { b.extra = 1; });
 await page.locator('#cancel-edit').click();

 // ================= 6. 別画面で版が進んだ場合：409・下書きを保つ・最新取得して重ねて再保存 =================
 await enter(E1);
 await addQ({ text: SECRET + '競合追加' }); await editQ(SECRET + 'D', { text: SECRET + 'D手元' });
 const other = await qApi(E1, (ed, b) => { b.questions.find(q => q.text === SECRET + 'B').text = SECRET + 'B他画面'; });
 check(other.status === 200, '（前提）別画面の保存（製品API）で版を進める');
 const gConf = guard(E1), pc = qPosts(); await budget();
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 check(qPosts() === pc + 1 && guard(E1) === gConf && !qrows(E1).some(r => r.Text === SECRET + '競合追加') && (await dirtyText()).includes('設問に未保存') && await page.locator('#question-reload').isVisible() && (await texts()).includes(SECRET + '競合追加'), '版が進んでいれば409：下書きは保たれ、他の更新を上書きしない（最新取得の入口を出す）');
 await budget(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('他の操作で更新されています'));
 check(!qrows(E1).some(r => r.Text === SECRET + '競合追加'), '同じ古い版での再保存も自動では上書きしない');
 await page.locator('#question-reload').click();
 await page.waitForFunction(() => document.querySelector('#edit-status').textContent.includes('下書きを重ねました'));
 const merged = await texts();
 check(merged.includes(SECRET + 'B他画面') && merged.includes(SECRET + '競合追加') && merged.includes(SECRET + 'D手元') && !merged.includes(SECRET + 'D') && await page.locator('#question-reload').count() === 0 && (await dirtyText()).includes('設問に未保存'), '最新を取得すると他画面の更新を表示し、下書き（追加・改名）だけを重ねる');
 await budget(); await page.locator('#commit-edit').click(); await savedWait('設問を保存しました');
 check(qrows(E1).some(r => r.Text === SECRET + '競合追加') && qrows(E1).some(r => r.Text === SECRET + 'B他画面') && qrows(E1).some(r => r.Text === SECRET + 'D手元'), '確認して保存し直すと成功（他画面の更新と下書きの両方が残る）');
 await page.locator('#cancel-edit').click();

 // ================= 7. 概要・フェーズ・タイムテーブル・設問を同時に変更して保存：順序（設問が最後）・二重クリック・途中失敗の明示 =================
 const ovOpen = async () => { await page.locator('#overview').click(); await page.waitForSelector('.overview-layout'); };
 const ovSet = async map => { await ovOpen(); if (await page.locator('#dialog-body [name=Location]').inputValue() === '') await page.locator('#dialog-body [name=Location]').fill('合成会場'); for (const [name, value] of Object.entries(map)) await page.locator('#dialog-body [name=' + name + ']').fill(value); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const phNew = async name => { await page.locator('#new-phase').click(); await page.waitForSelector('#dialog-body [name=Name]'); await page.locator('#dialog-body [name=Name]').fill(name); await page.locator('#dialog-body [name=MaxPicks]').fill('1'); await page.locator('#modal-submit').click(); await closed(); };
 const addTr = async (title, duration) => { await page.locator('[data-event-tab=main]').click(); await page.locator('#add-transition').click(); await page.waitForSelector('#dialog-body [name=Title]'); await page.locator('#dialog-body [name=Title]').fill(title); await page.locator('#dialog-body [name=Duration]').fill(duration); await apply(); await page.locator('[data-event-tab=manage]').click(); };
 await enter(E1);
 await ovSet({ Title: SECRET + '概要併用' }); await phNew(SECRET + 'フェーズ併用'); await addTr(SECRET + '進行併用', '0:20'); await addQ({ text: SECRET + '設問併用' });
 check((await dirtyText()).includes('概要・フェーズ・タイムテーブル・設問に未保存の変更があります') && (await statusText()).includes('概要→フェーズ→タイムテーブル→設問'), '4つの未保存を表示し、保存の順序（設問が最後）を案内');
 const w0 = writes.length, ev7 = evt(E1);
 await budget(4);
 await page.locator('#commit-edit').dblclick();
 await waitStatus('概要を保存しました', 'フェーズを保存しました', 'タイムテーブルを保存しました', '設問を保存しました');
 check(seqOf(w0).join(',') === 'overview,phases,timetable,questions', '二重クリックでも概要・フェーズ・タイムテーブル・設問は各1回で、この順（設問が最後）に別の要求で送る');
 check(evt(E1).Title === SECRET + '概要併用' && evt(E1).RowVersion === ev7.RowVersion + 1 && phases(E1).some(p => p.Name === SECRET + 'フェーズ併用') && tparts(E1).some(r => r.Name === SECRET + '進行併用') && qrows(E1).some(r => r.Text === SECRET + '設問併用'), '4つとも保存され、概要の版だけが進む（設問は概要の版を動かさない）');
 // 例外規則（タイムテーブルを先に送る）でも、設問は最後
 const E5 = await mkEvent(NAME + 'E', '2031-06-10T19:00:00+09:00');
 await budget();
 const tt5 = await (await context.request.get(base + '/api/ui/events/' + E5 + '/timetable/editor')).json(), D5 = Object.fromEntries(tt5.definitions.map(d => [d.name, d.id]));
 await budget(); await apiPost('/api/ui/events/' + E5 + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt5.timetableVersion, settings: { ...tt5.settings, plannedEndAt: '2031-06-10T21:00:00+09:00' }, rows: [{ key: 'k1', kind: 'Song', title: '例外曲', artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D5.Vo] }], deleted: [] });
 asAssigned(E5); await enter(E5);
 await ovSet({ ScheduledDate: '2031/06/11 19:00' });
 await page.locator('[data-event-tab=main]').click(); await page.locator('#start-time').click(); await page.waitForSelector('#dialog-body [name=end]'); await page.locator('#dialog-body [name=end]').fill('21:00:00'); await apply(); await page.locator('[data-event-tab=manage]').click();
 await addQ({ text: SECRET + '例外設問' });
 const w1 = writes.length;
 await budget(3); await page.locator('#commit-edit').click();
 await waitStatus('概要を保存しました', 'タイムテーブルを保存しました', '設問を保存しました');
 check(seqOf(w1).join(',') === 'timetable,overview,questions' && evt(E5).ScheduledDate === '2031-06-11T10:00:00.000Z' && qrows(E5).some(r => r.Text === SECRET + '例外設問'), '例外規則（開始と終了予定を同時に遅らせる）でタイムテーブルを先に送るときも、設問は最後に送る');
 await page.locator('#cancel-edit').click();
 // 途中失敗：フェーズが失敗（429）すると、概要は保存済み・フェーズ／タイムテーブル／設問は未保存と明示する
 await enter(E1);
 await ovSet({ Title: SECRET + '概要併用2' }); await phNew(SECRET + 'フェーズ失敗'); await addQ({ text: SECRET + '設問失敗' });
 const w4 = writes.length, g4 = guard(E1);
 await page.route('**/api/ui/events/*/phases', route => route.request().method() === 'POST' ? route.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: 'x' }) }) : route.fallback());
 await budget(2); await page.locator('#commit-edit').click();
 await waitStatus('概要は保存済みです');
 const t4 = await statusText();
 check(t4.includes('概要は保存済みです。') && t4.includes('フェーズは未保存です。') && t4.includes('設問は送信していません（未保存です）') && seqOf(w4).join(',') === 'overview,phases' && evt(E1).Title === SECRET + '概要併用2' && !qrows(E1).some(r => r.Text === SECRET + '設問失敗') && JSON.stringify(qrows(E1, true)) === JSON.stringify(JSON.parse(g4)[0]), '途中で止まったら、どれが保存済みでどれが未保存かを明示し、後続（設問）は送らない');
 check((await dirtyText()).includes('フェーズと設問に未保存') && !(await dirtyText()).includes('概要'), '下書きは未保存側（フェーズ・設問）だけ残る');
 await page.unroute('**/api/ui/events/*/phases'); forget(/\/phases$/); ipStamps.pop();
 // 設問だけが失敗：タイムテーブルは保存済み・設問は未保存
 const w5 = writes.length; await budget(2); await fulfillQ(429); await page.locator('#commit-edit').click();
 await waitStatus('フェーズは保存済みです');
 const t5 = await statusText();
 check(seqOf(w5).join(',') === 'phases,questions' && t5.includes('フェーズは保存済みです。') && t5.includes('設問は未保存です。') && !qrows(E1).some(r => r.Text === SECRET + '設問失敗') && (await dirtyText()).includes('設問に未保存') && !(await dirtyText()).includes('フェーズ'), '設問が最後に失敗しても、保存済み（フェーズ）と未保存（設問）を明示し、下書きは設問だけ残る');
 await page.unroute('**/api/ui/events/*/questions'); dropped(); forget(/\/questions$/);
 const w6 = writes.length; await budget(); await page.locator('#commit-edit').click(); await savedWait('設問を保存しました');
 check(seqOf(w6).join(',') === 'questions' && qrows(E1).some(r => r.Text === SECRET + '設問失敗') && !(await statusText()).includes('フェーズを保存しました'), '直してもう一度保存すると、未保存だった設問だけを送る（保存済みの側は再送しない）');
 await page.locator('#cancel-edit').click();

 // ================= 8. 結果不明（応答だけ喪失）：成功と断定せず、同じoperationId・同じ内容で再送して確認。保存は1回分 =================
 await enter(E1); await addQ({ text: SECRET + '結果不明' });
 let aborted = false;
 await page.route('**/api/ui/events/*/questions', async route => { if (route.request().method() !== 'POST' || aborted) return route.fallback(); aborted = true; await route.fetch(); await route.abort('failed'); });
 await budget(2); const u0 = qPosts(); await page.locator('#commit-edit').click();
 await waitStatus('保存できたかどうかを確認できませんでした');
 const auditsA = auditQ().length;
 check(await page.locator('#commit-edit').textContent() === '保存結果を確認する' && !(await statusText()).includes('設問を保存しました') && (await dirtyText()).includes('設問に未保存') && qrows(E1).filter(r => r.Text === SECRET + '結果不明').length === 1, '結果不明は成功と断定せず、下書きを保ち確認操作へ切り替える（サーバーでは保存済み）');
 await page.locator('#commit-edit').click(); await waitStatus('設問を保存しました');
 const two = bodies.slice(-2);
 check(qPosts() === u0 + 2 && JSON.parse(two[0]).operationId === JSON.parse(two[1]).operationId && two[0] === two[1] && qrows(E1).filter(r => r.Text === SECRET + '結果不明').length === 1 && auditQ().length === auditsA, '同じoperationId・同じ内容で再送して確認でき、二重には保存されない（行・監査は1回分）');
 await page.unroute('**/api/ui/events/*/questions');
 // 送信中は操作を無効化し、送信中に閉じても中断しない
 await addQ({ text: SECRET + '送信中' });
 let release; const held = new Promise(r => { release = r; });
 await page.route('**/api/ui/events/*/questions', async route => { if (route.request().method() !== 'POST') return route.fallback(); await held; return route.continue(); });
 await budget(); await page.locator('#commit-edit').click();
 await page.waitForFunction(() => document.querySelector('#dirty-label').textContent.includes('保存しています'));
 check(await page.locator('#cancel-edit,#overview,#add-question,#question-section [data-question-edit],#question-section [data-question-toggle],#question-section [data-question-move],#question-section [data-question-delete]').evaluateAll(es => es.length > 8 && es.every(e => e.disabled)) && await page.locator('#commit-edit').isDisabled(), '送信中は設問の操作・キャンセル・保存を無効にする');
 await page.locator('#question-section [data-question-edit]').first().click({ force: true }).catch(() => {});
 check(await page.locator('#dialog').evaluate(d => !d.open), '送信中は設問の編集モーダルも開かない');
 release(); await waitStatus('設問を保存しました');
 check(qrows(E1).some(r => r.Text === SECRET + '送信中'), '送信は中断されず保存される');
 await page.unroute('**/api/ui/events/*/questions');

 // ================= 9. 401：再ログインを案内し、下書き・私有表示を残さない =================
 await addQ({ text: SECRET + '失効' });
 await fulfillQ(401);
 const g401 = guard(E1); await page.locator('#commit-edit').click(); await page.waitForSelector('#login-form'); dropped();
 check(await page.locator('.edit-bar,#question-section,.hero').count() === 0 && !(await page.content()).includes(SECRET) && guard(E1) === g401, '401は再ログインを案内し、下書き・私有表示を残さない（DB不変）');
 await page.unroute('**/api/ui/events/*/questions'); forget(/\/questions$/);
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // ================= 10. 権限：担当でも全体管理者でもなければ編集入口が無く、APIは存在しない対象と同じ404。全体管理者は担当でなくても可 =================
 sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(E1, ME); sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await page.goto(base + '/#/events/' + E1); await page.reload(); await page.waitForFunction(() => document.querySelector('#app .hero, #app .panel h1'));
 await budget(2); const gPerm = guard(E1), nA = await context.request.get(base + '/api/ui/events/' + E1 + '/questions/editor'), nB = await context.request.get(base + '/api/ui/events/no-such-event/questions/editor');
 const nC = await apiPost('/api/ui/events/' + E1 + '/questions', { operationId: crypto.randomUUID(), expectedVersion: '0'.repeat(64), questions: [], deleted: [] }), nD = await apiPost('/api/ui/events/no-such-event/questions', { title: 1 });
 check(await page.locator('#edit-event,.edit-bar,#question-section,#overview').count() === 0 && [nA, nB, nC, nD].every(r => r.status() === 404) && await nA.text() === await nB.text() && await nC.text() === await nD.text() && guard(E1) === gPerm, '担当を外れた管理者・一般利用者に編集入口がなく、APIは不明な対象と同じ404（検査結果も返さず、何も書かない）');
 await page.goto(base + '/#/events/' + E5); await page.reload(); await page.waitForSelector('#edit-event');
 check(await page.locator('#edit-event').count() === 1, '別イベントの担当管理者は、担当するイベントにだけ入口がある');
 asGlobal(); const E3 = await mkEvent(NAME + 'C'); sql.prepare('DELETE FROM EventAdmins WHERE EventId = ?').run(E3);
 await enter(E3); await addQ({ text: SECRET + '全体管理者', type: 'Text' }); await budget(); await page.locator('#commit-edit').click(); await savedWait('設問を保存しました');
 check(qrows(E3).some(r => r.Text === SECRET + '全体管理者') && get('SELECT COUNT(*) AS c FROM EventAdmins WHERE EventId = ?', E3).c === 0, '全体管理者は担当でなくても設問を保存できる（担当管理者は増えない）');
 await page.locator('#cancel-edit').click();

 // ================= 10b. 状態別の表示（403・404・422・429・通信失敗・不正な成功応答は区別する）。下書きは保ち、DBは不変 =================
 asAssigned(E5); await enter(E5); await addQ({ text: SECRET + '状態別' });
 const gStatus = guard(E5);
 const statuses = [[403, 'このログイン状態では使用できません', false], [404, '権限がなくなりました', false], [422, '保存済みのイベントを確認できないため保存できません', false], [429, '操作が多すぎます', false], [503, '保存できたかどうかを確認できませんでした', true], [200, '保存できたかどうかを確認できませんでした', true]];
 for (const [code, fragment, unknown] of statuses) {
  await fulfillQ(code, code === 200 ? '{"x":1}' : undefined);
  await page.locator('#commit-edit').click(); await waitStatus(fragment); dropped();
  const text = await statusText();
  check(text.includes('設問は未保存です') && text.includes('下書きは保持しています') && !text.includes('設問を保存しました') && (await dirtyText()).includes('設問に未保存') && guard(E5) === gStatus && (await page.locator('#commit-edit').textContent() === '保存結果を確認する') === unknown && await page.locator('#commit-edit').isEnabled(), (code === 200 ? '不正な成功応答' : code) + 'は他の失敗と区別して表示し、下書きを保つ（DB不変）' + (unknown ? '。結果不明は確認操作へ' : ''));
  await page.unroute('**/api/ui/events/*/questions');
  if (unknown) await item(SECRET + '状態別').locator('[data-question-toggle]').click(); // 下書きを変えると新しい操作として扱う（確認ボタンは通常の保存へ戻る）
 }
 forget(/\/questions$/);
 check(await page.locator('#commit-edit').textContent() === '変更を保存', '下書きを変えると新しい操作として扱い、確認ボタンは通常の保存へ戻る');
 // 不正なDTO（編集用取得）は編集を開けない
 await page.locator('#cancel-edit').click();
 await page.route('**/api/ui/events/*/questions/editor', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ questionVersion: 'x', questions: [] }) }));
 await page.locator('#edit-event').click(); await page.locator('[data-event-tab=manage]').click(); await page.waitForSelector('#question-retry');
 check((await page.locator('#question-status').textContent()).includes('編集を開けません') && await page.locator('#add-question').count() === 0 && await page.locator('#question-section .question-definition').count() === 0, '不正な編集用取得のDTOは編集を開けないと表示し、設問の編集入口を出さない');
 await page.unroute('**/api/ui/events/*/questions/editor');
 await page.route('**/api/ui/events/*/questions/editor', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{}' }));
 await page.locator('#question-retry').click(); await page.waitForFunction(() => document.querySelector('#question-status')?.textContent.includes('読み込めませんでした'));
 check(await page.locator('#question-retry').isVisible(), '取得失敗は再読み込みの入口つきで表示する');
 await page.unroute('**/api/ui/events/*/questions/editor'); forget(/\/questions\/editor$/);
 await page.locator('#question-retry').click(); await page.waitForSelector('#question-section #add-question');
 check((await texts()).includes(SECRET + '状態別') === false && (await texts()).length === qrows(E5).length, '再読み込みで復帰できる');
 await page.locator('#cancel-edit').click();

 // ================= 11. 入力値の取り扱い：文字として表示・URL／console／Web Storageへ出さない・送信本文は固定項目だけ =================
 const LEAK = 'SENT漏えい確認';
 await enter(E5);
 await addQ({ text: '<img src=x onerror="window.__qsExecuted=1">' + LEAK });
 check(await page.locator('#question-section img').count() === 0 && (await page.evaluate(() => window.__qsExecuted === undefined)) && (await texts()).some(t => t.includes('<img src=x') && t.includes(LEAK)), '質問文は文字として表示し、HTMLとして実行しない');
 await page.locator('#question-section [data-question-edit]').last().click(); await page.waitForSelector('#dialog-body [name=text]');
 check((await field('text').inputValue()).includes('<img src=x') && await page.locator('#dialog-body img').count() === 0 && (await page.evaluate(() => window.__qsExecuted === undefined)), '編集モーダルでも質問文は値として扱う（HTMLを実行しない）');
 await page.keyboard.press('Escape'); await closed();
 check(await page.evaluate(leak => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1') && !JSON.stringify({ ...sessionStorage }).includes(leak), LEAK) && !urls.some(u => u.includes(LEAK) || decodeURIComponent(u).includes(LEAK)) && !logs.some(l => l.includes(LEAK) || l.includes(SECRET)), '下書き・入力値をWeb Storage・URL・consoleへ出さない');
 await page.locator('#cancel-edit').click();
 check(!(await page.content()).includes(LEAK) && await page.evaluate(leak => !JSON.stringify({ ...sessionStorage }).includes(leak) && Object.keys(localStorage).every(k => k === 'sem.passkey-hint'), LEAK), 'キャンセル後はDOM・Web Storageに入力値を残さない');
 const fixed = bodies.map(b => JSON.parse(b)).filter(j => !('extra' in j));
 check(bodies.length > 10 && fixed.length > 10 && fixed.every(j => Object.keys(j).sort().join(',') === 'deleted,expectedVersion,operationId,questions' && /^[0-9a-f]{64}$/.test(j.expectedVersion) && j.questions.every(q => Object.keys(q).sort().join(',') === 'disabled,id,public,publicText,required,text,type' && (q.id === null || typeof q.id === 'string'))) && bodies.every(b => !b.includes(ME) && !b.includes('eventId')), '送信本文は固定項目（版・操作番号・設問・削除）だけで、利用者ID・イベントIDを含まない。新規は id:null（クライアントはIDを作らない）');

 // ================= 12. 50件の上限（クライアントの事前検査）と、既存の最大件数での追加 =================
 const E6 = await mkEvent(NAME + 'F');
 const s6 = await qApi(E6, (ed, b) => { b.questions = Array.from({ length: 50 }, (_, i) => nq('上限' + String(i).padStart(2, '0'))); });
 check(s6.status === 200 && s6.body.questions.length === 50, '（前提）50件の設問を製品APIで作成');
 asAssigned(E6); await enter(E6);
 await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]'); await field('text').fill('51件目'); await page.locator('#modal-submit').click();
 check((await page.locator('#modal-error').textContent()).includes('設問は合計50件まで') && await page.locator('#question-section .question-definition').count() === 50, '51件目は項目別の固定文言で拒否する（下書きは増えない）');
 await page.keyboard.press('Escape'); await closed();
 const g6 = guard(E6); await page.locator('#question-section .question-definition').first().locator('[data-question-delete]').click(); await addQ({ text: '入れ替え' });
 check(await page.locator('#question-section .question-definition').count() === 50 && guard(E6) === g6, '1件消せば追加できる（50件のまま・DB不変）');
 await page.locator('#cancel-edit').click();

 // ================= 13. 画面の見た目：固定mockとの骨格・字体・配色・寸法の一致（390・1440の2幅。マウス退避とアニメーション完了待ちの settle を前置） =================
 // 13は設問の読取そのものを確かめる節ではなく、区画の見た目比較（挿入・再読込・待機の多い固定mock比較）。その間の流量窓の消費で、ページの自動読取（appearance・概要・未読数など）が受けた429は14以降の検査対象外（14の冒頭で捨てる）。
 const rl13 = readLimits.length;
 const EP = await mkEvent(NAME + 'P');
 await qApi(EP, (ed, b) => { b.questions = [nq(SECRET + '比較用', 'Text', { required: true, public: true })]; });
 asAssigned(EP); await enter(EP);
 const qStyle = p => p.evaluate(() => {
  const sec = [...document.querySelectorAll('.event-layout > div > section, .manage-panel > section')].find(s => s.querySelector('h2')?.textContent === 'イベント設問');
  const pick = el => { if (!el) return null; const c = getComputedStyle(el); return [c.fontFamily, c.fontSize, c.fontWeight, c.padding, c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, c.borderTopWidth, c.borderBottomWidth, c.borderBottomColor, c.cursor]; };
  const q = s => sec.querySelector(s), box = el => Math.round(el.getBoundingClientRect().width), def = q('.question-definition');
  return { shape: [...sec.children].filter(c => c.id !== 'question-scope').map(c => c.tagName === 'DETAILS' ? 'DIV.answer-list-section' : c.tagName + '.' + c.className).join('|'), buttons: [...def.querySelectorAll('button')].map(b => b.textContent + ':' + b.className).join(','),
   style: [sec, q('h2'), q('#add-question'), def, def.querySelector('strong'), def.querySelector('small'), def.querySelector('.actions'), ...[...def.querySelectorAll('button')]].map(pick) /* 回答一覧は折りたたまない製品側の見出しにしたため、固定mockの details・summary は比べない */, widths: [sec, def].map(box) };
 });
 const qModal = p => p.evaluate(() => {
  const pick = s => { const el = document.querySelector(s); if (!el) return null; const c = getComputedStyle(el), r = el.getBoundingClientRect(); return [c.fontFamily, c.fontSize, c.padding, s === '#dialog' ? '' : c.margin, c.borderRadius, c.backgroundColor, c.color, c.display, Math.round(r.width)]; }; // 高さ・ダイアログの余白は説明文の差（製品は連動条件を補足する）で変わるため比較しない
  const label = n => 'label:has([name=' + n + '])';
  return { title: document.querySelector('#dialog-title').textContent, submit: document.querySelector('#modal-submit').textContent, captions: [...document.querySelectorAll('#dialog-body > label .compact-caption')].map(c => c.firstChild.textContent + ':' + c.lastElementChild.textContent + ':' + c.lastElementChild.hidden).join(','), order: [...document.querySelectorAll('#dialog-body > *')].map(c => c.tagName + '.' + c.className.replace(/\s+/g, '.')).join('|'),
   style: ['#dialog', '#dialog-title', '#dialog-body ' + label('text'), '#dialog-body ' + label('text') + ' input', '#dialog-body ' + label('text') + ' .compact-caption', '#dialog-body ' + label('text') + ' .help-button', '#dialog-body ' + label('type') + ' select', '#dialog-body ' + label('required'), '#dialog-body ' + label('required') + ' input', '#dialog-body ' + label('Public'), '#dialog-body ' + label('Public') + ' input', '#dialog-body ' + label('PublicText'), '#dialog-body ' + label('PublicText') + ' input', '#dialog-body > p.tiny.muted', '.dialog-footer', '#cancel', '#modal-submit'].map(pick) };
 });
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = 'u3'; location.hash = '#/events/e1'; render(); });
 await reference.waitForSelector('#edit-table'); await reference.locator('#edit-table').click(); await reference.waitForSelector('#add-question');
 await reference.locator('#add-question').click(); await reference.waitForSelector('#dialog-body [name=text]'); await reference.locator('#dialog-body [name=text]').fill('比較用'); await reference.locator('#modal-submit').click(); await reference.waitForFunction(() => !document.querySelector('#dialog').open);
 await reference.waitForSelector('#add-question ~ .question-definition');
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  await settle(reference, page);
  const a = await qStyle(reference), b = await qStyle(page);
  a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, i, JSON.stringify(x), JSON.stringify(b.style[i])); }); for (const k of ['shape', 'buttons']) if (a[k] !== b[k]) console.log('  差分', width, k, a[k], b[k]); if (a.widths.join() !== b.widths.join()) console.log('  差分', width, a.widths, b.widths);
  check(a.style.every(Boolean) && b.style.every(Boolean) && JSON.stringify(a.style) === JSON.stringify(b.style) && a.shape === b.shape && a.buttons === b.buttons /* 幅は、イベント管理のタブ（全幅）へ移したためmockと比べない */, `イベント設問の区画(${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `イベント設問の区画(${width}px)で横はみ出しなし`);
  await reference.locator('#add-question').click(); await reference.waitForSelector('#dialog-body [name=text]');
  await page.locator('#add-question').click(); await page.waitForSelector('#dialog-body [name=text]'); await page.waitForTimeout(450);
  await settle(reference, page);
  const c = await qModal(reference), d = await qModal(page);
  c.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(d.style[i])) console.log('  差分', width, 'modal', i, JSON.stringify(x), JSON.stringify(d.style[i])); }); for (const k of ['title', 'submit', 'captions', 'order']) if (c[k] !== d[k]) console.log('  差分', width, k, c[k], d[k]);
  check(c.style.every(Boolean) && JSON.stringify(c.style) === JSON.stringify(d.style) && c.title === d.title && c.submit === d.submit && c.captions === d.captions && c.order === d.order, `設問の追加モーダル(${width}px)の項目・字体・配色・寸法が固定mockと一致`);
  await reference.locator('#dialog-close').click(); await page.locator('#dialog-close').click(); await closed();
 }
 await page.setViewportSize({ width: 1280, height: 900 });
 await page.locator('#cancel-edit').click(); await reference.locator('#cancel-edit').click();
 // ================= 14. 回答一覧（管理者のみ。GET .../questions/answers）：手動取得・表示・失敗・形式検査・監査のデデュープ・非管理者 =================
 // 回答者は合成の他の利用者（synthetic-member・synthetic-watcher）。応答は読取の流量制限に配慮し、実サーバーへ送る取得は3回だけ（失敗・不正応答は固定応答の注入でサーバーへ送らない）。
 const ER = await mkEvent(NAME + 'R');
 const nameOf = id => get('SELECT DisplayName FROM AspNetUsers WHERE Id = ?', id)?.DisplayName;
 const memberName = nameOf('synthetic-member'), watcherName = nameOf('synthetic-watcher');
 check(!!memberName && !!watcherName, '（前提）合成の回答者（synthetic-member・synthetic-watcher）が合成DBにいる');
 const HTMLV = '<img src=x onerror=window.__answerPwned=1>', MULTI = 'ひとこと\n二行目';
 const seedR = await qApi(ER, (ed, b) => { b.questions = [nq(SECRET + 'RA', 'YesNo'), nq(SECRET + 'RB', 'Text', { public: true }), nq(SECRET + 'RC', 'Text', { disabled: true }), nq(SECRET + 'RD', 'Text')]; });
 check(seedR.status === 200 && seedR.body.questions.length === 4, '（前提）回答一覧の検査用の設問4件（YES/NO・自由記述・停止中・回答なし）を製品APIで作成');
 const QR = Object.fromEntries(seedR.body.questions.map(q => [q.text.slice(-1), q.id]));
 const putAnswer = (qid, user, value, at) => sql.prepare('INSERT OR REPLACE INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES (?,?,?,?)').run(qid, user, value, at);
 putAnswer(QR.A, 'synthetic-member', 'YES', '2031-01-01T00:00:02.000Z'); putAnswer(QR.A, 'synthetic-watcher', 'NO', '2031-01-01T00:00:01.000Z');
 putAnswer(QR.B, 'synthetic-member', HTMLV, '2031-01-01T00:00:03.000Z'); putAnswer(QR.B, ME, MULTI, '2031-01-01T00:00:02.000Z');
 putAnswer(QR.C, 'synthetic-watcher', '停止前の回答', '2031-01-01T00:00:01.000Z');
 const auditViews = () => rows("SELECT Id, ActorId, EntityId, Detail FROM Audits WHERE Action = 'EventAnswersViewed' AND EntityId = ?", ER);
 const ansGets = () => urls.filter(u => u.endsWith('/api/ui/events/' + ER + '/questions/answers')).length;
 const ansDone = () => page.waitForFunction(() => document.querySelector('#answers-status')?.textContent.includes('取得しました'));
 const ans = page.locator('#question-answer-list');
 asAssigned(ER); readLimits.splice(rl13); /* 13（と窓待ちの間）に前の節の窓消費でページの自動読取（appearance・概要・未読数）が受けた429は、この節の検査対象外。窓待ちの完了時点で既に記録済みの分も含める（負荷で窓待ちが不要だと、429が窓待ちより前に記録され残る） */ await readRoom(120); readLimits.splice(rl13); await enter(ER);
 check(ansGets() === 0 && (await ans.locator('#answers-status').textContent()).includes('最新を取得') && await ans.locator('#answers-fetch').isEnabled() && await ans.locator('[data-answer-question]').count() === 0 && !(await page.locator('#question-section').textContent()).includes(memberName) && auditViews().length === 0, '編集modeへ入っただけでは回答一覧を取得せず、回答者・回答を表示せず、監査も増えない');
 const draftOf = async () => ({ texts: (await texts()).join(','), toggle: await page.locator('#question-section .question-definition').first().locator('[data-question-toggle]').textContent(), dirty: await page.locator('#commit-edit').isEnabled() });
 await page.locator('#question-section .question-definition').first().locator('[data-question-toggle]').click(); // 下書きを変更（取得・失敗・再描画で消えないことの確認）
 const draft0 = await draftOf();
 check(draft0.dirty && draft0.toggle === '再開', '（前提）設問の下書き（使用停止）を変更した');
 await readRoom(10);
 await page.locator('#answers-fetch').click(); await ansDone();
 const ansText = await ans.textContent(), qTitles = (await ans.locator('[data-answer-question] strong').allTextContents()).join(',');
 check(ansGets() === 1 && qTitles === ['A', 'B', 'C', 'D'].map(x => SECRET + 'R' + x).join(','), '「最新を取得」で製品API（GET）を1回呼び、設問を表示順に表示する');
 check(ansText.includes('（4設問・5件）') && ansText.includes(memberName) && ansText.includes(watcherName) && ansText.includes('YES') && ansText.includes('NO') && ansText.includes('停止前の回答') && ansText.includes('（停止中）') && ansText.includes('回答はありません。') && ansText.includes('二行目'), '回答者の現在の表示名と回答（YES/NO・自由記述・停止中の設問・回答なしの設問）を表示する');
 check(ansText.includes(HTMLV) && await ans.locator('img').count() === 0 && await page.evaluate(() => window.__answerPwned === undefined), 'HTMLを含む回答は文字として表示し、実行しない');
 const secrets = rows('SELECT Id, Email, NormalizedEmail, SecurityStamp FROM AspNetUsers').flatMap(r => [r.Id, r.Email, r.NormalizedEmail, r.SecurityStamp]).filter(x => x && x.length >= 6);
 check(!secrets.some(x => ansText.includes(x)) && !(await page.locator('#question-section').innerHTML()).match(/@example|data-user|userId/i), '回答一覧にメール・内部ID・認証情報を表示しない');
 const draft1 = await draftOf();
 check(JSON.stringify(draft1) === JSON.stringify(draft0), '取得は設問の下書きに触れない（下書き・保存ボタンの状態が変わらない）');
 const views1 = auditViews();
 check(views1.length === 1 && views1[0].ActorId === ME && views1[0].Detail === '回答一覧の閲覧（4設問・5件）' && rows('SELECT Detail, Action FROM Audits').every(r => !String(r.Detail ?? '').includes(memberName) && !String(r.Detail ?? '').includes(HTMLV) && !String(r.Detail ?? '').includes(MULTI) && (r.Action !== 'EventAnswersViewed' || /^回答一覧の閲覧（\d+設問・\d+件）$/.test(r.Detail))), '取得は監査へ件数だけの固定要約で1行残し、名前・設問・回答は書かない');
 check(await page.evaluate(h => Object.keys(localStorage).every(k => k === 'sem.passkey-hint') && Object.keys(sessionStorage).every(k => k === 'sem-event-tabs-v1') && !JSON.stringify({ ...sessionStorage }).includes(h), HTMLV), '回答を端末ストレージへ保存しない');
 await readRoom(10);
 await Promise.all([page.waitForResponse(r => r.url().endsWith('/questions/answers')), page.locator('#answers-fetch').click()]); await ansDone();
 check(ansGets() === 2 && auditViews().length === 1, '10分以内の再取得は監査行を増やさない（連打しても1行）');
 // 設問の下書きの再描画（設問区画全体）で、取得済みの一覧と開閉は維持される
 await page.locator('#question-section .question-definition').first().locator('[data-question-toggle]').click();
 check(await ans.locator('[data-answer-question]').count() === 4 && await page.locator('#question-section .answer-list-section').isVisible() && (await draftOf()).toggle === '使用停止', '下書きの変更（区画の再描画）で取得済みの一覧は維持される');
 // 失敗：区画内の失敗表示と再試行だけ。直前の回答は消し、下書きには触れない。
 await page.locator('#question-section .question-definition').first().locator('[data-question-toggle]').click();
 const draft2 = await draftOf();
 await page.route('**/api/ui/events/*/questions/answers', route => route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"x"}' }));
 await page.locator('#answers-fetch').click(); await page.waitForSelector('#answers-retry');
 check((await ans.locator('#answers-status').getAttribute('role')) === 'alert' && (await ans.locator('#answers-status').textContent()).includes('読み込めませんでした') && await ans.locator('[data-answer-question]').count() === 0 && !(await ans.textContent()).includes(memberName) && JSON.stringify(await draftOf()) === JSON.stringify(draft2), '取得失敗は区画内の失敗表示と再試行だけ（直前の回答は消し、設問の下書きは保持する）');
 const badBodies = [
  { questions: [], truncated: false, email: 'x@example.invalid' },
  { questions: [{ text: SECRET, type: 'YesNo', disabled: false, truncated: false, answers: [{ displayName: 'x', value: 'MAYBE', at: null, userId: 'u' }] }], truncated: false },
  { questions: [{ text: SECRET, type: 'Text', disabled: false, truncated: false, answers: [{ displayName: 'x', value: 'v', at: null, userId: 'u', email: 'x@example.invalid' }] }], truncated: false },
  { questions: [{ text: SECRET, type: 'Text', disabled: false, truncated: false, answers: [{ displayName: 'x', value: 'v', at: 'yesterday', userId: 'u' }] }], truncated: false }
 ];
 let allRejected = true;
 for (const body of badBodies) {
  await page.unroute('**/api/ui/events/*/questions/answers'); await page.route('**/api/ui/events/*/questions/answers', route => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) }));
  await page.locator('#answers-retry').click(); await page.waitForFunction(() => document.querySelector('#answers-status')?.textContent.includes('形式が正しくない'));
  allRejected = allRejected && await ans.locator('[data-answer-question]').count() === 0 && await ans.locator('#answers-retry').count() === 1;
 }
 check(allRejected && JSON.stringify(await draftOf()) === JSON.stringify(draft2), '形式の正しくない応答（余分なキー・YES/NO以外・内部IDのキー・不正な日時）は全体を失敗として何も表示しない');
 await page.unroute('**/api/ui/events/*/questions/answers');
 await readRoom(10);
 await page.locator('#answers-retry').click(); await ansDone();
 check(await ans.locator('[data-answer-question]').count() === 4 && (await ans.locator('#answers-status').textContent()).includes('取得しました'), '失敗のあとも「再試行」で取得し直せる');
 check(auditViews().length === 1, '失敗・再試行でも監査は10分以内の1行のまま（失敗した取得は監査を書かない）');
 // 編集modeを離れると回答を破棄する（下書きを元へ戻してからキャンセル）
 await page.locator('#question-section .question-definition').first().locator('[data-question-toggle]').click();
 await page.locator('#cancel-edit').click();
 check(await page.locator('#question-section').count() === 0 && await page.locator('#question-answer-list').count() === 0 && !(await page.locator('body').textContent()).includes('__answerPwned'), '編集modeを離れると回答一覧の区画ごと回答を破棄する');
 // 参加者表：管理者が名前を押すと、イベント設問への回答（非公開を含む）を開く（回答一覧APIを使う。サーバーは管理者以外へ返さない）。名簿は応答に1人足して使う
 const rosterId = rows('SELECT Id FROM AspNetUsers WHERE DisplayName = ?', memberName)[0].Id;
 await page.route('**/api/ui/events/' + ER, async r => { const res = await r.fetch(); const j = await res.json(); j.participants = [...j.participants, { id: rosterId, displayName: memberName, spectator: true, songs: [] }]; await r.fulfill({ response: res, json: j }); });
 await page.reload(); await page.waitForSelector('[data-event-tab=roster]'); await page.locator('[data-event-tab=roster]').click(); const ansBeforeRoster = ansGets(); await page.locator('#roster-content [data-roster-person]').first().click(); await page.waitForSelector('#roster-content .roster-answers dl');
 check(await page.locator('#roster-content .roster-answers dl dt').count() >= 1 && ansGets() === ansBeforeRoster + 1 && auditViews().length === 1, '管理者が参加者表の名前を押すと、イベント設問への回答を開く（回答一覧APIを1回。10分内なので監査行は増えない）');
 await page.unroute('**/api/ui/events/' + ER);
 // 非管理者（担当を外された利用者）：APIは404で何も返さず、画面にも区画が出ない。
 sql.prepare('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?').run(ER, ME); sql.prepare('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?').run(ME);
 await readRoom(10);
 const denied = await context.request.get(base + '/api/ui/events/' + ER + '/questions/answers');
 const deniedText = await denied.text();
 check(denied.status() === 404 && !deniedText.includes(memberName) && !deniedText.includes(SECRET) && auditViews().length === 1, '担当でも全体管理者でもない利用者は404（回答を返さず、監査も増えない）');
 await page.goto(base + '/#/events/' + ER); await page.reload(); await page.waitForLoadState('networkidle');
 check(await page.locator('#edit-event').count() === 0 && await page.locator('#question-section').count() === 0 && await page.locator('#answers-fetch').count() === 0, '管理者でない利用者の画面には設問区画も回答一覧も出ない');
 asGlobal();
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/events/managed/questions/answers')).status()), 'demoに回答一覧APIは存在しない');
 check([404, 405].includes((await context.request.get(demoBase + '/api/ui/events/managed/questions/editor')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/events/managed/questions', { data: {} })).status()), 'demoにイベント設問の編集用取得・保存APIは存在しない');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429・例外は0（意図した注入の429を除く）');
 console.log('  （窓待ち合計 ' + Math.round(waited / 1000) + '秒・設問保存要求 ' + stamps.length + '・書込み要求 ' + ipStamps.length + '）');
};

// 失敗時は呼び出し位置（スタック）を出す。入力値は合成データだけ。
module.exports = async args => { try { await run(args); } catch (e) { console.log(String(e.stack).split('\n').slice(0, 6).join('\n')); throw e; } };
