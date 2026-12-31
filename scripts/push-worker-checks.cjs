'use strict';
// Push用Service Worker（src/Sem.Web/ProductUI/push-worker.js）の push 判定の検査（T71 PR②）。ブラウザー不要：Nodeのvmで偽の self を与えて push を起こす。
// 本文なし・JSONでない・形違い・長すぎる・正しい、の組合せで、表示される件名・本文・tag を確かめる。実Pushサービス・実ブラウザーの復号は対象外（実機）。
const fs = require('fs'), path = require('path'), vm = require('vm');
const src = fs.readFileSync(path.join(__dirname, '..', 'src/Sem.Web/ProductUI/push-worker.js'), 'utf8');
let count = 0;
function check(ok, name) { count++; if (!ok) { console.error('NG: ' + name); process.exitCode = 1; } }

function run(data) {
  const handlers = {}, shown = [], waits = [];
  const self = {
    addEventListener: (n, f) => { handlers[n] = f; },
    registration: { showNotification: (t, o) => { shown.push({ t, o }); return Promise.resolve(); } },
    clients: { openWindow: () => Promise.resolve() }
  };
  vm.runInNewContext(src, { self, Array, RegExp, JSON }, { filename: 'push-worker.js' });
  let ev;
  if (data === undefined) ev = { data: null };
  else ev = { data: { json: () => { if (typeof data === 'function') return data(); return JSON.parse(data); } } };
  ev.waitUntil = p => waits.push(p);
  handlers.push(ev);
  return { shown, waits, handlers };
}
const FIX = { t: 'SEM', o: { body: 'SEMからの通知があります', tag: 'sem-push' } };
function expectFallback(data, name) {
  const r = run(data);
  check(r.shown.length === 1 && r.shown[0].t === FIX.t && r.shown[0].o.body === FIX.o.body && r.shown[0].o.tag === FIX.o.tag && r.waits.length === 1, '固定文へ戻る：' + name);
}
const ok = (o) => JSON.stringify({ v: 1, kind: 'test', title: 'SEM', body: 'テスト通知です。この端末で通知を受け取れます。', ...o });

// 正しい本文
let r = run(ok({}));
check(r.shown.length === 1 && r.shown[0].t === 'SEM' && r.shown[0].o.body === 'テスト通知です。この端末で通知を受け取れます。' && r.shown[0].o.tag === 'sem-push-test' && r.waits.length === 1, 'kind=test はサーバーの件名・本文を別tag（sem-push-test）で表示');
r = run(ok({ kind: 'event-start', title: 'お知らせ', body: '開始のお知らせがあります' }));
check(r.shown.length === 1 && r.shown[0].t === 'お知らせ' && r.shown[0].o.tag === 'sem-push', 'test以外の正しい種類は表示し tag は sem-push');
check(Object.keys(r.shown[0].o).sort().join() === 'body,tag', '通知の引数は body と tag だけ（icon・data・actions・URLを使わない）');
// 境界：件名40・本文120文字（コードポイント）
r = run(ok({ title: 'あ'.repeat(40), body: 'い'.repeat(120) }));
check(r.shown[0].t.length === 40 && r.shown[0].o.body.length === 120, '40文字・120文字ちょうどは表示');
r = run(ok({ title: '😀'.repeat(40) }));
check(r.shown[0].t === '😀'.repeat(40), '絵文字はコードポイントで数える（40個は表示）');
expectFallback(ok({ title: 'あ'.repeat(41) }), '件名41文字');
expectFallback(ok({ body: 'い'.repeat(121) }), '本文121文字');
expectFallback(ok({ title: '' }), '件名が空');
expectFallback(ok({ body: '   ' }), '本文が空白だけ');
// 形の違い
expectFallback(undefined, '本文なし（event.data が null）');
expectFallback('not json', 'JSONでない');
expectFallback(() => { throw new Error('x'); }, 'json() が例外');
expectFallback('null', 'null');
expectFallback('[]', '配列');
expectFallback('"text"', '文字列');
expectFallback('123', '数値');
expectFallback(ok({ v: 2 }), 'v が 1 でない');
expectFallback(ok({ v: '1' }), 'v が文字列');
expectFallback(JSON.stringify({ kind: 'test', title: 'SEM', body: 'x' }), 'v なし');
expectFallback(ok({ kind: 1 }), 'kind が文字列でない');
expectFallback(ok({ kind: 'Test' }), 'kind が大文字');
expectFallback(ok({ kind: 'x'.repeat(21) }), 'kind が長い');
expectFallback(ok({ title: 1 }), 'title が数値');
expectFallback(ok({ body: null }), 'body が null');
expectFallback(ok({ title: 'a\nb' }), '件名に改行');
expectFallback(ok({ body: 'a\u0000b' }), '本文に制御文字');
for (const [c, label] of [['\u202e', '双方向制御（U+202E）'], ['\u2066', '双方向の分離（U+2066）'], ['\u200b', 'ゼロ幅（U+200B）'], ['\ufeff', 'BOM（U+FEFF）'], ['\u061c', 'アラビア文字マーク（U+061C）'], ['\u200f', '右から左マーク（U+200F）'], ['\ud800', '孤立サロゲート']]) { expectFallback(ok({ title: 'a' + c + 'b' }), '件名に' + label); expectFallback(ok({ body: 'a' + c + 'b' }), '本文に' + label); }
// 余計な項目（url・data等）は無視され、通知の引数へ入らない
r = run(ok({ url: 'https://evil.example/', data: { a: 1 } }));
check(r.shown.length === 1 && Object.keys(r.shown[0].o).sort().join() === 'body,tag', '本文のurl等は通知へ引き継がない');
// notificationclick は固定の2つだけ
const opened = []; const hs = {};
vm.runInNewContext(src, { self: { addEventListener: (n, f) => { hs[n] = f; }, registration: {}, clients: { openWindow: u => { opened.push(u); return Promise.resolve(); } } }, Array, RegExp, JSON });
let closed = false; hs.notificationclick({ notification: { close: () => { closed = true; }, tag: 'sem-push', data: { url: 'https://evil.example/' } }, waitUntil: () => {} });
check(closed && opened.length === 1 && opened[0] === '/', 'クリックは通常は / を開く（本文・dataのURLは使わない）');
hs.notificationclick({ notification: { close: () => {}, tag: 'sem-push-admin', data: { url: 'https://evil.example/' } }, waitUntil: () => {} });
check(opened.length === 2 && opened[1] === '/#/admin/approvals', '管理者向けの通知のクリックは承認待ちボックスを開く');
hs.notificationclick({ notification: { close: () => {}, tag: 'sem-push-admin:deletion/b2222222-2222-2222-2222-222222222222' }, waitUntil: () => {} });
check(opened[2] === '/#/admin/approvals/deletion/b2222222-2222-2222-2222-222222222222', 'refつきの管理者向けの通知のクリックは、その申請のモーダルを開く');
hs.notificationclick({ notification: { close: () => {}, tag: 'sem-push-admin:https://evil.example/' }, waitUntil: () => {} });
hs.notificationclick({ notification: { close: () => {}, tag: 'sem-push-admin:invitation/../x' }, waitUntil: () => {} });
check(opened[3] === '/#/admin/approvals' && opened[4] === '/#/admin/approvals', '形の違うrefは無視して承認待ちボックスの一覧を開く（URLは作らない）');
hs.notificationclick({ notification: { close: () => {}, tag: 'sem-push-admin:selfRelease/srr:0123456789abcdef0123456789abcdef' }, waitUntil: () => {} });
check(opened[opened.length - 1] === '/#/admin/approvals/selfRelease/srr:0123456789abcdef0123456789abcdef', '取り消し申請のId（srr:で始まる）でも、その申請のモーダルを開く（コロンを受け付ける）');
r = run(ok({ kind: 'admin', title: 'SEM', body: '管理者向けのお知らせが届いています。', ref: 'recovery/a1111111-1111-1111-1111-111111111111' }));
check(r.shown.length === 1 && r.shown[0].o.tag === 'sem-push-admin:recovery/a1111111-1111-1111-1111-111111111111', '正しい形のrefは通知のtagへ載せる');
r = run(ok({ kind: 'admin', title: 'SEM', body: '管理者向けのお知らせが届いています。', ref: 'https://evil.example/' }));
check(r.shown.length === 1 && r.shown[0].o.tag === 'sem-push-admin', '形の違うrefは捨てる');
r = run(ok({ kind: 'admin', title: 'SEM', body: '管理者向けのお知らせが届いています。' }));
check(r.shown.length === 1 && r.shown[0].o.tag === 'sem-push-admin' && Object.keys(r.shown[0].o).sort().join() === 'body,tag', '管理者向けの通知は専用のtagで表示（引数は body と tag だけ）');
console.log(`Push Service Worker の判定 ${count}検査: ${process.exitCode ? '失敗あり' : '成功'}`);
