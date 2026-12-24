'use strict';
// 当日進行の記録UI（WP20 PR⑧）の実ブラウザー検査。SEM_FOCUSED_PROGRESS_RECORD=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id}/progress と POST …/progress/records）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。サーバー側は変更していない。
// 管理者表示の「時刻を記録」を実際に押し、開場→曲（準備あり／準備0）→進行→終了まで記録して、画面・応答のmarks・投影が一致することを確かめる。
// 開催日は「JSTの今日」でシードする（JST 0時の前後90秒は待つ）。通信失敗・5xx・形式違いの200・409・403／404／429 などは page.route で注入し、偽の成功表示が出ないことを確かめる。
// 確認できること／できないことは docs/ui/EVENT-PROGRESS-CONNECTION.ja.md の「PR⑧：記録UI」に記す。
const crypto = require('node:crypto');
const NAME = '合成記録進行センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="progress"]', ADMIN = '[data-ops-tab="progress-admin"]', PANE = '[data-ops-pane="progress"]';
const BTN = PANE + ' #advance-progress', NOTE = PANE + ' #record-status';
const RECORDS = /\/api\/ui\/events\/[^/]+\/progress\/records$/;

async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('当日進行の記録UI: 開場→曲→進行→終了の記録・二重クリック・結果不明の再送・409・失敗の注入・編集中／参加者表示／モーダル中の無効・トークン／ID非残存・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);

 // ---- JSTの今日（0時の前後90秒は待つ） ----
 const jstNow = () => Date.now() + 9 * 3600000;
 for (;;) { const m = jstNow() % 86400000; if (m > 90000 && m < 86400000 - 90000) break; await sleep(5000); }
 const dayText = offset => new Date(jstNow() + offset * 86400000).toISOString().slice(0, 10);

 // ---- 記録（progress の GET・記録POST・画面のログ） ----
 const progressGets = [], logs = [], demoHits = [], posts = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && /\/api\/ui\/events\/[^/]+\/progress$/.test(u.pathname)) progressGets.push({ at: Date.now(), search: u.search }); });
 page.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() !== 'GET' && /\/progress(\/|$)/.test(u.pathname)) posts.push({ method: r.method(), path: u.pathname, search: u.search, text: r.postData() }); });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- GETの差し替え（null＝本物へ通す）と、記録POSTの注入（先頭から1回ずつ消費。空なら本物へ通す） ----
 let mode = null; const plan = [];
 await page.route('**/api/ui/events/*/progress', async route => {
  if (route.request().method() !== 'GET' || !mode) return route.fallback();
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });
 await page.route('**/api/ui/events/*/progress/records', async route => {
  const act = plan.shift();
  if (!act || act === 'pass') return route.fallback();
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { await route.fetch(); return route.abort('failed'); } // サーバーは記録したが応答が届かない
  if (act === 'delay') { await sleep(1200); return route.fallback(); }
  return route.fulfill({ status: act.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof act.body === 'string' ? act.body : JSON.stringify(act.body ?? { error: 'x' }) });
 });

 // ---- 合成データ ----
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
 // 進行のGETはユーザー別60回/分。画面の取得とテスト側の取得を合わせて数え、余裕を持って待つ（実サーバーの流量制限に当てない）。
 const apiGets = [];
 const projection = async E => { for (;;) { const now = Date.now(), n = progressGets.filter(g => now - g.at < 60000).length + apiGets.filter(t => now - t < 60000).length; if (n < 54) break; await sleep(1000); } apiGets.push(Date.now()); const j = await apiGet('/api/ui/events/' + E + '/progress'); if (!j || j.view !== 'manager' && j.view !== 'participant') throw Error('進行の取得に失敗: ' + JSON.stringify(j).slice(0, 120)); return j; };
 const actuals = pj => { const m = new Map(); for (const r of pj.rows ?? []) for (const p of r.points) m.set(r.partId + '|' + p.point, p.actual); return m; };

 // ---- 画面操作・読取 ----
 const open = async (E, title = NAME) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const reopen = async (E, title = NAME) => { await page.goto('about:blank'); await open(E, title); };
 const waitAny = () => page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .live-record-bar,[data-ops-pane="progress"] .participant-progress'));
 const openTab = async (E, title) => { await reopen(E, title); await page.waitForSelector(TAB); await page.locator(TAB).click(); await waitAny(); if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } };
 const hm = ms => new Date(ms).toLocaleTimeString('ja-JP', { timeZone: 'Asia/Tokyo', hour: '2-digit', minute: '2-digit', second: '2-digit' });
 const pointLabel = (kind, p) => p === 'PrepStart' ? '準備開始' : p === 'Start' ? (kind === 'song' ? '演奏開始' : '進行開始') : (kind === 'song' ? '演奏終了' : '終了');
 const view = () => page.evaluate(() => {
  const pane = document.querySelector('[data-ops-pane="progress"]'), b = pane?.querySelector('#advance-progress'), n = pane?.querySelector('#record-status');
  const t = document.querySelector('#toast');
  return { has: !!b, dis: b?.disabled ?? null, label: b?.textContent ?? null, note: n?.textContent ?? null, role: n?.getAttribute('role') ?? null, next: pane?.querySelector('#next-record')?.textContent ?? null, toast: t && t.style.display !== 'none' ? t.textContent : '', actual: [...(pane?.querySelectorAll('.actual-time') ?? [])].map(x => x.textContent) };
 });
 const clearToast = () => page.evaluate(() => { const t = document.querySelector('#toast'); if (t) { t.style.display = 'none'; t.textContent = ''; } });
 const waitView = async (pred, label) => { for (let n = 0; n < 200; n++) { const x = await view(); if (pred(x)) return x; await sleep(50); } throw Error('待機がタイムアウト: ' + label + ' ' + JSON.stringify(await view())); };

 const kindOf = (pj, m) => { const r = pj.rows.find(x => x.partId === m.partId); return r.title + ':' + m.point; };
 const nextText = pj => '次の記録：' + (pj.nextAction ? pj.nextAction.label : pj.rows.length ? '全パートの終了を記録済み' : '記録するパートがありません');
 const waitNext = async pj => { await page.waitForFunction(t => document.querySelector('[data-ops-pane="progress"] #next-record')?.textContent === t, nextText(pj)); await sleep(120); };
 const clickBtn = async () => { const [req] = await Promise.all([page.waitForRequest(r => r.method() === 'POST' && RECORDS.test(new URL(r.url()).pathname), { timeout: 8000 }).catch(() => null), page.locator(BTN).click()]); return req; };
 const KEYS = 'expectedVersion,operationId,partId,point';
 const bodyKeys = text => Object.keys(JSON.parse(text)).sort().join(',');
 const noPost = async (label, n0 = posts.length) => { await sleep(350); check(posts.length === n0, label); };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = sql.prepare('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?').get(ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const today = dayText(0);
 const EA = await mkEvent(NAME + 'A', today);
 const EB = await mkEvent(NAME + 'B', today);
 const EP = await mkEvent(NAME + 'P', today, { keepAdmin: false });
 asAdmin();
 lap('準備');

 // ---- 1 実サーバー：開場→曲（準備あり／準備0）→進行→終了まで UI から記録する ----
 await openTab(EA, NAME + 'A');
 let pj = await projection(EA);
 check(pj.view === 'manager' && pj.eventDay === true && pj.canRecord === true && pj.nextAction !== null && pj.started === false, '（前提）実サーバーは管理者投影・開催日・未開始・記録可能');
 let v = await view();
 check(v.has && v.dis === false && v.label === '時刻を記録' && v.note === '' && v.next === nextText(pj), '「時刻を記録」は有効で、「次の記録：…」は投影の nextAction.label（' + v.next + '）');
 check(!/記録は未接続|模擬/.test(await page.locator(PANE).evaluate(p => p.innerText)), '「未接続」「（模擬）」を出さない');
 const shapes = []; let step = 0, twoMarks = 0, lastMarks = 0, totalMarks = 0, guard = 0;
 let before = pj;
 for (;;) {
  if (before.nextAction === null || guard++ > 20) break;
  await waitNext(before);
  const g0 = progressGets.length, n0 = posts.length;
  await clearToast();
  const respP = page.waitForResponse(r => r.request().method() === 'POST' && RECORDS.test(new URL(r.url()).pathname));
  const req = await clickBtn();
  const res = await respP;
  step++;
  const sent = JSON.parse(req.postData()), got = await res.json();
  if (res.status() !== 200) console.log('診断 status=' + res.status() + ' 要求=' + JSON.stringify({ ...sent, operationId: sent.operationId.length }) + ' 応答=' + JSON.stringify(got));
  check(res.status() === 200 && bodyKeys(req.postData()) === KEYS && sent.partId === before.nextAction.partId && sent.point === before.nextAction.point && sent.expectedVersion === before.version && /^[0-9a-f-]{36}$/.test(sent.operationId), '記録' + step + '：送るのは operationId・expectedVersion・partId・point の4つだけ（時刻なし）で、表示中の nextAction と version と一致');
  const after = await projection(EA);
  const b4 = actuals(before), af = actuals(after), added = [...af].filter(([k, x]) => x !== null && b4.get(k) === null).map(([k, x]) => [k, x]);
  const resKeys = got.marks.map(m => m.partId + '|' + m.point).sort().join(','), serverKeys = added.map(x => x[0]).sort().join(',');
  check(got.replayed === false && got.version === before.version + 1 && resKeys === serverKeys && got.marks.every(m => af.get(m.partId + '|' + m.point) === m.at) && posts.length === n0 + 1, '記録' + step + '：応答の marks（' + got.marks.map(m => m.point).join('+') + '）が投影の新しい実績と一致し、POSTは1回');
  if (got.marks.length === 2) { twoMarks++; check(got.marks[0].at === got.marks[1].at, '記録' + step + '：連鎖の2点は同じ時刻'); }
  totalMarks += got.marks.length; shapes.push(got.marks.map(m => kindOf(before, m)).join('+'));
  await page.waitForFunction(n => document.querySelector('#toast')?.style.display !== 'none' && document.querySelector('#toast').textContent.startsWith('時刻を記録しました（'), null);
  const kinds = Object.fromEntries(after.rows.map(r => [r.partId, r]));
  const tt = (await view()).toast;
  check(tt.includes(hm(Date.parse(got.marks[0].at))) && got.marks.every(m => tt.includes(kinds[m.partId].title + ' ' + pointLabel(kinds[m.partId].kind, m.point))) && tt.endsWith('）'), '記録' + step + '：トースト「' + tt + '」は記録した点名とサーバー時刻（JST）');
  await waitNext(after);
  check(progressGets.length > g0, '記録' + step + '：成功の後にGETを取り直した');
  v = await view();
  check(v.actual.includes(hm(Date.parse(got.marks[0].at))) && v.next === nextText(after), '記録' + step + '：画面の実績の列にサーバー時刻が出て、次の記録が更新された');
  if (after.nextAction === null) lastMarks = got.marks.length;
  before = after;
 }
 check(step >= 7 && twoMarks >= 3 && shapes.includes('B:Start') && shapes.includes('MC:End+B:PrepStart') && lastMarks === 1, '最後まで記録した（' + shapes.join(' / ') + ' / ' + step + '回・連鎖の2点 ' + twoMarks + '回・準備0の曲は準備開始が前の終了と同時で、演奏開始は単独・最後は1点だけ）');
 pj = await projection(EA);
 check(pj.rows.every(r => r.points.every(p => p.actual !== null)) && pj.rows.every(r => r.status === 'done') && totalMarks === pj.rows.reduce((n, r) => n + r.points.length, 0), '全点の実績がサーバーにあり、画面から記録した点の数と一致（重複なし）');
 v = await view();
 check(v.dis === true && v.label === '時刻を記録' && v.note.includes('全パートの終了を記録済みです。') && v.next === '次の記録：全パートの終了を記録済み', '全完了：ボタンは無効で理由を表示');
 { const n0 = posts.length; await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #advance-progress').click()); await noPost('全完了の後に（プログラムから）押してもPOSTは出ない', n0); }
 lap('実サーバーの記録');

 // ---- 2 二重クリック・結果不明の再送・失敗の注入（記録途中のイベントB） ----
 await openTab(EB, NAME + 'B');
 pj = await projection(EB);
 await waitNext(pj);
 // 2-1 二重クリックでPOSTは1回（送信中はボタン無効・「記録しています。」）
 plan.push('delay');
 let n0 = posts.length;
 await clearToast();
 await page.locator(BTN).dblclick();
 await waitView(x => x.dis === true && x.note.includes('記録しています。'), '送信中の表示');
 check(true, '送信中はボタンが無効で「記録しています。」を表示');
 await page.waitForFunction(() => document.querySelector('#toast')?.style.display !== 'none' && document.querySelector('#toast').textContent.startsWith('時刻を記録しました（'));
 check(posts.length === n0 + 1, '二重クリックでもPOSTは1回');
 pj = await projection(EB); await waitNext(pj);
 // 2-2 サーバーは記録したが応答が届かない：結果不明→「結果を確認する」→同じ operationId・同じ内容で再送→replayed:true
 const before2 = await projection(EB);
 plan.push('passThenAbort'); n0 = posts.length; await clearToast();
 await clickBtn();
 await waitView(x => x.label === '結果を確認する', '結果不明');
 v = await view();
 const lostBody = posts[posts.length - 1].text;
 check(posts.length === n0 + 1 && v.dis === false && v.note.includes('通信できませんでした。') && v.note.includes('記録されたかどうかを確認できません') && v.role === 'alert' && !/時刻を記録しました/.test(v.toast), '通信失敗（サーバーは記録済み）：成功とは表示せず「結果を確認する」を出す');
 const mid = await projection(EB);
 check(mid.version === before2.version + 1, '（前提）サーバーは1回記録している');
 // 非残存：結果不明の間も、操作ID・partIdをDOM・URL・storage・window.name・consoleへ出さない
 const sentLost = JSON.parse(lostBody);
 const leak = await page.evaluate(ids => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v])) + '\n' + window.name + '\n' + document.title; return { op: dom.includes(ids[0]) || rest.includes(ids[0]), part: rest.includes(ids[1]) }; }, [sentLost.operationId, sentLost.partId]);
 check(!leak.op && !leak.part && !logs.some(l => l.includes(sentLost.operationId) || l.includes(sentLost.partId)), '操作IDはDOM（属性を含む）・URL・storage・window.name・consoleに残らない。partIdもURL・storage・window.name・consoleに残らない（比較表の既存の data-comparison-part 属性（PR⑦）を除く）');
 await clearToast(); n0 = posts.length;
 const respR = page.waitForResponse(r => r.request().method() === 'POST' && RECORDS.test(new URL(r.url()).pathname));
 await clickBtn(); const rr = await respR; const rj = await rr.json();
 check(posts.length === n0 + 1 && posts[posts.length - 1].text === lostBody && rj.replayed === true && rj.operationId === sentLost.operationId, '「結果を確認する」は同じ operationId・同じ内容で1回だけ再送し、replayed:true');
 await page.waitForFunction(() => document.querySelector('#toast')?.style.display !== 'none' && document.querySelector('#toast').textContent.startsWith('時刻を記録しました（'));
 const after2 = await projection(EB);
 check(after2.version === mid.version && actuals(after2).size === actuals(mid).size && [...actuals(after2)].every(([k, x]) => actuals(mid).get(k) === x), 'replayed は同じ成功扱い：二重記録なし（版・実績は不変）');
 await waitNext(after2); v = await view();
 check(v.label === '時刻を記録' && v.dis === false && v.note === '', '成功の後は通常の「時刻を記録」に戻る');
 // 2-3 要求がサーバーへ届かない通信失敗→同じ内容を再送→実際に記録（replayed:false）
 const before3 = await projection(EB);
 plan.push('abort'); n0 = posts.length; await clearToast(); await clickBtn();
 await waitView(x => x.label === '結果を確認する', '結果不明2');
 const abortBody = posts[posts.length - 1].text;
 check((await projection(EB)).version === before3.version, '（前提）届かなかった要求はサーバーに記録されていない');
 const resp3 = page.waitForResponse(r => r.request().method() === 'POST' && RECORDS.test(new URL(r.url()).pathname));
 await clickBtn(); const j3 = await (await resp3).json();
 check(posts[posts.length - 1].text === abortBody && j3.replayed === false && j3.operationId === JSON.parse(abortBody).operationId && (await projection(EB)).version === before3.version + 1, '届かなかった要求の再送は同じ operationId・同じ内容で、実際に1回だけ記録される');
 await waitNext(await projection(EB));
 // 2-4 500・形式違いの200・別の操作IDを返す200・5xx は結果不明のまま（成功を出さない）。解決は同じ内容の再送だけ
 await clearToast();
 const bodies = new Set(); n0 = posts.length;
 for (const [label, act, text] of [['500', { status: 500, body: { error: 'x' } }, 'サーバーでエラーが発生しました。'], ['形式違いの200', { status: 200, body: { ok: true } }, 'サーバーの応答を確認できませんでした。'], ['JSONでない200', { status: 200, body: 'not json' }, 'サーバーの応答を確認できませんでした。'], ['別の操作IDを返す200', { status: 200, body: { operationId: crypto.randomUUID(), version: 9, marks: [], replayed: false } }, 'サーバーの応答を確認できませんでした。'], ['502', { status: 502, body: { error: 'x' } }, 'サーバーの応答を確認できませんでした。']]) {
  plan.push(act); await clickBtn();
  await waitView(x => x.label === '結果を確認する' && x.dis === false, label);
  v = await view(); bodies.add(posts[posts.length - 1].text);
  check(v.note.includes(text) && v.note.includes('記録されたかどうかを確認できません') && !/時刻を記録しました/.test(v.toast), label + '：成功と表示せず、結果不明として「結果を確認する」を出す');
 }
 check(bodies.size === 1 && posts.length === n0 + 5 && bodyKeys([...bodies][0]) === KEYS, '結果不明の再送は毎回同じ operationId・同じ内容（自動再送はしない：POST ' + (posts.length - n0) + '回）');
 const before4 = await projection(EB), resp4 = page.waitForResponse(r => r.request().method() === 'POST' && RECORDS.test(new URL(r.url()).pathname));
 await clickBtn(); const j4 = await (await resp4).json();
 check(j4.operationId === JSON.parse([...bodies][0]).operationId && (await projection(EB)).version === before4.version + 1, '最後は本物の応答で成功する（同じ操作番号）');
 await waitNext(await projection(EB));
 lap('結果不明・再送');

 // 2-5 既知の失敗：偽の成功を出さず、個別の文言を出して通常の「時刻を記録」へ戻る（次は新しい operationId）
 const known = [
  ['400', { status: 400, body: { error: 'x', code: 'body' } }, '入力を受け付けられませんでした。時刻は記録していません。', false],
  ['401以外の403', { status: 403, body: { error: 'x' } }, 'この操作を行う権限がありません。ログインし直してください。', false],
  ['404', { status: 404, body: { error: 'x' } }, 'このイベントを操作できなくなりました。時刻は記録していません。', true],
  ['422', { status: 422, body: { error: 'x' } }, '進行の計画を計算できないため記録できません。', true],
  ['429', { status: 429, body: { error: 'x' } }, '操作が多すぎます。しばらく待ってから（1分ほど後に）もう一度お試しください。', false],
  ['409 versionChanged', { status: 409, body: { error: 'x', code: 'versionChanged', currentVersion: 99 } }, '他の操作で記録が進みました。最新の状態を表示します。', true],
  ['409 stateChanged', { status: 409, body: { error: 'x', code: 'stateChanged' } }, '他の操作で記録が進みました。最新の状態を表示します。', true],
  ['409 timeReversed', { status: 409, body: { error: 'x', code: 'timeReversed' } }, 'サーバー時刻が既存の記録より前です。時刻を確認してください。', true],
  ['409 notEventDay', { status: 409, body: { error: 'x', code: 'notEventDay' } }, '開催日の操作期間外です。', true],
  ['409 operationId', { status: 409, body: { error: 'x', code: 'operationId' } }, '操作番号が重複しました。時刻は記録していません。', true],
 ];
 const verBefore = (await projection(EB)).version, opsSeen = new Set();
 const curB = await projection(EB);
 for (const [label, act, text, refetch] of known) {
  await waitNext(curB);
  plan.push(act); const g0 = progressGets.length; await clearToast(); const p0 = posts.length; await clickBtn();
  await waitView(x => x.dis === false && x.label === '時刻を記録' && x.note !== '', label);
  v = await view(); opsSeen.add(JSON.parse(posts[posts.length - 1].text).operationId);
  check(posts.length === p0 + 1 && v.note.includes(text) && !/時刻を記録しました/.test(v.toast) && v.role === 'alert', label + '：「' + v.note.slice(0, 40) + '…」を出し、成功とは表示しない');
  if (refetch) { await sleep(300); check(progressGets.length > g0, label + '：最新の状態を取り直した（自動の再送はしない）'); }
  if (label === '429') forget(/progress\/records$/);
 }
 check(opsSeen.size === known.length && (await projection(EB)).version === verBefore, '既知の失敗の後は新しい operationId で送り（再利用しない）、サーバーの記録は増えていない');
 lap('失敗の注入');

 // 2-6 実際の競合：別セッション（API）が先に記録 → 古い表示のまま押すと実サーバーが409 versionChanged → 案内して取り直す
 const stale = await projection(EB);
 mode = { status: 200, body: stale }; await reopen(EB, NAME + 'B'); await page.locator(TAB).click(); await waitAny(); if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } await waitNext(stale);
 const other = await apiPost('/api/ui/events/' + EB + '/progress/records', { operationId: crypto.randomUUID(), expectedVersion: stale.version, partId: stale.nextAction.partId, point: stale.nextAction.point });
 check(other.status() === 200, '（前提）別セッションが先に記録した');
 const srv = await projection(EB);
 n0 = posts.length; await clearToast();
 const respC = page.waitForResponse(r => r.request().method() === 'POST' && RECORDS.test(new URL(r.url()).pathname));
 await clickBtn(); const rc = await respC; const cj = await rc.json();
 check(rc.status() === 409 && cj.code === 'versionChanged' && posts.length === n0 + 1, '古い版で押すと実サーバーが409 versionChanged（POSTは1回・再送しない）');
 mode = null;
 await waitView(x => x.note.includes('他の操作で記録が進みました。最新の状態を表示します。'), '競合の案内');
 await waitNext(srv);
 v = await view();
 check(!/時刻を記録しました/.test(v.toast) && (await projection(EB)).version === srv.version && v.dis === false, '競合は案内して最新の状態へ取り直し、こちらの記録は作らない');
 const after6 = await projection(EB); await waitNext(after6);

 // 2-7 操作期間外（canRecord:false）の投影：次の記録は表示するがボタンは無効（理由を表示）
 mode = { status: 200, body: { ...after6, canRecord: false } }; await reopen(EB, NAME + 'B'); await page.locator(TAB).click(); await waitAny(); if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } await sleep(250);
 v = await view();
 check(v.has && v.dis === true && v.note.includes('開催日の操作期間外のため記録できません。') && v.next === nextText(after6), 'canRecord:false（操作期間外）はボタン無効で理由を表示');
 n0 = posts.length; await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #advance-progress').click()); await noPost('操作期間外では（プログラムから）押してもPOSTは出ない', n0);
 mode = null;
 lap('競合・期間外');

 // ---- 3 無効になる条件：編集中・他のモーダル中・参加者表示・一般の参加者 ----
 await openTab(EB, NAME + 'B'); await waitNext(await projection(EB));
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#edit-event').click(); await page.waitForSelector('#commit-edit');
 await page.locator(ADMIN).click(); await sleep(250);
 v = await view();
 check(v.dis === true && v.note.includes('編集中は記録できません。'), '編集中は「時刻を記録」が無効（理由を表示）');
 n0 = posts.length; await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #advance-progress').click()); await noPost('編集中に（プログラムから）押してもPOSTは出ない', n0);
 await page.locator('[data-event-tab="main"]').click(); await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 await page.locator(ADMIN).click(); await sleep(250);
 v = await view();
 check(v.dis === false && v.note === '', '編集を終えると有効に戻る');
 await page.evaluate(() => { const d = document.querySelector('#dialog'); if (d && !d.open) d.showModal(); });
 n0 = posts.length; await page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #advance-progress').click()); await noPost('他のモーダル（ダイアログ）を開いている間は押してもPOSTは出ない', n0);
 await page.evaluate(() => { const d = document.querySelector('#dialog'); if (d?.open) d.close(); });
 await page.locator(TAB).click();
 check(await page.locator(PANE + ' #advance-progress').count() === 0 && await page.locator(PANE + ' .live-record-bar').count() === 0, '管理者の「当日進行」のタブには記録ボタンを出さない');
 await page.locator(ADMIN).click();
 await asNormalOpen(EP);
 async function asNormalOpen(E) { asNormal(); await openTab(E, NAME + 'P'); }
 check(await page.locator(PANE + ' #advance-progress').count() === 0 && await page.locator(PANE + ' [data-progress-view]').count() === 0, '一般の参加者には記録ボタンも切替も出さない');
 asAdmin();
 lap('無効条件');

 // ---- 4 トークン・個人情報・storage ----
 await openTab(EB, NAME + 'B');
 const paneHtml = await page.locator(PANE).evaluate(p => p.outerHTML);
 const stored = await page.evaluate(() => JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v]), n: window.name }));
 check(secret.length > 0 && secret.every(x => !paneHtml.includes(x)) && !/data-operation|data-part|data-point|data-record/.test(paneHtml) && !/progress|operation|record/i.test(stored), '進行パネルに氏名・メール・操作ID・partIdの属性を出さず、端末ストレージ・window.nameにも残さない');
 check(!logs.some(l => /operationId|expectedVersion|progress\/records|時刻を記録/.test(l)), '記録の内容をconsoleへ出さない');
 check(posts.every(p => p.method === 'POST' && /\/progress\/records$/.test(p.path) && p.search === '' && bodyKeys(p.text) === KEYS), '画面が出した書込みはすべて POST …/progress/records（クエリなし・4項目だけ）');
 check(progressGets.every(g => g.search === ''), '進行のGETは常にクエリなし');
 lap('非残存');

 // ---- 5 demo：製品APIを呼ばない ----
 reference.on('request', r => { const u = new URL(r.url()); if (/\/progress(\/|\?|$)/.test(u.pathname) || u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption');
 if (await reference.locator('[data-demo=u1]').count()) await reference.locator('[data-demo=u1]').click();
 await reference.waitForSelector('.stats,tbody tr');
 await reference.evaluate(() => { location.hash = '#/events/' + db.events[0].Id; });
 await reference.waitForSelector('.event-tabs');
 await reference.waitForTimeout(800);
 check(demoHits.length === 0 && await reference.evaluate(() => typeof window.SemEventView === 'undefined'), 'demo配置は製品APIを呼ばず、製品のイベント詳細UIも読み込まない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （進行のGET ' + progressGets.length + '・画面からの記録POST ' + posts.length + '・合成データだけ）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(当日進行 記録) 進行パネル=' + await pick('[data-ops-pane="progress"]') + ' / 記録ボタン=' + await pick('#advance-progress') + ' / 注記=' + await pick('#record-status') + ' / トースト=' + await pick('#toast'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
