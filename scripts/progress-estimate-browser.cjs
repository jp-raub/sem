'use strict';
// 当日見積モーダルUI（WP20 PR⑨）の実ブラウザー検査。SEM_FOCUSED_PROGRESS_ESTIMATE=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id}/progress と POST …/progress/estimates）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。サーバー側は変更していない。
// 管理者表示の「当日見積」からモーダルを開き、曲（準備の空欄／0:00／秒・短縮可否）と進行（所要時間・短縮可否）を保存して、画面の送信内容・DB（ProgressEstimates／EventShorteningPolicies）・当初計画（PlanJson・original）の不変を確かめる。
// 開催日は「JSTの今日」でシードする（JST 0時の前後90秒は待つ）。通信失敗・5xx・形式違いの200・各409／400／401／403／404／422／429／503 などは page.route で注入し、偽の成功表示が出ないことを確かめる。
// 確認できること／できないことは docs/ui/EVENT-PROGRESS-CONNECTION.ja.md の「PR⑨：当日見積UI」に記す。
const crypto = require('node:crypto');
const NAME = '合成見積進行センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="progress"]', ADMIN = '[data-ops-tab="progress-admin"]', PANE = '[data-ops-pane="progress"]';
const ESTIMATES = /\/api\/ui\/events\/[^/]+\/progress\/estimates$/;
const KEYS = 'durationSeconds,expectedVersion,operationId,partId,prepSeconds,shorten';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('当日見積モーダルUI: 曲（準備の空欄／0:00）・進行・短縮可否・当初計画の不変・二重クリック・結果不明の再送・各409／400／401／403／404／422／429／503・形式違いの200・無効条件・ID非残存・幅390／1440・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 await page.setViewportSize({ width: 1440, height: 900 });
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const one = (q, ...a) => sql.prepare(q).get(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);

 // ---- JSTの今日（0時の前後90秒は待つ） ----
 const jstNow = () => Date.now() + 9 * 3600000;
 for (;;) { const m = jstNow() % 86400000; if (m > 90000 && m < 86400000 - 90000) break; await sleep(5000); }
 const dayText = offset => new Date(jstNow() + offset * 86400000).toISOString().slice(0, 10);

 // ---- 記録（進行のGET・書込み・画面のログ） ----
 const progressGets = [], logs = [], demoHits = [], posts = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && /\/api\/ui\/events\/[^/]+\/progress$/.test(u.pathname)) progressGets.push({ at: Date.now(), search: u.search }); });
 page.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() !== 'GET' && /\/progress(\/|$)/.test(u.pathname)) posts.push({ at: Date.now(), method: r.method(), path: u.pathname, search: u.search, text: r.postData() }); });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- GETの差し替え（null＝本物へ通す）と、見積POSTの注入（先頭から1回ずつ消費。空なら本物へ通す） ----
 let mode = null; const plan = [], served = []; // served＝実サーバーへ届いた見積POSTの時刻（流量制限の計算用）
 await page.route('**/api/ui/events/*/progress', async route => {
  if (route.request().method() !== 'GET' || !mode) return route.fallback();
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });
 await page.route('**/api/ui/events/*/progress/estimates', async route => {
  const act = plan.shift();
  if (!act || act === 'pass') { served.push(Date.now()); return route.fallback(); }
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { served.push(Date.now()); await route.fetch(); return route.abort('failed'); } // サーバーは保存したが応答が届かない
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
 // 進行のGETはユーザー別60回/分、見積POSTは30回/分。画面とテスト側を合わせて数え、余裕を持って待つ（実サーバーの流量制限に当てない）。
 const apiGets = [];
 const projection = async E => { for (;;) { const now = Date.now(), n = progressGets.filter(g => now - g.at < 60000).length + apiGets.filter(t => now - t < 60000).length; if (n < 54) break; await sleep(1000); } apiGets.push(Date.now()); const j = await apiGet('/api/ui/events/' + E + '/progress'); if (!j || j.view !== 'manager' && j.view !== 'participant') throw Error('進行の取得に失敗: ' + JSON.stringify(j).slice(0, 120)); return j; };
 const writeGate = async () => { for (;;) { const now = Date.now(), n = served.filter(t => now - t < 60000).length; if (n < 24) break; await sleep(1000); } };
 const apiEstimate = async (E, data) => { await writeGate(); served.push(Date.now()); return apiPost('/api/ui/events/' + E + '/progress/estimates', data); };
 const apiRecord = async (E, data) => apiPost('/api/ui/events/' + E + '/progress/records', data);
 const row = (pj, title) => pj.rows.find(r => r.title === title);

 // ---- 画面操作・読取 ----
 const open = async (E, title = NAME) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const reopen = async (E, title = NAME) => { await page.goto('about:blank'); await open(E, title); };
 const waitAny = () => page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .live-record-bar,[data-ops-pane="progress"] .participant-progress'));
 const openTab = async (E, title) => { await reopen(E, title); await page.waitForSelector(TAB); await page.locator(TAB).click(); await waitAny(); if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } };
 const estBtn = t => page.locator(PANE + ' tbody[data-comparison-part]').filter({ has: page.locator('strong', { hasText: new RegExp('^' + t + '$') }) }).locator('[data-progress-estimate]');
 const modal = () => page.evaluate(() => {
  const d = document.querySelector('#dialog'); if (!d?.open) return { open: false };
  const q = s => d.querySelector(s), f = n => { const i = q('[name=' + n + ']'); return i ? { v: i.type === 'checkbox' ? i.checked : i.value, ph: i.placeholder || '', dis: i.disabled, ro: i.readOnly, inv: i.getAttribute('aria-invalid') } : null; };
  const fe = k => { const e = q('#pe-err-' + k); return e && !e.hidden ? e.textContent : ''; };
  const sub = q('#modal-submit'), can = q('#cancel');
  return { open: true, ds: d.dataset.progressEstimate ?? null, title: q('#dialog-title').textContent, text: q('#dialog-body').innerText, labels: [...d.querySelectorAll('#dialog-body label')].map(l => l.textContent), legend: q('legend')?.textContent ?? '', prep: f('Prep'), dur: f('Duration'), sh: f('Shorten'), min: f('Min'), err: q('#modal-error').textContent, fe: { prep: fe('prep'), duration: fe('duration'), min: fe('min') }, submit: sub.textContent, subDis: sub.disabled, cancelHidden: can.hidden, cancelDis: can.disabled, busy: q('#modal-form').getAttribute('aria-busy'), notice: q('.notice')?.textContent ?? '' };
 });
 const waitModal = async (pred, label) => { for (let n = 0; n < 200; n++) { const x = await modal(); if (pred(x)) return x; await sleep(50); } throw Error('待機がタイムアウト: ' + label + ' ' + JSON.stringify(await modal()).slice(0, 600)); };
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && t.style.display !== 'none' ? t.textContent : ''; });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });
 const SUBMIT = '#dialog #modal-submit'; let gMark = 0;
 const clickSubmit = async () => { await writeGate(); gMark = progressGets.length; const [req] = await Promise.all([page.waitForRequest(r => r.method() === 'POST' && ESTIMATES.test(new URL(r.url()).pathname), { timeout: 8000 }).catch(() => null), page.locator(SUBMIT).click()]); return req; };
 const openModal = async title => { await estBtn(title).click(); return waitModal(x => x.open && x.ds === '1', title + 'のモーダル'); };
 const closeModal = async () => { if ((await modal()).open) { const m = await modal(); if (m.cancelHidden) await page.locator(SUBMIT).click(); else await page.locator('#dialog #cancel').click(); await waitModal(x => !x.open, '閉じる'); } };
 const setF = async (name, value) => { const l = page.locator('#dialog [name=' + name + ']'); if (value === true || value === false) await l.setChecked(value); else await l.fill(value); };
 const bodyKeys = text => Object.keys(JSON.parse(text)).sort().join(',');
 const noPost = async (label, n0 = posts.length) => { await sleep(350); check(posts.length === n0, label); };
 const waitGet = async n => { for (let i = 0; i < 200 && progressGets.length <= n; i++) await sleep(50); await sleep(150); };
 const waitSaved = async title => { await page.waitForFunction(t => { const x = document.querySelector('#toast'); return x && x.style.display !== 'none' && x.textContent === '当日見積を保存しました（' + t + '）'; }, title); await waitGet(gMark); };
 const dbEst = (E, partId) => one('SELECT PrepSeconds, DurationSeconds FROM ProgressEstimates WHERE EventId = ? AND PartId = ?', E, partId);
 const dbPol = (E, partId) => one("SELECT AllowPrep, MinPrepSeconds, AllowDuration, MinDurationSeconds FROM EventShorteningPolicies WHERE EventId = ? AND PartId = ? AND Scope = 'Live'", E, partId);
 const dbState = E => one('SELECT RowVersion, PlanJson FROM EventProgressStates WHERE EventId = ?', E);
 const nOps = E => one("SELECT COUNT(*) AS n FROM ProgressOperations WHERE EventId = ? AND Kind = 'Estimate'", E).n;
 const origins = pj => JSON.stringify(pj.rows.map(r => r.points.map(p => p.original)));

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = sql.prepare('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?').get(ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const today = dayText(0);
 const EA = await mkEvent(NAME + 'A', today);
 const EB = await mkEvent(NAME + 'B', today);
 const EC = await mkEvent(NAME + 'C', today);
 const EP = await mkEvent(NAME + 'P', today, { keepAdmin: false });
 asAdmin();
 lap('準備');

 // ---- 1 実サーバー：曲の見積（空欄＝既定／0:00＝準備なし／秒）と短縮可否 ----
 await openTab(EA, NAME + 'A');
 let pj = await projection(EA);
 check(pj.view === 'manager' && pj.eventDay === true && pj.started === false && pj.rows.length === 4 && pj.rows[0].kind === 'opening' && pj.rows[0].estimable === false && pj.rows.slice(1).every(r => r.estimable === true), '（前提）実サーバーは管理者投影・未開始。開場は estimable:false、ほかの3行は true');
 check(await page.locator(PANE + ' [data-progress-estimate]').count() === 3 && await page.locator(PANE + ' tbody[data-comparison-part]').first().locator('[data-progress-estimate]').count() === 0, '「当日見積」は estimable な3行だけに有効で出て、開場の行には出ない');
 const orig0 = origins(pj);
 let m = await openModal('A');
 check(m.title === '当日見積・短縮可否' && m.text.includes('A。元の予定を残して当日の見積を変更します。') && m.labels.some(l => l.startsWith('準備時間')) && m.labels.some(l => l.startsWith('所要時間（演奏時間）')) && m.legend === '当日の短縮可否・最短時間' && m.labels.some(l => l.includes('準備を短縮可')) && m.labels.some(l => l.startsWith('最短準備時間')) && m.text.includes('演奏時間は短縮不可') && m.submit === '当日見積を保存', '曲のモーダル：準備時間・所要時間（演奏時間）・「準備を短縮可」・最短準備時間・「演奏時間は短縮不可」・「当日見積を保存」');
check(m.prep.v === '1:00' && m.prep.ph === '計画のまま' && m.prep.dis === false && m.dur.v === '3:00' && m.dur.ro === true && m.sh.v === false && m.min.dis === true && m.cancelHidden === false && !/模擬|デモ|ReadyLead|FixedAt|予定固定|通知/.test(m.text), '準備は現在の1:00（空欄にすると計画のまま）、演奏時間は readonly の3:00、短縮可否は未チェックで最短は入力不可。「（模擬）」・ReadyLead・FixedAt・通知を出さない');
 // 入力検査（POSTは出ない）
 let n0 = posts.length;
 await setF('Prep', 'abc'); await page.locator(SUBMIT).click(); m = await waitModal(x => x.fe.prep !== '', '準備の形式エラー');
 check(m.fe.prep.includes('準備時間は m:ss') && m.prep.inv === 'true' && m.err.includes('見積は保存していません') && m.open, '準備の形式エラーは項目別に出る（モーダルは開いたまま）');
 await noPost('形式エラーではPOSTを出さない', n0);
 await setF('Prep', '0:30'); await setF('Shorten', true); await setF('Min', '1:00'); await page.locator(SUBMIT).click(); m = await waitModal(x => x.fe.min !== '', '最短の超過エラー');
 check(m.fe.min === '最短時間は見積の時間以下にしてください。' && m.fe.prep === '' && m.min.dis === false, '最短準備が見積（0:30）を超えると、送る前に項目別のエラー');
 await setF('Min', ''); await page.locator(SUBMIT).click(); m = await waitModal(x => x.fe.min.includes('m:ss'), '最短の未入力');
 check(m.fe.min.includes('最短時間は m:ss') && true, '短縮可で最短が空ならエラー');
 await noPost('最短の検査でもPOSTを出さない', n0);
 // 保存1：準備 0:00（準備なし）・短縮不可
 await setF('Shorten', false); await setF('Prep', '0:00'); m = await modal();
 check(m.min.dis === true, '短縮可のチェックを外すと最短は入力不可に戻る');
 await clearToast(); const g0 = progressGets.length;
 let req = await clickSubmit(); let sent = JSON.parse(req.postData());
 await waitSaved('A'); await waitGet(g0);
 const stA = dbState(EA), planA = stA.PlanJson;
 check(bodyKeys(req.postData()) === KEYS && GUID.test(sent.operationId) && sent.expectedVersion === 0 && sent.partId === row(pj, 'A').partId && sent.prepSeconds === 0 && sent.durationSeconds === null && sent.shorten.allow === false && Object.keys(sent.shorten).sort().join() === 'allow,minSeconds', '保存1：6項目だけ。準備 0:00 は prepSeconds:0（準備なし）、曲の durationSeconds は null、短縮不可。expectedVersion は表示中のGETの版（0）');
 check((await modal()).open === false && progressGets.length > g0 && (await toastText()) === '当日見積を保存しました（A）', '成功は応答の検証後にトーストを出し、モーダルを閉じて、GETを取り直した');
 let est = dbEst(EA, row(pj, 'A').partId), pol = dbPol(EA, row(pj, 'A').partId);
 check(est.PrepSeconds === 0 && est.DurationSeconds === null && pol.AllowPrep === 0 && pol.AllowDuration === 0 && stA.RowVersion === 1, 'DB：ProgressEstimates は PrepSeconds=0・DurationSeconds=NULL、EventShorteningPolicies(Live) は AllowPrep=0・AllowDuration=0、版1');
 pj = await projection(EA);
 check(row(pj, 'A').prepInput === 0 && row(pj, 'A').prepSeconds === 0 && origins(pj) === orig0, '投影：準備の見積は0（prepInput:0）。当初計画（original）は変わらない');
 // 0 と 未入力 のちがい：再度開くと 0:00 が入り、空欄にして保存すると null（既定を使う）
 m = await openModal('A');
 check(m.prep.v === '0:00' && m.prep.ph === '計画のまま' && m.sh.v === false, '再度開くと準備は 0:00（空欄ではない＝準備なしが保存されている）');
 await setF('Prep', ''); await setF('Shorten', true); await setF('Min', '0:30');
 await clearToast(); req = await clickSubmit(); sent = JSON.parse(req.postData()); await waitSaved('A');
 check(sent.prepSeconds === null && sent.durationSeconds === null && sent.shorten.allow === true && sent.shorten.minSeconds === 30 && sent.expectedVersion === 1 && bodyKeys(req.postData()) === KEYS, '保存2：空欄は prepSeconds:null（計画のまま）で、0（準備なし）とはちがう。短縮可・最短30秒。expectedVersion は1');
 est = dbEst(EA, row(pj, 'A').partId); pol = dbPol(EA, row(pj, 'A').partId);
 check(est.PrepSeconds === null && est.DurationSeconds === null && pol.AllowPrep === 1 && pol.MinPrepSeconds === 30 && pol.AllowDuration === 0 && dbState(EA).RowVersion === 2, 'DB：PrepSeconds=NULL（継承）、AllowPrep=1・MinPrepSeconds=30・AllowDuration=0（曲は準備だけ）、版2');
 pj = await projection(EA); await sleep(300);
 m = await openModal('A');
check(m.prep.v === '1:00' && m.sh.v === true && m.min.v === '0:30' && m.min.dis === false, '再度開くと、準備は計画の1:00（見積がnullなので計画のまま）・短縮可・最短0:30が保存済みの値で出る');
 // 秒の入力（1:30）で保存3
 await setF('Prep', '1:30'); await setF('Shorten', false); await clearToast(); req = await clickSubmit(); sent = JSON.parse(req.postData()); await waitSaved('A');
 est = dbEst(EA, row(pj, 'A').partId); pol = dbPol(EA, row(pj, 'A').partId);
 check(sent.prepSeconds === 90 && est.PrepSeconds === 90 && pol.AllowPrep === 0 && dbState(EA).RowVersion === 3, '保存3：準備 1:30 は prepSeconds:90。短縮を外すと AllowPrep=0 に更新される（upsert）');
 lap('曲の見積');

 // ---- 2 進行（MC）：所要時間と短縮可否 ----
 pj = await projection(EA);
 const lat0 = JSON.stringify(row(pj, 'B').points.map(p => p.latest));
 m = await openModal('MC');
 check(m.prep === null && m.labels.some(l => l.startsWith('所要時間')) && !m.labels.some(l => l.includes('演奏時間')) && m.dur.v === '2:00' && m.dur.ro === false && m.dur.dis === false && m.labels.some(l => l.includes('所要時間を短縮可')) && m.labels.some(l => l.startsWith('最短時間')) && !m.text.includes('演奏時間は短縮不可'), '進行のモーダル：準備欄なし・所要時間（編集可）・「所要時間を短縮可」・最短時間');
 await setF('Duration', ''); await page.locator(SUBMIT).click(); m = await waitModal(x => x.fe.duration !== '', '所要時間の未入力');
 check(m.fe.duration.includes('所要時間は m:ss'), '所要時間が空ならエラー（0:00は可・空欄は不可）');
 n0 = posts.length; await setF('Duration', '0:10'); await setF('Shorten', true); await setF('Min', '2:00'); await page.locator(SUBMIT).click(); m = await waitModal(x => x.fe.min !== '', '進行の最短超過');
 check(m.fe.min === '最短時間は見積の時間以下にしてください。', '最短時間が所要時間（0:10）を超えるとエラー');
 await noPost('進行の入力エラーでもPOSTを出さない', n0);
 await setF('Min', '0:05'); await clearToast(); req = await clickSubmit(); sent = JSON.parse(req.postData()); await waitSaved('MC');
 const mcId = row(pj, 'MC').partId;
 est = dbEst(EA, mcId); pol = dbPol(EA, mcId);
 check(bodyKeys(req.postData()) === KEYS && sent.prepSeconds === null && sent.durationSeconds === 10 && sent.shorten.allow === true && sent.shorten.minSeconds === 5 && est.DurationSeconds === 10 && est.PrepSeconds === null && pol.AllowDuration === 1 && pol.MinDurationSeconds === 5 && pol.AllowPrep === 0, '進行の保存：prepSeconds:null・durationSeconds:10・短縮可（最短5秒）。DBは DurationSeconds=10・AllowDuration=1（進行は所要時間だけ）');
 const after = await projection(EA);
 const stEnd = dbState(EA);
 check(stEnd.PlanJson === planA && origins(after) === orig0 && JSON.stringify(row(after, 'B').points.map(p => p.latest)) !== lat0 && stEnd.RowVersion === after.version, '当初計画は不変（PlanJson・original）。最新計画（latest）だけが連鎖で前倒しされた');
 check(!one("SELECT 1 AS x FROM EventShorteningPolicies WHERE EventId = ? AND Scope = 'Plan'", EA) && one('SELECT COUNT(*) AS n FROM ProgressMarks WHERE EventId = ?', EA).n === 0, '事前計画（Plan）の方針と実績（ProgressMarks）は書かない');
 lap('進行の見積');

 // ---- 3 二重クリック（POSTは1回）・送信中は閉じられない・自動再取得は保留 ----
 pj = await projection(EA); await sleep(300);
 await openModal('B');
 await setF('Prep', '0:20');
 plan.push('delay'); n0 = posts.length; await clearToast();
 await page.locator(SUBMIT).dblclick();
 m = await waitModal(x => x.busy === 'true' && x.subDis === true && x.cancelDis === true, '送信中の表示');
 check(m.prep.dis === true && m.sh.dis === true, '送信中は送信・キャンセル・入力が無効（二重クリックでも1回）');
 await page.keyboard.press('Escape'); await sleep(200);
 check((await modal()).open === true, '送信中は Esc でも閉じない');
 const gBusy = progressGets.length; await sleep(600);
 check(progressGets.length === gBusy, '送信中は進行の自動再取得をしない');
 await waitSaved('B');
 check(posts.length === n0 + 1 && (await modal()).open === false, '二重クリックでもPOSTは1回。成功で閉じる');
 lap('二重クリック');

 // ---- 4 結果不明の再送（同じ operationId・同じ内容・二重保存なし） ----
 await openTab(EB, NAME + 'B');
 let pb = await projection(EB); await sleep(200);
 await openModal('A'); await setF('Prep', '0:45'); await setF('Shorten', true); await setF('Min', '0:15');
 plan.push('passThenAbort'); n0 = posts.length; await clearToast(); const ops0 = nOps(EB);
 await clickSubmit();
 m = await waitModal(x => x.submit === '結果を確認して再送する' && x.subDis === false, '結果不明');
 const lostText = posts[posts.length - 1].text;
 check(posts.length === n0 + 1 && m.err.includes('通信できませんでした。') && m.err.includes('保存されたかどうかを確認できません') && m.notice.includes('同じ操作番号・同じ内容で再送します') && m.prep.dis === true && !/保存しました/.test(await toastText()), '通信失敗（サーバーは保存済み）：成功とは表示せず「結果を確認して再送する」を出し、入力は固定');
 check(nOps(EB) === ops0 + 1 && dbState(EB).RowVersion === pb.version + 1, '（前提）サーバーは1回保存している');
 const sentLost = JSON.parse(lostText);
 const leak = await page.evaluate(ids => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v])) + '\n' + window.name + '\n' + document.title; return { op: dom.includes(ids[0]) || rest.includes(ids[0]), part: rest.includes(ids[1]) }; }, [sentLost.operationId, sentLost.partId]);
 check(!leak.op && !leak.part && !logs.some(l => l.includes(sentLost.operationId) || l.includes(sentLost.partId)), '結果不明の間も、操作IDはDOM（属性を含む）・URL・storage・window.name・consoleに残らない。partIdもURL・storage・window.name・consoleに残らない');
 n0 = posts.length; await clearToast();
 const respR = page.waitForResponse(r => r.request().method() === 'POST' && ESTIMATES.test(new URL(r.url()).pathname));
 await clickSubmit(); const rj = await (await respR).json(); await waitSaved('A');
 check(posts.length === n0 + 1 && posts[posts.length - 1].text === lostText && rj.replayed === true && rj.operationId === sentLost.operationId && nOps(EB) === ops0 + 1 && dbState(EB).RowVersion === pb.version + 1, '再送は同じ operationId・同じ内容で1回だけ。replayed:true は同じ成功扱いで、二重保存なし（版・操作記録は増えない）');
 // 要求が届かなかった通信失敗→再送で実際に保存（replayed:false）
 pb = await projection(EB); await sleep(200);
 await openModal('MC'); await setF('Duration', '1:00');
 plan.push('abort'); n0 = posts.length; await clearToast(); await clickSubmit();
 await waitModal(x => x.submit === '結果を確認して再送する', '結果不明2');
 const abortText = posts[posts.length - 1].text;
 check(dbState(EB).RowVersion === pb.version, '（前提）届かなかった要求はサーバーに保存されていない');
 const resp2 = page.waitForResponse(r => r.request().method() === 'POST' && ESTIMATES.test(new URL(r.url()).pathname));
 await clickSubmit(); const j2 = await (await resp2).json(); await waitSaved('MC');
 check(posts[posts.length - 1].text === abortText && j2.replayed === false && j2.operationId === JSON.parse(abortText).operationId && dbState(EB).RowVersion === pb.version + 1, '届かなかった要求の再送は同じ operationId・同じ内容で、実際に1回だけ保存される');
 // 500・502・503・形式違いの200・JSONでない200・別の操作IDを返す200・版がずれた200 は結果不明のまま。解決は同じ内容の再送だけ
 pb = await projection(EB); await sleep(200);
 await openModal('B'); await setF('Prep', '0:10');
 const bodies = new Set(); n0 = posts.length; await clearToast();
 const bogus = [['500', { status: 500, body: { error: 'x' } }, 'サーバーでエラーが発生しました。'], ['502', { status: 502, body: { error: 'x' } }, 'サーバーの応答を確認できませんでした。'], ['503', { status: 503, body: { error: 'x' } }, 'サーバーが一時的に利用できません。'], ['形式違いの200', { status: 200, body: { ok: true } }, 'サーバーの応答を確認できませんでした。'], ['JSONでない200', { status: 200, body: 'not json' }, 'サーバーの応答を確認できませんでした。'], ['別の操作IDを返す200', { status: 200, body: { operationId: crypto.randomUUID(), version: pb.version + 1, replayed: false } }, 'サーバーの応答を確認できませんでした。'], ['操作IDも版も違う200', { status: 200, body: { operationId: 'x', version: 99, replayed: false } }, 'サーバーの応答を確認できませんでした。']];
 for (const [label, act, text] of bogus) {
  plan.push(act); await clickSubmit();
  m = await waitModal(x => x.submit === '結果を確認して再送する' && x.subDis === false && x.err.includes(text), label); bodies.add(posts[posts.length - 1].text);
  check(m.err.includes('見積が保存されたかどうかを確認できません') && !/保存しました/.test(await toastText()) && m.open, label + '：成功と表示せず、結果不明として「結果を確認して再送する」を出す');
 }
 check(bodies.size === 1 && posts.length === n0 + bogus.length && bodyKeys([...bodies][0]) === KEYS && dbState(EB).RowVersion === pb.version, '結果不明の再送は毎回同じ operationId・同じ内容（自動再送はしない：POST ' + (posts.length - n0) + '回）。サーバーの保存は増えていない');
 const resp3 = page.waitForResponse(r => r.request().method() === 'POST' && ESTIMATES.test(new URL(r.url()).pathname));
 await clickSubmit(); const j3 = await (await resp3).json(); await waitSaved('B');
 check(j3.operationId === JSON.parse([...bodies][0]).operationId && j3.replayed === false && dbState(EB).RowVersion === pb.version + 1, '最後は本物の応答で成功する（同じ操作番号）');
 lap('結果不明・再送');

 // ---- 5 既知の失敗の注入（偽の成功を出さず、個別の文言） ----
 pb = await projection(EB); await sleep(200);
 const opsSeen = new Set(), verB = dbState(EB).RowVersion;
 const editable = [
  ['400 body', { status: 400, body: { error: 'x', code: 'body' } }, x => x.err === '入力を受け付けられませんでした。見積は保存していません。'],
  ['400 prepSeconds', { status: 400, body: { error: 'x', code: 'prepSeconds' } }, x => x.fe.prep.includes('準備時間は m:ss') && x.prep.inv === 'true'],
  ['400 durationSeconds', { status: 400, body: { error: 'x', code: 'durationSeconds' } }, x => x.fe.duration.includes('所要時間は m:ss')],
  ['400 minSeconds', { status: 400, body: { error: 'x', code: 'minSeconds' } }, x => x.fe.min.includes('最短時間が見積の時間を超えている')],
  ['400 range', { status: 400, body: { error: 'x', code: 'range' } }, x => x.err.includes('以降の予定が日時の範囲を超える')],
  ['400 コードなし', { status: 400, body: { error: 'x' } }, x => x.err === '入力を受け付けられませんでした。見積は保存していません。'],
  ['403', { status: 403, body: { error: 'x' } }, x => x.err.includes('この操作を行う権限がありません。ログインし直してください。')],
  ['429', { status: 429, body: { error: 'x' } }, x => x.err.includes('操作が多すぎます。しばらく待ってから（1分ほど後に）もう一度お試しください。')],
  ['409 operationId', { status: 409, body: { error: 'x', code: 'operationId' } }, x => x.err.includes('操作番号が重複しました。')],
 ];
 await openModal('B');
 for (const [label, act, ok] of editable) {
  plan.push(act); await clearToast(); const p0 = posts.length; await clickSubmit();
  m = await waitModal(x => x.subDis === false && x.busy !== 'true' && x.err !== '', label); opsSeen.add(JSON.parse(posts[posts.length - 1].text).operationId);
  check(posts.length === p0 + 1 && ok(m) && m.submit === '当日見積を保存' && m.open && !/保存しました/.test(await toastText()), label + '：個別の文言を出し、成功とは表示しない（入力は編集可のまま）');
  if (label === '429') forget(/progress\/estimates$/);
 }
 check(opsSeen.size === editable.length && dbState(EB).RowVersion === verB, '定まった失敗の後は新しい operationId で送り（再利用しない）、サーバーの保存は増えていない');
 await closeModal();
 const stale = [
  ['404', { status: 404, body: { error: 'x' } }, 'このイベントを操作できなくなりました。見積は保存していません。'],
  ['422', { status: 422, body: { error: 'x' } }, '進行の計画を計算できないため保存できません。'],
  ['409 versionChanged', { status: 409, body: { error: 'x', code: 'versionChanged', currentVersion: 99 } }, '他の操作で進行の状態が更新されました。見積は保存していません。最新の状態を表示します。'],
  ['409 partChanged', { status: 409, body: { error: 'x', code: 'partChanged' } }, 'この行は当初計画にありません'],
  ['409 partLocked', { status: 409, body: { error: 'x', code: 'partLocked' } }, '開場・終了済みの行・演奏開始済みの曲の見積は変更できません。'],
  ['409 notEventDay', { status: 409, body: { error: 'x', code: 'notEventDay' } }, '開催日の操作期間外です。'],
 ];
 for (const [label, act, text] of stale) {
  await openModal('B'); plan.push(act); const g1 = progressGets.length, p0 = posts.length; await clearToast(); await clickSubmit();
  m = await waitModal(x => x.submit === '閉じる', label);
  check(posts.length === p0 + 1 && m.err.includes(text) && m.cancelHidden === true && m.prep.dis === true && !/保存しました/.test(await toastText()), label + '：個別の案内を出し、閉じるだけにする（自動再送しない）');
  await waitGet(g1); check(progressGets.length > g1, label + '：最新の状態を取得した');
  await page.locator(SUBMIT).click(); await waitModal(x => !x.open, label + 'を閉じる');
 }
 check(dbState(EB).RowVersion === verB, '409・404・422 の注入でもサーバーの保存は増えていない');
 lap('失敗の注入');

 // ---- 6 実際の競合：古い表示のまま保存 → 実サーバーが409 ----
 // 6-1 versionChanged：別セッション（API）が先に見積を保存
 const st1 = await projection(EC);
 mode = { status: 200, body: st1 }; await openTab(EC, NAME + 'C'); await sleep(250);
 const ap = await apiEstimate(EC, { operationId: crypto.randomUUID(), expectedVersion: st1.version, partId: row(st1, 'MC').partId, prepSeconds: null, durationSeconds: 100, shorten: { allow: false, minSeconds: 100 } });
 check(ap.status() === 200, '（前提）別セッションが先に見積を保存した');
 await openModal('A'); await setF('Prep', '0:40'); n0 = posts.length;
 const respV = page.waitForResponse(r => r.request().method() === 'POST' && ESTIMATES.test(new URL(r.url()).pathname));
 await clickSubmit(); const rv = await respV; const vj = await rv.json();
 mode = null;
 m = await waitModal(x => x.submit === '閉じる', '実409 versionChanged');
 check(rv.status() === 409 && vj.code === 'versionChanged' && posts.length === n0 + 1 && m.err.includes('他の操作で進行の状態が更新されました') && !one('SELECT 1 AS x FROM ProgressEstimates WHERE EventId = ? AND PartId = ?', EC, row(st1, 'A').partId), '古い版で保存すると実サーバーが409 versionChanged（POSTは1回・再送しない・保存されない）');
 await page.locator(SUBMIT).click(); await waitModal(x => !x.open, '閉じる');
 // 6-2 partLocked：版は最新だが、画面は A を estimable として表示している（応答の差し替え）。実際には A は演奏開始済み
 let cur = await projection(EC), guard = 0;
 while (guard++ < 8) { const r = await apiRecord(EC, { operationId: crypto.randomUUID(), expectedVersion: cur.version, partId: cur.nextAction.partId, point: cur.nextAction.point }); if (r.status() !== 200) throw Error('記録に失敗 ' + r.status()); cur = await projection(EC); if (row(cur, 'A').status === 'performing') break; }
 check(row(cur, 'A').status === 'performing' && row(cur, 'A').estimable === false, '（前提）実サーバーでは曲Aは演奏開始済み（estimable:false）');
 const lockedView = JSON.parse(JSON.stringify(cur)); row(lockedView, 'A').estimable = true;
 mode = { status: 200, body: lockedView }; await openTab(EC, NAME + 'C'); await sleep(250);
 await openModal('A'); await setF('Prep', '0:40'); n0 = posts.length;
 const respL = page.waitForResponse(r => r.request().method() === 'POST' && ESTIMATES.test(new URL(r.url()).pathname));
 await clickSubmit(); const rl = await respL; const lj = await rl.json();
 m = await waitModal(x => x.submit === '閉じる', '実409 partLocked');
 mode = null;
 check(rl.status() === 409 && lj.code === 'partLocked' && posts.length === n0 + 1 && m.err.includes('開場・終了済みの行・演奏開始済みの曲の見積は変更できません。'), '演奏開始済みの曲の見積は実サーバーが409 partLocked（版は最新。保存されない）');
 await page.locator(SUBMIT).click(); await waitModal(x => !x.open, '閉じる');
 lap('実際の競合');

 // ---- 7 入口の出る条件・無効条件 ----
 // 7-1 estimable:false の行（応答の差し替え）には入口を出さない
 await openTab(EA, NAME + 'A'); const base7 = await projection(EA);
 const alt = JSON.parse(JSON.stringify(base7)); alt.rows.find(r => r.title === 'MC').estimable = false;
 mode = { status: 200, body: alt }; await openTab(EA, NAME + 'A'); await sleep(250);
 check(await estBtn('MC').count() === 0 && await estBtn('A').count() === 1 && await estBtn('B').count() === 1, 'estimable:false の行には「当日見積」を出さない');
 mode = null;
 // 7-2 編集中・他のダイアログ中は無効（理由を title へ）
 await openTab(EA, NAME + 'A');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#edit-event').click(); await page.waitForSelector('#commit-edit');
 await page.locator(ADMIN).click(); await sleep(250);
 check(await page.locator(PANE + ' [data-progress-estimate]').evaluateAll(bs => bs.length === 3 && bs.every(b => b.disabled && b.title.includes('編集中は当日見積を変更できません。'))), '編集中は「当日見積」が無効（理由を表示）');
 n0 = posts.length; await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] [data-progress-estimate]').click()); await sleep(250);
 check((await modal()).open === false, '編集中は（プログラムから押しても）モーダルが開かない');
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 await page.locator(ADMIN).click(); await sleep(250);
 check(await page.locator(PANE + ' [data-progress-estimate]').evaluateAll(bs => bs.length === 3 && bs.every(b => !b.disabled)), '編集を終えると有効に戻る');
 await page.evaluate(() => { const d = document.querySelector('#dialog'); if (d && !d.open) d.showModal(); });
 await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] [data-progress-estimate]').click()); await sleep(250);
 check((await modal()).ds === null, '他のダイアログを開いている間は見積のモーダルを開かない');
 await page.evaluate(() => { const d = document.querySelector('#dialog'); if (d?.open) d.close(); });
 await noPost('入口の無効条件ではPOSTを出さない', n0);
 // 7-3 参加者表示・一般の参加者には入口なし
 await page.locator(TAB).click();
 check(await page.locator(PANE + ' [data-progress-estimate]').count() === 0, '管理者の「当日進行」のタブには「当日見積」を出さない');
 await page.locator(ADMIN).click();
 asNormal(); await openTab(EP, NAME + 'P');
 check(await page.locator(PANE + ' [data-progress-estimate]').count() === 0 && await page.locator(PANE + ' [data-progress-view]').count() === 0, '一般の参加者（非管理者）には「当日見積」も表示切替も出さない');
 asAdmin();
 lap('入口・無効条件');

 // ---- 8 401（最後。再ログイン案内でモーダルを閉じる）・非残存・幅 ----
 await openTab(EA, NAME + 'A'); await sleep(250);
 for (const w of [390, 1440]) {
  await page.setViewportSize({ width: w, height: 800 }); await sleep(250);
  const toggle = page.locator('#show-progress-plan'); // スマートフォン幅では詳細比較は開閉式（開いてから押す）
  if (await toggle.isVisible() && await toggle.getAttribute('aria-expanded') === 'false') await toggle.click();
  m = await openModal('A');
  const fit = await page.evaluate(() => { const d = document.querySelector('#dialog'), r = d.getBoundingClientRect(), s = document.querySelector('#modal-submit').getBoundingClientRect(); return { dlg: r.left >= 0 && r.right <= innerWidth + 1, hs: d.scrollWidth <= d.clientWidth + 1, page: document.documentElement.scrollWidth <= innerWidth + 1, sub: s.right <= innerWidth + 1 && s.width > 0 }; });
  check(fit.dlg && fit.hs && fit.page && fit.sub, '幅' + w + 'px：モーダルは画面に収まり、横にはみ出さない（送信ボタンも見える）');
  await closeModal();
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await sleep(250);
 await openModal('A'); await setF('Prep', '0:50');
 const stored = await page.evaluate(() => JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v]), n: window.name }));
 const dlgHtml = await page.locator('#dialog').evaluate(d => d.outerHTML);
 check(secret.length > 0 && secret.every(x => !dlgHtml.includes(x)) && !/data-operation|data-part|data-point/.test(dlgHtml) && !/progress|estimate|operation|見積/i.test(stored), 'モーダルに氏名・メール・操作ID・partIdの属性を出さず、端末ストレージ・window.nameにも残さない');
 plan.push({ status: 401, body: { error: 'x' } }); n0 = posts.length; await clearToast(); await clickSubmit();
 await waitModal(x => !x.open, '401でモーダルを閉じる');
 check(posts.length === n0 + 1 && !/保存しました/.test(await toastText()), '401：成功とは表示せず、モーダルを閉じて再ログインへ（保存していない）');
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 check(!logs.some(l => /operationId|expectedVersion|progress\/estimates|当日見積/.test(l)), '見積の内容をconsoleへ出さない');
 check(posts.every(p => p.method === 'POST' && (/\/progress\/(estimates|records)$/.test(p.path)) && p.search === '') && posts.filter(p => /estimates$/.test(p.path)).every(p => bodyKeys(p.text) === KEYS), '画面が出した書込みはすべて POST …/progress/estimates（クエリなし・6項目だけ）。記録のPOSTは検査用APIだけ');
 check(progressGets.every(g => g.search === ''), '進行のGETは常にクエリなし');
 lap('401・非残存・幅');

 // ---- 9 demo：製品APIを呼ばない ----
 reference.on('request', r => { const u = new URL(r.url()); if (/\/progress(\/|\?|$)/.test(u.pathname) || u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption');
 if (await reference.locator('[data-demo=u1]').count()) await reference.locator('[data-demo=u1]').click();
 await reference.waitForSelector('.stats,tbody tr');
 await reference.evaluate(() => { location.hash = '#/events/' + db.events[0].Id; });
 await reference.waitForSelector('.event-tabs');
 await reference.waitForTimeout(800);
 check(demoHits.length === 0 && await reference.evaluate(() => typeof window.SemEventView === 'undefined'), 'demo配置は製品APIを呼ばず、製品のイベント詳細UIも読み込まない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （進行のGET ' + progressGets.length + '・画面からの書込みPOST ' + posts.filter(p => /estimates$/.test(p.path)).length + '・合成データだけ）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(当日見積) モーダル=' + await pick('#dialog[open] #dialog-body') + ' / エラー=' + await pick('#dialog[open] #modal-error') + ' / 進行パネル=' + await pick('[data-ops-pane="progress"] .live-record-bar') + ' / トースト=' + await pick('#toast'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
