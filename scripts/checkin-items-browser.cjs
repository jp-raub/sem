'use strict';
// チェックイン項目と確認の流れ（チェックインタブ・イベント管理タブ）の実ブラウザー検査。SEM_FOCUSED_CHECKIN_ITEMS=1 で product-authentication-browser.cjs から呼ぶ。
// 実製品ホスト・合成DB・仮想認証器のログイン（実暗号）。実DB・実鍵・実メール・実機・実カメラは使わない。参加者の状態は合成DBへ node:sqlite だけで作る。
const crypto = require('node:crypto');
const NAME = '合成チェックイン項目センチネル';
const ME = 'synthetic-user', XB = 'ci-b';
const ITEM1 = '名札を渡す', ITEM2 = '<b>参加費</b>を確認する';
const tokenOf = () => crypto.randomBytes(32).toString('base64url');
const hashOf = t => crypto.createHash('sha256').update('event-checkin-qr:' + t).digest('hex').toUpperCase();

async function body({ page, context, base, check, database }) {
 const startedAt = Date.now(), lap = label => console.log('  （' + label + ' ' + Math.round((Date.now() - startedAt) / 1000) + '秒）');
 console.log('チェックイン項目: イベント管理で編集→参加者に表示・確認→管理者に確認状況→項目変更で再確認（実製品ホスト・合成DB・仮想認証器）');
 page.setDefaultTimeout(20000);
 const { DatabaseSync } = require('node:sqlite');
 const sql = new DatabaseSync(database);
 sql.exec('PRAGMA busy_timeout=5000');
 const get = (q, ...a) => sql.prepare(q).get(...a), rows = (q, ...a) => sql.prepare(q).all(...a), run = (q, ...a) => sql.prepare(q).run(...a);
 const posts = [];
 context.on('request', r => { const u = new URL(r.url()); if (u.origin === base && r.method() === 'POST') posts.push({ path: u.pathname, data: r.postData() || '' }); });
 let tokenText = null;
 const csrf = async () => { tokenText = await (await context.request.get(base + '/api/auth/csrf')).text(); return JSON.parse(tokenText).token; };
 const apiPost = async (path, data) => context.request.post(base + path, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async path => (await context.request.get(base + path)).json();

 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const editor = await apiGet('/api/ui/event-creation/editor');
 const created = await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title: NAME, scheduledDate: '2031-06-01T19:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] });
 const E = (await created.json()).id;
 const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
 const t = await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [{ key: 'k0', kind: 'Song', title: 'A', artist: '', performanceSeconds: 180, prepSeconds: 60, icon: null, parts: [D['Vo']] }], deleted: [] });
 if (t.status() !== 200) throw Error('タイムテーブルの用意に失敗 ' + t.status());
 const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
 const ph = await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 2, activateAt: null, deactivateAt: null }], deleted: [] });
 if (ph.status() !== 200) throw Error('フェーズの用意に失敗 ' + ph.status());
 run("INSERT INTO AspNetUsers (Id, DisplayName, Enabled, IsAdmin, Bootstrap, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (?,?,?,?,?,?,?,?,?,?)", XB, '花子', 1, 0, 0, 1, 0, 0, 0, 0);
 run("INSERT INTO UserProfiles (UserId, CallName, Icon, Reading, RowVersion, SocialJson) VALUES (?,?,?,?,0,'[]')", XB, '花子', '🎵', 'ハナコ');
 run('UPDATE SongParts SET AssignedUserId = ?, PhaseId = ? WHERE Id = (SELECT p.Id FROM SongParts p JOIN Songs s ON s.Id = p.SongId WHERE p.EventId = ? AND s.Title = ?)', ME, (await apiGet('/api/ui/events/' + E)).phaseId, E, 'A');
 run('INSERT OR IGNORE INTO EventSpectators (EventId, UserId, RegisteredAt, RegisteredBy) VALUES (?,?,?,?)', E, XB, '2031-01-01T00:00:00.000Z', XB);
 const TK = { me: tokenOf(), b: tokenOf() };
 run('INSERT INTO EventParticipantQrs (EventId, UserId, RowVersion, TokenHash, ProtectedToken) VALUES (?,?,?,?,?)', E, ME, 1, hashOf(TK.me), 'PROTECTED_SENTINEL');
 run('INSERT INTO EventParticipantQrs (EventId, UserId, RowVersion, TokenHash, ProtectedToken) VALUES (?,?,?,?,?)', E, XB, 1, hashOf(TK.b), 'PROTECTED_SENTINEL');
 lap('準備');

 const open = async () => { await page.goto(base + '/#/events/' + E); await page.reload(); await page.waitForFunction(t => document.querySelector('.hero h1')?.textContent.includes(t) && document.querySelector('.event-tabs'), NAME); await page.waitForTimeout(150); };
 const tab = k => page.locator('[data-event-tab="' + k + '"]').click();
 const P = '#event-checkin-items';

 // ---- イベント管理：項目の編集 ----
 await open(); await tab('manage');
 await page.waitForSelector(P + ' [data-empty]');
 check(await page.locator(P + ' [data-act="save"]').isDisabled(), '変更前は保存ボタンを押せない（右下に常に出す）');
 await page.locator(P + ' [data-act="add"]').click(); await page.locator(P + ' [data-f="text"]').nth(0).fill(ITEM1);
 await page.locator(P + ' [data-act="add"]').click(); await page.locator(P + ' [data-f="text"]').nth(1).fill(ITEM2);
 check(await page.locator(P + ' [data-act="save"]').isEnabled(), '変更すると保存ボタンが押せる');
 await page.locator(P + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#event-checkin-items [data-notice]')?.textContent.includes('保存しました'));
 const saved = rows('SELECT Text FROM EventCheckinItems WHERE EventId = ? ORDER BY SortOrder', E).map(r => r.Text);
 check(saved.join('|') === ITEM1 + '|' + ITEM2, '保存した項目が並びどおりDBへ入る');
 check(posts.some(p => p.path === '/api/ui/events/' + E + '/checkin-items' && 'expectedVersion' in JSON.parse(p.data)), '保存は expectedVersion と items を送る');
 lap('イベント管理');

 // ---- 参加者：QRが読まれる前は確認事項を出さない ----
 await open(); await tab('checkin');
 await page.waitForSelector('#my-checkin-qr');
 await page.waitForTimeout(600);
 check(await page.locator('[data-checkin-confirm]').count() === 0, 'QRの読取り前は確認事項を出さない');
 // 管理者が自分のQRと花子のQRを読む
 for (const k of ['me', 'b']) { const r = await apiPost('/api/ui/events/' + E + '/checkin/reads', { operationId: crypto.randomUUID(), token: TK[k] }); check(r.status() === 200, '合成QRの読取り（' + k + '）が記録される'); }
 await open(); await tab('checkin');
 await page.waitForSelector('#checkin-self [data-checkin-confirm]');
 const itemsShown = await page.locator('#checkin-self [data-checkin-confirm] li').allTextContents();
 check(itemsShown.join('|') === ITEM1 + '|' + ITEM2 && await page.evaluate(() => !document.querySelector('#checkin-self [data-checkin-confirm] b')), '参加者に確認事項が出る（HTMLは文字として表示）');
 // 管理者の表示：未確認
 await page.waitForSelector('.checkin-panel [data-checkin-admin] tbody tr');
 const adminRows = async () => page.locator('.checkin-panel [data-checkin-admin] tbody tr').evaluateAll(trs => trs.map(r => r.innerText.replace(/\s+/g, ' ').trim()));
 check((await adminRows()).every(r => r.includes('未確認')) && (await adminRows()).length === 2, '管理者の確認状況は、読み取った2人とも未確認');
 // 確認する
 await page.locator('#checkin-self [data-act="confirm"]').click();
 await page.waitForSelector('#checkin-self [data-confirmed]');
 const row = get('SELECT ItemsHash FROM EventCheckinConfirmations WHERE EventId = ? AND UserId = ?', E, ME);
 check(!!row && posts.some(p => /checkin-confirmation$/.test(p.path) && JSON.parse(p.data).itemsHash === row.ItemsHash), '確認はDBへ記録され、項目のハッシュだけを送る');
 await open(); await tab('checkin');
 await page.waitForSelector('.checkin-panel [data-checkin-admin] tbody tr');
 await page.waitForFunction(() => /確認済み/.test(document.querySelector('.checkin-panel [data-checkin-admin]')?.textContent || ''));
 const after = await adminRows();
 check(after.some(r => r.includes('確認済み')) && after.some(r => r.includes('花子') && r.includes('未確認')), '管理者の表示は、確認した人が確認済み・花子は未確認のまま');
 check(await page.locator('#checkin-self [data-act="confirm"]').count() === 0, '確認済みの参加者には確認ボタンを出さない');
 lap('確認');

 // ---- 管理者のQR読取りの確認モーダル：確認事項と、参加者が確認したかどうか ----
 const scanFor = async token => {
  await page.locator('#scan-checkin').click();
  await page.waitForFunction(() => document.querySelector('#dialog').open && document.querySelector('#scan-token'));
  await page.locator('#scan-token').fill(token); await page.locator('#modal-submit').click();
  try { await page.waitForFunction(() => document.querySelector('#dialog-title')?.textContent === 'QR読取り・受付対応の確認' && document.querySelector('[data-checkin-modal]:not([hidden]) [data-confirm-state]')); } catch (e) { console.log('診断(確認モーダル) ' + (await page.locator('#dialog').innerText().catch(() => '?')).replace(/\s+/g, ' ').slice(0, 400) + ' / html=' + (await page.locator('[data-checkin-modal]').evaluate(n => n.outerHTML.slice(0, 200)).catch(() => 'なし'))); throw e; }
  return page.locator('[data-checkin-modal]').innerText();
 };
 const closeDlg = async () => { await page.evaluate(() => document.querySelector('#dialog').open && document.querySelector('#dialog').close()); await page.waitForFunction(() => !document.querySelector('#dialog').open); };
 const tB = await scanFor(TK.b);
 check(tB.includes(ITEM1) && tB.includes('まだ確認していません') && tB.includes('受付は完了できます'), '読取りの確認モーダルに確認事項と「参加者はまだ確認していない」を出す（受付は止めない）');
 check(await page.locator('#modal-submit').isEnabled() && await page.locator('#reception-done').count() === 1, '未確認でも受付完了の操作は使える');
 await closeDlg();
 const tM = await scanFor(TK.me);
 check(tM.includes('確認済みです'), '確認した参加者は「確認済み」と出す');
 await closeDlg();

 // ---- 項目の変更で再確認 ----
 await tab('manage'); await page.waitForSelector(P + ' [data-f="text"]');
 await page.locator(P + ' [data-act="del"][data-i="1"]').click(); await page.locator(P + ' [data-act="save"]').click();
 await page.waitForFunction(() => document.querySelector('#event-checkin-items [data-notice]')?.textContent.includes('保存しました'));
 await open(); await tab('checkin');
 await page.waitForSelector('#checkin-self [data-act="confirm"]');
 check(await page.locator('#checkin-self [data-checkin-confirm] li').count() === 1, '項目を変えると参加者はもう一度確認する');
 await page.waitForFunction(() => [...document.querySelectorAll('.checkin-panel [data-checkin-admin] tbody tr')].every(r => /未確認/.test(r.textContent)));
 check(true, '管理者の表示も全員が未確認に戻る');
 lap('再確認');
}

module.exports = async args => {
 try { await body(args); } catch (e) {
  const { page } = args; const pick = async sel => String(await page.locator(sel).first().evaluate(el => el.textContent).catch(() => '(なし)')).replace(/\s+/g, ' ').slice(0, 260);
  console.log('診断(チェックイン項目) 項目枠=' + await pick('#event-checkin-items') + ' / 本人=' + await pick('#checkin-self') + ' / 管理=' + await pick('[data-checkin-admin]'));
  console.log(String(e.stack).split('\n').slice(0, 6).join('\n'));
  throw e;
 }
};
