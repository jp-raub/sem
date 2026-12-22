'use strict';
// セッション切れ（401）・通信失敗・500・二重押しのときの入力と画面の扱い（参加登録）。SEM_FOCUSED_UX_SESSION=1。合成DB・仮想認証器のみ。
const crypto = require('node:crypto');
const ME = 'synthetic-user';
async function body({ page, context, base, database, check }) {
 page.setDefaultTimeout(15000);
 const { DatabaseSync } = require('node:sqlite'); const sql = new DatabaseSync(database); sql.exec('PRAGMA busy_timeout=5000');
 const run = (q, ...a) => sql.prepare(q).run(...a);
 const csrf = async () => JSON.parse(await (await context.request.get(base + '/api/auth/csrf')).text()).token;
 const apiPost = async (p, data) => context.request.post(base + p, { headers: { Origin: base, 'X-CSRF-TOKEN': await csrf() }, data });
 const apiGet = async p => (await context.request.get(base + p)).json();
 const day = new Date(Date.now() + 9 * 3600000).toISOString().slice(0, 10);
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 run('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?', ME);
 const editor = await apiGet('/api/ui/event-creation/editor');
 const E = (await (await apiPost('/api/ui/events', { operationId: crypto.randomUUID(), title: '合成セッション観察', scheduledDate: day + 'T21:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }, { name: 'Gt', category: 'Play' }] })).json()).id;
 const tt = await apiGet('/api/ui/events/' + E + '/timetable/editor'), D = Object.fromEntries(tt.definitions.map(d => [d.name, d.id]));
 const song = (k, t) => ({ key: k, kind: 'Song', title: t, artist: '', performanceSeconds: 180, prepSeconds: 0, icon: null, parts: [D['Vo'], D['Gt']] });
 await apiPost('/api/ui/events/' + E + '/timetable', { operationId: crypto.randomUUID(), expectedVersion: tt.timetableVersion, settings: tt.settings, rows: [song('a', '曲A'), song('b', '曲B')], deleted: [] });
 const ed = await apiGet('/api/ui/events/' + E + '/phases/editor');
 await apiPost('/api/ui/events/' + E + '/phases', { operationId: crypto.randomUUID(), expectedVersion: ed.phaseVersion, mode: 'manual', activePhaseId: null, activePhaseKey: 'p0', custom: [{ key: 'p0', name: '受付', maxPicks: 3, activateAt: null, deactivateAt: null }], deleted: [] });
 run('DELETE FROM EventAdmins WHERE EventId = ? AND UserId = ?', E, ME);
 run('UPDATE AspNetUsers SET IsAdmin = 0 WHERE Id = ?', ME);
 const snap = () => page.evaluate(() => ({ hash: location.hash, login: !!document.querySelector('#login-form'), comment: document.querySelector('#comment-input')?.value ?? null, selected: document.querySelectorAll('[data-slot].selected, [data-slot][aria-pressed=true]').length, submitDisabled: document.querySelector('#submit-entry')?.disabled ?? null, err: document.querySelector('#entry-error')?.textContent ?? null, text: document.querySelector('#app')?.innerText.replace(/\s+/g, ' ') ?? '' }));
 const open = async () => { await page.goto('about:blank'); await page.goto(base + '/#/events/' + E); await page.waitForSelector('#submit-entry'); await page.waitForTimeout(400); };
 const COMMENT = '入力が消えないか確かめるコメント';
 const fillEntry = async () => { await page.locator('[data-slot].empty').first().click(); await page.locator('#comment-input').fill(COMMENT); };
 const regPosts = []; page.on('request', r => { if (r.method() === 'POST' && /\/api\/ui\/events\/[^/]+\/registration$/.test(new URL(r.url()).pathname)) regPosts.push(Date.now()); });
 const stub = (status, body) => page.route('**/api/ui/events/*/registration', r => r.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body ?? { error: 'x' }) }));

 // ---- 1 セッション切れ（401）：ログイン画面へ。再ログイン後は同じイベントへ戻り、入力途中のコメントが戻る ----
 await open(); await fillEntry();
 await stub(401);
 await page.locator('#submit-entry').click(); await page.waitForSelector('#login-form');
 let s1 = await snap();
 check(s1.login && s1.text.includes('セッションが終了しました'), '登録の送信で401になると、ログイン画面と「セッションが終了しました」を出す');
 await page.unroute('**/api/ui/events/*/registration');
 const addr = sql.prepare('SELECT Email FROM AspNetUsers WHERE Id = ?').get(ME).Email;
 await page.fill('#login-form input[name=email]', addr); await page.click('#login-form button.primary'); await page.waitForSelector('#login-form', { state: 'detached', timeout: 20000 });
 await page.waitForSelector('#submit-entry', { timeout: 8000 }).catch(async () => console.log('  診断 再ログイン後 ' + JSON.stringify(await snap()).slice(0, 400))); await page.waitForTimeout(300);
 s1 = await snap();
 check(s1.hash === '#/events/' + E, '再ログイン後は、開いていたイベントの画面へ戻る（一覧へ飛ばさない）: ' + s1.hash);
 check(s1.comment === COMMENT && s1.text.includes('入力途中の文面を戻しました'), '再ログイン後は、入力途中のコメントを同じ欄へ戻し、そのことを知らせる');
 check(s1.selected === 0 && regPosts.length === 1, '選択していた枠は戻さない（確保の判断は新しい状態で選び直す）。401の送信は1回だけ');
 await page.locator('[data-slot].empty').first().click(); await page.locator('#submit-entry').click(); await page.waitForSelector('.side .result');
 check((await snap()).text.includes('登録完了') && regPosts.length === 2, '選び直して送ると登録できる');

 // ---- 2 通信失敗・500：入力と選択を残し、結果が分からないことを伝え、再送は同じ操作として扱う ----
 await open(); await fillEntry();
 await page.route('**/api/ui/events/*/registration', r => r.abort('failed'));
 await page.locator('#submit-entry').click(); await page.waitForSelector('#entry-error');
 let s2 = await snap();
 check(s2.comment === COMMENT && s2.selected === 1 && s2.submitDisabled === false && s2.err.includes('通信に失敗しました') && s2.err.includes('もう一度押す'), '通信失敗でも、コメント・選択を残し、登録の可否が不明なことと再送の方法を伝える');
 await page.unroute('**/api/ui/events/*/registration');
 await stub(500);
 await page.locator('#submit-entry').click(); await page.waitForFunction(() => /サーバーの応答/.test(document.querySelector('#entry-error')?.textContent || ''));
 s2 = await snap();
 check(s2.comment === COMMENT && s2.selected === 1 && s2.submitDisabled === false, '500でも、コメント・選択を残して再送できる');
 await page.unroute('**/api/ui/events/*/registration');

 // ---- 3 二重押し：1回しか送らない ----
 const before = regPosts.length;
 await page.route('**/api/ui/events/*/registration', async r => { await new Promise(x => setTimeout(x, 600)); await r.continue(); });
 await page.locator('#submit-entry').dblclick(); await page.waitForSelector('.side .result'); await page.waitForTimeout(500);
 check(regPosts.length - before === 1, '登録ボタンの二重押しでも送信は1回: ' + (regPosts.length - before));
 await page.unroute('**/api/ui/events/*/registration');
}
module.exports = body;
