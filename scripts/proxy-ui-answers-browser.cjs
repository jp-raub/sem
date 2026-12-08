'use strict';
// 代理登録UIの第3段（PR⑧：選んだ対象者の「回答を変更」→下書き→確認（変更前→後の差分）→理由→送信）の実ブラウザー検査。SEM_FOCUSED_PROXY_UI_ANSWERS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作し、回答の更新（POST /proxy/answers）は実サーバー・合成DBへ本当に送って結果（回答・UpdatedAt・通知・監査）を確かめる。
// 実サーバー：差分つきの更新・expectedAt の付与・他者の先行更新による409 answerChanged（最新の取得し直し→差分の再確認→再送）・結果不明の再送（反映済み＝冪等）。changed=0・一部だけの変更・形式違いの200・各エラーは page.route で応答を差し替える。
// 実メール・実SMTP・実機・公開環境・人の受入はここでは確認しない（通知は合成DBのoutbox行の有無だけ）。確認できること／できないことは docs/ui/PROXY-UI-ANSWERS-CONNECTION.ja.md に記す。
const crypto = require('node:crypto');
const NAME = '合成代理回答センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="proxy"]', PANE = '[data-ops-pane="proxy"]';
const SENT = '合成回答自由記述センチネル';
const XSS = '<img src=x onerror="window.__pxXss=1">';
const REASON = '合成の代理回答理由センチネル<b>x</b>';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

async function body({ page, context, base, check, database, errors, readLimits }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('代理登録UI（回答の更新）: 下書き・差分の確認・理由・expectedAt・answerChanged の再確認・結果不明の再送・各エラー・対象者切替の破棄確認（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const logs = []; page.on('console', m => logs.push(m.text()));
 await page.addInitScript(() => { window.__pxXss = 0; });
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 応答の差し替え。キューの先頭から1回ずつ消費し、空なら実サーバーへ通す ----
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 const handler = plan => async route => {
  const a = plan.shift();
  if (a === 'abort') return route.abort('failed');
  if (typeof a === 'function') return a(route);
  if (a && a !== 'pass') return answer(route, a);
  return route.fallback();
 };
 const searchPlan = [], subjectPlan = [], ansPlan = [];
 await page.route('**/api/ui/events/*/proxy/subjects/search', handler(searchPlan));
 await page.route(u => /\/proxy\/subject$/.test(u.pathname), handler(subjectPlan));
 await page.route('**/api/ui/events/*/proxy/answers', handler(ansPlan));
 const wr = { ans: [], subj: [], other: 0 };
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base || r.method() !== 'POST') return;
  if (/\/proxy\/answers$/.test(u.pathname)) wr.ans.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/proxy\/subject$/.test(u.pathname)) wr.subj.push(Date.now());
  else if (/\/proxy\/(registrations)$|\/releases$/.test(u.pathname)) wr.other++;
 });

 // ---- 合成データ ----
 const mkEvent = async title => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [{ key: 'k0', kind: 'Song', title: 'A', artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] }], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const qe = await apiGet('/api/ui/events/' + E + '/questions/editor');
  const qs = [{ text: '参加できますか', type: 'YesNo', required: true }, { text: '見学を希望しますか', type: 'YesNo', required: false }, { text: '一言', type: 'Text', required: false }];
  const q = await apiPost('/api/ui/events/' + E + '/questions', { operationId: crypto.randomUUID(), expectedVersion: qe.questionVersion, questions: qs.map(x => ({ id: null, text: x.text, type: x.type, required: x.required, disabled: false, public: true, publicText: false })), deleted: [] });
  if (q.status() !== 200) throw Error('設問の用意に失敗 ' + q.status());
  const Q = Object.fromEntries((await q.json()).questions.map(x => [x.text, x.id]));
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return { E, Q };
 };
 const me = get('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const addUser = (id, name) => { const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID() }; const keys = Object.keys(row); sql.prepare('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')').run(...Object.values(row)); };
 const putAnswer = (qid, user, value, at) => sql.prepare('INSERT OR REPLACE INTO EventQuestionAnswers (QuestionId, UserId, Value, UpdatedAt) VALUES (?,?,?,?)').run(qid, user, value, at);
 const dbAnswer = (qid, user) => get('SELECT Value, UpdatedAt FROM EventQuestionAnswers WHERE QuestionId = ? AND UserId = ?', qid, user);
 const countOf = (q, ...a) => get(q, ...a).c;
 const auditN = () => countOf("SELECT COUNT(*) AS c FROM Audits WHERE Action = 'EventAnswersUpdatedByProxy'");
 const notifyN = () => countOf("SELECT COUNT(*) AS c FROM BusinessNotifications WHERE Kind = 'Answers'");
 const opN = () => countOf("SELECT COUNT(*) AS c FROM RegistrationOperations WHERE Kind = 'Answers' AND Id LIKE 'pra:%'");

 // ---- 画面操作 ----
 const open = async E => { await rbudget(); if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300); };
 const text = sel => page.locator(sel).first().evaluate(e => e.textContent.replace(/\s+/g, ' ').trim());
 const search = async q => { await page.locator('#proxy-query').fill(q); await page.locator('#proxy-search').click(); };
 const settled = () => page.waitForFunction(() => { const b = document.querySelector('#proxy-search'); return b && b.textContent === '検索' && !document.querySelector('#proxy-subject-status'); });
 const sbudget = async () => { for (;;) { const t = Date.now(); if (wr.subj.filter(x => t - x < 61000).length < 20) return; await sleep(1500); } };
 const selectU = async id => { await sbudget(); await page.locator('[data-proxy-user="' + id + '"]').click(); await page.waitForFunction(() => document.querySelector('#proxy-subject-name') && !document.querySelector('#proxy-subject-status')); };
 const toastText = () => page.locator('#toast').evaluate(e => e.style.display === 'none' ? '' : e.textContent).catch(() => '');
 const dialogOpen = () => page.locator('#dialog[open][data-proxy-edit="answers"]').count();
 const idle = () => page.waitForFunction(() => { const s = document.querySelector('#modal-submit'); return s && !s.disabled && document.querySelector('#modal-form')?.getAttribute('aria-busy') !== 'true'; });
 const err = () => text('#modal-error');
 const fs = t => page.locator('#proxy-answers-form fieldset', { hasText: t });
 const setYes = async (t, v) => { await fs(t).locator('input[type=radio][value="' + v + '"]').check(); };
 const setText = async (t, v) => { await fs(t).locator('textarea').fill(v); };
 const startDraft = async () => { await page.locator('#proxy-answers-edit').click(); await page.waitForSelector('#proxy-answers-form'); };
 const review = async () => { await page.locator('#proxy-answers-review').click(); };
 const reviewOpen = async () => { await review(); await page.waitForSelector('#dialog[open][data-proxy-edit="answers"]'); };
 const send = async reason => { if (reason !== undefined) await page.locator('#proxy-reason').fill(reason); await page.locator('#modal-submit').click(); };
 const closeDialog = async () => { if (await page.locator('#cancel').isVisible()) await page.locator('#cancel').click(); else await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const dropDraft = async () => { if (await page.locator('#proxy-answers-discard').count()) await page.locator('#proxy-answers-discard').click(); await page.waitForFunction(() => !document.querySelector('#proxy-answers-form')); };
 const echoAns = changed => route => { const q = route.request().postDataJSON(); return answer(route, { status: 200, body: { operationId: q.operationId, subjectId: q.subjectId, status: 'updated', changed } }); };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const { E, Q } = await mkEvent(NAME);
 addUser('px-aaaa', '代理テスト山田'); addUser('px-bbbb', '代理テスト佐藤'); addUser('px-cccc', '代理テスト鈴木');
 const detail = await apiGet('/api/ui/events/' + E);
 run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = ?', 'px-aaaa', detail.phaseId, detail.slots[0].id);
 run('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, 'px-bbbb', '2031-01-01T00:00:00.000Z', 'px-bbbb');
 const T0 = '2031-01-01T00:00:00.0000000Z';
 putAnswer(Q['参加できますか'], 'px-aaaa', 'YES', T0); putAnswer(Q['一言'], 'px-aaaa', '元の一言', T0);
 await open(E); await page.locator(TAB).click(); await page.waitForSelector(PANE + ':not([hidden])');
 await search('代理テスト'); await settled();
 lap('準備');

 // ---- 1 入口：対象者を選ぶまで無い／未参加は無効／参加者は使える ----
 check(await page.locator('#proxy-answers-edit, #proxy-answers-form').count() === 0, '対象者を選ぶまで「回答を変更」は出ない');
 await selectU('px-cccc');
 check(await page.locator('#proxy-answers-edit').isDisabled() && /参加登録のない参加者の回答は更新できません/.test(await text('#proxy-answers-note')), '未参加の対象者は「回答を変更」が無効で、理由を示す');
 await selectU('px-aaaa');
 check(await page.locator('#proxy-answers-edit').isEnabled() && (await page.locator('#proxy-questions li').count()) === 3 && /回答を変更/.test(await text('#proxy-answers-edit')), '登録のある対象者は「回答を変更」が使え、現状の設問3件を表示する');
 check(/設問への回答の更新ができます/.test(await text('#proxy-intro')), '導入文は回答の更新ができることを示す');

 // ---- 2 下書き：入力欄・変更なし・必須の消去は確認へ進めない ----
 await startDraft();
 check(await page.locator('#proxy-answers-form fieldset').count() === 3 && await fs('参加できますか').locator('input[value="YES"]').isChecked() && await fs('見学を希望しますか').locator('input[value=""]').isChecked() && await fs('一言').locator('textarea').inputValue() === '元の一言', '下書きは現状の値で始まる（YES/NOは未回答・YES・NO、自由記述は欄）');
 check(await page.locator('#proxy-register').isDisabled() && await page.locator('[data-proxy-release]').isDisabled(), '下書き中は代理登録・削除を無効にする');
 wr.ans.length = 0;
 await review();
 check(await dialogOpen() === 0 && /変更がありません/.test(await text('#proxy-answers-error')) && wr.ans.length === 0, '変更がなければ確認へ進まず、送らない');
 await setYes('参加できますか', '');
 await review();
 check(await dialogOpen() === 0 && /必須の設問は空にできません：参加できますか/.test(await text('#proxy-answers-error')), '必須の設問を未回答にすると確認へ進めない');
 await setYes('参加できますか', 'YES');
 await setText('一言', '   元の一言   ');
 await review();
 check(await dialogOpen() === 0 && /変更がありません/.test(await text('#proxy-answers-error')), '前後の空白だけの違いは変更に数えない');
 await setText('一言', 'x'.repeat(2001));
 check(await fs('一言').locator('textarea').evaluate(t => t.value.length) === 2000, '自由記述の入力欄は2000文字までしか入力できない');
 await fs('一言').locator('textarea').evaluate(t => { t.value = 'x'.repeat(2001); t.dispatchEvent(new Event('input', { bubbles: true })); });
 await review();
 check(await dialogOpen() === 0 && /2000文字以内で入力してください：一言/.test(await text('#proxy-answers-error')), '2000文字を超える自由記述（入力欄を迂回した値）は確認へ進めない');

 // ---- 3 確認：差分・通知の明示・理由（実サーバー） ----
 const long = SENT + XSS + 'あ'.repeat(150);
 await setYes('参加できますか', 'NO'); await setYes('見学を希望しますか', 'YES'); await setText('一言', long);
 await reviewOpen();
 const note = await text('#proxy-notify-note');
 check(/代理テスト山田 さんの回答を、次のとおり更新します/.test(note) && /本人へメールとイベント画面で通知されます（省略できません）/.test(note) && /理由・回答の内容は本人への通知に含まれません/.test(note) && await page.locator('#dialog-body [name*="otify" i], #dialog-body [name*="mail" i], #dialog-body input[type=checkbox]').count() === 0, '確認に「本人へ通知される（省略できない）」「理由・回答の内容は通知に含まれない」を明示し、通知を切る選択肢は置かない');
 const diff = await page.locator('#proxy-ans-diff li').evaluateAll(ls => ls.map(l => l.textContent.replace(/\s+/g, ' ').trim()));
 check(diff.length === 3 && /参加できますか\s?変更前：YES → 変更後：NO/.test(diff[0]) && /見学を希望しますか\s?変更前：未回答 → 変更後：YES/.test(diff[1]) && diff[2].startsWith('一言変更前：元の一言 → 変更後：' + SENT) && /長いため先頭のみ表示/.test(diff[2]) && !diff[2].includes('あ'.repeat(120)), '変更した3設問だけを「変更前→変更後」で並べる（自由記述は先頭100文字まで）');
 check(await page.evaluate(() => window.__pxXss) === 0 && await page.locator('#dialog-body img').count() === 0, '回答の内容はtextContentだけで表示する（HTMLとして解釈しない）');
 wr.ans.length = 0;
 await page.locator('#modal-submit').click();
 check(wr.ans.length === 0 && await err() === '理由を入力してください。' && await dialogOpen() === 1, '理由が空なら送らない');
 await page.locator('#proxy-reason').fill('x'.repeat(501)); await page.locator('#modal-submit').click();
 check(wr.ans.length === 0 && /500文字以内/.test(await err()), '501文字の理由は送らない');
 // キャンセルで下書きへ戻る（下書きは保たれる）
 await closeDialog();
 check(await dialogOpen() === 0 && await page.locator('#proxy-answers-form').count() === 1 && await fs('一言').locator('textarea').inputValue() === long, 'キャンセルすると下書きに戻り、入力は保たれる');
 await reviewOpen();
 const before = { audit: auditN(), notify: notifyN(), op: opN() };
 wr.ans.length = 0;
 await page.locator('#proxy-reason').fill(REASON);
 await page.locator('#modal-submit').dblclick({ delay: 20 });
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 check(wr.ans.length === 1, '二重クリックでも要求は1回');
 const b1 = JSON.parse(wr.ans[0].body), qid = Q['参加できますか'];
 check(Object.keys(b1).sort().join(',') === 'answers,operationId,phaseId,reason,subjectId' && GUID.test(b1.operationId) && b1.subjectId === 'px-aaaa' && b1.reason === REASON && !wr.ans[0].url.includes('px-aaaa'), '回答更新の要求は5項目だけ（通知を省く項目なし）。対象者はPOST本文だけ');
 check(Object.keys(b1.answers).length === 3 && Object.values(b1.answers).every(a => Object.keys(a).sort().join(',') === 'expectedAt,value') && b1.answers[qid].value === 'NO' && b1.answers[qid].expectedAt === T0 && b1.answers[Q['見学を希望しますか']].value === 'YES' && b1.answers[Q['見学を希望しますか']].expectedAt === '' && b1.answers[Q['一言']].value === long && b1.answers[Q['一言']].expectedAt === T0, '送るのは変更した設問だけで、各設問に現状読取の updatedAt を expectedAt として付ける（行が無い設問は空文字）');
 check(dbAnswer(qid, 'px-aaaa').Value === 'NO' && dbAnswer(Q['見学を希望しますか'], 'px-aaaa').Value === 'YES' && dbAnswer(Q['一言'], 'px-aaaa').Value === long && auditN() === before.audit + 1 && notifyN() === before.notify + 1 && opN() === before.op + 1, '実サーバーで3設問が更新され、本人宛の通知は1通・監査は1件・操作記録は1件');
 const toast1 = await toastText(); await page.waitForSelector('#proxy-questions');
 check(/回答を更新しました。本人へ通知されます/.test(toast1) && !toast1.includes(SENT) && await page.locator('#proxy-answers-form').count() === 0, '成功は応答を確認してから表示し（toastに回答の内容を含めない）、下書きを閉じて現状を取り直す');
 const left = await page.evaluate(([s, r]) => ({ dialog: document.querySelector('#dialog').textContent.includes(s) || document.querySelector('#dialog').textContent.includes(r), ls: JSON.stringify({ ...localStorage, ...sessionStorage }).includes(s) || JSON.stringify({ ...localStorage, ...sessionStorage }).includes(r), attrs: [...document.querySelectorAll('*')].some(e => [...e.attributes].some(a => a.value.includes(s) || a.value.includes(r))) }), [SENT, REASON]);
 check(!left.dialog && !left.ls && !left.attrs && !logs.some(l => l.includes('センチネル')), '送信後、確認ダイアログ・端末ストレージ・DOM属性・consoleに回答の内容と理由を残さない');
 check(await page.evaluate(() => window.__pxXss) === 0, 'XSSは起きない');
 lap('更新（実）');

 // ---- 4 他者の先行更新：409 answerChanged → 最新を取得し直し → 差分を再確認（実サーバー） ----
 await startDraft(); await setYes('見学を希望しますか', 'NO'); await setText('一言', '私の一言');
 await reviewOpen();
 // 画面が見ていない間に別の管理者が「一言」を更新した
 const T1 = '2031-02-02T00:00:00.0000000Z';
 putAnswer(Q['一言'], 'px-aaaa', '先に更新された一言', T1);
 const b2 = { audit: auditN(), notify: notifyN(), subj: wr.subj.length };
 wr.ans.length = 0;
 await sbudget(); await send(REASON); await page.waitForFunction(() => /他の人が先に回答を更新していました/.test(document.querySelector('#modal-error').textContent)); await idle();
 check(wr.ans.length === 1 && dbAnswer(Q['一言'], 'px-aaaa').Value === '先に更新された一言' && dbAnswer(Q['見学を希望しますか'], 'px-aaaa').Value === 'YES' && auditN() === b2.audit && notifyN() === b2.notify, '先に更新された設問があると409で何も保存しない（合っている設問も含めて。通知・監査も増えない）');
 check(wr.subj.length === b2.subj + 1 && await dialogOpen() === 1, '最新を取得し直し、確認ダイアログは開いたまま');
 const diff2 = await page.locator('#proxy-ans-diff li').evaluateAll(ls => ls.map(l => ({ t: l.textContent.replace(/\s+/g, ' ').trim(), c: l.dataset.conflict })));
 check(diff2.length === 2 && /見学を希望しますか\s?変更前：YES → 変更後：NO/.test(diff2[0].t) && diff2[0].c === 'false' && /一言\s?変更前：先に更新された一言 → 変更後：私の一言/.test(diff2[1].t) && diff2[1].c === 'true' && /他の人が先に更新していました/.test(diff2[1].t), '最新の値との差分を再確認させ、先に更新された設問を示す（黙って上書きしない）');
 check(await page.locator('#proxy-reason').inputValue() === REASON && await page.locator('#modal-submit').textContent() === '更新する' && await page.locator('#modal-submit').isEnabled(), '理由は保たれ、もう一度「更新する」を押せる');
 await send();
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 const b3 = JSON.parse(wr.ans[1].body);
 check(wr.ans.length === 2 && b3.operationId !== JSON.parse(wr.ans[0].body).operationId && b3.answers[Q['一言']].expectedAt === T1 && b3.answers[Q['一言']].value === '私の一言' && dbAnswer(Q['一言'], 'px-aaaa').Value === '私の一言' && dbAnswer(Q['見学を希望しますか'], 'px-aaaa').Value === 'NO' && auditN() === b2.audit + 1 && notifyN() === b2.notify + 1, '再確認後の送信は新しい操作番号・最新の expectedAt で成功し、実サーバーに反映される（通知1通）');
 lap('answerChanged（実）');

 // ---- 5 結果不明の再送：サーバーは反映済み → 同じ操作番号・同じ内容で再送 → 二重にならない（実サーバー） ----
 await startDraft(); await setText('一言', '再送の一言');
 await reviewOpen(); await page.locator('#proxy-reason').fill(REASON);
 const b5 = { audit: auditN(), notify: notifyN() };
 ansPlan.push(async route => { await route.fetch(); await route.abort('failed'); });
 wr.ans.length = 0;
 await send(); await page.waitForFunction(() => /実行されたかどうかを確認できません/.test(document.querySelector('#modal-error').textContent)); await idle();
 check(dbAnswer(Q['一言'], 'px-aaaa').Value === '再送の一言' && await page.locator('#proxy-reason').isDisabled() && await page.locator('#modal-submit').textContent() === '結果を確認して再送する' && await dialogOpen() === 1 && await page.locator('#proxy-ans-diff').count() === 1, '通信失敗（サーバーは反映済み）：入力を固定し、「結果を確認して再送する」だけを許す');
 await page.locator('#modal-submit').click();
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 check(wr.ans.length === 2 && wr.ans[0].body === wr.ans[1].body && auditN() === b5.audit + 1 && notifyN() === b5.notify + 1 && /回答を更新しました/.test(await toastText()), '再送は同じ操作番号・同じ内容で、反映は1回だけ（通知1通・監査1件）');
 lap('結果不明の再送（実）');

 // ---- 6 応答の差し替え：changed=0・一部だけ・各エラー ----
 const injected = async (label, plan, expect, opt = {}) => {
  await page.waitForFunction(() => document.querySelector('#toast').style.display === 'none', null, { timeout: 8000 }); // 前の成功のtoastが消えてから
  await sbudget(); if (!(await page.locator('#proxy-answers-form').count())) await startDraft();
  await setText('一言', '差し替え検査' + label);
  await reviewOpen(); await page.locator('#proxy-reason').fill(REASON);
  ansPlan.push(plan); wr.ans.length = 0;
  await send();  await page.waitForFunction(re => { const d = document.querySelector('#dialog'); return !d.open || new RegExp(re).test(d.textContent); }, expect.source);
  return opt;
 };
 const reopen = async () => { if (await dialogOpen()) await closeDialog(); };
 // changed=0 → 変更なし（成功に見せない）
 await injected('zero', echoAns(0), /変更はありません/);
 check(await text('#proxy-result-title') === '変更はありません（すでに同じ内容でした）' && /送られていません/.test(await text('#proxy-result-note')) && !/回答を更新しました/.test(await toastText()), 'changed=0：「変更はありません」と示し、成功のtoastは出さない');
 await closeDialog(); await page.waitForFunction(() => !document.querySelector('#proxy-answers-form') && document.querySelector('#proxy-questions'));
 // 一部だけ変更
 await startDraft(); await setYes('見学を希望しますか', 'YES'); await setText('一言', '一部のみ');
 await reviewOpen(); await page.locator('#proxy-reason').fill(REASON); ansPlan.push(echoAns(1)); await send();
 await page.waitForSelector('#proxy-result-title');
 check(/1件の設問を更新しました（残り1件はすでに同じ内容でした）/.test(await text('#proxy-result-title')) && /更新した分は本人へ通知されます/.test(await text('#proxy-result-note')), '一部だけ変更：件数を示し、全件成功のtoastは出さない');
 await closeDialog(); await page.waitForFunction(() => document.querySelector('#proxy-questions'));
 // 形式違いの200・各エラー
 const stopCases = [
  ['extra', { status: 200, body: { operationId: 'x', subjectId: 'px-aaaa', status: 'updated', changed: 1, extra: 1 } }, /実行されたかどうかを確認できません/, true],
  ['wrongop', { status: 200, body: { operationId: 'other', subjectId: 'px-aaaa', status: 'updated', changed: 1 } }, /実行されたかどうかを確認できません/, true],
  ['toomany', route => { const q = route.request().postDataJSON(); return answer(route, { status: 200, body: { operationId: q.operationId, subjectId: q.subjectId, status: 'updated', changed: 5 } }); }, /実行されたかどうかを確認できません/, true],
  ['500', { status: 500, body: { error: 'x' } }, /サーバーでエラーが発生しました。更新が実行されたかどうかを確認できません/, true],
  ['unk409', { status: 409, body: { code: 'unknown' } }, /実行されたかどうかを確認できません/, true],
 ];
 for (const [label, plan, re, unknown] of stopCases) {
  await injected(label, plan, re);
  check(/更新が実行されたかどうかを確認できません/.test(await err()) && await page.locator('#modal-submit').textContent() === '結果を確認して再送する' && await page.locator('#proxy-reason').isDisabled() && !/回答を更新しました/.test(await toastText()), '結果不明（' + label + '）：成功に見せず、入力を固定して同じ操作番号での再送だけを許す');
  await closeDialog(); await dropDraft();
 }
 const fixCases = [
  ['403', { status: 403, body: { error: 'x' } }, /権限を確認できませんでした/],
  ['429', { status: 429, body: { error: 'x' } }, /時間をおいてお試しください/],
  ['400reason', { status: 400, body: { code: 'reason' } }, /理由を1〜500文字で入力してください/],
  ['400answers', { status: 400, body: { code: 'answers' } }, /回答の内容を受け付けられませんでした/],
  ['400other', { status: 400, body: { code: 'body' } }, /入力を受け付けられませんでした/],
 ];
 for (const [label, plan, re] of fixCases) {
  await injected(label, plan, re);
  check(re.test(await err()) && /更新は実行していません/.test(await err()) && await dialogOpen() === 1 && await page.locator('#proxy-reason').isEnabled() && await page.locator('#modal-submit').textContent() === '更新する', 'エラー（' + label + '）：固定文で「更新は実行していません」と示し、直して再送できる');
  await closeDialog(); await dropDraft();
 }
 forget(/proxy|releases/);
 const staleCases = [
  ['notifyUnavailable', { status: 409, body: { code: 'notifyUnavailable' } }, /本人へ通知できないため、変更しませんでした/, false],
  ['notParticipant', { status: 409, body: { code: 'notParticipant' } }, /参加登録のない参加者の回答は更新できません/, true],
  ['phaseChanged', { status: 409, body: { code: 'phaseChanged', currentPhaseId: 'z' } }, /受付中のフェーズが変わりました/, true],
  ['phaseClosed', { status: 409, body: { code: 'phaseClosed' } }, /現在は代理登録を受け付けていません/, true],
  ['422', { status: 422, body: { error: 'x' } }, /判定できませんでした/, false],
 ];
 for (const [label, plan, re, refresh] of staleCases) {
  await injected(label, plan, re);
  check(re.test(await err()) && /更新は実行していません/.test(await err()) && await page.locator('#modal-submit').textContent() === '閉じる' && await page.locator('#proxy-reason').count() === 0, 'エラー（' + label + '）：固定文で示し、閉じるだけにする');
  await sbudget(); await closeDialog();
  await page.waitForFunction(() => document.querySelector('#proxy-questions') || document.querySelector('#proxy-answers-form'));
  await page.waitForFunction(() => !document.querySelector('#proxy-subject-status'));
  await dropDraft().catch(() => {});
  if (!(await page.locator('#proxy-questions').count())) await page.waitForSelector('#proxy-questions');
 }
 // answerChanged のあとの取得し直しに失敗：成功に見せず、下書きは破棄する
 await sbudget(); await startDraft(); await setText('一言', '取得失敗検査');
 await reviewOpen(); await page.locator('#proxy-reason').fill(REASON);
 ansPlan.push({ status: 409, body: { code: 'answerChanged', questionIds: [Q['一言']] } }); subjectPlan.push({ status: 500, body: { error: 'x' } });
 await send(); await page.waitForFunction(() => /最新の回答を取得できませんでした/.test(document.querySelector('#modal-error').textContent));
 check(/更新は実行していません/.test(await err()) && await page.locator('#modal-submit').textContent() === '閉じる', 'answerChanged のあとに最新を取得できなければ、更新していないと示して閉じるだけにする');
 await sbudget(); await closeDialog(); await page.waitForFunction(() => document.querySelector('#proxy-questions') && !document.querySelector('#proxy-subject-status'));
 forget(/proxy|releases/);
 lap('差し替え');

 // ---- 7 対象者の切替・再取得：下書きの破棄の確認 ----
 await sbudget(); await startDraft();
 let sc = wr.subj.length;
 await page.locator('#proxy-subject-reload').click();
 await page.waitForFunction(() => document.querySelector('#proxy-questions') && !document.querySelector('#proxy-subject-status'));
 check(await page.locator('#proxy-discard').count() === 0 && await page.locator('#proxy-answers-form').count() === 0 && wr.subj.length === sc + 1, '変更のない下書きは、確認なしで再取得・切替できる');
 sc = wr.subj.length;
 await startDraft(); await setText('一言', '切替前の下書き');
 await page.locator('[data-proxy-user="px-bbbb"]').click();
 check(await page.locator('#proxy-discard').count() === 1 && /回答の下書きがあります/.test(await text('#proxy-discard')) && await page.locator('#proxy-answers-form').count() === 1 && wr.subj.length === sc, '下書きがあるまま別の対象者を選ぶと、破棄の確認を出し、読み取りも切替もしない');
 await page.locator('#proxy-discard-no').click();
 check(await page.locator('#proxy-discard').count() === 0 && await fs('一言').locator('textarea').inputValue() === '切替前の下書き' && await text('#proxy-subject-name') === '代理テスト山田 さんの現在の状況', '「このまま続ける」で下書きと対象者を保つ');
 await page.locator('#proxy-subject-reload').click();
 check(await page.locator('#proxy-discard').count() === 1 && wr.subj.length === sc, '「最新を取得」も、下書きがあれば破棄の確認を挟む');
 await page.locator('#proxy-discard-no').click();
 await sbudget(); await page.locator('[data-proxy-user="px-bbbb"]').click(); await page.locator('#proxy-discard-yes').click();
 await page.waitForFunction(() => /代理テスト佐藤/.test(document.querySelector('#proxy-subject-name')?.textContent || '') && !document.querySelector('#proxy-subject-status'));
 check(await page.locator('#proxy-answers-form, #proxy-discard').count() === 0 && await page.locator('#proxy-answers-edit').isEnabled(), '「破棄して切り替える」で下書きを捨て、別の対象者の現状へ切り替わる（観覧のみの対象者も回答を変更できる）');
 check(!(await page.evaluate(s => document.body.innerText.includes(s) && document.querySelector('#proxy-answers-form') !== null, '切替前の下書き')), '破棄した下書きは画面に残らない');

 // ---- 8 レイアウト・副作用なし ----
 await selectU('px-aaaa'); await startDraft(); await setText('一言', 'レイアウト検査' + 'あ'.repeat(120)); await setYes('参加できますか', 'YES');
 for (const w of [320, 390, 1440]) {
  await page.setViewportSize({ width: w, height: 800 });
  for (const mode of ['light', 'dark']) {
   await page.emulateMedia({ colorScheme: mode });
   const f = await page.evaluate(() => { const p = document.querySelector('#proxy-answers-form').getBoundingClientRect(); return { overflow: document.documentElement.scrollWidth > innerWidth + 1, bad: [...document.querySelectorAll('#proxy-answers-form *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).length, w: p.width }; });
   check(!f.overflow && f.bad === 0, '幅' + w + '・' + mode + '：下書きの入力欄が横にはみ出さない');
   await reviewOpen();
   const m = await page.evaluate(() => { const d = document.querySelector('#dialog'), r = d.getBoundingClientRect(); return { overflow: document.documentElement.scrollWidth > innerWidth + 1, inside: r.left >= -1 && r.right <= innerWidth + 1, bad: [...d.querySelectorAll('*')].filter(e => e.getBoundingClientRect().right > r.right + 1).length }; });
   check(!m.overflow && m.inside && m.bad === 0, '幅' + w + '・' + mode + '：確認ダイアログが横にはみ出さない');
   await closeDialog();
  }
 }
 await page.setViewportSize({ width: 1280, height: 800 });
 await dropDraft();
 check(wr.other === 0, '回答の更新では登録・削除のAPIを呼ばない');
 check(errors.length === 0, 'ページ例外なし');
 check(!logs.some(l => /px-aaaa|px-bbbb|px-cccc|example\.invalid|センチネル/.test(l)), 'コンソールに対象者のID・メール・理由・回答の内容を出さない');
 forget(/proxy|releases/);
 check(readLimits.filter(p => !/proxy|releases/.test(p)).length === 0, 'イベント系の読取に429は起きていない');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(代理登録UI・回答更新) ダイアログ=' + await page.locator('#dialog[open]').count().catch(() => '?') + ' / エラー=' + await pick('#modal-error') + ' / 結果=' + await pick('#proxy-result-title') + ' / 現状=' + await pick('#proxy-subject'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
