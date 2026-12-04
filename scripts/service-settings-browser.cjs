'use strict';
// サービス管理（#/admin/users）のサービス設定UI（編集モード）の実ブラウザー検査。SEM_FOCUSED_SERVICE_SETTINGS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機は使わない。検査専用の状態操作は、合成DBへ node:sqlite だけで行う。
// この検査は後続PR（サイト設定・テーマ）が同じscriptへ積み上がる。共通の準備（記録・ルート・合成データ・補助関数）は body() に置き、
// 画面ごとの検査は SECTIONS へ「セクション関数」として足す（セクションは自分の合成データを用意し、DB・画面を次のセクションへ引き継がない）。
// 現在のセクション：全体管理者の権限の変更（WP22 PR②。POST /api/ui/admin/users/roles）。サイト名・テーマのセクションは後続PRで足す。
// 確認できること／できないことは docs/ui/ADMIN-USERS-CONNECTION.ja.md の「WP22 PR②」に記す。
const crypto = require('node:crypto');
const ME = 'synthetic-user';
const ROLES = /\/api\/ui\/admin\/users\/roles$/;

async function body(args) {
 const { page, context, reference, base, check: report, database, errors, readLimits, demoBase } = args;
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
 const ctx = { page, context, reference, base, check, errors, readLimits, demoBase, sql, run, one, all, sleep, asAdmin, asNormal, logs, gets, writes, bodies, served, plan, budget, readBudget, users, admin, roleAudits, tagsOf, draftOf, dirtyText, statusText, closed, visit, enter, openRow, apply, draft, escape, waitStatus, sent, relogin, fits, lap, setToken: v => { tokenText = v; } };

 for (const [name, section] of SECTIONS) { console.log(' ' + name); await section(ctx); }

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
 const leak = await page.evaluate(ids => { const dom = document.documentElement.outerHTML, rest = location.href + '\n' + JSON.stringify(Object.entries(localStorage)) + JSON.stringify(Object.entries(sessionStorage)) + '\n' + window.name + '\n' + document.title; return { dom: ids.some(i => dom.includes(i)), rest: ids.some(i => rest.includes(i)), ls: localStorage.length, ss: Object.keys(sessionStorage).filter(k => k !== 'sem-event-tabs-v1') }; }, ops);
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

const NAMES_OF = id => ({ 'ss-priv': '特権アカウント', 'ss-off': '停止中のアカウント', 'ss-unc': 'メール未確認のアカウント', 'ss-rec': '復旧中のアカウント' }[id] || id);

// 後続PR（サイト設定・テーマ）は、ここへ [名前, セクション関数] を足す。
const SECTIONS = [['全体管理者の権限の変更（WP22 PR②）', rolesSection]];

// 失敗時は画面の状態（固定語だけ。合成データ）を出す。
module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 300);
  console.log('診断(サービス設定) モーダル=' + await pick('#dialog[open] #dialog-body') + ' / エラー=' + await pick('#dialog[open] #modal-error') + ' / 編集バー=' + await pick('.edit-bar') + ' / 通知=' + await pick('#admin-users-notice'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
