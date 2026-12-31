'use strict';
module.exports=async function({page,context,reference,base,check,appearanceReady,readLimits}){
 console.log('通知管理: 本人の参照・閲覧権限・秘密値の除外');
 const root=await context.request.get(base+'/api/ui/notifications'),index=await root.json();
 const r=await context.request.get(base+'/api/ui/events/public/notifications'),v=await r.json(),before=JSON.stringify(v);
 check(root.ok()&&r.ok()&&r.headers()['cache-control'].includes('no-store'),'通知参照の実HTTPS・no-store');
 check(index.actorId==='synthetic-user'&&index.selected===null&&index.events.length===4,'現在本人の閲覧イベントだけを索引へ投影');
 check(v.selected.id==='public'&&v.selected.parts.length===4&&v.selected.parts.filter(p=>p.enabled).map(p=>p.id).join(',')==='opening,time','本人の開場・曲の保存ONを接続し他人の進行ONを除外');
 check(v.selected.parts.map(p=>p.kind).join(',')==='Opening,Song,Transition,Song'&&!v.selected.canManage,'開場・曲・進行と現在担当権限を分離');
 check(!/SENTINEL|deleted-or-missing|synthetic-member|@example|Endpoint|endpoint|Token|Hash|Armed|SecurityStamp|P256dh|Auth"/.test(before),'他人設定・古い対象・秘密列・メール・予約をDTOへ含めない');
 check(v.selected.rules[0].configured&&v.selected.rules[0].enabled&&v.selected.rules[1].configured&&!v.selected.rules[1].enabled,'管理ルールの保存済み有効・無効を正確に参照');
 check(v.selected.rules.every(r=>Object.keys(r).sort().join(',')==='configured,enabled,kind,leadMinutes,version'&&(r.leadMinutes===null||Number.isInteger(r.leadMinutes))&&Number.isInteger(r.version)&&r.version>=1),'管理ルールの版番号（整数）だけを追加で参照し、他の内部列を含まない');
 for(const id of['hidden','missing','invalid'])check((await context.request.get(base+'/api/ui/events/'+id+'/notifications')).status()===404,'担当外非公開・欠落・無効対象の同じ応答 '+id);
 const managed=await(await context.request.get(base+'/api/ui/events/managed/notifications')).json();check(managed.selected.canManage&&managed.selected.parts.length===0&&managed.selected.rules.every(r=>!r.configured&&!r.enabled),'担当非公開の参照と空パート・未設定OFF');
 const view=await(await context.request.get(base+'/api/ui/events/view/notifications')).json();check(view.selected.id==='view'&&view.selected.parts.length===0,'参加していない閲覧イベントも参照可能');
 for(const endpoint of['/api/ui/notifications','/api/ui/events/public/notifications']){check((await context.request.get(base+endpoint+'?user=other')).status()===400,'本人設定の対象ユーザー指定を拒否');check((await context.request.post(base+endpoint,{data:{enabled:true}})).status()===405,'通知参照で保存を受け付けない');}
 const writes=[];const watch=r=>{if(new URL(r.url()).origin===base&&!new URL(r.url()).pathname.startsWith('/api/ui/notification-kinds/')&&!['GET','HEAD','OPTIONS'].includes(r.method()))writes.push(r.method());};context.on('request',watch);
 // 画面を開く・選択・自動再取得では、ブラウザーAPIを「読む」だけ（WP24 PR④の契約）。許可要求・SW登録・購読の生成は「有効にする」を押したときだけで、この検査では押さない（押す検査は push-browser.cjs）。
 // 購読の取得（getSubscription）はService Workerの登録がある場合に画面へ入った時だけ呼ぶ。この検査の製品ホストにはVAPID鍵も登録もないため、ここでは0のまま。
 await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');
 await page.evaluate(()=>{window.__notifyCalls=0;for(const [target,name]of[[window.Notification,'requestPermission'],[window.ServiceWorkerContainer?.prototype,'register'],[window.PushManager?.prototype,'subscribe'],[window.PushManager?.prototype,'getSubscription']])if(target)target[name]=()=>{window.__notifyCalls++;throw Error('暗黙の通知操作禁止');};});
 check(await page.locator('.notification-definitions').count()===1&&await page.locator('#push-device-guide,#open-my-account-device').count()===0&&await page.locator('#my-notify-frame #push-device').count()===1&&await page.locator('#notification-event option').count()===5&&page.url().endsWith('#/account'),'通知設定はマイアカウントの枠（端末の通知・イベントの既定・本人のイベント設定を1つの枠に持つ）。旧URL（#/notifications/manage）は転送する');
 await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');
 check(await page.locator('[data-notification-part] input:checked').count()===2&&await page.locator('[data-notification-part] input').evaluateAll(e=>e.every(x=>!x.disabled)),'本人の保存ON/OFFを表示し、保存中でなければ操作できる（表示だけで保存・通信はしない）');
 check(await page.locator('#test-push,#deny-push,#mock-push-state').count()===0&&(await page.locator('#notification-selection').textContent()).includes('予定時刻の表示は実開始'),'テスト・デモ操作なし。予定・実績の違いを明示');
 // 端末の通知（T62 PR-3：通知管理からマイアカウントへ移した）。VAPID鍵のない環境では有効化・解除とも押せず、購読が無いことを未登録と表示する。
 await page.goto(base+'/#/account');await page.waitForSelector('#push-device #enable-push');check(await page.locator('#test-push,#deny-push,#mock-push-state').count()===0&&await page.locator('#enable-push').isDisabled()&&await page.locator('#disable-push').isDisabled(),'マイアカウント：テスト・デモ操作なし、VAPID鍵のない環境では有効化・解除とも押せない');
 await page.waitForFunction(()=>document.querySelector('#push-binding').textContent!=='確認しています');check(await page.locator('#push-binding').textContent()==='未登録'&&(await page.locator('#push-message').textContent()).includes('設定が完了していない'),'マイアカウント：購読が無いことを未登録と表示し（登録済みと推測しない）、設定未完了の案内を出す');
 // 種類ごとの通知設定（QNT9・36=A。旧「イベントの既定」の置き換え。マイアカウントの区画）：表示・保存・409・結果不明・「何分前」。
 await page.waitForSelector('#def-push-opening');
 const defState=()=>page.evaluate(()=>[...document.querySelectorAll('input[data-def]')].map(i=>i.id+':'+(i.type==='checkbox'?(i.checked?1:0):i.value)).join(','));
 const defBefore=await defState();
 check(defBefore.includes('def-push-opening:1')&&defBefore.includes('def-push-part-start:0')&&defBefore.includes('def-lead-opening:120')&&defBefore.includes('def-lead-preparation:10')&&defBefore.includes('def-lead-part-start:5')&&await page.locator('#def-mail-opening,#def-mail-preparation,#def-mail-part-start,#def-mail-progress-start').count()===0&&await page.locator('#save-defaults').isDisabled(),'種類ごとの設定は既定値（開催・曲準備はPushオン、曲開始はオフ。開催120分前・曲準備10分前・曲開始5分前。プッシュのみの種類にメールの欄は無い）で表示し、変更がなければ保存できない');
 check((await page.locator('#my-content-frame').textContent()).includes('作成済みのイベントの「あなたへの通知」が優先されます')&&await page.locator('#my-notify-frame').evaluate(e=>!e.closest('[hidden]')),'作成済みイベントが優先される旨を出す');
 await page.locator('#def-push-opening').uncheck();await page.locator('#def-lead-preparation').fill('15');check(await page.locator('#save-defaults').isEnabled(),'変更すると保存できる');
 await page.route('**/api/ui/notification-kinds/*',route=>route.request().method()==='POST'?route.fulfill({status:409,contentType:'application/json',body:'{"error":"x","code":"version"}'}):route.continue());
 await page.locator('#save-defaults').click();await page.waitForSelector('#reload-defaults');
 check((await page.locator('#defaults-status').textContent()).includes('他の操作で更新されています')&&!await page.locator('#def-push-opening').isChecked()&&await page.locator('#def-lead-preparation').inputValue()==='15','409は下書きを残して「最新を読み込む」を出す');
 await page.unroute('**/api/ui/notification-kinds/*');
 await page.route('**/api/ui/notification-kinds/*',route=>route.request().method()==='POST'?route.abort():route.continue());
 await page.locator('#save-defaults').click();await page.waitForFunction(()=>document.querySelector('#defaults-status')?.textContent.includes('結果を確認できませんでした'));
 check(!await page.locator('#def-push-opening').isChecked(),'結果不明は下書きを残し、自動では再送しない');
 await page.unroute('**/api/ui/notification-kinds/*');
 await page.locator('#def-lead-preparation').fill('0');await page.locator('#save-defaults').click();
 check((await page.locator('#defaults-status').textContent()).includes('1〜1440')&&await page.locator('#def-lead-preparation').inputValue()==='0','「何分前」が範囲外なら送らず、直す案内を出す');
 await page.locator('#def-lead-preparation').fill('15');
 await page.locator('#save-defaults').click();await page.waitForFunction(()=>document.querySelector('#defaults-status')?.textContent.includes('保存しました'));
 const kindsSaved=await(await context.request.get(base+'/api/ui/notification-kinds')).json();const kOf=id=>kindsSaved.kinds.find(k=>k.id===id);
 check(kOf('opening').savedPush===false&&kOf('preparation').leadMinutes===15&&kOf('opening').version>=1&&kOf('part-start').savedPush===false,'保存した設定をサーバーが返す（変えていない種類はそのまま）');
 await page.locator('#def-push-opening').check();await page.locator('#def-lead-preparation').fill('');await page.locator('#save-defaults').click();await page.waitForFunction(()=>document.querySelector('#defaults-status')?.textContent.includes('保存しました')&&document.querySelector('#def-lead-preparation').value==='10');
 const kindsBack=await(await context.request.get(base+'/api/ui/notification-kinds')).json();
 check(kindsBack.kinds.find(k=>k.id==='opening').savedPush===true&&kindsBack.kinds.find(k=>k.id==='preparation').leadMinutes===10,'元に戻した設定と、空欄で標準の分数に戻る操作も保存される');
 await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');
 check(await page.locator('#app img,#app script').count()===0&&(await page.locator('#notification-selection').textContent()).includes('<img src=x>'),'イベント題名をHTML実行せず文字表示');
 // 端末の区画をマイアカウントへ移したため、固定mockとの2区画の見た目比較は外した（Q60=A）。製品だけの検査（幅・明暗・はみ出し）に置き換える。
 for(const width of[320,390,768,1440])for(const mode of['light','dark']){await page.setViewportSize({width,height:900});await appearanceReady(page,mode);await page.mouse.move(2,2);check(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth&&document.querySelector('#my-notify-frame').getBoundingClientRect().right<=innerWidth),'通知設定の狭幅・明暗で文書横はみ出しなし（案内を含む）');}
 const countBefore=await page.locator('[data-notification-part]').count();let reads=0,blank=0;const observed=r=>{if(new URL(r.url()).pathname==='/api/ui/events/public/notifications')reads++;};page.on('request',observed);await page.evaluate(()=>{window.__notificationBlank=0;window.__notificationObserver=new MutationObserver(()=>{if(!document.querySelector('#notification-event')||!document.querySelector('[data-notification-part]'))window.__notificationBlank++;});window.__notificationObserver.observe(document.querySelector('#app'),{childList:true,subtree:true});});await page.waitForTimeout(8000);blank=await page.evaluate(()=>{window.__notificationObserver.disconnect();return window.__notificationBlank;});page.off('request',observed);check(reads===0&&blank===0&&await page.locator('[data-notification-part]').count()===countBefore,'通知設定の画面は定期取得で作り直さず（イベント詳細だけが自動で最新化される）、選択・参照行を保持し読込spinnerで一度も消さない');
 check(await page.evaluate(()=>window.__notifyCalls===0),'通知画面と選択・明暗変更で許可要求・購読取得／生成・SW登録0');await page.waitForTimeout(61000);
 await page.locator('#notification-event').selectOption('managed');await page.waitForSelector('input[data-rule-kind]');check(await page.locator('input[data-rule-kind]').count()===2&&await page.locator('#edit-notification-rules').count()===0&&await page.locator('input[data-rule-kind]').evaluateAll(e=>e.every(x=>!x.disabled&&!x.checked))&&(await page.locator('#notification-selection').textContent()).includes('対象パートはありません')&&!(await page.locator('#notification-selection').textContent()).includes('未接続'),'担当イベントの管理者は開催通知・準備通知をON/OFFでき、旧「未接続」の編集ボタンは出さない');
 await page.locator('#notification-event').selectOption('view');await page.waitForFunction(()=>document.querySelector('.notification-event-definition h3')?.textContent==='音楽セッション');check(await page.locator('input[data-rule-kind],#edit-notification-rules,#rule-notification-note').count()===0&&(await page.locator('#notification-selection').textContent()).includes('未設定（OFF）'),'担当外では管理操作を出さず未設定OFFを明示');
 await page.goto(base+'/#/account/notifications');await page.waitForSelector('#push-device');check(page.url().endsWith('/#/account')&&await page.locator('#push-device').count()===1,'旧端末設定URL（#/account/notifications）はマイアカウントの端末の通知へ置き換わる');await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');
 console.log('通知管理: 失敗・本人照合・遅延応答');
 for(const data of[{status:503,body:''},{status:200,contentType:'application/json',body:JSON.stringify({...index,actorId:'other'})},{status:200,contentType:'application/json',body:JSON.stringify({...index,endpoint:'PRIVATE'})},{status:200,contentType:'application/json',body:JSON.stringify({...index,selected:view.selected})}]){await page.route('**/api/ui/notifications',route=>route.fulfill(data));await page.reload();await page.waitForSelector('#retry-notifications');check(await page.locator('[data-notification-part],#notification-event,.notification-event-definition').count()===0&&(await page.locator('#app').textContent()).includes('OFFや0件とは限りません'),'失敗・別人・秘密追加・対象不一致DTOで古い設定を消す');await page.unroute('**/api/ui/notifications');}
 await page.locator('#retry-notifications').click();await page.waitForSelector('#notification-event');await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');
 await page.locator('#notification-event').selectOption('');await page.waitForFunction(()=>document.querySelector('#notification-event')?.value==='');
 let held,arrived;const incoming=new Promise(resolve=>arrived=resolve);await page.route('**/api/ui/events/public/notifications',route=>{held=route;arrived();});await page.locator('#notification-event').selectOption('public');await Promise.race([incoming,new Promise((_,reject)=>setTimeout(()=>reject(Error('通知要求待ち上限')),5000))]);await page.evaluate(()=>location.hash='#/');await page.waitForSelector('#signed-in-person');await held.fulfill({status:200,contentType:'application/json',body:before}).catch(()=>{});await page.unroute('**/api/ui/events/public/notifications');check(await page.locator('[data-notification-part],#notification-event').count()===0,'遷移後の遅延通知設定を別画面へ適用しない');
 await page.route('**/api/ui/events/public/notifications',route=>route.fulfill({status:404,body:''}));await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#retry-notifications');check(await page.locator('[data-notification-part]').count()===0,'対象の閲覧権限喪失で本人設定を消去');await page.unroute('**/api/ui/events/public/notifications');
 await page.route('**/api/ui/notifications',route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify({...index,events:[]})}));await page.locator('#retry-notifications').click();await page.waitForSelector('#notification-empty');check(await page.locator('[data-notification-part]').count()===0,'正常な閲覧イベント0件と読取失敗を分離');await page.unroute('**/api/ui/notifications');
 await page.route('**/api/ui/notifications',route=>route.fulfill({status:401,body:''}));await page.reload();await page.waitForSelector('#login-form');check(await page.locator('#notification-event,.notification-definitions').count()===0,'通知取得401で私有設定を消してログインへ');await page.unroute('**/api/ui/notifications');await page.reload();await page.waitForSelector('#notification-event');
 // 状態APIの値だけを合成し、許可を得る操作やPush購読を作らず4分岐を検査する。
 console.log('通知管理: 現在ブラウザーの許可状態分岐');
 for(const state of['default','granted','denied','unsupported']){const p=await context.newPage();await p.addInitScript(state=>{window.__notifyCalls=0;Object.defineProperty(window,'Notification',{configurable:true,value:state==='unsupported'?undefined:{permission:state,requestPermission(){window.__notifyCalls++;throw Error('許可要求禁止');}}});if(window.ServiceWorkerContainer)ServiceWorkerContainer.prototype.register=()=>{window.__notifyCalls++;throw Error('登録禁止');};if(window.PushManager){PushManager.prototype.subscribe=PushManager.prototype.getSubscription=()=>{window.__notifyCalls++;throw Error('購読禁止');};}},state);await p.goto(base+'/#/account');await p.waitForSelector('#browser-notification-permission');check(await p.locator('#browser-notification-permission').textContent()===({default:'未確認（未選択）',granted:'許可済み',denied:'拒否',unsupported:'非対応'})[state],'許可状態を実値として区別 '+state);await p.waitForFunction(()=>document.querySelector('#push-binding').textContent!=='確認しています');check(await p.locator('#push-binding').textContent()===(state==='unsupported'?'非対応':'未登録')&&await p.evaluate(()=>window.__notifyCalls===0),'許可状態から購読済み・本人紐付け済みと推測せず、許可要求・SW登録・購読の取得／生成は0 '+state);await p.close();}
  // 本人の開始通知（WP24 PR⑤）：チェックON/OFF・送信中の無効化・失敗/429/404/競合の巻き戻し・401。送信は POST /api/ui/events/{id}/notifications/starts/{rowId} {enabled} だけ。
 console.log('通知管理: 本人の開始通知の保存');
 const startPosts=[],startWatch=r=>{if(r.method()==='POST'&&new URL(r.url()).pathname.startsWith('/api/ui/events/public/notifications/starts/'))startPosts.push({path:new URL(r.url()).pathname,body:r.postData()});};page.on('request',startWatch);
 const START_URL='**/api/ui/events/public/notifications/starts/*';
 await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');
 const off=page.locator('[data-notification-part]:has(input:not(:checked)) input').first(),offId=await off.locator('xpath=ancestor::label').getAttribute('data-notification-part'),row=page.locator('[data-notification-part="'+offId+'"]'),box=row.locator('input');
 const serverOn=async()=>(await(await context.request.get(base+'/api/ui/events/public/notifications')).json()).selected.parts.find(p=>p.id===offId).enabled;
 check(!await box.isChecked()&&(await row.textContent()).includes('OFF')&&!await serverOn(),'開始通知の対象パートは既定OFF（保存前）');
 {const pg=await page.locator('body').textContent(),sn=await page.locator('.notification-event-definition').textContent();check(pg.includes('ONにした後の実開始から、通知を送ります（過去の開始は送りません）')&&sn.includes('実開始の記録から5分以内')&&sn.includes('端末の登録とサーバーの送信設定がある場合だけPush通知を送ります')&&sn.includes('保存は送信を意味せず、到達は保証されません')&&!/順次接続|まだ接続|送信済み|必ず届|届きました/.test(pg),'開始通知の説明：ONにした後の実開始から（過去の開始は送らない）・実開始から5分以内・送信条件・到達非保証。旧「順次接続中」は残らない');}
 // 送信中は無効化（連打しても1回）。保留中に応答を止めて確認する。
 let holdRoute,holdArrived;const holdSeen=new Promise(r=>holdArrived=r);await page.route(START_URL,route=>{holdRoute=route;holdArrived();});
 await box.click();await Promise.race([holdSeen,new Promise((_,j)=>setTimeout(()=>j(Error('保存要求待ち上限')),5000))]);
 check(await box.isDisabled()&&startPosts.length===1&&startPosts[0].path==='/api/ui/events/public/notifications/starts/'+offId&&startPosts[0].body==='{"enabled":true}','送信中は無効化され、本文は {enabled:true} だけ・1回だけ送る');
 await box.click({force:true,timeout:1000}).catch(()=>{});check(startPosts.length===1,'送信中の連打は追加送信しない');
 await holdRoute.continue();await page.unroute(START_URL);await page.waitForFunction(id=>{const i=document.querySelector('[data-notification-part="'+id+'"] input');return i&&!i.disabled&&i.checked;},offId);
 check((await row.textContent()).includes('ON')&&!(await row.textContent()).includes('OFF')&&await serverOn()&&(await page.locator('#start-notification-message').isHidden()),'保存成功でON表示・サーバーの保存値もON・エラー表示なし');
 // OFFへ戻す
 await box.click();await page.waitForFunction(id=>{const i=document.querySelector('[data-notification-part="'+id+'"] input');return i&&!i.disabled&&!i.checked;},offId);
 check(startPosts.length===2&&startPosts[1].body==='{"enabled":false}'&&!await serverOn()&&(await row.textContent()).includes('OFF'),'OFFへの保存で元へ戻る・サーバーもOFF');
 // 失敗・429・404・競合・通信不能は元へ戻して分かる文言を出す（保存値は変えない）。
 for(const [status,text,label]of[[500,'保存できませんでした','500'],[429,'操作が多すぎます','429'],[404,'見つかりません','404'],[409,'重なった','409']]){
  await page.route(START_URL,route=>route.fulfill({status,contentType:'application/json',body:JSON.stringify({message:'x'})}));
  await box.click();await page.waitForFunction(t=>document.querySelector('#start-notification-message')?.textContent.includes(t),text);
  if(status===429){const k=readLimits.findIndex(x=>x.startsWith('/api/ui/events/public/notifications/starts/'));if(k>=0)readLimits.splice(k,1);}/* 作った429は読取429の監視から除く */
  check(!await box.isChecked()&&!await box.isDisabled()&&(await row.textContent()).includes('OFF')&&!await serverOn()&&await page.locator('#start-notification-message').isVisible(),'保存失敗（'+label+'）はチェックを元へ戻し、利用者へ文言を表示・再操作できる');
  await page.unroute(START_URL);
 }
 await page.route(START_URL,route=>route.abort('failed'));await box.click();await page.waitForFunction(()=>document.querySelector('#start-notification-message')?.textContent.includes('通信できず'));check(!await box.isChecked()&&!await box.isDisabled()&&!await serverOn(),'通信不能は成功扱いにせず元へ戻す');await page.unroute(START_URL);
 await page.route(START_URL,route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify({enabled:false,version:3})}));await box.click();await page.waitForFunction(()=>document.querySelector('#start-notification-message')?.textContent.includes('重なった'));check(!await box.isChecked()&&!await serverOn(),'応答の値が要求と違う（競合）ときは応答の値へ合わせ、保存できなかったと表示');await page.unroute(START_URL);
 await page.route(START_URL,route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify({enabled:true})}));await box.click();await page.waitForFunction(()=>document.querySelector('#start-notification-message')?.textContent.includes('保存できませんでした'));check(!await box.isChecked()&&!await serverOn(),'形式不正の成功応答は成功扱いにしない');await page.unroute(START_URL);
 // 認証失効（401）：ログインへ戻し、私有設定を消す。
 await page.route(START_URL,route=>route.fulfill({status:401,body:''}));await box.click();await page.waitForSelector('#login-form');check(await page.locator('#notification-event,[data-notification-part]').count()===0,'保存の401でログインへ戻り、私有設定を残さない');await page.unroute(START_URL);
 await page.waitForTimeout(61000);page.off('request',startWatch);await page.reload();await page.waitForSelector('#notification-event');
 check(writes.length===startPosts.length&&writes.every(m=>m==='POST')&&JSON.stringify(await(await context.request.get(base+'/api/ui/events/public/notifications')).json())===before,'非GETは本人の開始通知POSTだけ（ON・OFF・失敗の試行分。実保存は2回）・保存値は最終的に元と同じ');context.off('request',watch);

 // 一括ボタン（T66）：「全曲」「自分が演奏者」は押した時点で各曲の設定を書き換える（ボタン自体は状態を持たない）。「個別に指定」は何も送らない。送信は POST …/notifications/starts {mode} だけ。
 console.log('通知管理: 開始通知の一括ボタン');
 await page.goto('about:blank');await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');
 const bulkPosts=[],bulkWatch=r=>{if(r.method()==='POST'&&new URL(r.url()).pathname==='/api/ui/events/public/notifications/starts')bulkPosts.push(r.postData());};page.on('request',bulkWatch);
 const serverParts=async()=>(await(await context.request.get(base+'/api/ui/events/public/notifications')).json()).selected.parts;
 const uiMatches=async sp=>{for(const p of sp){if(await page.locator('[data-notification-part="'+p.id+'"] input').isChecked()!==p.enabled)return false;}return true;};
 check(await page.locator('#start-bulk button').count()===3&&(await page.locator('#start-bulk').textContent()).replace(/\s/g,'')==='全曲自分が演奏者個別に指定','一括の3ボタン（全曲・自分が演奏者・個別に指定）を出す');
 await page.locator('[data-start-bulk-mode="Individual"]').click();
 {const t=await page.locator('#start-notification-message').textContent();check(bulkPosts.length===0&&/曲ごとのチェック/.test(t),'「個別に指定」は何も送らず、曲ごとのチェックで指定する案内を出す。実際：'+bulkPosts.length+'/'+t);}
 await page.locator('[data-start-bulk-mode="All"]').click();await page.waitForFunction(()=>/全曲の開始通知をONにしました/.test(document.querySelector('#start-notification-message')?.textContent||''));
 {const sp=await serverParts();check(bulkPosts.length===1&&bulkPosts[0]==='{"mode":"All"}'&&sp.filter(p=>p.kind==='Song').length>0&&sp.filter(p=>p.kind==='Song').every(p=>p.enabled)&&await uiMatches(sp),'「全曲」：本文は {mode:"All"} だけ・全曲がONになり、画面とサーバーの値が一致');}
 await page.locator('[data-start-bulk-mode="Mine"]').click();await page.waitForFunction(()=>/あなたが演奏者の曲だけONにし/.test(document.querySelector('#start-notification-message')?.textContent||''));
 const keep=await serverParts();check(bulkPosts.length===2&&bulkPosts[1]==='{"mode":"Mine"}'&&await uiMatches(keep),'「自分が演奏者」：本文は {mode:"Mine"} だけ・画面とサーバーの値が一致');
 {await page.route('**/api/ui/events/public/notifications/starts',route=>route.fulfill({status:500,contentType:'application/json',body:'{"error":"x"}'}));
  await page.locator('[data-start-bulk-mode="All"]').click();await page.waitForFunction(()=>/保存できませんでした/.test(document.querySelector('#start-notification-message')?.textContent||''));
  check(await uiMatches(keep)&&await page.locator('#start-bulk button:disabled').count()===0,'一括が失敗（500）のときは表示を変えず、案内を出し、ボタンを再び押せる');await page.unroute('**/api/ui/events/public/notifications/starts');}
 page.off('request',bulkWatch);
 // 管理ルール（WP25 PR⑦）：開催通知・準備通知のON/OFF。保存は POST …/notifications/rules/{opening|preparation} {enabled,expectedVersion} だけ。保存と配信は別（配信は次PR）。
 console.log('通知管理: 管理ルール（開催通知・準備通知）の保存');
 const ruleWrites=[],ruleGets=[],ruleWatch=r=>{const u=new URL(r.url());if(u.origin!==base)return;if(!['GET','HEAD','OPTIONS'].includes(r.method()))ruleWrites.push(r.method()+' '+u.pathname+' '+r.postData());else if(u.pathname.includes('/notifications/rules'))ruleGets.push(u.pathname);};
 page.on('request',ruleWatch);
 const RURL='**/api/ui/events/managed/notifications/rules/*',RP='/api/ui/events/managed/notifications/rules/';
 await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');await page.locator('#notification-event').selectOption('managed');await page.waitForSelector('input[data-rule-kind]');
 const opening=page.locator('input[data-rule-kind="OpeningReminder"]'),prep=page.locator('input[data-rule-kind="SongPreparation"]'),msg=page.locator('#rule-notification-message');
 const badge=k=>page.locator('[data-notification-rule="'+k+'"] .badge').textContent();
 const serverRule=async k=>(await(await context.request.get(base+'/api/ui/events/managed/notifications')).json()).selected.rules.find(r=>r.kind===k);
 const settle=k=>page.waitForFunction(k=>{const i=document.querySelector('input[data-rule-kind="'+k+'"]');return i&&!i.disabled;},k);
 const note=await page.locator('#rule-notification-note').textContent();
 check(note.includes('ONにした時点以降の予定だけが対象')&&note.includes('過去の予定は送りません')&&note.includes('端末の登録とサーバーの送信設定がある場合だけ')&&note.includes('予約に基づき')&&note.includes('到達は保証されません')&&!/順次接続|全体設定|未接続|まだ接続|必ず届|送信済み|配信しました/.test(note)&&await badge('OpeningReminder')==='未設定（OFF）'&&await badge('SongPreparation')==='未設定（OFF）'&&await msg.isHidden(),'ルール編集の説明：遡及しない・Push条件・予約に基づく配信・送信設定の条件・到達保証なし（成功を偽らない）。初期は未設定（OFF）');
 // 保存中は無効化（連打しても1回）。本文は {enabled,expectedVersion} だけ。
 let rHold,rArrived;const rSeen=new Promise(r=>rArrived=r);await page.route(RURL,route=>{rHold=route;rArrived();});
 await opening.click();await Promise.race([rSeen,new Promise((_,j)=>setTimeout(()=>j(Error('ルール保存要求待ち上限')),5000))]);
 check(await opening.isDisabled()&&ruleWrites.length===1&&ruleWrites[0]==='POST '+RP+'opening {"enabled":true,"expectedVersion":0}','保存中は無効化され、本文は {enabled:true,expectedVersion:0} だけ・1回だけ送る');
 await opening.click({force:true,timeout:1000}).catch(()=>{});check(ruleWrites.length===1,'保存中の連打は追加送信しない');
 await rHold.continue();await page.unroute(RURL);await settle('OpeningReminder');
 let sv=await serverRule('OpeningReminder');
 check(await opening.isChecked()&&await badge('OpeningReminder')==='有効'&&sv.enabled&&sv.version===1&&sv.configured&&(await msg.textContent()).includes('設定を保存しました。条件を満たす端末へ、配信可能な場合にPush通知を送ります（到達は保証されません）')&&(await msg.textContent()).includes('過去の予定は送りません')&&!/順次接続|全体設定|送信しました|送信済み|届きました/.test(await msg.textContent()),'保存成功でON・有効表示・サーバーも版1。保存と配信を区別し、過去の予定は送らない旨を表示');
 check(!await prep.isChecked()&&(await serverRule('SongPreparation')).version===0,'もう一方のルール（準備通知）へ波及しない');
 await prep.click();await settle('SongPreparation');check(ruleWrites[1]==='POST '+RP+'preparation {"enabled":true,"expectedVersion":0}'&&await prep.isChecked()&&(await serverRule('SongPreparation')).enabled,'準備通知は preparation 経路で独立して保存');
 await opening.click();await settle('OpeningReminder');sv=await serverRule('OpeningReminder');
 check(ruleWrites[2]==='POST '+RP+'opening {"enabled":false,"expectedVersion":1}'&&!await opening.isChecked()&&await badge('OpeningReminder')==='無効'&&sv.version===2&&!sv.enabled&&(await msg.textContent()).includes('設定を保存しました。OFFにしたため、以降この通知は送りません')&&!(await msg.textContent()).includes('過去の予定')&&!/順次接続|到達/.test(await msg.textContent()),'OFFへは直前の版を expectedVersion として送り、版2・無効表示（OFFでは遡及の注意を出さない）');
 // 失敗系は元へ戻し、日本語の文言を出す（保存値は変えない）。
 for(const [status,text,label]of[[500,'保存できませんでした','500'],[429,'操作が多すぎます','429'],[404,'編集できません','404'],[409,'重なった','409']]){
  await page.route(RURL,route=>route.fulfill({status,contentType:'application/json',body:JSON.stringify({message:'x'})}));
  await opening.click();await page.waitForFunction(t=>document.querySelector('#rule-notification-message')?.textContent.includes(t),text);
  if(status===429){const k=readLimits.findIndex(x=>x.startsWith(RP));if(k>=0)readLimits.splice(k,1);}/* 作った429は読取429の監視から除く */
  check(!await opening.isChecked()&&!await opening.isDisabled()&&await badge('OpeningReminder')==='無効'&&(await serverRule('OpeningReminder')).version===2&&await msg.isVisible()&&(await msg.textContent()).includes('元に戻しました'),'ルール保存失敗（'+label+'）はチェックを元へ戻し、文言を表示・再操作できる');
  await page.unroute(RURL);
 }
 await page.route(RURL,route=>route.abort('failed'));await opening.click();await page.waitForFunction(()=>document.querySelector('#rule-notification-message')?.textContent.includes('通信できず'));check(!await opening.isChecked()&&!await opening.isDisabled()&&(await serverRule('OpeningReminder')).version===2,'通信不能は成功扱いにせず元へ戻す');await page.unroute(RURL);
 for(const [body,label]of[[{enabled:true},'版なし'],[{enabled:true,version:4},'版が大きく飛ぶ'],[{enabled:false,version:3},'要求と違う値'],[{enabled:true,version:-1},'負数'],[{enabled:true,version:3,extra:1},'余分な項目']]){
  await page.route(RURL,route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify(body)}));await opening.click();await page.waitForFunction(()=>document.querySelector('#rule-notification-message')?.textContent.includes('形式を確認できませんでした'));
  check(!await opening.isChecked()&&await badge('OpeningReminder')==='無効'&&(await serverRule('OpeningReminder')).version===2&&!(await msg.textContent()).includes('保存しました'),'形式不正の成功応答（'+label+'）は成功扱いにしない');await page.unroute(RURL);
 }
 // 実サーバーの版競合：別の操作（同じ管理者の別画面相当）が先に保存した後、古い版のまま押す。
 await page.evaluate(async()=>{const t=(await(await fetch('/api/auth/csrf',{cache:'no-store'})).json()).token;for(const [enabled,expectedVersion]of[[true,2],[false,3]]){const r=await fetch('/api/ui/events/managed/notifications/rules/opening',{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':t},body:JSON.stringify({enabled,expectedVersion})});if(!r.ok)throw Error('先行保存失敗');}document.querySelector('input[data-rule-kind="OpeningReminder"]').click();});
 await page.waitForFunction(()=>document.querySelector('#rule-notification-message')?.textContent.includes('他の管理者の操作と重なった'));
 check(!await opening.isChecked()&&!await opening.isDisabled()&&await badge('OpeningReminder')==='無効'&&(await serverRule('OpeningReminder')).version===4&&!(await serverRule('OpeningReminder')).enabled,'実サーバーの版競合（409）は巻き戻して文言を出し、先に保存された値（版4）を上書きしない');
 await page.waitForResponse(r=>r.request().method()==='GET'&&new URL(r.url()).pathname==='/api/ui/events/managed/notifications',{timeout:20000});await page.waitForTimeout(500);
 await opening.click();await settle('OpeningReminder');check(ruleWrites.at(-1)==='POST '+RP+'opening {"enabled":true,"expectedVersion":4}'&&await opening.isChecked()&&(await serverRule('OpeningReminder')).version===5,'自動再取得で最新の版（4）へ追随し、その版で再保存できる');
 // イベントごとの「何分前」（QNT8）：入力して保存すると leadMinutes つきで送り、保存後の読取に現れる。範囲外は送らない。
 const leadIn=page.locator('input[data-rule-lead-kind="OpeningReminder"]'),leadBtn=page.locator('button[data-rule-lead-save="OpeningReminder"]');
 check(await leadIn.count()===1&&await leadIn.getAttribute('placeholder')==='120'&&(await serverRule('OpeningReminder')).leadMinutes===null,'何分前の入力欄が出て、未設定の間は既定（120）を案内し、読取はnull');
 const wBefore=ruleWrites.length;await leadIn.fill('0');await leadBtn.click();check(ruleWrites.length===wBefore&&(await msg.textContent()).includes('1〜1440'),'範囲外の何分前は送らない');
 await leadIn.fill('30');await leadBtn.click();await page.waitForFunction(()=>document.querySelector('#rule-notification-message')?.textContent.includes('何分前を保存しました'));
 sv=await serverRule('OpeningReminder');check(ruleWrites.at(-1)==='POST '+RP+'opening {"enabled":true,"expectedVersion":5,"leadMinutes":30}'&&sv.leadMinutes===30&&sv.version===6&&sv.enabled,'何分前の保存は leadMinutes つきで送り、読取に30が現れる');
 await leadIn.fill('');await leadBtn.click();await page.waitForFunction(()=>document.querySelector('#rule-notification-message')?.textContent.includes('既定（120分前）に戻しました'));
 sv=await serverRule('OpeningReminder');check(ruleWrites.at(-1)==='POST '+RP+'opening {"enabled":true,"expectedVersion":6,"leadMinutes":null}'&&sv.leadMinutes===null&&sv.version===7&&await leadIn.inputValue()==='','何分前を空にして保存すると、leadMinutes:null を送り、既定（null）へ戻る');
 // 担当外・一般：管理ルールの操作を出さない。
 await page.locator('#notification-event').selectOption('view');await page.waitForFunction(()=>document.querySelector('.notification-event-definition h3')?.textContent==='音楽セッション');
 check(await page.locator('input[data-rule-kind],#rule-notification-message,#rule-notification-note').count()===0,'担当外では管理ルールの操作・文言を出さない');
 await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');
 check(await page.locator('input[data-rule-kind]').count()===0,'管理者でないイベントでは管理ルールの操作を出さない');
 // 保存のためのGETを増やさず、非GETはルール保存POSTだけ。
 check(ruleGets.length===0&&ruleWrites.length>0&&ruleWrites.every(w=>/^POST \/api\/ui\/events\/managed\/notifications\/rules\/(opening|preparation) \{"enabled":(true|false),"expectedVersion":\d+(,"leadMinutes":(\d+|null))?\}$/.test(w)),'非GETは管理ルールの保存POSTだけで、ルールのGETは作らない');
 page.off('request',ruleWatch);
 // イベント管理タブの「通知のルール」（独立した section.panel）：管理者にだけ出て、通知管理と同じ保存を使う。
 console.log('イベント管理: 通知のルール');
 await page.goto(base+'/#/events/managed');await page.waitForSelector('[data-event-tab="manage"]');await page.locator('[data-event-tab="manage"]').click();
 await page.waitForSelector('.manage-panel > section#event-notification-rules:not([hidden]) input[data-rule-kind]');
 const evSec=page.locator('.manage-panel > section#event-notification-rules');
 check(await evSec.evaluate(s=>s.classList.contains('panel')&&s.querySelector('h2').textContent==='通知のルール')&&await evSec.locator('input[data-rule-kind]').count()===2&&await evSec.locator('input[data-rule-lead-kind]').count()===2&&await evSec.locator('#event-notification-rules, #edit-event').count()===0,'イベント管理タブに、独立した枠「通知のルール」（開催通知・曲準備通知のオン・オフと何分前）が出る');
 const evOpen=evSec.locator('input[data-rule-kind="OpeningReminder"]'),evLead=evSec.locator('input[data-rule-lead-kind="OpeningReminder"]');
 const evBefore=await serverRule('OpeningReminder');
 check(await evOpen.isChecked()===evBefore.enabled&&await evLead.isDisabled()===!evBefore.enabled,'枠の表示が保存済みのルールと一致し、OFFのときは何分前を変えられない');
 if(!evBefore.enabled){await evOpen.click();await page.waitForFunction(()=>!document.querySelector('#event-notification-rules input[data-rule-kind="OpeningReminder"]').disabled);}
 await evLead.fill('45');await evSec.locator('button[data-rule-lead-save="OpeningReminder"]').click();
 await page.waitForFunction(()=>document.querySelector('#rule-notification-message')?.textContent.includes('何分前を保存しました'));
 check((await serverRule('OpeningReminder')).leadMinutes===45&&await evSec.locator('input[data-rule-lead-kind="OpeningReminder"]').inputValue()==='45','枠から保存した何分前（45）が、サーバーに保存される');
 await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-event');
 // 認証失効（401）：ログインへ戻り、管理設定を残さない。
 await page.locator('#notification-event').selectOption('managed');await page.waitForSelector('input[data-rule-kind]');
 await page.route(RURL,route=>route.fulfill({status:401,body:''}));await page.locator('input[data-rule-kind="SongPreparation"]').click();await page.waitForSelector('#login-form');check(await page.locator('#notification-event,input[data-rule-kind]').count()===0,'ルール保存の401でログインへ戻り、管理設定を残さない');await page.unroute(RURL);
 await page.reload();await page.waitForSelector('#notification-event');
 // 本人の通知オプトアウト（任意通知のPush・日次ダイジェスト）。POST /api/ui/notification-preferences {expectedVersion,manualPushOptedOut,dailyDigestOptedOut}。保存まで下書き・失敗でも下書きを保つ・未接続を成功表示しない。
 console.log('通知管理: 通知の受け取り設定（オプトアウト）');
 const PU='/api/ui/notification-preferences',PURL='**'+PU,prefPosts=[];
 const prefWatch=r=>{const u=new URL(r.url());if(u.origin!==base)return;if(u.pathname===PU)prefPosts.push(r.method()+' '+r.postData());};page.on('request',prefWatch);
 const serverPref=async()=>(await context.request.get(base+'/api/ui/notifications')).json();
 const p0=await serverPref();
 check(Object.keys(p0).sort().join(',')==='actorId,dailyDigest,events,manualMail,manualPush,selected,siteName'&&p0.manualMail===false&&p0.manualPush.optedOut===false&&p0.manualPush.version===0&&p0.dailyDigest!==null&&p0.dailyDigest.optedOut===false&&Object.keys(p0.dailyDigest).join(',')==='optedOut','読取の応答は manualPush{optedOut,version}・dailyDigest{optedOut} を含み、行なしは両方受け取る（版0）');
 // 固定mockとの比較（各幅の待ち）を外して検査が速くなった分、読取制限（IPごと180件/分）の窓が詰まるため、受け取り設定の節の前に読取の窓を空ける。
 await page.waitForTimeout(60000);
 await page.goto(base+'/#/notifications/manage');await page.waitForSelector('#notification-preferences');
 const pm=page.locator('#pref-manual-push'),pd=page.locator('#pref-daily-digest'),psave=page.locator('#save-notification-preferences'),pmsg=page.locator('#pref-message');
 check(await pm.isChecked()&&await pd.isChecked()&&await psave.isDisabled()&&!await pmsg.isVisible()&&prefPosts.length===0&&(await page.locator('#notification-preferences').textContent()).includes('受信箱）への配信には影響しません'),'行なしは両方「受け取る」・未変更の保存は押せず、画面を開くだけでは保存しない');
 // 下書き：操作しても保存するまでPOSTしない。再描画を跨いでも下書きを保つ。
 await pm.click();check(!await pm.isChecked()&&await psave.isEnabled()&&await page.locator('#pref-state').isVisible()&&prefPosts.length===0,'チェックを外すと未保存の下書きになり、保存を押すまで送信しない');
 await page.locator('#notification-event').selectOption('public');await page.waitForSelector('[data-notification-part]');check(!await pm.isChecked()&&await psave.isEnabled(),'イベント選択（再描画）を跨いでも下書きを保つ');
 // 失敗は下書きを保ち、日本語で表示（500・429・409・通信不能・形式不正の成功応答）。
 for(const [status,text,label]of[[500,'保存できませんでした','500'],[429,'操作が多すぎます','429'],[409,'他の操作で更新されています','409']]){
  await page.route(PURL,route=>route.fulfill({status,contentType:'application/json',body:JSON.stringify({error:'x'})}));
  await psave.click();await page.waitForFunction(t=>document.querySelector('#pref-message')?.textContent.includes(t),text);
  if(status===429){const k=readLimits.findIndex(x=>x===PU);if(k>=0)readLimits.splice(k,1);}/* 作った429は読取429の監視から除く */
  check(!await pm.isChecked()&&await psave.isEnabled()&&await pmsg.isVisible()&&!(await pmsg.textContent()).includes('保存しました'),'保存失敗（'+label+'）は下書きを保ち、成功表示せず、再操作できる');
  await page.unroute(PURL);
 }
 await page.route(PURL,route=>route.abort('failed'));await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('通信できず'));check(!await pm.isChecked()&&await psave.isEnabled(),'通信不能は成功扱いにせず下書きを保つ');await page.unroute(PURL);
 for(const [body,label]of[[{manualMail:false,manualPush:{optedOut:true,version:1}},'dailyDigest欠落'],[{manualMail:false,manualPush:{optedOut:false,version:1},dailyDigest:{optedOut:false}},'要求と違う値'],[{manualMail:false,manualPush:{optedOut:true,version:5},dailyDigest:{optedOut:false}},'版が飛ぶ'],[{manualMail:false,manualPush:{optedOut:true,version:1},dailyDigest:null},'対象なのにnull'],[{manualMail:false,manualPush:{optedOut:true,version:1},dailyDigest:{optedOut:false},extra:1},'余分な項目']]){
  await page.route(PURL,route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify(body)}));await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('形式を確認できませんでした'));
  check(!await pm.isChecked()&&await psave.isEnabled()&&!(await pmsg.textContent()).includes('保存しました'),'形式不正の成功応答（'+label+'）は成功扱いにせず下書きを保つ');await page.unroute(PURL);
 }
 check((await serverPref()).manualPush.version===0,'失敗・形式不正の応答ではサーバーの値（版0）を変えていない');
 // 実サーバーでの保存：任意通知Pushだけオプトアウト。送信本文は版0・両項目。
 prefPosts.length=0;await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('保存しました'));
 let sp=await serverPref();
 check(prefPosts.length===1&&prefPosts[0]==='POST {"expectedVersion":0,"manualPushOptedOut":true,"dailyDigestOptedOut":false,"manualMail":false}'&&sp.manualPush.optedOut&&sp.manualPush.version===1&&!sp.dailyDigest.optedOut&&!await pm.isChecked()&&await pd.isChecked()&&await psave.isDisabled()&&!await page.locator('#pref-state').isVisible(),'保存は版0で送り、サーバーの値（版1）と一致して表示・下書きを解く（日次ダイジェストは変えない）');
 // 実サーバーの版競合：別の操作が先に保存した後、古い版のまま押す。
 await page.evaluate(async()=>{const t=(await(await fetch('/api/auth/csrf',{cache:'no-store'})).json()).token;const r=await fetch('/api/ui/notification-preferences',{method:'POST',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':t},body:JSON.stringify({expectedVersion:1,manualPushOptedOut:true,dailyDigestOptedOut:true})});if(!r.ok)throw Error('先行保存失敗');});
 await pd.click();await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('他の操作で更新されています'));
 sp=await serverPref();
 check(await psave.isEnabled()&&(await pmsg.textContent()).includes('まだ保存されていません')&&sp.manualPush.version===2&&sp.dailyDigest.optedOut,'実サーバーの版競合（409）は成功扱いにせず、先に保存された値（版2）を上書きしない');
 // 開き直すと保存済みの値へ追随し、その版で再保存できる。
 prefPosts.length=0;await page.reload();await page.waitForSelector('#notification-preferences');
 check(!await pm.isChecked()&&!await pd.isChecked()&&await psave.isDisabled(),'開き直すと保存済みの値（両方オプトアウト・版2）を表示する');
 await pd.click();await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('保存しました'));
 sp=await serverPref();check(prefPosts[0]==='POST {"expectedVersion":2,"manualPushOptedOut":true,"dailyDigestOptedOut":false,"manualMail":false}'&&sp.manualPush.version===3&&!sp.dailyDigest.optedOut&&sp.manualPush.optedOut,'最新の版（2）で再保存でき、日次ダイジェストだけを受け取りに戻せる');
 // 任意通知メールの受け取り（T58 Q41=A：オプトイン。行なしは未チェック）。チェック＝受け取る。保存まで送信しない。
 const pmail=page.locator('#pref-manual-mail');
 check(!await pmail.isChecked()&&(await page.locator('#notification-preferences').textContent()).includes('メールでも受け取る')&&sp.manualMail===false,'任意通知メールは初期オフ（オプトイン）で、画面にも出る');
 prefPosts.length=0;await pmail.click();check(await pmail.isChecked()&&await psave.isEnabled()&&prefPosts.length===0,'メールをオンにしても保存まで送信しない');
 await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('保存しました'));
 sp=await serverPref();check(prefPosts.length===1&&prefPosts[0]==='POST {"expectedVersion":3,"manualPushOptedOut":true,"dailyDigestOptedOut":false,"manualMail":true}'&&sp.manualMail===true&&sp.manualPush.version===4&&await pmail.isChecked()&&await psave.isDisabled(),'メールの受け取りを保存でき、サーバーの値と画面が一致する');
 await page.reload();await page.waitForSelector('#notification-preferences');check(await pmail.isChecked(),'開き直してもメールの受け取り（オン）を保つ');
 await pmail.click();await psave.click();await page.waitForFunction(()=>document.querySelector('#pref-message')?.textContent.includes('保存しました'));
 sp=await serverPref();check(sp.manualMail===false&&sp.manualPush.version===5&&!await pmail.isChecked(),'メールの受け取りをオフに戻せる');
 // 日次ダイジェストは受信対象（dailyDigest が null でない）だけに表示。
 await page.route('**/api/ui/notifications',route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify({...sp,dailyDigest:null})}));await page.reload();await page.waitForSelector('#notification-preferences');
 check(await page.locator('#pref-manual-push').count()===1&&await page.locator('#pref-daily-digest').count()===0&&!(await page.locator('#notification-preferences').textContent()).includes('日次ダイジェスト'),'受信対象でない利用者には日次ダイジェストの項目を出さない');await page.unroute('**/api/ui/notifications');
 for(const bad of[{...sp,manualPush:{optedOut:false}},{...sp,dailyDigest:{optedOut:false,x:1}},{...sp,manualPush:undefined}]){await page.route('**/api/ui/notifications',route=>route.fulfill({status:200,contentType:'application/json',body:JSON.stringify(bad)}));await page.reload();await page.waitForSelector('#retry-notifications');check(await page.locator('#notification-preferences').count()===0,'オプトアウトの形が不正な読取応答は表示せず読取失敗にする');await page.unroute('**/api/ui/notifications');}
 await page.reload();await page.waitForSelector('#notification-preferences');
 // 401：ログインへ戻り設定を残さない。
 await pm.click();await page.route(PURL,route=>route.fulfill({status:401,body:''}));await psave.click();await page.waitForSelector('#login-form');check(await page.locator('#notification-preferences').count()===0,'保存の401でログインへ戻り、通知設定を残さない');await page.unroute(PURL);
 check(prefPosts.every(w=>/^POST \{"expectedVersion":\d+,"manualPushOptedOut":(true|false),"dailyDigestOptedOut":(true|false),"manualMail":(true|false)\}$/.test(w)),'非GETの保存は本文4項目だけ');
 page.off('request',prefWatch);
 await page.reload();await page.waitForSelector('#notification-event');
 // あなたへの通知：サービスの通知（イベントに属さない本人宛て。種類ごとのオン・オフ）とアクセスのあった端末。
 console.log('通知管理: サービスの通知・アクセスのあった端末');
 // 読取（IP別・固定窓180回/分）を使い切って後続を偽の通信障害にしないよう、直近61秒の件数が上限に近いときだけ待つ（この検査はここまでに多くの読取を行う）。
 const readStamps=[];context.on('request',r=>{const u=new URL(r.url());if(u.origin===base&&r.method()==='GET'&&u.pathname.startsWith('/api/'))readStamps.push(Date.now());});
 const budget=async(n=30)=>{for(;;){const t=Date.now();if(readStamps.filter(x=>t-x<61000).length+n<=150)return;await new Promise(r=>setTimeout(r,1500));}};
 await budget();await page.goto(base+'/#/account');await page.waitForSelector('#service-notices');await page.waitForSelector('#my-access-devices-slot table, #access-devices-empty');
 check(await page.locator('#service-notices tbody tr').count()===6&&await page.locator('#service-notices [data-always="true"]').count()===5&&await page.locator('#service-notices input[data-service-kind]').count()===1&&await page.locator('#service-notice-InvitationDecided').isChecked(),'サービスの通知：オン・オフを選べるのは「招待の依頼の結果」だけ（既定はオン）。ほか5種類は「常に送信」と示す');
 check((await page.locator('#my-notify-frame > h2,#my-access-frame > h2,#my-content-frame > h2').allTextContents()).join('|')==='あなたへの通知：端末設定|あなたへの通知：アクセスのあった端末|あなたへの通知：通知する内容'&&(await page.locator('#my-content-frame h3').allTextContents()).join('|')==='サービスの通知|イベントの通知（プリセット）','あなたへの通知の枠：端末設定／アクセスのあった端末／通知する内容（サービスの通知・イベントの通知（プリセット））に分ける');
 const csrf=async()=>page.evaluate(async()=>(await (await fetch('/api/auth/csrf',{credentials:'same-origin'})).json()).token);
 const postNotice=async body=>{const t=await csrf();return page.evaluate(async([t,b])=>{const r=await fetch('/api/ui/service-notices',{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':t},body:JSON.stringify(b)});return r.status;},[t,body]);};
 check(await postNotice({kind:'AuthEmail',enabled:false})===400&&await postNotice({kind:'Unknown',enabled:false})===400&&await postNotice({kind:'InvitationDecided'})===400&&await postNotice({kind:'InvitationDecided',enabled:'no'})===400,'常に送る種類・未知の種類・不正な本文は400（オフにできない）');
 const noticePost=page.waitForResponse(r=>r.url().endsWith('/api/ui/service-notices')&&r.request().method()==='POST');
 await page.locator('#service-notice-InvitationDecided').uncheck();const np=await noticePost;
 check(np.status()===200&&(await np.json()).notices.find(n=>n.id==='InvitationDecided').enabled===false&&await page.locator('#service-notices-status').textContent()==='保存しました。','「招待の依頼の結果」をオフにすると保存され、結果を画面へ返す');
 await budget();await page.reload();await page.waitForSelector('#service-notices');
 check(!(await page.locator('#service-notice-InvitationDecided').isChecked())&&(await(await context.request.get(base+'/api/ui/service-notices')).json()).notices.filter(n=>n.always).every(n=>n.enabled),'再読込してもオフのまま。常に送る種類は常にオン（enabled=true）');
 const noticePost2=page.waitForResponse(r=>r.url().endsWith('/api/ui/service-notices')&&r.request().method()==='POST');
 await page.locator('#service-notice-InvitationDecided').check();await noticePost2;await budget();await page.reload();await page.waitForSelector('#service-notices');
 check(await page.locator('#service-notice-InvitationDecided').isChecked(),'オンに戻すと既定（行なし）へ戻る');
 const devs=await(await context.request.get(base+'/api/ui/devices')).json();
 check(Array.isArray(devs.devices)&&devs.devices.length>=1&&devs.devices.every(d=>Object.keys(d).sort().join(',')==='browser,current,deviceClass,firstSeenAt,lastSeenAt,os,push')&&devs.devices.every(d=>['on','off','unknown'].includes(d.push))&&devs.devices.some(d=>d.current)&&!/\d+\.\d+\.\d+\.\d+|Mozilla|HeadlessChrome/.test(JSON.stringify(devs)),'アクセスのあった端末：分類（種類・ブラウザー・OS）と日時だけ。IPアドレス・生のUser-Agentは返さない');
 check(await page.locator('#my-access-devices-slot tr[data-access-device]').count()===devs.devices.length&&(await page.locator('#my-access-devices-slot').textContent()).includes('この端末')&&(await page.locator('#my-access-devices-slot').textContent()).includes('IPアドレスは記録しません'),'端末の一覧を画面へ出し、現在の端末に「この端末」と示す');
 check(devs.devices.filter(d=>d.current).every(d=>d.push==='off')&&(await page.locator('#my-access-devices-slot [data-push-state=off]').first().textContent()).includes('プッシュ通知：無効')&&(await page.locator('#my-access-devices-slot').textContent()).includes('不明'),'端末ごとにプッシュ通知の状況（無効）を出し、区別できない場合は「不明」と説明する（購読が無ければ無効と言い切れる）');
 check((await context.request.post(base+'/api/ui/service-notices',{data:{kind:'InvitationDecided',enabled:false}})).status()>=400&&(await context.request.get(base+'/api/ui/devices?user=other')).status()===400,'CSRFなしのPOSTと、対象ユーザー指定のクエリは拒否');
 await page.goto(base+'/#/');await page.waitForSelector('#signed-in-person');
};
