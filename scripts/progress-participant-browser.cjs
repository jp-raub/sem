'use strict';
// 当日進行の参加者表示UI（WP20 PR⑥）の実ブラウザー検査。SEM_FOCUSED_PROGRESS_PARTICIPANT=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id}/progress と記録API）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。サーバー側は変更していない。
// 開催日は「JSTの今日」でシードする（JST 0時の前後90秒は待つ）。実サーバーの状態（開始待ち→進行→終了）は記録APIで進め、表示が投影と一致することを確認する。
// 文言・カウントダウン・健康表示の細かい規則は、page.route で投影を差し替え、Date.now を固定して厳密に確かめる（固定mock time-comparison.js の countdown と同じ文言になること）。
// 失敗の注入（403／429／500・形式違いの200・通信失敗）も page.route。取得間隔・非表示中の停止は実時間（自然なタイマー）で観測する。
// 確認できること／できないことは docs/ui/EVENT-PROGRESS-CONNECTION.ja.md の「UI接続（WP20 PR⑥）」に記す。
const clickRetryProgress = require('./retry-progress-helper.cjs');
const waitUntil = require('./wait-helper.cjs');
const crypto = require('node:crypto');
const NAME = '合成当日進行センチネル';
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
 await page.route('**/api/ui/events/*/progress', async route => {
  if (route.request().method() !== 'GET' || !mode) return route.fallback();
  routed++;
  if (mode === 'abort') return route.abort('failed');
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });

 // ---- 合成データ ----
 const mkEvent = async (title, day, { opens = null, rows = true } = {}) => {
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: day + 'T12:00:00+09:00', opensAt: opens ? day + 'T' + opens + '+09:00' : null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  if (created.status() !== 200 && created.status() !== 201) throw Error('イベントの用意に失敗 ' + created.status() + ' ' + await created.text());
  const E = (await created.json()).id;
  run('DELETE FROM EventNotificationSettings WHERE EventId = ?', E); // このスクリプトは「あなたへの通知」タブの検査ではない。旧方式（行なし）にしてタブ列を従来どおりにする
  run('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?', E, ME); // 作成者は担当管理者になるため外す（この検査の参加者表示は、管理者でない利用者のもの。管理者表示は progress-admin-browser.cjs）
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

 // ---- 画面操作 ----
 const open = async (E, title = NAME) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const reopen = async (E, title = NAME) => { await page.goto('about:blank'); await open(E, title); };
 const tabs = () => page.evaluate(() => [...document.querySelectorAll('.event-tabs [role=tab]')].map(b => (b.dataset.eventTab ? 'event:' + b.dataset.eventTab : b.dataset.groupTab ? 'group:' + b.dataset.groupTab : 'ops:' + b.dataset.opsTab) + ':' + b.getAttribute('aria-selected') + ':' + b.tabIndex));
 const shown = () => page.evaluate(() => [...document.querySelectorAll('[role=tabpanel]')].filter(p => !p.hidden).map(p => p.dataset.opsPane || document.getElementById(p.getAttribute('aria-labelledby'))?.dataset.eventTab || p.id));
 const paneText = () => page.locator(PANE).evaluate(p => p.innerText.replace(/\s+/g, ' ').trim());
 const waitProgress = () => page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] .participant-progress,[data-ops-pane="progress"] .live-record-bar'));
 const cur = () => page.evaluate(() => ({ badge: document.querySelector('.participant-progress .current-phase')?.textContent, h3: document.querySelector('.participant-progress .participant-current h3')?.textContent, deadline: document.querySelector('.participant-progress .phase-deadline')?.textContent, countdown: document.querySelector('.participant-progress .phase-countdown')?.textContent, overdue: document.querySelector('.participant-progress .phase-countdown')?.classList.contains('overdue'), health: document.querySelector('.participant-progress .schedule-health strong')?.textContent, healthClass: document.querySelector('.participant-progress .schedule-health')?.className, next: document.querySelector('.participant-progress .participant-next')?.innerText.replace(/\s+/g, ' ').trim(), nextLabels: [...document.querySelectorAll('.participant-progress .next-part-times dt')].map(x => x.textContent), mine: document.querySelector('.participant-progress .participant-mine')?.innerText.replace(/\s+/g, ' ').trim(), full: (() => { const n = document.querySelector('.participant-progress')?.cloneNode(true); if (!n) return undefined; n.querySelector('.phase-countdown')?.remove(); document.body.append(n); n.style.position = 'absolute'; n.style.left = '-9999px'; const t = n.innerText.replace(/\s+/g, ' ').trim(); n.remove(); return t; })() }));
 // 製品の表示（pgTime）と同じく、開催日と日付が違う時刻（JSTの日付をまたぐ時間帯）には日付を前置する
 const jstDay = ms => new Date(ms).toLocaleDateString('ja-JP', { timeZone: 'Asia/Tokyo' });
 const hm = ms => (jstDay(ms) === jstDay(Date.parse(today + 'T12:00:00+09:00')) ? '' : jstDay(ms) + ' ') + new Date(ms).toLocaleTimeString('ja-JP', { timeZone: 'Asia/Tokyo', hour: '2-digit', minute: '2-digit', second: '2-digit' });

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const today = dayText(0);
 const E = await mkEvent(NAME, today, { opens: '11:30:00' });
 await assign(E, 'B', ME);
 const E_FUTURE = await mkEvent(NAME + 'F', '2031-06-01'), E_TOMORROW = await mkEvent(NAME + 'T', dayText(1)), E_OLD = await mkEvent(NAME + 'O', dayText(-3));
 const E_STARTED = await mkEvent(NAME + 'S', '2031-07-01');
 run('INSERT INTO EventProgressStates (EventId, RowVersion, SourceVersion, PlanJson, CreatedAt) VALUES (?,?,?,?,?)', E_STARTED, 1, 0, '{}', new Date().toISOString());
 asNormal();
 lap('準備');

 // ---- 1 参加者：eventDay:true の日だけタブ。位置・属性・キー操作 ----
 progressGets.length = 0;
 await open(E); await waitProgress();
 check(progressGets.length >= 1 && progressGets.every(g => g.search === '' && g.path === '/api/ui/events/' + E + '/progress'), '開催日の詳細を開くと進行のGETを（クエリなしで）呼ぶ');
 const t1 = await tabs();
 check(t1.join(',') === 'ops:progress:false:-1,event:main:true:0,event:roster:false:-1,event:checkin:false:-1', '参加者のタブ列は「進行状況」「タイムテーブル」「参加者情報」「チェックイン」の順（管理・通知のタブは出さない）: ' + t1.join(','));
 const meta = await page.evaluate(() => { const t = document.querySelector('[data-ops-tab="progress"]'), p = document.querySelector('[data-ops-pane="progress"]'); return { text: t.textContent, role: t.getAttribute('role'), controls: document.getElementById(t.getAttribute('aria-controls')) === p, labelled: p.getAttribute('aria-labelledby') === t.id, hidden: p.hidden, role2: p.getAttribute('role'), cls: p.className, before: p.previousElementSibling?.className || '' }; });
 check(meta.text === '進行状況' && meta.role === 'tab' && meta.controls && meta.labelled && meta.hidden && meta.role2 === 'tabpanel' && meta.cls === 'panel operations-pane', '「当日進行」タブとパネル（role・aria-controls・aria-labelledby・初期は非表示）');
 check((await shown()).join(',') === 'main', '初期表示は元のタブだけ');
 await page.locator(TAB).click();
 check((await tabs()).join(',') === 'ops:progress:true:0,event:main:false:-1,event:roster:false:-1,event:checkin:false:-1' && (await shown()).join(',') === 'progress', 'タブを選ぶと他のタブ・パネルと排他になる');
 await page.locator('[data-event-tab="roster"]').click();
 check((await tabs()).join(',') === 'ops:progress:false:-1,event:main:false:-1,event:roster:true:0,event:checkin:false:-1' && (await shown()).join(',') === 'roster', '元のタブへ戻ると進行パネルを隠す');
 // 矢印キー・Home／End
 await page.locator('[data-event-tab="main"]').click(); await page.locator('[data-event-tab="main"]').focus();
 const focusKey = () => page.evaluate(() => document.activeElement?.dataset.eventTab || ('ops:' + document.activeElement?.dataset.opsTab));
 const keys = [];
 for (const k of ['ArrowRight', 'ArrowRight', 'ArrowRight', 'ArrowLeft', 'End', 'Home', 'ArrowLeft']) { await page.keyboard.press(k); keys.push(await focusKey()); }
 check(keys.join(',') === 'roster,checkin,ops:progress,checkin,checkin,ops:progress,checkin', '矢印キー・Home／End が元のタブと当日進行を巡回する: ' + keys.join(','));
 check((await shown()).join(',') === 'checkin' && (await tabs()).filter(x => x.includes(':true:')).length === 1, 'キー操作の後も選択は1つだけ');
 const stored = await page.evaluate(() => JSON.stringify({ l: Object.entries(localStorage), s: Object.entries(sessionStorage).map(([k, v]) => k === 'sem-event-tabs-v1' ? [k, Object.keys(JSON.parse(v)).filter(x => !x.endsWith(':ops'))] : [k, v]) }));
 check(!/ops:|progress|当日進行/.test(stored), '選択・応答はメモリだけ（端末ストレージへ書かない。T53で運営タブの選択のキーだけは sessionStorage に記憶する）');
 lap('タブ');

 // ---- 2 実サーバー：未開始→記録を進める→終了。表示が投影と一致する ----
 const statusWords = { waiting: '開始待ち', prep: '準備中', performing: '演奏中', running: '進行中' };
 const labelOf = (c, n) => c.phase === 'waiting' ? (c.targetKind === 'PrepStart' ? '準備開始' : c.kind === 'song' ? '演奏開始' : '進行開始') : c.phase === 'prep' ? '演奏開始' : (n ? (n.kind === 'song' ? '次パートの準備開始' : '次パートの進行開始') : 'イベント終了');
 const compare = async (label, expectEnd = false) => {
  const pj = await projection(E), ui = await cur();
  if (expectEnd) {
   check(pj.current === null && pj.started === true && ui.badge === '終了' && ui.h3 === 'イベントが終了しました' && ui.deadline === undefined && ui.countdown === undefined && ui.next === undefined && ui.mine === undefined, label + '：全完了は「終了」と「イベントが終了しました」だけ（次・自分・カウントダウンなし）');
   return;
  }
  const c = pj.current;
  check(ui.badge === statusWords[c.phase] && ui.h3 === c.title && ui.deadline === labelOf(c, pj.next) + '予定：' + hm(Date.parse(c.target)), label + '：状態・見出し・次の予定の文言が投影と一致（' + ui.badge + ' / ' + ui.h3 + ' / ' + ui.deadline + '）');
  check(!!ui.countdown && /^(あと|切替|\d)/.test(ui.countdown) && ui.healthClass.startsWith('schedule-health ' + (pj.health.deltaMs > 60000 ? 'behind' : 'on-time')) && ui.health.startsWith(pj.health.deltaMs > 300000 || pj.health.deltaMs === 300000 ? '遅延' : pj.health.deltaMs > 60000 ? 'やや遅延' : '順調'), label + '：健康表示が投影と一致');
  check((pj.next === null) === (ui.next === undefined) && (!pj.next || ui.next.includes(pj.next.title)), label + '：次のタイムパートが投影と一致');
 };
 await reopen(E); await page.locator(TAB).click(); await waitProgress();
 let pj0 = await projection(E);
 check(pj0.eventDay === true && pj0.started === false && pj0.current?.phase === 'waiting' && pj0.current.kind === 'opening', '（前提）実サーバーは開催日・未開始・開場が開始待ち');
 await compare('未開始');
 const ui0 = await cur();
 check(ui0.mine === 'あなたの登録曲：B 準備開始の見込み ' + hm(Date.parse(pj0.mine[0].prepStart)), '自分の曲（B）の準備開始の見込み');
 asAdmin();
 let guard = 0, step = 0;
 for (;;) {
  const p = await projection(E);
  if (p.nextAction === null || guard++ > 20) break;
  const r = await apiPost('/api/ui/events/' + E + '/progress/records', { operationId: crypto.randomUUID(), expectedVersion: p.version, partId: p.nextAction.partId, point: p.nextAction.point });
  if (r.status() !== 200) throw Error('記録に失敗 ' + r.status() + ' ' + await r.text());
  asNormal(); step++;
  await reopen(E); await page.locator(TAB).click(); await waitProgress();
  const q = await projection(E);
  if (q.current) await compare('記録' + step); else await compare('記録' + step, true);
  asAdmin();
 }
 asNormal();
 check(step >= 7, '記録を最後まで進めて表示を確認した（' + step + '回）');
 lap('実サーバーの進行');

 // ---- 3 管理者：チェックインの後ろ・参加者投影・モックの模擬要素なし ----
 asAdmin();
 await page.evaluate(() => sessionStorage.clear()); // タブ列の並びの検査。運営タブの選択の記憶（T53）は別の検査で確かめる
 await reopen(E);
 await page.waitForFunction(() => document.querySelector('[data-participants-reception]') && document.querySelector('[data-ops-tab="messages"]'));
 await page.waitForSelector(TAB);
 const t2 = await tabs();
 check(t2.join(',') === 'ops:progress:false:-1,event:main:true:0,event:roster:false:-1,event:checkin:false:-1,ops:progress-admin:false:-1,event:manage:false:-1,ops:messages:false:-1,group:other:false:-1', '管理者のタブ列は「進行状況」「タイムテーブル」「参加者情報」「チェックイン」「進行管理」「イベント管理」「参加者への通知」「その他管理項目」の順: ' + t2.join(','));
 const keys2 = [];
 await page.locator('[data-event-tab="main"]').focus();
 for (const k of ['ArrowRight', 'ArrowRight', 'ArrowRight', 'ArrowRight', 'ArrowLeft', 'End', 'Home']) { await page.keyboard.press(k); keys2.push(await focusKey()); }
 check(keys2.join(',') === 'roster,checkin,ops:progress-admin,manage,ops:progress-admin,ops:undefined,ops:progress', '管理者の矢印キー・Home／End が8つのタブ（最後は「その他管理項目」）を巡回する: ' + keys2.join(','));
 await page.locator('[data-event-tab="roster"]').click();
 check((await shown()).join(',') === 'roster', '「参加者」（受付の部分を含む）を選ぶと当日進行は隠れる');
 await page.locator(TAB).click();
 check((await shown()).join(',') === 'progress' && (await tabs()).filter(x => x.includes(':true:')).length === 1, '当日進行を選ぶと「参加者」は隠れる（排他）');
 // 管理者の「当日進行（管理）」は管理者表示（PR⑦。詳細は progress-admin-browser.cjs）。「当日進行」のタブは参加者投影だけを出す（切替ボタンはない）。
 check(await page.locator(PANE + ' [data-progress-view],' + PANE + ' .progress-perspective').count() === 0 && await page.locator(PANE + ' section.participant-progress').count() === 1, '管理者でも「当日進行」のタブは参加者の画面（切替ボタンはない）');
 await page.locator(ADMIN).click(); await page.waitForSelector(PANE + ' .live-record-bar');
 check(await page.locator(PANE + ' section.participant-progress').count() === 0 && await page.locator(PANE + ' .live-record-bar').count() === 1, '管理者の「当日進行（管理）」は管理者表示');
 await page.locator(TAB).click(); await page.waitForSelector(PANE + ' section.participant-progress'); await page.waitForFunction(sel => !document.querySelector(sel + ' .live-record-bar'), PANE);
 const adminPane = await page.locator(PANE).evaluate(p => ({ buttons: [...p.querySelectorAll('button:not(#auto-refresh-switch)')].map(b => b.dataset.progressView || b.id || b.textContent), perspective: p.querySelectorAll('[data-actual],[data-estimate-row],[data-progress-estimate],.progress-board,.live-record-bar').length, text: p.innerText }));
 check(adminPane.buttons.length === 0 && adminPane.perspective === 0 && await page.locator(PANE + ' section.participant-progress').count() === 1, '管理者の「当日進行」は参加者投影だけ（記録・見積のボタンも切替ボタンもない）');
 check(!/模擬|デモ|ReadyLead|FixedAt|予定固定|通知/.test(adminPane.text) && await page.locator('.operations-clock,#ops-clock,#ops-compose,#ops-evaluate').count() === 0 && await page.locator('[data-ops-tab="messages"][id$="-messages-tab"]').count() === 1, 'デモ日時帯・「（模擬）」・ReadyLead／FixedAt の注記・mockの模擬通知操作を出さない（通知タブは製品の「参加者への通知」だけ。WP25 PR④）');
 // 参加者の骨格（クラス・文言）
 const skeleton = await page.locator(PANE + ' .participant-progress').evaluate(s => ({ h2: s.querySelector('h2')?.textContent, timer: s.querySelector('.phase-countdown')?.getAttribute('role') || null, live: s.querySelector('.phase-countdown')?.getAttribute('aria-live') || null, foot: [...s.querySelectorAll(':scope > p')].map(p => p.textContent), health: s.querySelector('.schedule-health')?.getAttribute('role') }));
 check(skeleton.h2 === 'イベントの進行' && skeleton.health === 'status' && skeleton.foot.includes('時間は見込みです。準備の案内と当日の運営指示を確認してください。'), '見出し「イベントの進行」・健康表示 role=status・注記がmockと同じ');
 asNormal();

 // ---- 4 開催日でないとき：eventDay:false はタブなし／クライアント日付±1日の外は呼ばない ----
 progressGets.length = 0;
 await reopen(E_TOMORROW, NAME + 'T'); await page.waitForTimeout(600);
 check(progressGets.length >= 1 && await page.locator(TAB).count() === 0 && (await tabs()).join(',') === 'event:main:true:0,event:roster:false:-1,event:checkin:false:-1', '明日のイベント：GETは呼ぶが eventDay:false ならタブを出さない');
 progressGets.length = 0;
 await reopen(E_OLD, NAME + 'O'); await reopen(E_FUTURE, NAME + 'F'); await page.waitForTimeout(600);
 check(progressGets.length === 0 && await page.locator(TAB).count() === 0, '開催日がクライアント日付の±1日の外（3日前・遠い未来）なら進行のGETを呼ばずタブも出さない');
 lap('開催日の判定');

 // ---- 5 文言の厳密確認（応答を差し替え、Date.now を固定） ----
 asNormal();
 await reopen(E); await page.locator(TAB).click(); await waitProgress();
 let fixed = Date.now();
 const part = (kind, id, title) => ({ kind, partId: id, title });
 const fake = (T, skew, o) => {
  const sv = T + skew, iso = ms => new Date(ms).toISOString();
  const cur = o.current === undefined ? { ...part('song', 'p1', '現在の曲'), phase: 'waiting', target: sv + 600000, targetKind: 'PrepStart' } : o.current;
  const mk = x => x && { ...x, target: iso(x.target) };
  return { view: 'participant', serverNow: iso(sv), eventDay: true, started: o.started ?? true, version: 3, health: { deltaMs: o.delta ?? 0, behind: (o.delta ?? 0) > 0 }, current: mk(cur), next: o.next === undefined ? null : o.next && { ...o.next, prepStart: o.next.prepStart == null ? null : iso(o.next.prepStart), start: iso(o.next.start), end: iso(o.next.end) }, mine: (o.mine || []).map(m => ({ ...m, prepStart: iso(m.prepStart), start: iso(m.start) })) };
 };
 // タブを選び直して進行の再取得を起こす。取得が来たかを返す。背景の定期取得が直前に走っていると選び直しでは取得されないことがあるため、
 // 待ちには上限を置く。来なければ呼び出し側が固定した時計を進め、応答を作り直して選び直す。上限のない待ちにはしない。
 const reselect = async () => {
  const before = routed;
  await page.locator('[data-event-tab="main"]').click(); await page.locator(TAB).click();
  try { await waitUntil(() => routed !== before, '進行の再取得', 4000); return true; } catch { return false; }
 };
 const reselectRetry = async (setup) => {
  for (let i = 1; i <= 4; i++) { setup(); await page.evaluate(t => { window.name = 'fix:' + t; window.__fix = t; }, fixed); if (await reselect()) return; console.log(`  [再試行] 進行の再取得が来ない（${i}回目）。時計を進めて選び直す`); }
  throw new Error('進行の再取得が4回選び直しても来ません');
 };
 // 差し替えの投影を1つ表示する。固定した時計を20秒進めてからタブを選び直し、再取得を起こす（ずれ skew は端末とサーバーの時計差）。
 // 直前の表示と予定時刻が同じだと、下の「予定時刻が出るまで待つ」が前の表示で満たされ、今回の応答が描かれる前の表示を読んでしまう（遅いCIで、進行中（次なし）の検査が前の「演奏中」を読んで落ちた）。
 // 同じ時刻が続くときは予定時刻を1秒ずらして、待ちが今回の応答の描画だけで満たされるようにする（期待値は同じ o.current.target から作るので、ずらしても検査は変わらない）。
 let lastTarget = null;
 const show = async (o, skew = 0) => {
  if (o.current && o.current.target != null && o.current.target === lastTarget) o.current = { ...o.current, target: o.current.target + 1000 };
  lastTarget = o.current && o.current.target != null ? o.current.target : null;
  await reselectRetry(() => { fixed += 20000; mode = { status: 200, body: fake(fixed, skew, o) }; });
  await page.waitForFunction(() => { const n = document.querySelector('.participant-progress'); return !!n && !document.querySelector('#retry-progress'); });
  // タブを選ぶと、まず前回の応答の表示が描かれ、そのあとに今回の応答の表示へ置き換わる。前者を読まないよう、今回の応答の予定時刻（time の datetime）が出るまで待つ（遅いCIで古い表示を読み、健康表示などが外れた）。
  const sv = fixed + skew, expectedTarget = o.current === undefined ? sv + 600000 : o.current && o.current.target;
  if (expectedTarget != null) await page.waitForFunction(t => document.querySelector('.participant-progress .phase-deadline time')?.getAttribute('datetime') === t, new Date(expectedTarget).toISOString());
  await sleep(120);
  return cur();
 };
 const mock = async ms => reference.evaluate(x => MockTimePresentation.countdown(x), ms);
 for (const [ms, text] of [[125000, 'あと3分'], [120000, 'あと2分'], [60000, 'あと1分'], [59001, 'あと60秒'], [59000, 'あと59秒'], [1, 'あと1秒'], [0, '切替予定時刻です'], [-1, '1秒遅れ中'], [-59000, '59秒遅れ中'], [-60000, '1分00秒遅れ中'], [-61000, '1分01秒遅れ中'], [-3725000, '62分05秒遅れ中']]) {
  const u = await show({ current: { ...part('song', 'p1', '曲'), phase: 'prep', target: fixed + 20000 + ms, targetKind: 'Start' } });
  check(u.countdown === text && text === await mock(ms) && u.overdue === (ms < 0), 'カウントダウン ' + ms + 'ms →「' + text + '」（固定mockの countdown と同じ文言' + (ms < 0 ? '・overdue' : '') + '）');
 }
 const skewed = await show({ current: { ...part('song', 'p1', '曲'), phase: 'prep', target: fixed + 20000 + 3600000 + 125000, targetKind: 'Start' } }, 3600000);
 check(skewed.countdown === 'あと3分', '端末とサーバーの時計が1時間ずれていても、serverNow と送受信の中点で補正して同じ残り（あと3分）');
 const skewed2 = await show({ current: { ...part('song', 'p1', '曲'), phase: 'prep', target: fixed + 20000 - 7200000 + 59000, targetKind: 'Start' } }, -7200000);
 check(skewed2.countdown === 'あと59秒', '端末が2時間進んでいても補正する（あと59秒）');
 // 1秒ごとの更新：固定を1秒進めて、取得なしで文言が変わる
 const n0 = progressGets.length;
 await page.evaluate(() => { window.__fix += 1000; });
 await page.waitForFunction(() => document.querySelector('.phase-countdown')?.textContent === 'あと58秒');
 check(progressGets.length === n0, 'カウントダウンは1秒ごとに文言だけを更新し、取得はしない');
 // 健康表示
 for (const [delta, text, cls] of [[0, '順調', 'on-time'], [-185000, '順調', 'on-time'], [1, '順調', 'on-time'], [60000, '順調', 'on-time'], [60001, 'やや遅延（2分遅れ）', 'behind'], [299999, 'やや遅延（5分遅れ）', 'behind'], [300000, '遅延（5分遅れ）', 'behind'], [600000, '遅延（10分遅れ）', 'behind']]) {
  const u = await show({ delta });
  check(u.health === text && u.healthClass.startsWith('schedule-health ' + cls), '健康表示 ' + delta + 'ms →「' + text + '」（' + cls + '）');
 }
 check((await cur()).full.includes('順調＝1分以内、やや遅延＝5分未満、遅延＝5分以上。現在の進行を元の予定と比較。未実施の短縮案による将来の回復は含めません。'), '健康表示の注記（短縮案の将来の回復を含めない）');
 // 状態と「次の予定」ラベル
 const nextSong = { ...part('song', 'p2', '次の曲'), prepStart: 0, start: 0, end: 0 }, nextTr = { ...part('transition', 'p3', '次のMC'), prepStart: null, start: 0, end: 0 };
 const T = () => fixed + 20000;
 const cases = [
  ['開始待ち（曲・準備あり）', { current: { ...part('song', 'p1', '曲A'), phase: 'waiting', target: T() + 600000, targetKind: 'PrepStart' } }, '開始待ち', '準備開始予定：'],
  ['開始待ち（曲・準備なし）', { current: { ...part('song', 'p1', '曲A'), phase: 'waiting', target: T() + 600000, targetKind: 'Start' } }, '開始待ち', '演奏開始予定：'],
  ['開始待ち（進行）', { current: { ...part('transition', 'p1', 'MC'), phase: 'waiting', target: T() + 600000, targetKind: 'Start' } }, '開始待ち', '進行開始予定：'],
  ['準備中', { current: { ...part('song', 'p1', '曲A'), phase: 'prep', target: T() + 60000, targetKind: 'Start' } }, '準備中', '演奏開始予定：'],
  ['演奏中（次が曲）', { current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, next: { ...nextSong, prepStart: T() + 100000, start: T() + 160000, end: T() + 340000 } }, '演奏中', '次パートの準備開始予定：'],
  ['演奏中（次が進行）', { current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, next: { ...nextTr, start: T() + 100000, end: T() + 220000 } }, '演奏中', '次パートの進行開始予定：'],
  ['進行中（次なし）', { current: { ...part('opening', 'p1', '開場・受付開始'), phase: 'running', target: T() + 90000, targetKind: 'End' } }, '進行中', 'イベント終了予定：'],
 ];
 for (const [label, o, badge, dl] of cases) {
  const u = await show(o);
  check(u.badge === badge && u.deadline.startsWith(dl) && u.deadline.endsWith(hm(o.current.target)), '状態「' + label + '」→ ' + badge + ' / ' + dl + '<time>');
 }
 let u = await show({ current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, next: { ...nextSong, prepStart: T() + 100000, start: T() + 160000, end: T() + 340000 } });
 check(u.next === '次のタイムパート 次の曲 準備開始予定 ' + hm(fixed + 100000) + ' 演奏開始予定 ' + hm(fixed + 160000) + ' 演奏終了予定 ' + hm(fixed + 340000) + ' 当日見積を反映した予定時刻' && u.nextLabels.join() === '準備開始予定,演奏開始予定,演奏終了予定', '次のタイムパート（曲）：準備開始・演奏開始・演奏終了の予定');
 u = await show({ current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, next: { ...nextTr, start: T() + 100000, end: T() + 220000 } });
 check(u.nextLabels.join() === '開始予定,終了予定', '次のタイムパート（進行）：開始・終了の予定だけ');
 check((await cur()).full.includes('状態は管理者の記録で切り替わります。予定時刻だけでは自動で切り替えません。'), '状態は管理者の記録で切り替わる旨の注記');
 // 自分の曲
 u = await show({ current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, mine: [{ partId: 'p0', title: '終わった曲', prepStart: T() - 500000, start: T() - 400000 }, { partId: 'p9', title: '自分の曲', prepStart: T() + 300000, start: T() + 400000 }] });
 check(u.mine === 'あなたの登録曲：自分の曲 準備開始の見込み ' + hm(fixed + 300000), '自分の曲は終わった曲を除いた先頭（準備開始の見込み）');
 u = await show({ current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, mine: [{ partId: 'p1', title: '曲A', prepStart: T() - 100000, start: T() - 50000 }] });
 check(u.mine === 'あなたの登録曲：曲A 準備開始の見込み ' + hm(fixed - 100000), '現在進行中の自分の曲も表示する');
 u = await show({ current: { ...part('song', 'p1', '曲A'), phase: 'performing', target: T() + 90000, targetKind: 'End' }, mine: [] });
 check(u.mine === undefined, '自分の曲がなければ表示しない');
 u = await show({ current: null, started: true, next: null, mine: [{ partId: 'p0', title: '終わった曲', prepStart: T() - 500000, start: T() - 400000 }] });
 check(u.badge === '終了' && u.h3 === 'イベントが終了しました' && u.deadline === undefined && u.countdown === undefined && u.mine === undefined && u.next === undefined, 'イベント終了（current:null かつ started）：終了表示だけで、次・自分・カウントダウンなし');
 u = await show({ current: null, started: false, next: null });
 check(u.badge === '開始待ち' && u.h3 === '進行するタイムパートがありません' && !u.full.includes('終了しました'), '未開始で進行するパートがなければ「終了」と言わない');
 u = await show({ current: { ...part('song', 'p1', '<img src=x onerror=window.__xss=1>危険'), phase: 'waiting', target: T() + 600000, targetKind: 'PrepStart' }, started: false });
 check(u.h3 === '<img src=x onerror=window.__xss=1>危険' && await page.locator(PANE + ' img').count() === 0 && !(await page.evaluate(() => window.__xss)), '曲名はHTMLとして実行しない');
 // 日付をまたぐ予定は日付付きで表示
 u = await show({ current: { ...part('song', 'p1', '曲A'), phase: 'waiting', target: T() + 86400000 * 2, targetKind: 'PrepStart' } });
 check(/予定：\d{4}\/\d{1,2}\/\d{1,2} /.test(u.deadline), '開催日と別の日の予定は日付つきで表示する');
 lap('文言');

 // ---- 6 応答の検証：形式違いの200・eventDay:false・エラー ----
 const good = () => fake(T(), 0, {});
 const stale = '最新の進行に更新できませんでした。表示は最後に取得できた内容です。オンスケや終了とは限りません。';
 const failShow = async m => {
  if (m !== 'abort') await reselectRetry(() => { fixed += 20000; mode = m; });
  else { fixed += 20000; mode = m; await page.evaluate(t => { window.name = 'fix:' + t; window.__fix = t; }, fixed); await page.locator('[data-event-tab="main"]').click(); await page.locator(TAB).click(); }
  await page.waitForFunction(s => document.querySelector('[data-ops-pane="progress"]')?.innerText.includes(s), stale);
  await sleep(60);
 };
 await show({ delta: 120000 });
 const base0 = await cur();
 const bad = [];
 const mut = (label, f) => bad.push([label, () => { const b = good(); const r = f(b); return r === undefined ? b : r; }]);
 mut('キーの欠落', b => { delete b.health; });
 mut('余計なキー', b => { b.extra = 1; });
 mut('管理者の項目が参加者投影に混ざる', b => { b.rows = []; });
 mut('serverNowの形式違い', b => { b.serverNow = '2031-01-01 00:00:00'; });
 mut('healthの矛盾（behind）', b => { b.health = { deltaMs: 5, behind: false }; });
 mut('phaseの不正', b => { b.current.phase = 'finished'; });
 mut('phaseと種類の矛盾', b => { b.current.kind = 'transition'; b.current.phase = 'performing'; b.current.targetKind = 'End'; });
 mut('targetKindの矛盾', b => { b.current.targetKind = 'End'; });
 mut('targetの形式違い', b => { b.current.target = 'x'; });
 mut('nextの型違い', b => { b.next = { partId: 'x' }; });
 mut('mineが配列でない', b => { b.mine = {}; });
 mut('startedが真偽値でない', b => { b.started = 'true'; });
 mut('配列', () => []);
 mut('null', () => null);
 for (const [label, f] of bad) {
  await failShow({ status: 200, body: f() });
  const w = await cur();
  check(w.full === base0.full && await page.locator('#retry-progress').count() === 1 && !(await paneText()).includes('進行を読み込めませんでした'), '形式違いの200（' + label + '）は失敗扱い：最後の表示を保ち、更新できない旨と再読み込みを出す');
 }
 await failShow({ status: 200, body: 'not json' });
 check((await cur()).full === base0.full, '形式違いの200（JSONでない本文）も失敗扱い');
 for (const status of [429, 500, 422, 400]) {
  await failShow({ status, body: { error: 'x' } });
  check((await cur()).full === base0.full && await page.locator('#retry-progress').count() === 1, status + ' は失敗扱い：最後の表示を保ち、偽の「終了」「オンスケ」で上書きしない');
 }
 forget(/\/progress$/);
 await failShow('abort');
 check((await cur()).full === base0.full && await page.locator('#retry-progress').count() === 1, '通信失敗は失敗扱い：最後の表示を保つ');
 // 再読み込みで回復
 fixed += 20000; mode = { status: 200, body: fake(fixed, 0, { delta: 0 }) }; await page.evaluate(t => { window.name = 'fix:' + t; window.__fix = t; }, fixed);
 await clickRetryProgress(page);
 await page.waitForFunction(() => !document.querySelector('#retry-progress') && document.querySelector('.schedule-health strong')?.textContent === '順調');
 check(true, '「再読み込み」で取り直すと更新できない旨が消える');
 // eventDay:false になったらタブを取り除く
 fixed += 20000; mode = { status: 200, body: { view: 'participant', serverNow: new Date(fixed).toISOString(), eventDay: false } }; await page.evaluate(t => { window.name = 'fix:' + t; window.__fix = t; }, fixed);
 await page.locator('[data-event-tab="main"]').click(); await page.evaluate(() => { document.querySelector('[data-ops-tab="progress"]').click(); });
 await page.waitForFunction(() => !document.querySelector('[data-ops-tab="progress"]'));
 check(await page.locator(PANE).count() === 0 && (await tabs())[0].startsWith('event:main:true'), 'eventDay:false の応答ではタブとパネルを取り除き、元のタブへ戻す');
 lap('失敗');

 // ---- 7 最初の取得の失敗：偽の成功表示を出さず、再読み込みを出す ----
 await page.evaluate(() => { window.name = ''; });
 const firstFail = async (m, label) => {
  mode = m; await reopen(E);
  await page.waitForSelector(TAB); await page.locator(TAB).click();
  await page.waitForFunction(() => document.querySelector('[data-ops-pane="progress"] #retry-progress'));
  const text = await paneText();
  check(text.includes('進行を読み込めませんでした。') && text.includes('再読み込み') && await page.locator(PANE + ' .participant-progress,' + PANE + ' .schedule-health').count() === 0 && !/オンスケ|ビハインド|イベントが終了しました|開始待ち|進行中/.test(text) && await page.locator(PANE + ' [role=alert]').count() === 1, label + '：偽の「終了」「オンスケ」を出さず、「進行を読み込めませんでした。…」と再読み込みボタンだけ');
 };
 await firstFail({ status: 500, body: { error: 'x' } }, '500');
 await firstFail({ status: 429, body: { error: 'x' } }, '429'); forget(/\/progress$/);
 await firstFail({ status: 422, body: { error: 'x' } }, '422');
 await firstFail({ status: 200, body: { view: 'participant', serverNow: 'x', eventDay: true } }, '形式違いの200');
 await firstFail('abort', '通信失敗');
 // 再読み込みで実サーバーの応答へ回復
 mode = null; await clickRetryProgress(page);
 await waitProgress();
 check(await page.locator('#retry-progress').count() === 0, '再読み込みで実サーバーの応答に回復する');
 // 403／404：何も出さずタブごと取り除く
 for (const status of [403, 404]) {
  mode = { status, body: { error: 'x' } }; await reopen(E); await page.waitForTimeout(500);
  check(await page.locator(TAB).count() === 0 && await page.locator(PANE).count() === 0 && (await tabs()).join(',') === 'event:main:true:0,event:roster:false:-1,event:checkin:false:-1', status + ' は何も出さない（タブ・パネルなし）');
 }
 mode = null;
 lap('最初の失敗');

 // ---- 8 再取得の間隔と停止。共通の自動再取得（WP18）の再描画に乗る。間隔の境界は Date.now を進めて表し、visibilitychange（表示への復帰）で再描画を即時に起こす ----
 await page.evaluate(() => { window.name = ''; });
 asNormal();
 const wake = async () => { await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange'))); await sleep(1100); };
 progressGets.length = 0;
 await reopen(E); await page.waitForSelector(TAB);
 await page.locator(TAB).click(); await page.locator(TAB).focus();
 await sleep(500);
 check(progressGets.length === 1, '開くと1回取得する');
 await page.evaluate(() => { document.querySelector('.hero').dataset.mark = '1'; });
 await wake();
 check(progressGets.length === 1 && await page.evaluate(() => document.querySelector('.hero')?.dataset.mark === undefined), '参加者：10秒に満たないうちは、画面を描き直しても取り直さない');
 check(await page.evaluate(() => document.activeElement?.dataset.opsTab === 'progress') && (await shown()).join(',') === 'progress', '自動再取得で画面が描き直されても、当日進行タブの選択とフォーカスを保つ');
 await page.evaluate(() => { window.__skew = 4500; }); await wake();
 check(progressGets.length === 1, '参加者：10秒に満たない（約8秒）うちは取り直さない');
 await page.evaluate(() => { window.__skew = 10500; }); await wake();
 check(progressGets.length === 2, '参加者：10秒を超えると取り直す');
 await page.evaluate(() => { window.__skew = 25000; window.__hidden = true; });
 await sleep(8200);
 check(progressGets.length === 2, '非表示の間は（間隔を過ぎていても）取り直さない');
 await page.evaluate(() => { window.__hidden = false; document.dispatchEvent(new Event('visibilitychange')); });
 await sleep(1200);
 check(progressGets.length === 3, '表示へ戻ると1回だけ取り直す');
 await page.evaluate(() => { window.__skew = 0; });
 asAdmin();
 progressGets.length = 0;
 await reopen(E); await page.waitForSelector(TAB);
 await sleep(8700);
 const ga = progressGets.slice(), gapsA = ga.slice(1).map((g, i) => g.at - ga[i].at);
 check(ga.length === 2 && gapsA.every(x => x >= 4800), '管理者の再取得は5秒以上の間隔（取得 ' + ga.length + '回・間隔 ' + gapsA.map(x => Math.round(x / 100) / 10).join(',') + '秒）');
 await page.evaluate(() => { window.__skew = 40000; });
 await page.locator('#edit-event').click(); await page.waitForSelector('#commit-edit');
 const editFrom = progressGets.length;
 await sleep(8200);
 check(progressGets.length === editFrom, '編集modeの間は（間隔を過ぎていても）再取得しない');
 await page.locator('#cancel-edit').click();
 await page.evaluate(() => { window.__skew = 0; });
 asNormal();
 lap('間隔');

 // ---- 9 トークン・個人情報が残らない（管理者の応答にある短縮案トークンを含む） ----
 asAdmin();
 const adminView = await projection(E);
 const proposalToken = adminView.proposal?.token;
 check(adminView.view === 'manager' && /^[0-9a-f]{64}$/.test(proposalToken || ''), '（前提）管理者の応答には短縮案のトークンがある');
 await reopen(E); await page.locator(TAB).click(); await waitProgress(); await page.locator(ADMIN).click(); await page.waitForSelector(PANE + ' .live-record-bar');
 const leaks = await page.evaluate(t => JSON.stringify({ html: document.documentElement.outerHTML.includes(t), url: location.href.includes(t), ls: JSON.stringify(Object.entries(localStorage)).includes(t), ss: JSON.stringify(Object.entries(sessionStorage)).includes(t), name: window.name.includes(t), title: document.title.includes(t) }), proposalToken);
 check(!JSON.parse(leaks).html && !JSON.parse(leaks).url && !JSON.parse(leaks).ls && !JSON.parse(leaks).ss && !JSON.parse(leaks).name, '短縮案のトークンをDOM・URL・storageに残さない');
 check(!logs.some(l => l.includes(proposalToken) || /serverNow|proposal|eventDay/.test(l)), '短縮案のトークンや応答の内容をconsoleへ出さない');
 const paneHtml = await page.locator(PANE).evaluate(p => p.outerHTML);
 check(secret.length > 0 && secret.every(x => !paneHtml.includes(x)), '進行パネルに氏名・メールを出さない');
 asNormal();
 lap('非残存');

 // ---- 10 progressStarted（409）の専用文言 ----
 asAdmin();
 await page.goto(base + '/#/events/' + E_STARTED); await page.reload(); await page.waitForFunction(() => document.querySelector('#edit-event,.hero')); await page.locator('#edit-event').click(); await page.waitForSelector('#timetable-section #add-transition');
 await page.locator('#add-transition').click(); await page.waitForSelector('#dialog-body [name=Title]');
 await page.locator('#dialog-body [name=Title]').fill('追加進行'); await page.locator('#dialog-body [name=Duration]').fill('0:30');
 await page.locator('#modal-submit').click(); await page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => /当日進行が始まっている/.test(document.querySelector('#edit-status').textContent));
 const ttText = await page.locator('#edit-status').textContent();
 check(ttText.includes('当日進行が始まっているため、タイムテーブルは変更できません。下書きは保持していますが、保存はできません。') && !ttText.includes('保存できたかどうかを確認できません') && !ttText.includes('保存結果を確認する'), 'タイムテーブルの保存が409 progressStarted：専用文言で、「保存できたか確認できません」とは案内しない');
 check(await page.locator('#commit-edit').isEnabled() && (await page.locator('#dirty-label').textContent()).includes('タイムテーブルに未保存'), '下書きは保持している');
 // 概要の保存（開始・開場の変更を含む保存の409）。応答を差し替えて専用文言を確認する（実サーバーの409は Sem.Progress.Checks／PR⑤）。
 await page.goto(base + '/#/events/' + E_STARTED); await page.reload(); await page.waitForFunction(() => document.querySelector('#edit-event,.hero'));
 await page.route('**/api/ui/events/*/overview', route => route.request().method() === 'POST' ? route.fulfill({ status: 409, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify({ error: 'x', code: 'progressStarted' }) }) : route.fallback());
 await page.locator('#edit-event').click(); await page.waitForSelector('#overview');
 await page.locator('#overview').click(); await page.waitForSelector('.overview-layout');
 if (await page.locator('#dialog-body [name=Location]').inputValue() === '') await page.locator('#dialog-body [name=Location]').fill('合成会場');
 await page.locator('#dialog-body [name=Title]').fill(NAME + '概要変更'); await page.locator('#modal-submit').click();
 await page.waitForFunction(() => !document.querySelector('#dialog').open);
 await page.locator('#commit-edit').click();
 await page.waitForFunction(() => /当日進行が始まっている/.test(document.querySelector('#edit-status').textContent));
 const ovText = await page.locator('#edit-status').textContent();
 check(ovText.includes('当日進行が始まっているため、開始日時・開場日時は変更できません。この2つを元に戻すと、他の項目は保存できます。') && !ovText.includes('保存できたかどうかを確認できません'), '概要の保存が409 progressStarted：専用文言で、「保存できたか確認できません」とは案内しない');
 await page.unroute('**/api/ui/events/*/overview');
 asNormal();
 lap('progressStarted');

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
 check(progressGets.every(g => g.search === ''), '進行のGETは常にクエリなし');
 console.log('  （進行のGET ' + progressGets.length + '・合成データだけ）');
}

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(当日進行UI) タブ=' + await page.evaluate(() => [...document.querySelectorAll('.event-tabs [role=tab]')].map(b => (b.dataset.eventTab || b.dataset.opsTab) + ':' + b.getAttribute('aria-selected')).join(',')).catch(() => '?') + ' / 進行パネル=' + await pick('[data-ops-pane="progress"]') + ' / ダイアログ=' + await page.evaluate(() => document.querySelector('#dialog')?.open).catch(() => '?') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
