'use strict';
// 未ログインの公開面（実製品ホスト・合成DB）。SEM_FOCUSED_ANON_SURFACE=1 で product-authentication-browser.cjs から呼ぶ。
// /api/ui/** の全エンドポイントの401は tests/Sem.Authorization.Checks が確認済み。ここは、それ以外の「ファイル配信・設定・DB・鍵・診断・テスト用口」と、
// 公開してよい口（health・version・session・csrf・静的資産）の応答が、秘密値・内部パス・例外文を含まないことを実HTTPで確かめる。実volume・公開環境は使わない。
const { request } = require('playwright');
async function body({ base, check, database, errors }) {
 console.log('未ログインの公開面：配置ファイル・設定・DB・鍵・診断口が出ないこと／公開してよい口の応答に内部情報が無いこと（実製品ホスト・合成DB）');
 const anon = await request.newContext({ ignoreHTTPSErrors: true, baseURL: base });
 const get = async (p, headers) => { const r = await anon.get(p, { maxRedirects: 0, failOnStatusCode: false, headers }); return { status: r.status(), headers: r.headers(), text: await r.text().catch(() => '') }; };
 const looksLikeApp = t => /<div id="app"|<title>/.test(t) && !/error/i.test(t.slice(0, 200));
 const sensitive = ['/appsettings.json', '/appsettings.Production.json', '/appsettings.Development.json', '/Sem.Web.dll', '/Sem.Web.pdb', '/Sem.Storage.dll', '/Sem.Authentication.dll', '/Sem.Web.deps.json', '/Sem.Web.runtimeconfig.json', '/web.config',
  '/synthetic.db', '/state/synthetic.db', '/keys/', '/keys', '/.git/config', '/.git/HEAD', '/.env', '/.env.local', '/ProductUI/event-view.js', '/ProductUI/', '/Runtime/EventAuditReader.cs', '/src/Sem.Web/Program.cs',
  '/backups/', '/backup/', '/swagger', '/swagger/index.html', '/swagger/v1/swagger.json', '/openapi.json', '/metrics', '/debug', '/trace.axd', '/elmah.axd', '/_framework/blazor.server.js',
  '/test/login/synthetic-user', '/test/csrf', '/fixture/create-user', '/api/ui/', '/api/', '/api/admin/', '/api/ui/events/../../appsettings.json',
  '/assets/../appsettings.json', '/assets/%2e%2e/appsettings.json', '/%2e%2e/appsettings.json', '/..%2fappsettings.json', '/assets/..%2f..%2fappsettings.json', '/assets/%2e%2e%2fappsettings.json', '/assets/event-view.js/../../appsettings.json', '/;/appsettings.json', '/appsettings.json%00.js', '/appsettings.json::$DATA', '/APPSETTINGS.JSON'];
 const leaks = [];
 for (const p of sensitive) {
  const r = await get(p);
  const ok = r.status === 404 || r.status === 401 || r.status === 403 || r.status === 405 || r.status === 400 || r.status === 308 || r.status === 301 || (r.status === 200 && looksLikeApp(r.text)) || r.status === 200 && /^\s*$/.test(r.text);
  const secretish = /"Logging"|ConnectionStrings|SEM_AUTH_|PrivateKey|BEGIN (RSA |EC )?PRIVATE|SQLite format 3|MZ\x90|\[core\]/.test(r.text);
  if (!ok || secretish) leaks.push(p + ' → ' + r.status + (secretish ? '（内容に秘密らしき文字列）' : ''));
 }
 if (leaks.length) console.error('  公開面の不一致: ' + leaks.join(' / '));
 check(leaks.length === 0, '設定・配置ファイル・DB・鍵・ソース・診断口・テスト用口・パス移動が、未ログインで内容を返さない（' + sensitive.length + '件）');
 // 固定mockの設計メモ（wwwroot の *.md）は配らない（ファイルは残る）。大文字小文字・末尾の細工でも出ない。
 const memos = ['/README.md', '/README.ja.md', '/PAGES.md', '/PAGES.ja.md', '/REVISION.md', '/EVENT-RULES.ja.md', '/event-rules.ja.md', '/README.MD', '/PAGES.ja.md?x=1', '/PAGES.ja.md/', '/assets/../README.md'];
 const served = [];
 for (const p of memos) { const r = await get(p); if (r.status === 200 && !looksLikeApp(r.text) && r.text.trim() !== '') served.push(p + ' → ' + r.status); }
 check(served.length === 0, 'wwwroot の設計メモ（*.md）を配信しない: ' + served.join(', '));
 check((await get('/README.md')).status === 404, '設計メモ（*.md）は404');
 // 公開してよい口：内容に内部情報が無いこと
 const pub = {};
 for (const p of ['/', '/index.html', '/health/live', '/health/ready', '/api/version', '/api/auth/session', '/api/auth/csrf', '/push-worker', '/assets/event-view.js', '/assets/authentication.js']) pub[p] = await get(p);
 const internal = /[A-Za-z]:\\|\/home\/|\/tmp\/|\/var\/|\/app\/|at Sem\.|System\.|Exception|stack|SEM_[A-Z_]{4,}|sqlite|synthetic\.db|password|secret/i;
 for (const [p, r] of Object.entries(pub)) {
  if (p.startsWith('/assets/') || p === '/push-worker' || p === '/' || p === '/index.html') { check(r.status === 200, '公開の静的口 ' + p + ' は200'); continue; }
  check(r.status === 200 || r.status === 401, '公開の口 ' + p + ' は200か401（' + r.status + '）');
  check(!internal.test(r.text), '公開の口 ' + p + ' の応答に内部パス・例外文・秘密語が無い: ' + r.text.slice(0, 120).replace(/\s+/g, ' '));
 }
 const session = JSON.parse(pub['/api/auth/session'].text || '{}');
 check(session && session.authenticated !== true && !session.user && !session.email && !session.userId, '未ログインの /api/auth/session は利用者情報を含まない: ' + pub['/api/auth/session'].text.slice(0, 100));
 // 応答ヘッダー（API・ページ）
 const h = (await get('/api/version')).headers, hp = pub['/'].headers;
 check((h['cache-control'] || '').includes('no-store') || (await get('/api/ui/events')).headers['cache-control']?.includes('no-store'), 'APIの応答は no-store');
 check(/default-src 'self'/.test(hp['content-security-policy'] || '') && /frame-ancestors 'none'/.test(hp['content-security-policy'] || ''), 'ページの応答に CSP（default-src self・frame-ancestors none）');
 check((hp['x-content-type-options'] || '') === 'nosniff', 'ページの応答に X-Content-Type-Options: nosniff');
 check(!hp['server'] || !/kestrel|\d+\.\d+/i.test(hp['server']), 'Server ヘッダーでバージョンを出さない: ' + (hp['server'] || '（なし）'));
 // Origin なしのクロスサイト書き込みは拒否（ログイン前の口含む）
 const post = await anon.post('/api/auth/login-options', { data: {}, failOnStatusCode: false, headers: { Origin: 'https://evil.invalid' } });
 check(post.status() >= 400 && post.status() < 500, '別Originからの POST は4xxで拒否（' + post.status() + '）');
 const post2 = await anon.post('/api/ui/events', { data: {}, failOnStatusCode: false });
 check(post2.status() === 401 || post2.status() === 400 || post2.status() === 403, 'CSRF・Originなしの書き込みは通らない（' + post2.status() + '）');
 check(errors.length === 0, '例外0');
 await anon.dispose();
}
module.exports = body;
