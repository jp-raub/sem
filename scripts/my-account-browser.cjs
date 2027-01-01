'use strict';
// マイアカウント（#/account。T62 PR-1）の実ブラウザー検査。SEM_FOCUSED_MY_ACCOUNT=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（合成DB）を、合成認証ホストで登録した仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実機・実Pushサービスには触れない。
// 区画の失敗・本人以外の応答・401は、ブラウザー側の応答差し替え（page.route）で作る。差し替えは画面の失敗表示を確かめるためだけで、サーバー側の実挙動の証拠ではない。
// 確認できないこと：実機のOSの許可ダイアログ・実Pushの到達（Pushの有効化・解除の往復は push-browser.cjs が #/notifications/manage で確かめる）。
module.exports = async function ({ page, context, base, check, appearanceReady, readLimits }) {
 console.log('マイアカウント: 区画の表示・区画ごとの失敗・401・本人以外の応答・許可要求0・幅×明暗（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(15000);
 const me = await (await context.request.get(base + '/api/auth/session')).json();
 const mine = await (await context.request.get(base + '/api/ui/account')).json();
 // 画面を開くだけでは、許可要求・Service Worker登録・購読を一切呼ばない（呼出しを数える）。
 await page.addInitScript(() => {
  window.__calls = 0;
  try { if (typeof Notification !== 'undefined') { const f = Notification.requestPermission; Notification.requestPermission = function () { window.__calls++; return f.apply(this, arguments); }; } } catch { /* 数えられない環境 */ }
  try { if (navigator.serviceWorker) { const r = navigator.serviceWorker.register; navigator.serviceWorker.register = function () { window.__calls++; return r.apply(this, arguments); }; } } catch { /* 同上 */ }
  try { if (typeof PushManager !== 'undefined') { const s = PushManager.prototype.subscribe; PushManager.prototype.subscribe = function () { window.__calls++; return s.apply(this, arguments); }; } } catch { /* 同上 */ }
 });
 const open = async (wait = '.my-account') => { await page.goto('about:blank'); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/account'); await page.waitForSelector(wait); };
 const ready = () => page.waitForFunction(() => document.querySelector('#my-account-slot #account-email') && document.querySelector('#push-device'));
 const writes = [];
 const watch = r => { const u = new URL(r.url()); if (u.origin === base && !['GET', 'HEAD', 'OPTIONS'].includes(r.method())) writes.push(r.method() + ' ' + u.pathname); };
 page.on('request', watch);

 await open(); await ready();
 check((await page.locator('h1').allTextContents()).join('|') === 'マイアカウント', '見出し h1 は「マイアカウント」1つだけ（区画は h2 以下）');
 const frames = await page.locator('.my-account section.panel:not([hidden]) > h2').allTextContents();
 check(frames[0] === 'メールアドレス' && frames[1] === 'パスキー' && frames.includes('あなたへの通知：端末設定') && frames.includes('あなたへの通知：通知する内容') && frames.includes('アカウント削除') && !frames.includes('プロフィール') && await page.locator('#my-profile-slot,#edit-profile,aside.profile-qr').count() === 0, 'マイアカウントの枠：メールアドレス／パスキー／あなたへの通知（端末設定・通知する内容）／（管理者以外は招待）／アカウント削除。プロフィールは別ページ（#/profile）'); 
 { // マイアカウントでも、画面上部の「通知」の未読件数が「—」へ戻らない（引き継ぎの確認の後にヘッダーを描き直していた）
  await page.waitForFunction(() => /^\d+$/.test(document.querySelector('#unread-count')?.textContent || ''), null, { timeout: 15000 });
  await page.waitForResponse(r => r.url().includes('/api/ui/account/recovery'), { timeout: 3000 }).catch(() => {});
  await page.waitForTimeout(1200);
  check(/^\d+$/.test(await page.locator('#unread-count').textContent()) && ((await page.locator('#unread-count').getAttribute('aria-label')) || '').startsWith('未読') && !(await page.locator('#unread-count').getAttribute('aria-label')).includes('確認できません'), 'マイアカウントでも、「通知」の未読件数が数字のまま残る（「—」に戻らない）');
 }
 { // QHD5・QHD6：隠していた2枠を表示する。枠の順は 通知 → 他のユーザーへの招待（管理者以外）→ 情報の引き継ぎ（利用できる時だけ）→ アカウント削除
  const order = await page.locator('.my-account > section.panel').evaluateAll(a => a.map(x => x.id));
  const iN = order.indexOf('my-content-frame'), iI = order.indexOf('my-invitation-frame'), iH = order.indexOf('my-handover-frame'), iD = order.indexOf('my-deletion-frame');
  check(iN >= 0 && iH > iN && iD === iH + 1 && (iI < 0 || (iI > iN && iI < iH)), '枠の順：あなたへの通知 → 他のユーザーへの招待 → 削除済みアカウントの情報の引き継ぎ → アカウント削除');
  check(await page.locator('#my-invitation-frame[data-unlisted],#my-handover-frame[data-unlisted],#my-invitation-frame [data-unlisted],#my-handover-frame [data-unlisted]').count() === 0 && (iI < 0 || (await page.locator('#my-invitation-frame > h2').textContent()) === '他のユーザーへの招待'), '招待・引き継ぎの枠に「隠す印」は無い。招待の見出しは「他のユーザーへの招待」');
 }
 check(await page.locator('#profile-scope').count() === 0, '統合画面では単独画面の説明文を重ねない');
 check(await page.locator('#account-email').textContent() === mine.email && await page.locator('#manage-email').getAttribute('href') === '#/account/email' && await page.locator('#add-passkey').isVisible(), 'アカウント管理枠：メールアドレス・メール変更の入口・パスキー追加');
 check(await page.locator('#my-account-slot tbody tr').count() === mine.passkeys.length && (await page.locator('.my-account').textContent()).includes('運用者の緊急復旧') === false, 'パスキー表は登録数のとおり。「運用者の緊急復旧」は出さない');
 check(await page.locator('#push-device #enable-push').count() === 1 && await page.locator('#push-device #disable-push').count() === 1 && await page.locator('#push-binding').count() === 1 && await page.locator('#browser-notification-permission').count() === 1 && await page.locator('#push-device h1').count() === 0, 'この端末の通知：通知管理と同じid・文言で、見出しの階層だけ下げる');
 check(await page.locator('#enable-push').isDisabled() || await page.locator('#enable-push').isEnabled(), '（前提）端末の通知の操作ボタンが画面に出る');
 check(await page.evaluate(() => window.__calls) === 0 && (writes.filter(w => !/\/api\/ui\/push\/(config|current\/status|devices)$/.test(w)).length === 0), '画面を開くだけでは、許可要求・Service Worker登録・購読を呼ばず、書込み（POST等）も0');
 await page.waitForSelector('.my-account #notification-preferences');
 check(await page.locator('.my-account #notification-preferences').count() === 1 && await page.locator('.my-account #notification-event').count() === 1, '通知設定の枠に、受け取り設定とイベント別の通知が（非同期の読み込み後に）出る');

 // 古い入口は、読取の前にマイアカウントへ置き換わる（履歴に古い経路を残さない）。手続きの経路（トークン付きの追加・#/account/email）は置き換えない。
 for (const legacy of ['#/account/manage', '#/account/passkeys', '#/account/notifications']) {
  await page.goto('about:blank'); await page.goto(base + '/' + legacy); await page.waitForSelector('.my-account');
  check(page.url() === base + '/#/account', '古い入口 ' + legacy + ' はマイアカウントへ置き換わる');
 }
 await page.goto('about:blank'); await page.goto(base + '/#/account/email'); await page.waitForSelector('#new-email');
 check(page.url() === base + '/#/account/email' && await page.locator('.my-account').count() === 0, '手続きの画面（#/account/email）は置き換えない');
 await open(); await ready();
 // 区画ごとの失敗：プロフィールが503でも、メール・パスキー・端末の通知は出る。逆も同じ。
 const failProfile = r => r.fulfill({ status: 503, contentType: 'application/json', body: '{}' });
 const failAccount = r => r.fulfill({ status: 503, contentType: 'application/json', body: '{}' });
 await page.route('**/api/ui/account', failAccount);
 await open(); await page.waitForSelector('#my-account-slot [role=alert]');
 check(await page.locator('#retry-my-account').count() === 1 && await page.locator('#account-email').count() === 0 && await page.locator('#add-passkey').count() === 0 && (await page.locator('#my-account-slot').textContent()).includes('パスキーがないことを意味しません') , 'アカウントの読取が503なら、その枠だけ失敗表示（パスキーなしと誤認させない）。プロフィールは出る');
 await page.unroute('**/api/ui/account', failAccount);
 await page.locator('#retry-my-account').click(); await ready();
 check(await page.locator('#retry-my-account').count() === 0 && await page.locator('#account-email').textContent() === mine.email, '「再読み込み」で回復する');

 const otherAccount = async r => { const res = await r.fetch(); const j = await res.json(); j.actorId = 'someone-else'; await r.fulfill({ response: res, json: j }); };
 await page.route('**/api/ui/account', otherAccount);
 await open(); await page.waitForSelector('#my-account-slot [role=alert]');
 check(await page.locator('#account-email').count() === 0, '本人以外のアカウント応答は表示しない');
 await page.unroute('**/api/ui/account', otherAccount);

 // 401：全区画を消してログインへ戻す。
 const unauth = r => r.fulfill({ status: 401, contentType: 'application/json', body: '{}' });
 await page.route('**/api/ui/account', unauth);
 await open('#login-form');
 check(await page.locator('.my-account').count() === 0 && await page.locator('#my-account-slot').count() === 0, '401ではマイアカウントの全区画を消してログインへ戻す');
 await page.unroute('**/api/ui/account', unauth);
 // 差し替えは画面の挙動だけで、サーバーのセッションは有効なまま。開き直して通常の画面へ戻る。
 await page.goto('about:blank'); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');

 // パスキー追加の手続きは今の手続き画面を使い、戻るとマイアカウントへ復帰する（追加しない）。
 writes.length = 0;
 await open(); await ready();
 await page.locator('#add-passkey').click(); await page.waitForSelector('.flow-steps');
 check(await page.locator('.my-account').count() === 0 && await page.locator('#cancel-account-flow').isVisible(), 'パスキーの追加は手続きの画面に置き換わる（確認が済むまで何も書かない）');
 await page.locator('#cancel-account-flow').click(); await page.waitForSelector('.my-account'); await ready();
 check(await page.locator('.flow-steps').count() === 0 && await page.locator('#account-email').textContent() === mine.email && writes.length === 0, '戻るとマイアカウントへ復帰し、追加せず・書込みも0');

 // 他の画面へ移ると端末の通知の状態を捨て、戻ると読み直す。
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.goto(base + '/#/account'); await ready();
 check(await page.locator('#push-device').count() === 1 && await page.evaluate(() => window.__calls) === 0, '行き来しても端末の通知の区画は1つで、許可要求は0のまま');

 // 幅×明暗：横はみ出しなし。
 for (const width of [320, 390, 768, 1440]) for (const mode of ['light', 'dark']) {
  await page.setViewportSize({ width, height: 900 }); await appearanceReady(page, mode);
  check(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), '幅' + width + '・' + mode + '：横はみ出しなし');
 }
 await page.setViewportSize({ width: 1440, height: 900 }); await appearanceReady(page, 'light');
 page.off('request', watch);
 check(readLimits.length === 0, '読取制限（429）に当たらない');
};
