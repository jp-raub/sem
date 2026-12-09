'use strict';
// 代理登録UIの第2段（PR⑦：選んだ対象者の「＋ パートを代理登録」「削除」。確認ダイアログで理由を入れて送る）の実ブラウザー検査。SEM_FOCUSED_PROXY_UI_REGISTER=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作し、登録（POST /proxy/registrations）・削除（既存 POST /releases）は実サーバー・合成DBへ本当に送って結果（枠・通知・監査）を確かめる。
// 曲数上限の超過（実409）・二重送信・結果不明の再送（実サーバーで反映済みの再送＝冪等）・観覧のみからの切替は実サーバー。notifyUnavailable・taken／already／unavailable・形式違いの200・403／429／422／500 等は page.route で応答を差し替える。
// 実メール・実SMTP・実機・公開環境・人の受入はここでは確認しない（通知は合成DBのoutbox行の有無だけ）。回答の更新は本PRに無い（次PR）。確認できること／できないことは docs/ui/PROXY-UI-REGISTER-CONNECTION.ja.md に記す。
const crypto = require('node:crypto');
const NAME = '合成代理登録センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="proxy"]', PANE = '[data-ops-pane="proxy"]';

async function body({ page, context, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('代理登録UI（パートの代理登録・登録の削除）: 役割別のタブ・検索（実サーバー）・現状の表示（実サーバー＋差し替え）・各エラー・古い応答の破棄・読取回数・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);

 // ---- 記録 ----
 const calls = { search: [], subject: [], other: 0 };
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (/\/proxy\/subjects\/search$/.test(u.pathname)) calls.search.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/proxy\/subject$/.test(u.pathname)) calls.subject.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/proxy\//.test(u.pathname)) calls.other++;
 });
 const logs = []; page.on('console', m => logs.push(m.text()));
 await page.addInitScript(() => { window.__pxXss = 0; });
 const readStamps = []; context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now()); });
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const rbudget = async (n = 10) => { for (;;) { const t = Date.now(); if (readStamps.filter(x => t - x < 61000).length + n <= 150) return; await sleep(1500); } };
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 const reset = () => { calls.search.length = 0; calls.subject.length = 0; calls.other = 0; };
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- 応答の差し替え。キューの先頭から1回ずつ消費し、空なら実サーバーへ通す ----
 const answer = (route, a) => route.fulfill({ status: a.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof a.body === 'string' ? a.body : JSON.stringify(a.body ?? { error: 'x' }) });
 const searchPlan = [], subjectPlan = [];
 const handler = plan => async route => {
  const a = plan.shift();
  if (a === 'abort') return route.abort('failed');
  if (typeof a === 'function') return a(route);
  if (a && a !== 'pass') return answer(route, a);
  return route.fallback();
 };
 await page.route('**/api/ui/events/*/proxy/subjects/search', handler(searchPlan));
 await page.route(u => /\/proxy\/subject$/.test(u.pathname), handler(subjectPlan));

 // ---- 合成データ ----
 const mkEvent = async (title, songs = 1) => {
  run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] });
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: Array.from({ length: songs }, (_, i) => song('k' + i, String.fromCharCode(65 + i))), deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 const me = get('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const addUser = (id, name, over = {}) => { const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID(), ...over }; const keys = Object.keys(row); sql.prepare('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')').run(...Object.values(row)); return email; };
 const asGlobal = () => { run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };
 const asEventAdmin = E => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E, ME, '2031-01-01T00:00:00.000Z'); };
 const asGeneral = () => { run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME); };

 // ---- 画面操作 ----
 const open = async E => { await rbudget(); if (page.url().endsWith('#/events/' + E)) await page.reload(); else await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(300); };
 const openTab = async () => { await page.locator(TAB).click(); await page.waitForSelector(PANE + ':not([hidden])'); };
 const text = sel => page.locator(sel).first().evaluate(e => e.textContent.replace(/\s+/g, ' ').trim());
 const paneText = () => page.locator(PANE).evaluate(e => e.innerText.replace(/\s+/g, ' ').trim());
 const search = async q => { await page.locator('#proxy-query').fill(q); await page.locator('#proxy-search').click(); };
 const settled = () => page.waitForFunction(() => { const b = document.querySelector('#proxy-search'); return b && b.textContent === '検索' && !document.querySelector('#proxy-subject-status'); });
 const candNames = () => page.locator('#proxy-candidates button').evaluateAll(bs => bs.map(b => b.textContent));
 const pick = async id => { await page.locator('[data-proxy-user="' + id + '"]').click(); };

 // ---- この検査で足す記録・差し替え（登録・削除） ----
 const REASON = '合成の代理理由センチネル<b>x</b>';
 const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
 const wr = { reg: [], rel: [], subj: [] };
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base || r.method() !== 'POST') return;
  if (/\/proxy\/registrations$/.test(u.pathname)) wr.reg.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/releases$/.test(u.pathname)) wr.rel.push({ url: r.url(), body: r.postData() || '' });
  else if (/\/proxy\/subject$/.test(u.pathname)) wr.subj.push(Date.now());
 });
 const regPlan = [], relPlan = [];
 await page.route('**/api/ui/events/*/proxy/registrations', handler(regPlan));
 await page.route('**/api/ui/events/*/releases', handler(relPlan));
 const sbudget = async () => { for (;;) { const t = Date.now(); if (wr.subj.filter(x => t - x < 61000).length < 22) return; await sleep(1500); } };
 const toastText = () => page.locator('#toast').evaluate(e => e.style.display === 'none' ? '' : e.textContent).catch(() => '');
 const countOf = (q, ...a) => get(q, ...a).c;
 const assigned = E => countOf('SELECT COUNT(*) AS c FROM SongParts WHERE EventId = ? AND AssignedUserId IS NOT NULL', E);
 const auditN = a => countOf('SELECT COUNT(*) AS c FROM Audits WHERE Action = ?', a);
 const notifyN = () => countOf("SELECT COUNT(*) AS c FROM BusinessNotifications WHERE Kind = 'Register'");
 const dialogOpen = kind => page.locator('#dialog[open][data-proxy-edit="' + kind + '"]').count();
 const idle = () => page.waitForFunction(() => { const s = document.querySelector('#modal-submit'); return s && !s.disabled && document.querySelector('#modal-form')?.getAttribute('aria-busy') !== 'true'; });
 const err = () => text('#modal-error');
 const slotLis = () => page.locator('#proxy-slots li').evaluateAll(ls => ls.map(l => l.textContent.replace(/\s+/g, ' ').trim()).sort());
 const openReg = async () => { await page.locator('#proxy-register').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="register"]'); };
 const pickSong = async (title, on = true) => { const cb = page.locator('#proxy-pick-list .proxy-pick-song', { hasText: title }).locator('input'); if (on) await cb.check(); else await cb.uncheck(); };
 const send = async reason => { if (reason !== undefined) await page.locator('#proxy-reason').fill(reason); await sbudget(); await page.locator('#modal-submit').click(); };
 const closeDialog = async () => { if (await page.locator('#cancel').isVisible()) await page.locator('#cancel').click(); else await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const selectU = async id => { await sbudget(); await page.locator('[data-proxy-user="' + id + '"]').click(); await page.waitForFunction(() => document.querySelector('#proxy-subject-name') && !document.querySelector('#proxy-subject-status')); };
 const resultOf = (slotIds, statuses, extra = {}) => ({ operationId: null, subjectId: null, results: slotIds.map((s, i) => ({ slotId: s, status: statuses[i] })), registered: statuses.filter(x => x === 'registered').length, ownPhaseSongs: 1, maxPicks: 2, spectatorConverted: false, ...extra });
 // 要求の操作番号・対象者を写して応答を作る差し替え
 const echo = (statuses, extra) => route => { const q = route.request().postDataJSON(); const b = resultOf(q.slotIds, statuses, extra); b.operationId = q.operationId; b.subjectId = q.subjectId; return answer(route, { status: 200, body: b }); };
 const echoRel = status => route => { const q = route.request().postDataJSON(); const slotId = Object.keys(q.batches[0].slots)[0]; return answer(route, { status: 200, body: { operationId: q.operationId, results: [{ kind: 'slot', slotId, status }], released: status === 'released' ? 1 : 0, removed: 0 } }); };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const E = await mkEvent(NAME, 6);
 addUser('px-aaaa', '代理テスト山田'); addUser('px-bbbb', '代理テスト佐藤'); addUser('px-cccc', '代理テスト鈴木');
 run('INSERT INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, 'px-bbbb', '2031-01-01T00:00:00.000Z', 'px-bbbb');
 const detail = await apiGet('/api/ui/events/' + E);
 const slotOf = t => { const row = detail.timetable.rows.find(r => r.kind === 'Song' && r.title === t); return detail.slots.find(s => s.songId === row.songId).id; };
 const songOf = t => detail.timetable.rows.find(r => r.kind === 'Song' && r.title === t).songId;
 asGlobal(); reset();
 await open(E); await openTab(); await search('代理テスト'); await settled();
 lap('準備');

 // ---- 1 操作の入口：対象者を選ぶまで無く、選ぶと登録（と登録がある場合の削除）が出る ----
 check(await page.locator('#proxy-register, [data-proxy-release]').count() === 0, '対象者を選ぶまで「パートを代理登録」「削除」は出ない');
 await selectU('px-aaaa');
 check(await page.locator('#proxy-register').isEnabled() && await page.locator('[data-proxy-release]').count() === 0 && await page.locator('#proxy-answer-update, [data-proxy-answers]').count() === 0, '未参加の対象者：「＋ パートを代理登録」が使え、削除の対象はなく、回答の更新の操作はない');
 await openReg();
 const intro = await text('#proxy-notify-note');
 check(/代理テスト山田 さんの代わりに、次のパートを登録します/.test(intro) && /本人へメールとイベント画面で通知されます（省略できません）/.test(intro) && /入力した理由はそのメールに含まれます/.test(intro), '確認ダイアログに「あなたの名前を添えて本人へ通知される（省略できない）」「入力した理由はそのメールに含まれる」を明示する');
 check(await page.locator('#proxy-pick-list input[type=checkbox]').count() === 6 && await page.locator('#dialog-body input').evaluateAll(is => is.every(i => i.name === 'ProxySlot')) && await page.locator('#dialog-body [name*="otify" i], #dialog-body [name*="mail" i]').count() === 0, '空きパート6件を選べる。通知を切る選択肢は置かない');
 check(/残り2曲/.test(await text('#proxy-reg-limit')), 'このフェーズで選べる残りの曲数を示す');
 // 送信前の検査
 wr.reg.length = 0;
 await page.locator('#modal-submit').click();
 check(wr.reg.length === 0 && await err() === '理由を入力してください。' && await dialogOpen('register') === 1, '理由が空なら送らない');
 await page.locator('#proxy-reason').fill('   \n  '); await page.locator('#modal-submit').click();
 check(wr.reg.length === 0 && await err() === '理由を入力してください。', '空白だけの理由も送らない');
 await page.locator('#proxy-reason').fill('x'.repeat(501)); await page.locator('#modal-submit').click();
 check(wr.reg.length === 0 && /500文字以内/.test(await err()), '501文字の理由は送らない');
 await page.locator('#proxy-reason').fill(REASON); await page.locator('#modal-submit').click();
 check(wr.reg.length === 0 && await err() === '登録するパートを選んでください。', 'パートを選ばなければ送らない');
 await pickSong('A'); await pickSong('B'); await pickSong('C');
 check(/超えます/.test(await text('#proxy-reg-limit')) && await page.locator('#proxy-reg-limit.error').count() === 1, '選んだ曲数が残りを超えると案内を出す（送信は止めない）');
 // 実サーバー：曲数上限の超過は全件拒否
 const before = { assigned: assigned(E), notify: notifyN(), audit: auditN('SongPartRegisteredByProxy') };
 await send(); await page.waitForFunction(() => /超えます/.test(document.querySelector('#modal-error').textContent)); await idle();
 check(wr.reg.length === 1 && /上限2曲・登録済み0曲・今回3曲/.test(await err()) && await dialogOpen('register') === 1 && await page.locator('#modal-submit').textContent() === '登録する' && await page.locator('#proxy-pick-list input:checked').count() === 3 && await page.locator('#proxy-reason').inputValue() === REASON, '曲数上限の超過（実サーバーの409）：理由を示し、選択・理由を保ったまま直して再送できる');
 check(assigned(E) === before.assigned && notifyN() === before.notify && auditN('SongPartRegisteredByProxy') === before.audit, '曲数上限の超過では何も保存しない（枠・通知・監査）');
 const body1 = JSON.parse(wr.reg[0].body);
 check(Object.keys(body1).sort().join(',') === 'operationId,phaseId,reason,slotIds,subjectId' && GUID.test(body1.operationId) && body1.subjectId === 'px-aaaa' && typeof body1.phaseId === 'string' && body1.phaseId !== '' && body1.reason === REASON && body1.slotIds.length === 3 && !wr.reg[0].url.includes('px-aaaa'), '登録の要求は5項目だけ（通知を省く項目なし）。対象者はPOST本文だけ');
 // 内容を直す（Cを外す）→ 新しい操作番号で成功
 await pickSong('C', false);
 await send(); await page.waitForFunction(() => !document.querySelector('#dialog').open); await page.waitForFunction(() => document.querySelectorAll('#proxy-slots li').length === 2);
 const body2 = JSON.parse(wr.reg[1].body);
 check(body2.operationId !== body1.operationId && body2.slotIds.length === 2 && assigned(E) === before.assigned + 2 && auditN('SongPartRegisteredByProxy') === before.audit + 2 && notifyN() === before.notify + 1, '内容を直すと新しい操作番号で送られ、実サーバーで2枠が登録される。本人宛の通知は1通、監査は枠ごと');
 check(/代理で登録しました。本人へ通知されます/.test(await toastText()) && (await slotLis()).join('|') === 'A / Vo 削除|B / Vo 削除' && get("SELECT COUNT(*) AS c FROM SongParts WHERE EventId = ? AND AssignedUserId = 'px-aaaa'", E).c === 2, '成功は応答を確認してから表示し、現状を最新に取り直す（登録パート2件）');
 const afterOk = await page.evaluate(r => ({ body: document.body.innerText.includes(r), ls: JSON.stringify({ ...localStorage, ...sessionStorage }).includes(r) }), REASON);
 check(!afterOk.body && !afterOk.ls && !logs.some(l => l.includes('センチネル')), '理由は閉じた後に画面・端末ストレージ・consoleへ残らない');
 lap('登録（実）');

 // ---- 2 送信中：二重送信・閉じられない・観覧のみからの切替 ----
 await selectU('px-bbbb');
 let gate; const g1 = new Promise(r => { gate = r; });
 regPlan.push(async route => { await g1; await route.fallback(); });
 await openReg(); await pickSong('C'); await page.locator('#proxy-reason').fill(REASON); wr.reg.length = 0;
 await sbudget(); await page.locator('#modal-submit').dblclick({ delay: 20 });
 await page.waitForFunction(() => document.querySelector('#modal-submit').disabled);
 check(await page.locator('#cancel').isDisabled() && await page.locator('#proxy-reason').isDisabled() && await page.locator('#proxy-pick-list input:not(:disabled)').count() === 0 && await page.locator('#proxy-pick-list input').count() > 0, '送信中は送信・キャンセル・入力欄を無効にする');
 await page.keyboard.press('Escape'); await page.waitForTimeout(150);
 check(await dialogOpen('register') === 1, '送信中はEscapeで閉じられない');
 await page.locator('#dialog-close').click({ force: true }).catch(() => {}); await page.waitForTimeout(150);
 check(await dialogOpen('register') === 1 && wr.reg.length === 1, '送信中は×でも閉じられず、二重クリックでも要求は1回');
 gate(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 check(wr.reg.length === 1 && /観覧のみから演奏へ/.test(await toastText()) && get("SELECT COUNT(*) AS c FROM EventSpectators WHERE EventId = ? AND UserId = 'px-bbbb'", E).c === 0, '観覧のみの対象者は演奏へ切り替わり、その旨を示す');
 lap('二重送信');

 // ---- 3 結果不明：入力を固定し、同じ操作番号・同じ内容で再送。実サーバーは1回だけ反映 ----
 await selectU('px-cccc');
 const nBefore = { audit: auditN('SongPartRegisteredByProxy'), notify: notifyN(), assigned: assigned(E) };
 regPlan.push(async route => { await route.fetch(); await route.abort('failed'); });
 await openReg(); await pickSong('D'); wr.reg.length = 0;
 await send(REASON); await page.waitForFunction(() => /確認できません/.test(document.querySelector('#modal-error').textContent)); await idle();
 check(/通信できませんでした。登録が実行されたかどうかを確認できません/.test(await err()) && await page.locator('#proxy-reason').isDisabled() && await page.locator('#proxy-pick-list input:not(:disabled)').count() === 0 && await page.locator('#proxy-pick-list input').count() > 0 && await page.locator('#modal-submit').textContent() === '結果を確認して再送する' && await dialogOpen('register') === 1, '通信失敗（実際は反映済み）：成功と見せず、実行の可否が不明と示し、入力を固定して再送だけを許す');
 await sbudget(); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 check(wr.reg.length === 2 && wr.reg[0].body === wr.reg[1].body && JSON.parse(wr.reg[1].body).operationId === JSON.parse(wr.reg[0].body).operationId, '再送は同じ操作番号・同じ内容');
 check(assigned(E) === nBefore.assigned + 1 && auditN('SongPartRegisteredByProxy') === nBefore.audit + 1 && notifyN() === nBefore.notify + 1 && /代理で登録しました/.test(await toastText()), '再送しても実サーバーでは1回だけ登録され、本人宛の通知は1通のまま（冪等）');
 lap('結果不明の再送');

 // ---- 4 各結果（応答の差し替え）：成功に見せない ----
 await selectU('px-cccc');
 const attempt = async (plan, songs = ['E'], reason = REASON) => { if (plan !== null) regPlan.push(plan); await openReg(); for (const s of songs) await pickSong(s); wr.reg.length = 0; await send(reason); await idle(); };
 const A0 = assigned(E);
 await page.evaluate(() => { document.querySelector('#toast').style.display = 'none'; document.querySelector('#toast').textContent = ''; });
 await attempt({ status: 409, body: { error: 'x', code: 'notifyUnavailable' } });
 check(await err() === '本人へ通知できないため、変更しませんでした。登録は実行していません。' && await page.locator('#modal-submit').textContent() === '閉じる' && await page.locator('#cancel').isHidden(), '409 notifyUnavailable：「本人へ通知できないため、変更しませんでした」と示し、先へ進ませない');
 await closeDialog();
 check(assigned(E) === A0 && !/代理で登録しました/.test(await toastText()), 'notifyUnavailable では成功の表示を出さない');
 await attempt(echo(['taken']));
 check(await text('#proxy-result-title') === '登録できませんでした（変更はありません）' && /他の人が先に確保していました/.test(await text('#proxy-result-rows')) && /本人への通知は送られていません/.test(await text('#proxy-result-note')) && await page.locator('#modal-submit').textContent() === '閉じる', '200でも全件が taken なら「登録できませんでした」と示す（成功にしない）');
 const subjCount = wr.subj.length; await closeDialog(); await page.waitForTimeout(500);
 check(wr.subj.length === subjCount + 1 && !/代理で登録しました/.test(await toastText()), '結果を閉じると対象者の現状を読み直す。成功のtoastは出さない');
 await attempt(echo(['registered', 'taken']), ['E', 'F']);
 check(await text('#proxy-result-title') === '1件を登録しました。一部は登録できませんでした' && /他の人が先に確保していました/.test(await text('#proxy-result-rows')) && /登録できた分は本人へ通知されます/.test(await text('#proxy-result-note')), '部分成功は件数と行ごとの結果を示す（全件成功のtoastにしない）');
 await closeDialog();
 await attempt(echo(['already', 'unavailable']), ['E', 'F']);
 check(await text('#proxy-result-title') === '登録できませんでした（変更はありません）' && /すでに対象の参加者の登録です/.test(await text('#proxy-result-rows')) && /枠が無効です/.test(await text('#proxy-result-rows')), 'already・unavailable も行ごとに示す');
 await closeDialog();
 await attempt({ status: 200, body: { operationId: 'x', subjectId: 'px-cccc', results: [], registered: 0, ownPhaseSongs: 0, maxPicks: 2, spectatorConverted: false } });
 check(/サーバーの応答を確認できませんでした。登録が実行されたかどうかを確認できません/.test(await err()) && await page.locator('#proxy-reason').isDisabled() && await page.locator('#modal-submit').textContent() === '結果を確認して再送する', '形式違いの200（別の操作番号・件数違い）は成功にせず、結果不明として扱う');
 await closeDialog();
 await attempt(route => { const q = route.request().postDataJSON(); return answer(route, { status: 200, body: { ...resultOf(q.slotIds, ['registered']), operationId: q.operationId, subjectId: q.subjectId, extra: 1 } }); });
 check(/確認できません/.test(await err()) && !/代理で登録しました/.test(await toastText()), '余分な項目のある200も成功にしない');
 await closeDialog();
 for (const [name, plan, re, stale] of [
  ['403', { status: 403, body: { error: 'x' } }, /権限を確認できませんでした。もう一度ログインしてください。登録は実行していません。/, false],
  ['429', { status: 429, body: { error: 'x' } }, /時間をおいてお試しください。登録は実行していません。/, false],
  ['400 reason', { status: 400, body: { error: 'x', code: 'reason' } }, /理由を1〜500文字で入力してください。/, false],
  ['400 slotIds', { status: 400, body: { error: 'x', code: 'slotIds' } }, /入力を受け付けられませんでした。登録は実行していません。/, false],
  ['409 compatibility', { status: 409, body: { error: 'x', code: 'compatibility', songIds: [] } }, /同じ曲で選べるのは/, false],
  ['409 capacity', { status: 409, body: { error: 'x', code: 'capacity' } }, /参加人数の上限に達しているため登録できません/, false],
  ['409 operationId', { status: 409, body: { error: 'x', code: 'operationId' } }, /操作番号は別の内容で使用済みです/, false],
  ['409 phaseClosed', { status: 409, body: { error: 'x', code: 'phaseClosed' } }, /現在は代理登録を受け付けていません/, true],
  ['422', { status: 422, body: { error: 'x' } }, /判定できませんでした。登録は実行していません。/, true],
 ]) {
  await attempt(plan);
  check(re.test(await err()) && (await page.locator('#modal-submit').textContent() === '閉じる') === stale && await dialogOpen('register') === 1 && !/代理で登録しました/.test(await toastText()), name + '：固定の文言で示し、登録済みとは表示しない' + (stale ? '（閉じるだけ）' : '（直して再送できる）'));
  if (stale) await closeDialog(); else { await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); }
 }
 const s0 = wr.subj.length;
 await attempt({ status: 409, body: { error: 'x', code: 'phaseChanged', currentPhaseId: 'z' } });
 check(/受付中のフェーズが変わりました/.test(await err()) && await page.locator('#modal-submit').textContent() === '閉じる', '409 phaseChanged：フェーズが変わったと示す');
 await closeDialog(); await page.waitForTimeout(500);
 check(wr.subj.length === s0 + 1, 'phaseChanged を閉じると現状を読み直す');
 await attempt({ status: 500, body: { error: 'x' } });
 check(/サーバーでエラーが発生しました。登録が実行されたかどうかを確認できません/.test(await err()) && await page.locator('#modal-submit').textContent() === '結果を確認して再送する', '500：実行の可否が不明と示す（再送は同じ内容）');
 await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 check(assigned(E) === A0, '差し替えの試行では実サーバーの登録は増えていない');
 lap('各結果');

 // ---- 5 受付中でない／上限0：登録は無効（削除は可） ----
 const slotD = slotOf('D');
 subjectPlan.push({ status: 200, body: { userId: 'px-cccc', displayName: '代理テスト鈴木', selfState: 'performer', phaseId: 'p', ownPhaseSongs: 0, maxPicks: 0, slots: [{ slotId: slotD, songId: songOf('D'), partName: 'Vo' }], questions: [] } });
 await selectU('px-cccc');
 check(await page.locator('#proxy-register').isDisabled() && /受け付けていません/.test(await text('#proxy-register-note')) && await page.locator('[data-proxy-release]').isEnabled(), '選べる曲数が0なら「パートを代理登録」は無効で理由を示す。削除はできる');
 lap('登録不可');

 // ---- 6 削除（実サーバー） ----
 await selectU('px-aaaa');
 check((await slotLis()).join('|') === 'A / Vo 削除|B / Vo 削除', '削除の対象は対象者が登録しているパート');
 const rb = { assigned: assigned(E), audit: auditN('SongPartReleased') };
 await page.locator('#proxy-slots li', { hasText: 'A / Vo' }).locator('button').click(); await page.waitForSelector('#dialog[open][data-proxy-edit="release"]');
 check(/代理テスト山田 さんの「A \/ Vo」の登録を削除します。本人へ解除のメールが送られ/.test(await text('#proxy-notify-note')) && /理由はそのメールに含まれます/.test(await text('#proxy-notify-note')) && await page.locator('#modal-submit').textContent() === '削除する', '削除の確認：誰の・どのパートか、本人へ解除のメールが送られ理由がそのメールに含まれることを示す');
 wr.rel.length = 0;
 await page.locator('#modal-submit').click();
 check(wr.rel.length === 0 && await err() === '理由を入力してください。', '削除も理由が空なら送らない');
 await send(REASON); await page.waitForFunction(() => !document.querySelector('#dialog').open); await page.waitForFunction(() => document.querySelectorAll('#proxy-slots li').length === 1);
 const rq = JSON.parse(wr.rel[0].body);
 check(wr.rel.length === 1 && Object.keys(rq).sort().join(',') === 'batches,operationId' && GUID.test(rq.operationId) && rq.batches.length === 1 && Object.keys(rq.batches[0]).sort().join(',') === 'reason,slots,spectators' && rq.batches[0].reason === REASON && JSON.stringify(Object.values(rq.batches[0].slots)) === '["px-aaaa"]' && rq.batches[0].spectators.length === 0 && !wr.rel[0].url.includes('px-aaaa'), '削除の要求は既存の /releases の形（1まとまり・枠→画面が見ていた登録者・理由）');
 check(assigned(E) === rb.assigned - 1 && auditN('SongPartReleased') === rb.audit + 1 && /登録を削除しました。本人へ通知されます/.test(await toastText()) && (await slotLis()).join('|') === 'B / Vo 削除', '削除は実サーバーで1枠だけ解除され、現状に反映される');
 // 差し替え：すでに解除済み・登録の状況の変化・結果不明
 const rel2 = async plan => { if (plan) relPlan.push(plan); await page.locator('[data-proxy-release]').first().click(); await page.waitForSelector('#dialog[open][data-proxy-edit="release"]'); wr.rel.length = 0; await send(REASON); await idle(); };
 await page.evaluate(() => { document.querySelector('#toast').style.display = 'none'; });
 await rel2(echoRel('already'));
 check(await text('#proxy-result-title') === 'すでに解除されています（変更はありません）' && /本人への通知は送られていません/.test(await text('#proxy-result-note')) && !/登録を削除しました/.test(await toastText()), 'すでに解除済み（200 already）は成功とせず、変更なしと示す');
 await closeDialog(); await page.waitForTimeout(600);
 const s1 = wr.subj.length;
 await rel2({ status: 409, body: { error: 'x', code: 'assignmentChanged', slotIds: [] } });
 check(/登録の状況が変わっています。最新の状況を読み込み直します。削除は実行していません。/.test(await err()) && await page.locator('#modal-submit').textContent() === '閉じる', '409 assignmentChanged：状況が変わったと示す');
 await closeDialog(); await page.waitForTimeout(500);
 check(wr.subj.length === s1 + 1, 'assignmentChanged を閉じると現状を読み直す');
 await rel2({ status: 429, body: { error: 'x' } });
 check(/時間をおいてお試しください。削除は実行していません。/.test(await err()) && await page.locator('#modal-submit').textContent() === '削除する', '削除の429：直して再送できる');
 await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await rel2(async route => { await route.fetch(); await route.abort('failed'); });
 check(/通信できませんでした。削除が実行されたかどうかを確認できません/.test(await err()) && await page.locator('#modal-submit').textContent() === '結果を確認して再送する' && await page.locator('#proxy-reason').isDisabled(), '削除の通信失敗：成功と見せず、再送だけを許す');
 await sbudget(); await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open); await page.waitForFunction(() => document.querySelector('#proxy-slots-empty'));
 check(wr.rel.length === 2 && wr.rel[0].body === wr.rel[1].body && auditN('SongPartReleased') === rb.audit + 2 && /登録を削除しました/.test(await toastText()), '再送は同じ操作番号・同じ内容で、実サーバーでは1回だけ解除される（冪等）');
 lap('削除');

 // ---- 7 閉じる・見た目 ----
 await selectU('px-aaaa'); await openReg(); wr.reg.length = 0;
 await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await page.waitForFunction(() => !document.querySelector('#dialog').dataset.proxyEdit);
 check(wr.reg.length === 0 && await page.locator('#dialog[data-proxy-edit]').count() === 0, 'キャンセルでは何も送らず、ダイアログの印も残さない');
 await openReg(); await page.keyboard.press('Escape'); await page.waitForFunction(() => !document.querySelector('#dialog').open);
 check(wr.reg.length === 0, '送信前はEscapeで閉じられる');
 for (const w of [320, 390, 1440]) {
  await page.setViewportSize({ width: w, height: 800 });
  for (const mode of ['light', 'dark']) {
   await page.emulateMedia({ colorScheme: mode }); await openReg();
   const m = await page.evaluate(() => { const d = document.querySelector('#dialog'), r = d.getBoundingClientRect(); return { overflow: document.documentElement.scrollWidth > innerWidth + 1, inside: r.left >= -1 && r.right <= innerWidth + 1, bad: [...d.querySelectorAll('*')].filter(e => e.getBoundingClientRect().right > r.right + 1).length }; });
   check(!m.overflow && m.inside && m.bad === 0, '幅' + w + '・' + mode + '：確認ダイアログが横にはみ出さない');
   await page.locator('#cancel').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open);
  }
 }
 await page.setViewportSize({ width: 1280, height: 800 });
 check(errors.length === 0, 'ページ例外なし');
 check(!logs.some(l => /px-aaaa|px-bbbb|px-cccc|example\.invalid|センチネル/.test(l)), 'コンソールに対象者のID・メール・理由を出さない');
 forget(/proxy|releases/);
 check(readLimits.filter(p => !/proxy|releases/.test(p)).length === 0, 'イベント系の読取に429は起きていない');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(代理登録UI・登録削除) ダイアログ=' + await page.locator('#dialog[open]').count().catch(() => '?') + ' / エラー=' + await pick('#modal-error') + ' / 結果=' + await pick('#proxy-result-title') + ' / 現状=' + await pick('#proxy-subject'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
