'use strict';
// サービス管理（#/admin/users）のテーマ設定UI（サイトの既定テーマ・テーマ定義）の実ブラウザー検査（WP22 PR⑥）。SEM_FOCUSED_THEME_SETTINGS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。検査専用の状態操作は、合成DBへ node:sqlite だけで行う。
// 対象API：GET /api/ui/themes/editor・POST /api/ui/themes（WP22 PR⑤）と、個人設定の優先の判定に使う GET /api/ui/appearance/editor。
// 所要時間のため service-settings-browser.cjs（権限・サイト設定）とは別script。確認できること／できないことは docs/ui/ADMIN-USERS-CONNECTION.ja.md の「テーマ設定UI（WP22 PR⑥）」に記す。
const crypto = require('node:crypto');
const ME = 'synthetic-user';
const UUID = /^[0-9a-f-]{36}$/;
const THEMES = /\/api\/ui\/themes$/;
const INUSE = '使用中のテーマは削除できません。先に設定を変更してください。';

async function body(args) {
 const { page, context, reference, base, check: report, database, errors, readLimits, demoBase, appearanceReady } = args;
 const verbose = process.env.SEM_THEME_SETTINGS_VERBOSE === '1';
 let last = Date.now();
 const check = (value, label) => { if (verbose) { const now = Date.now(); console.log('  ' + (value ? 'ok' : 'NG') + ' +' + Math.round((now - last) / 100) / 10 + 's: ' + label); last = now; } report(value, label); };
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('テーマ設定UI: 入口・骨格・編集モードでの読込・追加／改名／色／削除の下書き・プレビュー（POST 0と復元）・保存・個人設定の優先・各400／409／401／403／429／500・通信失敗・形式違いの200・結果不明の再送・使用中の削除・非管理者・幅390・demo（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(15000);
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

 // ---- 記録（読取の時刻・書込み・送信本文・画面のログ） ----
 const logs = [], gets = [], writes = [], posts = [], served = [], pathGets = new Map();
 page.on('console', m => logs.push(m.text()));
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'GET' && u.pathname.startsWith('/api/ui/')) { gets.push(Date.now()); pathGets.set(u.pathname, (pathGets.get(u.pathname) || 0) + 1); }
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push({ method: r.method(), path: u.pathname, search: u.search }); if (THEMES.test(u.pathname)) posts.push(r.postData()); }
 });
 await context.addInitScript(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI)); });
 let tokenText = null;
 await page.route('**/api/auth/csrf', async route => { if (tokenText) return route.fulfill({ status: 200, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: tokenText }); const r = await route.fetch(); tokenText = await r.text(); await route.fulfill({ response: r, body: tokenText }); });
 const respond = (route, act) => route.fulfill({ status: act.status, contentType: typeof act.body === 'string' ? 'text/plain' : 'application/json', headers: { 'cache-control': 'no-store' }, body: typeof act.body === 'string' ? act.body : JSON.stringify(act.body ?? { error: 'x' }) });
 const plan = [], eplan = [], gplan = [], aplan = []; // 保存POST・テーマ編集用GET・/api/ui/appearance・/api/ui/appearance/editor の注入（先頭から1回ずつ消費。空なら本物へ通す）
 await page.route('**/api/ui/themes', async route => {
  const act = plan.shift();
  if (!act || act === 'pass') { served.push(Date.now()); return route.fallback(); }
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { served.push(Date.now()); await route.fetch(); return route.abort('failed'); } // サーバーは保存したが応答が届かない
  return respond(route, act);
 });
 await page.route('**/api/ui/themes/editor', async route => { const act = eplan.shift(); if (!act || act === 'pass') return route.fallback(); if (act === 'abort') return route.abort('failed'); return respond(route, act); });
 await page.route('**/api/ui/appearance', async route => { const act = gplan.shift(); if (!act || act === 'pass') return route.fallback(); return respond(route, act); });
 await page.route('**/api/ui/appearance/editor', async route => { const act = aplan.shift(); if (!act || act === 'pass') return route.fallback(); return respond(route, act); });
 const budget = async (n = 1) => { for (;;) { const now = Date.now(), recent = served.filter(t => now - t < 61000); if (recent.length + n <= 25) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };
 const readBudget = async (n = 20) => { for (;;) { const now = Date.now(), recent = gets.filter(t => now - t < 61000); if (recent.length + n <= 150) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };

 // ---- 合成データ（検査専用の状態操作。製品コードへ検査用経路を足さない） ----
 const me = one('SELECT * FROM AspNetUsers WHERE Id = ?', ME);
 const addUser = (id, name) => {
  const email = id + '@example.invalid', row = { ...me, Id: id, UserName: email, NormalizedUserName: email.toUpperCase(), Email: email, NormalizedEmail: email.toUpperCase(), DisplayName: name, IsAdmin: 0, Enabled: 1, EmailConfirmed: 1, Bootstrap: 0, SecurityStamp: crypto.randomUUID(), ConcurrencyStamp: crypto.randomUUID() };
  const keys = Object.keys(row);
  run('INSERT INTO AspNetUsers (' + keys.map(k => '"' + k + '"').join(',') + ') VALUES (' + keys.map(() => '?').join(',') + ')', ...Object.values(row));
 };
 addUser('th-other', '合成テーマ他者');
 asAdmin();
 const addTheme = (id, name, colors = ['#336699', '#F0F4F8', '#FFFFFF', '#102030']) => run('INSERT INTO ThemeCatalogEntries (Id, Name, Accent, Background, Surface, Text, BuiltIn, RowVersion) VALUES (?,?,?,?,?,?,0,1)', id, name, ...colors);
 const dropCustom = () => { run('DELETE FROM UserThemePreferences'); run('DELETE FROM EventThemePreferences'); run('DELETE FROM SiteThemePreferences'); run('DELETE FROM ThemeCatalogEntries WHERE BuiltIn = 0'); };
 const builtins = all('SELECT Id, Name FROM ThemeCatalogEntries WHERE BuiltIn = 1 ORDER BY Id');

 // ---- 補助 ----
 // 背景のワーカーが画面の操作と無関係に書く表（日次ダイジェストは日本時間の送信時刻を過ぎた最初の周期で1行足す）は、操作の前後の比較から外す。時刻によって失敗する原因だった。
 const WORKER_OWNED = ['DailyDigestRuns', 'NotificationReservations', 'NotificationScheduleStates'];
 const tables = all("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").map(r => r.name).filter(n => !WORKER_OWNED.includes(n));
 const fp = () => Object.fromEntries(tables.map(t => { let rows; try { rows = all('SELECT * FROM "' + t + '" ORDER BY rowid'); } catch { rows = all('SELECT * FROM "' + t + '"'); } return [t, JSON.stringify(rows)]; }));
 const changedTables = (a, b) => tables.filter(t => a[t] !== b[t]).join(',');
 const catalog = () => JSON.stringify(all('SELECT * FROM ThemeCatalogEntries ORDER BY Id'));
 const siteRow = () => one('SELECT ThemeId, Mode, RowVersion FROM SiteThemePreferences WHERE Id = 1') ?? null;
 const themeAudits = () => all("SELECT Id, Action, EntityId, ActorId FROM Audits WHERE Id LIKE 'thm:%' ORDER BY rowid");
 const commitBtn = () => page.locator('#commit-edit');
 const dirty = () => page.locator('#dirty-label').textContent();
 const status = () => page.locator('#edit-status').textContent();
 const waitStatus = fragment => page.waitForFunction(f => { const t = document.querySelector('#edit-status')?.textContent || ''; return t.includes(f) && !document.querySelector('#dirty-label').textContent.includes('保存しています'); }, fragment);
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const css = () => page.evaluate(() => { const r = document.documentElement; return JSON.stringify(['--green', '--hero', '--paper', '--surface', '--ink'].map(v => r.style.getPropertyValue(v).toLowerCase()).concat([r.dataset.mode, r.dataset.palette])); });
 const sent = i => JSON.parse(posts[i]);
 const visit = async () => { await readBudget(25); await page.goto(base + '/#/admin/users'); await page.reload(); await page.waitForSelector('#admin-users-moved'); await page.waitForSelector('#begin-site'); };
 const enter = async () => { await page.locator('#begin-site').click(); await page.waitForSelector('.edit-bar'); await page.waitForSelector('#add-system-theme'); };
 const leave = async () => { await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site'); };
 // 画面が管理画面の閲覧（編集の入口あり）のままなら読み直さない（テーマの編集用GETは編集モードに入るたびに最新を読む）。
 const ready = async () => { if ((await page.locator('#begin-site').count()) === 0) await visit(); else await readBudget(15); };
 const relogin = async () => { tokenText = null; await page.locator('input[name=email]').fill('synthetic@example.invalid'); await page.locator('#login-form button.primary').click(); await page.waitForSelector('#login-form', { state: 'detached' }); await page.goto(base + '/#/'); /* 再ログイン後は開いていた画面へ戻る。この検査は一覧から続ける */ await page.waitForSelector('#signed-in-person'); tokenText = null; };
 const rowOf = name => page.locator('.theme-definition').filter({ has: page.getByText(name, { exact: true }) });
 const names = () => page.locator('.theme-definition strong').allTextContents();
 const siteColor = () => page.locator('#site-theme-color'), siteMode = () => page.locator('#site-theme-mode');
 const optionText = sel => page.locator(sel + ' option').allTextContents();
 const applyModal = async () => { await page.locator('#modal-submit').click(); await closed(); };
 const themeModal = async (name, colors) => {
  if (name !== null) await page.locator('#dialog-body [name=ThemeName]').fill(name);
  for (const [k, v] of Object.entries(colors || {})) await page.locator(`#dialog-body [name=Theme${k}]`).fill(v);
 };
 const addDraft = async (name, colors) => { await page.locator('#add-system-theme').click(); await page.waitForSelector('#dialog[open] [name=ThemeName]'); await themeModal(name, colors); await applyModal(); };
 const editDraft = async (name, newName, colors) => { await rowOf(name).locator('[data-theme-edit]').click(); await page.waitForSelector('#dialog[open] [name=ThemeName]'); await themeModal(newName, colors); await applyModal(); };
 const deleteDraft = async name => { await rowOf(name).locator('[data-theme-delete]').click(); await page.waitForSelector('#dialog[open]'); };
 const modalError = () => page.locator('#modal-error').textContent();
 const escape = async () => { await page.keyboard.press('Escape'); await closed(); };
 const noticeText = async () => (await page.locator('#admin-themes-notice').count()) ? page.locator('#admin-themes-notice').textContent() : '';
 const done = async () => { await page.waitForSelector('#begin-site'); await page.waitForSelector('#admin-themes-notice'); };
 const dropInjected429 = () => { const i = readLimits.lastIndexOf('/api/ui/themes'); if (i >= 0) readLimits.splice(i, 1); };
 const secret = '合成下書き秘密語';
 await appearanceReady(page, 'light');
 const only = process.env.SEM_THEME_SETTINGS_ONLY; // 手元の切り分け用（CIでは未設定＝全節）
 const fits = () => page.evaluate(() => { const d = document.querySelector('#dialog'), r = d.getBoundingClientRect(), s = document.querySelector('#modal-submit').getBoundingClientRect(); return { dlg: r.left >= 0 && r.right <= innerWidth + 1, hs: d.scrollWidth <= d.clientWidth + 1, page: document.documentElement.scrollWidth <= innerWidth + 1, sub: s.right <= innerWidth + 1 && s.width > 0 }; });
 const ctx = { ready, fits, page, context, reference, base, check, readLimits, sleep, run, one, all, asAdmin, asNormal, addTheme, dropCustom, builtins, fp, changedTables, catalog, siteRow, themeAudits, commitBtn, dirty, status, waitStatus, closed, css, sent, visit, enter, leave, relogin, rowOf, names, siteColor, siteMode, optionText, applyModal, themeModal, addDraft, editDraft, deleteDraft, modalError, escape, noticeText, done, dropInjected429, secret, plan, eplan, gplan, aplan, posts, gets, pathGets, served, budget, readBudget, logs, errors, demoBase, appearanceReady, lap, verbose, setToken: v => { tokenText = v; } };
 for (const [name, section] of SECTIONS) { if (only && !name.includes(only)) continue; console.log(' ' + name); await section(ctx); }

 // ---- 共通：流量制限・例外・CSP ----
 check(readLimits.length === 0, '読取・書込みの流量制限（429）は意図した注入以外で出ていない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （テーマPOSTの送信 ' + posts.length + '（うち実サーバー ' + served.length + '）・読取GET ' + gets.length + '・合成データだけ）');
 if (verbose) console.log('  読取の内訳 ' + JSON.stringify([...pathGets]));
}

// ============ 1 入口・骨格・読取の回数 ============
async function skeleton(c) {
 const { page, base, check, sleep, run, all, one, builtins, asAdmin, asNormal, visit, enter, leave, names, siteColor, siteMode, optionText, pathGets, posts, fp, changedTables, catalog, siteRow, readBudget, dirty, commitBtn, eplan, aplan, lap, relogin } = c;
 const fp0 = fp(), cat0 = catalog();
 await visit();
 const n = k => pathGets.get(k) || 0;
 const layout = await page.evaluate(() => { const ids = [...document.querySelectorAll('#app > section')].map(s => s.id || s.className); const i = ids.indexOf('admin-profile-questions'); return { next: ids.slice(i, i + 3), h2: [...document.querySelectorAll('#admin-site-theme h2,#admin-system-themes h2')].map(h => h.textContent), after: [...document.querySelectorAll('#app > section')].slice(i + 3, i + 4).map(s => s.className) }; });
 check(layout.next.join() === 'admin-profile-questions,admin-site-theme,admin-system-themes' && layout.h2.join() === 'サイトの既定テーマ,テーマ定義', '区画の順：プロフィールの追加設問→サイトの既定テーマ→テーマ定義（固定mockと同じ順）');
 const t0 = n('/api/ui/themes/editor'), a0 = n('/api/ui/appearance/editor');
 const view = await page.evaluate(() => ({ selects: [...document.querySelectorAll('#admin-site-theme select')].map(s => [s.id, s.disabled, s.options.length, s.options[0].textContent].join('/')), add: !!document.querySelector('#add-system-theme'), rows: document.querySelectorAll('.theme-definition').length, hint: document.querySelector('#admin-themes-hint')?.textContent ?? '', p: document.querySelector('#admin-site-theme p.tiny')?.textContent ?? '', body: document.querySelector('#admin-site-theme').textContent + document.querySelector('#admin-system-themes').textContent }));
 check(view.selects.join('|') === 'site-theme-color/true/1/（編集モードで読み込みます）|site-theme-mode/true/1/（編集モードで読み込みます）' && !view.add && view.rows === 0 && view.hint.includes('編集モードで読み込んで') && view.p === '変更するにはサービス設定を編集してください。' && !/（模擬）|（デモ）|\(デモ\)|demo/i.test(view.body), '閲覧：選択は無効で案内だけ（テーマ一覧は編集モードで読み込む）。追加ボタン・定義の行は出ない。「（模擬）」「（デモ）」を出さない');
 await page.waitForTimeout(8600); // 自動再取得（7.5秒）をまたぐ
 check(n('/api/ui/themes/editor') === t0 && t0 === 0 && n('/api/ui/appearance/editor') === a0 && a0 === 0, '閲覧中は、画面表示・自動再取得でテーマの編集用GET・本人の編集用GETを読まない（編集モードに入るときだけ）');
 lap('入口・骨格・読取');

 // ---- 編集モードに入る：読取は各1回。10の組み込みは削除なし ----
 const tb = n('/api/ui/themes/editor'), ab = n('/api/ui/appearance/editor');
 await enter();
 check(n('/api/ui/themes/editor') === tb + 1 && n('/api/ui/appearance/editor') === ab + 1, '編集モードに入るとき、テーマの編集用GETと本人の編集用GETを各1回だけ読む');
 const rows = await page.evaluate(() => [...document.querySelectorAll('.theme-definition')].map(r => [r.querySelector('strong').textContent, !!r.querySelector('[data-theme-edit]'), !!r.querySelector('[data-theme-delete]'), r.querySelector('.theme-swatch').style.background !== ''].join('/')));
 check(rows.length === builtins.length && rows.every(r => r.endsWith('/true/false/true')) && await c.page.locator('#add-system-theme').isEnabled() && await page.locator('#add-system-theme').textContent() === '＋ テーマを追加', '編集モード：組み込みのテーマは編集のみ（削除は出ない）・見本色つき・「＋ テーマを追加」');
 const opts = await optionText('#site-theme-color');
 check(opts.length === builtins.length + 1 && opts[0].startsWith('（未設定') && (await optionText('#site-theme-mode')).join() === '（未設定：端末設定に従う）,端末設定に従う,ライト,ダーク' && await siteColor().isEnabled() && await siteMode().isEnabled() && await siteColor().inputValue() === '' && await commitBtn().isDisabled() && await dirty() === '変更はありません' && await page.locator('#site-theme-personal').count() === 0, '編集モード：サイト既定は未設定を含む選択肢で有効（行なしは未設定）。保存は無効。個人設定がなければ補助文は出ない');
 check(changedTables(fp0, fp()) === '' && catalog() === cat0 && posts.length === 0, '入っただけでは何も変わらない（POST 0・DB不変）');
 await leave();

 // ---- 編集用GETの失敗・形式違い・401では編集モードに入らない（成功と偽らず、再試行できる） ----
 for (const [label, plan] of [['500', { status: 500, body: { error: 'x' } }], ['形式違いの200（項目が多い）', { status: 200, body: { themes: [], site: { themeId: null, mode: null, version: 0 }, extra: 1 } }], ['通信失敗', 'abort']]) {
  eplan.push(plan); await page.locator('#begin-site').click(); await page.waitForSelector('#admin-themes-error');
  check(await page.locator('.edit-bar').count() === 0 && await page.locator('#begin-site').isEnabled() && (await page.locator('#admin-themes-error').textContent()).includes('編集モードには入っていません'), `テーマの編集用GETが${label}：編集モードに入らず、失敗を示し、再試行できる`);
 }
 aplan.push({ status: 500, body: { error: 'x' } }); await page.locator('#begin-site').click(); await page.waitForSelector('#admin-themes-error');
 check(await page.locator('.edit-bar').count() === 0, '本人の編集用GETが500でも編集モードに入らない');
 await enter(); check(await page.locator('#admin-themes-error').count() === 0, '再試行で入れる（失敗表示は消える）'); await leave();
 eplan.push({ status: 401, body: { error: 'x' } }); await page.locator('#begin-site').click(); await page.waitForSelector('#login-form');
 check(await page.locator('.edit-bar,#site-theme-color').count() === 0, '編集用GETが401：ログインへ戻り、編集モードに入らない');
 await relogin(); await readBudget(25); await page.goto(base + '/#/admin/users'); await page.waitForSelector('#begin-site');
 check(catalog() === cat0 && siteRow() === null && posts.length === 0, '失敗・401でもテーマの表は不変・POST 0（再ログインの記録は除く）');
 lap('編集モードの読込');

 // ---- 一般利用者・担当管理者には入口がない（APIも403） ----
 const evId = 'th-event';
 asNormal(); await readBudget(25); const gb = n('/api/ui/themes/editor'); await page.reload(); await page.waitForSelector('#app h1');
 check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#admin-site-theme,#admin-system-themes,#begin-site,.edit-bar,#site-theme-color').count() === 0 && n('/api/ui/themes/editor') === gb, '一般利用者：テーマの入口はなく、編集用GETも読まない');
 check((await page.context().request.get(base + '/api/ui/themes/editor')).status() === 403, '一般利用者のテーマ編集用APIは403');
 { const cols = all('PRAGMA table_info(SessionEvents)').filter(col => col.notnull && col.dflt_value === null);
  const known = { PhaseKind: 'Hidden', DescriptionFormat: 'text', ClockFormat: 'seconds', DurationFormat: 'units', SongIcon: '🎵', DefaultPrepSeconds: 600, RoundStarts: 1 };
  const row = { Id: evId, ...Object.fromEntries(cols.map(col => [col.name, col.name === 'Id' ? evId : /Date|At$/.test(col.name) ? '2030-01-01T10:00:00.000Z' : /INT|BOOL/i.test(col.type) ? 0 : '']).filter(([k]) => k !== 'Id')), ...Object.fromEntries(Object.entries(known).filter(([k]) => cols.some(col => col.name === k))) };
  run('INSERT INTO SessionEvents (' + Object.keys(row).map(k => '"' + k + '"').join(',') + ') VALUES (' + Object.keys(row).map(() => '?').join(',') + ')', ...Object.values(row)); }
 run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?, ?, ?)', evId, 'synthetic-user', new Date().toISOString());
 await readBudget(25); await page.reload(); await page.waitForSelector('#app h1');
 check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#admin-site-theme,#admin-system-themes,#begin-site,.edit-bar').count() === 0 && (await page.context().request.get(base + '/api/ui/themes/editor')).status() === 403, '担当管理者：テーマの入口はなく、APIも403');
 run('DELETE FROM EventAdmins WHERE UserId = ? AND EventId = ?', 'synthetic-user', evId); run('DELETE FROM SessionEvents WHERE Id = ?', evId); asAdmin();
 check(posts.length === 0, '非管理者ではテーマのPOSTも出ない');
 lap('権限');
}

// ============ 2 下書き（追加・改名・色・削除）・プレビュー（POST 0と復元） ============
async function drafts(c) {
 const { page, base, check, sleep, run, builtins, dropCustom, addTheme, visit, enter, leave, names, siteColor, siteMode, optionText, pathGets, posts, fp, changedTables, catalog, siteRow, css, readBudget, dirty, commitBtn, relogin, addDraft, editDraft, deleteDraft, applyModal, modalError, gplan, lap, secret, themeModal } = c;
 dropCustom(); addTheme('ct-keep', '合成既存甲'); addTheme('ct-del', '合成削除乙'); addTheme('ct-used', '合成使用丙');
 run('INSERT INTO UserThemePreferences (UserId, ThemeId, Mode, RowVersion) VALUES (?, ?, NULL, 1)', 'th-other', 'ct-used'); // 他の利用者の個人設定で選択中＝使用中
 await visit(); const base0 = await css(), fp0 = fp(), cat0 = catalog(), n0 = posts.length;
 await enter();
 const delCount = await page.locator('[data-theme-delete]').count();
 check(delCount === 3 && (await names()).includes('合成既存甲') && !(await page.locator(`.theme-definition:has-text("${builtins[0].Name}") [data-theme-delete]`).count()), '編集モード：カスタムの3件だけ削除が出る（組み込みは出ない）');
 // 追加：UIで先に止める入力
 await page.locator('#add-system-theme').click(); await page.waitForSelector('#dialog[open] [name=ThemeName]');
 check(await page.locator('#dialog-title').textContent() === 'テーマを追加' && await page.locator('#modal-submit').textContent() === '下書きに反映' && await page.locator('#dialog-body input[type=color]').count() === 4 && await page.locator('#dialog-body [name=ThemeName]').getAttribute('maxlength') === '30' && (await page.locator('#dialog-body p.tiny').textContent()).includes('ライト表示の配色です'), '追加のモーダル：テーマ名（30字）・4色・説明（固定mockと同じ構成）');
 await themeModal('   ', {}); await page.locator('#modal-submit').click();
 check((await modalError()).startsWith('テーマ名を指定してください') && await page.locator('#dialog[open]').count() === 1, '名前が空白だけ：mockの文言で止める（モーダルは開いたまま）');
 await page.locator('#dialog-body [name=ThemeName]').evaluate((el, v) => { el.value = v; }, '名'.repeat(31)); await page.locator('#modal-submit').click();
 check((await modalError()).includes('30文字以内'), '名前31字：止める');
 await page.locator('#dialog-body [name=ThemeName]').evaluate((el, v) => { el.value = v; }, '合成\u0001名'); await page.locator('#modal-submit').click();
 check((await modalError()).includes('使えない文字'), '名前に制御文字：止める');
 await themeModal(builtins[0].Name.toLowerCase(), {}); await page.locator('#modal-submit').click();
 check((await modalError()).includes('重複'), '組み込みの名前と大文字小文字違いの重複：止める');
 await themeModal('合成既存甲', {}); await page.locator('#modal-submit').click();
 check((await modalError()).includes('重複'), 'カスタムの名前と同じ：止める');
 await themeModal(secret + '一', { Accent: '#aa3366', Background: '#fbf3f6', Surface: '#fffafb', Text: '#36212a' }); await applyModal();
 check((await names()).includes(secret + '一') && (await dirty()).includes('テーマに未保存の変更があります') && await commitBtn().isEnabled() && await page.locator('[data-theme-delete]').count() === 4 && (await optionText('#site-theme-color')).includes(secret + '一') && posts.length === n0 && changedTables(fp0, fp()) === '', '追加：下書きに現れ、サイト既定の選択肢にも出る。保存可。POST 0・DB不変');
 await editDraft('合成既存甲', '合成改名甲', {}); check((await names()).includes('合成改名甲') && !(await names()).includes('合成既存甲'), 'カスタムの改名：下書きに反映');
 // プレビュー：サイト既定に下書きの新規テーマを選ぶ→CSS変数・明るさが変わる（個人設定なし）
 await siteColor().selectOption({ label: secret + '一' });
 const p1 = JSON.parse(await css());
 check(p1[0] === '#aa3366' && p1[2] === '#fbf3f6' && p1[3] === '#fffafb' && p1[4] === '#36212a' && p1[5] === 'light' && p1[6] === 'green' && await css() !== base0, 'プレビュー：下書きのテーマの4色が配色（CSS変数）へ反映される');
 await siteMode().selectOption('dark');
 const p2 = JSON.parse(await css());
 check(p2[5] === 'dark' && p2[1] === '#223039', 'プレビュー：明るさ「ダーク」の下書きも反映される');
 await siteMode().selectOption('light'); await editDraft(secret + '一', null, { Accent: '#112233' }); await sleep(50);
 const p3 = JSON.parse(await css());
 check(p3[0] === '#112233' && p3[2] === '#fbf3f6' && p3[5] === 'light', '選択中のテーマの色を変えると、プレビューも追従する');
 check(posts.length === n0 && changedTables(fp0, fp()) === '' && catalog() === cat0 && siteRow() === null, 'プレビューまでPOST 0・DB不変');
 // 組み込みの編集（改名・色）
 const teal = builtins.find(b => b.Id === 'teal');
 await editDraft(teal.Name, teal.Name + '改', { Accent: '#0a0b0c' });
 check((await names()).includes(teal.Name + '改') && (await dirty()).includes('テーマ'), '組み込みのテーマも名前・色を編集できる（下書き）');
 // 削除：未使用は確認→下書きで削除、使用中はmockの案内だけ
 await deleteDraft('合成削除乙');
 check(await page.locator('#dialog-title').textContent() === 'テーマを削除' && (await page.locator('#dialog-body').textContent()) === '未使用のテーマを削除しますか？' && await page.locator('#modal-submit').textContent() === '下書きで削除', '未使用のテーマの削除：mockの確認（「未使用のテーマを削除しますか？」）');
 await applyModal();
 check(!(await names()).includes('合成削除乙') && !(await optionText('#site-theme-color')).includes('合成削除乙') && posts.length === n0, '削除は下書き（行と選択肢から消える・POST 0）');
 await deleteDraft('合成使用丙');
 check(await page.locator('#dialog-title').textContent() === 'テーマの削除' && (await page.locator('#dialog-body').textContent()) === INUSE && await page.locator('#modal-submit').textContent() === '閉じる', '使用中（他の利用者の個人設定）のテーマの削除：mockの文言「使用中のテーマは削除できません。先に設定を変更してください。」');
 await applyModal(); check((await names()).includes('合成使用丙'), '使用中のテーマは下書きでも残る');
 await deleteDraft(secret + '一');
 check((await page.locator('#dialog-body').textContent()) === INUSE, 'サイト既定に下書きで選んでいるテーマの削除も同じ案内');
 await applyModal();
 check(posts.length === n0 && changedTables(fp0, fp()) === '' && catalog() === cat0, '削除の操作までPOST 0・DB不変');
 lap('下書き・プレビュー');

 // ---- 取消：確定値へ戻る ----
 await leave();
 check(await css() === base0 && posts.length === n0 && catalog() === cat0 && await page.locator('.theme-definition').count() === 0 && await page.locator('.edit-bar').count() === 0, '取消：プレビューは確定値（CSS変数）へ戻り、下書きは残らない。POST 0');
 await enter(); check(!(await names()).includes(secret + '一') && (await names()).includes('合成既存甲') && await siteColor().inputValue() === '', '入り直すと下書きは残らず、保存済みの内容');
 // ---- ルート移動：プレビュー中に別画面へ ----
 await addDraft(secret + '二', { Accent: '#445566' }); await siteColor().selectOption({ label: secret + '二' });
 check(await css() !== base0, '（前提）ルート移動の前はプレビュー中');
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('#app .stats,#app tbody');
 check(await css() === base0 && posts.length === n0, 'ルート移動でプレビューは確定値へ戻る（POST 0）');
 await readBudget(25); await page.evaluate(() => { location.hash = '#/admin/users'; }); await page.waitForSelector('#begin-site');
 check(await page.locator('.edit-bar').count() === 0 && await css() === base0, '戻ると下書きは残らない');
 // ---- 編集中は自動再取得が走らない（下書き・プレビューが保たれる） ----
 await enter(); await addDraft(secret + '三', { Accent: '#778899' }); await siteColor().selectOption({ label: secret + '三' }); const pv = await css(), gt = pathGets.get('/api/ui/themes/editor');
 await page.waitForTimeout(8600);
 check(await css() === pv && pathGets.get('/api/ui/themes/editor') === gt && (await names()).includes(secret + '三'), '編集中は自動再取得が走らず、下書き・プレビューは保たれる');
 // ---- 401（他の読取で失効）：ログインへ。プレビューは残らない ----
 gplan.push({ status: 401, body: { error: 'x' } }); await page.evaluate(() => window.dispatchEvent(new HashChangeEvent('hashchange'))); await page.waitForSelector('#login-form');
 const cleared = async () => (JSON.parse(await css()).slice(0, 5)).every(v => v === '');
 check(await cleared() && await page.locator('.edit-bar,#site-theme-color').count() === 0 && posts.length === n0, '401：ログイン画面へ戻り、プレビューの配色は残らない');
 await relogin(); await readBudget(25); await page.goto(base + '/#/admin/users'); await page.waitForSelector('#begin-site'); await enter(); await addDraft(secret + '四', { Accent: '#556677' }); await siteColor().selectOption({ label: secret + '四' });
 check(await css() !== base0, '（前提）pagehide前はプレビュー中');
 await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
 check(await cleared(), 'pagehideでプレビューを残さない');
 await readBudget(25); await page.reload(); await page.waitForSelector('#begin-site'); await enter(); await addDraft(secret + '五', { Accent: '#667788' }); await siteColor().selectOption({ label: secret + '五' });
 await page.locator('#menu').click(); await page.locator('#logout').click(); await page.waitForSelector('#login-form');
 check(await cleared() && await page.locator('.edit-bar,#site-theme-color').count() === 0 && posts.length === n0 && catalog() === cat0, 'ログアウトでプレビューは残らず、下書きも残らない（POST 0・DB不変）');
 await relogin(); await readBudget(25);
 lap('取消・移動・401・pagehide・ログアウト');
}

// ============ 3 固定mockとの骨格・採用スタイルの一致（390／1440） ============
async function mockMatch(c) {
 const { page, reference, check, appearanceReady, ready, enter, leave, lap } = c;
 await ready();
 await reference.evaluate(() => { localStorage.clear(); sessionStorage.clear(); }); await reference.reload(); await reference.waitForSelector('#login-form');
 await reference.evaluate(() => { current = db.users.find(u => u.IsAdmin).Id; location.hash = '#/admin/users'; render(); });
 await reference.waitForSelector('#begin-site');
 const probe = (p, edit) => p.evaluate(edit => {
  const secs = [...document.querySelectorAll('#app > section')], find = t => secs.find(s => s.querySelector('h2')?.textContent === t);
  const st = find('サイトの既定テーマ'), df = find('テーマ定義'), row = df.querySelector('.theme-definition'), anchor = secs.findIndex(s => s.querySelector('h2')?.textContent === 'プロフィールの追加設問');
  const pick = (el, skipBg) => { if (!el) return null; const s = getComputedStyle(el), r = el.getBoundingClientRect(); return [s.fontFamily, s.fontSize, s.fontWeight, s.padding, s.margin, s.borderRadius, skipBg ? '' : s.backgroundColor, s.color, s.display, s.borderTopWidth, Math.round(r.width), Math.round(r.height)]; };
  const shape = el => [...el.children].filter(e => !e.classList.contains('begin-section')).map(e => e.tagName + '.' + e.className + (e.disabled ? '#' : '')).join('|');
  const out = { order: secs.map(s => s.querySelector('h2')?.textContent).filter(t => ['プロフィールの追加設問', 'サイトの既定テーマ', 'テーマ定義'].includes(t)).join(), stIndex: secs.indexOf(st) - anchor, dfIndex: secs.indexOf(df) - anchor,
   stShape: st.className + ':' + shape(st), stLabels: [...st.querySelectorAll('label')].map(l => l.firstChild.textContent + ':' + shape(l)).join('|'), stP: st.querySelector('p.tiny').textContent, dfClass: df.className };
  out.style = [st, st.querySelector('h2'), st.querySelector('.form-grid'), ...st.querySelectorAll('label'), ...st.querySelectorAll('select'), st.querySelector('p.tiny')].map(e => pick(e));
  if (edit) { out.rowShape = shape(row) + ':' + [...row.querySelectorAll('button')].map(b => b.textContent + '/' + b.className).join(); out.dfShape = shape(df).split('|').slice(0, 2).join('|'); out.rowStyle = [df, df.querySelector('h2'), df.querySelector('#add-system-theme'), row, row.querySelector('.theme-swatch'), row.querySelector('strong'), row.querySelector('[data-theme-edit]')].map((e, i) => pick(e, i === 4)); out.rowStyle[0][11] = 0; /* 区画の高さは行数（組み込みの数）で決まるため比べない */ }
  return out;
 }, edit);
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  for (const mode of ['閲覧', '編集']) {
   if (mode === '編集') { await reference.locator('#begin-site').click(); await reference.waitForSelector('#add-system-theme'); await enter(); await page.waitForTimeout(450); }
   await reference.evaluate(() => document.querySelectorAll('#app > section.panel .field-help').forEach(h => h.style.removeProperty('display'))); // 固定mockの?ボタンの表示は読込の順序で揺れる（annotateの最終状態＝表示）ため揃える
   for (const p of [reference, page]) await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending'));
   const a = await probe(reference, mode === '編集'), b = await probe(page, mode === '編集');
   const diff = [];
   for (const k of ['order', 'stIndex', 'dfIndex', 'stShape', 'stLabels', 'dfClass', 'rowShape', 'dfShape']) if (JSON.stringify(a[k]) !== JSON.stringify(b[k])) diff.push(k + ' ' + JSON.stringify(a[k]) + ' <> ' + JSON.stringify(b[k]));
   a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) diff.push('style' + i + ' ' + JSON.stringify(x) + ' <> ' + JSON.stringify(b.style[i])); });
   if (a.rowStyle) a.rowStyle.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.rowStyle[i])) diff.push('row' + i + ' ' + JSON.stringify(x) + ' <> ' + JSON.stringify(b.rowStyle[i])); });
   if (mode === '閲覧' && a.stP !== b.stP) diff.push('p ' + a.stP + ' <> ' + b.stP);
   if (diff.length) console.log('  差分', width, mode, diff.join(' / '));
   check(diff.length === 0, `テーマの区画(${mode}・${width}px)の順・骨格・字体・配色・寸法が固定mockと一致`);
   check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `テーマの区画(${mode}・${width}px)で横はみ出しなし`);
  }
  await leave(); await reference.locator('#cancel-edit').click(); await reference.waitForSelector('#begin-site');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await reference.setViewportSize({ width: 1440, height: 900 });
 lap('固定mockとの一致');
}

// ============ 4 保存：1回の要求・DB（カタログ・サイト既定・監査）・保存後の反映・同じ要求でのサイト既定の変更と削除 ============
async function saving(c) {
 const { page, base, check, run, one, all, builtins, dropCustom, addTheme, visit, ready, enter, leave, names, siteColor, siteMode, optionText, posts, fp, changedTables, siteRow, themeAudits, css, readBudget, dirty, commitBtn, rowOf, addDraft, editDraft, deleteDraft, applyModal, sent, done, noticeText, lap, secret, pathGets, status } = c;
 dropCustom(); addTheme('ct-unused', '合成未使用甲'); addTheme('ct-used', '合成使用乙'); addTheme('ct-edit', '合成改名前丙');
 run('INSERT INTO UserThemePreferences (UserId, ThemeId, Mode, RowVersion) VALUES (?, ?, NULL, 1)', 'th-other', 'ct-used');
 const rose = builtins.find(b => b.Id === 'rose'), ver = id => one('SELECT RowVersion FROM ThemeCatalogEntries WHERE Id = ?', id).RowVersion;
 await ready(); const fp0 = fp(), a0 = themeAudits().length, k0 = posts.length, roseVer = ver('rose'), editVer = ver('ct-edit'), unusedVer = ver('ct-unused');
 await enter();
 await addDraft(secret + '新一', { Accent: '#aa3366', Background: '#fbf3f6', Surface: '#fffafb', Text: '#36212a' });
 await addDraft(secret + '新二', { Accent: '#14766e' });
 await editDraft(rose.Name, rose.Name + '改', { Accent: '#112233' });
 await editDraft('合成改名前丙', '合成改名後丙', { Background: '#eeeeee' });
 await siteColor().selectOption({ label: secret + '新一' }); await siteMode().selectOption('dark');
 await deleteDraft('合成未使用甲'); await applyModal();
 check((await dirty()).includes('テーマに未保存の変更があります') && posts.length === k0, '下書き：新規2・改名と色の変更2・削除1・サイト既定（新規テーマ＋ダーク）。まだ送らない');
 await commitBtn().dblclick(); await done();
 check(posts.length === k0 + 1, '二重クリックでも要求は1回');
 const b = sent(k0);
 check(Object.keys(b).join() === 'operationId,upserts,deleted,site' && UUID.test(b.operationId) && b.upserts.length === 4 && b.upserts.every(u => Object.keys(u).join() === 'id,key,expectedVersion,name,accent,background,surface,text' && /^#[0-9A-F]{6}$/.test(u.accent + '') && /^#[0-9A-F]{6}$/.test(u.text + '')), '送信内容：operationId・upserts（4）・deleted・site。色は大文字の#RRGGBB');
 const fresh = b.upserts.filter(u => u.id === null), existing = b.upserts.filter(u => u.id !== null);
 check(fresh.map(u => u.key).join() === 'new-1,new-2' && fresh.every(u => u.expectedVersion === 0) && fresh[0].name === secret + '新一' && fresh[0].accent === '#AA3366' && existing.map(u => u.id).sort().join() === 'ct-edit,rose' && existing.every(u => u.key === null) && existing.find(u => u.id === 'rose').expectedVersion === roseVer && existing.find(u => u.id === 'ct-edit').expectedVersion === editVer, '新規はkey（new-1・new-2）・版0。既存の変更はidと読込時の版');
 check(JSON.stringify(b.deleted) === JSON.stringify([{ id: 'ct-unused', expectedVersion: unusedVer }]) && JSON.stringify(b.site) === JSON.stringify({ expectedVersion: 0, theme: { key: 'new-1' }, mode: 'dark' }), '削除はidと読込時の版。サイト既定は新規テーマをkeyで指定（版0・mode dark）');
 const created = all("SELECT Id, Name, Accent, Background, Surface, Text, BuiltIn FROM ThemeCatalogEntries WHERE Name LIKE ? ORDER BY Name", secret + '新%');
 check(created.length === 2 && created.every(r => /^c-[0-9a-f]{16}$/.test(r.Id) && r.BuiltIn === 0) && created[0].Accent === '#AA3366' && created[0].Surface === '#FFFAFB' && one('SELECT Name, Accent FROM ThemeCatalogEntries WHERE Id = ?', 'rose').Name === rose.Name + '改' && one('SELECT Accent FROM ThemeCatalogEntries WHERE Id = ?', 'rose').Accent === '#112233' && one('SELECT Name, Background FROM ThemeCatalogEntries WHERE Id = ?', 'ct-edit').Background === '#EEEEEE' && !one('SELECT 1 AS x FROM ThemeCatalogEntries WHERE Id = ?', 'ct-unused') && !!one('SELECT 1 AS x FROM ThemeCatalogEntries WHERE Id = ?', 'ct-used'), 'DB：新規（c-＋hex16・大文字の色）・組み込みの改名と色・カスタムの改名・未使用の削除。使用中は残る');
 const site = siteRow();
 check(site && site.ThemeId === created[0].Id && site.Mode === 2 && site.RowVersion === 1, 'DB：サイト既定は新規テーマ・ダーク・版1');
 check(changedTables(fp0, fp()) === 'Audits,SiteThemePreferences,ThemeCatalogEntries', 'DB：変わる表はカタログ・サイト既定・監査だけ。実際：' + changedTables(fp0, fp()));
 const a = themeAudits().slice(a0), kinds = a.map(r => r.Action).sort().join();
 check(a.length === 6 && kinds === 'SiteThemeChanged,SystemThemeCreated,SystemThemeCreated,SystemThemeDeleted,SystemThemeUpdated,SystemThemeUpdated' && a.every(r => r.ActorId === 'synthetic-user') && !JSON.stringify(a).includes('合成') && !JSON.stringify(a).includes('#AA3366'), '監査：種類・対象・操作者だけ（名前・色を含まない）');
 check((await noticeText()).includes('テーマを保存しました') && await page.locator('.edit-bar').count() === 0 && await page.locator('#begin-site').count() === 1 && await page.locator('.theme-definition').count() === 0, '保存後：通知を示し、編集モードを終える（閲覧では一覧は読み込まない）');
 const after = JSON.parse(await css());
 check(after[5] === 'dark' && after[1] === '#223039', '保存後：/api/ui/appearance を取り直して、ダーク（サイト既定）が反映される');
 await enter();
 check((await names()).includes(secret + '新一') && (await names()).includes('合成改名後丙') && !(await names()).includes('合成未使用甲') && await siteColor().inputValue() === created[0].Id && await siteMode().inputValue() === 'dark' && await commitBtn().isDisabled(), '入り直すと保存済みの内容（新規・改名・サイト既定・ダーク）。保存は無効');
 await leave();
 lap('保存');

 // ---- サイト既定を別のテーマへ変え、同じ要求で元のテーマを削除する ----
 await ready(); const k1 = posts.length;
 await enter();
 await deleteDraft(secret + '新一');
 check(await page.locator('#dialog-body').textContent() === INUSE, '（前提）サイト既定のテーマは、下書きのままでは削除できない（保存済みの参照）');
 await applyModal();
 await siteColor().selectOption(''); await deleteDraft(secret + '新一');
 check(await page.locator('#dialog-title').textContent() === 'テーマを削除', 'サイト既定を外す下書きにすると、同じ要求で削除できる（確認に進む）');
 await applyModal();
 const lastRead = () => page.waitForResponse(r => r.request().method() === 'GET' && r.url().includes('/api/ui/profile-questions/editor'));
 // 自動更新の周期（7.5秒ごとの再取得）が、この検査の時間帯に勝手に重なると、再描画が2回になり、仕様どおり通知が消えて外れる（CIで1回失敗）。
 // 検査が起こす「重なる1回」だけが再取得になるよう、保存から判定までの間、周期の再取得を止める（autoTick は非表示の間は動かない）。表示への復帰の通知（visibilitychange）は、表示の状態を一瞬だけ戻して自分で起こす。
 const setHidden = hidden => page.evaluate(h => { Object.defineProperty(document, 'hidden', { configurable: true, get: () => h }); }, hidden);
 await setHidden(true);
 const reloaded = lastRead();
 await commitBtn().click(); await done(); await reloaded; await page.waitForTimeout(300);
 // 保存直後の読み直しに、自動更新と同じ再取得（visibilitychange→autoTick）が続けて重なっても、保存成功の通知は見られる前に消えない。次の再取得で消える（今の仕様）
 const again = lastRead();
 await page.evaluate(() => { Object.defineProperty(document, 'hidden', { configurable: true, get: () => false }); document.dispatchEvent(new Event('visibilitychange')); Object.defineProperty(document, 'hidden', { configurable: true, get: () => true }); });
 await again; await page.waitForTimeout(300);
 check(await page.locator('#admin-themes-notice').count() === 1 && (await noticeText()).includes('テーマを保存しました'), '保存直後の読み直しに再描画がもう1回重なっても、保存成功の通知は残る（再描画を2回続けて起こす）');
 await page.evaluate(() => { delete document.hidden; });
 const third = lastRead();
 await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange'))); await third; await page.waitForTimeout(300);
 check(await page.locator('#admin-themes-notice').count() === 0, '通知は、そのあとの再取得で消える（表示の消え方は従来どおり）');
 const b2 = sent(k1);
 check(posts.length === k1 + 1 && b2.deleted.length === 1 && b2.upserts.length === 0 && b2.site.theme === null && b2.site.mode === 'dark' && b2.site.expectedVersion === 1 && siteRow().ThemeId === null && siteRow().RowVersion === 2 && !one('SELECT 1 AS x FROM ThemeCatalogEntries WHERE Name = ?', secret + '新一'), '1回の要求でサイト既定を外し、元のテーマを削除できた（DB：参照なし・版2）');
 lap('サイト既定の変更と削除');
}

// ============ 5 個人設定が優先されるとき（サイト既定が見えない）の補助文とプレビュー ============
async function personal(c) {
 const { page, check, run, builtins, dropCustom, visit, ready, enter, leave, siteColor, siteMode, posts, css, editDraft, themeModal, lap } = c;
 dropCustom();
 const teal = builtins.find(b => b.Id === 'teal');
 run('INSERT INTO UserThemePreferences (UserId, ThemeId, Mode, RowVersion) VALUES (?, ?, NULL, 1)', 'synthetic-user', 'teal');
 await visit(); const base0 = await css(), n0 = posts.length;
 await enter();
 const note = await page.locator('#site-theme-personal').textContent();
 check(note.includes('配色') && !note.includes('明るさ') && note.includes('個人設定が優先'), '個人の配色が選ばれているとき、サイトの既定は見えない旨の補助文を示す（配色のみ）');
 await siteColor().selectOption({ label: builtins.find(b => b.Id === 'coral').Name });
 check(await css() === base0, 'サイト既定の配色を変えても、個人の配色が優先なのでプレビューは変わらない');
 await siteMode().selectOption('dark');
 check(JSON.parse(await css())[5] === 'dark', '明るさは個人設定がなければサイト既定が反映される（ダーク）');
 await siteMode().selectOption('');
 await editDraft(teal.Name, null, { Accent: '#0a0b0c' });
 check(JSON.parse(await css())[0] === '#0a0b0c', '個人が選んでいるテーマの色を編集すると、プレビューへ反映される');
 await leave();
 check(await css() === base0 && posts.length === n0, '取消で確定値へ戻る（POST 0）');
 run('UPDATE UserThemePreferences SET Mode = 2 WHERE UserId = ?', 'synthetic-user');
 await ready(); await enter();
 check((await page.locator('#site-theme-personal').textContent()).includes('配色・明るさ'), '個人の明るさも選ばれているとき、補助文は「配色・明るさ」');
 await siteMode().selectOption('light'); const m = JSON.parse(await css());
 check(m[5] === 'dark', '個人の明るさ（ダーク）が優先され、サイト既定のライトはプレビューに出ない');
 await leave(); run('DELETE FROM UserThemePreferences WHERE UserId = ?', 'synthetic-user');
 lap('個人設定の優先');
}

// ============ 6 エラー注入・実サーバーの競合・結果不明の再送 ============
async function failures(c) {
 const { page, check, run, one, all, dropCustom, addTheme, visit, ready, enter, leave, names, siteColor, posts, fp, changedTables, catalog, siteRow, themeAudits, readBudget, dirty, status, commitBtn, rowOf, addDraft, editDraft, deleteDraft, applyModal, plan, waitStatus, sent, done, noticeText, dropInjected429, lap, readLimits } = c;
 dropCustom(); addTheme('ct-a', '合成注入甲'); addTheme('ct-v', '合成版競合乙'); addTheme('ct-d', '合成削除丙');
 await ready(); await enter();
 await addDraft('合成注入用', { Accent: '#223344' });
 const snap = catalog(), fpx = fp();
 const failCase = async (label, act, fragment, extra) => {
  plan.push(act); const k = posts.length; await commitBtn().click(); await waitStatus(fragment);
  check(posts.length === k + 1 && (await dirty()).includes('テーマ') && await commitBtn().isEnabled() && await commitBtn().textContent() === '変更を保存' && catalog() === snap && siteRow() === null && await noticeText() === '' && await page.locator('.edit-bar').count() === 1 && (await names()).includes('合成注入用') && (!extra || await extra()), `${label}：固定文言を示し、下書きを保ち、成功と表示せず、DB不変`);
 };
 for (const code of ['name', 'color', 'duplicate', 'count', 'builtIn', 'themeId', 'siteTheme', 'mode']) await failCase(`400（${code}）`, { status: 400, body: { error: 'x', code } }, { name: 'テーマ名を指定してください', color: '色を選択してください', duplicate: '重複', count: '40件', builtIn: '組み込みのテーマは削除できません', themeId: '対象のテーマを確認できません', siteTheme: '既定テーマに、存在しないテーマ', mode: '明るさの選択' }[code]);
 await failCase('400（body）', { status: 400, body: { error: 'x', code: 'body' } }, '入力内容を確認してください');
 await failCase('403', { status: 403, body: { error: 'x' } }, '全体管理者の権限が必要です');
 await failCase('429', { status: 429, body: { error: 'x' } }, '操作が多すぎます'); dropInjected429();
 await failCase('409（operationId）', { status: 409, body: { error: 'x', code: 'operationId' } }, '別の内容で使用済み');
 await failCase('409（themeVersion）', { status: 409, body: { error: 'x', code: 'themeVersion' } }, 'テーマは他の画面・操作で更新されています', async () => await page.locator('#theme-reload').isEnabled());
 await failCase('409（siteVersion）', { status: 409, body: { error: 'x', code: 'siteVersion', currentVersion: 9 } }, 'サイトの既定テーマは他の画面・操作で更新されています', async () => await page.locator('#theme-reload').isEnabled());
 // 結果不明：500・通信失敗・形式違いの200。確認が済むまで編集を止め、同じoperationId・同じ本文で再送する。
 const unknownCase = async (label, act) => {
  plan.push(act); const k = posts.length; await commitBtn().click(); await waitStatus('保存できたかどうか');
  check(posts.length === k + 1 && await commitBtn().textContent() === '保存結果を確認する' && (await dirty()).includes('保存結果を確認できていません') && catalog() === snap && await noticeText() === '' && await page.locator('.edit-bar').count() === 1 && await page.locator('#add-system-theme').isDisabled() && await siteColor().isDisabled(), `${label}：結果不明として扱い、成功と表示せず、編集を止め、DB不変`);
  return posts[k];
 };
 const u1 = await unknownCase('500', { status: 500, body: { error: 'x' } });
 const u2 = await unknownCase('通信失敗', 'abort');
 const valid = { themes: [], site: { themeId: null, mode: null, version: 0 }, created: [] };
 const u3 = await unknownCase('形式違いの200（保存内容が現れない）', { status: 200, body: valid });
 const u4 = await unknownCase('形式違いの200（項目が多い）', { status: 200, body: { ...valid, extra: 1 } });
 const u5 = await unknownCase('JSONでない200', { status: 200, body: 'ok' });
 check([u2, u3, u4, u5].every(x => x === u1) && UUID.test(JSON.parse(u1).operationId), '結果不明の再送は毎回同じoperationId・同じ本文');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 check(catalog() === snap && (await page.locator('#admin-presets-notice').textContent()).includes('結果は確認できていません'), '結果不明のまま取消すと、その旨を示し、下書きを捨てる');
 lap('エラー注入');

 // ---- 結果不明の本物：サーバーは保存したが応答が届かない→同じoperationIdで再送→二重に保存されない ----
 await ready(); await enter(); await addDraft('合成再送用', { Accent: '#334455' });
 const a1 = themeAudits().length, k1 = posts.length;
 plan.push('passThenAbort'); await commitBtn().click(); await waitStatus('保存できたかどうか');
 check(posts.length === k1 + 1 && !!one('SELECT 1 AS x FROM ThemeCatalogEntries WHERE Name = ?', '合成再送用') && await commitBtn().textContent() === '保存結果を確認する', '（前提）サーバーは保存済みだが、応答は届かなかった（成功と表示しない）');
 await commitBtn().click(); await done();
 check(posts.length === k1 + 2 && posts[k1 + 1] === posts[k1] && all('SELECT Id FROM ThemeCatalogEntries WHERE Name = ?', '合成再送用').length === 1 && themeAudits().length === a1 + 1, '再送は同じoperationId・同じ本文で届き、二重に保存されない（テーマ1件・監査1回分）');
 lap('結果不明の再送');

 // ---- 実サーバーの409 themeVersion：保存直前に他の操作で版が進む→下書きを保ち「最新を読み込む」→重ねて保存 ----
 await ready(); await enter(); await editDraft('合成版競合乙', '合成版競合乙改', { Accent: '#abcdef' });
 run('UPDATE ThemeCatalogEntries SET Accent = ?, RowVersion = RowVersion + 1 WHERE Id = ?', '#010203', 'ct-v'); const snapV = catalog(), kV = posts.length;
 await commitBtn().click(); await waitStatus('テーマは他の画面・操作で更新されています');
 check(posts.length === kV + 1 && catalog() === snapV && await page.locator('#theme-reload').isEnabled() && (await names()).includes('合成版競合乙改') && await noticeText() === '', '実サーバーの409 themeVersion：DB不変・下書きを保ち「最新を読み込む」を示す');
 await page.locator('#theme-reload').click(); await waitStatus('最新のテーマを読み込み');
 check(await page.locator('#theme-reload').count() === 0 && (await names()).includes('合成版競合乙改'), '最新を読み込む：触ったテーマは下書きのまま、競合の表示は消える');
 await commitBtn().click(); await done();
 check(one('SELECT Name, Accent FROM ThemeCatalogEntries WHERE Id = ?', 'ct-v').Name === '合成版競合乙改' && sent(posts.length - 1).upserts[0].expectedVersion === 2, '最新の版で保存し直すと、重ねた内容が保存される');
 // ---- 実サーバーの409 siteVersion ----
 await ready(); await enter(); await siteColor().selectOption({ label: '合成注入甲' });
 run('INSERT INTO SiteThemePreferences (Id, ThemeId, Mode, RowVersion) VALUES (1, NULL, NULL, 1)'); const kS = posts.length;
 await commitBtn().click(); await waitStatus('サイトの既定テーマは他の画面・操作で更新されています');
 check(posts.length === kS + 1 && siteRow().ThemeId === null && await page.locator('#theme-reload').isEnabled() && await siteColor().inputValue() === 'ct-a', '実サーバーの409 siteVersion：DB不変・下書きを保ち「最新を読み込む」を示す');
 await page.locator('#theme-reload').click(); await waitStatus('最新のテーマを読み込み'); await commitBtn().click(); await done();
 check(siteRow().ThemeId === 'ct-a' && siteRow().RowVersion === 2 && sent(posts.length - 1).site.expectedVersion === 1, '最新の版で保存し直すと保存される（版2）');
 lap('実サーバーの競合');

 // ---- 実サーバーの409 themeInUse：編集中に他の利用者がテーマを選ぶ→削除の保存は全体を巻き戻し、案内する ----
 await ready(); await enter(); await deleteDraft('合成削除丙'); await applyModal(); await addDraft('合成巻戻し用', { Accent: '#998877' });
 run('INSERT INTO UserThemePreferences (UserId, ThemeId, Mode, RowVersion) VALUES (?, ?, NULL, 1)', 'th-other', 'ct-d'); const snapU = catalog(), kU = posts.length;
 await commitBtn().click(); await page.waitForSelector('#dialog[open]');
 check(posts.length === kU + 1 && catalog() === snapU && await page.locator('#dialog-title').textContent() === 'テーマの削除' && (await page.locator('#dialog-body').textContent()) === INUSE && (await names()).includes('合成削除丙') && (await names()).includes('合成巻戻し用') && (await status()).includes(INUSE) && await noticeText() === '', '409 themeInUse：全体を巻き戻し（DB不変）、使用中の案内（mockと同じ文言）を示し、削除は下書きから戻る。他の下書きは保持');
 await applyModal(); await deleteDraft('合成削除丙');
 check((await page.locator('#dialog-body').textContent()) === INUSE, '以後、そのテーマは下書きでも削除できない（案内を示す）');
 await applyModal(); await leave();
 lap('使用中の削除（実サーバー）');
}

// ============ 7 件数の上限・幅390・demo・非残存 ============
async function limits(c) {
 const { page, reference, base, context, check, sleep, run, all, dropCustom, addTheme, visit, ready, enter, leave, names, posts, optionText, addDraft, deleteDraft, applyModal, modalError, themeModal, logs, lap, secret, demoBase, fp, changedTables, fits } = c;
 const k0 = posts.length; dropCustom(); for (let i = 1; i <= 40; i++) addTheme('ct-l' + String(i).padStart(2, '0'), '合成上限' + String(i).padStart(2, '0'));
 await ready(); await enter();
 await page.locator('#add-system-theme').click(); await page.waitForSelector('#dialog[open] [name=ThemeName]'); await themeModal('合成上限超過', {}); await page.locator('#modal-submit').click();
 check((await modalError()).includes('40件') && await page.locator('#dialog[open]').count() === 1, 'カスタムテーマが40件のとき、追加は止める（mockにない上限の文言）');
 await page.locator('#cancel').click(); await c.closed();
 await deleteDraft('合成上限01'); await applyModal(); await addDraft('合成上限追加', {});
 check((await names()).includes('合成上限追加') && posts.length === k0, '1件削除すれば追加できる（下書きだけ・POST 0）');
 await page.setViewportSize({ width: 390, height: 800 }); await sleep(200);
 await page.locator('#add-system-theme').click(); await page.waitForSelector('#dialog[open] [name=ThemeName]');
 const f = await fits();
 check(f.dlg && f.hs && f.page && f.sub, '幅390：テーマのモーダルが収まり、ページの横はみ出しなし');
 await page.locator('#cancel').click(); await c.closed();
 check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), '幅390：編集モードのテーマ区画（50件）でもページの横はみ出しなし');
 await page.setViewportSize({ width: 1440, height: 900 }); await leave(); dropCustom();
 lap('上限・幅390');

 // ---- demo：製品APIを呼ばない ----
 const demoHits = [];
 reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto('about:blank'); await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption'); await reference.waitForTimeout(500);
 const st = async (m, u, d) => (await (m === 'GET' ? context.request.get(demoBase + u) : context.request.post(demoBase + u, { data: d }))).status();
 check(demoHits.length === 0 && [404, 405].includes(await st('GET', '/api/ui/themes/editor')) && [404, 405].includes(await st('POST', '/api/ui/themes', {})), 'demoにはテーマのAPI（編集用取得・保存）が存在せず、画面も呼ばない');
 lap('demo');

 // ---- 端末保存・秘密・送信先 ----
 const ops = posts.map(b => JSON.parse(b).operationId);
 const leak = await page.evaluate(([ids, words]) => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + '\n' + window.name; return { dom: ids.some(i => dom.includes(i)), rest: ids.some(i => rest.includes(i)) || words.some(w => rest.includes(w) || dom.includes(w)), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: Object.keys(sessionStorage).filter(k => k !== 'sem-event-tabs-v1') }; }, [ops, [secret]]);
 check(ops.length > 0 && !leak.dom && !leak.rest && leak.ls === 0 && leak.ss.length === 0, '操作IDと取消した下書きの値は、DOM・URL・端末保存・window.nameに残らず、localStorageを使わない');
 check(logs.every(l => !ops.some(o => l.includes(o)) && !/operationId|expectedVersion|合成下書き秘密語/.test(l)), '操作ID・入力値・送信内容をconsoleへ出さない');
 const urlsSeen = (await page.evaluate(() => performance.getEntriesByType('resource').map(e => e.name))).join('\n');
 check(!urlsSeen.includes(secret) && !urlsSeen.includes(encodeURIComponent(secret)) && !ops.some(o => urlsSeen.includes(o)), '通信先のURLへ入力値・操作IDを出さない（POST本文だけ）');
 check(posts.every(b => Object.keys(JSON.parse(b)).join() === 'operationId,upserts,deleted,site' && UUID.test(JSON.parse(b).operationId)), '送信本文は固定の項目だけ');
 lap('非残存');
}

const SECTIONS = [['入口・骨格・読込・権限', skeleton], ['下書き・プレビュー', drafts], ['固定mockとの一致', mockMatch], ['保存', saving], ['個人設定の優先', personal], ['エラー・競合・結果不明', failures], ['上限・幅390・demo・非残存', limits]];

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(テーマ設定) モーダル=' + await pick('#dialog[open] #dialog-body') + ' / エラー=' + await pick('#dialog[open] #modal-error') + ' / 編集バー=' + await pick('.edit-bar') + ' / 状態=' + await pick('#edit-status') + ' / テーマ通知=' + await pick('#admin-themes-notice') + ' / テーマ失敗=' + await pick('#admin-themes-error'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
