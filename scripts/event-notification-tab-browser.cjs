'use strict';
// イベントの「あなたへの通知」タブ（T65 PR-4）の実ブラウザー検査。SEM_FOCUSED_EVENT_NOTIFICATIONS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト（GET/POST /api/ui/events/{id}/notification-settings、POST …/reset）を合成DB・仮想認証器のログイン（実暗号）で操作する。実DB・実鍵・実メール・実Push・実機は使わない。
// 検査専用の状態（新方式／旧方式イベント・版の競合）は合成DBへ node:sqlite だけで直接作る。通信失敗・結果不明は page.route で再現する。
// 確認できること／できないことは docs/ui/NOTIFICATION-EVENT-TAB-CONNECTION.ja.md の「UI接続（PR-4）」に記す。
const crypto = require('node:crypto');
const ME = 'synthetic-user', XA = 'nt-a';

async function body({ page, context, base, check, database, errors }) {
 console.log('あなたへの通知タブ: 表示条件（新方式のみ）・保存・既定に戻す・版の競合・結果不明の検証・保存値の確認（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a);
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const posts = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST' && /notification-settings/.test(u.pathname)) posts.push({ path: u.pathname, data: r.postData() || '' }); });
 let tokenText = null;
 const csrf = async () => { if (!tokenText) tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person'); await page.reload(); await page.waitForSelector('#signed-in-person');
 run('UPDATE AspNetUsers SET IsAdmin = 1, EmailConfirmed = 1 WHERE Id = ?', ME);
 run('INSERT OR IGNORE INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)', XA, '通知センチネル', 1, 0, 0, 1, 0, 0, 0, 0);
 const mkEvent = async title => {
  const editor = await apiGet('/api/ui/event-creation/editor');
  const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
  if (created.status() !== 200 && created.status() !== 201) throw Error('イベント作成に失敗 ' + created.status());
  return (await created.json()).id;
 };
 const E1 = await mkEvent('合成通知タブ一'), E2 = await mkEvent('合成通知タブ旧'), E3 = await mkEvent('合成通知タブ既定');
 run('DELETE FROM EventNotificationSettings WHERE EventId = ?', E2);          // 旧方式（行なし）
 run('DELETE FROM EventNotificationSettings WHERE EventId = ? AND UserId = ?', E3, ME); // 新方式で本人は行なし（既定に従う）
 check(get('SELECT COUNT(*) n FROM EventNotificationSettings WHERE EventId = ? AND UserId = ?', E1, XA).n === 1 && get('SELECT COUNT(*) n FROM EventNotificationSettings WHERE EventId = ?', E3).n >= 1, '合成データ: 新方式の行が作成時に入る');

 const TAB = '[data-ops-tab="my-notifications"]', PANE = '[data-ops-pane="my-notifications"]';
 const open = async (E, t) => { await page.goto(base + '/#/events/' + E); await page.waitForFunction(x => document.querySelector('.hero h1')?.textContent.includes(x) && document.querySelector('.event-tabs'), t); await page.waitForTimeout(200); };
 const openTab = async () => { await page.waitForSelector(TAB); await page.locator(TAB).click(); await page.waitForSelector('#my-notifications-body'); };
 const vals = () => page.evaluate(() => Object.fromEntries([...document.querySelectorAll('input[data-my]')].map(i => [i.dataset.my, i.checked])));
 const status = () => page.locator('#my-notification-status').textContent();
 const row = E => get('SELECT * FROM EventNotificationSettings WHERE EventId = ? AND UserId = ?', E, ME);

 // ---- 旧方式のイベントはタブなし ----
 await open(E2, '合成通知タブ旧'); await page.waitForTimeout(800);
 check(await page.locator(TAB).count() === 0, '旧方式（行なし）のイベントには「あなたへの通知」タブを出さない');

 // ---- 新方式・既定どおり ----
 await open(E1, '合成通知タブ一'); await openTab();
 check((await page.locator(TAB).textContent()) === 'あなたへの通知' && (await page.locator(TAB).getAttribute('aria-selected')) === 'true', 'タブが出て、選ぶと選択状態になる');
 const v0 = await vals();
 check(v0.pushOpening && v0.pushPreparation && !v0.pushPartStart && !v0.mailOpening && !v0.mailPreparation && !v0.mailPartStart, '既定: Push開催・曲準備がオン、曲開始とメールはオフ');
 check(/既定からコピー/.test(await page.locator('#my-notification-source').textContent()), '既定からコピーした旨を表示');
 check(await page.locator('#save-my-notifications').isDisabled() && await page.locator('#reset-my-notifications').isDisabled(), '変更なし・既定どおりなら保存と「デフォルトに戻す」は押せない');

 check((await apiGet('/api/ui/events/' + E1 + '/notification-settings')).partStartScope === 'PerSong', '応答に曲の開始通知の範囲（既定は曲単位）を含む。画面は範囲を変えず、保存でも省略する（PR-2で画面を足す）');
 // ---- 保存 ----
 await page.locator('#my-mail-Opening').check();
 check(await page.locator('#save-my-notifications').isEnabled(), '変更すると保存が押せる');
 await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 const r1 = row(E1);
 check(r1.MailOpening === 1 && r1.Version === 2, '保存: DBのメール開催がオン・版が+1');
 const p1 = JSON.parse(posts[posts.length - 1].data);
 check(Object.keys(p1).sort().join(',') === 'expectedVersion,mailOpening,mailPartStart,mailPreparation,pushOpening,pushPartStart,pushPreparation' && !('partStartScope' in p1) && p1.expectedVersion === 1 && p1.mailOpening === true, '保存のPOSTは7項目（版＋6つの真偽）');
 check(await page.locator('#reset-my-notifications').isEnabled(), '既定と違えば「デフォルトに戻す」が押せる');

 // ---- 既定に戻す（確認つき） ----
 await page.locator('#reset-my-notifications').click();
 await page.waitForSelector('#my-reset-confirm');
 check(/メールの開催|開催のメール/.test(await page.locator('#my-reset-confirm').textContent()), '戻す前に変わる項目を示す');
 await page.locator('#cancel-reset-my').click();
 check(await page.locator('#my-reset-confirm').count() === 0 && row(E1).MailOpening === 1, 'やめるとそのまま（POSTなし）');
 const nBefore = posts.length;
 await page.locator('#reset-my-notifications').click(); await page.waitForSelector('#confirm-reset-my'); await page.locator('#confirm-reset-my').click();
 await page.waitForFunction(() => /既定に戻しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 const r2 = row(E1);
 check(posts.length === nBefore + 1 && JSON.parse(posts[posts.length - 1].data) && Object.keys(JSON.parse(posts[posts.length - 1].data)).join() === 'expectedVersion' && r2.MailOpening === 0 && r2.PushOpening === 1 && r2.Version === 3, '戻す: 版だけ送り、既定の値へ戻る（版+1）');

 // ---- 版の競合 ----
 await page.locator('#my-push-PartStart').check();
 run('UPDATE EventNotificationSettings SET Version = Version + 1, MailPreparation = 1 WHERE EventId = ? AND UserId = ?', E1, ME);
 await page.locator('#save-my-notifications').click();
 await page.waitForSelector('#reopen-my-notifications');
 check(/他の操作で更新/.test(await status()) && await page.locator('#my-push-PartStart').isChecked() && row(E1).PushPartStart === 0, '競合: 入力中の内容を残し、保存せず「開き直す」を出す');
 await page.locator('#reopen-my-notifications').click();
 await page.waitForFunction(() => document.querySelector('#my-mail-Preparation')?.checked === true);
 check(!(await page.locator('#my-push-PartStart').isChecked()) && await page.locator('#reopen-my-notifications').count() === 0, '開き直すと最新の値に置き換わる');

 // ---- 結果不明（応答が届かない） ----
 let mode = 'drop';
 await page.route('**/api/ui/events/*/notification-settings', async route => {
  if (route.request().method() !== 'POST' || !mode) return route.fallback();
  if (mode === 'drop') return route.abort('failed');          // サーバーへ届かない
  const r = await route.fetch(); await route.abort('failed'); // サーバーは反映したが応答が届かない
 });
 const n0 = posts.length;
 await page.locator('#my-push-PartStart').check(); await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /結果を確認できませんでした/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 await page.waitForTimeout(500);
 check(row(E1).PushPartStart === 0 && (await page.locator('#my-push-PartStart').isChecked()), '届かない: 失敗とも成功とも言わず、入力は残る');
 check(posts.filter((_, i) => i >= n0).length <= 1, '自動で再送しない（POSTは1回まで）');
 mode = 'lost';
 await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 check(row(E1).PushPartStart === 1, '反映済みで応答だけ失われた場合は、読み直して一致を確認して成功にする');
 mode = null;

 // ---- 曲開始通知の対象（曲単位／全曲一括） ----
 check(await page.locator('#my-scope-PerSong').isChecked() && !(await page.locator('#my-scope-All').isChecked()), '対象は既定で「曲ごとに選ぶ」');
 await page.locator('#my-push-PartStart').uncheck(); if (await page.locator('#my-mail-PartStart').isChecked()) await page.locator('#my-mail-PartStart').uncheck();
 await page.locator('#my-scope-All').check();
 check(await page.locator('#save-my-notifications').isEnabled() && await page.locator('#my-scope-warn').count() === 1 && /どちらもオフ/.test(await page.locator('#my-scope-box').textContent()), '全曲一括を選ぶと保存が押せ、曲開始のPush・メールがどちらもオフなら何も届かない旨を出す');
 await page.locator('#my-push-PartStart').check();
 check(await page.locator('#my-scope-warn').count() === 0, '曲開始のPushをオンにすると警告は消える');
 const nS = posts.length;
 await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 const rS = row(E1), pS = JSON.parse(posts[posts.length - 1].data);
 check(posts.length === nS + 1 && pS.partStartScope === 'All' && rS.PartStartScope === 'All' && rS.PartStartScopeArmedAt > 0 && rS.PushPartStart === 1 && await page.locator('#my-scope-All').isChecked(), '保存: 範囲を送り（8項目）、DBは All・切替時刻つき');
 await page.locator('#my-mail-Preparation').check().catch(() => {});
 const nT = posts.length;
 await page.locator('#my-mail-Opening').check(); await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 check(!('partStartScope' in JSON.parse(posts[posts.length - 1].data)) && posts.length === nT + 1 && row(E1).PartStartScopeArmedAt === rS.PartStartScopeArmedAt, '範囲を変えない保存は範囲を送らず、切替時刻も動かない');
 await page.locator('#reset-my-notifications').click(); await page.waitForSelector('#confirm-reset-my'); await page.locator('#confirm-reset-my').click();
 await page.waitForFunction(() => /既定に戻しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 check(row(E1).PartStartScope === 'PerSong' && row(E1).PartStartScopeArmedAt === null && await page.locator('#my-scope-PerSong').isChecked(), '「デフォルトに戻す」は対象も「曲ごとに選ぶ」へ戻す');
 // 全曲一括の間、曲ごとの指定のAPIは409（通知管理の画面の文言は NOTIFICATIONS の検査）。
 await page.locator('#my-scope-All').check(); await page.locator('#my-push-PartStart').check(); await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 // ---- 本人の行がない新方式 ----
 await open(E3, '合成通知タブ既定'); await openTab();
 check(/あなたの既定に従っています/.test(await page.locator('#my-notification-source').textContent()) && await page.locator('#reset-my-notifications').isDisabled(), '行なしは「既定に従っている」と表示（まだ保存していない）');
 check(get('SELECT COUNT(*) n FROM EventNotificationSettings WHERE EventId = ? AND UserId = ?', E3, ME).n === 0, '表示しただけでは行を作らない');
 await page.locator('#my-mail-PartStart').check(); await page.locator('#save-my-notifications').click();
 await page.waitForFunction(() => /保存しました/.test(document.querySelector('#my-notification-status')?.textContent || ''));
 check(row(E3)?.MailPartStart === 1 && row(E3).Version === 1 && row(E3).CopiedFromDefaultAt === null, '行なしからの保存は版1で新規作成（コピー時刻なし）');

 // ---- 端末への保存・例外 ----
 const keys = await page.evaluate(() => [...Object.keys(localStorage), ...Object.keys(sessionStorage)]);
 check(keys.every(k => k === 'sem-event-tabs-v1'), 'Web Storageには選択タブの記憶以外を保存しない');
 check(errors.length === 0, 'ページ例外なし');
}

module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(通知タブ) 状態=' + await pick('#my-notification-status') + ' / 出典=' + await pick('#my-notification-source') + ' / URL=' + page.url().replace(/\/events\/[^/]+/, '/events/…'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
