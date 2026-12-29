'use strict';
// 項目ごとの横幅の統一：製品の画面は、描画できる範囲いっぱいに広がる。固定mockは測らない（製品側のみ）。
module.exports=async function({page,context,base,check}){
 console.log('横幅の統一: 画面の枠と入力欄が描画範囲いっぱいに広がる');
 const real=await(await context.request.get(base+'/api/auth/session')).json();
 await page.route('**/api/auth/session',r=>r.fulfill({status:200,contentType:'application/json',body:JSON.stringify({...real,isAdmin:true})}));
 // 画面の枠：本文領域（#app の内側）との差を2px以内にする。プロフィールは右に補助欄が並ぶ配置のため枠の合計幅で見る。
 const routes=['#/account','#/appearance','#/admin/service','#/admin/common','#/admin/presets','#/admin/notifications','#/admin/accounts','#/admin/backups','#/admin/history','#/admin/approvals'];
 for(const w of[1280,390]){
  await page.setViewportSize({width:w,height:900});
  for(const h of routes){
   await page.goto(base+'/'+h);await page.reload();await page.waitForSelector('#app .panel');await page.waitForTimeout(800);
   const r=await page.evaluate(()=>{const app=document.querySelector('#app'),cs=getComputedStyle(app),inner=app.getBoundingClientRect().width-parseFloat(cs.paddingLeft)-parseFloat(cs.paddingRight);
    const frames=[...app.querySelectorAll('.panel')].filter(e=>!e.parentElement.closest('.panel')&&e.getBoundingClientRect().width>0);
    return{inner:Math.round(inner),frames:frames.map(e=>Math.round(e.getBoundingClientRect().width))};});
   if(!r.frames.length)console.log('診断',w,h,await page.evaluate(()=>{const n=document.querySelector('#app nav, #app .panel');return n?n.tagName+' '+getComputedStyle(n).display+' '+n.getBoundingClientRect().width:'none';}));
   check(r.frames.length>0&&r.frames.every(x=>Math.abs(x-r.inner)<=2),`幅${w} ${h}: 画面の枠が本文の幅いっぱい（${r.frames.join(',')} / ${r.inner}）`);
  }
 }
 // 入力欄：フォーム内の欄は列を分けず、同じ画面の欄は同じ幅
 await page.setViewportSize({width:1280,height:900});await page.goto(base+'/#/admin/notifications');await page.waitForSelector('#mail-host');
 const m=await page.evaluate(()=>['#mail-host','#mail-port','#mail-security','#mail-username','#mail-password','#mail-from-address','#mail-from-name'].map(s=>Math.round(document.querySelector(s).getBoundingClientRect().width)));
 check(new Set(m).size===1,`メール送信設定の入力欄は同じ幅（${m.join(',')}）`);
};
