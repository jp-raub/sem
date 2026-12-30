'use strict';
// 当日進行の管理者表示UI（WP20 PR⑦）の実ブラウザー検査。SEM_FOCUSED_PROGRESS_ADMIN=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id}/progress と記録・当日見積API）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。サーバー側は変更していない。
// 管理者表示の描画の検査（記録・当日見積・短縮案の承認の動作はそれぞれ progress-record／estimate／shortening-browser.cjs が検査する）。実サーバーの状態は、テスト側が記録API・当日見積APIで進め、管理者表示が投影と一致することを確認する（画面からのPOSTは一度も出ない）。
// 開催日は「JSTの今日」でシードする（JST 0時の前後90秒は待つ）。遅延段階・短縮案の細かい表示・失敗の注入は page.route で投影を差し替え、Date.now を固定して厳密に確かめる。
// 確認できること／できないことは docs/ui/EVENT-PROGRESS-CONNECTION.ja.md の「PR⑦：管理者表示UI」に記す。
const clickRetryProgress = require('./retry-progress-helper.cjs');
const crypto = require('node:crypto');
const NAME = '合成管理者進行センチネル';
const ME = 'synthetic-user';
const TAB = '[data-ops-tab="progress"]', ADMIN = '[data-ops-tab="progress-admin"]', PANE = '[data-ops-pane="progress"]';

async function body({ page, context, reference, base, check, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('当日進行の参加者表示UI: タブの位置・キー操作・状態/カウントダウン/健康表示・失敗時・再取得の間隔と停止・demo・トークン非残存（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);

 // ---- JSTの今日（0時の前後90秒は待つ） ----
 const jstNow = () => Date.now() + 9 * 3600000;
 for (;;) { const m = jstNow() % 86400000; if (m > 90000 && m < 86400000 - 90000) break; await sleep(5000); }
 const dayText = offset => new Date(jstNow() + offset * 86400000).toISOString().slice(0, 10);

 // ---- 記録（progress の GET・POST・画面のログ） ----
 const progressGets = [], logs = [], demoHits = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && /\/api\/ui\/events\/[^/]+\/progress$/.test(u.pathname)) progressGets.push({ at: Date.now(), path: u.pathname, search: u.search }); });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => {
  const real = Date.now.bind(Date), m = /^fix:(-?\d+)/.exec(window.name || '');
  window.__fix = m ? Number(m[1]) : null; window.__skew = 0; window.__hidden = false; window.__csp = [];
  Date.now = () => window.__fix !== null ? window.__fix : real() + window.__skew;
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => window.__hidden });
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => (window.__hidden ? 'hidden' : 'visible') });
  document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI));
 });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 // ---- progress GET の差し替え。null＝本物へ通す。{status, body}＝応答を返す。'abort'＝通信失敗 ----
 let mode = null, routed = 0;
 // fix()〜応答の差し替え(mode)の間に届いた読取は、差し替えが済むまで保留する（古い応答で描画され、再取得の間隔(5秒)内と見なされて読取が来なくなるのを防ぐ）
 let hold = null, sinceFix = null;
 const releaseHold = () => { if (hold) { const h = hold; hold = null; clearTimeout(h.t); h.resolve(); } };
 await page.route('**/api/ui/events/*/progress', async route => {
  if (route.request().method() !== 'GET' || !mode) return route.fallback();
  routed++;
  if (hold) await hold.promise;
  if (mode === 'abort') return route.abort('failed');
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });

 // ---- 合成データ ----
 const mkEvent = async (title, day, { opens = null, rows = true, at = '12:00:00', keepAdmin = false } = {}) => {
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: day + 'T' + at + '+09:00', opensAt: opens ? day + 'T' + opens + '+09:00' : null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  if (created.status() !== 200 && created.status() !== 201) throw Error('イベントの用意に失敗 ' + created.status() + ' ' + await created.text());
  const E = (await created.json()).id;
  run('DELETE FROM EventNotificationSettings WHERE EventId = ?', E); // このスクリプトは「あなたへの通知」タブの検査ではない。旧方式（行なし）にしてタブ列を従来どおりにする
  if (!keepAdmin) run('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?', E, ME); // 作成者は担当管理者になるため、参加者として見る event では外す
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t, prep) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: prep, icon: null, parts: [D['Vo']] });
  const list = rows ? [song('k0', 'A', 60), { key: 'k1', kind: 'Transition', title: 'MC', durationSeconds: 120 }, song('k2', 'B', 0)] : [];
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: list, deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status());
  return E;
 };
 const assign = async (E, title, user) => run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT p.Id FROM SongParts p JOIN Songs s ON s.Id = p.SongId WHERE p.EventId = ? AND s.Title = ?)', user, (await apiGet('/api/ui/events/' + E)).phaseId, E, title);
 const projection = async E => apiGet('/api/ui/events/' + E + '/progress');

 // ---- 記録（POST が1つも出ないことの確認用）。ブラウザー（page）が出した進行系の書込み要求だけを数える（テスト側の apiPost は数えない） ----
 const posts = [];
 page.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() !== 'GET' && /\/progress(\/|$)/.test(u.pathname)) posts.push(r.method() + ' ' + u.pathname); });

 // ---- 画面操作・読取 ----
 const open = async (E, title = NAME) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const reopen = async (E, title = NAME) => { await page.goto('about:blank'); await open(E, title); };
 const tabs = () => page.evaluate(() => [...document.querySelectorAll('.event-tabs [role=tab]')].map(b => (b.dataset.eventTab ? 'event:' + b.dataset.eventTab : b.dataset.groupTab ? 'group:' + b.dataset.groupTab : 'ops:' + b.dataset.opsTab) + ':' + b.getAttribute('aria-selected')));
 const paneText = () => page.locator(PANE).evaluate(p => p.innerText.replace(/\s+/g, ' ').trim());
 const waitAdmin = () => page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .live-record-bar'));
 const waitAny = () => page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .live-record-bar,[data-ops-pane="progress"] .participant-progress'));
 const openTab = async (E, title) => { await reopen(E, title); await page.waitForSelector(TAB); await page.locator(TAB).click(); await waitAny(); if (await page.locator(ADMIN).count()) { await page.locator(ADMIN).click(); await waitAny(); } };
 const hm = ms => new Date(ms).toLocaleTimeString('ja-JP', { timeZone: 'Asia/Tokyo', hour: '2-digit', minute: '2-digit', second: '2-digit' });
 const dayOf = ms => new Date(ms).toLocaleDateString('ja-JP', { timeZone: 'Asia/Tokyo' });
 const tl = ms => page.evaluate(t => new Date(t).toLocaleString('ja-JP', { timeZone: 'Asia/Tokyo', hour12: false }), ms);
 const dur = n => n >= 3600 ? Math.floor(n / 3600) + ':' + String(Math.floor(n / 60) % 60).padStart(2, '0') + ':' + String(n % 60).padStart(2, '0') : Math.floor(n / 60) + ':' + String(n % 60).padStart(2, '0');
 const sev = ms => ms <= 0 ? 'none' : ms < 60000 ? 'low' : ms < 300000 ? 'medium' : 'high';
 const delayText = ms => { if (ms <= 0) return ''; const t = Math.ceil(ms / 1000); return (t < 60 ? t + '秒' : Math.floor(t / 60) + '分' + String(t % 60).padStart(2, '0') + '秒') + '遅れ'; };
 const pointLabel = (kind, p) => p === 'PrepStart' ? '準備開始' : p === 'Start' ? (kind === 'song' ? '演奏開始' : '進行開始') : (kind === 'song' ? '演奏終了' : '終了');
 const STATUS = { waiting: '未開始', prep: '準備中', performing: '進行中', running: '進行中', done: '完了' };
 const S = n => n * 1000;
 // デスクトップ幅では開閉ボタンは非表示（mockのCSS）。状態の確認のため、要素へ直接 click を送る
 const clickPlan = () => page.evaluate(() => document.querySelector('[data-ops-pane="progress"] #show-progress-plan').click());

 // 画面の管理者表示を、比較しやすい形で読む
 const snap = () => page.evaluate(() => {
  const pane = document.querySelector('[data-ops-pane="progress"]'); if (!pane) return null;
  const q = (s, r = pane) => r.querySelector(s), txt = (s, r = pane) => q(s, r)?.textContent ?? null;
  return {
   persp: [...document.querySelectorAll('.event-tabs [data-ops-tab^="progress"]')].map(b => b.dataset.opsTab + ':' + b.getAttribute('aria-selected') + ':' + b.textContent),
   health: (q('.schedule-health')?.className ?? '') + '|' + txt('.schedule-health strong'),
   bar: { count: (txt('.live-record-bar .tiny.muted') || '').replace(/^[^／]*／\s*/, ''), now: txt('.live-now'), h2: txt('.live-record-bar h2'), next: txt('#next-record'), dis: q('#advance-progress')?.disabled, label: txt('#advance-progress'), note: txt('#record-status'), cls: q('#advance-progress')?.className },
   plan: {
    expanded: q('#show-progress-plan')?.getAttribute('aria-expanded'), btn: txt('#show-progress-plan'), h3: txt('.progress-planning h3'), caption: txt('table.time-comparison caption'), heads: [...pane.querySelectorAll('table.time-comparison thead th')].map(h => h.textContent),
    parts: [...pane.querySelectorAll('tbody[data-comparison-part]')].map(g => {
     const est = g.querySelector('[data-progress-estimate]');
     return { id: g.dataset.comparisonPart, cls: g.className, title: g.querySelector('.comparison-part strong').textContent, subs: [...g.querySelectorAll('.comparison-part > small')].map(x => x.textContent), badge: g.querySelector('.comparison-controls .badge').textContent, est: est ? { dis: est.disabled, text: est.textContent } : null,
      rows: [...g.querySelectorAll('tr')].map(tr => { const tds = tr.querySelectorAll('td'), tag = tr.querySelector('.record-delay'); return { label: tr.querySelector('th[scope=row]').textContent, init: tds[0].textContent, latest: tds[1].firstChild.textContent, revised: tds[1].classList.contains('revised-plan'), act: tds[2].textContent, actClass: tds[2].className, level: tr.dataset.delayLevel, delay: tag.hidden ? '' : tag.textContent }; }) };
    }) },
   alert: { hidden: q('.current-part-alert')?.hidden, text: txt('.current-part-alert'), role: q('.current-part-alert')?.getAttribute('role') },
   prop: { sum: [...pane.querySelectorAll('.buffer-proposal-summary span')].map(s => s.textContent), rows: [...pane.querySelectorAll('.live-buffer-table tbody tr')].map(tr => [...tr.children].map(c => c.textContent)), empty: txt('.buffer-proposal-empty'), notice: !!q('.live-buffer-proposal .notice'), dis: q('#approve-live-buffer')?.disabled, label: txt('#approve-live-buffer'), note: txt('#approve-status'), h3: txt('.live-buffer-proposal h3') },
   audit: { summary: txt('.progress-audit-note h4'), text: txt('.progress-audit-note p'), n: pane.querySelectorAll('.progress-audit-note p').length },
   participant: !!q('.participant-progress'), text: pane.innerText,
  };
 });

 // 実サーバーの投影（管理者）から、画面の期待値を作る
 const expected = (pj, sched) => {
  const fmt = ms => (dayOf(ms) === dayOf(sched) ? '' : dayOf(ms) + ' ') + hm(ms);
  const rows = pj.rows, curRow = rows.find(r => r.status !== 'done'), act = pj.nextAction;
  const parts = rows.map(r => ({
   id: r.partId, cls: [r.status === 'done' ? 'completed-part' : r.status === 'waiting' ? '' : 'active-part', r === curRow ? 'current-part-emphasis' : ''].filter(Boolean).join(' '), title: r.title,
   subs: (r.kind === 'song' ? [r.artist] : []).concat([r.kind === 'song' ? '準備 ' + dur(r.prepSeconds) + ' ／ 演奏 ' + dur(r.lengthSeconds) : '所要 ' + dur(r.lengthSeconds)]),
   badge: STATUS[r.status], est: r.estimable ? { dis: false, text: '当日見積' } : null,
   rows: r.points.map(p => { const d = Date.parse(p.latest) - Date.parse(p.original); return { label: pointLabel(r.kind, p.point), init: fmt(Date.parse(p.original)), latest: fmt(Date.parse(p.latest)), revised: p.latest !== p.original, act: p.actual ? fmt(Date.parse(p.actual)) : '未記録', actClass: 'time actual-time', level: sev(d), delay: delayText(d), stage: r === curRow && act?.partId === r.partId && act.point === p.point && !p.actual }; }),
  }));
  return { parts, curRow, act };
 };
 // 画面と投影の一致。現在の行の次の記録点だけは、端末時計による予定超過分が加わりうるため、画面の段階・文言をそのまま採る（段階と文言の整合は遅延段階の検査で厳密に見る）。
 const compareAdmin = async (label, pj, sched) => {
  const s = await snap(), e = expected(pj, sched), done = pj.rows.filter(r => r.status === 'done').length;
  for (const [i, p] of e.parts.entries()) for (const [j, r] of p.rows.entries()) if (r.stage) { const got = s.plan.parts[i]?.rows[j]; if (got) { r.level = got.level; r.delay = got.delay; } }
  const wantParts = e.parts.map(p => ({ ...p, rows: p.rows.map(({ stage, ...x }) => x) })), gotParts = JSON.stringify(s.plan.parts), wantText = JSON.stringify(wantParts);
  if (gotParts !== wantText) { const i = [...gotParts].findIndex((c, k) => c !== wantText[k]); console.log('差分 画面=' + gotParts.slice(Math.max(0, i - 120), i + 120) + '\n     期待=' + wantText.slice(Math.max(0, i - 120), i + 120)); }
  check(gotParts === wantText, label + '：比較表（パート・記録点・当初／最新計画・実績・状態）が投影と一致');
  check(s.bar.count === done + ' / ' + pj.rows.length + ' 完了' && s.bar.h2 === (e.act ? e.curRow.title : pj.rows.length ? 'イベント完了' : 'タイムパートなし') && s.bar.next === '次の記録：' + (e.act ? e.act.label : pj.rows.length ? '全パートの終了を記録済み' : '記録するパートがありません'), label + '：N/M完了・現在のパート名・「次の記録：…」が投影（nextAction.label）と一致（' + s.bar.count + ' / ' + s.bar.next + '）');
  check(s.health.startsWith('schedule-health ' + (pj.health.deltaMs > 60000 ? 'behind' : 'on-time') + ' '), label + '：健康表示が投影と一致');
  return s;
 };

 // ---- 差し替え（応答を作る）。管理者の投影を、行の指定から作る。rows は配列、または基準時刻を受け取る関数 ----
 const R = (kind, id, title, status, pts, x = {}) => ({ kind, id, title, status, pts, prep: kind === 'song' ? (x.prep ?? 60) : null, len: x.len ?? 120, artist: x.artist ?? '', shorten: x.shorten ?? null });
 let fixed = Date.now();
 const T = () => fixed;
 const fakeM = (Tn, skew, o) => {
  const iso = ms => new Date(ms).toISOString(), rows = typeof o.rows === 'function' ? o.rows(Tn) : o.rows, cur = rows.find(r => r.status !== 'done');
  const names = r => r.kind === 'song' ? ['PrepStart', 'Start', 'End'] : ['Start', 'End'];
  const apiRows = rows.map(r => ({ partId: r.id, kind: r.kind, title: r.title, artist: r.artist, icon: '', status: r.status, prepSeconds: r.prep, lengthSeconds: r.len, prepInput: null, points: names(r).map((n, i) => ({ point: n, original: iso(r.pts[i][0]), latest: iso(r.pts[i][1]), actual: r.pts[i][2] == null ? null : iso(r.pts[i][2]) })), shorten: r.shorten, estimable: r.kind !== 'opening' && r.status !== 'done' }));
  let stage = null; if (cur) { const i = cur.pts.findIndex(p => p[2] == null); stage = { i, name: names(cur)[i] }; }
  const nextAction = o.nextAction !== undefined ? o.nextAction : cur ? { partId: cur.id, point: stage.name, label: o.label ?? '準備開始', also: null } : null;
  const idx = cur ? rows.indexOf(cur) : -1, nx = idx >= 0 ? rows[idx + 1] : null;
  const current = cur ? { kind: cur.kind, partId: cur.id, title: cur.title, phase: cur.status, target: iso(cur.pts[stage.i][1]), targetKind: stage.name } : null;
  const delta = o.delta ?? 0;
  return {
   view: 'manager', serverNow: iso(Tn + skew), eventDay: true, started: o.started ?? true, version: 3, health: { deltaMs: delta, behind: delta > 0 }, current,
   next: nx ? { kind: nx.kind, partId: nx.id, title: nx.title, prepStart: nx.kind === 'song' ? iso(nx.pts[0][1]) : null, start: iso(nx.pts[nx.kind === 'song' ? 1 : 0][1]), end: iso(nx.pts.at(-1)[1]) } : null,
   mine: [], rows: apiRows, nextAction, canRecord: !!nextAction, target: o.target === undefined ? iso(Tn + 3600000) : o.target,
   proposal: o.proposal ?? { token: 'a'.repeat(64), target: iso(Tn + 3600000), delaySeconds: 0, absorbedSeconds: 0, remainingSeconds: 0, cuts: [] },
  };
 };
 const mkProp = (Tn, delay, remaining, cuts, target = Tn + 3600000) => ({ token: 'b'.repeat(64), target: new Date(target).toISOString(), delaySeconds: delay, absorbedSeconds: delay - remaining, remainingSeconds: remaining, cuts });
 const fix = async () => { releaseHold(); let resolve; const promise = new Promise(r => { resolve = r; }); hold = { promise, resolve, t: setTimeout(releaseHold, 1500) }; sinceFix = routed; fixed += 20000; await page.evaluate(t => { window.name = 'fix:' + t; window.__fix = t; }, fixed); };
 const reload = async (settle = 120) => { releaseHold(); const before = sinceFix ?? routed; sinceFix = null; await page.locator('[data-event-tab="main"]').click(); await page.locator((await page.locator(ADMIN).count()) ? ADMIN : TAB).click(); for (let t0 = Date.now(); routed === before; await sleep(20)) if (Date.now() - t0 > 3000) return false; /* 間隔内の読取が先に済み、再取得されなかった。呼び出し側がやり直す */ await sleep(settle);  if (await page.locator(ADMIN).count() && await page.locator(ADMIN).getAttribute('aria-selected') !== 'true') await page.locator(ADMIN).click(); return true; };
 // 時計を進め・応答を差し替えて再読込する。読取が来なければ（古い応答で描画された）時計を進めて最初からやり直す
 const reshow = async (build, settle) => { for (let n = 0; n < 4; n++) { await fix(); mode = build(); if (await reload(settle)) return; } throw new Error('進行のGETが4回続けて来ない'); };
 const showM = async (o, skew = 0) => { await reshow(() => ({ status: 200, body: fakeM(T(), skew, o) })); await page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .live-record-bar') && !document.querySelector('#retry-progress')); await sleep(60); };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const today = dayText(0);
 const E = await mkEvent(NAME, today, { opens: '11:30:00', keepAdmin: true });
 const E_EARLY = await mkEvent(NAME + 'E', today, { at: '00:01:00', keepAdmin: true });
 const E_PART = await mkEvent(NAME + 'P', today);
 const E_MGR = await mkEvent(NAME + 'M', today, { keepAdmin: true });
 run('INSERT OR IGNORE INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?, ?, ?)', E_MGR, ME, new Date().toISOString()); // 全体管理者でなくても担当管理者なら管理者投影になる
 const sched = Date.parse(today + 'T12:00:00+09:00');
 asAdmin();
 lap('準備');

 // ---- 1 実サーバー：未開始の管理者表示（骨格・文言・位置・無効ボタン） ----
 progressGets.length = 0;
 await openTab(E);
 const t1 = await tabs();
 check(t1.join(',') === 'ops:progress:false,event:main:false,event:roster:false,event:checkin:false,ops:progress-admin:true,event:manage:false,ops:messages:false,group:other:false', '管理者のタブ列は「進行状況」「タイムテーブル」「参加者情報」「チェックイン」「進行管理（選択中）」「イベント管理」「参加者への通知」「その他管理項目」の順: ' + t1.join(','));
 let pj = await projection(E);
 check(pj.view === 'manager' && pj.eventDay === true && pj.started === false && pj.current?.phase === 'waiting', '（前提）実サーバーは管理者投影・開催日・未開始');
 let s = await compareAdmin('未開始', pj, sched);
 check(s.persp.join(',') === 'progress:false:進行状況,progress-admin:true:進行管理' && !s.participant, '管理者には「当日進行」「当日進行（管理）」の2つのタブ（切替ボタンはない。管理のタブを選ぶと管理者表示・aria-selected）');
 check(await page.locator(PANE).evaluate(p => [...p.children].filter(c => c.id !== 'auto-refresh-bar').map(c => c.id || c.className.split(' ')[0]).join(',')) === 'schedule-health,live-record-bar,live-buffer-proposal,show-progress-plan,progress-planning', '管理者表示の並びはmockと同じ（健康表示・記録バー・短縮案・「予実・時間管理を表示」・当日タイムテーブル）');
 check(s.bar.dis === false && s.bar.label === '時刻を記録' && s.bar.cls === 'primary' && s.bar.note === '', '「時刻を記録」は有効（PR⑧で接続。未接続の注記は出さない）。記録のPOSTは progress-record-browser.cjs が検査する');
 check(s.plan.h3 === '当日タイムテーブル' && s.plan.heads.join(',') === 'タイムパート,記録点,当初計画,最新計画,実績' && s.plan.caption === '記録点ごとに計画と実績を比較。最新計画は当日の見積を反映します。' && s.plan.btn === '予実・時間管理を表示' && s.plan.expanded === 'false', '当日タイムテーブル（table.time-comparison）の見出し・caption・開閉ボタン（aria-expanded=false）');
 check(s.plan.parts.length === 4 && s.plan.parts[0].est === null && s.plan.parts.slice(1).every(p => p.est?.dis === false && p.est.text === '当日見積'), '当日見積ボタンは estimable な各行（開場を除く）にあり、有効（PR⑨で接続。押したときの動作は progress-estimate-browser.cjs が検査する）');
 check(s.prop.dis === true && s.prop.label === 'この提案を承認' && s.prop.note === '承認できる短縮案がありません。' && s.prop.empty === '現在は短縮が必要な遅れがありません。' && s.prop.sum.join('|') === '終了目標 ' + await tl(Date.parse(pj.proposal.target)) + '|遅れ 0:00|吸収可能 0:00|残る遅れ 0:00' && !s.prop.notice && s.prop.h3 === '巻き・バッファ短縮の最新提案', '遅れがないときの短縮案：空の文言「現在は短縮が必要な遅れがありません。」・承認は無効');
 check(s.audit.summary === '進行操作の監査' && s.audit.text === '監査ログはイベント詳細の「監査」で確認できます。' && s.audit.n === 1, '「進行操作の監査」は案内だけ');
 check(!/模擬|デモ|ReadyLead|FixedAt|予定固定|通知/.test(s.text) && await page.locator('.operations-clock,#ops-clock,#offer-buffers,#ops-compose,#ops-evaluate').count() === 0 && await page.locator('[data-ops-tab="messages"][id$="-messages-tab"]').count() === 1, 'デモ日時帯・「（模擬）」・ReadyLead／FixedAt の注記・mockの模擬通知操作・旧「短縮を提案」ボタンを出さない（通知タブは製品の「参加者への通知」だけ。WP25 PR④）');
 check(await page.locator(PANE + ' button:not([disabled]):not(.auto-refresh-switch)').evaluateAll(bs => bs.map(b => b.dataset.progressView || b.dataset.progressEstimate && 'estimate' || b.id).join(',')) === 'advance-progress,show-progress-plan,estimate,estimate,estimate', '押せるのは開閉・記録・当日見積だけ（承認は無効。切替ボタンはない）');
 // 無効のボタンは強制クリック・キーでも何も送らない
 for (const sel of ['#approve-live-buffer']) await page.locator(PANE + ' ' + sel).first().click({ force: true, timeout: 1500 }).catch(() => {});
 await page.locator(PANE + ' #approve-live-buffer').focus().catch(() => {}); await page.keyboard.press('Enter'); await page.keyboard.press('Space');
 await sleep(300);
 check(posts.length === 0, '無効ボタン（承認）を（強制クリック・キーで）押しても書込み要求は一切出ない');
 check(progressGets.length >= 1 && progressGets.every(g => g.search === '' && g.path === '/api/ui/events/' + E + '/progress'), '進行のGETはクエリなし・1か所だけ');
 lap('未開始');

 // ---- 2 実サーバー：記録APIで最後まで進め、各段階で管理者表示が投影と一致する ----
 let guard = 0, step = 0;
 for (;;) {
  const p = await projection(E);
  if (p.nextAction === null || guard++ > 20) break;
  const r = await apiPost('/api/ui/events/' + E + '/progress/records', { operationId: crypto.randomUUID(), expectedVersion: p.version, partId: p.nextAction.partId, point: p.nextAction.point });
  if (r.status() !== 200) throw Error('記録に失敗 ' + r.status() + ' ' + await r.text());
  step++;
  await openTab(E);
  const q = await projection(E);
  const sn = await compareAdmin('記録' + step, q, sched);
  if (q.nextAction === null) {
   check(sn.bar.h2 === 'イベント完了' && sn.bar.next === '次の記録：全パートの終了を記録済み' && sn.plan.parts.every(x => x.cls === 'completed-part' && x.badge === '完了' && x.est === null && x.rows.every(y => y.act !== '未記録')) && sn.bar.dis === true, '全完了：「イベント完了」「全パートの終了を記録済み」・全行が完了・実績はサーバーの値・当日見積ボタンなし');
  }
 }
 check(step >= 7, '記録を最後まで進めて、各段階の管理者表示を確認した（' + step + '回）');
 check(posts.length === 0, '記録が進んでも画面からのPOSTは0');
 lap('実サーバーの進行');

 // ---- 3 表示切替・開閉（メモリだけ） ----
 await openTab(E);
 check((await snap()).plan.expanded === 'false' && !(await page.locator(PANE).evaluate(p => p.classList.contains('show-plan'))), '最初は予実の詳細を閉じている');
 await clickPlan();
 check((await page.locator(PANE + ' #show-progress-plan').getAttribute('aria-expanded')) === 'true' && await page.locator(PANE).evaluate(p => p.classList.contains('show-plan')), '「予実・時間管理を表示」で aria-expanded=true・パネルに show-plan');
 await page.locator(TAB).click();
 s = await snap();
 check(s.participant && s.persp.join(',') === 'progress:true:進行状況,progress-admin:false:進行管理' && !/時刻を記録|当日タイムテーブル/.test(s.text) && !(await page.locator(PANE).evaluate(p => p.classList.contains('show-plan'))) && await page.locator(PANE + ' [data-progress-view]').count() === 0, '「当日進行」のタブは参加者の画面（記録バー・比較表・切替ボタンなし）');
 check((await page.locator(PANE).getAttribute('aria-labelledby')).endsWith('-progress-tab'), '参加者向けのタブを選ぶと、パネルの名前は「当日進行」');
 await page.locator(ADMIN).click();
 s = await snap();
 check(!s.participant && s.plan.expanded === 'true' && await page.locator(PANE).evaluate(p => p.classList.contains('show-plan')), '「当日進行（管理）」へ戻すと管理者表示（開閉の選択は保つ）');
 const stored = await page.evaluate(() => JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v]) }));
 check(!/progress|perspective|参加者表示|管理者表示|show-plan/i.test(stored), '表示切替・開閉の選択は端末ストレージへ書かない');
 await clickPlan(); // 閉じる
 check(await page.locator(PANE + ' .progress-audit-note').isVisible(), '「進行操作の監査」は折りたたまず常に見える');
 lap('切替');

 // ---- 4 スマートフォン幅／デスクトップ幅（mockのCSS）。現在・次の操作・記録ボタンを優先し、詳細比較は開閉式 ----
 const vis = () => page.evaluate(() => { const v = s => { const n = document.querySelector('[data-ops-pane="progress"] ' + s); return n ? getComputedStyle(n).display : 'none'; }; return { plan: v('.progress-planning'), btn: v('#show-progress-plan'), bar: v('.live-record-bar'), sticky: getComputedStyle(document.querySelector('.live-record-bar')).position, overflow: document.documentElement.scrollWidth > innerWidth }; });
 await page.setViewportSize({ width: 390, height: 800 });
 let v = await vis();
 check(v.plan === 'none' && v.btn === 'block' && v.bar !== 'none' && v.sticky === 'sticky' && !v.overflow, 'スマートフォン幅：記録バー（上部固定）と開閉ボタンだけを先に出し、詳細比較は閉じている・横はみ出しなし: ' + JSON.stringify(v));
 await page.locator(PANE + ' #show-progress-plan').click();
 v = await vis();
 check(v.plan === 'block' && !v.overflow, 'スマートフォン幅：開くと詳細比較を表示（表は枠内でスクロール）: ' + JSON.stringify(v));
 await page.locator(PANE + ' #show-progress-plan').click();
 await page.setViewportSize({ width: 1280, height: 900 });
 v = await vis();
 check(v.plan === 'block' && v.btn === 'none' && !v.overflow, 'デスクトップ幅：詳細比較は常に表示し、開閉ボタンは出さない: ' + JSON.stringify(v));
 lap('幅');

 // ---- 5 遅延段階と現在パートの警告（応答の差し替え＋Date.now の固定。判定は mock progress-emphasis.js と同じ段階） ----
 await page.evaluate(() => { window.name = ''; });
 const delayRows = (Tn, futureCurrent = false) => [
  R('transition', 'd1', '遅れ1', 'done', [[Tn - S(3000), Tn - S(3000), Tn - S(3000)], [Tn - S(2900), Tn - S(2900) + S(59), Tn - S(2900) + S(59)]]),
  R('transition', 'd2', '遅れ2', 'done', [[Tn - S(2800), Tn - S(2800) + S(60), Tn - S(2800) + S(60)], [Tn - S(2700), Tn - S(2700) + S(299), Tn - S(2700) + S(299)]]),
  R('transition', 'd3', '遅れ3', 'done', [[Tn - S(2600), Tn - S(2600) + S(300), Tn - S(2600) + S(300)], [Tn - S(2500), Tn - S(2500) - S(30), Tn - S(2500) - S(30)]]),
  R('song', 'd4', '現在曲', 'waiting', futureCurrent ? [[Tn + S(100), Tn + S(100), null], [Tn + S(200), Tn + S(200), null], [Tn + S(300), Tn + S(300), null]] : [[Tn - S(100), Tn - S(100), null], [Tn + S(100), Tn + S(100), null], [Tn + S(300), Tn + S(300), null]], { artist: '合成アーティスト' }),
 ];
 await openTab(E);
 await showM({ rows: Tn => delayRows(Tn), delta: 100000 });
 let sn = await snap();
 const lv = sn.plan.parts.map(p => p.rows.map(r => r.level + ':' + r.delay).join('/')).join(' ; ');
 check(lv === 'none:/low:59秒遅れ ; medium:1分00秒遅れ/medium:4分59秒遅れ ; high:5分00秒遅れ/none: ; medium:1分40秒遅れ/none:/none:', '遅延段階（none／1分未満＝low／1〜5分未満＝medium／5分以上＝high）と small.record-delay の文言（秒／分秒）。現在パートは予定超過分も数える: ' + lv);
 check(sn.alert.hidden === false && sn.alert.role === 'status' && sn.alert.text === '⚠ 現在のパートに遅延があります。色の濃さと各記録点の遅延時間を確認してください。', '現在のパートが遅れているとき p.current-part-alert（role=status）を出す');
 check(await page.locator(PANE + ' tbody.current-part-emphasis').count() === 1 && await page.locator(PANE + ' tbody[data-comparison-part="d4"]').evaluate(g => g.classList.contains('current-part-emphasis')), '現在のパートだけ強調する');
 check(await page.locator(PANE + ' tr[data-delay-level=high] td:nth-of-type(2)').first().evaluate(td => getComputedStyle(td).backgroundColor) !== await page.locator(PANE + ' tr[data-delay-level=none] td:nth-of-type(2)').first().evaluate(td => getComputedStyle(td).backgroundColor), '遅延段階ごとに色が変わる（mockのCSS）');
 // 現在のパートの警告は、現在の行の次の記録点だけを見る。過去の行の遅れでは出さない
 await showM({ rows: Tn => delayRows(Tn, true), delta: 0 });
 sn = await snap();
 check(sn.alert.hidden === true && sn.alert.text === '' && sn.plan.parts[3].rows.every(r => r.level === 'none' && r.delay === ''), '現在のパートが遅れていなければ（過去の行に遅れがあっても）警告を出さない');
 // 予定超過は端末の時計で数える（再取得はしない。実績は作らない）
 const before = routed;
 await page.evaluate(() => { window.__fix = window.__fix + 100000; });
 await sleep(1300);
 check((await snap()).plan.parts[3].rows[0].delay === '' && routed === before, '予定時刻ちょうどまでは遅れなし。文言の更新だけで再取得しない');
 await page.evaluate(() => { window.__fix = window.__fix + 70000; }); await sleep(1300);
 sn = await snap();
 check(sn.plan.parts[3].rows[0].level === 'medium' && sn.plan.parts[3].rows[0].delay === '1分10秒遅れ' && sn.alert.hidden === false && routed === before, '予定時刻を過ぎると端末の時計で遅れを数え（medium・1分10秒遅れ）警告を出す。再取得はしない');
 check(sn.plan.parts[3].rows[0].act === '未記録' && sn.plan.parts[3].rows[0].latest === sn.plan.parts[3].rows[0].init, '実績を勝手に作らない（実績は「未記録」のまま・最新計画も変えない）');
 // 時計のずれ補正：サーバーが端末より進んでいても、補正した現在時刻で数える
 await showM({ rows: Tn => delayRows(Tn, true).map(r => r.id === 'd4' ? { ...r, pts: [[Tn + S(30), Tn + S(30), null], [Tn + S(160), Tn + S(160), null], [Tn + S(260), Tn + S(260), null]] } : r) }, 40000);
 sn = await snap();
 check(sn.plan.parts[3].rows[0].delay === '10秒遅れ' && sn.bar.now === hm(T() + 40000), 'サーバーの時計が端末より40秒進んでいる場合は補正して数える（予定の30秒後＝10秒遅れ）・時刻表示もサーバー基準');
 lap('遅延');

 // ---- 6 短縮案の表示（応答の差し替え：許可あり・許可なし・遅れなし） ----
 const mkRowsP = Tn => [R('transition', 'x1', '進行1', 'waiting', [[Tn + S(100), Tn + S(100), null], [Tn + S(300), Tn + S(300), null]]), R('song', 'x2', '曲2', 'waiting', [[Tn + S(400), Tn + S(400), null], [Tn + S(460), Tn + S(460), null], [Tn + S(640), Tn + S(640), null]], { artist: 'ア' })];
 const cuts = [{ partId: 'x1', title: '進行1', field: 'duration', beforeSeconds: 120, afterSeconds: 45 }, { partId: 'x2', title: '曲2', field: 'prep', beforeSeconds: 60, afterSeconds: 30 }];
 await showM({ rows: mkRowsP, proposal: mkProp(fixed + 20000, 150, 45, cuts) });
 s = await snap();
 check(s.prop.rows.map(r => r.join('|')).join(' ; ') === '進行1|進行|2:00|0:45|1:15 ; 曲2|準備|1:00|0:30|0:30' && s.prop.sum.slice(1).join('|') === '遅れ 2:30|吸収可能 1:45|残る遅れ 0:45' && s.prop.notice && s.prop.empty === null && s.prop.dis === false, '許可ありの短縮案：対象パート・対象時間（準備／進行）・現在の見積・短縮後・短縮量・遅れ・吸収可能・残る遅れ・「この案を承認しても遅れが残ります」・承認は有効（PR⑩で接続。押したときの動作は progress-shortening-browser.cjs が検査する）');
 await showM({ rows: mkRowsP, proposal: mkProp(fixed + 20000, 150, 150, []) });
 s = await snap();
 check(s.prop.empty === '短縮できる未開始の許可枠がありません。' && s.prop.rows.length === 0 && s.prop.notice && s.prop.dis === true, '遅れがあり許可枠がないとき「短縮できる未開始の許可枠がありません。」');
 await showM({ rows: mkRowsP, proposal: mkProp(fixed + 20000, 0, 0, []) });
 s = await snap();
 check(s.prop.empty === '現在は短縮が必要な遅れがありません。' && !s.prop.notice, '遅れがないとき「現在は短縮が必要な遅れがありません。」');
 await showM({ rows: mkRowsP, proposal: { ...mkProp(fixed + 20000, 0, 0, []), target: null }, target: null });
 check((await snap()).prop.sum[0] === '終了目標 未設定', '終了目標がないときは「未設定」');
 await showM({ rows: Tn => [R('transition', 'x1', '<img src=x onerror=window.__xss=1>危険', 'waiting', [[Tn + S(100), Tn + S(100), null], [Tn + S(300), Tn + S(300), null]])], proposal: mkProp(fixed + 20000, 10, 0, [{ partId: 'x1', title: '<img src=x onerror=window.__xss=1>危険', field: 'duration', beforeSeconds: 120, afterSeconds: 110 }]) });
 check(await page.locator(PANE + ' img').count() === 0 && !(await page.evaluate(() => window.__xss)) && (await snap()).plan.parts[0].title === '<img src=x onerror=window.__xss=1>危険', '曲名・パート名はHTMLとして実行しない');
 lap('短縮案の表示');

 // ---- 7 実サーバーの短縮案：許可なし→許可あり（当日見積APIでテスト側から許可を付ける） ----
 await page.evaluate(() => { window.name = ''; }); mode = null;
 let pe = await projection(E_EARLY);
 let rr = await apiPost('/api/ui/events/' + E_EARLY + '/progress/records', { operationId: crypto.randomUUID(), expectedVersion: pe.version, partId: pe.nextAction.partId, point: pe.nextAction.point });
 if (rr.status() !== 200) throw Error('記録に失敗 ' + rr.status());
 pe = await projection(E_EARLY);
 check(pe.proposal.delaySeconds > 0 && pe.proposal.cuts.length === 0, '（前提）開始が予定より遅れ、許可枠がない（遅れ ' + pe.proposal.delaySeconds + '秒）');
 await openTab(E_EARLY, NAME + 'E');
 s = await snap();
 check(s.prop.empty === '短縮できる未開始の許可枠がありません。' && s.prop.dis === true && s.prop.sum[1] === '遅れ ' + dur(pe.proposal.delaySeconds) && s.prop.sum[2] === '吸収可能 0:00' && s.prop.sum[3] === '残る遅れ ' + dur(pe.proposal.remainingSeconds), '実サーバー：遅れがあり許可枠がないときの表示が投影と一致');
 const mc = pe.rows.find(r => r.title === 'MC');
 rr = await apiPost('/api/ui/events/' + E_EARLY + '/progress/estimates', { operationId: crypto.randomUUID(), expectedVersion: pe.version, partId: mc.partId, prepSeconds: null, durationSeconds: 120, shorten: { allow: true, minSeconds: 30 } });
 if (rr.status() !== 200) throw Error('当日見積に失敗 ' + rr.status() + ' ' + await rr.text());
 pe = await projection(E_EARLY);
 await openTab(E_EARLY, NAME + 'E');
 s = await snap();
 const eRows = pe.proposal.cuts.map(c => [c.title, c.field === 'prep' ? '準備' : '進行', dur(c.beforeSeconds), dur(c.afterSeconds), dur(c.beforeSeconds - c.afterSeconds)].join('|'));
 check(pe.proposal.cuts.length === 1 && s.prop.rows.map(r => r.join('|')).join(' ; ') === eRows.join(' ; ') && s.prop.sum.slice(1).join('|') === '遅れ ' + dur(pe.proposal.delaySeconds) + '|吸収可能 ' + dur(pe.proposal.absorbedSeconds) + '|残る遅れ ' + dur(pe.proposal.remainingSeconds) && s.prop.dis === false, '実サーバー：許可を付けると短縮案（対象・見積・短縮後・短縮量・吸収可能・残る遅れ）が投影と一致し、承認は有効（PR⑩で接続）');
 check(s.plan.parts.find(x => x.title === 'MC').est?.dis === false, '見積を付けたパートでも当日見積ボタンは有効（押さない限りPOSTは出ない）');
 await compareAdmin('許可あり', pe, Date.parse(today + 'T00:01:00+09:00'));
 check(posts.length === 0, '短縮案の表示でも画面からのPOSTは0');
 lap('実サーバーの短縮案');

 // ---- 8 管理者でない人・担当管理者 ----
 asNormal();
 await openTab(E_PART, NAME + 'P');
 pj = await projection(E_PART);
 s = await snap();
 check(pj.view === 'participant' && !('rows' in pj) && !('proposal' in pj) && s.participant && s.persp.length === 1 && await page.locator(ADMIN).count() === 0 && !/時刻を記録|当日タイムテーブル|参加者表示|管理者表示/.test(s.text) && await page.locator(PANE + ' .live-record-bar,' + PANE + ' .progress-perspective,' + PANE + ' .live-buffer-proposal,' + PANE + ' table:not(#progress-day-timetable table)').count() === 0 /* 参加者にも当日のタイムテーブル（予定の表）は出す */, '一般の参加者には管理者表示を出さない（投影に管理者のキーもない）');
 check((await tabs()).join(',') === 'ops:progress:true,event:main:false,event:roster:false,event:checkin:false', '参加者のタブは「概要」「参加者」「当日進行」');
 await openTab(E_MGR, NAME + 'M');
 pj = await projection(E_MGR);
 s = await snap();
 check(pj.view === 'manager' && !s.participant && s.persp.length === 2 && s.bar.dis === false, '全体管理者でなくても、担当管理者（応答が view:"manager"）には管理者表示を出す');
 // 応答が参加者投影なら、利用者が管理者でも管理者表示を出さない（応答だけで決める）
 asAdmin();
 await reshow(() => ({ status: 200, body: { view: 'participant', serverNow: new Date(T()).toISOString(), eventDay: true, started: false, version: 0, health: { deltaMs: 0, behind: false }, current: { kind: 'song', partId: 'p1', title: '曲', phase: 'waiting', target: new Date(T() + 600000).toISOString(), targetKind: 'PrepStart' }, next: null, mine: [] } }));
 await page.waitForSelector(PANE + ' .participant-progress');
 s = await snap();
 check(s.persp.length === 1 && s.participant && !/時刻を記録/.test(s.text), '応答が参加者投影なら、管理者の利用者にも管理者表示は出さない（役割の推測に頼らない）');
 // 参加者投影に管理者の項目が混ざっていても（キー集合が違うため）採用しない
 let mixed; await reshow(() => { mixed = fakeM(T(), 0, { rows: mkRowsP }); mixed.view = 'participant'; return { status: 200, body: mixed }; });
 await page.waitForFunction(() => document.querySelector('#retry-progress'));
 s = await snap();
 check(s.persp.length === 1 && !/時刻を記録|当日タイムテーブル/.test(s.text), '参加者投影に管理者のキーが混ざった応答は失敗として扱い、管理者表示を出さない');
 mode = null;
 lap('権限');

 // ---- 9 失敗の注入（管理者表示）。最後の表示を保ち、偽の成功を出さない ----
 await page.evaluate(() => { window.name = ''; });
 const farRows = Tn => mkRowsP(Tn + S(1000000));
 const good = () => fakeM(T(), 0, { rows: farRows, proposal: mkProp(T(), 150, 45, cuts) });
 await showM({ rows: farRows, proposal: mkProp(fixed + 20000, 150, 45, cuts) });
 const stale = '最新の進行に更新できませんでした。表示は最後に取得できた内容です。オンスケや終了とは限りません。';
 const base0 = await snap();
 const failShow = async m => {
  await fix(); mode = m;
  const before = routed;
  await page.locator('[data-event-tab="main"]').click(); await page.locator((await page.locator(ADMIN).count()) ? ADMIN : TAB).click();
  if (m !== 'abort') for (let t0 = Date.now(); routed === before; await sleep(20)) if (Date.now() - t0 > 20000) throw new Error('進行のGETが20秒来ない');
  await page.waitForFunction(s => document.querySelector('[data-ops-pane="progress"]')?.innerText.includes(s), stale);
  await sleep(60);
 };
 const kept = async label => { const w = await snap(); check(JSON.stringify({ ...w, bar: { ...w.bar, now: 0 }, text: 0 }) === JSON.stringify({ ...base0, bar: { ...base0.bar, now: 0 }, text: 0 }) && await page.locator('#retry-progress').count() === 1, label); };
 const bad = []; const mut = (label, f) => bad.push([label, () => { const b = good(); const r = f(b); return r === undefined ? b : r; }]);
 mut('rowsの欠落', b => { delete b.rows; });
 mut('proposalの欠落', b => { delete b.proposal; });
 mut('余計なキー', b => { b.extra = 1; });
 mut('canRecordが真偽値でない', b => { b.canRecord = 1; });
 mut('rowsが配列でない', b => { b.rows = {}; });
 mut('行の余計なキー', b => { b.rows[0].x = 1; });
 mut('行のstatusの不正', b => { b.rows[0].status = 'finished'; });
 mut('進行にperformingのstatus', b => { b.rows[0].status = 'performing'; });
 mut('曲のprepSecondsがnull', b => { b.rows[1].prepSeconds = null; });
 mut('行のpartIdの重複', b => { b.rows[1].partId = b.rows[0].partId; });
 mut('記録点の順序違い', b => { b.rows[1].points.reverse(); });
 mut('記録点の欠落', b => { b.rows[1].points.pop(); });
 mut('記録点の時刻の形式違い', b => { b.rows[0].points[0].latest = '2031-01-01 00:00:00'; });
 mut('shortenの型違い', b => { b.rows[0].shorten = { allow: 'yes', minSeconds: 1 }; });
 mut('lengthSecondsが負', b => { b.rows[0].lengthSeconds = -1; });
 mut('nextActionの行が存在しない', b => { b.nextAction.partId = 'nobody'; });
 mut('nextActionの点が行にない', b => { b.nextAction.point = 'Bogus'; });
 mut('nextActionと現在の行の不一致', b => { b.nextAction.partId = 'x2'; b.nextAction.point = 'PrepStart'; });
 mut('currentがあるのにnextActionがnull', b => { b.nextAction = null; });
 mut('alsoの型違い', b => { b.nextAction.also = { partId: 'x1' }; });
 mut('proposalのtokenが64桁の16進でない', b => { b.proposal.token = 'zz'; });
 mut('proposalの合計の不整合', b => { b.proposal.absorbedSeconds = 1; });
 mut('proposalのcutsのfield違い', b => { b.proposal.cuts[0].field = 'perf'; });
 mut('proposalのcutsが削っていない', b => { b.proposal.cuts[0].afterSeconds = b.proposal.cuts[0].beforeSeconds; });
 mut('proposalのcutsの行が存在しない', b => { b.proposal.cuts[0].partId = 'nobody'; });
 mut('targetの形式違い', b => { b.target = 'x'; });
 mut('配列', () => []);
 mut('null', () => null);
 for (const [label, f] of bad) { await failShow({ status: 200, body: f() }); await kept('形式違いの200（' + label + '）は失敗扱い：最後の管理者表示を保ち、更新できない旨と再読み込みを出す'); }
 await failShow({ status: 200, body: 'not json' }); await kept('形式違いの200（JSONでない本文）も失敗扱い');
 for (const status of [429, 500, 422, 400]) { await failShow({ status, body: { error: 'x' } }); await kept(status + ' は失敗扱い：最後の表示を保ち、偽の成功を出さない'); }
 forget(/\/progress$/);
 await failShow('abort'); await kept('通信失敗は失敗扱い：最後の表示を保つ');
 check(posts.length === 0, '失敗の後も書込みはない（読取の失敗では記録を送らない）');
 // 再読み込みで回復
 await fix(); mode = { status: 200, body: fakeM(T(), 0, { rows: farRows, proposal: mkProp(T(), 0, 0, []) }) };
 await clickRetryProgress(page);
 await page.waitForFunction(() => !document.querySelector('#retry-progress'));
 check((await snap()).prop.empty === '現在は短縮が必要な遅れがありません。', '「再読み込み」で取り直すと更新できない旨が消え、最新の表示になる');
 // 最初の取得の失敗：管理者表示は出さない
 const firstFail = async (m, label) => {
  await page.evaluate(() => { window.name = ''; }); mode = m; await reopen(E);
  await page.waitForSelector(TAB); await page.locator(TAB).click();
  await page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] #retry-progress'));
  const text = await paneText();
  check(text.includes('進行を読み込めませんでした。') && await page.locator(PANE + ' .live-record-bar,' + PANE + ' .schedule-health,' + PANE + ' .progress-perspective,' + PANE + ' table').count() === 0 && !/オンスケ|ビハインド|イベント完了|短縮が必要な遅れがありません/.test(text), '最初の取得の失敗（' + label + '）は管理者表示も偽の成功も出さず、再読み込みだけを出す');
 };
 await firstFail({ status: 500, body: { error: 'x' } }, '500');
 await firstFail({ status: 429, body: { error: 'x' } }, '429'); forget(/\/progress$/);
 await firstFail({ status: 200, body: { ...good(), proposal: 1 } }, '形式違いの200');
 await firstFail('abort', '通信失敗');
 mode = null; await clickRetryProgress(page); await page.waitForSelector(ADMIN); await page.locator(ADMIN).click(); await waitAdmin();
 check(await page.locator('#retry-progress').count() === 0, '再読み込みで実サーバーの応答に回復する');
 mode = { status: 403, body: { error: 'x' } }; await reopen(E); await page.waitForTimeout(500);
 check(await page.locator(TAB).count() === 0 && await page.locator(PANE).count() === 0, '403 は何も出さない（タブ・パネルなし）');
 mode = null;
 lap('失敗');

 // ---- 10 トークン・個人情報が残らない ----
 const live = await projection(E_EARLY);
 const token = live.proposal.token;
 check(/^[0-9a-f]{64}$/.test(token), '（前提）管理者の応答には短縮案のトークンがある');
 await openTab(E_EARLY, NAME + 'E');
 await clickPlan();
 const leaks = await page.evaluate(t => ({ html: document.documentElement.outerHTML.includes(t), url: location.href.includes(t), ls: JSON.stringify(Object.entries(localStorage)).includes(t), ss: JSON.stringify(Object.entries(sessionStorage)).includes(t), name: window.name.includes(t), title: document.title.includes(t) }), token);
 check(!leaks.html && !leaks.url && !leaks.ls && !leaks.ss && !leaks.name && !leaks.title, '短縮案のトークンをDOM（属性を含む）・URL・storageに残さない');
 check(!logs.some(l => l.includes(token) || /serverNow|proposal|eventDay|token/.test(l)), '短縮案のトークンや応答の内容をconsoleへ出さない');
 const paneHtml = await page.locator(PANE).evaluate(p => p.outerHTML);
 check(secret.length > 0 && secret.every(x => !paneHtml.includes(x)) && !/data-token|data-proposal|data-operation/.test(paneHtml), '進行パネルに氏名・メール・トークン・操作IDの属性を出さない');
 lap('非残存');

 // ---- 11 demo：製品APIを呼ばない ----
 reference.on('request', r => { const u = new URL(r.url()); if (/\/progress(\?|$)/.test(u.pathname) || u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption');
 if (await reference.locator('[data-demo=u1]').count()) await reference.locator('[data-demo=u1]').click();
 await reference.waitForSelector('.stats,tbody tr');
 await reference.evaluate(() => { location.hash = '#/events/' + db.events[0].Id; });
 await reference.waitForSelector('.event-tabs');
 await reference.waitForTimeout(800);
 check(demoHits.length === 0 && await reference.evaluate(() => typeof window.SemEventView === 'undefined'), 'demo配置は製品APIを呼ばず、製品のイベント詳細UIも読み込まない');

 // ---- 12 ページ全体 ----
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 check(posts.length === 0, '検査全体を通して、この検査は画面から進行の書込み要求（POST等）を一度も出していない（記録の送信は progress-record-browser.cjs）');
 check(progressGets.every(g => g.search === ''), '進行のGETは常にクエリなし');
 console.log('  （進行のGET ' + progressGets.length + '・画面からの書込み ' + posts.length + '・合成データだけ）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(当日進行 管理者表示) タブ=' + await page.evaluate(() => [...document.querySelectorAll('.event-tabs [role=tab]')].map(b => (b.dataset.eventTab || b.dataset.opsTab) + ':' + b.getAttribute('aria-selected')).join(',')).catch(() => '?') + ' / 進行パネル=' + await pick('[data-ops-pane="progress"]') + ' / ダイアログ=' + await page.evaluate(() => document.querySelector('#dialog')?.open).catch(() => '?') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
