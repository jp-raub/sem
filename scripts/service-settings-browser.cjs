'use strict';
// サービス管理（#/admin/users）のサービス設定UI（編集モード）の実ブラウザー検査。SEM_FOCUSED_SERVICE_SETTINGS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。検査専用の状態操作は、合成DBへ node:sqlite だけで行う。
// この検査は後続PR（サイト設定・テーマ）が同じscriptへ積み上がる。共通の準備（記録・ルート・合成データ・補助関数）は body() に置き、
// 画面ごとの検査は SECTIONS へ「セクション関数」として足す（セクションは自分の合成データを用意し、DB・画面を次のセクションへ引き継がない）。
// 現在のセクション：全体管理者の権限の変更（WP22 PR②。POST /api/ui/admin/users/roles）、サイト設定（WP22 PR④。GET /api/ui/site-settings/editor・POST /api/ui/site-settings・GET /api/ui/site）。テーマのセクションは後続PRで足す。
// 確認できること／できないことは docs/ui/ADMIN-USERS-CONNECTION.ja.md の「WP22 PR②」「WP22 PR④」に記す。
const clickLogout = require('./logout-helper.cjs');
const crypto = require('node:crypto');
const ME = 'synthetic-user';
const ROLES = /\/api\/ui\/admin\/users\/roles$/;

async function body(args) {
 const { page, context, reference, base, check: report, database, errors, readLimits, demoBase, appearanceReady } = args;
 // 修正事項にない画面部品は既定で非表示。機能の検査のためだけに表示する
 await context.addInitScript(() => { const f = () => { if (document.documentElement) document.documentElement.dataset.showUnlisted = ''; }; f(); document.addEventListener('DOMContentLoaded', f); });
 let last = Date.now();
 const check = (value, label) => { if (process.env.SEM_SERVICE_SETTINGS_VERBOSE === '1') { const now = Date.now(); console.log('  ' + (value ? 'ok' : 'NG') + ' +' + Math.round((now - last) / 100) / 10 + 's: ' + label); last = now; } report(value, label); };
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('サービス管理の設定UI: 権限の変更（編集モードの入口・無効条件と理由・下書き・保存・自己降格の確認・二重クリック・各409／400／401／403／429／500・通信失敗・形式違いの200・結果不明の再送・非管理者・非残存・幅390／1440・demo）（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const one = (q, ...a) => sql.prepare(q).get(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const sleep = ms => new Promise(r => setTimeout(r, ms));
 // サービス設定と関係しない読取（見た目・未読数・他の管理画面の編集用データ）は、最初の成功応答を使い回す。管理画面1つの表示で約10本のGETが走り、
 // 利用者別の読取の流量制限（150回／分）を避ける待ちが検査の大半（約250秒）を占めていたため。サイト名を含む応答（イベント一覧・招待の管理など）と、対象のAPI（サイト設定・Push配信・保持日数・送信時刻・ユーザー一覧）は常に実サーバーへ送る。
 const SHARED_GET = new Set(['/api/ui/appearance', '/api/ui/appearance/editor', '/api/ui/themes/editor', '/api/ui/messages/unread', '/api/ui/profile-questions/editor', '/api/ui/event-creation/editor']);
 const sharedGets = new Map();
 const asAdmin = () => { sharedGets.clear(); return run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME); };
 const asNormal = () => { sharedGets.clear(); return run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME); };

 // ---- 記録（読取の時刻・書込み・送信本文・画面のログ） ----
 const logs = [], gets = [], writes = [], bodies = [], served = [];
 page.on('console', m => logs.push(m.text()));
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'GET' && u.pathname.startsWith('/api/ui/') && !(SHARED_GET.has(u.pathname) && !u.search && sharedGets.has(u.pathname))) gets.push(Date.now());
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push({ method: r.method(), path: u.pathname, search: u.search }); if (ROLES.test(u.pathname)) bodies.push(r.postData()); }
 });
 await context.route(base + '/api/ui/**', async route => {
  const r = route.request(), u = new URL(r.url());
  if (r.method() !== 'GET' || !SHARED_GET.has(u.pathname) || u.search) return route.fallback();
  const hit = sharedGets.get(u.pathname);
  if (hit) return route.fulfill(hit);
  const res = await route.fetch(); const body = await res.text();
  if (res.status() === 200) sharedGets.set(u.pathname, { status: 200, contentType: res.headers()['content-type'] || 'application/json', headers: { 'cache-control': 'no-store' }, body });
  return route.fulfill({ response: res, body });
 });
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 // 共通の流量制限（CSRF取得もIP別に数える）を避けるため、取得済みのCSRFトークン（同じCookie・同じ利用者で有効）を再利用する。再ログインでは取り直す。
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 // 権限の変更POSTの注入（先頭から1回ずつ消費。空なら本物へ通す）。served＝実サーバーへ届いたPOSTの時刻（利用者別10回／分の計算用）。
 const plan = [];
 await page.route('**/api/ui/admin/users/roles', async route => {
  const act = plan.shift();
  if (!act || act === 'pass') { served.push(Date.now()); return route.fallback(); }
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { served.push(Date.now()); await route.fetch(); return route.abort('failed'); } // サーバーは保存したが応答が届かない
  return route.fulfill({ status: act.status, contentType: typeof act.body === 'string' ? 'text/plain' : 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof act.body === 'string' ? act.body : JSON.stringify(act.body ?? { error: 'x' }) });
 });
 // 明示の窓待ち（待ちは意図したもので、429を避けるため）。書込み：利用者別10回／分、読取：IP別180回／分。
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), recent = served.filter(t => now - t < 61000); if (recent.length + n <= 9) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };
 const readBudget = async (n = 20) => { for (;;) { const now = Date.now(), recent = gets.filter(t => now - t < 61000); if (recent.length + n <= 100) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };

 // ---- 合成データ（検査専用の状態操作。製品コードへ検査用経路を足さない） ----
 const me = one('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const addUser = (id, name, over = {}) => {
  const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, Bootstrap: 0, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID(), ...over };
  const keys = Object.keys(row);
  run('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')', ...Object.values(row));
 };
 const NAMES = { 'ss-a': '合成権限甲', 'ss-b': '合成権限乙', 'ss-c': '合成権限丙', 'ss-d': '合成権限丁', 'ss-e': '合成権限戊', 'ss-f': '合成権限己', 'ss-g': '合成権限庚', 'ss-h': '合成権限辛', 'ss-priv': '合成特権者', 'ss-off': '合成停止中', 'ss-unc': '合成未確認', 'ss-rec': '合成復旧中' };
 for (const [id, name] of Object.entries(NAMES)) addUser(id, name, id === 'ss-c' ? { IsAdmin: 1 } : id === 'ss-priv' ? { IsAdmin: 1, Bootstrap: 1 } : id === 'ss-off' ? { Enabled: 0 } : id === 'ss-unc' ? { EmailConfirmed: 0 } : {});
 const nowSec = Math.floor(Date.now() / 1000);
 run('INSERT INTO PasskeyRecoveryOperations (Id, UserId, AdminId, RecoveryMode, ActorType, ActorId, BackupId, Reason, Status, EmailHash, SecurityStamp, TokenHash, CreatedAt, ExpiresAt, EmailVerifiedAt, DisabledForRecovery, RowVersion) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)',
  'ss-op-rec', 'ss-rec', ME, 'Administrator', 'Administrator', ME, null, 'synthetic', 'Pending', 'a'.repeat(64), 'synthetic', 'b'.repeat(64), nowSec, nowSec + 3600, null, 1, 1);
 asAdmin();

 // ---- 補助 ----
 const users = () => JSON.stringify(all('SELECT Id, IsAdmin, Enabled, EmailConfirmed, Bootstrap, ConcurrencyStamp, SecurityStamp FROM AspNetUsers ORDER BY Id'));
 const admin = id => one('SELECT IsAdmin FROM AspNetUsers WHERE Id = ?', id).IsAdmin;
 const roleAudits = () => all("SELECT Id, Action, EntityId, ActorId FROM Audits WHERE Id LIKE 'adr:%' ORDER BY rowid");
 const tagsOf = id => page.locator(`[data-account-row="${id}"] .role-tags`).textContent();
 const dirtyText = () => page.locator('#dirty-label').textContent();
 const statusText = () => page.locator('#edit-status').textContent();
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const visit = async () => { await readBudget(20); await page.goto(base + '/#/admin/common'); await page.reload(); await page.waitForFunction(READY); };
 const enter = async () => { await page.waitForFunction(READY); };
 const apply = async () => { await page.locator('#modal-submit').click(); await closed(); };
 const escape = async () => { await page.keyboard.press('Escape'); await closed(); };
 const waitStatus = fragment => page.waitForFunction(f => { const t = document.querySelector('#edit-status')?.textContent || ''; return t.includes(f) && !document.querySelector('#dirty-label').textContent.includes('保存しています'); }, fragment);
 const sent = i => JSON.parse(bodies[i]);
 const relogin = async () => { tokenText = null; sharedGets.clear(); await page.locator('input[name=email]').fill('synthetic@example.invalid'); await page.locator('#login-form button.primary').click(); await page.waitForSelector('#login-form', { state: 'detached' }); await page.goto(base + '/#/'); /* 再ログイン後は開いていた画面へ戻る。この検査は一覧から続ける */ await page.waitForSelector('#signed-in-person'); };
 const fits = () => page.evaluate(() => { const d = document.querySelector('#dialog'), r = d.getBoundingClientRect(), s = document.querySelector('#modal-submit').getBoundingClientRect(); return { dlg: r.left >= 0 && r.right <= innerWidth + 1, hs: d.scrollWidth <= d.clientWidth + 1, page: document.documentElement.scrollWidth <= innerWidth + 1, sub: s.right <= innerWidth + 1 && s.width > 0 }; });
 const ctx = { appearanceReady, page, context, reference, base, check, errors, readLimits, demoBase, sql, run, one, all, sleep, asAdmin, asNormal, logs, gets, writes, bodies, served, plan, budget, readBudget, users, admin, roleAudits, tagsOf, dirtyText, statusText, closed, visit, enter, apply, escape, waitStatus, sent, relogin, fits, lap, setToken: v => { tokenText = v; } };

 const only = process.env.SEM_SERVICE_SETTINGS_ONLY; // 手元の切り分け用（CIでは未設定＝全節）。節の名前に含まれる語で絞る
 for (const [name, section] of SECTIONS) { if (only && !name.includes(only)) continue; console.log(' ' + name); await section(ctx); }

 // ---- 共通：端末保存・秘密・外部通信（全セクションの後） ----
 check(readLimits.length === 0, '読取・書込みの流量制限（429）は意図した注入以外で出ていない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （権限POSTの送信 ' + bodies.length + '（うち実サーバー ' + served.length + '）・読取GET ' + gets.length + '・合成データだけ）');
}

// ============ セクション：ユーザー一覧ページの権限編集（T29 PR-5。#/admin/accounts） ============
async function accountsRolesSection(c) {
 const { page, check, readBudget } = c;
 await readBudget(20); await page.goto(new URL(page.url()).origin + '/#/admin/accounts'); await page.reload(); await page.waitForSelector('#admin-accounts-slot tbody tr');
 check(await page.locator('#acct-roles-edit, #acct-roles-bar, [data-acct-role]').count() === 0, 'ユーザー一覧に権限の編集ボタンもチェックも出ない（付与・解除は表示名を押して開く画面だけ）');
}

// ============ セクション：サイト設定（サイト名・説明）（WP22 PR④） ============
async function siteSection(c) {
 const { page, context, reference, base, check, readLimits, sleep, run, one, all, asAdmin, asNormal, logs, readBudget, closed, visit, enter, lap, demoBase, appearanceReady } = c;
 const relogin = async () => { await c.relogin(); c.setToken(null); }; // ログイン時に取得した（未認証の）CSRFトークンを使い回さず、認証後に取り直す
 const DEFAULT_NAME = 'SESSION ROOM', DEFAULT_SMALL = 'セッションイベント管理';
 const UUID = /^[0-9a-f-]{36}$/;
 run('DELETE FROM ServiceSettings'); // この節は「行なし」から始める（合成DB）
 asAdmin();

 // ---- 記録・注入 ----
 const posts = [], editorGets = [], pathCount = new Map();
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'GET' && u.pathname.startsWith('/api/')) pathCount.set(u.pathname, (pathCount.get(u.pathname) || 0) + 1); });
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'POST' && u.pathname === '/api/ui/site-settings') posts.push(r.postData());
  if (r.method() === 'GET' && u.pathname === '/api/ui/site-settings/editor') editorGets.push(Date.now());
 });
 context.on('response', async r => { const u = new URL(r.url()); if (u.origin === base && u.pathname === '/api/ui/site-settings' && r.request().method() === 'POST' && process.env.SEM_SERVICE_SETTINGS_VERBOSE === '1') console.log('  site POST ' + r.status() + ' ' + (await r.text().catch(() => '')).slice(0, 200) + ' <= ' + String(r.request().postData()).slice(0, 200)); });
 const respond = (route, act) => route.fulfill({ status: act.status, contentType: typeof act.body === 'string' ? 'text/plain' : 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof act.body === 'string' ? act.body : JSON.stringify(act.body ?? { error: 'x' }) });
 const splan = [], eplan = [], gplan = [];
 await page.route('**/api/ui/site-settings', async route => {
  const act = splan.shift();
  if (!act || act === 'pass') return route.fallback();
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { await route.fetch(); return route.abort('failed'); } // サーバーは保存したが応答が届かない
  return respond(route, act);
 });
 await page.route('**/api/ui/site-settings/editor', async route => { const act = eplan.shift(); if (!act || act === 'pass') return route.fallback(); if (act === 'abort') return route.abort('failed'); return respond(route, act); });
 await page.route('**/api/ui/appearance', async route => { const act = gplan.shift(); if (!act || act === 'pass') return route.fallback(); return respond(route, act); });

 // ---- 補助 ----
 const svc = () => one('SELECT Name, Description, RowVersion FROM ServiceSettings WHERE Id = 1');
 const svcText = () => JSON.stringify(svc() ?? null);
 const siteAudits = () => all("SELECT Id, Action, EntityId, ActorId FROM Audits WHERE Id LIKE 'sst:%' ORDER BY rowid");
 // 背景のワーカーの表（DailyDigestRuns・NotificationReservations・NotificationScheduleStates）は画面の操作と無関係に書かれる（日次ダイジェストは日本時間の送信時刻（既定08:00）を過ぎた最初の周期で1行足す）。保存の前後で変わる表の比較からは外す（時刻によって失敗する原因だった）。
 const tables = all("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").map(r => r.name).filter(n => !['DailyDigestRuns', 'DailyDigestMails', 'NotificationReservations', 'NotificationScheduleStates', 'EventPhaseNotices'].includes(n));
 const fp = () => Object.fromEntries(tables.map(t => { let rows; try { rows = all('SELECT * FROM "' + t + '" ORDER BY rowid'); } catch { rows = all('SELECT * FROM "' + t + '"'); } return [t, JSON.stringify(rows)]; }));
 const changedTables = (a, b) => tables.filter(t => a[t] !== b[t]).join(',');
 const header = () => page.evaluate(() => { const s = document.querySelector('.brand span'); return { name: [...s.childNodes].find(n => n.nodeType === 3)?.textContent ?? '', small: s.querySelector('small')?.textContent ?? '' }; });
 const sameHeader = async (name, small) => { const h = await header(); return h.name === name && h.small === small; };
 const nameBox = () => page.locator('#site-name'), subBox = () => page.locator('#site-subtitle');
 const commitBtn = () => page.locator('#commit-edit');
 const dirty = () => page.locator('#dirty-label').textContent();
 const status = () => page.locator('#edit-status').textContent();
 const noticeText = async () => (await page.locator('#admin-site-settings-notice').count()) ? page.locator('#admin-site-settings-notice').textContent() : ''; // 要素がなければ待たずに空
 const waitStatus = fragment => page.waitForFunction(f => { const t = document.querySelector('#edit-status')?.textContent || ''; return t.includes(f) && !document.querySelector('#dirty-label').textContent.includes('保存しています'); }, fragment);
 const sent = i => JSON.parse(posts[i]);
 const done = async () => { await page.waitForFunction(READY); await page.waitForSelector('#admin-site-settings-notice'); };
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && getComputedStyle(t).display !== 'none' ? t.textContent : ''; });
 const leave = async () => { await page.locator('#cancel-edit').click(); await page.waitForFunction(READY); };
 const noPostSince = n => posts.length === n;
 const dropInjected429 = () => { const i = readLimits.lastIndexOf('/api/ui/site-settings'); if (i >= 0) readLimits.splice(i, 1); };
 const setv = (box, value) => box.evaluate((el, v) => { el.value = v; el.dispatchEvent(new Event('input', { bubbles: true })); }, value); // maxlength を超える値・制御文字も直接入れる（fill は maxlength で切る）
 const secret = '合成下書き秘密語'; // 画面外（URL・console・端末保存）へ出てはいけない下書きの値

 // ---- 1 骨格：見出しの直後・固定mockと同じDOM。閲覧では無効（行なしは保存済みの名前・説明は空） ----
 await visit();
 const skeleton = await page.evaluate(() => {
  const sec = document.querySelector('#admin-site-settings'), labels = [...sec.querySelectorAll('label')].filter(l => !l.closest('#site-retention, #site-digest')); // 保持日数の欄（#site-retention）は固定mockに無い製品側の追加なので骨格の比較から除く
  return { after: document.querySelector('.heading').nextElementSibling === sec, cls: sec.className, h2: sec.querySelector('h2').textContent, tag: sec.tagName, kids: [...sec.children].filter(e => !e.classList.contains('begin-section')).filter(e => e.id !== 'site-retention' && e.id !== 'site-digest').map(e => e.tagName + '.' + e.className).join('|'),
   labels: labels.map(l => [l.querySelector('.compact-caption').firstChild.textContent, l.querySelector('.field-status').textContent, l.querySelector('.field-status').hidden, !!l.querySelector('.field-help button.help-button'), l.querySelector('input').id, l.querySelector('input').name, l.querySelector('input').required, l.querySelector('input').maxLength, l.querySelector('input').disabled].join('/')),
   p: sec.querySelector('p.tiny').textContent };
 });
 check(skeleton.after && skeleton.tag === 'SECTION' && skeleton.cls === 'panel site-identity' && skeleton.h2 === 'サイト設定' && skeleton.kids === 'H2.|DIV.form-grid|P.tiny muted' && skeleton.labels.join('|') === 'サービス名/必須/false/true/site-name/SiteName/true/60/false|表示説明/任意/false/true/site-subtitle/SiteSubtitle/false/80/false' && skeleton.p === '変更は下書きです。右下の保存で確定、取消で元に戻ります。', '見出しの直後に「サイトの基本設定」（最初から編集できる：入力欄は有効・必須の表示あり。固定mockの閲覧の見た目とは異なる）');
 const initial = await page.evaluate(() => ({ name: document.querySelector('#site-name').value, desc: document.querySelector('#site-subtitle').value }));
 check(initial.name.length > 0 && initial.desc === '' && await sameHeader(initial.name, '') && await page.locator('#admin-site-settings-notice').count() === 0, '閲覧：行なしは保存済みの名前（既存の解決順）と空の説明。ヘッダーも同じ');
 check(!/（模擬）|（デモ）|\(デモ\)|demo/i.test(await page.locator('#admin-site-settings').textContent()), '「（模擬）」「（デモ）」の注記・デモ要素を出さない');
 const initialName = initial.name;
 await page.locator('#admin-site-settings .help-button').first().click();
 check((await page.locator('#site-field-help').textContent()).includes('サービスの名前です。60文字以内') && await page.locator('#site-field-help').getAttribute('role') === 'tooltip', '閲覧：?ボタンでサイト名の入力説明（60文字以内）を表示する');
 await page.locator('#admin-site-settings h2').click(); await page.locator('#admin-site-settings .help-button').first().blur();
 check(await page.locator('#site-field-help').count() === 0, '入力説明は離れると消える');
 lap('サイト設定：骨格');

 // ---- 2 固定mockとの骨格・採用スタイルの一致（390／1440・閲覧／編集） ----
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = db.users.find(u => u.IsAdmin).Id; location.hash = '#/admin/users'; render(); });
 await reference.waitForSelector('#begin-site');
 const siteStyle = p => p.evaluate(() => {
  const sec = document.querySelector('#app > section.site-identity');
  const pick = el => { if (!el) return null; const s = getComputedStyle(el), r = el.getBoundingClientRect(); return [s.fontFamily, s.fontSize, s.fontWeight, s.padding, s.margin, s.borderRadius, s.backgroundColor, s.color, s.display, s.borderTopWidth, Math.round(r.width), Math.round(r.height)]; };
  const q = s => sec.querySelector(s), labels = [...sec.querySelectorAll('label')].filter(l => !l.closest('#site-retention, #site-digest')); // 保持日数の欄（#site-retention）は固定mockに無い製品側の追加なので比較から除く
  return { index: [...document.querySelectorAll('#app > section')].indexOf(sec), shape: [...sec.children].filter(e => !e.classList.contains('begin-section')).filter(e => e.id !== 'site-retention' && e.id !== 'site-digest').map(e => e.tagName + '.' + e.className).join('|'), p: q('p.tiny').textContent, h2: q('h2').textContent,
   labels: labels.map(l => [...l.children].map(e => e.tagName + '.' + e.className + (e.hidden ? '!' : '') + (e.disabled ? '#' : '') + ':' + (e.matches('.compact-caption') ? e.textContent : '')).join('+')),
   inputs: labels.map(l => { const i = l.querySelector('input'); return [i.id, i.name, i.required, i.maxLength, i.disabled].join('/'); }),
   style: [sec, q('h2'), q('.form-grid'), labels[0], labels[1], labels[0].querySelector('.compact-caption'), labels[0].querySelector('.field-status'), labels[1].querySelector('.field-status'), labels[0].querySelector('.field-help'), labels[0].querySelector('.help-button'), labels[0].querySelector('input'), labels[1].querySelector('input'), q('p.tiny')].map(pick).map((x, i) => i === 0 && x ? x.slice(0, 11) : x) }; // 区画の高さは保持日数の欄（固定mockに無い）を含むため、区画だけ高さを比較から除く
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  for (const mode of ['編集']) { // 製品は最初から編集できるため、固定mockとの比較は編集の見た目だけ（閲覧の見た目とは食い違ってよい）
   if (mode === '編集') { await reference.locator('#begin-site').click(); await reference.waitForSelector('#site-name:not([disabled])'); await page.waitForFunction(READY); await page.waitForTimeout(450); }
   for (const p of [reference, page]) await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending'));
   await reference.evaluate(() => document.querySelectorAll('#app .site-identity .field-help').forEach(h => h.style.removeProperty('display'))); // 固定mockの?ボタンの表示は読込の順序で揺れる（annotateの最終状態＝表示）ため揃える
   const a = await siteStyle(reference), b = await siteStyle(page);
   a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, mode, i, JSON.stringify(x), JSON.stringify(b.style[i])); });
   if (JSON.stringify({ ...a, style: 0, h2: 0 }) !== JSON.stringify({ ...b, style: 0, h2: 0 })) console.log('  差分', width, mode, JSON.stringify({ ...a, style: 0 }), JSON.stringify({ ...b, style: 0 }));
   const norm = x => ({ ...x, h2: 0, p: 0, labels: x.labels.map(l => l.replace('サイト名', 'サービス名')), style: x.style.map((e, i) => i === 12 && e ? e.slice(0, 11) : i === 5 && e ? e.toSpliced(10, 1) : e) }); // 「サイト名」は製品側だけ「サービス名」と表記する（欄名の幅も違う）。説明文の文言は、保存ボタンが右下に移ったため製品側だけ変えた（文言が違えば折り返しの高さも違う）
   check(JSON.stringify(norm(a)) === JSON.stringify(norm(b)) && b.h2 === 'サイト設定' && a.style.filter(Boolean).length === 13, `サイト設定(${mode}・${width}px)の骨格・字体・配色・寸法が固定mockと一致（見出しの文字だけはメニューに揃えて食い違う）`);
   check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `サイトの基本設定(${mode}・${width}px)で横はみ出しなし`);
  }
  await reference.locator('#cancel-edit').click(); await reference.waitForSelector('#begin-site');
 }
 await page.setViewportSize({ width: 1440, height: 900 });
 check(await sameHeader(initialName, '') && posts.length === 0, '取消で下書きのプレビューは戻り、POSTは出ていない');
 lap('サイト設定：固定mockとの一致');

 // ---- 3 下書きプレビュー：入力のたびにヘッダーが変わる。POST 0・DB不変。取消で確定値へ戻る。必須の表示 ----
 await visit(); const snap3 = svcText(), fp3 = fp();
 await enter();
 check(await nameBox().isEnabled() && await subBox().isEnabled() && await page.locator('#admin-site-settings .field-status').evaluateAll(es => es.every(e => !e.hidden)) && await commitBtn().isDisabled() && await dirty() === '変更はありません', '編集モード：サイト名・説明を入力でき、必須／任意の表示が出る。保存は無効（最初から編集できるのでフォーカスは奪わない）');
 await nameBox().fill(secret + '名'); await subBox().fill(secret + '説明');
 check(await sameHeader(secret + '名', secret + '説明') && (await dirty()).includes('サイト設定') && await commitBtn().isEnabled(), '入力のたびにヘッダーのブランド（名前・説明）へ下書きプレビュー。保存は有効');
 await nameBox().fill('  '); check(await sameHeader('SESSION ROOM', secret + '説明'), '名前が空白だけの間のプレビューは既定名（保存はできない）');
 await nameBox().fill('合成プレビュー名');
 check(posts.length === 0 && svcText() === snap3 && changedTables(fp3, fp()) === '' && await noticeText() === '', 'プレビューでPOST 0・DB不変・保存済みの表示なし');
 await page.locator('#cancel-edit').click(); await page.waitForFunction(n => document.querySelector('#site-name')?.value === n && !!document.querySelector('#commit-edit')?.disabled, initialName); await page.waitForFunction(READY);
 check(await sameHeader(initialName, '') && await nameBox().inputValue() === initialName && await subBox().inputValue() === '' && await nameBox().isEnabled() && posts.length === 0, '取消で確定値へ戻る（ヘッダー・入力欄）。POST 0');
 // ルート移動で戻る
 await enter(); await nameBox().fill('合成移動前の下書き'); await subBox().fill('合成移動前の説明');
 check(await sameHeader('合成移動前の下書き', '合成移動前の説明'), '（前提）ルート移動の前はプレビュー中');
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('.board,#app .stats,#app tbody');
 check(await sameHeader(initialName, '') && posts.length === 0, 'ルート移動でプレビューは確定値へ戻る（POST 0）');
 await readBudget(20); await page.evaluate(() => { location.hash = '#/admin/common'; }); await page.waitForFunction(READY);
 check(await nameBox().inputValue() === initialName && !(await barShown(page)), '戻ると下書きは残らない（確定値・閲覧モード）');
 // 編集中の自動再取得は下書きを壊さない
 await enter(); await nameBox().fill('合成編集中の名前'); const eg = editorGets.length;
 await page.waitForTimeout(8500);
 check(await sameHeader('合成編集中の名前', '') && await nameBox().inputValue() === '合成編集中の名前' && editorGets.length === eg, '編集中は自動再取得が走らず、下書き・プレビューは保たれる');
 // 401（他の読取で失効）・pagehide・ログアウトでも戻す
 gplan.push({ status: 401, body: { error: 'x' } }); await page.evaluate(() => window.dispatchEvent(new HashChangeEvent('hashchange')));
 await page.waitForSelector('#login-form');
 check(await sameHeader(DEFAULT_NAME, DEFAULT_SMALL) && await page.locator('.edit-bar,#site-name').count() === 0, '401：ログイン画面へ戻り、ヘッダーは既定（下書きのプレビューは残らない）');
 await relogin(); await readBudget(20); await page.goto(base + '/#/admin/common'); await page.waitForFunction(READY); await enter(); await nameBox().fill('合成pagehide前'); await subBox().fill('合成説明pagehide前');
 check(await sameHeader('合成pagehide前', '合成説明pagehide前'), '（前提）pagehide前はプレビュー中');
 await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
 check(await sameHeader(DEFAULT_NAME, DEFAULT_SMALL), 'pagehideでヘッダーは既定へ戻り、下書きを残さない');
 await readBudget(20); await page.reload(); await page.waitForFunction(READY); await enter(); await nameBox().fill('合成ログアウト前');
 await clickLogout(page); await page.waitForSelector('#login-form');
 check(await sameHeader(DEFAULT_NAME, DEFAULT_SMALL) && await page.locator('.edit-bar,#site-name').count() === 0 && posts.length === 0, 'ログアウトでヘッダーは既定へ戻り、下書きは残らない（POST 0）');
 await relogin(); await readBudget(20);
 lap('サイト設定：下書きプレビュー');

 // ---- 4 検証のブロック：必須・字数・使えない文字はUIで先に止める（POST 0）。mockのtoast文言 ----
 await page.goto(base + '/#/admin/common'); await page.reload(); await page.waitForFunction(READY); await enter(); // 再ログイン直後の再描画と重ならないよう、読み込み直してから編集に入る（重なると下書きの入力が新しい画面へ届かない）
 const snap4 = svcText(), blocked = async (name, desc, label, field) => {
  await setv(nameBox(), name); await setv(subBox(), desc); const k = posts.length;
  await page.evaluate(() => { const t = document.querySelector('#toast'); t.style.display = 'none'; t.textContent = ''; });
  await commitBtn().click();
  await page.waitForFunction(() => document.querySelector('#toast').style.display === 'block');
  check(posts.length === k && svcText() === snap4 && (await toastText()) === 'サービス名は必須です（60文字以内）。表示説明は80文字以内です。' && await page.locator(`[data-site-error=${field}]`).count() === 1 && await page.locator(`#site-${field === 'name' ? 'name' : 'subtitle'}`).getAttribute('aria-invalid') === 'true' && (await dirty()).includes('サイト設定'), `${label}：送らず、mockのtoast文言と項目別のエラーを示し、下書きを保つ`);
 };
 await blocked('   ', '', '名前が空白だけ', 'name');
 await nameBox().fill('合成名前'); check(await page.locator('[data-site-error]').count() === 0, '入力し直すとエラー表示は消える');
 await blocked('名'.repeat(61), '', '名前61字', 'name');
 await blocked('合成名前', '説'.repeat(81), '説明81字', 'description');
 await blocked('合成\u0001名前', '', '名前に制御文字', 'name');
 await blocked('合成名前', '合成​説明', '説明にゼロ幅文字', 'description');
 check(await page.evaluate(() => document.querySelector('#site-name').value) === '合成名前' && posts.length === 0, '（前提）ここまでPOST 0');
 await leave();
 lap('サイト設定：検証のブロック');

 // ---- 5 保存：二重クリックでも1回。DB（ServiceSettings・Audits）・ヘッダー・再読込 ----
 await readBudget(20); await visit(); const fp5 = fp(), auditsBefore = siteAudits().length, g5 = editorGets.length;
 await enter(); await nameBox().fill('  合成サイト名一  '); await subBox().fill('  合成説明一  ');
 const k5 = posts.length; await commitBtn().dblclick();
 await done();
 check(posts.length === k5 + 1, '二重クリックでも要求は1回');
 const b5 = sent(k5);
 check(Object.keys(b5).join() === 'operationId,expectedVersion,name,description' && UUID.test(b5.operationId) && b5.expectedVersion === 0 && b5.name === '合成サイト名一' && b5.description === '合成説明一', '送信内容：operationId・expectedVersion（行なしは0）・trim後の名前・説明だけ');
 check(JSON.stringify(svc()) === JSON.stringify({ Name: '合成サイト名一', Description: '合成説明一', RowVersion: 1 }), 'DB：ServiceSettingsが版1で保存された');
 check(changedTables(fp5, fp()) === 'Audits,ServiceSettings', 'DB：変わる表はServiceSettingsとAuditsだけ（SiteStates等は不変）。実際：' + changedTables(fp5, fp()));
 const a5 = siteAudits().slice(auditsBefore);
 check(a5.length === 1 && a5[0].Action === 'SiteSettingsUpdated' && a5[0].EntityId === 'site' && a5[0].ActorId === ME && !JSON.stringify(a5).includes('合成サイト名') && !JSON.stringify(a5).includes('合成説明'), '監査：種類・対象・操作者だけ（名前・説明を含まない）');
 check(await sameHeader('合成サイト名一', '合成説明一') && (await noticeText()).includes('保存しました') && !(await barShown(page)) && await nameBox().isEnabled() && await nameBox().inputValue() === '合成サイト名一' && await subBox().inputValue() === '合成説明一', '保存後：ヘッダーが確定値に更新され、編集モードを終え、保存済みの値を示す');
 check(editorGets.length > g5, '保存後に編集用GETを取り直している');
 await readBudget(20); await page.reload(); await page.waitForFunction(READY);
 check(await sameHeader('合成サイト名一', '合成説明一') && await nameBox().inputValue() === '合成サイト名一', '再読込後も保持される（ヘッダー・入力欄）');
 await readBudget(20); await page.goto(base + '/#/'); await page.waitForSelector('#app .stats,#app tbody');
 check(await sameHeader('合成サイト名一', '合成説明一'), '他の画面（イベント一覧）のヘッダーも保存後の値');
 lap('サイト設定：保存');

 // ---- 6 非管理者には入口がない。別の利用者のヘッダーは保存後の値 ----
 asNormal(); await readBudget(20); await page.goto(base + '/#/admin/common'); await page.reload(); await page.waitForSelector('#app h1');
 const k6 = posts.length;
 check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#admin-site-settings,#begin-site,.edit-bar,#site-name').count() === 0 && await sameHeader('合成サイト名一', '合成説明一') && posts.length === k6, '一般利用者：サイト設定の入口はなく、ヘッダーは保存後の値');
 const evId = 'ss-site-event';
 { // 担当管理者の合成：必須の列だけを型に応じた固定値で埋める（列は migration の最終形に従う）
  const cols = all('PRAGMA table_info(SessionEvents)').filter(col => col.notnull && col.dflt_value === null);
  const known = { PhaseKind: 'Hidden', DescriptionFormat: 'text', ClockFormat: 'seconds', DurationFormat: 'units', SongIcon: '🎵', DefaultPrepSeconds: 600, RoundStarts: 1 };
  const row = { Id: evId, ...Object.fromEntries(cols.map(col => [col.name, col.name === 'Id' ? evId : /Date|At$/.test(col.name) ? '2030-01-01T10:00:00.000Z' : /INT|BOOL/i.test(col.type) ? 0 : '']).filter(([k]) => k !== 'Id')), ...Object.fromEntries(Object.entries(known).filter(([k]) => cols.some(col => col.name === k))) };
  run('INSERT INTO SessionEvents (' + Object.keys(row).map(k => '"' + k + '"').join(',') + ') VALUES (' + Object.keys(row).map(() => '?').join(',') + ')', ...Object.values(row));
 }
 run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?, ?, ?)', evId, ME, new Date().toISOString());
 await readBudget(20); await page.reload(); await page.waitForSelector('#app h1');
 check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#admin-site-settings,#begin-site,.edit-bar,#site-name').count() === 0 && await sameHeader('合成サイト名一', '合成説明一'), '担当管理者：サイト設定の入口はなく、ヘッダーは保存後の値');
 run('DELETE FROM EventAdmins WHERE UserId = ? AND EventId = ?', ME, evId); run('DELETE FROM SessionEvents WHERE Id = ?', evId); asAdmin();
 // 他の人が変更した値は、サービス管理の画面では自動で差し替えない（入力中・操作中の画面を壊さない。2026-12-28 実機検証V22）。開き直すと反映される
 await readBudget(30); await page.goto(base + '/#/admin/common'); await page.reload(); await page.waitForFunction(READY);
 run("UPDATE ServiceSettings SET Name = '合成他者の名', Description = '合成他者の説明', RowVersion = RowVersion + 1 WHERE Id = 1");
 await page.waitForTimeout(3500); check(await nameBox().inputValue() !== '合成他者の名', '他の人の変更は、サービス管理の画面を自動では差し替えない');
 await page.reload(); await page.waitForFunction(READY);
 await page.waitForFunction(() => { const s = document.querySelector('.brand span'); return [...s.childNodes].find(n => n.nodeType === 3)?.textContent === '合成他者の名' && s.querySelector('small').textContent === '合成他者の説明' && document.querySelector('#site-name')?.value === '合成他者の名' && document.querySelector('#site-subtitle')?.value === '合成他者の説明'; }, null, { timeout: 30000 });
 check(await nameBox().inputValue() === '合成他者の名' && await subBox().inputValue() === '合成他者の説明', '他の人の変更は、画面を開き直すとヘッダー・入力欄に反映される');
 lap('サイト設定：権限・自動再取得');

 // ---- 7 実サーバーの409 siteVersion：保存直前に版が進む→下書きを保ち「最新を読み込む」→重ねて保存 ----
 await readBudget(20); await visit(); await enter(); await nameBox().fill('合成自分の名'); const ver0 = svc().RowVersion;
 run("UPDATE ServiceSettings SET Name = '合成直前の名', Description = '合成直前の説明', RowVersion = RowVersion + 1 WHERE Id = 1"); const snap7 = svcText(), fp7 = fp(), k7 = posts.length;
 await commitBtn().click(); await waitStatus('他の画面・操作で更新されています');
 check(posts.length === k7 + 1 && sent(k7).expectedVersion === ver0 && svcText() === snap7 && changedTables(fp7, fp()) === '' && await page.locator('#site-reload').isEnabled() && await nameBox().inputValue() === '合成自分の名' && (await dirty()).includes('サイト設定') && await noticeText() === '' && (await barShown(page)), '409 siteVersion：下書きを保ち「最新を読み込む」を示し、DB不変・成功表示なし');
 const g7 = editorGets.length; await page.locator('#site-reload').click(); await waitStatus('最新のサイト設定を読み込み');
 check(editorGets.length === g7 + 1 && await page.locator('#site-reload').count() === 0 && await nameBox().inputValue() === '合成自分の名' && await subBox().inputValue() === '合成直前の説明' && await sameHeader('合成自分の名', '合成直前の説明'), '最新を読み込む：触った項目（名前）は下書きのまま、触っていない項目（説明）は最新へ');
 const k7b = posts.length; await commitBtn().click(); await done();
 check(posts.length === k7b + 1 && sent(k7b).expectedVersion === ver0 + 1 && JSON.stringify(svc()) === JSON.stringify({ Name: '合成自分の名', Description: '合成直前の説明', RowVersion: ver0 + 2 }), '最新の版で保存し直すと、重ねた内容が保存される（版+1）');
 lap('サイト設定：409');

 // ---- 8 エラー注入。下書きを保ち、成功と表示せず、DB不変 ----
 await readBudget(20); await visit(); await enter(); await nameBox().fill('合成注入用の名'); await subBox().fill('合成注入用の説明');
 const snap8 = svcText(), failCase = async (label, act, fragment, extra) => {
  splan.push(act); const k = posts.length; await commitBtn().click(); await waitStatus(fragment);
  check(posts.length === k + 1 && (await dirty()).includes('サイト設定') && await commitBtn().isEnabled() && await commitBtn().textContent() === '変更を保存' && svcText() === snap8 && await noticeText() === '' && (await barShown(page)) && await nameBox().inputValue() === '合成注入用の名' && (!extra || await extra()), `${label}：固定文言を示し、下書きを保ち、成功と表示せず、DB不変`);
 };
 await failCase('400（name）', { status: 400, body: { error: 'x', code: 'name' } }, 'サービス名は必須です', async () => await page.locator('[data-site-error=name]').count() === 1);
 await failCase('400（description）', { status: 400, body: { error: 'x', code: 'description' } }, '表示説明は80文字以内です', async () => await page.locator('[data-site-error=description]').count() === 1);
 await failCase('400（body）', { status: 400, body: { error: 'x', code: 'body' } }, '入力内容を確認してください');
 await failCase('403', { status: 403, body: { error: 'x' } }, '全体管理者の権限が必要です');
 await failCase('429', { status: 429, body: { error: 'x' } }, '操作が多すぎます'); dropInjected429();
 await failCase('409（operationId）', { status: 409, body: { error: 'x', code: 'operationId' } }, '別の内容で使用済み');
 await failCase('409（siteVersion・注入）', { status: 409, body: { error: 'x', code: 'siteVersion', currentVersion: 99 } }, '他の画面・操作で更新されています', async () => await page.locator('#site-reload').isEnabled());
 // 結果不明：500・通信失敗・形式違いの200。確認が済むまで編集を止め、同じoperationId・同じ本文で再送する。
 const unknownCase = async (label, act) => {
  splan.push(act); const k = posts.length; await commitBtn().click(); await waitStatus('保存できたかどうか');
  check(posts.length === k + 1 && await commitBtn().textContent() === '保存結果を確認する' && (await dirty()).includes('保存結果を確認できていません') && svcText() === snap8 && await noticeText() === '' && (await barShown(page)) && await nameBox().isDisabled(), `${label}：結果不明として扱い、成功と表示せず、入力を止め、DB不変`);
  return posts[k];
 };
 const u1 = await unknownCase('500', { status: 500, body: { error: 'x' } });
 const u2 = await unknownCase('通信失敗', 'abort');
 const cur = svc(), okBody = { name: '合成注入用の名', description: '合成注入用の説明', version: cur.RowVersion + 1, deliveryRetentionDays: 90, dailyDigestHourJst: 8, dailyDigestMinuteJst: 0 };
 const u3 = await unknownCase('形式違いの200（名前が違う）', { status: 200, body: { ...okBody, name: '別名' } });
 const u4 = await unknownCase('形式違いの200（版が進まない）', { status: 200, body: { ...okBody, version: cur.RowVersion } });
 const u5 = await unknownCase('形式違いの200（項目が多い）', { status: 200, body: { ...okBody, extra: 1 } });
 const u6 = await unknownCase('JSONでない200', { status: 200, body: 'ok' });
 check([u2, u3, u4, u5, u6].every(b => b === u1) && UUID.test(JSON.parse(u1).operationId), '結果不明の再送は毎回同じoperationId・同じ本文');
 // 取消：結果を確認できていない旨を示し、確定値へ戻る
 await page.locator('#cancel-edit').click(); await page.waitForFunction(READY);
 check(svcText() === snap8 && (await page.locator('#admin-site-settings-notice').textContent()).includes('結果は確認できていません') && await sameHeader((await svc()).Name, (await svc()).Description), '結果不明のまま取消すと、その旨を示し、下書きを捨ててヘッダーを確定値へ戻す');
 // 結果不明の本物：サーバーは保存したが応答が届かない→同じoperationIdで再送→二重に保存されない
 await enter(); await nameBox().fill('合成再送の名'); await subBox().fill('合成再送の説明');
 const ver8 = svc().RowVersion, auditsBefore8 = siteAudits().length, k8 = posts.length;
 splan.push('passThenAbort'); await commitBtn().click(); await waitStatus('保存できたかどうか');
 check(posts.length === k8 + 1 && svc().Name === '合成再送の名' && svc().RowVersion === ver8 + 1 && await commitBtn().textContent() === '保存結果を確認する', '（前提）サーバーは保存済みだが、応答は届かなかった（成功と表示しない）');
 await commitBtn().click(); await done();
 check(posts.length === k8 + 2 && posts[k8 + 1] === posts[k8] && svc().RowVersion === ver8 + 1 && siteAudits().length === auditsBefore8 + 1 && await sameHeader('合成再送の名', '合成再送の説明'), '再送は同じoperationId・同じ本文で届き、二重に保存されない（版・監査とも1回分）。ヘッダーは確定値');
 lap('サイト設定：エラー・結果不明');

 // ---- 9 境界値の保存（名前60字・説明80字・前後の空白・絵文字）。取得失敗は区画だけの失敗表示 ----
 await readBudget(20); await visit(); await enter();
 const name60 = '名'.repeat(60), desc80 = '😀'.repeat(80);
 await setv(nameBox(), '  ' + name60 + '  '); await setv(subBox(), ' ' + desc80 + ' ');
 const k9 = posts.length; await commitBtn().click(); await done();
 check(posts.length === k9 + 1 && svc().Name === name60 && svc().Description === desc80 && await sameHeader(name60, desc80), '名前60字・説明80字（絵文字は1字）は保存でき、前後の空白は除かれる');
 await page.setViewportSize({ width: 390, height: 800 }); await sleep(200);
 const wide = await page.evaluate(() => ({ page: document.documentElement.scrollWidth <= innerWidth + 1, header: document.querySelector('header').scrollWidth <= innerWidth + 1 }));
 console.log('  （幅390で最長のヘッダー：ページ横はみ出しなし=' + wide.page + '・header収まり=' + wide.header + '）');
 await page.setViewportSize({ width: 1440, height: 900 });
 await readBudget(20); eplan.push({ status: 500, body: { error: 'x' } }); await page.reload(); await page.waitForSelector('#retry-admin-site-settings');
 check(await page.locator('#admin-site-settings [role=alert]').count() === 1 && await page.locator('#begin-site').count() === 0 && await page.locator('#retry-admin-site-settings').count() === 1 && await page.locator('#admin-profile-questions').count() === 1 && await page.locator('#admin-site-settings input').count() === 0, '編集用GETが500：サイト設定の区画だけ失敗表示（空の設定とは示さない）。編集の入口は出さず、他の区画は残る');
 await page.locator('#retry-admin-site-settings').click(); await page.waitForFunction(READY);
 check(await nameBox().inputValue() === name60, '再読み込みで復帰する');
 await readBudget(20); eplan.push({ status: 200, body: { name: 'x', description: '', version: 1, deliveryRetentionDays: 90, extra: 1 } }); await page.reload(); await page.waitForSelector('#admin-site-settings');
 check(await page.locator('#admin-site-settings [role=alert]').count() === 1 && await page.locator('#begin-site').count() === 0, '編集用GETの形式違いの200も失敗表示（受け入れない）');
 await readBudget(20); await page.reload(); await page.waitForFunction(READY);
 lap('サイト設定：境界値・取得失敗');

 // ---- 10 401（保存時）：再ログインを案内し、保存済みとは表示しない ----
 await enter(); await nameBox().fill('合成401の名'); const snap10 = svcText();
 splan.push({ status: 401, body: { error: 'x' } }); await commitBtn().click(); await page.waitForSelector('#login-form');
 check(svcText() === snap10 && await sameHeader(svc().Name, DEFAULT_SMALL) && await page.locator('.edit-bar,#site-name').count() === 0 && (await page.locator('#auth-status').textContent()).includes('セッションが終了しました'), '401：再ログインを案内し、保存済みとは表示しない。ヘッダーは保存済みのサービス名と既定の説明（下書きは残さない）');
 await relogin(); await readBudget(20);
 lap('サイト設定：401');

 // ---- 11 端末保存・秘密・送信先 ----
 const ops = posts.map(b => JSON.parse(b).operationId);
 const leak = await page.evaluate(([ids, words]) => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + '\n' + window.name; return { dom: ids.some(i => dom.includes(i)), rest: ids.some(i => rest.includes(i)) || words.some(w => rest.includes(w) || dom.includes(w)), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: Object.keys(sessionStorage).filter(k => k !== 'sem-event-tabs-v1') }; }, [ops, [secret, '合成プレビュー名', '合成移動前の下書き', '合成401の名']]);
 check(ops.length > 0 && !leak.dom && !leak.rest && leak.ls === 0 && leak.ss.length === 0, '操作IDと取消した下書きの値は、DOM・URL・端末保存・window.nameに残らず、localStorageを使わない');
 check(logs.every(l => !ops.some(o => l.includes(o)) && !/operationId|expectedVersion|合成下書き秘密語|合成プレビュー名|合成401の名/.test(l)), '操作ID・入力値・送信内容をconsoleへ出さない');
 const urlsSeen = (await page.evaluate(() => performance.getEntriesByType('resource').map(e => e.name))).join('\n');
 check(!urlsSeen.includes(secret) && !urlsSeen.includes(encodeURIComponent(secret)) && !ops.some(o => urlsSeen.includes(o)), '通信先のURLへ入力値・操作IDを出さない（POST本文だけ）');
 check(posts.every(b => Object.keys(JSON.parse(b)).join() === 'operationId,expectedVersion,name,description' && UUID.test(JSON.parse(b).operationId)), '送信本文は固定の項目だけ');
 lap('サイト設定：非残存');

 // ---- 12 demo：製品APIを呼ばない ----
 const demoHits = [];
 reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto('about:blank'); await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption'); await reference.waitForTimeout(500);
 check(demoHits.length === 0 && [404, 405].includes((await context.request.get(demoBase + '/api/ui/site')).status()) && [404, 405].includes((await context.request.post(demoBase + '/api/ui/site-settings', { data: {} })).status()) && [404, 405].includes((await context.request.get(demoBase + '/api/ui/site-settings/editor')).status()), 'demoにはサイト設定のAPI（取得・保存・編集用取得）が存在せず、画面も呼ばない');
 lap('サイト設定：demo');
 if (process.env.SEM_SERVICE_SETTINGS_VERBOSE === '1') console.log('  読取の内訳 ' + JSON.stringify([...pathCount]));
}

// ============ セクション：サービス全体のPush配信の状態（読取専用。切り替えは無く、VAPIDの有無で決まる） ============
// 実API（GET /api/ui/admin/push-service）を合成DBで確認し、有効・失敗・形式違い・401・403/404は応答の注入で確認する。
async function pushServiceSection(c) {
 const { page, context, check, asAdmin, asNormal, readBudget, visit, lap } = c;
 const relogin = async () => { await c.relogin(); c.setToken(null); };
 asAdmin();
 let sticky = null; // GETの注入（空なら本物へ通す）
 await page.route('**/api/ui/admin/push-service', async route => {
  if (!sticky) return route.fallback();
  return route.fulfill({ status: sticky.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify(sticky.body ?? { error: 'x' }) });
 });
 const stateText = () => page.locator('#push-service-state').textContent();
 const flows = async () => { await readBudget(20); await page.goto(c.base + '/#/admin/notifications'); await page.reload(); await page.waitForSelector('#admin-push-service'); };
 // ---- 1 表示：サイトの基本設定の直後。合成ホストはVAPID未設定＝無効。操作部品は無い ----
 await flows();
  check(await page.locator('#admin-push-service h2').textContent() === '通知のON/OFF', '通知設定のページに区画「通知のON/OFF」が出る');
 check((await stateText()).includes('現在の状態：無効') && await page.locator('#push-service-no-sender').count() === 1 && await page.locator('#admin-push-service input, #admin-push-service button').count() === 0, '合成ホスト（VAPID未設定）は「無効」と注意を出す。スイッチ・ボタンは無い');
 check((await page.locator('#admin-delivery-failures, #admin-site-settings, #admin-presets, #begin-site').count()) === 0, '通知設定のページに、送信の失敗・サイト設定・プリセットは出ない（それぞれ履歴・共通設定・イベントプリセット設定のページ）');
 // ---- 1b 通知メール送信履歴（履歴のページ）：件数7種・記録なしの文言。宛先・本文は出さない ----
 await readBudget(20); await page.goto(c.base + '/#/admin/history'); await page.reload(); await page.waitForSelector('#admin-delivery-failures');
 check(await page.locator('#admin-delivery-failures h2').textContent() === '通知メール送信履歴' && await page.locator('#global-audit h2').textContent() === '操作履歴' && await page.locator('#history-approval-list h2').textContent() === '監査履歴', '履歴のページに「操作履歴」「監査履歴」「通知メール送信履歴」の枠が出る');
 { // 通知メール送信履歴の期間も同じ：年は4桁まで、途中のまま「絞り込む」を押したら注意を出して条件を変えない
  const f = page.locator('#delivery-filter-from'); await f.focus(); await page.keyboard.type('0102');
  await page.click('#delivery-filter-apply');
  check((await f.getAttribute('max')) === '9999-12-31' && (await page.locator('#delivery-filter-error').textContent()) === '期間の開始日が途中です。年・月・日をそろえて入力してください。', '通知メール送信履歴でも、期間が途中のまま絞り込むと注意を出す（上限9999-12-31）');
 }
 // ---- 1c 操作履歴の詳細（モーダル）と監査履歴（承認・否認の記録はまだ無い）：状態データが無い行は「記録されていません」を示す ----
 await page.waitForSelector('#global-audit tbody tr');
 check(await page.locator('#global-audit thead th').allTextContents().then(h => h.join(',') === '時刻,操作者,操作項目1,操作項目2,操作内容,詳細'), '操作履歴の列は 時刻・操作者・操作項目1・操作項目2・操作内容・詳細');
 await page.locator('#global-audit tbody tr').first().locator('button').click();
 await page.waitForFunction(() => { const d = document.querySelectorAll('dialog.history-dialog[open]'); return d.length === 1 && /操作前の状態|記録されていません/.test(d[0].textContent); });
 check(await page.locator('dialog.history-dialog h2').first().textContent() === '操作の詳細' && await page.locator('dialog.history-dialog').textContent().then(t => t.includes('操作項目1') && (t.includes('操作前の状態') || t.includes('記録されていません'))), '操作履歴の詳細に5Wと、状態データ（または記録されていない旨）が出る');
 await page.locator('dialog.history-dialog button', { hasText: '閉じる' }).click();
 await page.waitForSelector('dialog.history-dialog', { state: 'detached' });
 check(await page.locator('#history-approval-list').count() === 1 && (await page.locator('#history-approval-list-empty, #history-approval-list tbody tr').count()) >= 1, '監査履歴の枠が出る（記録なしの文言または行）');
 // 列の絞り込みと件数：操作項目1で絞ると、全行がその値だけになる。件数を変えて取り直せる。クリアで戻る。
 {
  const scopes = async () => page.locator('#global-audit tbody tr').evaluateAll(trs => trs.map(t => t.children[2].textContent));
  const n0 = await page.locator('#global-audit tbody tr').count();
  await page.selectOption('#global-audit-filter [name=scope]', 'システム');
  await page.click('#global-audit-apply');
  await page.waitForFunction(() => { const t = document.querySelector('#global-audit-count, #global-audit-empty'); return !!t; });
  const sc = await scopes();
  check(sc.length > 0 && sc.every(x => x === 'システム'), '操作履歴を操作項目1で絞り込める');
  await page.fill('#global-audit-filter [name=actor]', '存在しない操作者zzz');
  await page.click('#global-audit-apply');
  await page.waitForSelector('#global-audit-empty');
  check(await page.locator('#global-audit-empty').textContent() === '条件に一致する記録はありません。', '一致が無いときは、その旨を示す');
  await page.click('#global-audit-clear');
  await page.waitForSelector('#global-audit tbody tr');
  check(await page.locator('#global-audit tbody tr').count() === n0 && await page.inputValue('#global-audit-filter [name=actor]') === '', '条件をクリアすると元に戻る');
  await page.selectOption('#global-audit-limit', '20');
  await page.waitForFunction(() => document.querySelectorAll('#global-audit tbody tr').length <= 20);
  check(await page.locator('#global-audit tbody tr').count() <= 20, '表示件数を選べる');
  await page.fill('#global-audit-filter [name=from]', '2031-02-01'); await page.fill('#global-audit-filter [name=to]', '2031-01-01');
  await page.click('#global-audit-apply');
  check(await page.locator('#global-audit-filter-error').isVisible(), '期間の開始日が終了日より後なら、取得せずに示す');
  { // 期間の日付入力：年は4桁で止まり、途中のまま絞り込むと注意を出して取得しない（条件を無視して全件を出さない）
   const from = page.locator('#global-audit-filter [name=from]'), err = page.locator('#global-audit-filter-error');
   await page.click('#global-audit-clear'); await from.focus(); await page.keyboard.type('0102202701');
   check(/^\d{4}-\d{2}-\d{2}$/.test(await from.inputValue()) && (await from.getAttribute('max')) === '9999-12-31', '期間の日付の年は4桁までで、上限（9999-12-31）を持つ');
   await page.click('#global-audit-clear');
   await page.waitForSelector('#global-audit tbody tr'); await from.focus(); await page.keyboard.type('0102');
   let sent = 0; const onReq = r => { if (r.url().includes('/api/ui/admin/audit')) sent++; }; page.on('request', onReq);
   await page.click('#global-audit-apply'); await page.waitForTimeout(800); page.off('request', onReq);
   check(await err.isVisible() && (await err.textContent()) === '期間（開始日）が途中です。年・月・日をそろえて入力してください。' && (await from.getAttribute('aria-invalid')) !== null, '期間の日付が途中のまま絞り込むと、どの欄を直すか分かる注意を出す');
   check(sent === 0, '途中の日付では絞り込みを実行しない（条件を無視した全件表示にしない）');
   await from.focus(); await page.keyboard.press('Control+A'); await page.keyboard.press('Backspace'); await page.keyboard.press('Delete');
   await page.click('#global-audit-clear');
  }
  await page.click('#global-audit-clear');
  await page.selectOption('#history-approval-list-filter [name=result]', 'Approved');
  await page.click('#history-approval-list-apply');
  await page.waitForSelector('#history-approval-list-count, #history-approval-list-empty');
  check(await page.locator('#history-approval-list-filter').count() === 1, '監査履歴にも絞り込み欄がある');
 }
 await page.waitForSelector('#delivery-failures-counts');
 const rows = await page.locator('#delivery-failures-counts tbody tr').count();
 const sum = await page.locator('#delivery-failures-summary').textContent();
 check(rows === 7 && sum === '失敗・期限切れの記録はありません。成功は合計0件です。' && await page.locator('#delivery-failures-recent').count() === 0 && await page.locator('#delivery-failures-empty').textContent() === '送信の記録はありません。', '記録が無いときは7種類すべて0件・「記録はありません」・履歴の表は出ない');
 check(!/@|SENTINEL|payload/i.test(await page.locator('#admin-delivery-failures').innerText()), '区画に宛先・本文らしき文字を出さない');
 // 成功も履歴に出し、「失敗だけを表示する」で絞り込める（応答は合成。宛先・本文は応答にも画面にも無い）
 {
  const kinds = ['push-manual', 'push-event', 'mail-business', 'mail-digest', 'mail-event', 'mail-rollback', 'mail-manual'];
  const body = { counts: kinds.map((k, i) => ({ kind: k, failed: i === 2 ? 1 : 0, expired: i === 0 ? 1 : 0, sent: i === 2 ? 3 : i === 6 ? 2 : 0 })),
    recent: [{ at: '2026-12-20T10:03:00Z', kind: 'mail-business', state: 'failed', reason: 'Permanent' }, { at: '2026-12-20T10:01:00Z', kind: 'push-manual', state: 'expired', reason: 'Expired' }],
    sentRecent: [{ at: '2026-12-20T10:04:00Z', kind: 'mail-manual', state: 'sent', reason: 'None' }, { at: '2026-12-20T10:02:00Z', kind: 'mail-business', state: 'sent', reason: 'None' }, { at: '2026-12-20T10:00:00Z', kind: 'mail-manual', state: 'sent', reason: 'None' }] };
  await page.route('**/api/ui/admin/delivery-failures', r => r.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) }));
  await page.locator('#delivery-failures-reload').click();
  await page.waitForFunction(() => document.querySelectorAll('#delivery-failures-recent tbody tr').length === 5);
  const all = await page.locator('#delivery-failures-recent tbody tr').evaluateAll(rs => rs.map(r => r.dataset.result + ':' + r.children[2].textContent + ':' + r.children[3].textContent));
  check(all.join('|') === 'sent:成功:―|failed:失敗:送信先に恒久的に拒否された|sent:成功:―|expired:期限切れ:期限を過ぎた|sent:成功:―' && await page.locator('#delivery-failures-summary').textContent() === '失敗・期限切れの記録が合計2件あります。成功は合計5件です。' &&
        await page.locator('#delivery-failures-counts thead th').allTextContents().then(t => t.join() === '種類,成功,失敗,期限切れ'), '履歴は成功・失敗・期限切れを新しい順に出し、件数の表に成功の列がある');
  await page.locator('#delivery-failures-only').check();
  const failed = await page.locator('#delivery-failures-recent tbody tr').evaluateAll(rs => rs.map(r => r.dataset.result));
  check(failed.join() === 'failed,expired' && await page.locator('#delivery-failures-only').isChecked() && await page.evaluate(() => document.activeElement?.id) === 'delivery-failures-only', '「失敗だけを表示する」で失敗・期限切れだけに絞り込める（操作位置は保たれる）');
  check(!/@|SENTINEL|payload|件名|宛先:/i.test(await page.locator('#admin-delivery-failures').innerText()), '成功の行にも宛先・本文を出さない');
  await page.locator('#delivery-failures-only').uncheck();
  await page.unroute('**/api/ui/admin/delivery-failures');
 }
 lap('Push配信の状態：表示');
 // ---- 2 有効（注入）：注意を出さない ----
 sticky = { status: 200, body: { enabled: true } }; await readBudget(20); await page.goto(c.base + '/#/admin/notifications'); await page.reload(); await page.waitForSelector('#admin-push-service');
 check((await stateText()).includes('現在の状態：有効') && await page.locator('#push-service-no-sender').count() === 0, 'VAPID設定あり（enabled=true）は「有効」で注意を出さない');
 // ---- 3 形式違い・失敗は、読取関数が受け入れない ----
 for (const [label, act] of [['500', { status: 500, body: { error: 'x' } }], ['キー欠落', { status: 200, body: {} }], ['型違い', { status: 200, body: { enabled: 'true' } }], ['余分なキー', { status: 200, body: { enabled: true, epoch: 1 } }]]) {
  sticky = act; const verdict = await page.evaluate(() => window.SemAdminUsers.readPushService().then(() => 'accepted', () => 'rejected'));
  check(verdict === 'rejected', `読取が${label}：受け入れない（キー・型を検査する）`);
 }
 // ---- 4 読取失敗：この区画だけ失敗表示（無効とは表示しない）。編集は妨げない ----
 sticky = { status: 500, body: { error: 'x' } }; await readBudget(20); await page.reload(); await page.waitForSelector('#admin-push-service');
 check(await page.locator('#admin-push-service [role=alert]').count() === 1 && await page.locator('#retry-admin-push-service').count() === 1 && !(await page.locator('#admin-push-service').textContent()).includes('現在の状態') , '読取失敗：この区画だけ失敗表示（無効とは表示しない）');
 // ---- 5 401：再ログインを案内する ----
 sticky = { status: 401, body: { error: 'x' } }; await readBudget(20); await page.reload(); await page.waitForSelector('#login-form'); sticky = null;
 check((await page.locator('#auth-status').textContent()).includes('セッションが終了しました') && await page.locator('#admin-push-service').count() === 0, '読取が401：再ログインを案内する');
 await relogin(); await flows();
 // ---- 6 全体管理者でなければ区画も入口も出ない（APIも404） ----
 asNormal(); await readBudget(20); await page.goto(c.base + '/#/admin/notifications'); await page.reload(); await page.waitForTimeout(1500);
 const nonAdmin = await page.evaluate(async () => (await fetch('/api/ui/admin/push-service', { cache: 'no-store', credentials: 'same-origin' })).status);
 check(nonAdmin === 404 && await page.locator('#admin-push-service, #begin-site').count() === 0, '全体管理者でなければ区画・入口は出ない（APIも404）');
 asAdmin();
 lap('Push配信の状態：失敗・権限');
}

// ============ セクション：送信記録の保持日数（deliveryRetentionDays）の欄 ============
// 実API（POST /api/ui/site-settings）を合成DBで確認し、400・409・429・形式違いの200は応答の注入で確認する。読取は少なく保つ（IP別180回/分）。
async function retentionSection(c) {
 const { page, context, check, run, one, asAdmin, visit, lap, base, appearanceReady } = c;
 const UUID = /^[0-9a-f-]{36}$/;
 const CONFIRM = '保持日数を減らすと、期限を過ぎた送信記録が消えます。元に戻せません。';
 const MSG = '送信記録の保持日数は、-1以上の整数で入力してください';
 run('DELETE FROM ServiceSettings'); // 「行なし（既定90）」から始める（合成DB）
 asAdmin();
 const posts = [], splan = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && u.pathname === '/api/ui/site-settings') posts.push(JSON.parse(r.postData())); });
 await page.route('**/api/ui/site-settings', async route => {
  const act = splan.shift();
  if (!act || act === 'pass') return route.fallback();
  return route.fulfill({ status: act.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify(act.body ?? { error: 'x' }) });
 });
 const days = () => one('SELECT DeliveryRetentionDays AS d, RowVersion AS v FROM ServiceSettings WHERE Id = 1');
 const daysText = () => JSON.stringify(days() ?? null);
 const box = () => page.locator('#site-retention-days'), commitBtn = () => page.locator('#commit-edit');
 const waitStatus = f => page.waitForFunction(t => (document.querySelector('#edit-status')?.textContent || '').includes(t) && !document.querySelector('#dirty-label').textContent.includes('保存しています'), f);
 const setv = v => box().evaluate((el, x) => { el.value = x; el.dispatchEvent(new Event('input', { bubbles: true })); }, v);
 const confirmText = async () => (await page.locator('#site-retention-confirm').count()) ? page.locator('#site-retention-confirm-text').textContent() : null;
 const saved = async () => { await page.waitForFunction(READY); await page.waitForSelector('#admin-site-settings-notice'); };

 // ---- 1 表示：閲覧でも現在値（行なしは既定90）。固定mockの骨格の後ろに1つの塊として足す ----
 await visit();
 const shape = await page.evaluate(() => { const sec = document.querySelector('#admin-site-settings'), r = document.querySelector('#site-retention-frame > #site-retention'), i = r?.querySelector('input'); return { last: !!r && r.parentElement.lastElementChild === r && r.parentElement.previousElementSibling.id === 'site-digest-frame', type: i?.type, step: i?.step, min: i?.min, value: i?.value, disabled: i?.disabled, name: i?.name, help: r?.querySelector('#site-retention-help')?.textContent ?? '', described: i?.getAttribute('aria-describedby') }; });
 check(shape.last && shape.type === 'number' && shape.step === '1' && shape.min === '-1' && shape.value === '90' && !shape.disabled && shape.name === 'DeliveryRetentionDays', '表示：送信記録の保持日数の欄（数値・整数・-1以上）が現在値（行なしは既定90）で出て、最初から操作できる');
 check(['-1＝無制限', '0＝残さない', '1時間ごとの削除', '業務メールは最大24時間残ります', '既定は90日', '強制送信の理由・重複防止の記録は消えません'].every(t => shape.help.includes(t)) && shape.described === 'site-retention-help', '説明文：-1＝無制限・0＝残さない（1時間ごとの削除・業務メールは最大24時間）・既定90日・強制送信の理由／重複防止の記録は消えない');
 lap('保持日数：表示');

 // ---- 2 編集：下書き（POST 0・DB不変）。増やす・同じ値・変更なし ----
 await c.enter();
 const snap2 = daysText();
 check(await box().isEnabled() && await box().inputValue() === '90' && await commitBtn().isDisabled(), '編集モード：欄が有効で現在値（90）。変更がなければ保存は無効');
 await setv('120');
 check((await page.locator('#dirty-label').textContent()).includes('サイト設定') && await commitBtn().isEnabled() && posts.length === 0 && daysText() === snap2 && await confirmText() === null, '値を変えると下書き（サイト設定）になり、POST 0・DB不変');
 await setv('90'); check(await commitBtn().isDisabled(), '元の値へ戻すと変更なし（保存は無効）');
 await setv('120');
 let k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && Object.keys(posts[k]).join() === 'operationId,expectedVersion,name,description,deliveryRetentionDays' && posts[k].deliveryRetentionDays === 120 && posts[k].expectedVersion === 0 && UUID.test(posts[k].operationId) && days().d === 120, '増やす保存（90→120）は確認なしで送られ、変更した項目として本文に含まれ、DBへ反映（行なしの版は0）');
 check(await confirmText() === null && await box().inputValue() === '120' && await box().isEnabled() && (await page.locator('#admin-site-settings-notice').textContent()).includes('保存しました'), '保存後：編集を終え、閲覧でも現在値（120）を示す');
 // 名前だけ変えた保存は、保持日数の項目を送らない（サーバーは現在値を保つ）
 await c.enter(); await page.locator('#site-name').fill('合成保持日数の名'); k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && Object.keys(posts[k]).join() === 'operationId,expectedVersion,name,description' && days().d === 120, '名前だけの保存は保持日数を送らず、DBの値（120）は変わらない');
 lap('保持日数：下書き・増やす・名前だけ');

 // ---- 3 減らす保存の確認文（画面内・confirm()不使用） ----
 await c.enter();
 await page.evaluate(() => { window.__dialogs = 0; window.confirm = () => { window.__dialogs++; return true; }; });
 await setv('0'); const snap3 = daysText(); k = posts.length; await commitBtn().click();
 check(await confirmText() === CONFIRM && await page.locator('#site-retention-confirm-ok').isVisible() && posts.length === k && daysText() === snap3 && await page.evaluate(() => window.__dialogs) === 0, '120→0（減らす）：画面内の確認文（固定文言）を出し、確認までPOSTしない。confirm()は使わない');
 await page.locator('#site-retention-confirm-cancel').click();
 check(await confirmText() === null && await box().inputValue() === '0' && posts.length === k && (await page.locator('#dirty-label').textContent()).includes('サイト設定'), '「戻る」：確認文を閉じ、下書き（0）を保ち、POSTしない');
 await commitBtn().click(); await setv('5');
 check(await confirmText() === null, '確認文の表示中に値を変えると確認文は閉じる（確認済みにならない）');
 await commitBtn().click(); await page.locator('#site-retention-confirm-ok').click(); await saved();
 check(posts.length === k + 1 && posts[k].deliveryRetentionDays === 5 && days().d === 5, '「減らして保存」で送られる（120→5）');
 // 無制限(-1)へは増やす扱い（確認なし）、-1から有限値は減らす扱い（確認あり）
 await c.enter(); await setv('-1'); k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && posts[k].deliveryRetentionDays === -1 && days().d === -1 && await box().inputValue() === '-1', '5→-1（無制限）は確認なしで保存でき、閲覧でも-1を示す');
 await c.enter(); await setv('30'); k = posts.length; await commitBtn().click();
 check(await confirmText() === CONFIRM && posts.length === k, '-1（無制限）→30は「減らす」に含め、確認文を出す');
 await page.locator('#site-retention-confirm-ok').click(); await saved();
 check(posts.length === k + 1 && posts[k].deliveryRetentionDays === 30 && days().d === 30, '確認して保存（-1→30）');
 lap('保持日数：確認文');

 // ---- 4 範囲外・整数以外：その場で保存不可（POST 0・下書き保持・エラー文） ----
 await c.enter(); const snap4 = daysText(); k = posts.length;
 for (const bad of ['-2', '1.5', '', '2147483648', '1e2']) {
  await setv(bad); await commitBtn().click();
  await page.waitForSelector('[data-site-error=deliveryRetentionDays]');
  check(posts.length === k && daysText() === snap4 && (await page.locator('[data-site-error=deliveryRetentionDays]').textContent()).startsWith(MSG) && await box().getAttribute('aria-invalid') === 'true' && await confirmText() === null && (await page.locator('#dirty-label').textContent()).includes('サイト設定') && await page.evaluate(() => document.activeElement.id) === 'site-retention-days', `不正な値（${bad === '' ? '空' : bad}）：送らず、エラー文を出し、下書きを保ち、欄へフォーカス`);
 }
 await setv('2147483647'); check(await page.locator('[data-site-error]').count() === 0, '入力し直すとエラー表示は消える（int上限は有効）');
 lap('保持日数：範囲外');

 // ---- 5 サーバーのエラー表示（既存の表示をそのまま使う）。下書きを保つ ----
 await setv('7'); // 30→7（減らす）
 const fail = async (label, act, fragment, extra) => {
  splan.push(act); const kk = posts.length; await commitBtn().click(); await page.waitForSelector('#site-retention-confirm-ok'); await page.locator('#site-retention-confirm-ok').click(); await waitStatus(fragment);
  check(posts.length === kk + 1 && days().d === 30 && await box().inputValue() === '7' && (await barShown(page)) && await page.locator('#admin-site-settings-notice').count() === 0 && (!extra || await extra()), `${label}：既存の固定文言を示し、下書き（7）を保ち、成功と表示せず、DB不変`);
 };
 await fail('400（deliveryRetentionDays）', { status: 400, body: { error: 'x', code: 'deliveryRetentionDays' } }, MSG, async () => await page.locator('[data-site-error=deliveryRetentionDays]').count() === 1);
 await fail('409（siteVersion）', { status: 409, body: { error: 'x', code: 'siteVersion', currentVersion: 99 } }, '他の画面・操作で更新されています', async () => await page.locator('#site-reload').isEnabled());
 await fail('429', { status: 429, body: { error: 'x' } }, '操作が多すぎます');
 { const i = c.readLimits.lastIndexOf('/api/ui/site-settings'); if (i >= 0) c.readLimits.splice(i, 1); } // 注入した429はサーバーの制限ではない
 // 形式違いの200（送った値と違う保持日数）は結果不明として扱う
 splan.push({ status: 200, body: { name: await page.locator('#site-name').inputValue(), description: '', version: days().v + 1, deliveryRetentionDays: 99, dailyDigestHourJst: 8, dailyDigestMinuteJst: 0 } });
 await commitBtn().click(); await page.waitForSelector('#site-retention-confirm-ok'); await page.locator('#site-retention-confirm-ok').click(); await waitStatus('保存できたかどうか');
 check(days().d === 30 && await commitBtn().textContent() === '保存結果を確認する' && await page.locator('#admin-site-settings-notice').count() === 0, '送った値と違う保持日数の200は結果不明として扱い、成功と表示しない');
 await page.locator('#cancel-edit').click(); await page.waitForFunction(READY);
 check(await box().inputValue() === '30' && posts.every(b => Object.keys(b).every(x => ['operationId', 'expectedVersion', 'name', 'description', 'deliveryRetentionDays'].includes(x))), '取消で確定値（30）へ戻る。送信本文は固定の項目だけ');
 lap('保持日数：エラー表示');

 // ---- 6 幅390／1440・明暗：横はみ出しなし・文字と背景のコントラスト ----
 await c.enter(); await setv('1');
 await commitBtn().click(); await page.waitForSelector('#site-retention-confirm-ok');
 const lum = rgb => { const v = rgb.match(/[\d.]+/g).slice(0, 3).map(Number).map(x => { x /= 255; return x <= 0.03928 ? x / 12.92 : ((x + 0.055) / 1.055) ** 2.4; }); return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2]; };
 const contrast = async sel => page.locator(sel).evaluate(el => { let bg = null; for (let n = el; n && !bg; n = n.parentElement) { const b = getComputedStyle(n).backgroundColor; if (!/rgba\(\d+, \d+, \d+, 0\)|transparent/.test(b)) bg = b; } return [getComputedStyle(el).color, bg || 'rgb(255, 255, 255)']; }).then(([fg, bg]) => { const a = lum(fg), b = lum(bg); return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05); });
 for (const width of [390, 1440]) for (const scheme of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await appearanceReady(page, scheme); await page.waitForTimeout(80);
  const g = await page.evaluate(() => { const r = document.querySelector('#site-retention').getBoundingClientRect(), i = document.querySelector('#site-retention-days').getBoundingClientRect(), n = document.querySelector('#site-retention-confirm').getBoundingClientRect(); return { page: document.documentElement.scrollWidth <= innerWidth + 1, box: r.left >= 0 && r.right <= innerWidth + 1 && i.left >= 0 && i.right <= innerWidth + 1 && n.left >= 0 && n.right <= innerWidth + 1 }; });
  check(g.page && g.box, `幅${width}・${scheme}：保持日数の欄・確認文が画面内に収まり、ページの横はみ出しなし`);
  const cs = [await contrast('#site-retention-days'), await contrast('#site-retention-confirm-text')], note = await contrast('#admin-site-settings > p.tiny'), help = await contrast('#site-retention-help'); // 説明文は既存の補足文（p.tiny muted）と同じ配色
  check(cs.every(x => x >= 4.5) && Math.abs(help - note) < 0.05, `幅${width}・${scheme}：入力・確認文の文字と背景のコントラストが4.5以上で、説明文は既存の補足文と同じ配色（実測 ${cs.map(x => x.toFixed(1)).join('/')}・説明${help.toFixed(1)}・補足${note.toFixed(1)}）`);
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await appearanceReady(page, 'light');
 await page.locator('#cancel-edit').click(); await page.waitForFunction(READY);
 lap('保持日数：幅・明暗');
}

// ============ セクション：日次ダイジェストの送信時刻（dailyDigestHourJst。T50）の欄 ============
// 実API（POST /api/ui/site-settings）を合成DBで確認する。読取は少なく保つ（IP別180回/分）。
async function digestSection(c) {
 const { page, context, check, run, one, asAdmin, visit, lap, base } = c;
 run('DELETE FROM ServiceSettings'); // 「行なし（既定8）」から始める（合成DB）
 asAdmin();
 const posts = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && u.pathname === '/api/ui/site-settings') posts.push(JSON.parse(r.postData())); });
 const row = () => one('SELECT DailyDigestHourJst AS h, DailyDigestMinuteJst AS m, RowVersion AS v FROM ServiceSettings WHERE Id = 1');
 const sel = () => page.locator('#site-digest-hour'), commitBtn = () => page.locator('#commit-edit');
 const saved = async () => { await page.waitForFunction(READY); await page.waitForSelector('#admin-site-settings-notice'); };

 await visit();
 const shape = await page.evaluate(() => { const sec = document.querySelector('#admin-site-settings'), d = document.querySelector('#site-digest-frame > #site-digest'), s = d?.querySelector('select'), m = d?.querySelector('#site-digest-minute'); return { before: d?.parentElement.nextElementSibling?.id === 'site-retention-frame' ? 'site-retention' : d?.parentElement.nextElementSibling?.id, tag: s?.tagName, value: s?.value, disabled: s?.disabled, name: s?.name, options: s?.options.length, mname: m?.name, mvalue: m?.value, moptions: m?.options.length, help: d?.querySelector('p')?.textContent ?? '' }; });
 check(shape.before === 'site-retention' && shape.tag === 'SELECT' && shape.value === '8' && !shape.disabled && shape.name === 'DailyDigestHourJst' && shape.options === 24 && shape.mname === 'DailyDigestMinuteJst' && shape.moptions === 60 && shape.mvalue === '0', '表示：日次ダイジェストの送信時刻の欄（時0〜23・分0〜59のHH:mm選択）が現在値（行なしは既定8）で出て、最初から操作できる');
 check(shape.help.includes('既定は08:00'), '説明文：既定は08:00');

 await c.enter();
 check(await sel().isEnabled() && await sel().inputValue() === '8' && await commitBtn().isDisabled(), '編集モード：欄が有効で現在値（8）。変更がなければ保存は無効');
 await sel().selectOption('9');
 check((await page.locator('#dirty-label').textContent()).includes('サイト設定') && await commitBtn().isEnabled() && posts.length === 0 && !row(), '値を変えると下書き（サイト設定）になり、POST 0・DB不変');
 await sel().selectOption('8'); check(await commitBtn().isDisabled(), '元の値へ戻すと変更なし（保存は無効）');
 await sel().selectOption('9');
 let k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && Object.keys(posts[k]).join() === 'operationId,expectedVersion,name,description,dailyDigestHourJst,dailyDigestMinuteJst' && posts[k].dailyDigestHourJst === 9 && posts[k].dailyDigestMinuteJst === 0 && row()?.h === 9, '9時へ変える保存は時・分つきで送られ、DBも9:00になる');
 check(await sel().inputValue() === '9' && await sel().isEnabled() && (await page.locator('#admin-site-settings-notice').textContent()).includes('保存しました'), '保存後：編集を終え、閲覧でも現在値（9）を示す');
 // 名前だけ変えた保存は、送信時刻の項目を送らない（サーバーは現在値を保つ）
 await c.enter(); await page.locator('#site-name').fill('合成送信時刻の名'); k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && !('dailyDigestHourJst' in posts[k]) && !('dailyDigestMinuteJst' in posts[k]) && row()?.h === 9, '名前だけの保存は送信時刻を送らず、DBの値（9）は変わらない');
 // 分だけ変える（9:45）
 await c.enter(); await page.locator('#site-digest-minute').selectOption('45');
 check(await commitBtn().isEnabled(), '分だけ変えても変更あり（保存が有効）');
 k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && posts[k].dailyDigestHourJst === 9 && posts[k].dailyDigestMinuteJst === 45 && row()?.h === 9 && row()?.m === 45 && await page.locator('#site-digest-minute').inputValue() === '45', '9:45の保存は時・分とも送られ、DBも9:45になる');
 lap('送信時刻');
}

// ============ セクション：イベントプリセット（フェーズ・タイムテーブル・イベント設問） ============
// 製品API（GET /api/ui/event-presets・POST /api/ui/event-presets/{phases|timetable|questions}）と、区画ごとの編集（event-preset-view.js）。
// 確認できること：読取と表示、区画ごとの編集→保存（件数・並び・種類・タイムテーブルの値）、保存済みの値が新規作成のイベントへコピーされ作成済みのイベントは変わらないこと、
// 入力の拒否（400）・競合（409）・結果不明（通信失敗→同じ操作番号で再送）の表示、二重保存なし。確認できないこと：実機の幅・実利用者の操作感。
async function eventPresetSection(c) {
 const { page, check, one, all, run, asAdmin, readBudget, lap } = c;
 asAdmin(); run('DELETE FROM EventPresetSections');
 const panel = k => `#admin-event-${k}-presets`;
 const rows = () => all('SELECT Section, Body, RowVersion FROM EventPresetSections ORDER BY Section');
 // 固定ヘッダーの下へ潜らない位置へ区画の先頭を合わせる（Playwrightの自動スクロールは固定ヘッダーを考慮しない）。操作の前に呼ぶ。
 const top = k => page.evaluate(sel => { document.querySelector(sel).scrollIntoView({ block: 'start', behavior: 'instant' }); }, panel(k)); // 区画の scroll-margin-top（固定ヘッダー分）が効く
 const begin = async k => { await top(k); }; // 編集モードが既定（2026-12-30 指示）。編集ボタンは無い
 const visitPresets = async () => { await readBudget(20); await page.goto(base0() + '/#/admin/presets'); await page.reload(); await page.waitForSelector('#admin-event-presets [data-act="save"]'); };
 const base0 = () => new URL(page.url()).origin;
 const posts = [];
 page.on('request', r => { if (r.method() === 'POST' && /\/api\/ui\/event-presets\//.test(r.url())) posts.push({ path: new URL(r.url()).pathname, body: JSON.parse(r.postData() || '{}') }); });
 await visitPresets();
 { // サイドメニューのサービス管理：項目名を押すと展開／折りたたみ（2026-12-30 指示）
  const n = () => page.locator('#menu-tree a.menu-l2').count();
  const before = await n();
  await page.locator('#menu-tree .menu-l1-plain', { hasText: 'サービス管理' }).evaluate(e => e.click());
  const closed = await n();
  await page.locator('#menu-tree .menu-l1-plain', { hasText: 'サービス管理' }).evaluate(e => e.click());
  const reopened = await n();
  check(before > 0 && closed === 0 && reopened === before, 'サービス管理の項目名を押すと、下の項目を折りたたみ・展開できる（' + before + '→' + closed + '→' + reopened + '）');
 }
 check((await page.locator('#admin-event-presets section.panel').count()) === 3 && (await page.locator(panel('phase')).count()) === 1 && (await page.locator(panel('timetable')).count()) === 1 && (await page.locator(panel('question')).count()) === 1, 'イベントプリセットの3区画（フェーズ・タイムテーブル・設問）が出る');
 check((await page.locator(panel('timetable') + ' [data-f="defaultPrepSeconds"]').inputValue()) === '600' && (await page.locator(panel('phase') + ' tbody tr').count()) === 0 && await page.locator('#admin-event-presets [data-act="begin"]').count() === 0, '初期は編集できる状態で、既定のタイムテーブル（600秒）と0件のフェーズ（編集ボタンは無い）');

 // ---- フェーズ ----
 await begin('phase');
 check(await page.locator(panel('phase') + ' [data-act="save"]').isDisabled(), '変更前は保存できない');
 await page.locator(panel('phase') + ' [data-act="add"]').click();
 await page.locator(panel('phase') + ' [data-f="name"]').nth(0).fill('参加受付');
 await page.locator(panel('phase') + ' [data-f="maxPicks"]').nth(0).fill('2');
 await page.locator(panel('phase') + ' [data-act="add"]').click();
 await page.locator(panel('phase') + ' [data-f="name"]').nth(1).fill('追加募集');
 await page.locator(panel('phase') + ' [data-f="maxPicks"]').nth(1).fill('-1');
 await page.locator(panel('phase') + ' [data-act="move"][data-i="1"][data-dir="-1"]').click();
 check((await page.locator(panel('phase') + ' [data-f="name"]').nth(0).inputValue()) === '追加募集', '上へボタンで並べ替えられる');
 await page.locator(panel('phase') + ' [data-f="name"]').nth(0).fill('参加受付');
 await page.locator(panel('phase') + ' [data-f="maxPicks"]').nth(0).fill('2');
 await page.locator(panel('phase') + ' [data-f="name"]').nth(1).fill('参加受付'); // 重複
 await page.locator(panel('phase') + ' [data-act="save"]').click();
 check((await page.locator(panel('phase') + ' [data-notice]').textContent()).includes('重複') && posts.length === 0, '重複するフェーズ名は送らずに知らせる');
 await page.locator(panel('phase') + ' [data-f="name"]').nth(1).fill('追加募集');
 await page.locator(panel('phase') + ' [data-f="maxPicks"]').nth(1).fill('-1');
 await page.locator(panel('phase') + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-event-phase-presets [data-notice]')?.textContent.includes('保存しました'));
 check(posts.length === 1 && posts[0].path === '/api/ui/event-presets/phases' && Object.keys(posts[0].body).sort().join() === 'items,operationId,version' && posts[0].body.version === 0, 'フェーズの保存は固定の項目だけを送る');
 const phaseRow = rows().find(r => r.Section === 'Phase');
 check(phaseRow?.RowVersion === 1 && JSON.parse(phaseRow.Body).items.map(i => i.name + ':' + i.maxPicks).join() === '参加受付:2,追加募集:-1', '保存済みのフェーズが並びどおりDBへ入り、版は1');
 check((await page.locator(panel('phase') + ' tbody tr').count()) === 2 && (await page.locator(panel('phase') + ' [data-f="maxPicks"]').nth(1).inputValue()) === '-1' && await page.locator(panel('phase') + ' [data-act="begin"]').count() === 0, '保存後も編集できる状態のまま、保存した内容が表に残る');

 // ---- 設問 ----
 await begin('question');
 await page.locator(panel('question') + ' [data-act="add"]').click();
 await page.locator(panel('question') + ' [data-f="text"]').nth(0).fill('参加しますか');
 await page.locator(panel('question') + ' [data-f="required"]').nth(0).check();
 await page.locator(panel('question') + ' [data-f="public"]').nth(0).check();
 await page.locator(panel('question') + ' [data-act="add"]').click();
 await page.locator(panel('question') + ' [data-f="text"]').nth(1).fill('備考');
 await page.locator(panel('question') + ' [data-f="type"]').nth(1).selectOption('Text');
 check(await page.locator(panel('question') + ' [data-f="publicText"]').nth(1).isEnabled(), '自由記述なら、集計を公開しなくても本文の公開を選べる（QRQ15：集計の公開と別）');
 await page.locator(panel('question') + ' [data-f="public"]').nth(1).check();
 await page.locator(panel('question') + ' [data-f="publicText"]').nth(1).check();
 await page.locator(panel('question') + ' [data-f="type"]').nth(1).selectOption('YesNo');
 check(!(await page.locator(panel('question') + ' [data-f="publicText"]').nth(1).isChecked()), '種類をはい／いいえへ戻すと、本文の公開は外れる');
 await page.locator(panel('question') + ' [data-f="type"]').nth(1).selectOption('Text');
 await page.locator(panel('question') + ' [data-f="publicText"]').nth(1).check();
 // 結果不明（応答が届かない）→ 同じ操作番号で再送して確認する
 let abort = true; const before = posts.length;
 await page.route('**/api/ui/event-presets/questions', async r => { if (abort) { abort = false; await r.fetch(); return r.abort('failed'); } return r.fallback(); });
 await page.locator(panel('question') + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-event-question-presets [data-act="save"]')?.textContent === '保存結果を確認する');
 check((await page.locator(panel('question') + ' [data-notice]').textContent()).includes('保存できたかどうか') && rows().find(r => r.Section === 'Question')?.RowVersion === 1, '応答が届かないときは成功と表示せず、確認用の再送を案内する（サーバーには保存済み）');
 await page.locator(panel('question') + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-event-question-presets [data-notice]')?.textContent.includes('保存しました'));
 const retried = posts.slice(before);
 check(retried.length === 2 && retried[0].body.operationId === retried[1].body.operationId && rows().find(r => r.Section === 'Question')?.RowVersion === 1 && all("SELECT Id FROM Audits WHERE Action = 'EventPresetUpdated' AND EntityId = 'event-preset:question'").length === 1, '再送は同じ操作番号で、二重には保存されない（版1・監査1行）');
 await page.unroute('**/api/ui/event-presets/questions');

 // ---- タイムテーブル ----
 await begin('timetable');
 await page.locator(panel('timetable') + ' [data-f="defaultPrepSeconds"]').fill('300');
 await page.locator(panel('timetable') + ' [data-f="roundStarts"]').selectOption('false');
 await page.locator(panel('timetable') + ' [data-f="clockFormat"]').selectOption('minutes');
 await page.locator(panel('timetable') + ' [data-f="durationFormat"]').selectOption('colon');
 check(await page.locator(panel('timetable') + ' [data-f="songIcon"]').count() === 0 && !(await page.locator(panel('timetable')).textContent()).includes('曲のアイコン'), '曲のアイコンは画面に出さない（保存済みの値は変えずに送る）');
 await page.locator(panel('timetable') + ' [data-f="defaultPrepSeconds"]').fill('-5');
 await page.locator(panel('timetable') + ' [data-act="save"]').click();
 check((await page.locator(panel('timetable') + ' [data-notice]').textContent()).includes('準備時間') && rows().every(r => r.Section !== 'Timetable'), '範囲外の準備時間は送らずに知らせる');
 await page.locator(panel('timetable') + ' [data-f="defaultPrepSeconds"]').fill('300');
 await page.locator(panel('timetable') + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-event-timetable-presets [data-notice]')?.textContent.includes('保存しました'));
 check(JSON.parse(rows().find(r => r.Section === 'Timetable').Body).songIcon === '🎵' && (await page.locator(panel('timetable') + ' [data-f="defaultPrepSeconds"]').inputValue()) === '300', 'タイムテーブルの保存と表示');

 // ---- キャンセルは破棄、競合は最新を読み込む ----
 await begin('phase');
 await page.locator(panel('phase') + ' [data-act="add"]').click();
 await page.locator(panel('phase') + ' [data-f="name"]').nth(2).fill('破棄する');
 await page.locator(panel('phase') + ' [data-act="cancel"]').click();
 check((await page.locator(panel('phase') + ' tbody tr').count()) === 2 && posts.every(p => !JSON.stringify(p.body).includes('破棄する')), 'キャンセルで下書きを破棄し、送信しない');
 await begin('phase');
 run("UPDATE EventPresetSections SET Body = ?, RowVersion = RowVersion + 1 WHERE Section = 'Phase'", JSON.stringify({ items: [{ name: '他の人の変更', maxPicks: 1 }] }));
 await page.locator(panel('phase') + ' [data-act="add"]').click();
 await page.locator(panel('phase') + ' [data-f="name"]').nth(2).fill('自分の追加');
 await page.locator(panel('phase') + ' [data-act="save"]').click();
 await page.waitForSelector(panel('phase') + ' [data-act="reload"]');
 check((await page.locator(panel('phase') + ' [data-notice]').textContent()).includes('他の操作で更新') && rows().find(r => r.Section === 'Phase').RowVersion === 2, '他の人が先に変えていたら409を知らせ、上書きしない');
 await page.locator(panel('phase') + ' [data-act="reload"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-event-phase-presets [data-f="name"]')?.value === '他の人の変更');
 check(true, '「最新を読み込む」で最新の内容に置き換わる');
 await page.locator(panel('phase') + ' [data-act="cancel"]').click();
 lap('イベントプリセット');
 // 作成済みのイベントは変わらず、新規作成でコピーされることはAPI検査（Sem.EventAdmin.Checks）で確認する。
}

async function checkinPresetSection(c) {
 const { page, check, all, run, asAdmin, readBudget, lap } = c;
 asAdmin(); run('DELETE FROM CheckinItemPresets');
 const panel = '#admin-checkin-presets';
 const rows = () => all('SELECT Text FROM CheckinItemPresets ORDER BY SortOrder').map(r => r.Text).join('|');
 const posts = [];
 page.on('request', r => { if (r.method() === 'POST' && /\/api\/ui\/checkin-item-presets$/.test(r.url())) posts.push(JSON.parse(r.postData() || '{}')); });
 await readBudget(20);
 await page.goto(new URL(page.url()).origin + '/#/admin/presets?f=checkin'); await page.reload();
 await page.waitForSelector(panel + ' [data-empty]');
 check(await page.locator(panel + ' [data-act="save"]').isDisabled(), '変更前は保存ボタンを押せない（右下に常に出す）');
 await page.locator(panel + ' [data-act="add"]').click();
 await page.locator(panel + ' [data-f="text"]').nth(0).fill('名札を受け取る');
 check(await page.locator(panel + ' [data-act="save"]').isEnabled(), '変更すると保存ボタンが押せる');
 await page.locator(panel + ' [data-act="add"]').click();
 await page.locator(panel + ' [data-f="text"]').nth(1).fill('参加費を確認する');
 await page.locator(panel + ' [data-act="move"][data-i="1"][data-dir="-1"]').click();
 await page.locator(panel + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-checkin-presets [data-notice]')?.textContent.includes('保存'));
 check(posts.length === 1 && posts[0].items.length === 2 && 'expectedVersion' in posts[0], '保存は expectedVersion と items を送る');
 check(rows() === '参加費を確認する|名札を受け取る', '並びどおりDBへ入る');
 check(await page.locator(panel + ' [data-act="save"]').isDisabled(), '保存後は保存ボタンが押せなくなる');
 await page.locator(panel + ' [data-act="del"][data-i="0"]').click();
 await page.locator(panel + ' [data-act="revert"]').click();
 check(await page.locator(panel + ' [data-f="text"]').count() === 2, '変更を取り消すと元に戻る');
 // 他の人が先に保存した場合は409
 run("UPDATE CheckinItemPresets SET Text = '他の人の変更' WHERE SortOrder = 0");
 await page.locator(panel + ' [data-act="del"][data-i="1"]').click();
 await page.locator(panel + ' [data-act="save"]').click();
 await page.waitForSelector(panel + ' [data-act="reload"]');
 check(rows().startsWith('他の人の変更'), '版が合わない保存はDBを上書きしない');
 await page.locator(panel + ' [data-act="reload"]').click();
 await page.waitForFunction(() => document.querySelector('#admin-checkin-presets [data-f="text"]')?.value === '他の人の変更');
 check(true, '「最新を読み込む」で最新の内容に置き換わる');
 lap('チェックイン項目のプリセット');
}

const NAMES_OF = id => ({ 'ss-priv': '特権アカウント', 'ss-off': '停止中のアカウント', 'ss-unc': 'メール未確認のアカウント', 'ss-rec': '復旧中のアカウント' }[id] || id);

// 後続PR（テーマ）は、ここへ [名前, セクション関数] を足す。
const SECTIONS = [['ユーザー一覧に権限の編集ボタンが無い', accountsRolesSection], ['サイト設定（サイト名・説明）（WP22 PR④）', siteSection], ['サービス全体のPush配信の状態（読取専用）', pushServiceSection], ['送信記録の保持日数の欄', retentionSection], ['日次ダイジェストの送信時刻（T50）', digestSection], ['イベントプリセット（フェーズ・タイムテーブル・設問）', eventPresetSection], ['チェックイン項目のプリセット', checkinPresetSection]];

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
const READY = () => { const b = document.querySelector('.edit-bar'); return !!document.querySelector('#site-name:not([disabled])') && (!b || !!b.querySelector('#commit-edit')?.disabled); }; // 保存ボタンは右下に常に出るので、「押せない」ことで変更なしを見る // 最初から編集できる。保存・取消は変更があるときだけ出る
// 保存ボタンは常に出るので、「保存・取消が必要な状態」＝押せる状態で見る（2026-12-30 指示）
const barShown = (page) => page.evaluate(() => { const c = document.querySelector('#commit-edit'); return !!c && !c.disabled; });
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(サービス設定) モーダル=' + await pick('#dialog[open] #dialog-body') + ' / エラー=' + await pick('#dialog[open] #modal-error') + ' / 編集バー=' + await pick('.edit-bar') + ' / 通知=' + await pick('#admin-users-notice'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
