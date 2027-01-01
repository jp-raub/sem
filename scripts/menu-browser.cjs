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
  check(JSON.stringify(await page.locator('#header-drawer a.menu-l1').evaluateAll(as=>as.map(a=>a.getAttribute('href'))))===JSON.stringify(admin?['#/','#/profile','#/account','#/appearance','#/admin/approvals']:['#/','#/profile','#/account','#/appearance']),'第1階層はそれぞれのページへのリンク（サービス管理は、ページもリンクも持たない）');
  {const tg=t=>page.locator('#header-drawer [data-menu-toggle="'+t+'"]');await page.locator('#menu').click();check(!(await l2()).includes('パスキー')&&!(await l2()).includes('通知設定')&&!(await l2()).includes('ダークモード')&&!(await l2()).includes('ユーザー管理')&&await page.locator('#header-drawer a.menu-l3').count()===0,'下の階層は閉じていて、開いているページの項目だけ出る '+admin);await tg('マイアカウント').click();check((await l2()).includes('メールアドレス')&&(await l2()).includes('パスキー')&&(await l2()).includes('あなたへの通知')&&(await l2()).includes('アカウント削除')&&!(await l2()).includes('招待の依頼と自分のリンク')&&!(await l2()).includes('削除済みアカウントの情報の引き継ぎ')&&await page.locator('#header-drawer').isVisible(),'開閉ボタンで下の階層を開く（メニューは閉じない）。修正事項にない「招待の依頼と自分のリンク」「情報の引き継ぎ」は出さない '+admin);if(admin){await tg('サービス管理').click();{const l2s=await l2();check(['共通設定','イベントのプリセット設定','通知設定','ユーザー管理','履歴','バックアップ管理'].every(t=>l2s.includes(t)),'サービス管理の第2階層は6つの管理項目');}}await page.keyboard.press('Escape');}
  check(await page.locator('#header-drawer').isHidden()&&await page.locator('#layout-toggle').isHidden(),'モバイル幅の既定はハンバーガー閉・切替ボタンなし');
  await page.locator('#header-drawer [data-menu-toggle="表示設定"]').evaluate(b=>b.click());check(!(await l2()).includes('ダークモード')&&!(await l2()).includes('テーマ設定')&&await page.locator('#header-drawer a.menu-l2').count()===(await l2()).length,'表示設定は、項目名の末尾に■が付く項目がないため、第2階層の項目を出さない');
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
   await page.evaluate(()=>location.hash='#/admin/service');await page.waitForFunction(()=>location.hash==='#/admin/common?f=site'&&document.querySelector('#header-drawer a.menu-l3'));check(await page.locator('#admin-service-links').count()===0&&await page.locator('#header-drawer span.menu-l1-plain').textContent().then(t=>t.trim()==='サービス管理'),'サービス管理はページもリンクも持たない（旧URL #/admin/service は共通設定の最初の項目へ移す）');
   await page.evaluate(()=>location.hash='#/admin/users');await page.waitForFunction(()=>location.hash==='#/admin/common?f=site');check(await page.locator('#admin-service-links').count()===0,'旧URL（#/admin/users）も共通設定の最初の項目へ移す');
   await page.evaluate(()=>location.hash='#/admin/common?f=site');await page.waitForSelector('#header-drawer a.menu-l3');check((await page.locator('#header-drawer a.menu-l3').allTextContents()).join('|')==='サイトの設定|プロフィールの設問の設定|UIの設定','共通設定を開くと、その項目だけを第3階層に出す');await page.waitForSelector('#admin-site-settings [role=alert]');check(await page.locator('#new-event,table').count()===0,'合成表示ロールだけでは実DBの全体権限を取得できず、共通設定を読めない（失敗を成功扱いにしない）');
   /* この検査の本人は実際には管理者でなく、取得は403で失敗表示になる。失敗表示の描き直しと区画の絞り込みが済むまで待ってから判定する（負荷で絞り込みが遅れても、判定そのものは変えない）。 */
   await page.waitForFunction(()=>{const q=document.querySelector('#admin-profile-questions'),t=document.querySelector('#admin-site-theme'),h=document.querySelector('#app h1');const gone=e=>!e||e.hidden||getComputedStyle(e).display==='none';return gone(q)&&gone(t)&&h?.textContent==='サイトの設定';},null,{timeout:10000}).catch(()=>{});
   // 落ちたとき、どの条件が満たされなかったかが分かるよう、区画ごとの表示状態と見出しを失敗メッセージへ添える（成功時のラベルは変えない）。まれな失敗の原因調査用。
   const siteState=await page.evaluate(()=>{const v=s=>{const e=document.querySelector(s);return e?(e.hidden||getComputedStyle(e).display==='none'?'非表示':'表示'):'なし';};return '区画（サイトの設定='+v('#admin-site-settings')+'／プロフィール設問='+v('#admin-profile-questions')+'／テーマ='+v('#admin-site-theme')+'）見出し='+JSON.stringify(document.querySelector('#app h1')?.textContent??null)+' hash='+location.hash;});
   const siteOk=await page.locator('#admin-site-settings').isVisible()&&await page.locator('#admin-profile-questions').isHidden()&&await page.locator('#admin-site-theme').isHidden()&&await page.locator('#app h1').textContent()==='サイトの設定';
   check(siteOk,'項目のページは、その項目の区画だけを出す（見出しは項目名）'+(siteOk?'':'｜失敗時の状態：'+siteState));
   await page.evaluate(()=>location.hash='#/admin/common?f=ui');await page.waitForFunction(()=>document.querySelector('#admin-site-theme')&&!document.querySelector('#admin-site-theme').hidden&&document.querySelector('#admin-site-settings')?.hidden);check(await page.locator('#app h1').textContent()==='UIの設定','別の項目へ移ると、区画と見出しが切り替わる');
   await page.evaluate(()=>location.hash='#/admin/history?f=audit');await page.waitForFunction(()=>document.querySelector('#app h1')?.textContent==='監査履歴');check(await page.locator('#app h1').textContent()==='監査履歴'&&await page.locator('#scope-note').count()===0&&!/まだ接続していません/.test(await page.locator('#app').textContent()),'接続済みの項目は、未接続の案内を出さずに区画を出す');
   check(await page.locator('#header-drawer a.menu-l3[href="#/admin/history?f=delivery"]').textContent()==='通知メール送信履歴','「履歴」の下の3つめの項目に「通知メール送信履歴」が出る（QRQ21）');
   await page.evaluate(()=>location.hash='#/admin/history?f=delivery');await page.waitForFunction(()=>document.querySelector('#app h1')?.textContent==='通知メール送信履歴');check(await page.locator('#history-delivery').isVisible(),'押すと「通知メール送信履歴」の枠だけが出る（QRQ21）');
   await page.evaluate(()=>location.hash='#/account');await page.waitForFunction(()=>!document.querySelector('#header-drawer a[href="#/admin/mail"]'));check(await page.locator('#header-drawer a.menu-l3',{hasText:'サイトの設定'}).count()===0,'別ページでは第3階層を出さない');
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
 // サイドメニュー：表示設定は含む設定項目をサブメニューに出し、サービス管理は項目名を押して展開／折りたたみする（2026-12-30 指示）
 await page.evaluate(()=>location.hash='#/appearance');await page.waitForSelector('#appearance-density');
 {const sub=()=>page.locator('#header-drawer a.menu-l2[data-target]').evaluateAll(a=>a.map(x=>x.textContent));
  const names=await sub();check(['デザイン設定','ライトモード・ダークモード設定','配色設定','表の行の高さ','個人用カスタムCSS'].every(n=>names.includes(n)),'表示設定の項目がサブメニューに出る（'+names.join('、')+'）');
  check(await page.locator('#appearance-custom-css [data-custom-css=personal]').isVisible()&&await page.locator('[data-unlisted]#appearance-custom-css,#appearance-custom-css [data-unlisted]').count()===0,'表示設定のページに「個人用カスタムCSS」の枠があり、隠していない（QHD4）');}
 // 表の行の高さ（共通の形：window.SemTableDensity と html[data-density]）。表示設定のページで選べて、標準は何も付けない。
 await page.evaluate(()=>location.hash='#/appearance');await page.waitForSelector('#appearance-density');
 check(await page.locator('input[name=table-density]').count()===3&&await page.locator('input[name=table-density]:checked').getAttribute('value')==='standard'&&await page.evaluate(()=>document.documentElement.dataset.density===undefined),'表の行の高さ：既定は標準で、html に data-density を付けない');
 const v0=await page.evaluate(async()=>(await (await fetch('/api/ui/table-density',{cache:'no-store'})).json()).version);
 const w0=writes.length,densityPosts=[];const dwatch=r=>{if(r.method()==='POST'&&new URL(r.url()).pathname==='/api/ui/table-density')densityPosts.push(JSON.parse(r.postData()));};context.on('request',dwatch);
 await page.locator('input[name=table-density][value=compact]').check();
 await page.waitForFunction(()=>document.querySelector('#appearance-density-status')?.textContent.includes('保存しました'));
 check(await page.evaluate(()=>document.documentElement.dataset.density==='compact'&&window.SemTableDensity.get()==='compact'&&localStorage.getItem('sem.table-density')===null)&&densityPosts.length===1&&densityPosts[0].density==='compact'&&densityPosts[0].expectedVersion===v0,'表の行の高さ：コンパクトを選ぶと全体へ効き、アカウントへ保存される（端末の保存領域は使わない）');
 const saved=await page.evaluate(async()=>(await fetch('/api/ui/table-density',{cache:'no-store'})).json());
 check(saved.density==='compact'&&saved.version===v0+1,'表の行の高さ：サーバーに保存され、読み直しても同じ');
 await page.locator('input[name=table-density][value=standard]').check();
 await page.waitForFunction(()=>document.documentElement.dataset.density===undefined&&document.querySelector('#appearance-density-status')?.textContent.includes('保存しました'));
 check(densityPosts.length===2&&densityPosts[1].expectedVersion===v0+1,'表の行の高さ：標準へ戻すと印を外し、版を進めて保存する');
 context.off('request',dwatch);writes.length=w0;
 await page.evaluate(()=>location.hash='#/admin/users');await page.waitForFunction(()=>document.querySelector('#app h1')?.textContent==='サービス管理を表示できません');
 await page.evaluate(()=>localStorage.removeItem('sem.layout-mode'));/* 表示形式の好みを残さない（他の検査は保存領域が空であることを確かめる） */check(await page.evaluate(()=>window.__semNotificationCalls===0)&&writes.length===0,'共通メニュー操作で通知許可要求・書込み0');context.off('request',watch);
 await page.locator('#app a[href="#/"]').click();await page.waitForSelector('#signed-in-person');
};
