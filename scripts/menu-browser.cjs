'use strict';
// ロールの合成DTOは表示比較だけ。サーバー権限や業務APIの許可へ流用しない。
module.exports=async function({page,context,reference,base,check,appearanceReady}){
 console.log('共通メニュー: 最終mockの項目順・幅・明暗・フォーカス');
 const real=await(await context.request.get(base+'/api/auth/session')).json();
 const writes=[],calls=[];const watch=r=>{const u=new URL(r.url());if(u.origin!==base)return;if(!['GET','HEAD','OPTIONS'].includes(r.method()))writes.push(r.method());if(u.pathname.startsWith('/api/ui/'))calls.push(u.pathname);};context.on('request',watch);

 // 階層メニュー：第1階層＝リンクなし／第2階層＝リンク／第3階層＝該当ページを開いている間だけ。配置はPC（左サイドメニュー）とモバイル（ハンバーガー）。固定mockとの比較は行わない（mockは役割終了）。
 const l1=async()=>(await page.locator('#header-drawer .menu-l1').allTextContents()).map(t=>t.replace(/\s*\d+$/,'').trim()); // 承認待ちボックスは名前の横に件数が付く
 const l2=()=>page.locator('#header-drawer a.menu-l2').allTextContents();
 const forceMode=async mode=>{await page.evaluate(m=>localStorage.setItem('sem.layout-mode',m),mode);await page.reload();await page.waitForSelector('#signed-in-person');};
 for(const admin of[false,true]){
  await page.route('**/api/auth/session',r=>r.fulfill({status:200,contentType:'application/json',body:JSON.stringify({...real,isAdmin:admin,managesEvents:false})}));
  await page.setViewportSize({width:390,height:900});await page.goto(base+'/#/');await forceMode('mobile');
  check(JSON.stringify(await l1())===JSON.stringify(admin?['イベント一覧','プロフィール','マイアカウント','表示設定','サービス管理','承認待ちボックス']:['イベント一覧','プロフィール','マイアカウント','表示設定']),'最初に見える第1階層の並び（管理者のみサービス管理。承認待ちボックスは別の変更） '+admin);
  check(JSON.stringify(await page.locator('#header-drawer a.menu-l1').evaluateAll(as=>as.map(a=>a.getAttribute('href'))))===JSON.stringify(admin?['#/','#/profile','#/account','#/appearance','#/admin/service','#/admin/approvals']:['#/','#/profile','#/account','#/appearance']),'第1階層はそれぞれのページへのリンク');
  {const tg=t=>page.locator('#header-drawer [data-menu-toggle="'+t+'"]');await page.locator('#menu').click();check(!(await l2()).includes('パスキー')&&!(await l2()).includes('通知設定')&&!(await l2()).includes('ダークモード')&&!(await l2()).includes('ユーザー管理')&&await page.locator('#header-drawer a.menu-l3').count()===0,'下の階層は閉じていて、開いているページの項目だけ出る '+admin);await tg('マイアカウント').click();check((await l2()).includes('アカウント管理（メール・パスキー）')&&(await l2()).includes('通知設定')&&(await l2()).includes('アカウントの削除')&&((await l2()).includes('招待の依頼と自分のリンク')===!admin)&&await page.locator('#header-drawer').isVisible(),'開閉ボタンで下の階層を開く（メニューは閉じない）。招待は管理者以外だけ '+admin);if(admin){await tg('サービス管理').click();{const l2s=await l2();check(['共通設定','イベントプリセット設定','通知設定','ユーザー管理','バックアップ管理','履歴'].every(t=>l2s.includes(t)),'サービス管理の第2階層は6ページ');}}await page.keyboard.press('Escape');}
  check(await page.locator('#header-drawer').isHidden()&&await page.locator('#layout-toggle').isHidden(),'モバイル幅の既定はハンバーガー閉・切替ボタンなし');
  await page.locator('#header-drawer [data-menu-toggle="表示設定"]').evaluate(b=>b.click());check((await l2()).includes('ダークモード')&&(await l2()).includes('テーマ設定')&&await page.locator('#header-drawer a.menu-l2[data-target="#appearance-theme"]').getAttribute('href')==='#/appearance','表示設定の第2階層は2項目（ダークモード・テーマ設定）');
  await page.locator('#menu').click();check(await page.locator('#header-drawer').isVisible()&&await page.locator('#menu').getAttribute('aria-expanded')==='true','ハンバーガーで開く');
  await page.keyboard.press('Escape');check(await page.locator('#header-drawer').isHidden()&&await page.evaluate(()=>document.activeElement.id==='menu'),'Escapeで閉じてボタンへフォーカスを戻す');
  await page.locator('#menu').click();await page.locator('#header-drawer a[href="#/"]').first().click();check(await page.locator('#header-drawer').isHidden(),'同じURLの項目でも閉じる');
  await page.locator('#menu').click();await page.mouse.click(2,300);check(await page.locator('#header-drawer').isHidden(),'外側操作で閉じる');
  // PC：幅1024以上は既定で左サイドメニュー。折りたたみと切替ボタン。
  await page.setViewportSize({width:1280,height:900});await page.goto(base+'/#/');await page.evaluate(()=>localStorage.setItem('sem.layout-mode','auto'));await page.reload();await page.waitForSelector('#signed-in-person');
  check(await page.evaluate(()=>document.body.classList.contains('sem-pc'))&&await page.locator('#header-drawer').isVisible()&&await page.locator('#layout-toggle').isVisible(),'広い幅の既定はPC表示（サイドメニュー表示）');
  check(await page.evaluate(()=>{const d=document.querySelector('#header-drawer').getBoundingClientRect(),m=document.querySelector('#app').getBoundingClientRect();return d.left===0&&m.left>=d.right-1&&document.documentElement.scrollWidth<=innerWidth;}),'サイドメニューは左に固定され本文と重ならない');
  await page.locator('#header-drawer a.menu-l1[href="#/account"]').click();await page.waitForSelector('#notification-preferences');await page.waitForTimeout(500);check(await page.locator('#header-drawer').isVisible(),'PCでは項目を押してもサイドメニューを閉じない');
  await page.locator('#menu').click();check(await page.locator('#header-drawer').isHidden()&&await page.evaluate(()=>!document.body.classList.contains('sem-pc')||document.body.classList.contains('sem-side-collapsed')),'サイドメニューを折りたためる');
  await page.locator('#menu').click();check(await page.locator('#header-drawer').isVisible(),'折りたたみから戻せる');
  await page.locator('#layout-toggle').click();check(await page.evaluate(()=>!document.body.classList.contains('sem-pc'))&&await page.locator('#header-drawer').isHidden()&&await page.evaluate(()=>localStorage.getItem('sem.layout-mode')==='mobile'),'切替ボタンでモバイル表示へ（好みを保持）');
  await page.reload();await page.waitForSelector('#menu',{state:'attached'});await page.waitForFunction(()=>document.querySelector('#header-drawer'));check(await page.evaluate(()=>!document.body.classList.contains('sem-pc')),'再読込後も選んだ表示形式を保つ');
  await page.locator('#layout-toggle').click();check(await page.evaluate(()=>document.body.classList.contains('sem-pc')),'切替ボタンでPC表示へ戻せる');
  // 第3階層は該当ページを開いている間だけ
  if(admin){
   await page.evaluate(()=>location.hash='#/admin/service');await page.waitForSelector('#admin-service-links');check((await page.locator('#admin-service-links a').allTextContents()).join('|')==='共通設定|イベントプリセット設定|通知設定|ユーザー管理|バックアップ管理|履歴'&&await page.locator('#header-drawer a.menu-l3').count()===0&&await page.locator('#app section.panel:not(#admin-service-links),#app button').count()===0,'サービス管理のページは6つの管理項目へのリンクだけ（設定項目・第3階層は出さない）');
   await page.evaluate(()=>location.hash='#/admin/users');await page.waitForFunction(()=>location.hash==='#/admin/service'&&document.querySelector('#admin-service-links'));check(await page.locator('#admin-service-links').count()===1,'旧URL（#/admin/users）はサービス管理のページへ移す');
   await page.evaluate(()=>location.hash='#/admin/common');await page.waitForSelector('#header-drawer a.menu-l3');check((await page.locator('#header-drawer a.menu-l3').allTextContents()).join('|')==='サイト設定|プロフィール設問|サイトのテーマ設定','共通設定を開くと、その項目だけを第3階層に出す');await page.waitForSelector('#admin-site-settings [role=alert]');check(await page.locator('#new-event,table').count()===0,'合成表示ロールだけでは実DBの全体権限を取得できず、共通設定を読めない（失敗を成功扱いにしない）');
   await page.evaluate(()=>location.hash='#/account');await page.waitForFunction(()=>!document.querySelector('#header-drawer a[href="#/admin/mail"]'));check(await page.locator('#header-drawer a.menu-l3',{hasText:'サイト設定'}).count()===0,'別ページでは第3階層を出さない');
  }
  await page.evaluate(()=>localStorage.setItem('sem.layout-mode','auto'));
  if(admin)await page.unroute('**/api/auth/session');
 }
 await page.setViewportSize({width:390,height:900});await page.evaluate(()=>localStorage.setItem('sem.layout-mode','mobile'));

 await page.goto(base+'/#/');await page.reload();await page.waitForSelector('#signed-in-person');check(await page.locator('#header-drawer a[href="#/admin/service"]').count()===0,'実本人へ復帰後に合成管理者表示を残さない');
 console.log('共通メニュー: 未接続経路・旧入口・不明URLを一覧へ偽装しない');
 await page.evaluate(()=>{window.__semNotificationCalls=0;if(window.Notification)Notification.requestPermission=()=>{window.__semNotificationCalls++;return Promise.reject(Error('許可要求禁止'));};});
 for(const [route,title]of[['#/not-a-page','ページを表示できません']]){
  calls.length=0;await page.evaluate(route=>location.hash=route,route);await page.waitForSelector('#unconnected-scope');check(await page.locator('#app h1').textContent()===title&&await page.locator('tbody,.stats,#signed-in-person').count()===0,'名前付き経路／不明URLの表示を一覧へ変換しない '+route);check(await page.locator('#app button,#app input,#app select').count()===0,'未接続の保存・許可・発行操作を実行可能にしない');check(calls.every(p=>['/api/ui/appearance','/api/ui/site','/api/ui/messages/unread','/api/ui/push/config','/api/ui/push/current/status'].includes(p)),'未接続経路で一覧や私有業務データを要求しない');
 }
 await page.evaluate(()=>location.hash='#/admin/users');await page.waitForFunction(()=>document.querySelector('#app h1')?.textContent==='サービス管理を表示できません');check(await page.locator('#app [role=alert]').textContent()==='全体管理者の権限が必要です。','非全体管理者の直接URLも管理表示へ進めない');
 await page.evaluate(()=>localStorage.removeItem('sem.layout-mode'));/* 表示形式の好みを残さない（他の検査は保存領域が空であることを確かめる） */check(await page.evaluate(()=>window.__semNotificationCalls===0)&&writes.length===0,'共通メニュー操作で通知許可要求・書込み0');context.off('request',watch);
 await page.locator('#app a[href="#/"]').click();await page.waitForSelector('#signed-in-person');
};
