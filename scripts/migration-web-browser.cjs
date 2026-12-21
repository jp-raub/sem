'use strict';
const PO=Number(process.env.SEM_BROWSER_PORT_OFFSET||0); // 同じジョブで検査を並列に流すときのport移動量（既定0）
// 保留時のWeb（docs/runtime/MIGRATION-AUTOMATION-DESIGN.ja.md 5.1⑤・docs/runtime/MIGRATION-WEB-CONNECTION.ja.md）の集中検査。SEM_FOCUSED_MIGRATION_WEB=1 のときだけ実行する。
// 合成の一時ディレクトリ・合成DB・合成鍵・合成Cookie・合成HTTPS（自己署名の一時証明書の中継）だけを使い、実DB・鍵・volumeには触れない。
// 合成ホスト（SEM_HOSTING_CHECKS_DLL の --migration-web-host）：製品と同じメンテナンスホスト・保留画面（同じソース）で、保留→実行→進捗→失敗（注入）→固定語→再実行→成功→同じプロセスで通常へ。
// 実製品ホスト（SEM_PRODUCT_DLL）：同じ合成配置で保留画面を出す。root で実行すると製品はバックアップを拒否する（backup-unavailable＝人が解消できない理由）ので、
//   root では固定の運用者コマンドの案内だけを、非root（CI）では実行→成功→同じプロセスで通常起動までを確かめる。
// ポート19876（中継）・19877（ホスト）を使うので、他のブラウザー検査とは逐次に実行する。
const assert=require('node:assert/strict'),fs=require('node:fs'),os=require('node:os'),path=require('node:path'),http=require('node:http'),https=require('node:https');
const {spawn,execFileSync}=require('node:child_process');
if(process.env.SEM_FOCUSED_MIGRATION_WEB!=='1'){console.log('保留時のWebの集中検査: 対象外（SEM_FOCUSED_MIGRATION_WEB=1 のときだけ実行）');process.exit(0);}
const {chromium}=require('playwright');
const web=process.env.SEM_PRODUCT_DLL,synthetic=process.env.SEM_HOSTING_CHECKS_DLL;
assert(web&&synthetic&&path.basename(web)==='Sem.Web.dll'&&path.basename(synthetic)==='Sem.Hosting.Checks.dll');
const dotnet=process.env.DOTNET_COMMAND||'dotnet',base='https://localhost:'+(19876+PO)+'',upstream='http://127.0.0.1:'+(19877+PO)+'';
const root=fs.mkdtempSync(path.join(os.tmpdir(),'sem-migration-web-'));fs.chmodSync(root,0o700);
const children=new Set();let browser,proxy,checks=0,lastCheck='';
const check=(value,label)=>{assert(value,label);lastCheck=label;checks++;};
const asRoot=!!(process.getuid&&process.getuid()===0);
const TITLE='データベースの更新が保留されています';

function start(dll,env,args=[]){
 const p=spawn(dotnet,[dll,...args],{cwd:path.dirname(dll),stdio:['ignore','pipe','pipe'],env:{...process.env,ASPNETCORE_URLS:upstream,...env}});
 p.out='';p.err='';p.stdout.setEncoding('utf8');p.stderr.setEncoding('utf8');p.stdout.on('data',c=>{p.out+=c;});p.stderr.on('data',c=>{p.err+=c;});
 p.exited=new Promise(resolve=>p.once('exit',(code,signal)=>resolve({code,signal})));children.add(p);return p;
}
async function stop(p){if(!p)return;if(p.exitCode===null&&p.signalCode===null){const timer=setTimeout(()=>p.kill('SIGKILL'),5000);p.kill('SIGTERM');await p.exited;clearTimeout(timer);}children.delete(p);}
function get(pathname){return new Promise((resolve,reject)=>{const q=http.request(upstream+pathname,{timeout:3000},r=>{let s='';r.setEncoding('utf8');r.on('data',c=>{s+=c;});r.on('end',()=>resolve({status:r.statusCode,body:s}));});q.on('timeout',()=>q.destroy(Error('timeout')));q.on('error',reject);q.end();});}
async function live(p){for(let n=0;n<150;n++){assert(p.exitCode===null&&p.signalCode===null,'ホストが起動できません');try{if((await get('/health/live')).status===200)return;}catch{}await new Promise(r=>setTimeout(r,200));}throw Error('ホスト起動上限');}
async function until(fn,label,limit=300){for(let n=0;n<limit;n++){if(await fn())return;await new Promise(r=>setTimeout(r,200));}throw Error('待ち上限: '+label);}
function layout(name){const dir=path.join(root,name);const p=spawn(dotnet,[synthetic,'--migration-web-host','layout'],{cwd:path.dirname(synthetic),stdio:['ignore','pipe','pipe'],env:{...process.env,SEM_MIGRATION_STARTUP_DIRECTORY:dir}});let err='';p.stderr.on('data',c=>{err+=c;});return new Promise((resolve,reject)=>p.once('exit',code=>code===0?resolve(dir):reject(Error('合成配置の作成に失敗: '+err.slice(0,300)))));}
const cookies=dir=>JSON.parse(fs.readFileSync(path.join(dir,'cookies.json'),'utf8'));
const status=dir=>JSON.parse(fs.readFileSync(path.join(dir,'data','migration-status.json'),'utf8'));
function productEnv(dir){return {SEM_APPLICATION_MODE:'authenticated',SEM_AUTH_ORIGIN:base,SEM_AUTH_DATABASE:path.join(dir,'data','sem.sqlite'),SEM_AUTH_KEYS_DIRECTORY:path.join(dir,'data','keys'),SEM_AUTH_BACKUP_DIRECTORY:path.join(dir,'startup'),SEM_BACKUP_DIRECTORY:path.join(dir,'backup'),SEM_AUTH_TRUSTED_PROXIES:'127.0.0.1'};}
const leak=(text,dir)=>text.includes(root)||text.includes(dir)||/synthetic-(admin|privileged|general)|stamp|Exception|   at /.test(text);

// 利用者ごとのブラウザー文脈（合成Cookieだけを持つ）。localhost 以外への通信は止めて数える。
async function context(dir,who){
 const c=await browser.newContext({ignoreHTTPSErrors:true});c.errors=[];c.external=[];c.runs=0;
 await c.route('**/*',route=>{const u=new URL(route.request().url());if(u.hostname!=='localhost'){c.external.push(u.hostname);return route.abort();}if(route.request().method()==='POST'&&u.pathname==='/api/maintenance/migrations/runs')c.runs++;return route.continue();});
 if(who)await c.addCookies([{name:'__Host-SEM-Auth',value:cookies(dir)[who],url:base+'/',secure:true,httpOnly:true,sameSite:'Strict'}]);
 return c;
}
async function newPage(c){const page=await c.newPage();page.on('pageerror',e=>c.errors.push(e.message));return page;}
// 管理者以外（未ログイン・一般）には保留の存在・理由を示さない：汎用メンテナンス画面（scriptなし）と、APIは本文なしの404。
// codePage＝コードの経路がある配置（製品）：同じ文の画面にコードの入力欄だけが加わる（状態・理由は示さない）。
async function generic(dir,who,label,applying=false,codePage=false){
 const c=await context(dir,who);const page=await newPage(c);
 const r=await page.goto(base+'/');
 const html=await page.content();
 if(codePage)check(r.status()===503&&(await page.locator('h1').innerText())==='メンテナンス中です'&&await page.locator('#mc-code').count()===1&&await page.locator('script').count()===1,label+'：メンテナンス画面とコードの入力欄（503・scriptは1つ）');
 else check(r.status()===503&&(await page.locator('h1').innerText())==='メンテナンス中です'&&await page.locator('script').count()===0,label+'：汎用メンテナンス画面（503・scriptなし）');
 check(!/migration|保留|manual|backup|\d{14}_/i.test(html)&&!leak(html,dir),label+'：保留・理由・migration名・利用者情報を出さない');
 // 汎用画面はCSPで通信できないので、同じCookieを持つ文脈の要求で確かめる。
 // 適用中はDBを読まないので、Cookieのある要求（実行を受け付けた本人以外）は利用者を確かめず汎用の 503 maintenance（保留の有無・理由は示さない）。
 for(const pathname of['/api/maintenance/migrations','/api/maintenance/csrf']){const api=await c.request.get(base+pathname);const body=await api.text();
  check(applying&&who?api.status()===503&&body==='{"reason":"maintenance"}':api.status()===404&&body==='',label+'：'+pathname+(applying&&who?' は汎用の503 maintenance':' は本文なしの404'));}
 check(c.errors.length===0&&c.external.length===0,label+'：例外・外部通信0');
 await c.close();
}
const liveText=page=>page.locator('#mg-live').innerText();
async function layoutChecks(page,label){
 for(const width of[320,390,768,1440])for(const colorScheme of['light','dark']){
  await page.setViewportSize({width,height:844});await page.emulateMedia({colorScheme});
  check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),label+'：幅'+width+'・'+colorScheme+'で横はみ出しなし');
 }
 await page.setViewportSize({width:1280,height:900});await page.emulateMedia({colorScheme:'light'});
}
async function heldScreen(page,dir,label){
 await until(async()=>{try{return JSON.parse((await get('/health/ready')).body).status==='migration-held';}catch{return false;}},label+'：保留の判定');
 const r=await page.goto(base+'/');
 check(r.status()===503&&/default-src 'none'/.test(r.headers()['content-security-policy']||'')&&/no-store/.test(r.headers()['cache-control']||''),label+'：保留画面は 503・CSP・no-store');
 check((await page.locator('h1').innerText())===TITLE&&(await page.title()).includes('SEM'),label+'：管理者には保留画面');
 await until(async()=>(await page.locator('#mg-facts dd').count())>0,label+'：状態の表示');
 check(await page.locator('#mg-live[role="status"]').count()===1&&await page.locator('#mg-error[role="alert"]').count()===1,label+'：live region（status・alert）');
 check(!leak(await page.content(),dir),label+'：パス・利用者情報・例外本文を出さない');
}
async function runAndWait(page,label){
 const word=await page.locator('#mg-word').innerText();
 check(/^\d+件を適用する$/.test(word),label+'：確認語は「N件を適用する」');
 await page.fill('#mg-confirm',word);await page.locator('#mg-run').dblclick();
 return word;
}

(async()=>{try{
 const cert=path.join(root,'proxy.crt'),key=path.join(root,'proxy.key');execFileSync('openssl',['req','-x509','-newkey','rsa:2048','-nodes','-keyout',key,'-out',cert,'-days','1','-subj','/CN=localhost','-addext','subjectAltName=DNS:localhost'],{stdio:'ignore'});fs.chmodSync(key,0o600);
 proxy=https.createServer({cert:fs.readFileSync(cert),key:fs.readFileSync(key)},(req,res)=>{const q=http.request({hostname:'127.0.0.1',port:(19877+PO),path:req.url,method:req.method,headers:{...req.headers,'x-forwarded-proto':'https','x-forwarded-for':'127.0.0.1'}},up=>{res.writeHead(up.statusCode,up.headers);up.pipe(res);});q.on('error',()=>{res.writeHead(502);res.end();});req.pipe(q);});
 await new Promise(resolve=>proxy.listen((19876+PO),'127.0.0.1',resolve));
 browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||undefined,args:['--no-sandbox']});

 // 1. 合成ホスト：保留→実行→進捗→失敗（検証で注入）→固定語→再実行→成功→同じプロセスで通常へ。
 {const dir=await layout('flow');
  const host=start(synthetic,{SEM_MIGRATION_STARTUP_DIRECTORY:dir},['--migration-web-host','host']);await live(host);
  await generic(dir,null,'合成・未ログイン');await generic(dir,'general','合成・一般');
  const c=await context(dir,'admin');const page=await newPage(c);
  await heldScreen(page,dir,'合成・全体管理者');
  // 起動直後は判定の準備中（unavailable）で、画面が読み直して実行欄を出す。
  await until(()=>page.locator('#mg-form').isVisible(),'実行欄');
  check(await page.locator('#mg-form').isVisible()&&(await liveText(page)).includes('更新は保留中です'),'合成：保留中は確認語の入力欄を出す');
  check((await page.locator('#mg-pending li').count())>=1&&/^\d{14}_/.test(await page.locator('#mg-pending li .id').first().innerText()),'合成：未適用の更新の一覧（migration名）');
  await layoutChecks(page,'合成・保留画面');
  // 確認語の不一致は送らない（POSTなし）。
  await page.fill('#mg-confirm','適用する');await page.click('#mg-run');
  check((await page.locator('#mg-error').innerText()).includes('確認の文字列が一致しません')&&await page.locator('#mg-confirm[aria-invalid="true"]').count()===1&&c.runs===0,'合成：確認語の不一致は送信せず固定文・aria-invalid');
  check(await page.evaluate(()=>document.activeElement&&document.activeElement.id==='mg-confirm'),'合成：不一致のとき入力欄へフォーカス');
  // 失敗の注入：適用前バックアップの直後で待たせ、検証で失敗させる。二重押しでも送信は1回。
  fs.writeFileSync(path.join(dir,'hold-backup'),'');fs.writeFileSync(path.join(dir,'fail-verify'),'');
  await runAndWait(page,'合成・1回目');
  await until(async()=>(await liveText(page)).includes('更新を適用しています'),'適用中の表示');
  check(c.runs===1,'合成：二重押しでも実行の送信は1回');
  await until(async()=>(await page.locator('#mg-stages li[aria-current="step"]').count())===1,'進捗の段階');
  check((await page.locator('#mg-stages li[aria-current="step"]').innerText())==='適用前バックアップの作成：実行中','合成：進捗（適用前バックアップで待つ段階が実行中・aria-current）');
  check(await page.locator('#mg-run').isDisabled(),'合成：適用中は実行ボタンを押せない');
  await generic(dir,'general','合成・適用中の一般',true);await generic(dir,null,'合成・適用中の未ログイン',true);
  fs.rmSync(path.join(dir,'hold-backup'));
  await until(async()=>(await liveText(page)).includes('更新を適用できませんでした'),'失敗の表示');
  const failed=await liveText(page);
  check(failed.includes('（段階：検証）'),'合成：失敗は固定語（段階：検証）');
  const guide=await page.locator('#mg-guide').innerText();
  check(/適用前バックアップ：pre-migrate-\d{8}T/.test(guide)&&guide.includes('restore-backup'),'合成：失敗後は適用前バックアップ名と戻し方の固定文');
  check(!/synthetic failure|Exception/.test(await page.content()),'合成：例外本文を出さない');
  check(await page.evaluate(()=>document.activeElement&&document.activeElement.id==='mg-confirm'),'合成：失敗後は再実行の入力欄へフォーカス');
  check(status(dir).state==='failed'&&status(dir).stage==='verify'&&status(dir).trigger==='web'&&status(dir).attempts===1,'合成：状態ファイル failed verify web attempts=1');
  check((await page.locator('#mg-facts').innerText()).includes('1回（Webからの再実行は失敗後2回まで）'),'合成：失敗の回数と上限');
  // 原因を取り除いて再実行→成功→同じプロセスで通常ホストへ。
  fs.rmSync(path.join(dir,'fail-verify'));
  await runAndWait(page,'合成・再実行');
  await until(async()=>(await liveText(page)).includes('データベースの更新を適用しました'),'成功の表示');
  check(c.runs===2&&await page.locator('#mg-done').isVisible()&&await page.evaluate(()=>document.activeElement&&document.activeElement.id==='mg-reload'),'合成：成功の固定文・再読み込みボタンへフォーカス');
  await until(async()=>{try{const r=await get('/health/ready');return r.status===200&&JSON.parse(r.body).status==='fixture-normal';}catch{return false;}},'通常ホスト');
  check(host.exitCode===null&&status(dir).state==='applied'&&status(dir).trigger==='web','合成：同じプロセスで通常へ・状態ファイル applied web');
  await page.click('#mg-reload');await page.waitForURL(base+'/');
  check((await page.locator('h1').innerText())==='通常の画面（合成）','合成：再読み込みで通常の画面');
  check(c.errors.length===0&&c.external.length===0,'合成：例外・外部通信0');
  check(!leak(host.out+host.err,dir),'合成：ホストの出力に利用者情報・例外本文なし');
  await c.close();await stop(host);}

 // 1b. 合成ホスト（認証に関わる更新＝authSafe=false）：管理者のログインだけでは実行できない画面から、起動ログのコードへ進んで適用する。
 {const dir=await layout('unsafe');fs.writeFileSync(path.join(dir,'auth-unsafe'),'');
  const host=start(synthetic,{SEM_MIGRATION_STARTUP_DIRECTORY:dir},['--migration-web-host','host']);await live(host);
  const c=await context(dir,'admin');const page=await newPage(c);
  await heldScreen(page,dir,'認証の更新・全体管理者');
  await until(()=>page.locator('#mg-code').isVisible(),'コードの入力欄');
  check(await page.locator('#mg-form').isHidden()&&(await page.locator('#mg-guide').innerText()).includes('起動ログのコードを確認すると実行できます'),'認証の更新：実行欄の代わりにコードの入力欄');
  await layoutChecks(page,'認証の更新・入力欄');
  const code=()=>/^SEM_MAINTENANCE_CODE code=([0-9A-Z-]{19}) /m.exec(host.err)?.[1];
  await until(()=>!!code(),'コードの行');
  await page.fill('#mc-code','0000-0000-0000-0000');await page.click('#mc-submit');
  await until(async()=>(await page.locator('#mc-error').innerText())!=='','誤ったコードの表示');
  await page.fill('#mc-code',code());await page.click('#mc-submit');
  await until(()=>page.locator('#mg-form').isVisible(),'コード確認後の実行欄');
  check(await page.locator('#mg-code').isHidden(),'認証の更新：コード確認後は実行欄だけ');
  await runAndWait(page,'認証の更新');
  await until(async()=>(await liveText(page)).includes('データベースの更新を適用しました'),'認証の更新：成功の表示');
  check(c.runs===1&&status(dir).state==='applied'&&status(dir).trigger==='web'&&await page.locator('#mg-done').isVisible(),'認証の更新：取り直したCSRFで適用し、成功を表示');
  await until(async()=>{try{return JSON.parse((await get('/health/ready')).body).status==='fixture-normal';}catch{return false;}},'適用後の通常ホスト');
  await page.click('#mg-reload');await until(async()=>(await page.locator('h1').innerText())==='通常の画面（合成）','通常の画面');
  check(c.errors.length===0&&c.external.length===0&&!leak(host.out,dir),'認証の更新：例外・外部通信0・出力に秘密なし');
  await c.close();await stop(host);}

 // 1c. 合成ホスト：コードのセッションの適用中。実行者でない確認済みの管理者には処理中の固定文。適用中の再起動（中断）では、追跡中の画面が待ち続けずに入力欄へ戻る。
 {const dir=await layout('restart');fs.writeFileSync(path.join(dir,'auth-unsafe'),'');
  const env={SEM_MIGRATION_STARTUP_DIRECTORY:dir},args=['--migration-web-host','host'];
  let host=start(synthetic,env,args);await live(host);
  const code=()=>/^SEM_MAINTENANCE_CODE code=([0-9A-Z-]{19}) /m.exec(host.err)?.[1];
  const BUSY='別の操作を処理中です。時間をおいて再読み込みしてください。';
  const a=await context(dir,'admin');const adminPage=await newPage(a);
  await heldScreen(adminPage,dir,'処理中・管理者');await until(()=>adminPage.locator('#mg-code').isVisible(),'コードの入力欄');
  const c=await context(dir,null);const page=await newPage(c);
  await until(()=>!!code(),'コードの行');await page.goto(base+'/');
  await page.fill('#mc-code',code());await page.click('#mc-submit');
  await until(()=>page.locator('#mg-form').isVisible(),'コード確認後の実行欄');
  fs.writeFileSync(path.join(dir,'hold-backup'),'');
  await runAndWait(page,'再起動');
  await until(async()=>(await liveText(page)).includes('更新を適用しています'),'適用中の表示');
  await adminPage.fill('#mc-code','0000-0000-0000-0000');await adminPage.click('#mc-submit');
  await until(async()=>(await adminPage.locator('#mc-error').innerText())!=='','処理中の表示');
  check((await adminPage.locator('#mc-error').innerText())===BUSY,'処理中：確認済みの管理者の送信は固定文（コードの誤りと表示しない）');
  await adminPage.goto(base+'/');
  check((await adminPage.locator('body').innerText()).includes(BUSY)&&await adminPage.locator('#mc-code').count()===0,'処理中：開き直した画面も固定文（入力欄なし）');
  // 適用中のまま強制終了して再起動する（中断）。
  host.kill('SIGKILL');await host.exited;children.delete(host);fs.rmSync(path.join(dir,'hold-backup'));
  host=start(synthetic,env,args);await live(host);
  // 読み直しが起動の準備中に当たった場合は、汎用画面が自分で読み直して入力欄になる。
  await until(async()=>(await page.locator('h1').innerText())==='メンテナンス中です'&&await page.locator('#mc-code').count()===1,'再起動の後は追跡中の画面が入力欄へ戻る',150);
  check(await page.locator('#mc-code').count()===1,'再起動：適用中と表示し続けず、コードの入力欄へ戻る');
  check(a.errors.length===0&&a.external.length===0&&c.errors.length===0&&c.external.length===0,'再起動：例外・外部通信0');
  await a.close();await c.close();await stop(host);}

 // 2. 実製品ホスト：同じ合成配置で保留画面。root では人が解消できない理由（backup-unavailable）＝固定の運用者コマンドの案内だけ。
 {const dir=await layout('product');
  const host=start(web,productEnv(dir));await live(host);
  await until(()=>/^SEM_MAINTENANCE_CODE /m.test(host.err),'製品のコードの行');
  await generic(dir,null,'製品・未ログイン',false,true);await generic(dir,'general','製品・一般',false,true);
  const c=await context(dir,'privileged');const page=await newPage(c);
  await heldScreen(page,dir,'製品・特権管理者');
  // 起動直後は判定の準備中（unavailable）で、画面が読み直して確定した表示へ進む。
  await until(async()=>!(await page.locator('#mg-guide').innerText()).includes('状態を確認できませんでした'),'製品の判定');
  if(asRoot){
   const guide=await page.locator('#mg-guide').innerText();
   check(!(await page.locator('#mg-form').isVisible())&&guide.includes('この理由はWebからは解消できません')&&guide.includes('apply-migrations'),'製品（root）：backup-unavailable は実行欄なし・固定の運用者コマンドの案内');
   check((await page.locator('#mg-facts').innerText()).includes('バックアップ先を使用できません'),'製品（root）：理由は固定文');
   await layoutChecks(page,'製品・案内');
   check(status(dir).state==='held'&&status(dir).reason==='backup-unavailable','製品（root）：状態ファイル held backup-unavailable');
  }else{
   check(await page.locator('#mg-form').isVisible(),'製品：実行欄を出す');
   await runAndWait(page,'製品');
   await until(async()=>(await liveText(page)).includes('データベースの更新を適用しました'),'製品の成功の表示',600);
   await until(async()=>{try{const r=await get('/health/ready');return r.status===200&&JSON.parse(r.body).status==='mock-ui-ready';}catch{return false;}},'製品の通常起動',600);
   check(c.runs===1&&host.exitCode===null&&status(dir).state==='applied'&&status(dir).trigger==='web','製品：Webから適用→同じプロセスで通常起動・状態ファイル applied web');
   check(fs.readdirSync(path.join(dir,'backup')).some(n=>/^pre-migrate-/.test(n)),'製品：適用前バックアップを作る');
  }
  check(c.errors.length===0&&c.external.length===0,'製品：例外・外部通信0');
  check(!leak(host.out+host.err,dir),'製品：ホストの出力に利用者情報・例外本文なし');
  await c.close();await stop(host);}

 console.log(`保留時のWebの集中検査 ${checks}検査: 成功（合成DB・合成鍵・合成Cookie・合成HTTPSのみ。${asRoot?'製品の実行はrootのため案内のみ。':''}実DB・実volume・実機は未確認）`);
}catch(e){console.error('診断: 直前に成功した検査='+lastCheck);for(const p of children)console.error('診断: 子の標準エラー（末尾）\n  '+(p.err||'').split('\n').slice(-8).join('\n  '));console.error(e);process.exitCode=1;}
finally{for(const p of[...children])await stop(p);if(browser)await browser.close();if(proxy)proxy.close();fs.rmSync(root,{recursive:true,force:true});}})();
