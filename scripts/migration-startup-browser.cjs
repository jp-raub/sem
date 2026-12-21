'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// migration起動統合（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 5.1③）の集中検査。合成の一時ディレクトリ・合成DB・合成鍵だけを使い、実DB・鍵・volumeには触れない。
// 実製品ホスト（SEM_PRODUCT_DLL）：demo（回帰）・保留（製品の台帳＝全件manualで前版DB）・拒否（ダウングレード）・配置の誤り（DBなし）・最新（通常起動）。
// 合成ホスト（SEM_HOSTING_CHECKS_DLL＝tests/Sem.Hosting.Checks の --migration-startup-host）：配置の作成と、製品と同じメンテナンスホスト（同じソース）を
// 合成の台帳（最後の1件だけauto。台帳の差し替えは検査用 internal）で起動→適用中→同じプロセスで通常へ。
// 保留（コード）：自己署名の一時証明書の中継（https://localhost:19878 → 19876）で、起動ログのコードを画面へ入力して保留画面へ進む（実製品ホスト。コードは出力しない）。
// ポート19876（ホスト）・19878（中継）・19879（2つ目の起動）を使うので、他のブラウザー検査とは逐次に実行する。
const assert=require('node:assert/strict'),crypto=require('node:crypto'),fs=require('node:fs'),os=require('node:os'),path=require('node:path'),http=require('node:http'),https=require('node:https');
const {spawn,execFileSync}=require('node:child_process');
const {chromium}=require('playwright');
const web=process.env.SEM_PRODUCT_DLL,synthetic=process.env.SEM_HOSTING_CHECKS_DLL;
assert(web&&synthetic&&path.basename(web)==='Sem.Web.dll'&&path.basename(synthetic)==='Sem.Hosting.Checks.dll');
const dotnet=process.env.DOTNET_COMMAND||'dotnet',port=(19876+PO),base=`http://127.0.0.1:${port}`;
const root=fs.mkdtempSync(path.join(os.tmpdir(),'sem-migration-startup-'));
const children=new Set();let browser,proxy,checks=0,lastCheck='';
const check=(value,label)=>{assert(value,label);lastCheck=label;checks++;};
const probe=crypto.randomBytes(16).toString('hex');
// root で実行すると製品はバックアップを拒否する（BackupRunner の RefuseRoot）ので、保留の理由は台帳（manual）より先に backup-unavailable になる。CIは非rootで manual。
const heldReason=process.getuid&&process.getuid()===0?'backup-unavailable':'manual';

function start(dll,env,args=[]){
 const p=spawn(dotnet,[dll,...args],{cwd:path.dirname(dll),stdio:['ignore','pipe','pipe'],env:{...process.env,ASPNETCORE_URLS:base,...env}});
 p.out='';p.err='';p.stdout.setEncoding('utf8');p.stderr.setEncoding('utf8');p.stdout.on('data',c=>{p.out+=c;});p.stderr.on('data',c=>{p.err+=c;});
 p.exited=new Promise(resolve=>p.once('exit',(code,signal)=>resolve({code,signal})));children.add(p);return p;
}
async function stop(p){if(!p||p.exitCode!==null||p.signalCode!==null)return;const timer=setTimeout(()=>p.kill('SIGKILL'),5000);p.kill('SIGTERM');await p.exited;clearTimeout(timer);children.delete(p);}
function request(pathname,{method='GET',body}={}){return new Promise((resolve,reject)=>{const q=http.request(base+pathname,{method,timeout:3000,headers:body?{'Content-Type':'application/json'}:{}},r=>{let s='';r.setEncoding('utf8');r.on('data',c=>{s+=c;});r.on('end',()=>resolve({status:r.statusCode,headers:r.headers,body:s}));});q.on('timeout',()=>q.destroy(Error('timeout')));q.on('error',reject);if(body)q.write(body);q.end();});}
async function live(p){for(let n=0;n<150;n++){assert(p.exitCode===null&&p.signalCode===null,'ホストが起動できません');try{if((await request('/health/live')).status===200)return;}catch{}await new Promise(r=>setTimeout(r,200));}throw Error('ホスト起動上限');}
async function until(fn,label,limit=600){for(let n=0;n<limit;n++){if(await fn())return;await new Promise(r=>setTimeout(r,200));}throw Error('待ち上限: '+label);}
function layout(name,mode){const dir=path.join(root,name);const p=spawn(dotnet,[synthetic,'--migration-startup-host',mode],{cwd:path.dirname(synthetic),stdio:['ignore','pipe','pipe'],env:{...process.env,SEM_MIGRATION_STARTUP_DIRECTORY:dir}});let err='';p.stderr.on('data',c=>{err+=c;});return new Promise((resolve,reject)=>p.once('exit',code=>code===0?resolve(dir):reject(Error('合成配置の作成に失敗: '+mode+' '+err.slice(0,300)))));}
function productEnv(dir){return {SEM_APPLICATION_MODE:'authenticated',SEM_AUTH_ORIGIN:'https://localhost:'+(19876+PO)+'',SEM_AUTH_DATABASE:path.join(dir,'data','sem.sqlite'),SEM_AUTH_KEYS_DIRECTORY:path.join(dir,'data','keys'),SEM_AUTH_BACKUP_DIRECTORY:path.join(dir,'startup'),SEM_BACKUP_DIRECTORY:path.join(dir,'backup')};}
const hash=f=>crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex');
const status=dir=>JSON.parse(fs.readFileSync(path.join(dir,'data','migration-status.json'),'utf8'));
const lines=s=>s.split('\n').map(x=>x.trim()).filter(Boolean);
// 保留・拒否で生存を始めたら、固定語の行の後に起動ログのコードの行が1行だけ出る（docs/runtime/MIGRATION-UPDATE-FLOW-REDESIGN.ja.md 4.2）。
const codeLine=/^SEM_MAINTENANCE_CODE code=[0-9A-Z-]{19} generation=1 expiresInMinutes=30$/;
const heldLines=(err,first)=>{const l=lines(err);return l.length===2&&l[0]===first&&codeLine.test(l[1]);};
// 出力・応答に合成配置のパス・利用者情報・例外本文を出さない。
function noLeak(text,label){check(!text.includes(root)&&!text.includes('example.invalid')&&!text.includes('synthetic-stamp')&&!/Exception|   at /.test(text),label+'：パス・利用者情報・例外本文なし');}

// メンテナンスホストの公開面（設計 3.3）。status は /health/ready の固定語。
async function maintenance(expected,label){
 const ready=await request('/health/ready?probe='+probe);
 check(ready.status===503&&JSON.stringify(JSON.parse(ready.body))===JSON.stringify({status:expected}),label+'：/health/ready は 503 '+expected);
 check((await request('/health/ready?probe=x')).status===400&&(await request('/health/ready?host=private')).status===400,label+'：/health/ready の不正なクエリは 400');
 check((await request('/health/live')).status===200,label+'：/health/live は 200');
 const version=await request('/api/version?probe='+probe);
 check(version.status===200&&JSON.parse(version.body).probe===probe&&JSON.parse(version.body).application==='SEM',label+'：/api/version は現状どおり');
 for(const [pathname,method] of [['/api/ui/events','GET'],['/api/auth/csrf','GET'],['/api/auth/login/options','POST']]){
  const r=await request(pathname,{method,body:method==='POST'?'{}':undefined});
  check(r.status===503&&r.body==='{"reason":"maintenance"}'&&r.headers['retry-after']==='30'&&/no-store/.test(r.headers['cache-control']),label+'：'+method+' '+pathname+' は 503 maintenance（Retry-After・no-store）');
 }
 // 保留時のWeb（設計 5.1⑤）の管理者向けAPIは、管理者以外（ここでは未ログイン・平文HTTP）に存在を示さない＝本文なしの 404。
 for(const pathname of ['/api/maintenance/migrations','/api/maintenance/csrf']){
  const r=await request(pathname);
  check(r.status===404&&r.body==='',label+'：GET '+pathname+' は管理者以外に 404（本文なし）');
 }
 // 実行APIは、管理者の確認より前の Origin 完全一致で止まる（403。状態・理由は示さない）。
 const run=await request('/api/maintenance/migrations/runs',{method:'POST',body:'{}'});
 check(run.status===403&&!/held|manual|refused|applying|\d{14}_/.test(run.body),label+'：Originのない実行の要求は 403（状態・理由なし）');
 const view=await request('/assets/migration-view.js');
 check(view.status===503&&!/migration|fetch\(/.test(view.body),label+'：保留画面のスクリプトは管理者以外に配らない');
 for(const pathname of ['/','/index.html','/about','/assets/authentication.js','/events/x']){
  const r=await request(pathname);
  check(r.status===503&&/^text\/html/.test(r.headers['content-type'])&&r.body.includes('メンテナンス中です')&&!/<script/i.test(r.body)&&/default-src 'none'/.test(r.headers['content-security-policy']||''),label+'：'+pathname+' は汎用メンテナンス画面（503・scriptなし・CSP）');
  check(!/migration|manual|held|refused|applying|downgrade|\d{14}_/i.test(r.body),label+'：'+pathname+' に状態・理由・migration名を出さない');
  noLeak(r.body,label+' '+pathname);
 }
 const post=await request('/',{method:'POST',body:'{}'});
 check(post.status===503&&post.body==='{"reason":"maintenance"}',label+'：画面へのPOSTも503');
}
async function screen(label){
 const context=await browser.newContext();const page=await context.newPage();const errors=[],external=[];
 page.on('pageerror',e=>errors.push(e.message));
 await context.route('**/*',route=>{const u=new URL(route.request().url());if(u.hostname!=='127.0.0.1'){external.push(u.hostname);return route.abort();}return route.continue();});
 const response=await page.goto(base+'/#/login');
 check(response.status()===503&&(await page.locator('h1').innerText())==='メンテナンス中です'&&(await page.title())==='メンテナンス中 — SEM',label+'：ブラウザーで汎用メンテナンス画面');
 check(await page.locator('script,form,input,button,a').count()===0,label+'：操作・スクリプトのない固定文1枚');
 for(const width of[320,390,768,1440])for(const colorScheme of['light','dark']){await page.setViewportSize({width,height:844});await page.emulateMedia({colorScheme});check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),label+'：幅'+width+'・'+colorScheme+'で横はみ出しなし');}
 check(errors.length===0&&external.length===0,label+'：例外・外部通信0');
 await context.close();
}

// ---- 起動ログのコードの画面（HTTPS） ----
const codeBase='https://localhost:'+(19878+PO)+'',TITLE='データベースの更新が保留されています';
const codeOf=p=>[...p.err.matchAll(/^SEM_MAINTENANCE_CODE code=([0-9A-Z-]{19}) /gm)].at(-1)?.[1];
async function startProxy(){
 const cert=path.join(root,'proxy.crt'),key=path.join(root,'proxy.key');execFileSync('openssl',['req','-x509','-newkey','rsa:2048','-nodes','-keyout',key,'-out',cert,'-days','1','-subj','/CN=localhost','-addext','subjectAltName=DNS:localhost'],{stdio:'ignore'});fs.chmodSync(key,0o600);
 proxy=https.createServer({cert:fs.readFileSync(cert),key:fs.readFileSync(key)},(req,res)=>{const headers={...req.headers,'x-forwarded-proto':'https','x-forwarded-for':req.headers['x-test-client']||'127.0.0.1'};delete headers['x-test-client'];
  const q=http.request({hostname:'127.0.0.1',port,path:req.url,method:req.method,headers},up=>{res.writeHead(up.statusCode,up.headers);up.pipe(res);});q.on('error',()=>{res.writeHead(502);res.end();});req.pipe(q);});
 await new Promise(resolve=>proxy.listen((19878+PO),'127.0.0.1',resolve));
}
async function codeContext(){
 const context=await browser.newContext({ignoreHTTPSErrors:true});context.errors=[];context.external=[];
 await context.route('**/*',route=>{const u=new URL(route.request().url());if(u.hostname!=='localhost'){context.external.push(u.hostname);return route.abort();}return route.continue();});
 const page=await context.newPage();page.on('pageerror',e=>context.errors.push(e.message));return{context,page};
}
async function widths(page,label){
 for(const width of[320,390,768,1440])for(const colorScheme of['light','dark']){await page.setViewportSize({width,height:844});await page.emulateMedia({colorScheme});check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),label+'：幅'+width+'・'+colorScheme+'で横はみ出しなし');}
 await page.setViewportSize({width:1280,height:900});await page.emulateMedia({colorScheme:'light'});
}
const textOf=(page,selector)=>page.locator(selector).innerText();
// 誰にでも同じメンテナンス画面と入力欄（状態・理由・一覧は出さない）。
async function codeForm(page,label){
 await until(async()=>(await textOf(page,'h1'))==='メンテナンス中です',label+'：コードの画面');
 check(await page.locator('#mc-code').count()===1&&await page.locator('script').count()===1,label+'：誰にでも同じメンテナンス画面と入力欄');
 check(!/migration|保留|manual|held|\d{14}_/i.test(await page.content()),label+'：確認前は状態・理由・一覧を出さない');
}
async function enterCode(page,host,label){
 await page.fill('#mc-code',codeOf(host).toLowerCase());await page.click('#mc-submit');
 await until(async()=>(await textOf(page,'h1'))===TITLE,label+'：確認後の画面');
 check((await textOf(page,'h1'))===TITLE,label+'：確認後は保留画面');
 await until(async()=>(await page.locator('#mg-facts dd').count())>0,label+'：状態の表示');
}
async function codeHost(env){
 const host=start(web,env);await live(host);
 if(env.SEM_SETUP_WEB!=='disabled')await until(()=>!!codeOf(host),'コードの行',150);
 return host;
}

(async()=>{try{
 browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||undefined,args:['--no-sandbox']});

 // 1. demo（回帰）：判定もメンテナンスホストも通らず、従来どおり。
 {const demo=start(web,{SEM_APPLICATION_MODE:'demo'});await live(demo);
  const r=await request('/health/ready?probe='+probe);check(r.status===200&&JSON.parse(r.body).status==='mock-ui-ready','demo：準備状態は従来どおり200 mock-ui-ready');
  check((await request('/')).status===200&&(await request('/api/version?probe='+probe)).status===200,'demo：画面・版情報は従来どおり');
  await stop(demo);check(!/SEM_MIGRATION|SEM_PRODUCT_STARTUP_REJECTED/.test(demo.err),'demo：migrationの判定・拒否の出力なし');}

 // 2. 保留：製品の台帳（全件manual）で前版のDB。プロセスを落とさず 503 のメンテナンスホストで生存する（現在の製品は常にこれ）。
 {const dir=await layout('held','prior');const db=path.join(dir,'data','sem.sqlite');const before=hash(db);
  const host=start(web,productEnv(dir));await live(host);
  await maintenance('migration-held','保留');await screen('保留');
  // 起動時の適用（判定→標準エラーの固定語）はメンテナンスホストの起動（live）より後に走るので、固定語の出現を待つ（負荷下で固定の待ちを超えて散発的に落ちていた）。
  await until(()=>lines(host.err).length>1,'保留の固定語とコードの行',150);await new Promise(r=>setTimeout(r,500));check(host.exitCode===null,'保留：プロセスは終了しない');
  check(heldLines(host.err,'SEM_MIGRATION_HELD reason='+heldReason+' pending=1'),'保留：標準エラーは固定語とコードの行の2行（'+heldReason+'。SEM_PRODUCT_STARTUP_REJECTEDなし）');noLeak(host.out+host.err,'保留の出力');
  check(status(dir).state==='held'&&status(dir).reason===heldReason,'保留：状態ファイル held '+heldReason);
  check(hash(db)===before&&fs.readdirSync(path.join(dir,'backup')).length===0&&fs.readdirSync(path.join(dir,'startup')).length===0,'保留：原DB不変・バックアップも起動時保全も作らない');
  // 2つ目の起動（同じ配置）は lease を取れず、従来どおり起動拒否（終了コード1）。
  const second=spawn(dotnet,[web],{cwd:path.dirname(web),stdio:['ignore','pipe','pipe'],env:{...process.env,...productEnv(dir),ASPNETCORE_URLS:'http://127.0.0.1:'+(19879+PO)+''}});let err2='';second.stderr.on('data',c=>{err2+=c;});
  const code=await new Promise(resolve=>second.once('exit',resolve));
  check(code===1&&lines(err2).join('|')==='SEM_PRODUCT_STARTUP_REJECTED','保留：稼働中の2つ目の起動は従来どおり SEM_PRODUCT_STARTUP_REJECTED');
  await stop(host);check(host.exitCode===0||host.signalCode==='SIGTERM','保留：停止要求で終わる');}

 // 3. 拒否（ダウングレード＝新しいイメージで適用済みのDB）：生存し、/health/ready は migration-refused（sem-cdは失敗扱い。設計3.4）。
 {const dir=await layout('refused','downgrade');const db=path.join(dir,'data','sem.sqlite');const before=hash(db);
  const host=start(web,productEnv(dir));await live(host);
  await maintenance('migration-refused','拒否');
  await until(()=>lines(host.err).length>1,'拒否の固定語とコードの行',150);await new Promise(r=>setTimeout(r,500));check(host.exitCode===null,'拒否：プロセスは終了しない');
  check(heldLines(host.err,'SEM_MIGRATION_REFUSED reason=downgrade'),'拒否：標準エラーは固定語とコードの行の2行');
  check(status(dir).state==='refused'&&status(dir).reason==='downgrade'&&hash(db)===before,'拒否：状態ファイル refused・原DB不変');
  await stop(host);}

 // 4. 配置の誤り（DBなし）：従来どおり起動を拒否して終了する（メンテナンスホストへ進まない・DBを作らない）。
 {const dir=await layout('missing','prior');const db=path.join(dir,'data','sem.sqlite');fs.rmSync(db);
  const host=start(web,productEnv(dir));const {code}=await host.exited;children.delete(host);
  // 初回設定のWeb化（docs/auth/FIRST-SETUP-WEB-DESIGN.ja.md 3.1）：DBが無く鍵が残る配置は初期化待ちにせず、拒否語（値・パスなし）を1行加えて従来どおり拒否する。
  // root で実行すると前提検査は root-not-allowed を先に返す（CIは非rootで keys-present）。
  const setupReason=process.getuid&&process.getuid()===0?'root-not-allowed':'keys-present';
  check(code===1&&lines(host.err).join('|')==='SEM_SETUP_UNAVAILABLE reason='+setupReason+'|SEM_PRODUCT_STARTUP_REJECTED'&&!fs.existsSync(db),'DBなし：SEM_SETUP_UNAVAILABLE と SEM_PRODUCT_STARTUP_REJECTED・終了コード1・DBを作らない');
  // SEM_SETUP_WEB=disabled：従来と同じ1行だけ（QSETUP1）。
  const off=start(web,{...productEnv(dir),SEM_SETUP_WEB:'disabled'});const offExit=await off.exited;children.delete(off);
  check(offExit.code===1&&lines(off.err).join('|')==='SEM_PRODUCT_STARTUP_REJECTED'&&!fs.existsSync(db),'DBなし・SEM_SETUP_WEB=disabled：従来どおり SEM_PRODUCT_STARTUP_REJECTED だけ・終了コード1・DBを作らない');}

 // 5. 自動適用（合成の台帳で最後の1件だけauto）：適用中は 503 migration-applying → 同じプロセスで通常へ。
 {const dir=await layout('auto','prior');
  const host=spawnAutoHost(dir);await live(host);
  await maintenance('migration-applying','適用中');await screen('適用中');
  fs.writeFileSync(path.join(dir,'release-apply'),'go');
  await until(async()=>{try{const r=await request('/health/ready');return r.status===200;}catch{return false;}},'適用後の通常ホスト');
  check(host.exitCode===null&&JSON.parse((await request('/health/ready')).body).status==='fixture-normal','自動適用：同じプロセスのまま同じURLで通常ホストへ進む');
  await until(()=>lines(host.err).length>0,'適用の固定語',150);const applied=lines(host.err);check(applied.length===1&&/^SEM_MIGRATION_APPLIED count=1 backup=pre-migrate-[0-9TZ]+-[0-9a-f]{32}$/.test(applied[0]),'自動適用：固定語1行（適用前バックアップ名）');
  check(status(dir).state==='applied'&&status(dir).trigger==='auto','自動適用：状態ファイル applied（trigger=auto）');
  check(fs.readdirSync(path.join(dir,'backup')).some(n=>/^pre-migrate-/.test(n)),'自動適用：適用前バックアップ pre-migrate-* を作る');
  noLeak(host.out+host.err,'自動適用の出力');
  await stop(host);
  // 適用後の配置で実製品ホスト：最新なので通常起動（判定は何も出さず、起動時保全を作る）。
  const product=start(web,productEnv(dir));await live(product);
  const r=await request('/health/ready?probe='+probe);check(r.status===200&&JSON.parse(r.body).status==='mock-ui-ready','最新：実製品ホストは通常起動（200 mock-ui-ready）');
  check(fs.readdirSync(path.join(dir,'startup')).some(n=>/^startup-/.test(n)),'最新：通常の起動時保全を通る（画面・APIの配信は実認証の既存の集中検査が確かめる）');
  check(!/SEM_MIGRATION|SEM_PRODUCT_STARTUP_REJECTED/.test(product.err),'最新：migrationの出力なし');
  await stop(product);}

 // 6. 保留（コード）：ログインなしで、起動ログのコードを画面へ入力して保留画面へ進み、実行する（非root）。
 {await startProxy();
  const dir=await layout('code','prior');const env={...productEnv(dir),SEM_AUTH_ORIGIN:codeBase,SEM_AUTH_TRUSTED_PROXIES:'127.0.0.1'};
  let host=await codeHost(env);
  const{context,page}=await codeContext();
  const r=await page.goto(codeBase+'/');
  check(r.status()===503&&/default-src 'none'/.test(r.headers()['content-security-policy']||'')&&/no-store/.test(r.headers()['cache-control']||''),'コード：画面は 503・CSP・no-store');
  await codeForm(page,'コード');
  check(await page.locator('#mc-live[role="status"]').count()===1&&await page.locator('#mc-error[role="alert"]').count()===1,'コード：live region（status・alert）');
  await widths(page,'コードの画面');
  await page.fill('#mc-code','0000-0000-0000-0000');await page.click('#mc-submit');
  await until(async()=>(await textOf(page,'#mc-error'))!=='','誤ったコードの表示');
  check((await textOf(page,'#mc-error'))==='コードが違うか、期限切れです。'&&await page.locator('#mc-code[aria-invalid="true"]').count()===1,'コード：誤りは固定文・aria-invalid');
  await page.click('#mc-renew');await until(async()=>(await textOf(page,'#mc-live'))!=='','再発行の表示');
  check((await textOf(page,'#mc-live')).startsWith('新しいコードを発行しました'),'コード：再発行は固定文');
  await enterCode(page,host,'コード');
  check(await page.locator('#mg-code').isHidden(),'コード：確認後は入力欄を重ねて出さない');
  await widths(page,'コード確認後の保留画面');
  {const other=await codeContext();await other.page.goto(codeBase+'/');await codeForm(other.page,'コード・別のブラウザー');check(other.context.errors.length===0&&other.context.external.length===0,'コード・別のブラウザー：例外・外部通信0');await other.context.close();}
  // 再起動：前のプロセスのセッションは使えず、エラーではなく入力欄へ戻る。新しいコードで入れる。
  const old=codeOf(host);await stop(host);host=await codeHost(env);check(codeOf(host)!==old,'コード：再起動で新しいコード');
  if(heldReason==='manual'){
   await page.fill('#mg-confirm',await textOf(page,'#mg-word'));await page.click('#mg-run');
  }else await page.reload();
  await codeForm(page,'コード・再起動の後');
  await enterCode(page,host,'コード・再起動の後');
  if(heldReason==='manual'){
   await until(()=>page.locator('#mg-form').isVisible(),'実行欄');
   await page.fill('#mg-confirm',await textOf(page,'#mg-word'));await page.click('#mg-run');
   await until(async()=>(await textOf(page,'#mg-live')).startsWith('データベースの更新を適用しました'),'適用の成功の表示');
   check((await textOf(page,'h1'))===TITLE&&await page.locator('#mg-done').isVisible()&&await page.locator('#mc-code').isHidden(),'コード：適用後は成功の表示（404の誤表示・入力欄への逆戻りなし）');
   await until(async()=>{try{return(await request('/health/ready')).status===200;}catch{return false;}},'適用後の通常ホスト');
   check(JSON.parse((await request('/health/ready')).body).status==='mock-ui-ready'&&status(dir).state==='applied'&&status(dir).trigger==='web','コード：同じプロセスで通常起動（mock-ui-ready・trigger=web）');
   await page.click('#mg-reload');
   await until(async()=>(await page.locator('#mg-title').count())===0&&(await page.locator('#mc-code').count())===0,'通常の画面');
   check((await page.title())!=='メンテナンス中 — SEM','コード：再読み込みで通常の画面');
  }else{
   check(await page.locator('#mg-form').isHidden()&&(await textOf(page,'#mg-guide')).includes('apply-migrations'),'コード：backup-unavailable は実行欄なし・運用者コマンドの案内');
  }
  check(context.errors.length===0&&context.external.length===0,'コード：例外・外部通信0');
  noLeak(host.out+host.err,'コードの出力');
  await context.close();await stop(host);
  // コードの経路を無効にした配置：コードの行も入力欄も出さない。
  const offDir=await layout('code-off','prior');
  const off=await codeHost({...productEnv(offDir),SEM_AUTH_ORIGIN:codeBase,SEM_AUTH_TRUSTED_PROXIES:'127.0.0.1',SEM_SETUP_WEB:'disabled'});
  await until(()=>lines(off.err).length>0,'保留の固定語（コード無効）',150);await new Promise(r=>setTimeout(r,1000));
  check(!off.err.includes('SEM_MAINTENANCE_CODE'),'コード無効：コードの行なし');
  const plain=await codeContext();await plain.page.goto(codeBase+'/');
  check((await textOf(plain.page,'h1'))==='メンテナンス中です'&&await plain.page.locator('#mc-code,script,form,input,button').count()===0,'コード無効：入力欄・スクリプトのない固定文');
  await widths(plain.page,'コード無効の画面');
  check(plain.context.errors.length===0&&plain.context.external.length===0,'コード無効：例外・外部通信0');
  await plain.context.close();await stop(off);}

 console.log(`migration起動統合の集中検査 ${checks}検査: 成功（合成DB・合成鍵・合成配置のみ。実DB・実volume・実機は未確認）`);
}catch(e){console.error('診断: 直前に成功した検査='+lastCheck);for(const p of children)console.error('診断: 子 pid='+p.pid+' exit='+p.exitCode+' signal='+p.signalCode+'\n  標準出力（末尾）\n  '+lines(p.out||'').slice(-8).join('\n  ')+'\n  標準エラー（末尾）\n  '+lines(p.err||'').slice(-8).join('\n  '));try{for(const d of fs.readdirSync(root)){const f=path.join(root,d,'data','migration-status.json');if(fs.existsSync(f))console.error('診断: '+d+' の状態ファイル '+fs.readFileSync(f,'utf8').replace(/\s+/g,' ').slice(0,400));}}catch{}console.error(e);process.exitCode=1;}
finally{for(const p of[...children])await stop(p);if(browser)await browser.close();if(proxy){proxy.closeAllConnections();await new Promise(r=>proxy.close(r));}fs.rmSync(root,{recursive:true,force:true});}})();

function spawnAutoHost(dir){return start(synthetic,{SEM_MIGRATION_STARTUP_DIRECTORY:dir},['--migration-startup-host','auto-host']);}
