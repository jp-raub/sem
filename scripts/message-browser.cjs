'use strict';
module.exports=async function({page,context,reference,base,check,database,readLimits}){
 console.log('本人メッセージ: APIと画面');
 // 既読保存（WP08-B）の観測：合成DBを読取専用で直接見る。送信先・本文・コンソールに本文／件名が出ないことも同時に記録する。
 const {DatabaseSync}=require('node:sqlite');const db=new DatabaseSync(database,{readOnly:true});db.exec('PRAGMA busy_timeout=5000');
 const readAt=id=>db.prepare('SELECT ReadAt FROM Messages WHERE Id=?').get(id)?.ReadAt??null;
 const posts=[],consoleTexts=[],urls=[];
 page.on('request',r=>{const u=new URL(r.url());urls.push(u.pathname+u.search+u.hash);if(r.method()==='POST'&&/\/api\/ui\/messages\//.test(u.pathname))posts.push({path:u.pathname,query:u.search,body:r.postData()});});
 page.on('console',m=>consoleTexts.push(m.text()));
 const api='/api/ui/messages',res=await context.request.get(base+api),box=await res.json(),last=await(await context.request.get(base+api+'/page/1')).json();
 check(res.ok()&&res.headers()['cache-control'].includes('no-store')&&box.actorId==='synthetic-user'&&box.messages.length===100&&box.hasMore,'本人の最新100件・no-store');check(!JSON.stringify(box).includes('OTHER_')&&!JSON.stringify(box).includes('合成本文'),'一覧に他人・本文を含めない');check((await context.request.get(base+api+'/other-message')).status()===404&&(await context.request.get(base+api+'/missing')).status()===404,'他人のID参照は欠損と同じ404');check((await context.request.get(base+api+'?user=other')).status()===400&&(await context.request.post(base+api)).status()===405&&(await context.request.get(base+api+'/page/-1')).status()===400,'他人指定・書込・負ページを拒否');
 await page.goto(base+'/#/messages');await page.waitForSelector('[data-message-open]');check((await page.locator('.brand span').textContent()).includes('合成セッション'),'保存済みサイト名をメッセージ画面でも保持');{const html=await page.evaluate(async()=>(await fetch('/',{credentials:'omit'})).text());check(html.includes('<title>合成セッション</title>')&&html.includes('<span>合成セッション<small>')&&!html.includes('SESSION ROOM<small>'),'ログイン前の / のタイトルと見出しにもサービス名が入る');}check(await page.locator('#unread-count').textContent()==='52'&&await page.locator('#nav a[href="#/messages"]').count()===1&&await page.locator('#header-drawer a[href="#/messages"]').count()===0,'通知と全件未読数を常設しdrawerへ隠さない');check(await page.locator('.inbox-message').count()===100&&await page.locator('[data-message-open]').first().textContent()==='<img src=x> 合成メッセージ','新しい順で本人件名を文字表示');check(await page.locator('.message-box img,.message-box script').count()===0,'件名のHTMLを実行しない');
 await page.locator('[data-message-open]').first().click();await page.waitForSelector('#dialog-body h3');check(await page.locator('#dialog-body h3').textContent()==='<img src=x> 合成メッセージ'&&(await page.locator('#dialog-body p').first().textContent()).includes('<script>合成本文</script>'),'本文もHTMLでなく文字');check(await page.locator('#dialog-body br').count()===1&&await page.locator('#dialog-body img,#dialog-body script,#dialog-body a').count()===0,'本文改行を保持し不明なリンクを創作しない');check(await page.locator('#cancel').isHidden()&&await page.locator('#modal-submit').textContent()==='閉じる','閲覧専用は閉じる1つ');await page.locator('#modal-submit').click();await page.waitForFunction(()=>!document.querySelector('#dialog').open);check((await(await context.request.get(base+api+'/unread')).json()).count===52&&posts.length===0&&await page.locator('#unread-count').textContent()==='52','保存済みの既読メッセージを開いても要求を送らず、未読数も変えない');
 console.log('本人メッセージ: 既読保存');
 const unreadApi=async()=>(await(await context.request.get(base+api+'/unread')).json()).count;
 const rowBadge=id=>page.locator(`.inbox-message:has([data-message-open="${id}"]) .badge`);
 const closeDialog=async()=>{await page.locator('#modal-submit').click();await page.waitForFunction(()=>!document.querySelector('#dialog').open);};
 const openMessage=async id=>{await page.locator(`[data-message-open="${id}"]`).click();await page.waitForSelector('#dialog-body h3, #dialog-body:not(:has(*))').catch(()=>{});};
 const savedText=()=>document.querySelector('#message-read-status')?.textContent||'';
 check(await rowBadge('m101').textContent()==='未読'&&readAt('m101')===null,'（前提）m101は未読で保存なし');
 await openMessage('m101');await page.waitForFunction(()=>(document.querySelector('#message-read-status')?.textContent||'').includes('既読として保存しました'));
 check(!(await page.locator('#dialog-body').textContent()).includes('推測'),'通知の本文の下に、開発者向けの文（遷移先を推測していない旨）を出さない');
 check(posts.length===1&&posts[0].path===api+'/m101/read'&&posts[0].query===''&&posts[0].body==='{}','未読の本文を表示した後に、そのメッセージの既読だけを本文なしの{}で保存');
 check(readAt('m101')!==null&&readAt('m101')>1e9&&readAt('m097')===null&&readAt('m099')===null,'サーバーへ本人宛の1件だけ既読時刻（Unix秒）を保存');
 check(await page.locator('#unread-count').textContent()==='51'&&await unreadApi()===51&&await rowBadge('m101').textContent()==='既読','未読数と一覧の既読表示はサーバーが確認した値で更新（52→51）');
 await closeDialog();await page.reload();await page.waitForSelector('[data-message-open]');
 check(await page.locator('#unread-count').textContent()==='51'&&await rowBadge('m101').textContent()==='既読'&&await rowBadge('m100').textContent()==='既読'&&await rowBadge('m099').textContent()==='未読','再読込後も既読と減った未読数を保持し、他のメッセージの状態は変えない');
 const before=posts.length;await openMessage('m101');await page.waitForSelector('#message-read-status',{state:'attached'});await page.waitForTimeout(200);
 check(posts.length===before&&await page.locator('#message-read-status').textContent()==='','既読済みのメッセージを開き直しても要求を送らない');await closeDialog();
 const csrf=(await(await context.request.get(base+'/api/auth/csrf')).json()).token,hdr={Origin:base,'X-CSRF-TOKEN':csrf,'Content-Type':'application/json'};
 const other=await context.request.post(base+api+'/other-message/read',{headers:hdr,data:'{}'});
 check(other.status()===404&&readAt('other-message')===null&&(await context.request.post(base+api+'/missing/read',{headers:hdr,data:'{}'})).status()===404,'別ユーザー宛・存在しないIDの既読保存は同じ404で、他人の未読は変わらない');
 const replay=await context.request.post(base+api+'/m101/read',{headers:hdr,data:'{}'}),first=readAt('m101');check(replay.status()===200&&(await replay.json()).unread===51&&readAt('m101')===first,'再送は200で最初の既読時刻を保持');
 check((await context.request.post(base+api+'/m099/read',{data:'{}',headers:{'Content-Type':'application/json'}})).status()!==200&&readAt('m099')===null,'Origin・CSRFなしの既読保存は拒否され保存されない');
 for(const failure of[{status:503,body:''},{status:429,contentType:'application/json',body:'{"error":"x"}'},{status:200,contentType:'application/json',body:'{"read":true,"unread":999,"extra":1}'}]){
  await page.route('**'+api+'/m099/read',r=>r.fulfill(failure));await openMessage('m099');await page.waitForFunction(()=>(document.querySelector('#message-read-status')?.textContent||'').includes('保存できませんでした'));
  check((await page.locator('#dialog-body p').first().textContent()).includes('合成本文 99')&&await page.locator('#unread-count').textContent()==='51'&&await rowBadge('m099').textContent()==='未読'&&readAt('m099')===null,'既読保存の失敗（'+failure.status+'）でも本文は読め、未読表示と未読数は変えず「保存できませんでした」と案内');
  await closeDialog();await page.unroute('**'+api+'/m099/read');}
 readLimits?.splice(0,readLimits.length,...readLimits.filter(x=>!x.endsWith('/read')));// 検査が注入した429は製品の実際の読取制限ではない
 const bodyFailPosts=posts.length;await page.route('**'+api+'/m097',r=>r.fulfill({status:503,body:''}));await openMessage('m097');await page.waitForFunction(()=>document.querySelector('#dialog-body')?.textContent.includes('表示できません'));await page.waitForTimeout(200);
 check(posts.length===bodyFailPosts&&readAt('m097')===null&&await page.locator('#unread-count').textContent()==='51','本文の取得に失敗したときは既読保存を送らない');await closeDialog();await page.unroute('**'+api+'/m097');
 await openMessage('m099');await page.waitForFunction(()=>(document.querySelector('#message-read-status')?.textContent||'').includes('既読として保存しました'));check(await page.locator('#unread-count').textContent()==='50'&&readAt('m099')!==null&&await unreadApi()===50,'失敗後に開き直すと保存でき、未読数は保存済みの値（50）');await closeDialog();
 await page.route('**'+api+'/m097/read',r=>r.fulfill({status:401,body:''}));await openMessage('m097');await page.waitForSelector('#login-form');
 check(await page.locator('.inbox-message,#unread-count,#dialog-body h3').count()===0&&await page.locator('#dialog').evaluate(d=>!d.open)&&readAt('m097')===null,'既読保存が401なら本人の件名・未読数・本文を消して再ログインへ');await page.unroute('**'+api+'/m097/read');await page.goto(base+'/#/messages');await page.reload();await page.waitForSelector('[data-message-open]');
 let heldRead;await page.route('**'+api+'/m095/read',r=>{heldRead=r;});await openMessage('m095');await page.waitForFunction(()=>document.querySelector('#message-read-status'));await page.waitForTimeout(150);await page.evaluate(()=>location.hash='#/profile');await page.waitForSelector('#edit-profile');
 if(heldRead)await heldRead.fulfill({status:200,contentType:'application/json',body:JSON.stringify({read:true,unread:7})}).catch(()=>{});await page.unroute('**'+api+'/m095/read');await page.waitForTimeout(200);check(await page.locator('#unread-count').textContent()!=='7','画面移動後に遅れて届いた既読結果を古い画面へ適用しない');
 await page.goto(base+'/#/messages');await page.waitForSelector('[data-message-open]');
 check(await page.evaluate(()=>![localStorage,sessionStorage].some(st=>Object.keys(st).some(k=>/message|m\d{3}|既読|unread|read/i.test(k+' '+st.getItem(k))))),'既読保存でlocalStorage／sessionStorageへ既読・メッセージの状態を保存しない');
 check(posts.every(p=>p.body==='{}'&&p.query===''&&/^\/api\/ui\/messages\/m\d{3}\/read$/.test(p.path)),'送信はIDだけの既読要求で、本文・件名・別ユーザー指定を含まない');
 const seen=JSON.stringify({urls,consoleTexts});check(!seen.includes('合成メッセージ')&&!seen.includes('合成本文')&&!seen.includes('<script>')&&!page.url().includes('合成'),'URL・要求・consoleに本文・件名を出さない');
 check(readAt('other-message')===null&&db.prepare("SELECT COUNT(*) c FROM Messages WHERE UserId='synthetic-user' AND ReadAt IS NOT NULL").get().c===51+2,'既読は保存した分（m101・m099の2件）だけ増え、他人は不変');
 await page.locator('#messages-next').click();await page.waitForFunction(()=>document.querySelectorAll('.inbox-message').length===3);check(await page.locator('#messages-next').isDisabled()&&(await page.locator('.inbox-message').last().textContent()).includes('日時不明'),'古い3件・時刻欠損・末尾を区別');await page.locator('#messages-prev').click();await page.waitForFunction(()=>document.querySelectorAll('.inbox-message').length===100);check(await page.locator('#messages-prev').isDisabled(),'先頭ページへ復帰');
 const boxNow=await(await context.request.get(base+api)).json(),lastNow=await(await context.request.get(base+api+'/page/1')).json();
 const messages=[...boxNow.messages,...lastNow.messages].map(m=>({Id:m.id,UserId:'u1',EventId:'e1',Title:m.title,Body:m.id==='m102'?'<script>合成本文</script>\n二行目':'合成本文',CreatedAt:m.createdAt||'1970-01-01T00:00:00Z',ReadAt:m.isRead?'2030-11-14T03:04:00Z':null}));await reference.evaluate(messages=>{localStorage.setItem('session-room-operations-v19',JSON.stringify({events:{},messages,audit:[]}));localStorage.setItem('session-room-progress-v20',JSON.stringify({events:{},messages:[],audit:[]}));sessionStorage.setItem('session-room-user','u1');location.hash='#/messages';},messages);await reference.reload();await reference.waitForSelector('.message-box .inbox-message');
 const geometry=p=>p.evaluate(()=>{const st=s=>{const e=document.querySelector(s),c=getComputedStyle(e);return[c.fontFamily,c.fontSize,c.padding,c.margin,c.borderRadius,c.backgroundColor,c.color,c.display,c.textAlign];};return {panel:st('.message-box'),heading:st('.message-box h1'),article:st('.inbox-message'),title:st('.message-title'),badge:st('.inbox-message .badge'),time:st('.inbox-message small')};});
 for(const width of[320,390,768,1440])for(const mode of['light','dark']){for(const p of[page,reference]){await p.setViewportSize({width,height:900});await p.emulateMedia({colorScheme:mode});await p.waitForFunction(m=>document.documentElement.dataset.mode===m,mode);}const a=await geometry(page),b=await geometry(reference);if(JSON.stringify(a)!==JSON.stringify(b))console.error('メッセージ形状差 '+JSON.stringify({width,mode,a,b}));check(JSON.stringify(a)===JSON.stringify(b),'最終mockのボックス・行・件名・既読・時刻の字体／余白／明暗一致');check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'メッセージ一覧の狭幅横はみ出しなし');}
 if(process.env.SEM_SYNTHETIC_SCREENSHOTS){const fs=require('node:fs'),path=require('node:path'),dir=process.env.SEM_SYNTHETIC_SCREENSHOTS;fs.mkdirSync(dir,{recursive:true});await page.setViewportSize({width:390,height:844});await page.screenshot({path:path.join(dir,'message-box-390.png')});}
 console.log('本人メッセージ: 失敗・遅延・失効');
 await page.route('**'+api,r=>r.fulfill({status:503,body:''}));await page.reload();await page.waitForSelector('#retry-messages');check(await page.locator('.inbox-message').count()===0&&(await page.locator('#app').textContent()).includes('ないとは限りません'),'取得失敗で古い件名・偽の空表示なし');await page.unroute('**'+api);await page.locator('#retry-messages').click();await page.waitForSelector('[data-message-open]');
 for(const bad of[{...box,actorId:'other'},{...box,messages:[{...box.messages[0],body:'PRIVATE_EXTRA'}]},{...box,messages:[box.messages[0],box.messages[0]]}]){await page.route('**'+api,r=>r.fulfill({status:200,contentType:'application/json',body:JSON.stringify(bad)}));await page.reload();await page.waitForSelector('#retry-messages');check(await page.locator('.inbox-message').count()===0,'別人・本文混入・重複IDの一覧を拒否');await page.unroute('**'+api);}await page.locator('#retry-messages').click();await page.waitForSelector('[data-message-open]');
 let held;await page.route('**'+api+'/m102',r=>{held=r;});await page.locator('[data-message-open]').first().click();await page.waitForFunction(()=>document.querySelector('#dialog').dataset.messageId==='m102');await page.evaluate(()=>location.hash='#/profile');await page.waitForSelector('#edit-profile');if(held)await held.fulfill({status:200,contentType:'application/json',body:JSON.stringify({actorId:'synthetic-user',id:'m102',title:'LATE_TITLE',body:'LATE_BODY',createdAt:null,isRead:false})}).catch(()=>{});await page.unroute('**'+api+'/m102');check(await page.locator('#dialog').evaluate(d=>!d.open)&&!(await page.locator('#app').textContent()).includes('LATE_BODY'),'遷移後の遅延本文を破棄');
 await page.route('**'+api+'/unread',r=>r.fulfill({status:503,body:''}));await page.reload();await page.waitForSelector('#edit-profile');check(await page.locator('#unread-count').textContent()==='—','未読取得失敗を0件と表示しない');await page.unroute('**'+api+'/unread');
 await page.goto(base+'/#/messages');await page.waitForSelector('[data-message-open]');await page.route('**'+api,r=>r.fulfill({status:401,body:''}));await page.reload();await page.waitForSelector('#login-form');check(await page.locator('.inbox-message,#unread-count').count()===0,'401で本人件名・未読数を消す');await page.unroute('**'+api);await page.reload();await page.waitForSelector('[data-message-open]');await page.goto(base+'/#/');await page.waitForSelector('#signed-in-person');
 console.log('本人メッセージ: 削除');
 await page.goto(base+'/#/messages');await page.waitForSelector('[data-message-open]');
 const exists=id=>db.prepare("SELECT COUNT(*) c FROM Messages WHERE Id=?").get(id).c;
 const totalBefore=db.prepare("SELECT COUNT(*) c FROM Messages").get().c,unreadBefore=await unreadApi();
 await openMessage('m101');await page.waitForSelector('#message-delete');await page.waitForFunction(()=>(document.querySelector('#message-read-status')?.textContent||'').length>=0);
 await page.locator('#message-delete').click();await page.waitForTimeout(150);
 check(exists('m101')===1&&await page.locator('#message-delete').textContent()==='本当に削除する','1回目の押下では削除せず、確認の表示に変わる');
 await page.locator('#message-delete').click();await page.waitForFunction(()=>!document.querySelector('#dialog')?.open);
 check(exists('m101')===0&&db.prepare("SELECT COUNT(*) c FROM Messages").get().c===totalBefore-1&&exists('other-message')===1,'2回目の押下で本人の1件だけ削除され、他人の通知は残る');
 check(await page.locator('[data-message-open="m101"]').count()===0&&await unreadApi()===unreadBefore,'一覧から消え、既読だったので未読数は変わらない');
 await page.reload();await page.waitForSelector('[data-message-open]');
 check(await page.locator('[data-message-open="m101"]').count()===0&&exists('m101')===0,'再読み込みしても削除した通知は戻らない');
 // 設問つきの要確認通知の回答欄（V32の不具合：ダイアログ本文は外側の<form>の中にあり、入れ子の<form>が捨てられて「回答を送信」で画面が閉じるだけになった）。
 // 応答は模擬で、検査するのは画面の動き（閉じない・回答を1回だけ送る・結果の文言）。サーバー側の保存は EventAdmin／Notification の検査が見る。
 console.log('本人メッセージ: 設問つきの要確認通知の回答');
 const qBody={actorId:'synthetic-user',answers:{},body:'合成の設問つき通知',confirm:'question',confirmedAt:null,createdAt:'2030-11-14T03:00:00Z',id:'m100',isRead:true,questions:[{id:'noq:q1',required:true,text:'合成の設問',type:'YesNo'}],title:'設問つきの合成通知'};
 const answerPosts=[];
 await page.route('**'+api+'/m100',r=>r.request().method()==='GET'?r.fulfill({status:200,contentType:'application/json',body:JSON.stringify(qBody)}):r.fallback());
 await page.route('**'+api+'/m100/answers',r=>{answerPosts.push(JSON.parse(r.request().postData()||'{}'));r.fulfill({status:200,contentType:'application/json',body:JSON.stringify({read:true,unread:0,confirmedAt:'2030-11-14T03:05:00Z'})});});
 await page.locator('[data-message-open="m100"]').click();await page.waitForSelector('#message-answers-submit');
 check(await page.locator('#message-answers-submit').textContent()==='回答を送信'&&await page.locator('#modal-form #message-answers').count()===1&&await page.locator('form#message-answers').count()===0,'設問つきの通知は、入れ子の<form>を使わず回答欄を出す');
 await page.locator('#dialog-body select[data-qid]').selectOption('YES');await page.locator('#message-answers-submit').click();
 await page.waitForFunction(()=>(document.querySelector('#message-answers-status')?.textContent||'').includes('回答を保存しました'));
 check(await page.locator('#dialog').evaluate(d=>d.open)&&answerPosts.length===1&&answerPosts[0].answers.length===1&&answerPosts[0].answers[0].questionId==='noq:q1'&&answerPosts[0].answers[0].value==='YES'&&(await page.locator('#message-answers-status').textContent())==='回答を保存しました。確認済みです。送信後も直せます。','「回答を送信」で画面は閉じず、回答を1回送って保存の文言を出す');
 await page.unroute('**'+api+'/m100/answers');await page.unroute('**'+api+'/m100');await closeDialog();
 const csrf2=(await(await context.request.get(base+'/api/auth/csrf')).json()).token,hdr2={Origin:base,'X-CSRF-TOKEN':csrf2,'Content-Type':'application/json'};
 const del=await context.request.post(base+api+'/other-message/delete',{headers:hdr2,data:'{}'});
 check(del.status()===404&&exists('other-message')===1&&(await context.request.post(base+api+'/m101/delete',{headers:hdr2,data:'{}'})).status()===404,'他人宛・削除済みのIDの削除は同じ404で、他人の通知は消えない');
 check((await context.request.post(base+api+'/m100/delete',{data:'{}',headers:{'Content-Type':'application/json'}})).status()!==200&&exists('m100')===1,'Origin・CSRFなしの削除は拒否され、削除されない');
 await page.goto(base+'/#/');await page.waitForSelector('#signed-in-person');
};
