'use strict';
// 管理者の承認待ちボックス（#/admin/approvals）の実ブラウザー検査。admin-notification-browser.cjs の末尾から呼ぶ（SEM_FOCUSED_ADMIN_NOTIFICATIONS=1）。
// 実製品ホストを合成DB・仮想認証器のログインで操作する。実DB・実鍵・実SMTP・実メールは使わない。メール送信器は未設定のため、削除の承認はメール不可で断られる（何も消えない）ことまで確かめる。
// 確認できること：全体管理者だけの入口・メニューの件数・3種類の確認待ちが古い順の一覧で並ぶこと（判断の操作は一覧に出さない）・押すとモーダルで詳細・却下・メール不可の承認の拒否・招待の判断（コメント付き・拒否）・直接リンクでモーダルが開くこと・旧置き場（ユーザー一覧）に枠が残らないこと。
// 確認できないこと：承認の成功（メール送信が要る）・実メール・プッシュのクリックの実機（push-worker-checks で関数だけ確かめる）・CI・公開環境・人の受入。
const ME = 'synthetic-user';
const API = '/api/ui/administration/approvals';
const ROUTE = '#/admin/approvals';

module.exports = async function (args) {
 const { page, context, base, check, database, errors, demoBase } = args;
 console.log('承認待ちボックス: 入口・件数・並び・却下・権限');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const apiGet = p => page.evaluate(async u => { const r = await fetch(u, { credentials: 'same-origin' }); return { status: r.status, json: await r.json().catch(() => null) }; }, p);
 const addUser = (id, name) => run('INSERT OR IGNORE INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)', id, name, 1, 0, 0, 1, 0, 0, 0, 0);
 const now = Math.floor(Date.now() / 1000), day = 86400;
 // 古い順：復旧（5日前）→ 削除（3日前）→ 招待（1日前）→ 削除2（本日）
 // 前の検査が残した確認待ちは、この検査の合成DBの中で片づけて、件数を数えられるようにする。
 run("UPDATE InvitationRequests SET Status = 'Rejected' WHERE Status = 'Pending'"); run("UPDATE AccountDeletionRequests SET Status = 'Rejected' WHERE Status = 'Pending'"); run("UPDATE AccountRecoveryRequests SET Status = 'Rejected' WHERE Status = 'Pending'");
 const U = { del1: 'appr-del1', del2: 'appr-del2', rec: 'appr-rec', old: 'appr-old', inv: 'appr-inv' };
 addUser(U.del1, '削除申請者<b>一</b>'); addUser(U.del2, '削除申請者二'); addUser(U.rec, '復旧申請者'); addUser(U.old, '旧アカウント'); addUser(U.inv, '招待依頼者');
 run('INSERT OR REPLACE INTO AccountDeletionRequests (Id, UserId, Reason, Status, CreatedAt, DecidedAt) VALUES (?,?,?,?,?,?)', 'appr-old-request', U.old, '', 'Approved', now - 7 * day, now - 6 * day);
 run('INSERT OR REPLACE INTO DeletedAccounts (UserId, DeletedAt, RecoveryKeyHash, RequestId, RecoveredAt, RecoveredToUserId) VALUES (?,?,?,?,NULL,NULL)', U.old, now - 6 * day, 'ab'.repeat(32), 'appr-old-request');
 run('INSERT OR REPLACE INTO AccountRecoveryRequests (Id, UserId, DeletedUserId, Explanation, Status, CreatedAt) VALUES (?,?,?,?,?,?)', 'a1111111-1111-1111-1111-111111111111', U.rec, U.old, '以前のアカウントの<script>x</script>説明', 'Pending', now - 5 * day);
 run('INSERT OR REPLACE INTO AccountDeletionRequests (Id, UserId, Reason, Status, CreatedAt) VALUES (?,?,?,?,?)', 'b2222222-2222-2222-2222-222222222222', U.del1, '使わなくなったため\n二行目', 'Pending', now - 3 * day);
 run('INSERT OR REPLACE INTO InvitationRequests (Id, UserId, Reason, Count, Days, Status, Created) VALUES (?,?,?,?,?,?,?)', 'c3333333-3333-3333-3333-333333333333', U.inv, '知人を招待したい', 2, 3, 'Pending', now - 1 * day);
 run('INSERT OR REPLACE INTO AccountDeletionRequests (Id, UserId, Reason, Status, CreatedAt) VALUES (?,?,?,?,?)', 'd4444444-4444-4444-4444-444444444444', U.del2, '本日の申請', 'Pending', now - 60);

 // ---- demo：製品APIを持たない ----
 check([404, 405].includes((await context.request.get(demoBase + API)).status()), 'demo配置では承認待ちのAPIが存在しない');

 // ---- 非管理者 ----
 asNormal();
 // 担当イベントがある利用者は担当管理者として見える（別の検査）。ここは担当イベントの無い通常の利用者。
 const keptAdmins = all('SELECT * FROM EventAdmins WHERE UserId = ?', ME); run('DELETE FROM EventAdmins WHERE UserId = ?', ME);
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 check(await page.locator('#header-drawer a[href="' + ROUTE + '"]').count() === 0 && await page.locator('#approval-count').count() === 0, '非管理者のメニューに承認待ちボックスを出さない');
 check((await apiGet(API)).status === 403 && (await apiGet(API + '/count')).status === 403, '非管理者がAPIを直接呼んでも403');
 await page.goto(base + '/' + ROUTE); await page.reload(); await page.waitForSelector('#approval-box');
 check((await page.locator('#approval-box').innerText()).includes('管理者（全体管理者・担当管理者）の権限が必要です') && await page.locator('#approval-list').count() === 0, '非管理者には権限の案内だけを出す');
 for (const r of keptAdmins) run('INSERT INTO EventAdmins (EventId, UserId, GrantedAt) VALUES (?,?,?)', r.EventId, r.UserId, r.GrantedAt);
 asAdmin();

 // ---- メニューと件数 ----
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 await page.locator('#menu').click();
 await page.waitForFunction(() => document.getElementById('approval-count') && document.getElementById('approval-count').textContent === '4');
 check(await page.locator('#header-drawer a[href="' + ROUTE + '"]').count() === 1 && (await page.locator('#menu-tree .menu-l1').allInnerTexts()).some(t => t.includes('承認待ちボックス') && t.includes('4')), 'メニューに「承認待ちボックス」と件数4が並ぶ');
 const l1 = (await page.locator('#menu-tree .menu-l1').allInnerTexts()).map(t => t.trim());
 check(l1.findIndex(t => t.startsWith('承認待ちボックス')) === l1.findIndex(t => t.startsWith('サービス管理')) + 1, '承認待ちボックスはサービス管理の次にある');
 check((await apiGet(API + '/count')).json.count === 4, 'APIの件数は4');

 // ---- 一覧 ----
 await page.locator('#header-drawer a[href="' + ROUTE + '"]').click();
 await page.waitForSelector('#approval-list');
 const kinds = await page.locator('#approval-list > li').evaluateAll(l => l.map(x => x.dataset.kind));
 check(kinds.join() === 'recovery,deletion,invitation,deletion', '3種類が申請の古い順に並ぶ');
 check((await page.locator('#approval-total').innerText()) === '4件', '合計が出る');
 const D = page.locator('#approval-dialog');
 const openRow = async id => { await page.locator(`#approval-list .approval-open[data-id="${id}"]`).click(); await D.waitFor(); };
 const text = await page.locator('#approval-list').innerText();
 check(text.includes('申請から5日') && text.includes('本日申請') && text.includes('使わなくなったため'), '一覧には申請からの日数と、理由の冒頭だけが出る');
 check(await page.locator('#approval-list [data-decision], #approval-list input, #approval-list textarea').count() === 0 && await D.count() === 0, '一覧には判断の操作を出さず、押すまでモーダルは開かない（メールボックス型）');
 check(await page.locator('#approval-list b, #approval-list script').count() === 0 && text.includes('<b>一</b>'), '利用者の入力はHTMLとして解釈されない');
 const body = JSON.stringify((await apiGet(API)).json);
 check(!/@|hash|password|token/i.test(body), 'APIの応答にメール・ハッシュ・秘密値を含めない');

 // ---- モーダル：詳細 ----
 await openRow('c3333333-3333-3333-3333-333333333333');
 const itext = await D.innerText();
 check(itext.includes('招待人数 2人・有効期間 3日') && itext.includes('知人を招待したい') && await D.locator('[name=ApprovalComment]').count() === 1, '招待のモーダルに内容と、判断・コメントの入力がある');
 await page.keyboard.press('Escape');
 await D.waitFor({ state: 'detached' });
 check(await page.locator('#approval-list > li').count() === 4 && all("SELECT Status FROM InvitationRequests WHERE Id='c3333333-3333-3333-3333-333333333333'")[0].Status === 'Pending', 'Escで閉じても何も保存されない');
 await openRow('a1111111-1111-1111-1111-111111111111');
 check((await D.innerText()).includes('削除済みアカウント「旧アカウント」') && (await D.innerText()).includes('<script>x</script>') && await D.locator('script, b').count() === 0 && await D.locator('[data-decision="approve"]').isDisabled(), '復旧のモーダル：内容がそのまま文字で出て、承認は確認のチェックまで押せない');
 await D.locator('#approval-close').click(); await D.waitFor({ state: 'detached' });

 // ---- 削除の承認（メール送信器なし＝断られて何も変わらない） ----
 await openRow('b2222222-2222-2222-2222-222222222222');
 await D.locator('input[type=checkbox]').check();
 await D.locator('[data-decision=approve]').click();
 await D.locator('.approval-message:not([hidden])').waitFor();
 check((await D.locator('.approval-message').innerText()).length > 0 && await page.locator('#approval-list > li').count() === 4 && all("SELECT Status FROM AccountDeletionRequests WHERE Id='b2222222-2222-2222-2222-222222222222'")[0].Status === 'Pending', 'メールを送れない承認は断られ、モーダルのまま・一覧にも保存にも変化がない');
 await D.locator('#approval-close').click(); await D.waitFor({ state: 'detached' });

 // ---- 却下 ----
 await openRow('d4444444-4444-4444-4444-444444444444');
 await D.locator('[data-decision=reject]').click();
 await page.waitForFunction(() => document.querySelectorAll('#approval-list > li').length === 3 && !document.getElementById('approval-dialog'));
 check(all("SELECT Status FROM AccountDeletionRequests WHERE Id='d4444444-4444-4444-4444-444444444444'")[0].Status === 'Rejected' && (await page.locator('#approval-notice').innerText()).includes('却下'), '削除の却下はモーダルが閉じ、一覧から消えて保存される');
 await openRow('a1111111-1111-1111-1111-111111111111');
 await D.locator('[data-decision=reject]').click();
 await page.waitForFunction(() => document.querySelectorAll('#approval-list > li').length === 2 && !document.getElementById('approval-dialog'));
 check(all("SELECT Status FROM AccountRecoveryRequests WHERE Id='a1111111-1111-1111-1111-111111111111'")[0].Status === 'Rejected', '復旧の却下も一覧から消え、保存される');
 check((await page.locator('#approval-count').innerText()) === '2', 'メニューの件数が2へ減る');

 // ---- 招待の判断（モーダルで。コメント付き） ----
 await openRow('c3333333-3333-3333-3333-333333333333');
 await D.locator('[name=ApprovalComment]').fill('見送ります\u0007');
 await D.locator('[data-invitation-decide]').click();
 check((await D.locator('.approval-message').innerText()).includes('制御文字') && all("SELECT Status FROM InvitationRequests WHERE Id='c3333333-3333-3333-3333-333333333333'")[0].Status === 'Pending', '制御文字のコメントは送らず、保存も変わらない');
 await D.locator('[name=ApprovalDecision]').selectOption('Rejected');
 await D.locator('[name=ApprovalComment]').fill('今回は見送ります');
 await D.locator('[data-invitation-decide]').click();
 await page.waitForFunction(() => document.querySelectorAll('#approval-list > li').length === 1 && !document.getElementById('approval-dialog'));
 const row = all("SELECT Status, DecisionComment FROM InvitationRequests WHERE Id='c3333333-3333-3333-3333-333333333333'")[0];
 check(row.Status === 'Rejected' && row.DecisionComment === '今回は見送ります' && (await page.locator('#approval-notice').innerText()).includes('拒否'), '招待の拒否はコメントつきで保存され、一覧から消える');
 check((await page.locator('#approval-count').innerText()) === '1', 'メニューの件数が1へ減る');

 // ---- 直接リンク ----
 await page.goto(base + '/#/'); await page.goto(base + '/#/admin/approvals/deletion/b2222222-2222-2222-2222-222222222222'); await page.reload();
 await page.waitForSelector('#approval-list');
 await page.waitForSelector('#approval-dialog[open]');
 check((await page.locator('#approval-dialog').innerText()).includes('削除申請者') && await page.evaluate(() => location.hash === '#/admin/approvals/deletion/b2222222-2222-2222-2222-222222222222'), '直接リンクはその申請のモーダルを開く');
 await page.keyboard.press('Escape'); await page.locator('#approval-dialog').waitFor({ state: 'detached' });
 check(await page.evaluate(() => location.hash === '#/admin/approvals'), '閉じると一覧のURLへ戻る（再読み込みで開き直さない）');
 await page.goto(base + '/#/admin/approvals/deletion/00000000-0000-0000-0000-000000000000'); await page.reload();
 await page.waitForSelector('#approval-notice');
 check((await page.locator('#approval-notice').innerText()).includes('処理された'), '見つからない申請は処理済みの案内を出す');

 // ---- 旧置き場 ----
 await page.goto(base + '/#/admin/accounts'); await page.reload(); await page.waitForSelector('#admin-accounts-slot');
 check(await page.locator('#admin-deletion-slot, #admin-recovery-slot').count() === 0, 'ユーザー一覧に承認の枠を残さない');
 check(errors.length === 0, '画面の例外が0');
};
