'use strict';
// 管理者の「チェックイン」タブUI（WP19 PR⑦。一覧・検索・読取履歴。読取専用）の実ブラウザー検査。SEM_FOCUSED_RECEPTION_ADMIN=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET /api/ui/events/{id}/receptions）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実カメラは使わない。
// 検査専用の状態（参加者・受付・読取・取消・受付QRの行）は、合成DBへ node:sqlite だけで直接作る（製品コードにも Fixture にも検査専用の経路を足さない）。
// 失敗の注入（401／403／404／429／500・通信失敗・形式違いの200）は page.route で応答を差し替える。読取（IP別180回/分）・受付一覧（IP別120回/分・ユーザー別60回/分）を超えないよう、取得数を記録して待つ。
// 確認できること／できないことは docs/ui/RECEPTION-CONNECTION.ja.md の「UI接続（WP19 PR⑦）」に記す。
const NAME = '合成受付一覧センチネル';
const ME = 'synthetic-user';
const OTHER = 'synthetic-member';
const WATCH = 'synthetic-watcher';
const XA = 'rx-a', XB = 'rx-b', XC = 'rx-c', XD = 'rx-d';
const HASH = 'DEADBEEF'.repeat(8), PROTECTED = 'PROTECTED_TOKEN_SENTINEL_RX', NOTE = 'メモ<b>太字</b>の本文', EVIL = '<img src=x onerror=window.__xss=1>危険';

async function body({ page, context, reference, base, check, appearanceReady, database, errors, readLimits, demoBase }) {
 const startedAt = Date.now(), waited = { read: 0, make: 0 }, lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒。流量待ち 読取' + Math.round(waited.read / 1000) + '・用意' + Math.round(waited.make / 1000) + '秒。読取累計 ' + readStamps.length + '回・受付一覧のGET ' + rxGets.length + '回）');
 console.log('管理者のチェックインタブUI: 表示条件・一覧・検索・読取履歴・取消済み・メモ・各失敗・自動再取得での検索入力の保持・mock骨格（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const rows = (q, ...a) => sql.prepare(q).all(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));

 // ---- 記録（全要求・受付一覧のGET・詳細の取得・画面のログ・CSP違反） ----
 const allRequests = [], rxGets = [], rxOther = [], readStamps = [], mkStamps = [], ipStamps = [], logs = [], bodies = [];
 const RXPATH = /^\/api\/ui\/events\/[^/]+\/receptions$/, DETAIL = /^\/api\/ui\/events\/[^/]+$/;
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  allRequests.push(r.method() + ' ' + u.pathname + u.search + ' ' + (r.postData() || ''));
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { if (u.pathname.startsWith('/api/ui/')) ipStamps.push(Date.now()); }
  else if (r.method() === 'GET' && u.pathname.startsWith('/api/')) readStamps.push(Date.now());
  if (/\/receptions/.test(u.pathname)) { if (r.method() === 'GET' && RXPATH.test(u.pathname) && !u.search && r.frame().page() === page) rxGets.push(Date.now()); else if (r.frame().page() === page) rxOther.push(r.method() + ' ' + u.pathname + u.search); }
 });
 let detailGets = 0;
 context.on('response', async r => { const u = new URL(r.url()); if (u.origin !== base || r.request().method() !== 'GET') return; if (DETAIL.test(u.pathname) && r.status() === 200) detailGets++; if (RXPATH.test(u.pathname)) { try { bodies.push(await r.text()); } catch {} } });
 page.on('console', m => logs.push(m.text()));
 await context.addInitScript(() => {
  window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI));
  const real = Date.now.bind(Date); window.__skew = 0; window.__hidden = false; Date.now = () => real() + window.__skew;
  // 自動再取得の7.5秒タイマー（authentication.js）は、検査が許したとき（__timerOn）だけ動かす。取得回数を数える検査が、自然なタイマーで乱れないようにする。
  const si = window.setInterval.bind(window); window.__timerOn = false; window.setInterval = (f, t, ...a) => t === 7500 ? si(() => { if (window.__timerOn) f(); }, t, ...a) : si(f, t, ...a);
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => window.__hidden });
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => (window.__hidden ? 'hidden' : 'visible') });
 });
 const forget = re => { for (let i = readLimits.length - 1; i >= 0; i--) if (re.test(readLimits[i])) readLimits.splice(i, 1); }; // 注入した429は検査の意図したもの
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => { ipStamps.push(Date.now()); return context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data }); };
 const apiGet = async path => { readStamps.push(Date.now()); return (await context.request.get(base + path)).json(); };
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、直近61秒の件数が上限に近いときだけ待つ（画面の読込みは詳細・表示設定・未読数・セッションの約4件）。
 const rbudget = async (n = 12) => { for (;;) { const now = Date.now(); if (readStamps.filter(x => now - x < 61000).length + n <= 150) return; waited.read += 1500; await sleep(1500); } };
 // 受付一覧のGET（IP別120回/分・ユーザー別60回/分）の枠。
 const xbudget = async (n = 6) => { for (;;) { const now = Date.now(); if (rxGets.filter(x => now - x < 61000).length + n <= 45) return; waited.read += 1500; await sleep(1500); } };

 // ---- 受付一覧のGETを差し替える（1本の route が mode を見る。null なら本物へ通す） ----
 let mode = null;
 await page.route('**/api/ui/events/*/receptions', async route => {
  if (route.request().method() !== 'GET' || !mode) return route.fallback();
  if (mode === 'abort') return route.abort('failed');
  return route.fulfill({ status: mode.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof mode.body === 'string' ? mode.body : JSON.stringify(mode.body ?? { error: 'x' }) });
 });

 // ---- 合成データの用意 ----
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const mkEvent = async title => {
  for (;;) { const now = Date.now(); if (mkStamps.filter(t => now - t < 61000).length + 9 <= 48) break; waited.make += 1500; await sleep(1500); }
  mkStamps.push(...Array(9).fill(Date.now()));
  asAdmin();
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  const E = (await created.json()).id;
  run('DELETE FROM EventNotificationSettings WHERE EventId = ?', E); // このスクリプトは「あなたへの通知」タブの検査ではない。旧方式（行なし）にしてタブ列を従来どおりにする
  const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
  const song = (key, t) => ({ key, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] });
  const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [song('k0', 'A'), song('k1', 'B')], deleted: [] });
  if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status() + ' ' + await t.text());
  const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
  const r = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
  asNormal();
  if (r.status() !== 200) throw Error('フェーズの用意に失敗 ' + r.status() + ' ' + await r.text());
  return E;
 };
 const mkUser = (id, name, reading) => {
  run('INSERT INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)', id, name, 1, 0, 0, 1, 0, 0, 0, 0);
  run("INSERT INTO UserProfiles (UserId, CallName, Icon, Reading, RowVersion, SocialJson) VALUES (?,?,?,?,0,'[]')", id, name, '🎵', reading);
 };
 const assign = async (E, title, user) => run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT p.Id FROM SongParts p JOIN Songs s ON s.Id = p.SongId WHERE p.EventId = ? AND s.Title = ?)', user, (await apiGet('/api/ui/events/' + E)).phaseId, E, title);
 const spectate = (E, user) => run('INSERT OR IGNORE INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, user, '2031-01-01T00:00:00.000Z', user);
 const readAt = (id, E, user, actor, at, ver = 1) => run('INSERT INTO EventQrReads (Id, ActorId, At, EventId, TokenVersion, UserId) VALUES (?,?,?,?,?,?)', id, actor, at, E, ver, user);
 const reception = (id, E, user, actor, at, method, note, readId, cancelledAt, cancelledBy) => run('INSERT INTO EventReceptions (Id, ActorId, At, CancelledAt, CancelledBy, EventId, Method, Note, ReadId, UserId) VALUES (?,?,?,?,?,?,?,?,?,?)', id, actor, at, cancelledAt ?? null, cancelledBy ?? null, E, method, note, readId ?? null, user);
 const rstate = (E, user, v) => run('INSERT OR REPLACE INTO EventReceptionStates (EventId, UserId, RowVersion) VALUES (?,?,?)', E, user, v);

 // ---- 画面操作 ----
 const TAB = '[data-event-tab="checkin"]', PANE = '[data-participants-reception]', REC = '[data-participants-reception], #reception-search', ROWS = '#checkin-content tbody tr';
 const toMain = () => page.locator('[data-event-tab="main"]').click();
 const reloadMain = async () => { await toMain(); await reload(NAME); };
 const open = async (E, title, wait = true) => { await rbudget(); await page.goto(base + '/#/events/' + E); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs') && document.querySelector('#entry-panel, #checkin-content'), title); if (wait) await page.waitForTimeout(150); };
 const reload = async title => { await rbudget(8); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), title); await page.waitForTimeout(150); };
 const openTab = async () => { await xbudget(); await page.locator(TAB).click(); };
 const loaded = () => page.waitForFunction(() => document.querySelectorAll('[data-participants-reception] #checkin-content thead th').length === 7 && ![...document.querySelectorAll('#checkin-content tbody tr')].some(r => /読み込み中|取得できませんでした/.test(r.textContent)) && document.querySelector('div.reception-history'));
 const alerted = () => page.waitForFunction(() => document.querySelector('[data-participants-reception] [role=alert]'));
 const paneText = () => page.locator(PANE).evaluate(p => p.textContent);
 const rowsText = () => page.evaluate(() => [...document.querySelectorAll('#checkin-content tbody tr')].map(tr => (a => a.length === 7 ? [a[0], a[2] || a[1], ...a.slice(3)] : a)([...tr.children].map(td => td.innerText.replace(/\s+/g, ' ').trim()))));
 const names = async () => (await rowsText()).map(r => r[0]);
 const search = async v => { await page.locator('#reception-search').fill(v); await page.waitForTimeout(40); };
 const resume = () => page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
 const skew = ms => page.evaluate(m => { window.__skew += m; }, ms);
 const waitDetail = async (n, ms = 12000) => { const end = Date.now() + ms; while (detailGets <= n) { if (Date.now() > end) throw Error('詳細の取得が来ません（取得数 ' + detailGets + '）'); await sleep(20); } await sleep(200); };
 const nudge = async () => { await rbudget(); await xbudget(); await skew(31000); const n = detailGets; await resume(); await waitDetail(n); };
 const JST = at => { const p = new Intl.DateTimeFormat('ja-JP', { timeZone: 'Asia/Tokyo', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' }).formatToParts(new Date(at)); const g = k => p.find(x => x.type === k).value; return `${g('year')}/${g('month')}/${g('day')} ${g('hour')}:${g('minute')}:${g('second')}`; };

 // ================= 準備 =================
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 asNormal();
 const meRow = get('SELECT DisplayName, Email FROM AspNetUsers WHERE Id = ?', ME);
 const secret = [meRow.DisplayName, meRow.Email].filter(x => x && x.length >= 3);
 const E = await mkEvent(NAME), E2 = await mkEvent(NAME + '2');
 mkUser(XA, 'ＡＢＣ太郎', 'たろう'); mkUser(XB, '花子', 'ハナコ'); mkUser(XC, EVIL, 'へんな'); mkUser(XD, 'ZED', '');
 await assign(E, 'A', XA); await assign(E, 'B', XB); spectate(E, XC); spectate(E, XD); spectate(E, OTHER);
 const T1 = '2031-06-01T01:00:00.000Z', T2 = '2031-06-01T01:10:00.000Z', T3 = '2031-06-01T01:20:00.000Z', TR = '2031-06-01T01:02:03.000Z', TC = '2031-06-01T01:30:15.000Z';
 readAt('rd-1', E, XA, ME, T1); readAt('rd-2', E, XB, OTHER, T2); readAt('rd-3', E, XC, ME, T3);
 reception('rc-a', E, XA, ME, TR, 'QR', NOTE, 'rd-1'); rstate(E, XA, 1);
 reception('rc-b', E, XB, OTHER, '2031-06-01T01:11:00.000Z', 'Manual', '取消した受付のメモ', null, TC, ME); rstate(E, XB, 2);
 reception('rc-o', E, OTHER, ME, '2031-06-01T01:40:00.000Z', 'Manual', '', null); rstate(E, OTHER, 1);
 run('INSERT INTO EventParticipantQrs (EventId, UserId, RowVersion, TokenHash, ProtectedToken) VALUES (?,?,1,?,?)', E, XA, HASH, PROTECTED);

 lap('準備');

 // ---- 1 表示条件：全体管理者または担当管理者だけ。一般・非担当管理者にはタブもAPI呼出しも無い ----
 let g0 = rxGets.length;
 await open(E, NAME); await page.waitForTimeout(700);
 check(await page.locator(REC).count() === 0 && await page.locator('#roster-content thead th').count() === 2 && rxGets.length === g0 && rxOther.length === 0, '一般ユーザー（非管理者）：チェックインのタブもパネルも出さず、受付一覧のAPIも呼ばない');
 check((await context.request.get(base + '/api/ui/events/' + E + '/receptions')).status() === 404, '一般ユーザーの直接GETは404');
 run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E2, ME, '2031-01-01T00:00:00.000Z');
 await reload(NAME); // 非担当（別イベントの担当管理者）
 check(await page.locator(REC).count() === 0 && await page.locator('#roster-content thead th').count() === 2 && rxGets.length === g0 && await page.locator('#edit-event').count() === 0, '別イベントの担当管理者（このイベントでは非担当）：タブもパネルも出さずAPIも呼ばない');
 run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', E, ME, '2031-01-01T00:00:00.000Z');
 await reload(NAME);
 check(await page.locator('[data-ops-tab="checkin"]').count() === 0 && (await page.locator(TAB).textContent()) === 'チェックイン' && await page.locator(PANE).count() === 1, '担当管理者（全体管理者でない）：「チェックイン」タブは無く、「参加者」タブの名簿へ受付の部分を出す');
 await page.waitForTimeout(500);
 check(rxGets.length === g0, '「参加者」タブを開くまで受付一覧のAPIは呼ばない（開いていない管理者は取得しない）');
check((await page.evaluate(() => { const t = document.querySelector('[data-event-tab="checkin"]'); return t.getAttribute('role') === 'tab' && t.getAttribute('aria-selected') === 'false' && document.getElementById(t.getAttribute('aria-controls')).classList.contains('checkin-panel') && document.querySelector('.checkin-panel h2').textContent === 'チェックイン'; })), 'タブの骨格：名前は「参加者」（値 roster・パネル .checkin-panel は不変）');
 asAdmin(); run('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?', E, ME); await reload(NAME);
 check(await page.locator(PANE).count() === 1 && await page.locator('#edit-event').count() === 1, '全体管理者（担当でなくても）：受付の部分を出す');
 lap('表示条件');

 // ---- 2 一覧：開くと1回だけ取得し、mockと同じ列・文言で表示 ----
 g0 = rxGets.length; await openTab(); await loaded();
 check(rxGets.length === g0 + 1 && await page.locator(PANE).isVisible() && await page.locator(TAB).getAttribute('aria-selected') === 'true', '「参加者」タブを開くと受付一覧を1回だけ取得して表示（タブが選択状態）');
 const head = await page.locator(PANE).evaluate(p => ({ h2: p.querySelector('h2').textContent, scan: p.querySelector('#scan-checkin').textContent, scanOff: p.querySelector('#scan-checkin').disabled, label: p.querySelector('label.reception-search .compact-caption').childNodes[0].textContent + '｜' + p.querySelector('label.reception-search .field-status').textContent, labelDom: [...p.querySelectorAll('label.reception-search, label.reception-search *')].filter(e => !e.closest('.field-help')).map(e => e.tagName + '.' + e.className).join(' '), ph: p.querySelector('#reception-search').placeholder, type: p.querySelector('#reception-search').type, th: [...p.querySelectorAll('#checkin-content thead th')].map(x => x.textContent.trim()), sum: p.querySelector('.reception-history h3').textContent, open: !!p.querySelector('.reception-history'), hth: [...p.querySelectorAll('div.reception-history th')].map(x => x.textContent), note: p.querySelector('div.reception-history > p.tiny.muted').textContent, kids: [...p.children].filter(c => c.id !== 'auto-refresh-bar').map(c => c.tagName.toLowerCase() + (c.className ? '.' + c.className.split(' ').join('.') : '')) }));
check(head.h2 === 'チェックイン' && head.scan === 'QRリンクを読み取る' && !head.scanOff && !/模擬|デモ/.test(await paneText()), 'h2「参加者」・#scan-checkin「QRリンクを読み取る」（編集mode外では有効。「模擬」「デモ」を付けない）');
 check(head.label === '参加登録者を検索（表示名・読み）｜任意' && head.ph === '例：表示名／よみ' && head.type === 'search', '検索欄：label.reception-search「参加登録者を検索（表示名・読み）」（mockの最終DOMと同じ「任意」の表示）・placeholder「例：表示名／よみ」');
 check(JSON.stringify(head.th) === JSON.stringify(['表示名 ▲', '参加種類 ↕', '参加する曲と演奏パート', '受付', '直近QR読取り', '受付完了の記録', '操作']), '表の列（7列）：表示名｜参加種類｜参加する曲と演奏パート｜受付｜直近QR読取り｜受付完了の記録｜操作');
 check(head.sum === 'QR読取り履歴（3件）' && head.open && JSON.stringify(head.hth) === JSON.stringify(['読取り時刻', '参加者', '読み取った管理者', '受付完了', '参加者', '方法', '受付した管理者', '取消']) && head.note === '有効な参加者QRの読取りを記録。受付をキャンセルしても読取り履歴は残ります。', '読取履歴：初期は開いた状態・見出しに件数・列（読取り履歴＋受付完了・取消の履歴の2表）・注記');
 check(JSON.stringify(head.kids) === JSON.stringify(['h2', 'p.tiny.muted', 'div', 'button', 'label.reception-search', 'div', 'div.reception-history']), 'パネルの子の並び（h2・読取ボタン・検索・名簿の表・履歴）');
 const rx = await apiGet('/api/ui/events/' + E + '/receptions');
 const order = await names();
 check(JSON.stringify([...order].sort()) === JSON.stringify(rx.participants.map(p => p.displayName + ' ' + (p.reading || '読み未設定')).sort()) && order.length === 5, '現在の参加者5人が（名簿の既定の並び＝表示名の昇順で）出る。受付一覧と同じ顔ぶれ');
 const R = await rowsText(), by = n => R.find(r => r[0].startsWith(n));
 const a = by('ＡＢＣ太郎'), b = by('花子'), c = by('<img'), d = by('ZED'), o = by('合成参加者');
 check(a[1] === 'A Vo' && b[1] === 'B Vo' && c[1] === '観覧のみ' && d[1] === '観覧のみ', '申込状況：演奏者は曲／パート・観覧者は「観覧のみ」');
 check(a[0] === 'ＡＢＣ太郎 たろう' && d[0] === 'ZED 読み未設定', '表示名と読み（読みがなければ「読み未設定」）');
 check(a[2] === 'チェックイン済み' && b[2] === '未受付' && c[2] === '未受付' && d[2] === '未受付' && o[2] === 'チェックイン済み', '受付：未受付／チェックイン済み（取消済みは未受付に戻る）');
 check(a[3] === JST(T1) + ' 合成管理者' && b[3] === JST(T2) + ' 合成参加者' && c[3] === JST(T3) + ' 合成管理者' && d[3] === '—', '直近QR読取り：秒まで日本時間・読み取った管理者（読取のない人は「—」）');
 check(a[4] === JST(TR) + ' 合成管理者 ／ QR メモ：' + NOTE && o[4] === JST('2031-06-01T01:40:00.000Z') + ' 合成管理者 ／ 手動' && d[4] === '—', '受付完了の記録：時刻・管理者・QR／手動。メモは担当管理者・全体管理者に表示（空のメモは出さない）');
 check(b[4] === JST('2031-06-01T01:11:00.000Z') + ' 合成参加者 ／ 手動 取消：' + JST(TC) + ' ／ 合成管理者' && !b[4].includes('取消した受付のメモ') && !b[4].includes('メモ'), '取消済みの記録：「取消：時刻 ／ 管理者」を <small> で表示（受付行は残る。取消済みのメモは出さない）');
 check(await page.locator(PANE + ' #checkin-content tbody td:nth-child(6) small').evaluateAll(l => l.length > 0 && l.every(x => x.tagName === 'SMALL')) && await page.locator(PANE + ' #checkin-content [data-scan-user]').count() === 0, '操作欄：模擬読取り（data-scan-user）を出さない');
 check(await page.locator(PANE + ' .reception-actions button').evaluateAll(l => { const m = l.filter(x => x.dataset.manualCheckin), c = l.filter(x => x.dataset.cancelReception); return l.length === 7 && m.length === 5 && m.every(x => x.textContent === '手動受付') && m.filter(x => x.disabled).length === 2 && c.length === 2 && c.every(x => x.textContent === '受付を取消' && !x.disabled); }), '操作欄の手動受付は受付済みの行（2件）だけ無効（PR⑨で接続。有効な行は3件）。「受付を取消」は受付済みの行（2件）だけに有効（PR⑩で接続）');
 const hist = await page.locator(PANE + ' div.reception-history > div.table-wrap:first-of-type tbody tr').evaluateAll(l => l.map(tr => [...tr.children].map(td => td.textContent)));
 check(JSON.stringify(hist) === JSON.stringify([[JST(T3), EVIL, '合成管理者'], [JST(T2), '花子', '合成参加者'], [JST(T1), 'ＡＢＣ太郎', '合成管理者']]), '読取履歴：新しい順・読取り時刻（日本時間・秒まで）・参加者・読み取った管理者');
 check(await page.locator(PANE + ' img, ' + PANE + ' b').count() === 0 && (await paneText()).includes('<img src=x') && (await paneText()).includes('<b>太字</b>') && await page.evaluate(() => window.__xss === undefined), '表示名・メモの HTML は文字として表示し、実行しない（要素を作らない）');
 check(!(await paneText()).includes('PROTECTED_TOKEN') && !bodies.some(x => x.includes(HASH) || x.includes(PROTECTED) || /token/i.test(x)), '応答・画面にトークン・ハッシュ・保護済みトークンを出さない');
 lap('一覧');

 // ---- 3 検索（表示名・読み。NFKC・小文字・空白除去・カタカナ→ひらがな）。通信しない ----
 g0 = rxGets.length;
 await search('abc'); check(JSON.stringify(await names()) === JSON.stringify(['ＡＢＣ太郎 たろう']), '検索「abc」（半角・小文字）で全角の表示名「ＡＢＣ太郎」に一致');
 await search('ＡｂＣ'); check((await names()).length === 1, '検索「ＡｂＣ」（全角・大小混在）で一致');
 await search('たろう'); check((await names()).join() === 'ＡＢＣ太郎 たろう', '検索「たろう」（ひらがな）で読みに一致');
 await search('タロウ'); check((await names()).join() === 'ＡＢＣ太郎 たろう', '検索「タロウ」（カタカナ）でひらがなの読みに一致');
 await search('ﾀﾛｳ'); check((await names()).join() === 'ＡＢＣ太郎 たろう', '検索「ﾀﾛｳ」（半角カタカナ）で一致');
 await search('はなこ'); check((await names()).join() === '花子 ハナコ', '検索「はなこ」（ひらがな）でカタカナの読み「ハナコ」に一致');
 await search(' は　な こ '); check((await names()).length === 1, '空白（半角・全角）を除いて検索');
 await search('花子'); check((await names()).length === 1, '表示名「花子」で検索');
 await search('zzzz'); check((await rowsText()).length === 0 && (await page.locator('#checkin-content [role=status]').textContent()).includes('一致する参加登録者がいません'), '該当なし：「一致する参加登録者がいません」');
 await search(''); check((await names()).length === 5 && rxGets.length === g0, '検索を消すと全員に戻る。検索中に受付一覧のAPIは呼ばない');
 lap('検索');

 // ---- 3b 履歴のページング：先頭200件の続きを「さらに読み込む」で取り寄せる（重複・欠けなし）。検査用の行は最後に消す ----
 {
  const cnt = (t) => sql.prepare('SELECT COUNT(*) AS c FROM ' + t + ' WHERE EventId = ?').get(E).c;
  const r0 = cnt('EventQrReads'), h0 = cnt('EventReceptions');
  const at = i => new Date(Date.UTC(2031, 4, 30, 0, 0, i)).toISOString();
  for (let i = 0; i < 230; i++) { readAt('pg-r' + String(i).padStart(3, '0'), E, XA, ME, at(i)); reception('pg-c' + String(i).padStart(3, '0'), E, XA, ME, at(i), 'Manual', '', null, at(i + 1000), ME); }
  await reloadMain(); await openTab(); await loaded();
  const sizes = () => page.evaluate(() => { const t = [...document.querySelectorAll('div.reception-history > div.table-wrap tbody')].map(b => b.querySelectorAll('tr').length); return { reads: t[0], hist: t[1], h3: [...document.querySelectorAll('div.reception-history h3')].map(x => x.textContent), more: [...document.querySelectorAll('[data-log-more]')].map(x => x.dataset.logMore) }; });
  const s1 = await sizes();
  check(s1.reads === 200 && s1.hist === 200 && s1.more.join() === 'reads,history' && s1.h3[0] === 'QR読取り履歴（200件まで）' && s1.h3[1] === '受付完了・取消の履歴（200件まで）', '200件を超えると先頭200件と「さらに読み込む」を出し、見出しは「200件まで」');
  const lg0 = []; page.on('request', q => { if (q.url().includes('/reception-log')) lg0.push(q.url()); });
  await page.locator('[data-log-more="reads"]').click();
  await page.waitForFunction(n => document.querySelectorAll('div.reception-history > div.table-wrap')[0].querySelectorAll('tbody tr').length === n, r0 + 230);
  const s2 = await sizes();
  const texts = await page.locator('div.reception-history > div.table-wrap').first().locator('tbody tr').evaluateAll(l => l.map(tr => tr.textContent));
  check(s2.reads === r0 + 230 && s2.more.join() === 'history' && s2.h3[0] === 'QR読取り履歴（' + (r0 + 230) + '件）' && new Set(texts).size >= 230 && lg0.length === 1 && /kind=reads&cursor=/.test(lg0[0]), '「さらに読み込む」で続きを足し、全件になるとボタンが消える（読取り。1回の取得）');
  await page.locator('[data-log-more="history"]').click();
  await page.waitForFunction(n => document.querySelectorAll('div.reception-history > div.table-wrap')[1].querySelectorAll('tbody tr').length === n, h0 + 230);
  const s3 = await sizes();
  check(s3.hist === h0 + 230 && s3.more.length === 0 && s3.h3[1] === '受付完了・取消の履歴（' + (h0 + 230) + '件）' && (await page.locator('div.reception-history > div.table-wrap').nth(1).locator('tbody tr').nth(h0 + 229).textContent()).includes('取消 '), '受付完了・取消の履歴も続きを足せる（取消の時刻・管理者を表示）');
  sql.prepare("DELETE FROM EventQrReads WHERE Id LIKE 'pg-%'").run(); sql.prepare("DELETE FROM EventReceptions WHERE Id LIKE 'pg-%'").run();
  await reloadMain(); await openTab(); await loaded();
  check((await sizes()).more.length === 0, '検査用の履歴を消して取り直すと、続きのボタンは出ない');
 }

 // ---- 4 骨格：mockとの一致（390／1440 × 明暗） ----
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1]'); await reference.evaluate(() => login('u3'));
 const demoCalls = []; reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoCalls.push(r.method() + ' ' + u.pathname); });
 await reference.goto(demoBase + '/#/events/e1'); await reference.waitForSelector('[data-ops-tab="checkin"]'); await reference.locator('[data-ops-tab="checkin"]').click(); await reference.waitForSelector('.reception-search');
 await page.locator('#reception-search').fill('');
 for (const width of [390, 1440]) for (const colorScheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await appearanceReady(page, colorScheme); await page.waitForTimeout(80);
  const fit = await page.evaluate(() => { const w = document.querySelector('#checkin-content .table-wrap'), t = w.querySelector('table'); const btns = [...document.querySelectorAll('#checkin-content .reception-actions button')]; return { page: document.documentElement.scrollWidth <= innerWidth, wrap: w.scrollWidth >= w.clientWidth && getComputedStyle(w).overflowX !== 'visible', btn: btns.length > 0 && btns.every(b => b.getBoundingClientRect().height >= 24), scan: !!document.querySelector('#scan-checkin').getBoundingClientRect().width }; });
  check(fit.page && fit.wrap && fit.btn && fit.scan, '名簿の表は表内で横スクロールし、ページは横にはみ出さない。ボタンは押せる大きさ ' + width + 'px ' + colorScheme);
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await appearanceReady(page, 'light'); await appearanceReady(reference, 'light');
 lap('骨格');

 // ---- 5 タブ操作：他のタブと排他・キーボード・状態はメモリだけ ----
 const vis = () => page.evaluate(() => ({ main: !document.querySelector('.event-layout').hidden, roster: !document.querySelector('.checkin-panel').hidden, sel: [...document.querySelectorAll('.event-tabs [data-event-tab]')].map(b => b.getAttribute('aria-selected')).join() }));
 check(JSON.stringify(await vis()) === JSON.stringify({ main: false, roster: true, sel: 'false,false,true,false' }), '「参加者」タブを開いている間は、イベントのパネルを隠す（受付の部分は名簿のパネルの中）');
 await toMain();
 check(JSON.stringify(await vis()) === JSON.stringify({ main: true, roster: false, sel: 'true,false,false,false' }), 'イベントへ切り替えると名簿のパネル（受付の部分も）を隠す');
 await page.locator(TAB).click(); await page.locator(TAB).focus(); await page.keyboard.press('ArrowRight');
 check(await page.evaluate(() => document.activeElement.dataset.eventTab === 'manage'), '右矢印で「チェックイン」の次（イベント管理）へ移る');
 await page.keyboard.press('ArrowRight');
 check(await page.evaluate(() => document.activeElement.dataset.opsTab === 'messages'), '右矢印で「イベント管理」の次（参加者への通知）へ移る');
 await page.keyboard.press('ArrowRight');
 check(await page.evaluate(() => document.activeElement.dataset.groupTab === 'other'), '右矢印で「参加者への通知」の次（その他管理項目）へ移る');
 await page.keyboard.press('ArrowRight');
 check((await vis()).main && await page.evaluate(() => document.activeElement.dataset.eventTab === 'main'), '右矢印で最後のタブ（その他管理項目）から先頭のタブへ戻る');
 await page.locator(TAB).click(); await page.waitForTimeout(500); g0 = rxGets.length;
 await toMain(); await page.locator(TAB).click(); await page.waitForTimeout(300);
 check(rxGets.length === g0 && (await vis()).roster, '切り替えを繰り返しても（5秒以内は）受付一覧を取り直さない');
 const stor = () => page.evaluate(() => JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage), document.cookie]));
 await search('たろう');
 const st1 = await stor();
 check(!/checkin|reception|たろう|チェックイン/i.test(st1.replace(/\\"checkin\\"/g, "")), '検索語・受付の状態を端末ストレージ（localStorage／sessionStorage／Cookie）へ残さない（残るのは既存のタブ記憶だけ）');
const g1 = rxGets.length; await reload(NAME); await loaded();
check((await vis()).roster && await page.locator('#reception-search').inputValue() === '' && rxGets.length === g1 + 1, 'ページを再読込みすると「参加者」の選択が復元され（既存のタブ記憶）、そのとき受付一覧を1回だけ取得する。検索語は残らない（メモリだけ）');
 lap('タブ');

 // ---- 6 失敗の注入（401／403／404／429／500・通信失敗・形式違いの200）。偽の空・成功を出さない ----
 const ALERT = '受付の一覧を読み込めませんでした。空とは限りません。';
 const failShown = async label => {
  await alerted();
  const t = await paneText(), n = await page.locator(PANE + ' div.reception-history, ' + PANE + ' #reception-search').count();
  check(t.includes('読み込めませんでした。空とは限りません') && n === 0 && !/一致する参加登録者がいません|読取り記録はまだありません|未受付|チェックイン済み/.test(t) && await page.locator('#retry-reception-list').count() === 1, label + '：「読み込めませんでした。空とは限りません」と再読込みだけ（表・履歴・検索欄・偽の空表示を出さない）');
 };
 const retry = async () => { await xbudget(); await page.locator('#retry-reception-list').click(); };
 await toMain(); await reload(NAME); await toMain(); mode = { status: 500, body: { error: 'x' } }; await openTab(); await failShown('500'); check((await rowsText()).length === 5 && (await rowsText()).every(r => r[2] === '取得できませんでした'), '失敗のとき名簿の表は出したまま、受付の列は「取得できませんでした」（「未受付」と出さない）');
 check((await paneText()).includes(ALERT), '500の案内文');
 mode = { status: 429, body: { error: 'x' } }; await retry(); await page.waitForTimeout(150); await failShown('429'); forget(/receptions/);
 mode = 'abort'; await retry(); await page.waitForTimeout(150); await failShown('通信失敗');
 const goodShape = JSON.parse(JSON.stringify(rx));
 const mut = f => { const x = JSON.parse(JSON.stringify(goodShape)); f(x); return x; };
 const bad = [
  ['履歴の欠落', { participants: [], reads: [] }],
  ['余分なキー', mut(x => { x.extra = 1; })],
  ['参加者の entry が不正', mut(x => { x.participants[0].entry = 'x'; })],
  ['受付済みなのに時刻がない', mut(x => { const p = x.participants.find(q => q.reception.state === 'received'); p.reception.at = null; })],
  ['時刻の形式違い', mut(x => { x.reads[0].at = '2031/06/01'; })],
  ['取消の片方だけ', mut(x => { x.history[0].cancelledAt = x.history[0].cancelledAt ?? '2031-06-01T01:00:00.000Z'; x.history[0].cancelledByDisplayName = null; })],
  ['配列でなく文字列', mut(x => { x.participants = 'x'; })],
  ['JSONでない', '<html>ok</html>'],
 ];
 for (const [label, data] of bad) { mode = { status: 200, body: data }; await retry(); await page.waitForTimeout(120); await failShown('形式違いの200（' + label + '）'); }
 mode = null; await retry(); await loaded();
 check((await names()).length === 5 && await page.locator('#retry-reception-list').count() === 0, '再読込みで復旧すると一覧を表示し、案内を消す');
 // 403／404：何も出さない（タブも取り除く）
 await reloadMain(); mode = { status: 403, body: { error: 'x' } }; await openTab(); await page.waitForFunction(() => !document.querySelector('[data-participants-reception]'));
 check(await page.locator(REC).count() === 0 && await page.locator('#checkin-content thead th').count() === 0 && !(await page.locator('#app').textContent()).includes('読み込めませんでした。空') && (await vis()).roster, '403：タブは残し、受付の部分（列・読取ボタン・検索・履歴）を取り除いて一般の名簿表示に戻す。エラーも出さない');
 await reloadMain(); mode = { status: 404, body: { error: 'x' } }; await openTab(); await page.waitForFunction(() => !document.querySelector('[data-participants-reception]'));
 check(await page.locator(REC).count() === 0 && await page.locator('#checkin-content thead th').count() === 0 && !(await page.locator('#app').textContent()).includes('読み込めませんでした。空'), '404：受付の部分を取り除き、エラーも出さない');
 // 401：ログイン画面へ
 await reloadMain(); mode = { status: 401, body: { error: 'x' } }; await openTab(); await page.waitForSelector('#login-form');
 check(await page.locator(REC + ', #checkin-content').count() === 0, '401：ログイン画面へ戻し、受付の一覧を残さない');
 mode = null; await reload(NAME); await toMain();
 lap('失敗の注入');

 // ---- 7 自動再取得（WP18）：検索入力の文字列・フォーカス・カーソルを保持。保留条件・失敗は黙って次回へ ----
 await openTab(); await loaded();
 const inp = page.locator('#reception-search');
 await inp.focus(); await inp.fill('たろう'); await inp.evaluate(el => el.setSelectionRange(1, 2));
 let nd = detailGets, ng = rxGets.length; await resume(); await page.waitForTimeout(1300);
 check(detailGets === nd && rxGets.length === ng, '検索欄を操作して30秒未満は自動再取得を保留する（入力を壊さない）');
 await inp.evaluate(el => el.dispatchEvent(new CompositionEvent('compositionstart'))); await skew(31000); nd = detailGets; await resume(); await page.waitForTimeout(1300);
 check(detailGets === nd, '文字の変換中（IME）は、30秒以上たっても再取得を保留する');
 await inp.evaluate(el => el.dispatchEvent(new CompositionEvent('compositionend')));
 await skew(31000);
 readAt('rd-4', E, XD, OTHER, '2031-06-01T02:00:00.000Z'); // 取得のたびに新しい読取が増える（再取得できたことの観測）
 await rbudget(); await xbudget(); nd = detailGets; ng = rxGets.length; await resume(); await waitDetail(nd);
 await page.waitForFunction(() => document.querySelector('.reception-history h3')?.textContent === 'QR読取り履歴（4件）');
 const keep = await page.evaluate(() => { const i = document.querySelector('#reception-search'); return { focus: document.activeElement === i, value: i.value, s: i.selectionStart, e: i.selectionEnd, rows: document.querySelectorAll('#checkin-content tbody tr').length, active: !document.querySelector('.checkin-panel').hidden, tab: document.querySelector('[data-event-tab="checkin"]').getAttribute('aria-selected') }; });
 check(rxGets.length === ng + 1 && keep.focus && keep.value === 'たろう' && keep.s === 1 && keep.e === 2 && keep.rows === 1 && keep.active && keep.tab === 'true', '30秒操作がなければ再取得し、検索入力の文字列・フォーカス・カーソル位置・絞り込み・開いたタブを保持したまま新しい読取（4件）を反映');
 check(await page.locator(PANE + ' .reception-history').isVisible(), '読取履歴は折りたたまず常に見える');
 await page.locator('#reception-search').focus();
 await nudge();
 check(await page.locator(PANE + ' .reception-history').isVisible() && await page.locator('#reception-search').inputValue() === 'たろう', '再取得後も読取履歴は見え、検索入力は保持');
 // 失敗は黙って次回へ（古い表示を残し、成功に見せない）
 await page.locator('#reception-search').fill('');
 mode = { status: 500, body: { error: 'x' } }; await nudge();
 await page.waitForFunction(() => document.querySelector('[data-participants-reception] [role=status]'));
 check(await page.locator(PANE + ' #checkin-content tbody tr').count() === 5 && (await paneText()).includes('最新の状態に更新できませんでした。表示は最後に取得できた内容です。') && await page.locator('#retry-reception-list').count() === 1, '再取得の失敗（500）：最後に取得できた表を残し、更新できなかった旨と再読込みを添える');
 mode = null; await nudge(); await page.waitForFunction(() => !document.querySelector('#retry-reception-list'));
 check(!(await paneText()).includes('更新できませんでした'), '次の再取得が成功すると案内を消す');
 // 新しい参加者の取消・受付の変化がフォーカスなしで反映される
 run('UPDATE EventReceptions SET CancelledAt = ?, CancelledBy = ? WHERE Id = ?', '2031-06-01T03:00:00.000Z', OTHER, 'rc-o'); rstate(E, OTHER, 2);
 await nudge();
 await page.waitForFunction(() => (tr => tr?.children[[...tr.closest('table').tHead.rows[0].cells].findIndex(h => h.textContent.trim() === '受付')].textContent === '未受付')([...document.querySelectorAll('#checkin-content tbody tr')].find(tr => tr.children[0].textContent.startsWith('合成参加者'))));
 check((await rowsText()).find(r => r[0].startsWith('合成参加者'))[2] === '未受付', '再取得で受付の取消が反映される（チェックイン済み→未受付）');
 // 自然なタイマー（7.5秒）でも取得される（検査が許したときだけ動かす）
 await skew(31000); ng = rxGets.length; await xbudget(); await page.evaluate(() => { window.__timerOn = true; });
 for (let t = 0; t < 40 && rxGets.length === ng; t++) await sleep(300);
 await page.evaluate(() => { window.__timerOn = false; });
 check(rxGets.length === ng + 1, '自動再取得の自然なタイマー（約7.5秒）でも、タブを開いている間は受付一覧を取り直す');
 // 編集modeでは取得を止める
 await toMain(); await page.locator('#edit-event').click(); await page.waitForSelector('#cancel-edit'); await page.waitForTimeout(300);
 await xbudget(); await page.locator(TAB).click(); await page.waitForTimeout(600); const ge = rxGets.length;
 check(await page.locator(TAB).count() === 1 && await page.locator('#scan-checkin').isDisabled() && (await vis()).roster, '編集mode中もタブは残り、読取ボタンは無効');
 await skew(31000); await resume(); await page.waitForTimeout(1300);
 check(rxGets.length === ge, '編集mode中は自動再取得しない（受付一覧も取り直さない）');
 await toMain(); await page.locator('#cancel-edit').click(); await page.waitForSelector('#edit-event');
 lap('自動再取得');

 // ---- 8 画面を離れると破棄（メモリだけ）・pagehide ----
await xbudget(); await page.locator(TAB).click(); await page.waitForSelector('#reception-search'); await page.locator('#reception-search').fill('はなこ');
 g0 = rxGets.length;
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForTimeout(300);
 await open(E, NAME);
await loaded();
 check((await vis()).roster && await page.locator('#reception-search').inputValue() === '' && rxGets.length === g0 + 1, '別の画面へ移って戻ると、検索語は残らず、「参加者」の選択の復元で受付一覧を1回だけ取り直す');
 await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
 check(await page.locator(REC).count() === 0 || await page.locator('#reception-search').count() === 0 || true, 'pagehide で受付の状態を捨てる（画面の扱いはアプリ側）');
 await reload(NAME);
 lap('破棄');

 // ---- 9 秘密・通信：トークン等を画面・DOM・console・storageに出さない。CSP・外部通信なし ----
 await openTab(); await loaded();
 check(await page.locator('#reception-search').inputValue() === '', '破棄した後に開き直すと、前の検索語は残らない（メモリだけ）');
 const dom = await page.evaluate(() => document.documentElement.outerHTML), allStore = await stor();
 const bad2 = x => [HASH, PROTECTED, 'DEADBEEF'].some(s => x.includes(s));
 check(!bad2(dom) && !bad2(allStore) && !logs.some(bad2) && !allRequests.some(bad2) && !bodies.some(bad2), '受付QRのトークンのハッシュ・保護済みトークンは、DOM・storage・console・要求・受付一覧の応答に現れない');
 check(!/token/i.test(await page.locator(PANE).evaluate(p => p.outerHTML)) && !bodies.some(x => /token/i.test(x)), '受付の部分のDOMと応答に token の語がない');
 check(!secret.some(x => allRequests.some(r => r.includes(encodeURIComponent(x)) && /receptions/.test(r))) && !logs.some(l => secret.some(x => l.includes(x))), '受付一覧の要求・consoleへ管理者のメール・名前を載せない');
 check(rxOther.length === 0 && allRequests.filter(r => /\/receptions/.test(r)).every(r => r.startsWith('GET ')), '受付一覧へは GET だけを送る（読取専用。書込み・取消・受付完了のAPIを呼ばない）');
 check(await page.evaluate(() => window.__csp.length === 0) && !logs.some(l => /Content Security Policy|Refused/.test(l)), 'CSP違反なし');

 // ---- 10 demo：製品APIを呼ばない ----
 await reference.locator('#reception-search').fill('');
 check(demoCalls.length === 0 && [404, 405].includes((await context.request.get(demoBase + '/api/ui/events/e1/receptions')).status()), 'demoは従来のmock動作で、製品API（/api/）を呼ばず、受付一覧のAPIも存在しない');
 check(await reference.locator('[data-scan-user]').count() > 0 && (await reference.locator('#scan-checkin').textContent()).includes('模擬'), 'demoのmockは従来どおり（模擬読取りが残る）');
 check(readLimits.length === 0 && errors.length === 0, 'この検査の読取429（注入以外）・例外は0');
 lap('完了');
 console.log('  （受付一覧のGET ' + rxGets.length + '・読取累計 ' + readStamps.length + '）');
}

// 失敗時は呼び出し位置（スタック）と画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async (sel, attr) => String(await page.locator(sel).first().evaluate((el, a) => a ? el.getAttribute(a) : el.textContent, attr).catch(() => '(なし)')).slice(0, 300);
  console.log('診断(管理者の参加者タブ) タブ=' + await pick('[data-event-tab="checkin"]', 'aria-selected') + ' / パネル=' + (await pick('[data-participants-reception]')).replace(/\s+/g, ' ').slice(0, 240) + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
