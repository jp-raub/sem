'use strict';
// サービス管理（#/admin/users）のサービス設定UI（編集モード）の実ブラウザー検査。SEM_FOCUSED_SERVICE_SETTINGS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。検査専用の状態操作は、合成DBへ node:sqlite だけで行う。
// この検査は後続PR（サイト設定・テーマ）が同じscriptへ積み上がる。共通の準備（記録・ルート・合成データ・補助関数）は body() に置き、
// 画面ごとの検査は SECTIONS へ「セクション関数」として足す（セクションは自分の合成データを用意し、DB・画面を次のセクションへ引き継がない）。
// 現在のセクション：全体管理者の権限の変更（WP22 PR②。POST /api/ui/admin/users/roles）、サイト設定（WP22 PR④。GET /api/ui/site-settings/editor・POST /api/ui/site-settings・GET /api/ui/site）。テーマのセクションは後続PRで足す。
// 確認できること／できないことは docs/ui/ADMIN-USERS-CONNECTION.ja.md の「WP22 PR②」「WP22 PR④」に記す。
const crypto = require('node:crypto');
const ME = 'synthetic-user';
const ROLES = /\/api\/ui\/admin\/users\/roles$/;

async function body(args) {
 const { page, context, reference, base, check: report, database, errors, readLimits, demoBase, appearanceReady } = args;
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
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);

 // ---- 記録（読取の時刻・書込み・送信本文・画面のログ） ----
 const logs = [], gets = [], writes = [], bodies = [], served = [];
 page.on('console', m => logs.push(m.text()));
 context.on('request', r => {
  const u = new URL(r.url()); if (u.origin !== base) return;
  if (r.method() === 'GET' && u.pathname.startsWith('/api/ui/')) gets.push(Date.now());
  if (!['GET', 'HEAD', 'OPTIONS'].includes(r.method())) { writes.push({ method: r.method(), path: u.pathname, search: u.search }); if (ROLES.test(u.pathname)) bodies.push(r.postData()); }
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
 const readBudget = async (n = 20) => { for (;;) { const now = Date.now(), recent = gets.filter(t => now - t < 61000); if (recent.length + n <= 150) return; await sleep(Math.max(500, 61000 - (now - Math.min(...recent)) + 200)); } };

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
 const draftOf = id => page.evaluate(i => [...document.querySelectorAll('[data-account-row]')].find(r => r.dataset.accountRow === i)?.querySelector('[data-role-draft]')?.dataset.roleDraft ?? null, id);
 const dirtyText = () => page.locator('#dirty-label').textContent();
 const statusText = () => page.locator('#edit-status').textContent();
 const closed = () => page.waitForFunction(() => !document.querySelector('#dialog').open && document.querySelector('#dialog-body').children.length === 0);
 const visit = async () => { await readBudget(20); await page.goto(base + '/#/admin/users'); await page.reload(); await page.waitForSelector('#admin-users tbody tr'); await page.waitForSelector('#begin-site'); };
 const enter = async () => { await page.locator('#begin-site').click(); await page.waitForSelector('.edit-bar'); await page.waitForFunction(() => document.querySelector('#add-part-definition')); };
 const openRow = async id => { await page.locator(`[data-account-id="${id}"]`).click(); await page.waitForSelector('#dialog[open] input[name=IsAdmin]'); };
 const apply = async () => { await page.locator('#modal-submit').click(); await closed(); };
 const draft = async (id, want) => { await openRow(id); const box = page.locator('#dialog-body input[name=IsAdmin]'); if (want) await box.check(); else await box.uncheck(); await apply(); };
 const escape = async () => { await page.keyboard.press('Escape'); await closed(); };
 const waitStatus = fragment => page.waitForFunction(f => { const t = document.querySelector('#edit-status')?.textContent || ''; return t.includes(f) && !document.querySelector('#dirty-label').textContent.includes('保存しています'); }, fragment);
 const sent = i => JSON.parse(bodies[i]);
 const relogin = async () => { tokenText = null; await page.locator('input[name=email]').fill('synthetic@example.invalid'); await page.locator('#login-form button.primary').click(); await page.waitForSelector('#signed-in-person'); };
 const fits = () => page.evaluate(() => { const d = document.querySelector('#dialog'), r = d.getBoundingClientRect(), s = document.querySelector('#modal-submit').getBoundingClientRect(); return { dlg: r.left >= 0 && r.right <= innerWidth + 1, hs: d.scrollWidth <= d.clientWidth + 1, page: document.documentElement.scrollWidth <= innerWidth + 1, sub: s.right <= innerWidth + 1 && s.width > 0 }; });
 const ctx = { appearanceReady, page, context, reference, base, check, errors, readLimits, demoBase, sql, run, one, all, sleep, asAdmin, asNormal, logs, gets, writes, bodies, served, plan, budget, readBudget, users, admin, roleAudits, tagsOf, draftOf, dirtyText, statusText, closed, visit, enter, openRow, apply, draft, escape, waitStatus, sent, relogin, fits, lap, setToken: v => { tokenText = v; } };

 const only = process.env.SEM_SERVICE_SETTINGS_ONLY; // 手元の切り分け用（CIでは未設定＝全節）。節の名前に含まれる語で絞る
 for (const [name, section] of SECTIONS) { if (only && !name.includes(only)) continue; console.log(' ' + name); await section(ctx); }

 // ---- 共通：端末保存・秘密・外部通信（全セクションの後） ----
 check(readLimits.length === 0, '読取・書込みの流量制限（429）は意図した注入以外で出ていない');
 check(errors.length === 0 && (await page.evaluate(() => window.__csp.length)) === 0, 'ページ例外・CSP違反なし');
 console.log('  （権限POSTの送信 ' + bodies.length + '（うち実サーバー ' + served.length + '）・読取GET ' + gets.length + '・合成データだけ）');
}

// ============ セクション：全体管理者の権限の変更（WP22 PR②） ============
async function rolesSection(c) {
 const { page, reference, check, readLimits, sleep, run, one, all, asAdmin, asNormal, logs, writes, bodies, plan, budget, readBudget, users, admin, roleAudits, tagsOf, draftOf, dirtyText, statusText, closed, visit, enter, openRow, apply, draft, escape, waitStatus, sent, relogin, fits, lap, demoBase } = c;
 const ME_NAME = one('SELECT DisplayName FROM AspNetUsers WHERE Id = ?', ME).DisplayName;
 const canon = changes => JSON.stringify(changes.map(x => [x.userId, x.expectedIsAdmin, x.isAdmin]).sort());
 const commitBtn = () => page.locator('#commit-edit');
 const toastless = async () => !(await page.locator('#admin-users-notice').count()) || !(await page.locator('#admin-users-notice').textContent()).includes('保存しました');

 // ---- 1 入口：閲覧（編集モード外）では権限チェックは無効で、理由・削除の案内を出す ----
 await visit();
 const h2 = await page.locator('#app > section h2').allTextContents();
 check(h2.includes('ユーザーアカウント') && h2.includes('演奏パートのプリセット') && h2.includes('招待リンク一覧'), 'サービス管理の区画（ユーザーアカウント・プリセット・招待）が出る');
 const scope = await page.locator('#unconnected-scope').textContent();
 if (process.env.SEM_SERVICE_SETTINGS_VERBOSE === '1') console.log('  案内文: ' + scope);
 check(scope.includes('全体管理者の権限の変更') && scope.includes('演奏パートのプリセットとプロフィールの追加設問の管理は接続済み') && scope.includes('アカウントの削除は提供しません') && scope.includes('まだ接続していません'), '案内文：権限の変更は接続済み・アカウントの削除は提供しない・その他は未接続');
 check(await page.locator('#begin-site').isEnabled() && await page.locator('.edit-bar').count() === 0, '全体管理者には「サービス設定を編集」の入口が出る（編集前はバーなし）');
 await page.locator('[data-account-id="ss-a"]').click(); await page.waitForSelector('#dialog[open] input[name=IsAdmin]');
 check(await page.locator('#dialog-body input[name=IsAdmin]').isDisabled() && (await page.locator('#admin-users-role-reason').textContent()).includes('編集モード') && (await page.locator('#admin-users-role-note').textContent()).includes('アカウントの削除は提供しません') && await page.locator('#modal-submit').textContent() === '閉じる', '編集モード外：権限チェックは無効で、編集モードで下書きにする旨とアカウント削除は提供しない旨を示す');
 const pageText = await page.locator('body').textContent();
 check(!/（模擬）|（デモ）|\(デモ\)/.test(pageText) && !/削除する|アカウントを削除/.test(await page.locator('#dialog-body').textContent()), '「（模擬）」「（デモ）」の注記・削除の入口を出さない');
 await escape();
 lap('入口');

 // ---- 2 非管理者には入口がない（権限が現在のDBで外れた場合も） ----
 asNormal(); await readBudget(20); await page.reload(); await page.waitForSelector('#app h1');
 check(await page.locator('#app h1').textContent() === 'サービス管理を表示できません' && await page.locator('#begin-site,.edit-bar,.account-table,[data-account-id],#commit-edit').count() === 0 && await page.locator('#header-drawer a[href="#/admin/users"]').count() === 0 && bodies.length === 0, '一般利用者には権限の入口（編集・表・サービス管理のメニュー）がなく、権限のPOSTも出ない');
 asAdmin();

 // ---- 3 編集モード：チェックの有効／無効と理由。下書きに反映（POST 0・DB不変）。取消で戻る ----
 await visit();
 const snap0 = users(), n0 = bodies.length;
 await enter();
 check(await page.locator('#admin-users .account-name').evaluateAll(bs => bs.length > 0 && bs.every(b => !b.disabled)) && await page.locator('#admin-users button:not(.account-name),.invitation-admin-ledger button').evaluateAll(bs => bs.every(b => b.disabled)) && await commitBtn().isDisabled() && await dirtyText() === '変更はありません', '編集モード：表示名は権限モーダルの入口として有効、復旧・ページ送り・招待台帳は無効、保存は無効');
 await openRow('ss-a');
 check(await page.locator('#dialog-body input[name=IsAdmin]').isEnabled() && await page.locator('#modal-submit').textContent() === '権限を下書きに反映' && await page.locator('#account-start-recovery').isDisabled() && await page.locator('#admin-profile-page').isDisabled() && (await page.locator('#admin-users-recovery-reason').textContent()).includes('編集モードの間は復旧の操作を使えません') && await page.locator('#admin-users-role-reason').count() === 0, '付与できる利用者：チェックは有効・「権限を下書きに反映」。復旧とプロフィールページは編集モードの間は無効で理由を示す');
 await page.locator('#dialog-body input[name=IsAdmin]').check(); await apply();
 check(await draftOf('ss-a') === 'grant' && (await tagsOf('ss-a')).includes('全体管理者') && (await tagsOf('ss-a')).includes('権限付与（下書き）') && (await dirtyText()).includes('権限に未保存の変更があります') && await commitBtn().isEnabled(), '下書き：表のタグに「権限付与（下書き）」と全体管理者を示し、未保存・保存可を示す');
 check(bodies.length === n0 && users() === snap0, '下書きに反映してもPOST 0・DB不変');
 await openRow('ss-a'); check(await page.locator('#dialog-body input[name=IsAdmin]').isChecked(), '下書きは再度開いても保持される');
 await page.locator('#dialog-body input[name=IsAdmin]').uncheck(); await apply();
 check(await draftOf('ss-a') === null && !(await tagsOf('ss-a')).includes('全体管理者') && await dirtyText() === '変更はありません' && await commitBtn().isDisabled(), '同じ値へ戻すと下書きから外れる（変更なし・保存は無効）');
 await draft('ss-c', false);
 check(await draftOf('ss-c') === 'revoke' && !(await tagsOf('ss-c')).includes('全体管理者') &&(await tagsOf('ss-c')).includes('権限解除（下書き）'), '付与済みの利用者の解除も下書き（「権限解除（下書き）」）');
 // 無効の条件と理由（特権・停止中・メール未確認・復旧中）。解除不可・付与資格なし。
 for (const [id, fragment] of [['ss-priv', '全体管理権限の解除・付与ができません'], ['ss-off', '停止中'], ['ss-unc', 'メールアドレスが未確認'], ['ss-rec', '復旧が進行中']]) {
  await openRow(id);
  check(await page.locator('#dialog-body input[name=IsAdmin]').isDisabled() && (await page.locator('#admin-users-role-reason').textContent()).includes(fragment) && await page.locator('#modal-submit').textContent() === '閉じる' && await page.locator('#cancel').isHidden() && await page.locator('#account-start-recovery').isDisabled(), `${NAMES_OF(id)}：チェックは無効で理由「${fragment}」を示す（復旧の入口も無効）`);
  const before = await tagsOf(id); await page.locator('#modal-submit').click(); await closed();
  check(await draftOf(id) === null && (await tagsOf(id)) === before, `${NAMES_OF(id)}：閉じても下書きは増えない`);
 }
 check((await page.locator('[data-account-row="ss-priv"] .role-tags').textContent()).includes('特権アカウント'), '特権アカウントのタグは変わらない');
 // 取消：下書きを捨てる（POST 0・DB不変）
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 check(await page.locator('.edit-bar').count() === 0 && await draftOf('ss-c') === null && (await tagsOf('ss-c')).includes('全体管理者') && bodies.length === n0 && users() === snap0, '取消で下書きを捨て、表は保存済みへ戻る（POST 0・DB不変）');
 lap('下書き・無効条件・取消');

 // ---- 4 自己降格は追加の確認を出す ----
 await enter(); await openRow(ME);
 check(await page.locator('#dialog-body input[name=IsAdmin]').isEnabled() && await page.locator('#dialog-body input[name=IsAdmin]').isChecked(), '自分自身の行：全体管理者のチェックは有効（自己降格は許す）');
 await page.locator('#dialog-body input[name=IsAdmin]').uncheck(); await page.locator('#modal-submit').click();
 check((await page.locator('#dialog-title').textContent()).includes('追加確認') && await page.locator('#dialog-body [name=SelfConfirm]').count() === 1 && await draftOf(ME) === null && (await page.locator('#dialog-body').textContent()).includes('使えなくなり'), '自己降格：追加確認を出し、確認前は下書きに入れない');
 await page.locator('#modal-submit').click(); // 確認チェックなし
 check((await page.locator('#dialog-title').textContent()).includes('追加確認') && await draftOf(ME) === null, '確認のチェックなしでは先へ進めない');
 await page.locator('#cancel').click(); await closed();
 check(await draftOf(ME) === null && (await tagsOf(ME)).includes('全体管理者') && await dirtyText() === '変更はありません', '追加確認をキャンセルすると下書きは増えない');
 await openRow(ME); await page.locator('#dialog-body input[name=IsAdmin]').uncheck(); await page.locator('#modal-submit').click();
 await page.locator('#dialog-body [name=SelfConfirm]').check(); await apply();
 check(await draftOf(ME) === 'revoke' && bodies.length === n0, '確認すると自己降格が下書きになる（POST 0）');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 check(bodies.length === n0 && users() === snap0, '取消でPOST 0・DB不変');
 lap('自己降格の確認');

 // ---- 5 保存：変更した行だけを1回送る（二重クリック）。応答を失っても同じoperationIdで再送し、二重に保存しない ----
 await budget(2); await visit();
 const rowsBefore = Object.fromEntries(all('SELECT Id, IsAdmin, ConcurrencyStamp, SecurityStamp FROM AspNetUsers').map(r => [r.Id, r]));
 const auditsBefore = roleAudits().length;
 await enter(); await draft('ss-a', true); await draft('ss-b', true); await draft('ss-c', false);
 check((await dirtyText()).includes('権限') && bodies.length === n0, '3件を下書き（付与2・解除1）。まだ送らない');
 plan.push('passThenAbort'); const n1 = bodies.length;
 await commitBtn().dblclick();
 await page.waitForFunction(() => document.querySelector('#commit-edit').textContent === '保存結果を確認する');
 check(bodies.length === n1 + 1, '二重クリックでも要求は1回');
 const first = sent(n1);
 check(Object.keys(first).sort().join() === 'changes,operationId' && /^[0-9a-f-]{36}$/.test(first.operationId) && first.changes.every(x => Object.keys(x).sort().join() === 'expectedIsAdmin,isAdmin,userId') && canon(first.changes) === canon([{ userId: 'ss-a', expectedIsAdmin: false, isAdmin: true }, { userId: 'ss-b', expectedIsAdmin: false, isAdmin: true }, { userId: 'ss-c', expectedIsAdmin: true, isAdmin: false }]), '送信内容：operationIdと、変更した3行だけ（userId・expectedIsAdmin＝読み込み時の値・isAdmin）');
 check(admin('ss-a') === 1 && admin('ss-b') === 1 && admin('ss-c') === 0, '（前提）サーバーは保存済みだが、応答は届かなかった');
 check((await statusText()).includes('保存できたかどうかを確認できませんでした') && !(await statusText()).includes('保存しました') && await toastless() && await page.locator('.edit-bar').count() === 1 && await page.locator('#admin-users .account-name').evaluateAll(bs => bs.every(b => b.disabled)) && await page.locator('#cancel-edit').isEnabled(), '結果不明：成功と表示せず、下書きを保ち、確認が済むまで編集を止める（取消は可）');
 await budget(1); await commitBtn().click();
 await page.waitForSelector('#begin-site'); await page.waitForSelector('#admin-users-notice');
 check(bodies.length === n1 + 2 && bodies[n1 + 1] === bodies[n1], '再送は同じoperationId・同じ本文');
 check((await page.locator('#admin-users-notice').textContent()).includes('3件') && (await tagsOf('ss-a')).includes('全体管理者') && (await tagsOf('ss-b')).includes('全体管理者') && !(await tagsOf('ss-c')).includes('全体管理者') && await page.locator('.edit-bar').count() === 0, '保存後は編集モードを終え、読み直した最新の表を示す');
 const rowsAfter = Object.fromEntries(all('SELECT Id, IsAdmin, ConcurrencyStamp, SecurityStamp FROM AspNetUsers').map(r => [r.Id, r]));
 const changed = Object.keys(rowsAfter).filter(id => rowsAfter[id].ConcurrencyStamp !== rowsBefore[id].ConcurrencyStamp).sort();
 check(JSON.stringify(changed) === '["ss-a","ss-b","ss-c"]' && Object.keys(rowsAfter).every(id => rowsAfter[id].SecurityStamp === rowsBefore[id].SecurityStamp) && rowsAfter['ss-a'].IsAdmin === 1 && rowsAfter['ss-b'].IsAdmin === 1 && rowsAfter['ss-c'].IsAdmin === 0, 'DB：IsAdminとConcurrencyStampは対象の3行だけ変わり、SecurityStampは変わらない');
 const audits = roleAudits().slice(auditsBefore);
 check(audits.length === 3 && audits.filter(a => a.Action === 'AdminRoleGranted').map(a => a.EntityId).sort().join() === 'ss-a,ss-b' && audits.filter(a => a.Action === 'AdminRoleRevoked').map(a => a.EntityId).join() === 'ss-c' && audits.every(a => a.ActorId === ME) && !JSON.stringify(audits).includes('合成権限'), '監査：種類（付与／解除）と対象・操作者のIDだけ。再送で二重に増えず、名前を含まない');
 lap('保存・二重クリック・結果不明の再送');

 // ---- 6 各エラー注入（サーバーへ届かない応答）。下書きを保ち、成功と表示せず、DB不変 ----
 await visit(); await enter(); await draft('ss-d', true);
 const snapE = users(), nE = bodies.length;
 const failCase = async (label, act, fragment) => {
  plan.push(act); const k = bodies.length; await commitBtn().click(); await waitStatus(fragment);
  check(bodies.length === k + 1 && (await dirtyText()).includes('権限') && await commitBtn().isEnabled() && await commitBtn().textContent() === '変更を保存' && users() === snapE && await toastless() && await page.locator('.edit-bar').count() === 1 && await draftOf('ss-d') === 'grant', `${label}：固定文言を示し、下書きを保ち、成功と表示せず、DB不変`);
 };
 await failCase('400（changes）', { status: 400, body: { error: 'x', code: 'changes' } }, '入力内容を確認してください');
 await failCase('403', { status: 403, body: { error: 'x' } }, '全体管理者の権限が必要です');
 await failCase('429', { status: 429, body: { error: 'x' } }, '操作が多すぎます');
 { const i = readLimits.lastIndexOf('/api/ui/admin/users/roles'); if (i >= 0) readLimits.splice(i, 1); } // 注入した429はサーバーの制限ではない
 await failCase('409（operationId）', { status: 409, body: { error: 'x', code: 'operationId' } }, '別の内容で使用済み');
 // 結果不明：500・通信失敗・形式違いの200（形・値・非JSON）。確認が済むまで同じoperationId・同じ本文で再送する。
 const unknownCase = async (label, act) => {
  plan.push(act); const k = bodies.length; await commitBtn().click(); await waitStatus('保存できたかどうか');
  check(bodies.length === k + 1 && await commitBtn().textContent() === '保存結果を確認する' && (await dirtyText()).includes('保存結果を確認できていません') && users() === snapE && await toastless() && await page.locator('.edit-bar').count() === 1, `${label}：結果不明として扱い、成功と表示せず、DB不変`);
  return bodies[k];
 };
 const u1 = await unknownCase('500', { status: 500, body: { error: 'x' } });
 const u2 = await unknownCase('通信失敗', 'abort');
 const u3 = await unknownCase('形式違いの200（利用者なし）', { status: 200, body: { users: [] } });
 const u4 = await unknownCase('形式違いの200（値が違う）', { status: 200, body: { users: [{ id: 'ss-d', isAdmin: false }] } });
 const u5 = await unknownCase('形式違いの200（項目が多い）', { status: 200, body: { users: [{ id: 'ss-d', isAdmin: true, extra: 1 }] } });
 const u6 = await unknownCase('JSONでない200', { status: 200, body: 'ok' });
 check([u2, u3, u4, u5, u6].every(b => b === u1), '結果不明の再送は毎回同じoperationId・同じ本文');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 check(users() === snapE && (await page.locator('#admin-presets-notice').textContent()).includes('結果は確認できていません') && await draftOf('ss-d') === null, '結果不明のまま取消すと、結果を確認できていない旨を示し、下書きを捨てる');
 // 401（最後）：再ログインを案内する。保存済みとは表示しない。
 await enter(); await draft('ss-d', true); plan.push({ status: 401, body: { error: 'x' } }); await commitBtn().click();
 await page.waitForSelector('#login-form');
 check(await page.locator('#auth-status').textContent().then(t => t.includes('セッションが終了しました')) && users() === snapE && await page.locator('.edit-bar').count() === 0, '401：再ログインを案内し、保存済みとは表示しない（下書きは残さない）');
 await relogin();
 lap('エラー注入');

 // ---- 7 実サーバーの409：roleChanged（他者が保存直前に変更）→最新を読み込む→結果不明の再送 ----
 await budget(2); await visit(); await enter(); await draft('ss-e', true); await draft('ss-f', true);
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', 'ss-e'); // 他の管理者が先に付与した
 const snapR = users(); const k7 = bodies.length;
 await commitBtn().click(); await waitStatus('他の操作で更新されています');
 check(bodies.length === k7 + 1 && (await statusText()).includes('最新を読み込む') && await page.locator('#role-reload').isEnabled() && await draftOf('ss-f') === 'grant' && (await dirtyText()).includes('権限') && users() === snapR && admin('ss-f') === 0 && await toastless(), '409 roleChanged：下書きを保ち「最新を読み込む」を示し、一括で巻き戻る（ss-fも保存されない）');
 await page.locator('#role-reload').click(); await waitStatus('最新のアカウントを読み込み');
 check(await page.locator('#role-reload').count() === 0 && await draftOf('ss-e') === null && (await tagsOf('ss-e')).includes('全体管理者') && await draftOf('ss-f') === 'grant' && (await dirtyText()).includes('権限') && users() === snapR, '最新を読み込む：すでに反映された項目は下書きから外れ、残りの下書きが保たれる');
 plan.push('abort'); const k7b = bodies.length; await commitBtn().click(); await waitStatus('保存できたかどうか');
 await budget(1); await commitBtn().click(); await page.waitForSelector('#begin-site');
 check(bodies.length === k7b + 2 && bodies[k7b + 1] === bodies[k7b] && JSON.parse(bodies[k7b]).changes.length === 1 && JSON.parse(bodies[k7b]).changes[0].userId === 'ss-f' && admin('ss-f') === 1, '通信失敗のあとの再送は同じoperationIdで届き、残りの1件だけが保存される');
 // privileged：読み込み後に特権になった対象
 await budget(1); await visit(); await enter(); await draft('ss-g', true);
 run('UPDATE AspNetUsers SET Bootstrap = 1 WHERE Id = ?', 'ss-g'); const snapP = users();
 await commitBtn().click(); await waitStatus('特権アカウントの権限は変更できません');
 check(users() === snapP && admin('ss-g') === 0 && await draftOf('ss-g') === 'grant' && await page.locator('#role-reload').isEnabled(), '409 privileged：固定文言を示し、下書きを保ち、DB不変');
 await page.locator('#role-reload').click(); await waitStatus('最新のアカウントを読み込み');
 check(await draftOf('ss-g') === null && (await statusText()).includes('下書きから外しました') && await dirtyText() === '変更はありません', '最新を読み込むと、特権になった対象の下書きは外れる');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 // notEligible：読み込み後にメール未確認になった対象
 await budget(1); await visit(); await enter(); await draft('ss-h', true);
 run('UPDATE AspNetUsers SET EmailConfirmed = 0 WHERE Id = ?', 'ss-h'); const snapN = users();
 await commitBtn().click(); await waitStatus('有効でメール確認済み');
 check(users() === snapN && admin('ss-h') === 0 && await draftOf('ss-h') === 'grant' && (await dirtyText()).includes('権限'), '409 notEligible：固定文言を示し、下書きを保ち、DB不変');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 // lastAdmin：自分以外に使える全体管理者がいない状態での自己降格
 const adminState = all('SELECT Id, IsAdmin FROM AspNetUsers');
 await budget(1); await visit(); await enter(); await openRow(ME); await page.locator('#dialog-body input[name=IsAdmin]').uncheck(); await page.locator('#modal-submit').click(); await page.locator('#dialog-body [name=SelfConfirm]').check(); await apply();
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id <> ?', ME); const snapL = users();
 await commitBtn().click(); await waitStatus('使える全体管理者がいなくなる');
 check(users() === snapL && admin(ME) === 1 && await draftOf(ME) === 'revoke' && await page.locator('#role-reload').count() === 0, '409 lastAdmin：固定文言を示し、自分の降格は保存されず、下書きを保つ');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 for (const r of adminState) run('UPDATE AspNetUsers SET IsAdmin = ? WHERE Id = ?', r.IsAdmin, r.Id);
 lap('実サーバーの409');

 // ---- 8 自己降格の保存が成功したら、読み直して権限なしの表示へ ----
 await budget(1); await visit(); await enter(); await openRow(ME); await page.locator('#dialog-body input[name=IsAdmin]').uncheck(); await page.locator('#modal-submit').click(); await page.locator('#dialog-body [name=SelfConfirm]').check(); await apply();
 const k8 = bodies.length, a8 = roleAudits().length;
 await commitBtn().click(); await page.waitForFunction(() => document.querySelector('#app h1')?.textContent === 'サービス管理を表示できません');
 check(bodies.length === k8 + 1 && admin(ME) === 0 && await page.locator('.edit-bar,#begin-site,.account-table').count() === 0 && roleAudits().slice(a8).map(a => a.Action + ':' + a.EntityId).join() === 'AdminRoleRevoked:' + ME, '自己降格の保存が成功すると、読み直して権限なしの表示になる（編集の入口は消え、監査は解除1件）');
 asAdmin(); await readBudget(20); await page.reload(); await page.waitForSelector('#begin-site');
 lap('自己降格の保存');

 // ---- 9 端末保存・秘密・送信先 ----
 const ops = bodies.map(b => JSON.parse(b).operationId);
 const leak = await page.evaluate(ids => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + '\n' + window.name + '\n' + document.title; return { dom: ids.some(i => dom.includes(i)), rest: ids.some(i => rest.includes(i)), ls: Object.keys(localStorage).filter(k => k !== 'sem.passkey-hint').length, ss: Object.keys(sessionStorage).filter(k => k !== 'sem-event-tabs-v1') }; }, ops);
 check(ops.length > 0 && !leak.dom && !leak.rest && leak.ls === 0 && leak.ss.length === 0, '操作IDはDOM・URL・端末保存・window.nameに残らず、localStorageを使わない');
 check(logs.every(l => !ops.some(o => l.includes(o)) && !/@example\.invalid|operationId|expectedIsAdmin/.test(l)), '操作ID・メール・送信内容をconsoleへ出さない');
 check(!/@example\.invalid/.test(await page.content()), '画面にメールアドレスを出さない');
 check(writes.filter(w => !w.path.startsWith('/api/auth/')).every(w => w.method === 'POST' && w.path === '/api/ui/admin/users/roles' && w.search === ''), '画面が出した書込みは、権限の保存（POST /api/ui/admin/users/roles・クエリなし）だけ（アカウント削除・特権の移譲などの経路はない）');
 lap('非残存・送信先');

 // ---- 10 幅390／1440（編集モード・モーダル・自己降格の確認）。横にはみ出さない ----
 await readBudget(20); await visit(); await enter(); await draft('ss-d', true);
 for (const w of [390, 1440]) {
  await page.setViewportSize({ width: w, height: 800 }); await sleep(200);
  await openRow('ss-d'); let f = await fits();
  check(f.dlg && f.hs && f.page && f.sub, `幅${w}px：権限モーダルは画面に収まり、横にはみ出さない`);
  await escape();
  await openRow(ME); await page.locator('#dialog-body input[name=IsAdmin]').uncheck(); await page.locator('#modal-submit').click(); f = await fits();
  check(f.dlg && f.hs && f.page && f.sub, `幅${w}px：自己降格の追加確認も画面に収まる`);
  await page.locator('#cancel').click(); await closed();
  check((await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1)), `幅${w}px：編集モードの表と編集バーが横にはみ出さない`);
 }
 await page.setViewportSize({ width: 1440, height: 900 });
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 lap('幅');

 // ---- 11 demo：製品APIを呼ばず、製品の画面も読み込まない ----
 const demoHits = [];
 reference.on('request', r => { const u = new URL(r.url()); if (u.pathname.startsWith('/api/')) demoHits.push(u.pathname); });
 await reference.goto(demoBase + '/#/'); await reference.waitForSelector('[data-demo=u1],.compact-caption');
 await reference.waitForTimeout(800);
 check(demoHits.length === 0 && await reference.evaluate(() => typeof window.SemAdminUsers === 'undefined'), 'demo配置は製品API（権限の変更を含む）を呼ばず、製品のサービス管理UIも読み込まない');
 lap('demo');
}

// ============ セクション：ユーザー一覧ページの権限編集（T29 PR-5。#/admin/accounts） ============
async function accountsRolesSection(c) {
 const { page, check, sleep, one, all, run, asAdmin, asNormal, bodies, readBudget, users, admin, closed } = c;
 asAdmin(); run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', 'ss-a'); run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', 'ss-c'); // 前の節の結果に左右されないよう、この節の前提を置く
 const visitAccounts = async () => { await readBudget(20); await page.goto(base0() + '/#/admin/accounts'); await page.reload(); await page.waitForSelector('#admin-accounts-slot tbody tr'); await page.waitForSelector('#acct-roles-edit'); };
 const base0 = () => new URL(page.url()).origin;
 const box = id => page.locator(`[data-acct-role="${id}"]`);
 const rowTags = id => page.locator(`[data-account-row="${id}"] .role-tags`).textContent();
 const waitSaved = () => page.waitForFunction(() => document.querySelector('#admin-users-notice')?.textContent.includes('全体管理者の権限を保存しました') && !document.querySelector('[data-acct-role]'));
 const n0 = bodies.length, snap0 = users();
 await visitAccounts();
 check(await page.locator('[data-acct-role]').count() === 0, '編集モードに入る前は権限のチェックが出ない');
 await page.click('#acct-roles-edit'); await page.waitForSelector('#acct-roles-save');
 check(await page.locator('#acct-roles-save').isDisabled() && await page.locator('#admin-users-next, #admin-users-prev').evaluateAll(bs => bs.every(b => b.disabled)), '編集中は変更がなければ保存できず、ページ送りは止まる');
 for (const [id, fragment] of [['ss-priv', '全体管理権限の解除・付与ができません'], ['ss-off', '停止中'], ['ss-unc', 'メールアドレスが未確認'], ['ss-rec', '復旧が進行中']]) {
  check(await box(id).isDisabled() && (await page.locator(`[data-account-row="${id}"]`).textContent()).includes(fragment), `${id}：権限を変更できず、理由を示す`);
 }
 check(await box('ss-a').isEnabled() && await box('ss-c').isEnabled(), '付与できる行と、解除できる行はチェックが有効');
 await box('ss-a').check(); await box('ss-c').uncheck();
 { const parts = [(await page.locator('#acct-roles-state').textContent()).includes('権限の下書き 2件'), (await rowTags('ss-a')).includes('権限付与（下書き）'), (await rowTags('ss-c')).includes('権限解除（下書き）'), bodies.length === n0, users() === snap0]; check(parts.every(Boolean), '下書きにしても、保存するまでPOSTせずDBも変わらない' + (parts.every(Boolean) ? '' : ' ' + JSON.stringify(parts))); }
 await box('ss-a').uncheck();
 check((await page.locator('#acct-roles-state').textContent()).includes('権限の下書き 1件') && !(await rowTags('ss-a')).includes('下書き'), '同じ値へ戻すと下書きから外れる');
 await page.click('#acct-roles-cancel'); await page.waitForSelector('#acct-roles-edit');
 check(await page.locator('[data-acct-role]').count() === 0 && (await rowTags('ss-c')).includes('全体管理者') && !(await rowTags('ss-c')).includes('下書き') && bodies.length === n0 && users() === snap0, '取消で下書きを捨て、表は保存済みへ戻る（POST 0・DB不変）');
 // 自己降格は追加の確認がないと送らない
 await page.click('#acct-roles-edit'); await page.waitForSelector('#acct-roles-save');
 await box(ME).uncheck();
 check(await page.locator('#acct-self-confirm').count() === 1, '自分自身の解除を下書きにすると、追加の確認が出る');
 await page.click('#acct-roles-save');
 check(await page.locator('#acct-roles-message').textContent().then(t => t.includes('確認のチェックが必要')) && bodies.length === n0 && admin(ME) === 1, '確認なしでは送らず、権限も変わらない');
 await page.click('#acct-roles-cancel'); await page.waitForSelector('#acct-roles-edit');
 // 保存（付与→解除で元へ戻す）。変更した行だけを1回で送る
 for (const want of [true, false]) {
  await page.click('#acct-roles-edit'); await page.waitForSelector('#acct-roles-save');
  await box('ss-a')[want ? 'check' : 'uncheck']();
  await page.click('#acct-roles-save'); await waitSaved();
  const sent = JSON.parse(bodies[bodies.length - 1]);
  check(bodies.length === n0 + (want ? 1 : 2) && Object.keys(sent).sort().join(',') === 'changes,operationId' && sent.changes.length === 1 && sent.changes[0].userId === 'ss-a' && sent.changes[0].expectedIsAdmin === !want && sent.changes[0].isAdmin === want && admin('ss-a') === (want ? 1 : 0), `権限の保存は変更した行だけの1回の要求で確定する（${want ? '付与' : '解除'}）`);
  check((await rowTags('ss-a')).includes('全体管理者') === want, `保存後の表に反映される（${want ? '付与' : '解除'}）`);
 }
 // 非管理者には入口がない
 asNormal(); await readBudget(20); await page.reload(); await page.waitForSelector('#app h1');
 check(await page.locator('#app h1').textContent() === 'ユーザー一覧を表示できません' && await page.locator('#acct-roles-edit,[data-acct-role],table').count() === 0, '全体管理者でなくなると、権限編集の入口も表も出ない');
 asAdmin();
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
 const tables = all("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name").map(r => r.name);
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
 const done = async () => { await page.waitForSelector('#begin-site'); await page.waitForSelector('#admin-site-settings-notice'); };
 const toastText = () => page.evaluate(() => { const t = document.querySelector('#toast'); return t && getComputedStyle(t).display !== 'none' ? t.textContent : ''; });
 const leave = async () => { await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site'); };
 const noPostSince = n => posts.length === n;
 const dropInjected429 = () => { const i = readLimits.lastIndexOf('/api/ui/site-settings'); if (i >= 0) readLimits.splice(i, 1); };
 const setv = (box, value) => box.evaluate((el, v) => { el.value = v; el.dispatchEvent(new Event('input', { bubbles: true })); }, value); // maxlength を超える値・制御文字も直接入れる（fill は maxlength で切る）
 const secret = '合成下書き秘密語'; // 画面外（URL・console・端末保存）へ出てはいけない下書きの値

 // ---- 1 骨格：見出しの直後・固定mockと同じDOM。閲覧では無効（行なしは保存済みの名前・説明は空） ----
 await visit();
 const skeleton = await page.evaluate(() => {
  const sec = document.querySelector('#admin-site-settings'), labels = [...sec.querySelectorAll('label')].filter(l => !l.closest('#site-retention, #site-digest')); // 保持日数の欄（#site-retention）は固定mockに無い製品側の追加なので骨格の比較から除く
  return { after: document.querySelector('.heading').nextElementSibling === sec, cls: sec.className, h2: sec.querySelector('h2').textContent, tag: sec.tagName, kids: [...sec.children].filter(e => e.id !== 'site-retention' && e.id !== 'site-digest').map(e => e.tagName + '.' + e.className).join('|'),
   labels: labels.map(l => [l.querySelector('.compact-caption').firstChild.textContent, l.querySelector('.field-status').textContent, l.querySelector('.field-status').hidden, !!l.querySelector('.field-help button.help-button'), l.querySelector('input').id, l.querySelector('input').name, l.querySelector('input').required, l.querySelector('input').maxLength, l.querySelector('input').disabled].join('/')),
   p: sec.querySelector('p.tiny').textContent };
 });
 check(skeleton.after && skeleton.tag === 'SECTION' && skeleton.cls === 'panel site-identity' && skeleton.h2 === 'サイトの基本設定' && skeleton.kids === 'H2.|DIV.form-grid|P.tiny muted' && skeleton.labels.join('|') === 'サイト名/必須/true/true/site-name/SiteName/true/60/true|表示説明/任意/true/true/site-subtitle/SiteSubtitle/false/80/true' && skeleton.p === 'サービス設定を編集すると変更できます。', '見出しの直後に「サイトの基本設定」（固定mockと同じ構造：サイト名・表示説明・無効・必須の表示は閲覧では隠す）');
 const initial = await page.evaluate(() => ({ name: document.querySelector('#site-name').value, desc: document.querySelector('#site-subtitle').value }));
 check(initial.name.length > 0 && initial.desc === '' && await sameHeader(initial.name, '') && await page.locator('#admin-site-settings-notice').count() === 0, '閲覧：行なしは保存済みの名前（既存の解決順）と空の説明。ヘッダーも同じ');
 check(!/（模擬）|（デモ）|\(デモ\)|demo/i.test(await page.locator('#admin-site-settings').textContent()), '「（模擬）」「（デモ）」の注記・デモ要素を出さない');
 const initialName = initial.name;
 await page.locator('#admin-site-settings .help-button').first().click();
 check((await page.locator('#site-field-help').textContent()).includes('サイト名です。60文字以内') && await page.locator('#site-field-help').getAttribute('role') === 'tooltip', '閲覧：?ボタンでサイト名の入力説明（60文字以内）を表示する');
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
  return { index: [...document.querySelectorAll('#app > section')].indexOf(sec), shape: [...sec.children].filter(e => e.id !== 'site-retention' && e.id !== 'site-digest').map(e => e.tagName + '.' + e.className).join('|'), p: q('p.tiny').textContent, h2: q('h2').textContent,
   labels: labels.map(l => [...l.children].map(e => e.tagName + '.' + e.className + (e.hidden ? '!' : '') + (e.disabled ? '#' : '') + ':' + (e.matches('.compact-caption') ? e.textContent : '')).join('+')),
   inputs: labels.map(l => { const i = l.querySelector('input'); return [i.id, i.name, i.required, i.maxLength, i.disabled].join('/'); }),
   style: [sec, q('h2'), q('.form-grid'), labels[0], labels[1], labels[0].querySelector('.compact-caption'), labels[0].querySelector('.field-status'), labels[1].querySelector('.field-status'), labels[0].querySelector('.field-help'), labels[0].querySelector('.help-button'), labels[0].querySelector('input'), labels[1].querySelector('input'), q('p.tiny')].map(pick).map((x, i) => i === 0 && x ? x.slice(0, 11) : x) }; // 区画の高さは保持日数の欄（固定mockに無い）を含むため、区画だけ高さを比較から除く
 });
 for (const width of [390, 1440]) {
  await reference.setViewportSize({ width, height: 900 }); await page.setViewportSize({ width, height: 900 });
  await appearanceReady(reference, 'light'); await appearanceReady(page, 'light');
  await reference.mouse.move(0, 0); await page.mouse.move(0, 0); await page.waitForTimeout(450);
  for (const mode of ['閲覧', '編集']) {
   if (mode === '編集') { await reference.locator('#begin-site').click(); await reference.waitForSelector('#site-name:not([disabled])'); await page.locator('#begin-site').click(); await page.waitForSelector('#site-name:not([disabled])'); await page.waitForTimeout(450); }
   for (const p of [reference, page]) await p.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' && a.playState !== 'pending'));
   await reference.evaluate(() => document.querySelectorAll('#app .site-identity .field-help').forEach(h => h.style.removeProperty('display'))); // 固定mockの?ボタンの表示は読込の順序で揺れる（annotateの最終状態＝表示）ため揃える
   const a = await siteStyle(reference), b = await siteStyle(page);
   a.style.forEach((x, i) => { if (JSON.stringify(x) !== JSON.stringify(b.style[i])) console.log('  差分', width, mode, i, JSON.stringify(x), JSON.stringify(b.style[i])); });
   if (JSON.stringify({ ...a, style: 0 }) !== JSON.stringify({ ...b, style: 0 })) console.log('  差分', width, mode, JSON.stringify({ ...a, style: 0 }), JSON.stringify({ ...b, style: 0 }));
   check(JSON.stringify(a) === JSON.stringify(b) && a.style.filter(Boolean).length === 13, `サイトの基本設定(${mode}・${width}px)の骨格・字体・配色・寸法が固定mockと一致`);
   check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `サイトの基本設定(${mode}・${width}px)で横はみ出しなし`);
  }
  await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
  await reference.locator('#cancel-edit').click(); await reference.waitForSelector('#begin-site');
 }
 await page.setViewportSize({ width: 1440, height: 900 });
 check(await sameHeader(initialName, '') && posts.length === 0, '取消で下書きのプレビューは戻り、POSTは出ていない');
 lap('サイト設定：固定mockとの一致');

 // ---- 3 下書きプレビュー：入力のたびにヘッダーが変わる。POST 0・DB不変。取消で確定値へ戻る。必須の表示 ----
 await visit(); const snap3 = svcText(), fp3 = fp();
 await enter();
 check(await nameBox().isEnabled() && await subBox().isEnabled() && await page.locator('#admin-site-settings .field-status').evaluateAll(es => es.every(e => !e.hidden)) && await commitBtn().isDisabled() && await dirty() === '変更はありません' && await page.evaluate(() => document.activeElement.id) === 'site-name', '編集モード：サイト名・説明を入力でき、必須／任意の表示が出て、先頭の入力へフォーカス。保存は無効');
 await nameBox().fill(secret + '名'); await subBox().fill(secret + '説明');
 check(await sameHeader(secret + '名', secret + '説明') && (await dirty()).includes('サイト設定') && await commitBtn().isEnabled(), '入力のたびにヘッダーのブランド（名前・説明）へ下書きプレビュー。保存は有効');
 await nameBox().fill('  '); check(await sameHeader('SESSION ROOM', secret + '説明'), '名前が空白だけの間のプレビューは既定名（保存はできない）');
 await nameBox().fill('合成プレビュー名');
 check(posts.length === 0 && svcText() === snap3 && changedTables(fp3, fp()) === '' && await noticeText() === '', 'プレビューでPOST 0・DB不変・保存済みの表示なし');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 check(await sameHeader(initialName, '') && await nameBox().inputValue() === initialName && await subBox().inputValue() === '' && await nameBox().isDisabled() && posts.length === 0, '取消で確定値へ戻る（ヘッダー・入力欄）。POST 0');
 // ルート移動で戻る
 await enter(); await nameBox().fill('合成移動前の下書き'); await subBox().fill('合成移動前の説明');
 check(await sameHeader('合成移動前の下書き', '合成移動前の説明'), '（前提）ルート移動の前はプレビュー中');
 await page.evaluate(() => { location.hash = '#/'; }); await page.waitForSelector('.board,#app .stats,#app tbody');
 check(await sameHeader(initialName, '') && posts.length === 0, 'ルート移動でプレビューは確定値へ戻る（POST 0）');
 await readBudget(20); await page.evaluate(() => { location.hash = '#/admin/users'; }); await page.waitForSelector('#begin-site');
 check(await nameBox().inputValue() === initialName && await page.locator('.edit-bar').count() === 0, '戻ると下書きは残らない（確定値・閲覧モード）');
 // 編集中の自動再取得は下書きを壊さない
 await enter(); await nameBox().fill('合成編集中の名前'); const eg = editorGets.length;
 await page.waitForTimeout(8500);
 check(await sameHeader('合成編集中の名前', '') && await nameBox().inputValue() === '合成編集中の名前' && editorGets.length === eg, '編集中は自動再取得が走らず、下書き・プレビューは保たれる');
 // 401（他の読取で失効）・pagehide・ログアウトでも戻す
 gplan.push({ status: 401, body: { error: 'x' } }); await page.evaluate(() => window.dispatchEvent(new HashChangeEvent('hashchange')));
 await page.waitForSelector('#login-form');
 check(await sameHeader(DEFAULT_NAME, DEFAULT_SMALL) && await page.locator('.edit-bar,#site-name').count() === 0, '401：ログイン画面へ戻り、ヘッダーは既定（下書きのプレビューは残らない）');
 await relogin(); await readBudget(20); await page.goto(base + '/#/admin/users'); await page.waitForSelector('#begin-site'); await enter(); await nameBox().fill('合成pagehide前'); await subBox().fill('合成説明pagehide前');
 check(await sameHeader('合成pagehide前', '合成説明pagehide前'), '（前提）pagehide前はプレビュー中');
 await page.evaluate(() => window.dispatchEvent(new Event('pagehide')));
 check(await sameHeader(DEFAULT_NAME, DEFAULT_SMALL), 'pagehideでヘッダーは既定へ戻り、下書きを残さない');
 await readBudget(20); await page.reload(); await page.waitForSelector('#begin-site'); await enter(); await nameBox().fill('合成ログアウト前');
 await page.locator('#menu').click(); await page.locator('#logout').click(); await page.waitForSelector('#login-form');
 check(await sameHeader(DEFAULT_NAME, DEFAULT_SMALL) && await page.locator('.edit-bar,#site-name').count() === 0 && posts.length === 0, 'ログアウトでヘッダーは既定へ戻り、下書きは残らない（POST 0）');
 await relogin(); await readBudget(20);
 lap('サイト設定：下書きプレビュー');

 // ---- 4 検証のブロック：必須・字数・使えない文字はUIで先に止める（POST 0）。mockのtoast文言 ----
 await page.goto(base + '/#/admin/users'); await page.reload(); await page.waitForSelector('#begin-site'); await enter(); // 再ログイン直後の再描画と重ならないよう、読み込み直してから編集に入る（重なると下書きの入力が新しい画面へ届かない）
 const snap4 = svcText(), blocked = async (name, desc, label, field) => {
  await setv(nameBox(), name); await setv(subBox(), desc); const k = posts.length;
  await page.evaluate(() => { const t = document.querySelector('#toast'); t.style.display = 'none'; t.textContent = ''; });
  await commitBtn().click();
  await page.waitForFunction(() => document.querySelector('#toast').style.display === 'block');
  check(posts.length === k && svcText() === snap4 && (await toastText()) === 'サイト名は必須です（60文字以内）。表示説明は80文字以内です。' && await page.locator(`[data-site-error=${field}]`).count() === 1 && await page.locator(`#site-${field === 'name' ? 'name' : 'subtitle'}`).getAttribute('aria-invalid') === 'true' && (await dirty()).includes('サイト設定'), `${label}：送らず、mockのtoast文言と項目別のエラーを示し、下書きを保つ`);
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
 check(await sameHeader('合成サイト名一', '合成説明一') && (await noticeText()).includes('保存しました') && await page.locator('.edit-bar').count() === 0 && await nameBox().isDisabled() && await nameBox().inputValue() === '合成サイト名一' && await subBox().inputValue() === '合成説明一', '保存後：ヘッダーが確定値に更新され、編集モードを終え、保存済みの値を示す');
 check(editorGets.length > g5, '保存後に編集用GETを取り直している');
 await readBudget(20); await page.reload(); await page.waitForSelector('#begin-site');
 check(await sameHeader('合成サイト名一', '合成説明一') && await nameBox().inputValue() === '合成サイト名一', '再読込後も保持される（ヘッダー・入力欄）');
 await readBudget(20); await page.goto(base + '/#/'); await page.waitForSelector('#app .stats,#app tbody');
 check(await sameHeader('合成サイト名一', '合成説明一'), '他の画面（イベント一覧）のヘッダーも保存後の値');
 lap('サイト設定：保存');

 // ---- 6 非管理者には入口がない。別の利用者のヘッダーは保存後の値 ----
 asNormal(); await readBudget(20); await page.goto(base + '/#/admin/users'); await page.reload(); await page.waitForSelector('#app h1');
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
 // 他の人が変更した値は、閲覧中の自動再取得で次回に反映される
 await readBudget(30); await page.goto(base + '/#/admin/users'); await page.reload(); await page.waitForSelector('#begin-site');
 run("UPDATE ServiceSettings SET Name = '合成他者の名', Description = '合成他者の説明', RowVersion = RowVersion + 1 WHERE Id = 1");
 await page.waitForFunction(() => { const s = document.querySelector('.brand span'); return [...s.childNodes].find(n => n.nodeType === 3)?.textContent === '合成他者の名' && s.querySelector('small').textContent === '合成他者の説明' && document.querySelector('#site-name')?.value === '合成他者の名' && document.querySelector('#site-subtitle')?.value === '合成他者の説明'; }, null, { timeout: 30000 });
 check(await nameBox().inputValue() === '合成他者の名' && await subBox().inputValue() === '合成他者の説明', '他の人の変更は、閲覧中の自動再取得でヘッダー・入力欄に反映される');
 lap('サイト設定：権限・自動再取得');

 // ---- 7 実サーバーの409 siteVersion：保存直前に版が進む→下書きを保ち「最新を読み込む」→重ねて保存 ----
 await readBudget(20); await visit(); await enter(); await nameBox().fill('合成自分の名'); const ver0 = svc().RowVersion;
 run("UPDATE ServiceSettings SET Name = '合成直前の名', Description = '合成直前の説明', RowVersion = RowVersion + 1 WHERE Id = 1"); const snap7 = svcText(), fp7 = fp(), k7 = posts.length;
 await commitBtn().click(); await waitStatus('他の画面・操作で更新されています');
 check(posts.length === k7 + 1 && sent(k7).expectedVersion === ver0 && svcText() === snap7 && changedTables(fp7, fp()) === '' && await page.locator('#site-reload').isEnabled() && await nameBox().inputValue() === '合成自分の名' && (await dirty()).includes('サイト設定') && await noticeText() === '' && await page.locator('.edit-bar').count() === 1, '409 siteVersion：下書きを保ち「最新を読み込む」を示し、DB不変・成功表示なし');
 const g7 = editorGets.length; await page.locator('#site-reload').click(); await waitStatus('最新のサイト設定を読み込み');
 check(editorGets.length === g7 + 1 && await page.locator('#site-reload').count() === 0 && await nameBox().inputValue() === '合成自分の名' && await subBox().inputValue() === '合成直前の説明' && await sameHeader('合成自分の名', '合成直前の説明'), '最新を読み込む：触った項目（名前）は下書きのまま、触っていない項目（説明）は最新へ');
 const k7b = posts.length; await commitBtn().click(); await done();
 check(posts.length === k7b + 1 && sent(k7b).expectedVersion === ver0 + 1 && JSON.stringify(svc()) === JSON.stringify({ Name: '合成自分の名', Description: '合成直前の説明', RowVersion: ver0 + 2 }), '最新の版で保存し直すと、重ねた内容が保存される（版+1）');
 lap('サイト設定：409');

 // ---- 8 エラー注入。下書きを保ち、成功と表示せず、DB不変 ----
 await readBudget(20); await visit(); await enter(); await nameBox().fill('合成注入用の名'); await subBox().fill('合成注入用の説明');
 const snap8 = svcText(), failCase = async (label, act, fragment, extra) => {
  splan.push(act); const k = posts.length; await commitBtn().click(); await waitStatus(fragment);
  check(posts.length === k + 1 && (await dirty()).includes('サイト設定') && await commitBtn().isEnabled() && await commitBtn().textContent() === '変更を保存' && svcText() === snap8 && await noticeText() === '' && await page.locator('.edit-bar').count() === 1 && await nameBox().inputValue() === '合成注入用の名' && (!extra || await extra()), `${label}：固定文言を示し、下書きを保ち、成功と表示せず、DB不変`);
 };
 await failCase('400（name）', { status: 400, body: { error: 'x', code: 'name' } }, 'サイト名は必須です', async () => await page.locator('[data-site-error=name]').count() === 1);
 await failCase('400（description）', { status: 400, body: { error: 'x', code: 'description' } }, '表示説明は80文字以内です', async () => await page.locator('[data-site-error=description]').count() === 1);
 await failCase('400（body）', { status: 400, body: { error: 'x', code: 'body' } }, '入力内容を確認してください');
 await failCase('403', { status: 403, body: { error: 'x' } }, '全体管理者の権限が必要です');
 await failCase('429', { status: 429, body: { error: 'x' } }, '操作が多すぎます'); dropInjected429();
 await failCase('409（operationId）', { status: 409, body: { error: 'x', code: 'operationId' } }, '別の内容で使用済み');
 await failCase('409（siteVersion・注入）', { status: 409, body: { error: 'x', code: 'siteVersion', currentVersion: 99 } }, '他の画面・操作で更新されています', async () => await page.locator('#site-reload').isEnabled());
 // 結果不明：500・通信失敗・形式違いの200。確認が済むまで編集を止め、同じoperationId・同じ本文で再送する。
 const unknownCase = async (label, act) => {
  splan.push(act); const k = posts.length; await commitBtn().click(); await waitStatus('保存できたかどうか');
  check(posts.length === k + 1 && await commitBtn().textContent() === '保存結果を確認する' && (await dirty()).includes('保存結果を確認できていません') && svcText() === snap8 && await noticeText() === '' && await page.locator('.edit-bar').count() === 1 && await nameBox().isDisabled(), `${label}：結果不明として扱い、成功と表示せず、入力を止め、DB不変`);
  return posts[k];
 };
 const u1 = await unknownCase('500', { status: 500, body: { error: 'x' } });
 const u2 = await unknownCase('通信失敗', 'abort');
 const cur = svc(), okBody = { name: '合成注入用の名', description: '合成注入用の説明', version: cur.RowVersion + 1, deliveryRetentionDays: 90, dailyDigestHourJst: 8 };
 const u3 = await unknownCase('形式違いの200（名前が違う）', { status: 200, body: { ...okBody, name: '別名' } });
 const u4 = await unknownCase('形式違いの200（版が進まない）', { status: 200, body: { ...okBody, version: cur.RowVersion } });
 const u5 = await unknownCase('形式違いの200（項目が多い）', { status: 200, body: { ...okBody, extra: 1 } });
 const u6 = await unknownCase('JSONでない200', { status: 200, body: 'ok' });
 check([u2, u3, u4, u5, u6].every(b => b === u1) && UUID.test(JSON.parse(u1).operationId), '結果不明の再送は毎回同じoperationId・同じ本文');
 // 取消：結果を確認できていない旨を示し、確定値へ戻る
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
 check(svcText() === snap8 && (await page.locator('#admin-presets-notice').textContent()).includes('結果は確認できていません') && await sameHeader((await svc()).Name, (await svc()).Description), '結果不明のまま取消すと、その旨を示し、下書きを捨ててヘッダーを確定値へ戻す');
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
 check(await page.locator('#admin-site-settings [role=alert]').count() === 1 && await page.locator('#begin-site').count() === 0 && await page.locator('#retry-admin-site-settings').count() === 1 && await page.locator('#admin-presets').count() === 1 && await page.locator('#admin-site-settings input').count() === 0, '編集用GETが500：サイト設定の区画だけ失敗表示（空の設定とは示さない）。編集の入口は出さず、他の区画は残る');
 await page.locator('#retry-admin-site-settings').click(); await page.waitForSelector('#begin-site');
 check(await nameBox().inputValue() === name60, '再読み込みで復帰する');
 await readBudget(20); eplan.push({ status: 200, body: { name: 'x', description: '', version: 1, deliveryRetentionDays: 90, extra: 1 } }); await page.reload(); await page.waitForSelector('#admin-site-settings');
 check(await page.locator('#admin-site-settings [role=alert]').count() === 1 && await page.locator('#begin-site').count() === 0, '編集用GETの形式違いの200も失敗表示（受け入れない）');
 await readBudget(20); await page.reload(); await page.waitForSelector('#begin-site');
 lap('サイト設定：境界値・取得失敗');

 // ---- 10 401（保存時）：再ログインを案内し、保存済みとは表示しない ----
 await enter(); await nameBox().fill('合成401の名'); const snap10 = svcText();
 splan.push({ status: 401, body: { error: 'x' } }); await commitBtn().click(); await page.waitForSelector('#login-form');
 check(svcText() === snap10 && await sameHeader(DEFAULT_NAME, DEFAULT_SMALL) && await page.locator('.edit-bar,#site-name').count() === 0 && (await page.locator('#auth-status').textContent()).includes('セッションが終了しました'), '401：再ログインを案内し、保存済みとは表示しない。ヘッダーは既定（下書きは残さない）');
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

// ============ セクション：任意通知のPush配信（全体スイッチ）の管理者UI ============
// 実API（GET/POST /api/ui/admin/manual-push）を合成DBで確認し、通信断・401・403・404・形式違い・senderConfigured の差は応答の注入で確認する。実Push・実VAPID鍵・実端末は使わない。
async function manualPushSection(c) {
 const { page, context, check, run, one, all, asAdmin, asNormal, writes, readBudget, visit, lap } = c;
 const enter = async () => { await readBudget(25); await c.enter(); }; // 保存・取消のたびに読み直す。読取の流量制限（IP別）を超えないよう、入る前に窓を待つ
 const relogin = async () => { await c.relogin(); c.setToken(null); };
 const UUID = /^[0-9a-f-]{36}$/;
 run('DELETE FROM ManualNotificationPushActivationOperations'); run('DELETE FROM ManualNotificationPushActivations'); // 「行なし（OFF・Epoch 0）」から始める
 asAdmin();
 const CONFIRM = 'ONにすると、管理者が送る任意通知がPushで参加者の端末へ届くようになります。OFFにすると未送信分は止まり、再びONにしても止めた分は送られません。送信中の数件は止まらない場合があります';
 const NO_SENDER = '送信設定（VAPID）が未設定のため、ONでも送られません。';

 // ---- 記録・注入（GETとPOSTを別々に消費。空なら本物へ通す） ----
 const posts = [], postPlan = [];
 let sticky = null; // GETの注入（自動再取得のGETにも同じ応答を返す。読取の検査は設定中の間だけ有効）
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === c.base && r.method() === 'POST' && u.pathname === '/api/ui/admin/manual-push') posts.push(JSON.parse(r.postData())); });
 const respond = (route, act) => route.fulfill({ status: act.status, contentType: 'application/json', headers: { 'cache-control': 'no-store' }, body: JSON.stringify(act.body ?? { error: 'x' }) });
 await page.route('**/api/ui/admin/manual-push', async route => {
  const act = route.request().method() === 'GET' ? sticky : postPlan.shift();
  if (!act || act === 'pass') return route.fallback();
  if (act === 'abort') return route.abort('failed');
  if (act === 'passThenAbort') { await route.fetch(); return route.abort('failed'); }
  if (act === 'senderOk') { const r = await route.fetch(), j = await r.json(); return respond(route, { status: 200, body: { ...j, senderConfigured: true } }); }
  return respond(route, act);
 });
 const row = () => one('SELECT Enabled, Epoch FROM ManualNotificationPushActivations WHERE Id = 1');
 const rowText = () => JSON.stringify(row() ?? null);
 const audits = () => all("SELECT Action, EntityId FROM Audits WHERE Action LIKE 'ManualPushActivation%' ORDER BY rowid").map(a => a.Action + ':' + a.EntityId);
 const box = () => page.locator('#manual-push-enabled');
 const commitBtn = () => page.locator('#commit-edit');
 const stateText = () => page.locator('#manual-push-state').textContent();
 const status = () => page.locator('#edit-status').textContent();
 const dirtyT = () => page.locator('#dirty-label').textContent();
 const waitStatus = f => page.waitForFunction(t => (document.querySelector('#edit-status')?.textContent || '').includes(t) && !document.querySelector('#dirty-label').textContent.includes('保存しています'), f);
 const left = async () => { await page.waitForFunction(() => !document.querySelector('.edit-bar') && document.querySelector('#begin-site')); };
 const orderOk = () => page.evaluate(() => { const ids = [...document.querySelectorAll('#app > section')].map(s => s.id); const i = ids.indexOf('admin-site-settings'); return i >= 0 && ids[i + 1] === 'admin-manual-push'; });
 const noOverflow = () => page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1 && (() => { const p = document.querySelector('#admin-manual-push').getBoundingClientRect(); return p.left >= 0 && p.right <= innerWidth + 1; })());
 const flows = async () => { await readBudget(20); await visit(); };

 // ---- 1 表示：サイトの基本設定の直後。行なし＝OFF。送信設定が未設定の注意。閲覧では操作不可 ----
 await flows();
 const panelH2 = await page.locator('#admin-manual-push h2').textContent();
 check(panelH2 === '任意通知のPush配信' && await orderOk(), '区画「任意通知のPush配信」がサイトの基本設定の直後に出る');
 check((await stateText()).includes('現在の状態：OFF') && await box().isDisabled() && !(await box().isChecked()), '行なしは「OFF」。閲覧（編集モード外）ではスイッチを操作できない');
 check((await page.locator('#manual-push-no-sender').textContent()) === NO_SENDER && (await page.locator('#admin-manual-push').textContent()).includes('送信中の数件は止まらない場合があります'), 'senderConfigured=false の合成ホストでは「送信設定（VAPID）が未設定のため、ONでも送られません。」を出す（OFFの注意書きも常に出る）');
 const others = ['#admin-site-settings', '#admin-presets', '#admin-profile-questions', '#admin-site-theme', '#admin-system-themes', '#admin-users'];
 check((await Promise.all(others.map(s => page.locator(s).count()))).every(n => n === 1), 'サイト設定・プリセット・追加設問・テーマ・ユーザーの他区画は変わらず出る');
 lap('Push配信：表示');

 // 送信器あり（注入）では注意を出さない。読取の失敗・形式違いは、この区画だけの失敗表示（他区画は残る）。
 sticky = 'senderOk'; await readBudget(20); await page.reload(); await page.waitForSelector('#begin-site');
 check(await page.locator('#manual-push-no-sender').count() === 0 && (await stateText()).includes('OFF'), 'senderConfigured=true では未設定の注意を出さない');
  sticky = null;
 // 形式検査（キー欠落・型違い・負のEpoch・余分なキー・500）は、読取関数を直接呼んで1回のGETで確認する（読取の流量制限を使い切らないため）。
 for (const [label, act] of [['500', { status: 500, body: { error: 'x' } }], ['形式違い（キー欠落）', { status: 200, body: { enabled: false, epoch: 0 } }], ['形式違い（型違い）', { status: 200, body: { enabled: 'false', epoch: 0, senderConfigured: false } }], ['形式違い（Epochが負）', { status: 200, body: { enabled: false, epoch: -1, senderConfigured: false } }], ['形式違い（小数のEpoch）', { status: 200, body: { enabled: false, epoch: 1.5, senderConfigured: false } }], ['形式違い（余分なキー）', { status: 200, body: { enabled: false, epoch: 0, senderConfigured: false, key: 'x' } }]]) {
  sticky = act; const verdict = await page.evaluate(() => window.SemAdminUsers.readManualPush().then(() => 'accepted', e => 'rejected'));
  check(verdict === 'rejected', `読取が${label}：受け入れない（キー・型を検査する）`);
 }
 sticky = { status: 500, body: { error: 'x' } }; await readBudget(20); await page.reload(); await page.waitForSelector('#admin-users tbody tr'); await page.waitForSelector('#admin-manual-push');
 check(await page.locator('#admin-manual-push [role=alert]').count() === 1 && await page.locator('#retry-admin-manual-push').count() === 1 && await page.locator('#manual-push-enabled').count() === 0 && await page.locator('#begin-site').count() === 0 && await page.locator('#admin-site-settings #site-name').count() === 1 && !(await page.locator('#admin-manual-push').textContent()).includes('現在の状態'), '読取失敗：この区画だけ失敗表示（OFFとは表示しない）・編集に入れない・サイト設定は残る');
 sticky = { status: 401, body: { error: 'x' } }; await readBudget(20); await page.reload(); await page.waitForSelector('#login-form'); sticky = null;
 check((await page.locator('#auth-status').textContent()).includes('セッションが終了しました') && await page.locator('#admin-manual-push').count() === 0, '読取が401：再ログインを案内する');
 await relogin(); await flows();
 lap('Push配信：読取の失敗');

 // ---- 2 OFF→ON：確認文（画面内）→戻る→再度→保存。サイト設定を同時に変えると保存順は サイト設定→Push配信 ----
 await enter();
 check(await box().isEnabled() && !(await box().isChecked()) && await page.locator('#manual-push-confirm').count() === 0, '編集モードでスイッチを操作できる');
 await box().check();
 check((await dirtyT()).includes('Push配信') && (await page.locator('#manual-push-change').textContent()).includes('保存すると「ON」に変わります') && posts.length === 0 && rowText() === 'null', 'ONは下書き（保存前は送らない・DBは変わらない）');
 await commitBtn().click(); await page.waitForSelector('#manual-push-confirm');
 check((await page.locator('#manual-push-confirm-text').textContent()).includes(CONFIRM) && posts.length === 0 && rowText() === 'null' && await page.locator('#manual-push-confirm-ok').isEnabled(), 'ONの保存の前に画面内の確認文を出す（confirm()ではない・この時点では送らない）');
 await page.locator('#manual-push-confirm-cancel').click();
 check(await page.locator('#manual-push-confirm').count() === 0 && await box().isChecked() && posts.length === 0 && (await dirtyT()).includes('Push配信'), '「戻る」で確認を閉じる（下書きは保持・送らない）');
 await page.locator('#site-name').fill('合成Push順の名');
 await commitBtn().click(); await page.waitForSelector('#manual-push-confirm');
 const w0 = writes.length;
 await page.locator('#manual-push-confirm-ok').click(); await left();
 const seq = writes.slice(w0).map(w => w.path).filter(p => p === '/api/ui/site-settings' || p === '/api/ui/admin/manual-push');
 check(JSON.stringify(seq) === JSON.stringify(['/api/ui/site-settings', '/api/ui/admin/manual-push']), '保存順：サイト設定→Push配信（サイト設定の直後）');
 check(posts.length === 1 && Object.keys(posts[0]).sort().join() === 'enabled,expectedEpoch,operationId' && UUID.test(posts[0].operationId) && posts[0].expectedEpoch === 0 && posts[0].enabled === true && rowText() === '{"Enabled":1,"Epoch":1}' && audits().join() === 'ManualPushActivationEnabled:site', 'ONの保存：operationId・expectedEpoch=0・enabled=true を1回送り、サーバーはON・Epoch 1・監査1件');
 check((await stateText()).includes('現在の状態：ON') && (await page.locator('#admin-manual-push-notice').textContent()) === '任意通知のPush配信をONにしました。' && one('SELECT Name FROM ServiceSettings WHERE Id = 1').Name === '合成Push順の名', '保存後は読み直した最新（ON）を表示し、サイト設定も保存済み。編集モードを終える');
 lap('Push配信：ON');

 // ---- 3 ON→OFF（確認なし）→ON（確認あり）。Epochは遷移ごとに進む ----
 await enter(); check(await commitBtn().isDisabled() && !(await dirtyT()).includes('Push配信') && await box().isChecked(), '変更が無ければ保存できない（送らない）'); await box().uncheck(); await commitBtn().click(); await left();
 check(await page.locator('#manual-push-confirm').count() === 0 && posts.length === 2 && posts[1].enabled === false && posts[1].expectedEpoch === 1 && rowText() === '{"Enabled":0,"Epoch":2}' && (await stateText()).includes('現在の状態：OFF') && audits().length === 2, 'OFFの保存は確認文を出さず、expectedEpoch=1・Epoch 2');
 await enter(); await box().check(); await commitBtn().click(); await page.waitForSelector('#manual-push-confirm'); await page.locator('#manual-push-confirm-ok').click(); await left();
 check(posts.length === 3 && posts[2].expectedEpoch === 2 && rowText() === '{"Enabled":1,"Epoch":3}' && (await stateText()).includes('現在の状態：ON'), '再ONは新しいEpoch（3）。確認文はONにするたびに出る');
 lap('Push配信：OFF・再ON');

 // ---- 4 実サーバーの409 version：下書きを保ち、「最新を読み込む」で再読込→もう一度保存 ----
 await enter(); await box().uncheck();
 run('UPDATE ManualNotificationPushActivations SET Epoch = Epoch + 1 WHERE Id = 1'); // 他の画面・操作でEpochが進んだ
 const snap = rowText(); await commitBtn().click(); await waitStatus('他の画面・操作で更新されています');
 check(posts.length === 4 && rowText() === snap && !(await box().isChecked()) && await page.locator('#manual-push-reload').isEnabled() && (await status()).includes('Push配信：') && (await dirtyT()).includes('Push配信') && (await stateText()).includes('現在の状態：ON'), '409 version：何も保存されず、状態は巻き戻さず下書き（OFF）を保持して「最新を読み込む」を出す');
 await page.locator('#manual-push-reload').click(); await waitStatus('最新のPush配信の状態');
 check(!(await box().isChecked()) && await page.locator('#manual-push-reload').count() === 0 && (await dirtyT()).includes('Push配信'), '再読込後も下書き（OFF）を保つ');
 await commitBtn().click(); await left();
 check(posts.length === 5 && posts[4].expectedEpoch === 4 && rowText() === '{"Enabled":0,"Epoch":5}', '再読込後のもう一度の保存で成功（expectedEpoch=4→Epoch 5）');
 lap('Push配信：409');

 // ---- 5 注入：操作番号409・400・403・404・429（失敗のたびに下書きを保ち、もう一度保存できる）→500・通信断・形式違いの200（結果不明）。画面に失敗を出し、状態は巻き戻さず、成功と表示しない。読取の流量制限を避けるため、1回の編集モードで続けて確認する ----
 await enter(); await box().check();
 for (const width of [390, 1440]) { // 幅・暗色：確認文を出した状態で、はみ出さず、確認ボタンが収まる
  await page.setViewportSize({ width, height: 900 }); await commitBtn().click(); await page.waitForSelector('#manual-push-confirm');
  check(await noOverflow() && await page.evaluate(() => { const r = document.querySelector('#manual-push-confirm-ok').getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth + 1 && r.width > 0; }), `幅${width}：確認文を出してもページ・区画が横にはみ出さず、確認ボタンが収まる`);
  await page.emulateMedia({ colorScheme: 'dark' });
  check(await noOverflow() && await page.evaluate(() => { const e = document.querySelector('#manual-push-confirm'); return getComputedStyle(e).display !== 'none' && getComputedStyle(e).backgroundColor !== getComputedStyle(e).color; }), `幅${width}・暗色：確認文が表示され、崩れない`);
  await page.emulateMedia({ colorScheme: 'light' });
 }
 const same = async (label, act, fragment, unknown, mid) => {
  await commitBtn().click(); if (!unknown || !(await commitBtn().textContent()).includes('確認する')) await page.waitForSelector('#manual-push-confirm');
  const n = posts.length; postPlan.push(act); if (await page.locator('#manual-push-confirm-ok').count()) await page.locator('#manual-push-confirm-ok').click(); await waitStatus(fragment);
  const ok = posts.length === n + 1 && rowText() === '{"Enabled":0,"Epoch":5}' && (await box().isChecked()) && (unknown ? (await dirtyT()).includes('保存結果を確認できていません') : (await dirtyT()).includes('Push配信')) && !(await page.locator('#admin-manual-push-notice').count()) && (await stateText()).includes('現在の状態：OFF') && (mid ? await mid() : true);
  check(ok, label);
 };
 await same('409 operationId：使用済みを表示し、保存済みとは表示しない', { status: 409, body: { code: 'operationId' } }, 'この操作番号は別の内容で使用済みです');
 await same('400：入力内容の確認を表示する', { status: 400, body: { code: 'enabled' } }, '入力内容を確認してください');
 await same('403：全体管理者の権限が必要と表示する', { status: 403, body: { error: 'x' } }, '全体管理者の権限が必要です');
 await same('404：全体管理者の権限が必要と表示する（非公開方針）', { status: 404, body: { error: 'x' } }, '全体管理者の権限が必要です');
 await same('429：操作が多すぎますと表示する', { status: 429, body: { error: 'x' } }, '操作が多すぎます');
 { const i = c.readLimits.lastIndexOf('/api/ui/admin/manual-push'); if (i >= 0) c.readLimits.splice(i, 1); } // 注入した429はサーバーの制限ではない
 await same('500：保存結果を確認できませんと表示し、再確認の導線を出す', { status: 500, body: { error: 'x' } }, '保存できたかどうかを確認できませんでした', true, async () => (await commitBtn().textContent()) === '保存結果を確認する' && await box().isDisabled());
 await same('通信断（結果不明の再送）：保存結果を確認できませんと表示する', 'abort', '保存できたかどうかを確認できませんでした', true);
 await same('形式違いの200（enabledが逆）：成功と表示しない', { status: 200, body: { enabled: false, epoch: 6 } }, '保存できたかどうかを確認できませんでした', true);
 await same('形式違いの200（キー欠落）：成功と表示しない', { status: 200, body: { enabled: true } }, '保存できたかどうかを確認できませんでした', true);
 check(audits().length === 4 && posts.slice(-4).every(p => p.operationId === posts.at(-1).operationId), '失敗した試行は監査を残さず、結果不明の再送は同じoperationIdを使う');
 const n5 = posts.length; await page.locator('#cancel-edit').click(); await left();
 check(posts.length === n5 && rowText() === '{"Enabled":0,"Epoch":5}' && (await stateText()).includes('現在の状態：OFF'), 'キャンセルは送らず、下書きを捨てて現在の状態に戻る（結果不明の後でも）');
 lap('Push配信：失敗の表示');

 // ---- 6 結果不明（サーバーは保存済み）→「保存結果を確認する」は確認文なしで同じoperationIdを再送し、二重に保存しない ----
 await enter(); await box().check(); await commitBtn().click(); await page.waitForSelector('#manual-push-confirm');
 const nUnknown = posts.length; postPlan.push('passThenAbort'); await page.locator('#manual-push-confirm-ok').click(); await waitStatus('保存できたかどうかを確認できませんでした');
 check(rowText() === '{"Enabled":1,"Epoch":6}' && posts.length === nUnknown + 1 && (await commitBtn().textContent()) === '保存結果を確認する' && await box().isDisabled(), '応答が届かない：成功と表示せず、確認まで編集を止める');
 await commitBtn().click(); await left();
 check(posts.length === nUnknown + 2 && posts[nUnknown].operationId === posts[nUnknown + 1].operationId && rowText() === '{"Enabled":1,"Epoch":6}' && (await stateText()).includes('現在の状態：ON') && audits().length === 5, '確認の再送は確認文なし・同じoperationIdで、二重に保存せずON（Epoch 6）を確認する');
 lap('Push配信：結果不明');

 // ---- 7 途中で止まる：サイト設定は保存済み・Push配信で失敗 → 保存済みを明示し、他の保存は壊れない ----
 await enter(); await page.locator('#site-name').fill('合成途中停止の名'); await box().uncheck();
 postPlan.push({ status: 403, body: { error: 'x' } }); await commitBtn().click(); await waitStatus('Push配信：');
 check(one('SELECT Name FROM ServiceSettings WHERE Id = 1').Name === '合成途中停止の名' && (await status()).includes('サイト設定は保存済みです') && rowText() === '{"Enabled":1,"Epoch":6}' && !(await box().isChecked()), 'サイト設定は保存済み・Push配信は失敗：保存済みを明示し、下書き（OFF）と現在の状態（ON）を保つ');
 await commitBtn().click(); await left();
 check(rowText() === '{"Enabled":0,"Epoch":7}', '失敗後の再保存でPush配信も確定する');
 lap('Push配信：途中停止');

 // ---- 9 401（保存時）：再ログインを案内し、保存済みとは表示しない ----
 await enter(); await box().check(); await commitBtn().click(); await page.waitForSelector('#manual-push-confirm');
 postPlan.push({ status: 401, body: { error: 'x' } }); await page.locator('#manual-push-confirm-ok').click(); await page.waitForSelector('#login-form');
 check(rowText() === '{"Enabled":0,"Epoch":7}' && (await page.locator('#auth-status').textContent()).includes('セッションが終了しました') && await page.locator('.edit-bar, #admin-manual-push').count() === 0, '401：再ログインを案内し、保存済みとは表示しない（下書きは残さない）');
 await relogin();

 // ---- 10 全体管理者でなければ、区画も入口も出ない（APIは404） ----
 asNormal(); await readBudget(20); await page.goto(c.base + '/#/admin/users'); await page.reload(); await page.waitForTimeout(1500);
 const nonAdmin = await page.evaluate(async () => (await fetch('/api/ui/admin/manual-push', { cache: 'no-store', credentials: 'same-origin' })).status);
 check(nonAdmin === 404 && await page.locator('#admin-manual-push, #begin-site').count() === 0, '全体管理者でなければ区画・入口は出ない（APIも404）');
 asAdmin();
 lap('Push配信：権限なし');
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
 const saved = async () => { await page.waitForSelector('#begin-site'); await page.waitForSelector('#admin-site-settings-notice'); };

 // ---- 1 表示：閲覧でも現在値（行なしは既定90）。固定mockの骨格の後ろに1つの塊として足す ----
 await visit();
 const shape = await page.evaluate(() => { const sec = document.querySelector('#admin-site-settings'), r = sec.querySelector(':scope > #site-retention'), i = r?.querySelector('input'); return { last: sec.lastElementChild === r, type: i?.type, step: i?.step, min: i?.min, value: i?.value, disabled: i?.disabled, name: i?.name, help: r?.querySelector('#site-retention-help')?.textContent ?? '', described: i?.getAttribute('aria-describedby') }; });
 check(shape.last && shape.type === 'number' && shape.step === '1' && shape.min === '-1' && shape.value === '90' && shape.disabled && shape.name === 'DeliveryRetentionDays', '閲覧：送信記録の保持日数の欄（数値・整数・-1以上）が現在値（行なしは既定90）で出て、操作できない');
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
 check(await confirmText() === null && await box().inputValue() === '120' && await box().isDisabled() && (await page.locator('#admin-site-settings-notice').textContent()).includes('保存しました'), '保存後：編集を終え、閲覧でも現在値（120）を示す');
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
  check(posts.length === kk + 1 && days().d === 30 && await box().inputValue() === '7' && await page.locator('.edit-bar').count() === 1 && await page.locator('#admin-site-settings-notice').count() === 0 && (!extra || await extra()), `${label}：既存の固定文言を示し、下書き（7）を保ち、成功と表示せず、DB不変`);
 };
 await fail('400（deliveryRetentionDays）', { status: 400, body: { error: 'x', code: 'deliveryRetentionDays' } }, MSG, async () => await page.locator('[data-site-error=deliveryRetentionDays]').count() === 1);
 await fail('409（siteVersion）', { status: 409, body: { error: 'x', code: 'siteVersion', currentVersion: 99 } }, '他の画面・操作で更新されています', async () => await page.locator('#site-reload').isEnabled());
 await fail('429', { status: 429, body: { error: 'x' } }, '操作が多すぎます');
 { const i = c.readLimits.lastIndexOf('/api/ui/site-settings'); if (i >= 0) c.readLimits.splice(i, 1); } // 注入した429はサーバーの制限ではない
 // 形式違いの200（送った値と違う保持日数）は結果不明として扱う
 splan.push({ status: 200, body: { name: await page.locator('#site-name').inputValue(), description: '', version: days().v + 1, deliveryRetentionDays: 99, dailyDigestHourJst: 8 } });
 await commitBtn().click(); await page.waitForSelector('#site-retention-confirm-ok'); await page.locator('#site-retention-confirm-ok').click(); await waitStatus('保存できたかどうか');
 check(days().d === 30 && await commitBtn().textContent() === '保存結果を確認する' && await page.locator('#admin-site-settings-notice').count() === 0, '送った値と違う保持日数の200は結果不明として扱い、成功と表示しない');
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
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
 await page.locator('#cancel-edit').click(); await page.waitForSelector('#begin-site');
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
 const row = () => one('SELECT DailyDigestHourJst AS h, RowVersion AS v FROM ServiceSettings WHERE Id = 1');
 const sel = () => page.locator('#site-digest-hour'), commitBtn = () => page.locator('#commit-edit');
 const saved = async () => { await page.waitForSelector('#begin-site'); await page.waitForSelector('#admin-site-settings-notice'); };

 await visit();
 const shape = await page.evaluate(() => { const sec = document.querySelector('#admin-site-settings'), d = sec.querySelector(':scope > #site-digest'), s = d?.querySelector('select'); return { before: d?.nextElementSibling?.id, tag: s?.tagName, value: s?.value, disabled: s?.disabled, name: s?.name, options: s?.options.length, help: d?.querySelector('p')?.textContent ?? '' }; });
 check(shape.before === 'site-retention' && shape.tag === 'SELECT' && shape.value === '8' && shape.disabled && shape.name === 'DailyDigestHourJst' && shape.options === 24, '閲覧：日次ダイジェストの送信時刻の欄（0〜23時の選択）が現在値（行なしは既定8）で出て、操作できない');
 check(shape.help.includes('既定は8時'), '説明文：既定は8時');

 await c.enter();
 check(await sel().isEnabled() && await sel().inputValue() === '8' && await commitBtn().isDisabled(), '編集モード：欄が有効で現在値（8）。変更がなければ保存は無効');
 await sel().selectOption('9');
 check((await page.locator('#dirty-label').textContent()).includes('サイト設定') && await commitBtn().isEnabled() && posts.length === 0 && !row(), '値を変えると下書き（サイト設定）になり、POST 0・DB不変');
 await sel().selectOption('8'); check(await commitBtn().isDisabled(), '元の値へ戻すと変更なし（保存は無効）');
 await sel().selectOption('9');
 let k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && Object.keys(posts[k]).join() === 'operationId,expectedVersion,name,description,dailyDigestHourJst' && posts[k].dailyDigestHourJst === 9 && row()?.h === 9, '9時へ変える保存は項目つきで送られ、DBも9になる');
 check(await sel().inputValue() === '9' && await sel().isDisabled() && (await page.locator('#admin-site-settings-notice').textContent()).includes('保存しました'), '保存後：編集を終え、閲覧でも現在値（9）を示す');
 // 名前だけ変えた保存は、送信時刻の項目を送らない（サーバーは現在値を保つ）
 await c.enter(); await page.locator('#site-name').fill('合成送信時刻の名'); k = posts.length; await commitBtn().click(); await saved();
 check(posts.length === k + 1 && !('dailyDigestHourJst' in posts[k]) && row()?.h === 9, '名前だけの保存は送信時刻を送らず、DBの値（9）は変わらない');
 lap('送信時刻');
}

const NAMES_OF = id => ({ 'ss-priv': '特権アカウント', 'ss-off': '停止中のアカウント', 'ss-unc': 'メール未確認のアカウント', 'ss-rec': '復旧中のアカウント' }[id] || id);

// 後続PR（テーマ）は、ここへ [名前, セクション関数] を足す。
const SECTIONS = [['全体管理者の権限の変更（WP22 PR②）', rolesSection], ['ユーザー一覧ページの権限編集（T29 PR-5）', accountsRolesSection], ['サイト設定（サイト名・説明）（WP22 PR④）', siteSection], ['任意通知のPush配信（全体スイッチ）', manualPushSection], ['送信記録の保持日数の欄', retentionSection], ['日次ダイジェストの送信時刻（T50）', digestSection]];

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(サービス設定) モーダル=' + await pick('#dialog[open] #dialog-body') + ' / エラー=' + await pick('#dialog[open] #modal-error') + ' / 編集バー=' + await pick('.edit-bar') + ' / 通知=' + await pick('#admin-users-notice'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
