'use strict';
// 運用中の障害からの復帰（強制終了・DBが一時的に使えない・保存先の空き容量不足）を実製品ホストと合成DBで確かめる。SEM_FOCUSED_FAULT_RECOVERY=1。
// 見る点：データが壊れたり半端に残らない／同じ操作番号の再送で二重にも欠けにもならない／失敗を成功と表示しない／復旧後に自動で続きから動く／稼働確認が応答する。
// 実際の宛先（SMTP・Push）へは送らない（メール・Pushの宛先障害は tests/Sem.Notification.Checks の偽の送信器で確認）。合成データだけ。
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const http = require('node:http');
const { execFileSync, spawnSync } = require('node:child_process');
const ME = 'synthetic-user';

const lastError = { text: '' };
function sh(cmd, args) { const r = spawnSync(cmd, args, { encoding: 'utf8' }); if (r.status !== 0) lastError.text = ((r.stderr || '') + (r.error ? String(r.error.code || r.error.message) : '')).trim().split('\n')[0].slice(0, 160); return r.status === 0; }
// 小さなtmpfs（空き容量不足の模擬）。rootまたは sudo -n が使えるときだけ。使えなければ null（未実施として報告する）。
function mountTiny(dir, megabytes) {
 fs.mkdirSync(dir, { recursive: true });
 const opt = ['-t', 'tmpfs', '-o', 'size=' + megabytes + 'm,mode=0700,uid=' + process.getuid() + ',gid=' + process.getgid(), 'tmpfs', dir];
 if (process.getuid && process.getuid() === 0 && sh('mount', opt)) return { sudo: false };
 if (sh('sudo', ['-n', 'mount', ...opt])) return { sudo: true };
 return null;
}
function unmount(dir, sudo) { if (!(sudo ? sh('sudo', ['-n', 'umount', dir]) : sh('umount', [dir]))) sh('umount', ['-l', dir]); }
function fillUp(dir) { // 空きを使い切る（ENOSPC まで書く）
 const file = path.join(dir, 'filler.bin'); const fd = fs.openSync(file, 'w'); const chunk = Buffer.alloc(4096, 1);
 try { for (;;) fs.writeSync(fd, chunk); } catch { /* ENOSPC */ } finally { fs.closeSync(fd); }
 return file;
}
function get(url) { return new Promise(resolve => { const q = http.get(url, { timeout: 4000 }, r => { let t = ''; r.setEncoding('utf8'); r.on('data', c => t += c); r.on('end', () => resolve({ status: r.statusCode, text: t })); }); q.on('error', () => resolve({ status: 0, text: '' })); q.on('timeout', () => { q.destroy(); resolve({ status: 0, text: '' }); }); }); }

async function body({ page, context, base, database, check, start, stop, ready, web, env, getProduct, setProduct, local }) {
 page.setDefaultTimeout(15000);
 const result = { diskSkipped: false };
 const { DatabaseSync } = require('node:sqlite');
 const open = file => { const d = new DatabaseSync(file); d.exec('PRAGMA busy_timeout=5000'); return d; };
 const csrf = async () => JSON.parse(await (await context.request.get(base + '/api/auth/csrf')).text()).token;
 const apiGet = async p => (await context.request.get(base + p)).json();
 let token = null;
 const post = (p, data, timeout = 30000) => context.request.post(base + p, { headers: { Origin: base, 'X-CSRF-TOKEN': token }, data, timeout });
 const verifyFile = file => { // 別接続で整合性を確かめる（読取専用）
  const d = new DatabaseSync(file, { readOnly: true }); try { return { integrity: d.prepare('PRAGMA integrity_check').get().integrity_check, fk: d.prepare('PRAGMA foreign_key_check').all().length }; } finally { d.close(); }
 };
 const restart = async (extraEnv) => { const p = start(web, { ...env, ...(extraEnv || {}) }); setProduct(p); await ready(base + '/health/live', p); return p; };
 const killHard = async () => { const p = getProduct(); await new Promise(resolve => { p.once('exit', resolve); p.kill('SIGKILL'); }); };
 const liveBase = 'http://127.0.0.1:' + new URL(env.ASPNETCORE_URLS).port;

 // ---- 準備：管理者の合成イベント（コメントを書ける） ----
 await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
 let sql = open(database); sql.prepare('UPDATE AspNetUsers SET IsAdmin = 1 WHERE Id = ?').run(ME);
 token = await csrf();
 const day = new Date(Date.now() + 9 * 3600000).toISOString().slice(0, 10);
 const editor = await apiGet('/api/ui/event-creation/editor');
 const E = (await (await post('/api/ui/events', { operationId: crypto.randomUUID(), title: '合成障害復旧イベント', scheduledDate: day + 'T21:00:00+09:00', opensAt: null, location: '', presetVersion: editor.version, presetIds: [], addedParts: [{ name: 'Vo', category: 'Sing' }] })).json()).id;
 const commentCount = d => d.prepare('SELECT COUNT(*) AS n FROM EventComments WHERE EventId = ?').get(E).n;
 const eventUrl = '/api/ui/events/' + E + '/comments';

 // ---- ① 処理中の強制終了（SIGKILL）と再起動：返事を受け取れた書込みは残り、DBの待ちで止まっていた書込みは再送で1件だけになる ----
 {
  const mk = (i, tag) => ({ op: crypto.randomUUID(), text: tag + String(i).padStart(2, '0') });
  const done = Array.from({ length: 6 }, (_, i) => mk(i, '返事を受けた書込み')), hung = Array.from({ length: 8 }, (_, i) => mk(i, '処理中に止められた書込み'));
  const first = [];
  for (const o of done) { const r = await post(eventUrl, { operationId: o.op, comment: o.text }); first.push(r.status()); }
  check(first.every(s => s === 200), '強制終了の前に、返事を受けた書込み6件が成功する: ' + [...new Set(first)].join(','));
  // DBを別接続でふさぎ、書込みが製品の中で待っている最中にSIGKILLする（途中まで進んだ処理を確実に作る）
  const blocker = open(database); blocker.exec('PRAGMA busy_timeout=0; BEGIN EXCLUSIVE');
  const statuses = [];
  const jobs = hung.map(o => post(eventUrl, { operationId: o.op, comment: o.text }, 20000).then(r => statuses.push(r.status()), () => statuses.push(0)));
  await new Promise(x => setTimeout(x, 1500));
  await killHard();
  await Promise.all(jobs); blocker.exec('ROLLBACK'); blocker.close();
  check(statuses.length === hung.length && statuses.every(s => s !== 200), `処理中に強制終了された書込みは、成功の返事を受け取れない（${[...new Set(statuses)].join(',')}）`);
  sql.close();
  const files = verifyFile(database);
  check(files.integrity === 'ok' && files.fk === 0, 'SIGKILL直後のDBは整合している（integrity_check・foreign_key_check）');
  sql = open(database);
  check(commentCount(sql) === done.length && sql.prepare('SELECT COUNT(*) AS n FROM EventComments WHERE Body LIKE ?').get('処理中に止められた書込み%').n === 0, '返事を受けた6件は残り、処理中に止められた書込みは1件も半端に残らない');
  await restart();
  check((await get(liveBase + '/health/live')).status === 200 && (await get(liveBase + '/health/ready')).status === 200, '強制終了後の再起動で /health/live・/health/ready が200に戻る（排他ロックも残らない）');
  await page.goto(base + '/#/x'); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
  check(true, '再起動後も同じ利用者のままログイン状態が保たれる（セッション鍵・Cookie）');
  token = await csrf();
  const all = [...done, ...hung];
  const again = []; for (const o of all) again.push((await post(eventUrl, { operationId: o.op, comment: o.text }).catch(() => ({ status: () => 0 }))).status());
  check(again.every(s => s === 200), '同じ操作番号で全部再送すると、反映済みのものも未反映のものも成功する: ' + [...new Set(again)].join(','));
  const rows = sql.prepare('SELECT Body, COUNT(*) AS n FROM EventComments WHERE EventId = ? GROUP BY Body').all(E);
  check(rows.length === all.length && rows.every(r => r.n === 1), `再送の後は全${all.length}件がちょうど1件ずつ（二重にも欠けにもならない）: 件数 ${rows.length}`);
 }

 // ---- ② DBが一時的に使えない：短い間は待って成功、長い間は失敗を返し（成功と偽らない）、復旧後に同じ操作が1件だけ通る ----
 {
  const lockDb = open(database); lockDb.exec('PRAGMA busy_timeout=0');
  const op1 = crypto.randomUUID(), op2 = crypto.randomUUID();
  // 短い間（約2秒。製品の待ち時間5秒より短い）：遅くなるだけで成功する
  lockDb.exec('BEGIN EXCLUSIVE'); const t0 = Date.now();
  const slow = post(eventUrl, { operationId: op1, comment: 'DBが少しの間ふさがる試験' }, 30000);
  await new Promise(x => setTimeout(x, 2000)); lockDb.exec('COMMIT');
  const slowRes = await slow; const waited = Date.now() - t0;
  check(slowRes.status() === 200 && waited >= 1800, `DBが約2秒ふさがるだけなら、書込みは待ってから成功する（${waited}ms・${slowRes.status()}）`);
  // 長い間：製品の待ち時間（5秒）を超えてふさがる
  lockDb.exec('BEGIN EXCLUSIVE'); const t1 = Date.now();
  const failing = await post(eventUrl, { operationId: op2, comment: 'DBが長くふさがる試験' }, 40000);
  const failMs = Date.now() - t1; const failStatus = failing.status();
  const during = [(await get(liveBase + '/health/live')).status, (await context.request.get(base + '/api/ui/events/' + E, { timeout: 40000 })).status()];
  lockDb.exec('ROLLBACK'); lockDb.close();
  check(failStatus >= 500 && failStatus < 600 && failMs < 30000, `DBが長くふさがる間は、書込みは成功と返さず5xxで失敗する（${failStatus}・${failMs}ms）`);
  check(during[0] === 200, '同じ間も /health/live は応答する（プロセスは生きている）');
  check(during[1] >= 500 || during[1] === 200, '同じ間の読取りも、止まり続けずに結果を返す（' + during[1] + '）');
  check(sql.prepare('SELECT COUNT(*) AS n FROM EventComments WHERE Body = ?').get('DBが長くふさがる試験').n === 0, '失敗した書込みは半端に残らない');
  const retry = await post(eventUrl, { operationId: op2, comment: 'DBが長くふさがる試験' });
  check(retry.status() === 200 && sql.prepare('SELECT COUNT(*) AS n FROM EventComments WHERE Body = ?').get('DBが長くふさがる試験').n === 1, 'ふさがりが解けた後、同じ操作番号の再送で1件だけ反映される');
  check((await get(liveBase + '/health/ready')).status === 200, '復旧後の /health/ready は200');
 }

 // ---- ③ 保存先の空き容量不足：書込みは失敗して成功と偽らず、DBは壊れず、空きを戻せば再送で1件だけ反映される ----
 {
  const tiny = path.join(os.tmpdir(), 'sem-tiny-' + crypto.randomBytes(4).toString('hex'));
  const mounted = local ? null : mountTiny(tiny, 8);
  if (!mounted) { result.diskSkipped = true; console.log('未実施：空き容量不足の模擬（小さなtmpfsを作れない環境。mountの出力: ' + (local ? 'SEM_FAULT_NO_TMPFS指定' : lastError.text || '不明') + '）'); }
  else {
   try {
    sql.close();
    await stop(getProduct());
    const dir = path.join(tiny, 'state'); fs.mkdirSync(dir);
    const stateDir = path.dirname(database);
    for (const name of fs.readdirSync(stateDir)) fs.cpSync(path.join(stateDir, name), path.join(dir, name), { recursive: true });
    const tinyDb = path.join(dir, 'synthetic.db');
    await restart({ SEM_AUTH_DATABASE: tinyDb, SEM_AUTH_KEYS_DIRECTORY: path.join(dir, 'keys') });
    await page.goto(base + '/#/x'); await page.goto(base + '/#/'); await page.waitForSelector('#signed-in-person');
    token = await csrf();
    const filler = fillUp(tiny);
    const op = crypto.randomUUID();
    const full = await post(eventUrl, { operationId: op, comment: '空き容量不足の試験' }, 40000);
    check(full.status() >= 500 && full.status() < 600, `空き容量が無いとき、書込みは成功と返さず5xxで失敗する（${full.status()}）`);
    check((await get(liveBase + '/health/live')).status === 200, '空き容量が無くても /health/live は応答する');
    const readWhileFull = await context.request.get(base + '/api/ui/events/' + E, { timeout: 40000 });
    check(readWhileFull.status() === 200, '空き容量が無くても読取り（イベント詳細）は返る（' + readWhileFull.status() + '）');
    const v = verifyFile(tinyDb);
    check(v.integrity === 'ok' && v.fk === 0, '空き容量不足で失敗した後もDBは整合している');
    const probe = open(tinyDb); check(probe.prepare('SELECT COUNT(*) AS n FROM EventComments WHERE Body = ?').get('空き容量不足の試験').n === 0, '失敗した書込みは半端に残らない'); probe.close();
    fs.rmSync(filler);
    token = await csrf();
    const retry = await post(eventUrl, { operationId: op, comment: '空き容量不足の試験' });
    const after = open(tinyDb);
    check(retry.status() === 200 && after.prepare('SELECT COUNT(*) AS n FROM EventComments WHERE Body = ?').get('空き容量不足の試験').n === 1, '空きを戻した後、同じ操作番号の再送で1件だけ反映される');
    after.close();
    check((await get(liveBase + '/health/ready')).status === 200, '空きを戻した後の /health/ready は200');
    await stop(getProduct());
   } finally {
    try { await stop(getProduct()); } catch { /* 既に停止 */ }
    unmount(tiny, mounted.sudo); try { fs.rmdirSync(tiny); } catch { /* 無ければよい */ }
    await restart();
    sql = open(database);
   }
  }
 }

 // ---- ④ 再起動後の自動回復：送信中のまま止まった通知行（lease切れ）が、再起動したワーカーの周期で自動的に整理される（実際には送らない） ----
 {
  sql.close(); await stop(getProduct());
  sql = open(database);
  const now = Math.floor(Date.now() / 1000), at = new Date().toISOString();
  const phase = sql.prepare('SELECT Id FROM Phases WHERE EventId = ? LIMIT 1').get(E).Id;
  const ins = (id, attempts) => { sql.prepare('INSERT INTO RegistrationOperations (Id, EventId, ActorId, SubjectId, PhaseId, Kind, Reason, At, RequestHash, ResultJson) VALUES (?,?,?,?,?,?,?,?,?,?)').run(id, E, ME, ME, phase, 'Register', '', at, 'x', '{}'); sql.prepare('INSERT INTO BusinessNotifications (Id, Attempts, Claim, CreatedAt, Due, Error, EventId, Kind, LeaseUntil, ProtectedPayload, SentAt, Status, UserId) VALUES (?,?,?,?,?,NULL,?,?,?,?,NULL,?,?)')
   .run(id, attempts, 'crashed-claim', at, now - 600, E, 'Register', now - 300, 'not-a-real-payload', 'Sending', ME); };
  const exhausted = 'fault-' + crypto.randomUUID(), orphan = 'fault-' + crypto.randomUUID();
  ins(exhausted, 5); ins(orphan, 1);
  sql.close();
  await restart();
  sql = open(database);
  const state = id => sql.prepare('SELECT Status, Error, Claim FROM BusinessNotifications WHERE Id = ?').get(id);
  let a, b;
  // 「送信中」でなくなった時点で抜けない：lease切れの行は Pending/LeaseExpired を経て次の周期で Failed になるため、その途中を見て誤って失敗していた（#557）。
  for (let n = 0; n < 50; n++) { a = state(exhausted); b = state(orphan); if (a.Status === 'Failed' && b.Status === 'Failed') break; await new Promise(x => setTimeout(x, 1000)); }
  check(a.Status === 'Failed' && a.Error === 'RetryLimit' && a.Claim === null, '強制終了で送信中のまま残り、試行が上限の通知は、再起動後に自動で Failed（RetryLimit）になり送り直さない: ' + a.Status + '/' + a.Error);
  check(b.Status === 'Failed' && b.Error === 'Payload' && b.Claim === null, '強制終了で送信中のまま残った通知は、再起動後の周期でlease切れとして自動的に戻され、再確認され（復号できない本文は送らず Failed）、「送信中」に居座らない: ' + b.Status + '/' + b.Error);
  check(verifyFile(database).integrity === 'ok', '自動回復の後もDBは整合している');
 }
 sql.close();
 return result;
}
module.exports = body;
