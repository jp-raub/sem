'use strict';
// 短縮案の承認UI（WP20 PR⑩）の実ブラウザー検査。SEM_FOCUSED_PROGRESS_SHORTENING=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id}/progress と POST …/progress/shortening/approve）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。サーバー側は変更していない。
// 管理者表示の短縮案（section.live-buffer-proposal）を実サーバーの提案どおりに表示し、「この提案を承認」で表示中のトークンと版だけを送って、画面・DB（ProgressEstimates／ShorteningOperations／版）・演奏時間・当初計画（PlanJson・original）・health を確かめる。
// 開催日は「JSTの今日」でシードする（JST 0時の前後90秒は待つ）。通信失敗・5xx・形式違いの200・各409／400／401／403／404／422／429 などは page.route で注入し、偽の成功表示が出ないことを確かめる。
// 実サーバーの409（古いトークン＝proposalChanged／別セッションが先に見積を変更＝versionChanged／削る枠がない＝noCuts）は、表示を差し替えて古い状態のまま承認して起こす。
// 確認できること／できないことは docs/ui/EVENT-PROGRESS-CONNECTION.ja.md の「PR⑩：短縮案の承認UI」に記す。
const crypto = require('node:crypto');
const NAME = '合成短縮進行センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="progress"]', ADMIN = '[data-ops-tab="progress-admin"]', PANE = '[data-ops-pane="progress"]';
const APPROVE = /\/api\/ui\/events\/[^/]+\/progress\/shortening\/approve$/;
const KEYS = 'expectedVersion,operationId,proposalToken';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const OK_TOAST = '表示中の短縮提案を当日見積へ反映しました';
const fmt = s => Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0');

async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('短縮案の承認UI: 提案の表示・承認の送信内容（表示中のトークンと版）・演奏時間と当初計画とhealthの不変・二重クリック・古いトークン／版／noCutsの実409・結果不明の再送・各エラー・無効条件・非管理者・ID非残存・幅390／1440・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 await page.setViewportSize({ width: 1440, height: 900 });
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const one = (q, ...a) => sql.prepare(q).get(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);

 // ---- JSTの今日（0時の前後90秒は待つ） ----
 const jstNow = () => Date.now() + 9 * 3600000;
 for (;;) { const m = jstNow() % 86400000; if (m > 90000 && m < 86400000 - 90000) break; await sleep(5000); }
 const dayText = offset => new Date(jstNow() + offset * 86400000).toISOString().slice(0, 10);

 // ---- 記録（進行のGET・書込み・画面のログ。画面が最後に受けたGETのトークンと版） ----
 const progressGets = [], logs = [], demoHits = [], posts = [];
 let shown = null; // 画面が最後に受け取った管理者投影の proposal.token と version（表示と承認の一致の確認用）
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && /\/api\/ui\/events\/[^/]+\/progress$/.test(u.pathname)) progressGets.push({ at: Date.now(), search: u.search }); });
 page.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() !== 'GET' && /\/progress(\/|$)/.test(u.pathname)) posts.push({ at: Date.now(), method: r.method(), path: u.pathname, search: u.search, text: r.postData() }); });
 page.on('response', async r => { try { const u = new URL(r.url()); if (r.request().method() === 'GET' && /\/api\/ui\/events\/[^/]+\/progress$/.test(u.pathname) && r.status() === 200) { const j = JSON.parse(await r.text()); if (j.proposal) shown = { version: j.version, token: j.proposal.token }; } } catch { /* 取得できなければ更新しない */ } });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- GETの差し替え（null＝本物へ通す）と、承認POSTの注入（先頭から1回ずつ消費。空なら本物へ通す） ----
 let mode = null; const plan = [], served = []; // served＝実サーバーへ届いた承認POSTの時刻（流量制限の計算用）
 await page.route('**/api/ui/events/*/progress', async route => {
  if (route.request().method() !== 'GET' || !mode) return route.fallback();
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });
 await page.route('**/api/ui/events/*/progress/shortening/approve', async route => {
  const act = plan.shift();
  if (!act || act === 'pass') { served.push(Date.now()); return route.fallback(); }
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { served.push(Date.now()); await route.fetch(); return route.abort('failed'); } // サーバーは承認したが応答が届かない
  if (act === 'passClear') { served.push(Date.now()); const r = await route.fetch(); mode = null; return route.fulfill({ response: r }); } // 実サーバーの応答のあと、差し替えをやめて本物のGETへ戻す
  if (act === 'delay') { served.push(Date.now()); await sleep(1200); return route.fallback(); }
  return route.fulfill({ status: act.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof act.body === 'string' ? act.body : JSON.stringify(act.body ?? { error: 'x' }) });
 });

 // ---- 合成データ（開場・曲A（準備60秒）・進行MC（120秒）・曲B（準備0）） ----
 const mkEvent = async (title, day, { keepAdmin = true } = {}) => {
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: day + 'T12:00:00+09:00', opensAt: day + 'T11:30:00+09:00', location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  if (created.status() !== 200 && created.status() !== 201) throw Error('イベントの用意に失敗 ' + created.status() + ' ' + await created.text());
  const E = (await created.json()).id;
  if (!keepAdmin) run('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?', E, ME);
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t, prep) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: prep, icon: null, parts: [D['Vo']] });
  const list = [song('k0', 'A', 60), { key: 'k1', kind: 'Transition', title: 'MC', durationSeconds: 120 }, song('k2', 'B', 0)];
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: list, deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 // 進行のGETはユーザー別60回/分、見積POSTは30回/分、承認POSTは10回/分。画面とテスト側を合わせて数え、余裕を持って待つ（実サーバーの流量制限に当てない）。
 const apiGets = [], apiWrites = [];
 const projection = async E => { for (;;) { const now = Date.now(), n = progressGets.filter(g => now - g.at < 60000).length + apiGets.filter(t => now - t < 60000).length; if (n < 54) break; await sleep(1000); } apiGets.push(Date.now()); const j = await apiGet('/api/ui/events/' + E + '/progress'); if (!j || j.view !== 'manager' && j.view !== 'participant') throw Error('進行の取得に失敗: ' + JSON.stringify(j).slice(0, 120)); return j; };
 const approveGate = async () => { for (;;) { const now = Date.now(), n = served.filter(t => now - t < 60000).length; if (n < 8) break; await sleep(1000); } };
 const estGate = async () => { for (;;) { const now = Date.now(), n = apiWrites.filter(t => now - t < 60000).length; if (n < 24) break; await sleep(1000); } apiWrites.push(Date.now()); };
 const apiEstimate = async (E, data) => { await estGate(); const r = await apiPost('/api/ui/events/' + E + '/progress/estimates', data); if (r.status() !== 200) throw Error('見積の用意に失敗 ' + r.status() + ' ' + await r.text()); };
 const row = (pj, title) => pj.rows.find(r => r.title === title);
 const est = (E, pj, title, prepSeconds, durationSeconds, allow, min) => apiEstimate(E, { operationId: crypto.randomUUID(), expectedVersion: pj.version, partId: row(pj, title).partId, prepSeconds, durationSeconds, shorten: { allow, minSeconds: min } });
 // 遅れ180秒（MCを120→300秒）。allow:true なら 曲Aの準備（最短30秒）とMC（最短240秒）が短縮可 → 吸収可能と残る遅れが出る。allow:false なら削る枠なし（noCuts）。
 const mkDelayed = async (title, allow) => {
  const E = await mkEvent(title, today); let pj = await projection(E);
  if (allow) { await est(E, pj, 'A', null, null, true, 30); pj = await projection(E); }
  await est(E, pj, 'MC', null, 300, allow, allow ? 240 : 300);
  return E;
 };
 const origins = pj => JSON.stringify(pj.rows.map(r => r.points.map(p => p.original)));

 // ---- 画面操作・読取 ----
 const open = async (E, title = NAME) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const reopen = async (E, title = NAME) => { await page.goto('about:blank'); await open(E, title); };
 const waitAny = () => page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .live-record-bar,[data-ops-pane="progress"] .participant-progress'));
 const openTab = async (E, title) => { await reopen(E, title); await page.waitForSelector(TAB); await page.locator(TAB).click(); await waitAny(); if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } await sleep(150); };
 const ui = () => page.evaluate(() => {
  const p = document.querySelector('[data-ops-pane="progress"]'), q = s => p.querySelector(s), b = q('#approve-live-buffer'), st = q('#approve-status');
  return { sec: !!q('section.live-buffer-proposal'), h3: q('.live-buffer-proposal h3')?.textContent ?? null, sum: [...p.querySelectorAll('.buffer-proposal-summary span')].map(s => s.textContent), rows: [...p.querySelectorAll('.live-buffer-table tbody tr')].map(tr => [...tr.children].map(c => c.textContent)),
   empty: q('.buffer-proposal-empty')?.textContent ?? null, notice: !!q('.live-buffer-proposal .notice'), foot: [...p.querySelectorAll('.live-buffer-proposal > p.tiny.muted')].map(x => x.textContent),
   btn: b ? { dis: b.disabled, label: b.textContent, cls: b.className, desc: b.getAttribute('aria-describedby') } : null, note: st?.textContent ?? '', role: st?.getAttribute('role') ?? null, text: p.innerText };
 });
 const waitUi = async (pred, label) => { for (let n = 0; n < 200; n++) { const x = await ui(); if (pred(x)) return x; await sleep(50); } throw Error('待機がタイムアウト: ' + label + ' ' + JSON.stringify(await ui()).slice(0, 700)); };
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && t.style.display !== 'none' ? t.textContent : ''; });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });
 const btn = () => page.locator(PANE + ' #approve-live-buffer'); let gMark = 0;
 const clickApprove = async (dbl = false) => { if (!plan.length || ['pass', 'passThenAbort', 'passClear', 'delay'].includes(plan[0])) await approveGate(); await sleep(120); gMark = progressGets.length; const [req] = await Promise.all([page.waitForRequest(r => r.method() === 'POST' && APPROVE.test(new URL(r.url()).pathname), { timeout: 8000 }).catch(() => null), dbl ? btn().dblclick() : btn().click()]); return req; };
 const bodyKeys = text => Object.keys(JSON.parse(text)).sort().join(',');
 const noPost = async (label, n0) => { await sleep(350); check(posts.length === n0, label); };
 const waitGet = async n => { for (let i = 0; i < 200 && progressGets.length <= n; i++) await sleep(50); await sleep(200); };
 const waitToast = async () => { await page.waitForFunction(t => { const x = document.querySelector('#toast'); return x && x.style.display !== 'none' && x.textContent === t; }, OK_TOAST); await waitGet(gMark); };
 const nOps = E => one("SELECT COUNT(*) AS n FROM ShorteningOperations WHERE EventId = ? AND Kind = 'Approve'", E).n;
 const dbEst = (E, partId) => one('SELECT PrepSeconds, DurationSeconds FROM ProgressEstimates WHERE EventId = ? AND PartId = ?', E, partId);
 const dbState = E => one('SELECT RowVersion, PlanJson FROM EventProgressStates WHERE EventId = ?', E);
 const expectRows = q => q.cuts.map(c => [c.title, c.field === 'prep' ? '準備' : '進行', fmt(c.beforeSeconds), fmt(c.afterSeconds), fmt(c.beforeSeconds - c.afterSeconds)]);
 const expectSum = q => '遅れ ' + fmt(q.delaySeconds) + '|吸収可能 ' + fmt(q.absorbedSeconds) + '|残る遅れ ' + fmt(q.remainingSeconds);
 const approvedHere = (pj, E) => pj.proposal.cuts.every(c => { const e = dbEst(E, c.partId); return e && (c.field === 'prep' ? e.PrepSeconds === c.afterSeconds : e.DurationSeconds === c.afterSeconds); });

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = sql.prepare('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?').get(ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const today = dayText(0);
 const EA = await mkDelayed(NAME + 'A', true);
 const EB = await mkDelayed(NAME + 'B', false);
 const EC = await mkDelayed(NAME + 'C', true);
 const ED = await mkDelayed(NAME + 'D', true);
 const EE = await mkDelayed(NAME + 'E', true);
 const EF = await mkDelayed(NAME + 'F', true);
 const EP = await mkEvent(NAME + 'P', today, { keepAdmin: false });
 asAdmin();
 lap('準備');

 // ---- 1 提案の表示（実サーバーの提案どおり）と承認 ----
 await openTab(EA, NAME + 'A');
 let pj = await projection(EA); const q0 = pj.proposal;
 check(pj.view === 'manager' && pj.eventDay === true && q0.delaySeconds === 180 && q0.absorbedSeconds > 0 && q0.remainingSeconds === q0.delaySeconds - q0.absorbedSeconds && q0.cuts.length >= 1 && q0.cuts.every(c => ['prep', 'duration'].includes(c.field) && ['A', 'MC'].includes(c.title) && c.afterSeconds < c.beforeSeconds) && /^[0-9a-f]{64}$/.test(q0.token), '（前提）実サーバーの提案：遅れ180秒・吸収可能・残る遅れ・削る枠（曲は準備だけ・進行は所要時間だけ。演奏時間は削らない）・64桁のトークン');
 let s = await ui();
 check(s.sec && s.h3 === '巻き・バッファ短縮の最新提案' && s.sum.slice(1).join('|') === expectSum(q0) && s.rows.map(r => r.join('/')).join(';') === expectRows(q0).map(r => r.join('/')).join(';') && s.rows.every(r => ['準備', '進行'].includes(r[1])) && s.empty === null, '提案の表示：遅れ・吸収可能・残る遅れ・対象パート表（準備／進行・現在の見積・短縮後・短縮量）が実サーバーの投影と一致。演奏時間は対象に出ない');
 check(s.notice === (q0.remainingSeconds > 0) && s.foot.includes('当日の見積だけに反映します。実績・元の予定・演奏時間は変更しません。') && s.foot.includes('実績・当日見積・短縮可否の変更に合わせて更新。承認するまで反映しません。'), '注記：承認しても遅れが残る旨・「当日の見積だけに反映します。実績・元の予定・演奏時間は変更しません。」・「承認するまで反映しません。」');
 check(s.btn && s.btn.dis === false && s.btn.label === 'この提案を承認' && s.btn.cls === 'primary' && s.btn.desc === 'approve-status' && s.note === '' && !/未接続|模擬|デモ|ReadyLead|FixedAt|予定固定|通知/.test(s.text), '「この提案を承認」は有効（未接続の注記・「（模擬）」・ReadyLead・FixedAt・通知なし）');
 const before = { st: dbState(EA), pj: await projection(EA), n: nOps(EA) };
 const songLen = JSON.stringify(before.pj.rows.filter(r => r.kind === 'song').map(r => [r.partId, r.lengthSeconds]));
 const shownBefore = { ...shown };
 let n0 = posts.length; await clearToast(); plan.push('delay');
 let req = await clickApprove(true);
 s = await waitUi(x => x.btn?.dis === true && x.note.includes('承認しています。'), '送信中の表示');
 const gBusy = progressGets.length; await sleep(600);
 check(progressGets.length === gBusy && s.btn.dis === true, '送信中は承認ボタンが無効で、進行の自動再取得も保留（二重クリックでも二重送信できない）');
 await waitToast();
 let sent = JSON.parse(req.postData());
 check(posts.length === n0 + 1 && bodyKeys(req.postData()) === KEYS && GUID.test(sent.operationId) && sent.proposalToken === shownBefore.token && sent.proposalToken === q0.token && sent.expectedVersion === shownBefore.version && sent.expectedVersion === pj.version, '承認：二重クリックでもPOST1回。送る項目は3つだけで、トークンと版は表示中のGETのとおり（削減量・時刻は送らない）');
 check((await toastText()) === OK_TOAST && progressGets.length > gMark, '成功は応答の検証後にだけトースト「表示中の短縮提案を当日見積へ反映しました」を出し、GETを取り直した');
 const after = { st: dbState(EA), pj: await projection(EA), n: nOps(EA) };
 check(after.n === before.n + 1 && after.st.RowVersion === before.st.RowVersion + 1 && after.pj.version === before.pj.version + 1 && approvedHere(pj, EA), 'DB：ShorteningOperations(Approve)が1件増え、運営版+1。ProgressEstimates へ削る枠が表示どおり（曲は準備の明示秒・進行は所要時間）反映');
 check(pj.rows.filter(r => r.kind === 'song').every(r => { const e = dbEst(EA, r.partId); return !e || e.DurationSeconds === null; }) && JSON.stringify(after.pj.rows.filter(r => r.kind === 'song').map(r => [r.partId, r.lengthSeconds])) === songLen, '曲の演奏時間は短縮されない（ProgressEstimates の曲の DurationSeconds は NULL・投影の演奏時間は不変）');
 const dh = after.pj.health.deltaMs - before.pj.health.deltaMs, dn = Date.parse(after.pj.serverNow) - Date.parse(before.pj.serverNow);
 check(after.st.PlanJson === before.st.PlanJson && origins(after.pj) === origins(before.pj) && after.pj.health.behind === before.pj.health.behind && (before.pj.health.deltaMs === 0 ? after.pj.health.deltaMs === 0 : Math.abs(dh - dn) <= 50), '当初計画（PlanJson・original）は不変。承認後も health は変わらない（当初計画との比較だけ。時間の経過分を除く）');
 check(JSON.stringify(row(after.pj, 'B').points.map(p => p.latest)) !== JSON.stringify(row(before.pj, 'B').points.map(p => p.latest)) && after.pj.proposal.delaySeconds === q0.remainingSeconds && after.pj.proposal.cuts.length === 0, '最新計画（latest）だけが前倒しされ、新しい提案の遅れは承認前の「残る遅れ」・削る枠は残らない');
 s = await waitUi(x => x.empty !== null && x.btn?.dis === true, '承認後の空の提案');
 check(s.empty === '短縮できる未開始の許可枠がありません。' && s.btn.dis === true && s.note === '承認できる短縮案がありません。' && s.sum.slice(1).join('|') === '遅れ ' + fmt(q0.remainingSeconds) + '|吸収可能 0:00|残る遅れ ' + fmt(q0.remainingSeconds), '承認後は再取得した提案を表示（削る枠なし・承認は無効で案内）');
 n0 = posts.length; await btn().click({ force: true, timeout: 1500 }).catch(() => {}); await btn().focus(); await page.keyboard.press('Enter'); await page.keyboard.press('Space');
 await noPost('無効の承認（強制クリック・キー）ではPOSTを出さない', n0);
 lap('提案の表示と承認');

 // ---- 2 noCuts：UIの案内（実表示）と、実サーバーの409 noCuts ----
 await openTab(EB, NAME + 'B');
 pj = await projection(EB);
 s = await ui();
 check(pj.proposal.delaySeconds === 180 && pj.proposal.cuts.length === 0 && s.empty === '短縮できる未開始の許可枠がありません。' && s.btn.dis === true && s.btn.label === 'この提案を承認' && s.note === '承認できる短縮案がありません。' && s.sum.slice(1).join('|') === expectSum(pj.proposal), '削る枠がない提案（noCuts）：空の文言と、無効の承認＋案内。遅れは表示する');
 n0 = posts.length; await btn().click({ force: true, timeout: 1500 }).catch(() => {}); await noPost('noCutsの承認ボタンはPOSTを出さない', n0);
 // 実サーバーの409 noCuts：画面には削る枠を表示（差し替え）、トークン・版は実サーバーの現状のまま
 const fake = JSON.parse(JSON.stringify(pj)); const A_ = row(pj, 'A');
 fake.proposal.cuts = [{ partId: A_.partId, title: 'A', field: 'prep', beforeSeconds: 60, afterSeconds: 30 }]; fake.proposal.absorbedSeconds = 30; fake.proposal.remainingSeconds = 150;
 mode = { status: 200, body: fake }; await openTab(EB, NAME + 'B');
 s = await ui(); check(s.btn?.dis === false && s.rows.length === 1, '（前提）削る枠を表示に差し替えた');
 plan.push('passClear'); n0 = posts.length; await clearToast(); const gB = progressGets.length;
 await approveGate(); const respN = page.waitForResponse(r => r.request().method() === 'POST' && APPROVE.test(new URL(r.url()).pathname));
 await clickApprove(); const rn = await respN; const jn = await rn.json();
 s = await waitUi(x => x.note.includes('削れる枠がなくなったため承認できません。'), 'noCutsの案内');
 check(rn.status() === 409 && jn.code === 'noCuts' && posts.length === n0 + 1 && (await toastText()) !== OK_TOAST && nOps(EB) === 0, '実サーバーの409 noCuts：個別の案内。承認は保存されず、成功とは表示しない');
 await waitGet(gB); s = await waitUi(x => x.empty !== null, 'noCuts後の最新');
 await noPost('noCuts後も自動再送しない', n0 + 1);
 check(s.rows.length === 0 && s.btn.dis === true && nOps(EB) === 0, '最新の状態（削る枠なし）を取得して表示した');
 lap('noCuts');

 // ---- 3 実サーバーの競合：古いトークン（proposalChanged）・古い版（versionChanged）→ 案内・自動再送なし → 最新を確認して承認 ----
 await openTab(EC, NAME + 'C');
 pj = await projection(EC); const t1 = pj.proposal.token;
 await est(EC, pj, 'A', null, null, true, 40); // 別画面で見積（短縮可否）を変更 → 版とトークンが変わる
 const p2 = await projection(EC);
 check(p2.version === pj.version + 1 && p2.proposal.token !== t1, '（前提）別画面の見積変更で版とトークンが変わった');
 const stale = JSON.parse(JSON.stringify(p2)); stale.proposal.token = t1; // 版は最新・トークンだけ古い表示
 mode = { status: 200, body: stale }; await openTab(EC, NAME + 'C');
 plan.push('passClear'); n0 = posts.length; await clearToast(); let g1 = progressGets.length;
 await approveGate(); const respP = page.waitForResponse(r => r.request().method() === 'POST' && APPROVE.test(new URL(r.url()).pathname));
 req = await clickApprove(); const rp = await respP; const jp = await rp.json();
 sent = JSON.parse(req.postData());
 s = await waitUi(x => x.note.includes('短縮案が更新されました。承認は反映していません。'), 'proposalChangedの案内');
 check(rp.status() === 409 && jp.code === 'proposalChanged' && sent.proposalToken === t1 && sent.expectedVersion === p2.version && nOps(EC) === 0 && !approvedHere(p2, EC) && (await toastText()) !== OK_TOAST, '古いトークンでは実サーバーが409 proposalChanged：トークンは表示どおりに送り、案内し、承認は保存されない');
 await waitGet(g1); await noPost('proposalChanged後は自動再送しない', n0 + 1);
 s = await waitUi(x => x.btn?.dis === false && x.rows.length >= 1, 'proposalChanged後の最新');
 check(shown.token === p2.proposal.token && s.rows.map(r => r.join('/')).join(';') === expectRows(p2.proposal).map(r => r.join('/')).join(';') && s.note.includes('内容を確認してから、もう一度承認してください。'), '最新の提案（新しいトークン）を取得して表示。利用者が確認して押すまで承認しない');
 // 版が古い：画面は版p2のまま、別セッションがさらに変更
 const view3 = JSON.parse(JSON.stringify(p2)); mode = { status: 200, body: view3 }; await openTab(EC, NAME + 'C');
 await est(EC, p2, 'MC', null, 300, true, 250);
 const p3 = await projection(EC);
 plan.push('passClear'); n0 = posts.length; await clearToast(); g1 = progressGets.length;
 await approveGate(); const respV = page.waitForResponse(r => r.request().method() === 'POST' && APPROVE.test(new URL(r.url()).pathname));
 req = await clickApprove(); const rv = await respV; const jv = await rv.json();
 s = await waitUi(x => x.note.includes('他の操作で進行の状態が更新されました。承認は反映していません。'), 'versionChangedの案内');
 check(rv.status() === 409 && jv.code === 'versionChanged' && JSON.parse(req.postData()).expectedVersion === p2.version && p3.version === p2.version + 1 && nOps(EC) === 0, '古い版では実サーバーが409 versionChanged：案内し、承認は保存されない');
 await waitGet(g1); await noPost('versionChanged後も自動再送しない', n0 + 1);
 s = await waitUi(x => x.btn?.dis === false && x.sum.slice(1).join('|') === expectSum(p3.proposal), 'versionChanged後の最新');
 check(shown.version === p3.version && shown.token === p3.proposal.token, '最新の版・トークンを取得して表示した');
 g1 = progressGets.length; n0 = posts.length; await clearToast(); req = await clickApprove(); sent = JSON.parse(req.postData()); await waitToast();
 check(sent.proposalToken === p3.proposal.token && sent.expectedVersion === p3.version && posts.length === n0 + 1 && nOps(EC) === 1 && approvedHere(p3, EC) && sent.operationId !== JSON.parse(posts[n0 - 1].text).operationId, '確認して押すと、最新のトークン・版（新しい操作番号）で承認でき、反映される');
 lap('実サーバーの競合');

 // ---- 4 結果不明の再送（同じ operationId・同じ内容・二重適用なし） ----
 // 4-1 ED：形式違い・5xx・通信失敗はすべて結果不明のまま。最後は本物の応答（replayed:false）
 await openTab(ED, NAME + 'D');
 pj = await projection(ED); const lead = { ed: dbState(ED) };
 const bodies = new Set(); n0 = posts.length; await clearToast();
 const goodOp = crypto.randomUUID();
 const bogus = [['500', { status: 500, body: { error: 'x' } }, 'サーバーでエラーが発生しました。'], ['502', { status: 502, body: { error: 'x' } }, 'サーバーの応答を確認できませんでした。'], ['503', { status: 503, body: { error: 'x' } }, 'サーバーが一時的に利用できません。'], ['形式違いの200', { status: 200, body: { ok: true } }, 'サーバーの応答を確認できませんでした。'], ['JSONでない200', { status: 200, body: 'not json' }, 'サーバーの応答を確認できませんでした。'], ['別の操作IDを返す200', { status: 200, body: { operationId: goodOp, version: pj.version + 1, remainingSeconds: 0, replayed: false, cuts: [] } }, 'サーバーの応答を確認できませんでした。'], ['cutsが空の200', { status: 200, body: { operationId: 'x', version: 99, remainingSeconds: 0, replayed: false, cuts: [] } }, 'サーバーの応答を確認できませんでした。'], ['通信失敗', 'abort', '通信できませんでした。']];
 for (const [label, act, text] of bogus) {
  plan.push(act); await clearToast(); await clickApprove();
  s = await waitUi(x => x.btn?.label === '結果を確認する' && x.btn.dis === false && x.note.includes(text), label); bodies.add(posts[posts.length - 1].text);
  check(s.note.includes('承認されたかどうかを確認できません。') && s.note.includes('同じ操作番号で再送します（二重には承認されません）') && s.role === 'alert' && (await toastText()) !== OK_TOAST, label + '：成功と表示せず、結果不明として「結果を確認する」を出す');
 }
 check(bodies.size === 1 && posts.length === n0 + bogus.length && bodyKeys([...bodies][0]) === KEYS && nOps(ED) === 0 && dbState(ED).RowVersion === lead.ed.RowVersion, '結果不明の再送は毎回同じ operationId・同じ内容（自動再送はしない：POST ' + (posts.length - n0) + '回）。サーバーの保存は増えていない');
 const leak = await page.evaluate(ids => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v])) + '\n' + window.name + '\n' + document.title; return ids.map(x => dom.includes(x) || rest.includes(x)); }, [JSON.parse([...bodies][0]).operationId, JSON.parse([...bodies][0]).proposalToken]);
 check(leak.every(x => !x) && !logs.some(l => l.includes(JSON.parse([...bodies][0]).operationId) || l.includes(JSON.parse([...bodies][0]).proposalToken)), '結果不明の間も、操作IDとトークンはDOM（属性を含む）・URL・storage・window.name・consoleに残らない');
 const lostText = [...bodies][0];
 await approveGate(); const resp4 = page.waitForResponse(r => r.request().method() === 'POST' && APPROVE.test(new URL(r.url()).pathname));
 await clearToast(); await clickApprove(); const j4 = await (await resp4).json(); await waitToast();
 check(posts[posts.length - 1].text === lostText && j4.replayed === false && j4.operationId === JSON.parse(lostText).operationId && nOps(ED) === 1 && dbState(ED).RowVersion === lead.ed.RowVersion + 1 && approvedHere(pj, ED), '届かなかった要求の再送は同じ operationId・同じ内容で、実際に1回だけ承認される（replayed:false）');
 // 4-2 EE：サーバーは承認済みで応答だけ失われる → 再送は replayed:true（二重適用なし）
 await openTab(EE, NAME + 'E');
 pj = await projection(EE); const leadE = dbState(EE);
 plan.push('passThenAbort'); n0 = posts.length; await clearToast(); await clickApprove();
 s = await waitUi(x => x.btn?.label === '結果を確認する' && x.btn.dis === false && x.note.includes('通信できませんでした。'), '承認済みで応答喪失');
 const lostE = posts[posts.length - 1].text; const afterLost = dbEst(EE, pj.proposal.cuts[0].partId);
 check(nOps(EE) === 1 && dbState(EE).RowVersion === leadE.RowVersion + 1 && (await toastText()) !== OK_TOAST, '（前提）サーバーは1回承認済みだが、画面は成功と表示しない（結果不明）');
 await waitGet(gMark); s = await ui();
 check(s.btn.label === '結果を確認する' && s.btn.dis === false && s.rows.length === 0, '取り直して提案が空になっても、結果不明の間は「結果を確認する」を押せる（同じ操作の再送）');
 await approveGate(); const resp5 = page.waitForResponse(r => r.request().method() === 'POST' && APPROVE.test(new URL(r.url()).pathname));
 n0 = posts.length; await clearToast(); await clickApprove(); const j5 = await (await resp5).json(); await waitToast();
 const afterReplay = dbEst(EE, pj.proposal.cuts[0].partId);
 check(posts.length === n0 + 1 && posts[posts.length - 1].text === lostE && j5.replayed === true && j5.operationId === JSON.parse(lostE).operationId && nOps(EE) === 1 && dbState(EE).RowVersion === leadE.RowVersion + 1 && JSON.stringify(afterReplay) === JSON.stringify(afterLost), '再送は同じ operationId・同じ内容で1回だけ。replayed:true も同じ成功扱いで、二重適用なし（版・操作記録・見積は増えない）');
 s = await waitUi(x => x.btn?.label === '結果を確認する' ? false : true, '再送後の通常表示');
 check(s.btn.label === 'この提案を承認' && s.btn.dis === true && s.note === '承認できる短縮案がありません。', '成功後は通常の表示に戻る（結果不明の状態を残さない）');
 lap('結果不明・再送');

 // ---- 5 既知の失敗の注入（偽の成功を出さず、個別の文言） ----
 await openTab(EF, NAME + 'F');
 pj = await projection(EF);
 const verF = dbState(EF).RowVersion, opsSeen = new Set();
 const editable = [
  ['400 body', { status: 400, body: { error: 'x', code: 'body' } }, '入力を受け付けられませんでした。承認は反映していません。'],
  ['400 proposalToken', { status: 400, body: { error: 'x', code: 'proposalToken' } }, '入力を受け付けられませんでした。承認は反映していません。'],
  ['403', { status: 403, body: { error: 'x' } }, 'この操作を行う権限がありません。ログインし直してください。承認は反映していません。'],
  ['429', { status: 429, body: { error: 'x' } }, '操作が多すぎます。しばらく待ってから（1分ほど後に）もう一度お試しください。承認は反映していません。'],
  ['409 operationId', { status: 409, body: { error: 'x', code: 'operationId' } }, '操作番号が重複しました。承認は反映していません。もう一度お試しください。'],
 ];
 for (const [label, act, text] of editable) {
  plan.push(act); await clearToast(); const p0 = posts.length; const r = await clickApprove(); opsSeen.add(JSON.parse(r.postData()).operationId);
  s = await waitUi(x => x.note.includes(text) && x.btn?.dis === false, label);
  check(posts.length === p0 + 1 && s.btn.label === 'この提案を承認' && s.role === 'alert' && (await toastText()) !== OK_TOAST, label + '：個別の文言を出し、成功とは表示しない（承認は押し直せる）');
  if (label === '429') forget(/shortening\/approve$/);
 }
 check(opsSeen.size === editable.length && nOps(EF) === 0 && dbState(EF).RowVersion === verF, '定まった失敗の後は新しい operationId で送り（再利用しない）、サーバーの保存は増えていない');
 const staleCases = [
  ['404', { status: 404, body: { error: 'x' } }, 'このイベントを操作できなくなりました。承認は反映していません。'],
  ['422', { status: 422, body: { error: 'x' } }, '進行の計画を計算できないため承認できません。'],
  ['409 proposalChanged', { status: 409, body: { error: 'x', code: 'proposalChanged' } }, '短縮案が更新されました。承認は反映していません。'],
  ['409 noCuts', { status: 409, body: { error: 'x', code: 'noCuts' } }, '削れる枠がなくなったため承認できません。'],
  ['409 versionChanged', { status: 409, body: { error: 'x', code: 'versionChanged', currentVersion: 99 } }, '他の操作で進行の状態が更新されました。承認は反映していません。'],
  ['409 notEventDay', { status: 409, body: { error: 'x', code: 'notEventDay' } }, '開催日の操作期間外です。承認は反映していません。'],
  ['409 progressStarted', { status: 409, body: { error: 'x', code: 'progressStarted' } }, '当日進行の状態が変わったため承認できません。'],
  ['409 未知のcode', { status: 409, body: { error: 'x', code: 'other' } }, '承認は反映していません。最新の状態を表示します。'],
 ];
 for (const [label, act, text] of staleCases) {
  plan.push(act); const g2 = progressGets.length, p0 = posts.length; await clearToast(); await clickApprove();
  s = await waitUi(x => x.note.includes(text), label);
  await waitGet(g2);
  check(posts.length === p0 + 1 && progressGets.length > g2 && (await toastText()) !== OK_TOAST && s.role === 'alert', label + '：個別の案内を出し、最新の状態を取得した（成功とは表示しない・自動再送しない）');
 }
 await noPost('これらの失敗の後に自動再送しない', posts.length);
 check(nOps(EF) === 0 && dbState(EF).RowVersion === verF, '注入した失敗でサーバーの保存は増えていない');
 lap('失敗の注入');

 // ---- 6 入口の条件：編集中・他のダイアログ中は無効、参加者表示・一般の参加者には出さない ----
 await openTab(EF, NAME + 'F');
 s = await waitUi(x => x.btn?.dis === false, '有効に戻る');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#edit-event').click(); await page.waitForSelector('#commit-edit');
 await page.locator(ADMIN).click(); await sleep(250);
 s = await ui();
 check(s.btn.dis === true && s.note === '編集中は承認できません。', '編集中は承認が無効（理由を表示）');
 n0 = posts.length; await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #approve-live-buffer').click()); await noPost('編集中は（プログラムから押しても）POSTを出さない', n0);
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 await page.locator(ADMIN).click(); await sleep(250);
 s = await ui(); check(s.btn.dis === false && s.note === '', '編集を終えると有効に戻る');
 await page.evaluate(() => { const d = document.querySelector('#dialog'); if (d && !d.open) d.showModal(); }); await sleep(100);
 await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #approve-live-buffer').click()); await noPost('他のダイアログを開いている間は承認しない', n0);
 await page.evaluate(() => { const d = document.querySelector('#dialog'); if (d?.open) d.close(); });
 await page.locator(TAB).click();
 check(await page.locator(PANE + ' .live-buffer-proposal,' + PANE + ' #approve-live-buffer').count() === 0, '管理者の「当日進行」のタブには短縮案も承認も出さない');
 await page.locator(ADMIN).click();
 asNormal(); await openTab(EP, NAME + 'P');
 const rawP = await apiGet('/api/ui/events/' + EP + '/progress');
 check(await page.locator(PANE + ' #approve-live-buffer,' + PANE + ' .live-buffer-proposal,' + PANE + ' [data-progress-view]').count() === 0 && rawP.view === 'participant' && !('proposal' in rawP) && !JSON.stringify(rawP).includes('proposal'), '一般の参加者（非管理者）には短縮案も承認も表示切替も出さず、応答にもトークン・削減量がない');
 asAdmin();
 lap('入口・無効条件');

 // ---- 7 幅・非残存・401 ----
 await openTab(EF, NAME + 'F'); await sleep(250);
 for (const w of [390, 1440]) {
  await page.setViewportSize({ width: w, height: 800 }); await sleep(300);
  const fit = await page.evaluate(() => { const sec = document.querySelector('[data-ops-pane="progress"] .live-buffer-proposal'), b = document.querySelector('#approve-live-buffer'), r = b.getBoundingClientRect(), t = document.querySelector('.live-buffer-table')?.closest('.table-wrap'); return { sec: sec.getBoundingClientRect().right <= innerWidth + 1, btn: r.width > 0 && r.right <= innerWidth + 1 && r.left >= 0, page: document.documentElement.scrollWidth <= innerWidth + 1, tbl: !t || t.getBoundingClientRect().right <= innerWidth + 1 }; });
  check(fit.sec && fit.btn && fit.page && fit.tbl, '幅' + w + 'px：短縮案と承認ボタンは画面に収まり、ページが横にはみ出さない');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await sleep(250);
 const stored = await page.evaluate(() => JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v]), n: window.name }));
 const paneHtml = await page.locator(PANE).evaluate(p => p.outerHTML);
 check(secret.length > 0 && secret.every(x => !paneHtml.includes(x)) && !paneHtml.includes(shown.token) && !/data-operation|data-token|data-proposal/.test(paneHtml) && !/proposal|token|shortening|operation|短縮/i.test(stored) && !page.url().includes(shown.token), '画面に氏名・メール・トークン・操作ID（属性を含む）を出さず、URL・端末ストレージ・window.nameにも残さない');
 plan.push({ status: 401, body: { error: 'x' } }); n0 = posts.length; await clearToast(); await clickApprove();
 await page.waitForFunction(() => !document.querySelector('[data-ops-pane="progress"] #approve-live-buffer'));
 check(posts.length === n0 + 1 && (await toastText()) !== OK_TOAST, '401：成功とは表示せず、再ログインへ（承認していない）');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 check(!logs.some(l => /operationId|expectedVersion|proposalToken|shortening\/approve|短縮提案/.test(l)), '承認の内容をconsoleへ出さない');
 check(posts.every(p => p.method === 'POST' && /\/progress\/shortening\/approve$/.test(p.path) && p.search === '' && bodyKeys(p.text) === KEYS), '画面が出した書込みはすべて POST …/progress/shortening/approve（クエリなし・3項目だけ。時刻・削減量なし）');
 check(progressGets.every(g => g.search === ''), '進行のGETは常にクエリなし');
 lap('幅・非残存・401');

 // ---- 8 demo：製品APIを呼ばない ----
 reference.on('request', r => { const u = new URL(r.url()); if (/\/progress(\/|\?|$)/.test(u.pathname) || u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption');
 if (await reference.locator('[data-demo=u1]').count()) await reference.locator('[data-demo=u1]').click();
 await reference.waitForSelector('.stats,tbody tr');
 await reference.evaluate(() => { location.hash = '#/events/' + db.events[0].Id; });
 await reference.waitForSelector('.event-tabs');
 await reference.waitForTimeout(800);
 check(demoHits.length === 0 && await reference.evaluate(() => typeof window.SemEventView === 'undefined'), 'demo配置は製品APIを呼ばず、製品のイベント詳細UIも読み込まない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （進行のGET ' + progressGets.length + '・画面からの承認POST ' + posts.length + '・実サーバーへ届いた承認 ' + served.length + '・合成データだけ）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(短縮案の承認) 短縮案=' + await pick('[data-ops-pane="progress"] .live-buffer-proposal') + ' / トースト=' + await pick('#toast'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
