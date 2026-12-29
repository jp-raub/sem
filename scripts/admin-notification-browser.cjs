'use strict';
// 管理者向け通知の設定画面（#/admin/admin-notifications）の実ブラウザー検査。SEM_FOCUSED_ADMIN_NOTIFICATIONS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホストを合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実SMTP・実メール・実機は使わない（メールもPushも1件も送らない）。
// 対象API：GET／POST /api/ui/administration/admin-notifications。配信そのもの（メール・Push）は tests/Sem.Notification.Checks で確かめる（ここでは画面の選択と保存だけ）。
// 確認できること／できないことは docs/ui/ADMIN-NOTIFICATION-CONNECTION.ja.md に記す（CI・実機・公開環境・人の受入は未確認）。
const ME = 'synthetic-user';
const API = '/api/ui/administration/admin-notifications';
const ROUTE = '#/admin/admin-notifications';
const KIND = 'InvitationRequested';

module.exports = async function (args) {
 const { page, context, base, check, database, errors, demoBase } = args;
 // 修正事項にない画面部品（管理者向け通知の受け取り設定）は既定で非表示。機能の検査のためだけに表示する
 await context.addInitScript(() => { const f = () => { if (document.documentElement) document.documentElement.dataset.showUnlisted = ''; }; f(); document.addEventListener('DOMContentLoaded', f); });
 console.log('管理者向け通知の設定画面: 入口・既定値・保存・版の競合・権限');
 page.setDefaultTimeout(15000);
 await page.setViewportSize({ width: 1440, height: 900 });
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const all = (q, ...a) => sql.prepare(q).all(...a);
 const asAdmin = () => run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const asNormal = () => run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const posts = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && u.pathname === API) posts.push(r.postData()); });
 const apiGet = () => page.evaluate(async p => { const r = await fetch(p, { credentials: 'same-origin' }); return { status: r.status, json: await r.json().catch(() => null) }; }, API);
 const apiPost = data => page.evaluate(async ([p, b]) => { const t = (await (await fetch('/api/auth/csrf')).json()).token; const r = await fetch(p, { method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': t }, body: JSON.stringify(b) }); return { status: r.status, json: await r.json().catch(() => null) }; }, [API, data]);
 const visit = async () => { await page.goto(base + '/#/'); await page.goto(base + '/' + ROUTE); await page.reload(); await page.waitForSelector('#admin-notifications'); };
 const ready = () => page.waitForSelector('#admin-notifications-table');
 const box = ch => page.locator(`#admin-notifications-table input[data-kind="${KIND}"][data-channel="${ch}"]`);
 const prefs = () => all('SELECT Kind, MailEnabled, PushEnabled, Version FROM AdminNotificationPreferences WHERE UserId = ?', ME);

 // ---- demo：製品APIを持たない ----
 {
  const api = await context.request.get(demoBase + API);
  check([404, 405].includes(api.status()), 'demo配置では管理者向け通知のAPIが存在しない');
 }

 // ---- 非管理者 ----
 asNormal();
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 check(await page.locator('#header-drawer a[href="' + ROUTE + '"]').count() === 0, '非管理者のメニューに「管理者向け通知の設定」を出さない');
 await page.goto(base + '/' + ROUTE); await page.reload(); await page.waitForSelector('#app [role=alert]');
 check((await page.locator('#app').innerText()).includes('全体管理者の権限が必要です') && await page.locator('#admin-notifications-table').count() === 0, '非管理者には権限の案内だけを出す');
 check((await apiGet()).status === 403 && (await apiPost({ changes: [] })).status === 403, '非管理者がAPIを直接呼んでも403');
 asAdmin();

 // ---- 入口・既定値 ----
 await page.goto(base + '/#/'); await page.reload(); await page.waitForSelector('#signed-in-person');
 await page.goto(base + '/#/admin/notifications'); await page.waitForSelector('#header-drawer a.menu-l3', { state: 'attached' });
 check((await page.locator('#header-drawer a.menu-l3').allTextContents()).filter(t => t === '管理者向け通知内容').length === 1, '通知設定のページを開くと、メニューに「管理者向け通知内容」が出る');
 if (await page.locator('#header-drawer').isHidden()) await page.locator('#menu').click(); await page.locator('#header-drawer a.menu-l3', { hasText: '管理者向け通知内容' }).click();
 await ready();
 check(await page.evaluate(() => location.hash === '#/admin/notifications?f=admin-messages') && await page.locator('#admin-notifications').count() === 1, '項のクリックで通知設定の枠へ移る');
 const api = await apiGet();
 check(api.status === 200 && api.json.items.some(i => i.kind === KIND && i.version === 0 && i.isDefault && !i.mail && i.push), 'API：未設定は版0・既定（メールなし・プッシュあり）');
 check(!(await box('mail').isChecked()) && await box('push').isChecked(), '画面：既定はメールがオフ・プッシュがオン');
 check(await page.locator('#admin-notifications-table tbody tr').count() === api.json.items.length, '一覧の行数はAPIの種類数と同じ');
 check(await page.locator('#admin-notifications-save').isDisabled() && await page.locator('#admin-notifications-states li').count() === 4, '変更がないうちは保存できず、状態の案内が4行ある');
 check((await page.locator('#admin-notifications').innerText()).includes('常に届く'), '受信箱は常に届くと示す');

 // ---- 保存 ----
 await box('mail').check();
 check(await page.locator('#admin-notifications-save').isEnabled(), '選ぶと保存が押せる');
 await page.locator('#admin-notifications-cancel').click();
 check(!(await box('mail').isChecked()) && await page.locator('#admin-notifications-save').isDisabled(), '「変更を取り消す」で元に戻る');
 await box('mail').check(); await box('push').uncheck();
 const p0 = posts.length;
 await page.locator('#admin-notifications-save').click();
 await page.waitForSelector('#admin-notifications-message.notice');
 const saved = prefs();
 check(saved.length === 1 && saved[0].Kind === KIND && saved[0].MailEnabled === 1 && saved[0].PushEnabled === 0 && saved[0].Version === 1, '保存すると本人の行が1つできる（版1）');
 check(posts.length === p0 + 1 && JSON.parse(posts[p0]).changes.length === 1, '送ったのは変更した種類だけ');
 await page.reload(); await ready();
 check(await box('mail').isChecked() && !(await box('push').isChecked()), '開き直しても保存した内容が出る');

 // ---- 版の競合 ----
 run('UPDATE AdminNotificationPreferences SET MailEnabled = 0, PushEnabled = 1, Version = Version + 1 WHERE UserId = ?', ME); // 別の画面で変更された
 await box('mail').uncheck();
 await page.locator('#admin-notifications-save').click();
 await page.waitForSelector('#admin-notifications-message.error');
 check((await page.locator('#admin-notifications-message').innerText()).includes('ほかの操作') && await page.locator('#admin-notifications-reload').count() === 1, '古い版での保存は409の案内と再読み込みを出す');
 check(prefs()[0].Version === 2 && prefs()[0].MailEnabled === 0, '競合のとき上書きしない');
 await page.locator('#admin-notifications-reload').click(); await ready();
 check(!(await box('mail').isChecked()) && await box('push').isChecked(), '再読み込みで最新の内容になる');

 // ---- API ----
 check((await apiPost({ changes: [{ kind: 'no-such', mail: true, push: true, expectedVersion: 0 }] })).status === 400, '未知の種類は400');
 check((await apiPost({ changes: [{ kind: KIND, mail: true, push: true, expectedVersion: 99 }] })).status === 409, '版違いは409');
 check((await apiPost({ changes: [], extra: 1 })).status === 400, '余分な項目は400');
 const body = JSON.stringify((await apiGet()).json);
 check(!/@|endpoint|p256dh|vapid/i.test(body.replace(/mailAvailable/g, '')), '応答にメールアドレス・端末の鍵・設定値を含めない');
 check(errors.length === 0, '画面の例外が0');
 await require('./approvals-browser.cjs')(args); // 承認待ちボックス（同じ段で確かめる）
};
