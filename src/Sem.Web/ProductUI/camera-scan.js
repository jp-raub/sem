// 管理者の受付：カメラでQRを読む部品（受付QRの読取りモーダルから、ボタンを押したときだけ読み込む）。
// 映像は端末内のvideo要素に映すだけで、保存も送信もしない（canvasは読取りの間だけ使い、止めると破棄する）。
// 読取りライブラリは同一オリジンの /assets/jsqr.js（jsQR 1.4.0・Apache-2.0。docs/third-party/jsQR.ja.md）。外部へは通信しない。
(()=>{
 const POLL_MS=160,MAX_SIDE=720;
 let libPromise=null;
 function loadLib(){
  if(typeof window.jsQR==='function')return Promise.resolve();
  if(!libPromise)libPromise=new Promise((ok,ng)=>{const s=document.createElement('script');s.src='/assets/jsqr.js';s.onload=()=>typeof window.jsQR==='function'?ok():ng(new Error('lib'));s.onerror=()=>ng(new Error('lib'));document.head.append(s);}).catch(e=>{libPromise=null;throw e;});
  return libPromise;
 }
 const supported=()=>!!(navigator.mediaDevices&&navigator.mediaDevices.getUserMedia)&&window.isSecureContext!==false;
 function failText(e){
  const n=e&&e.name;
  if(n==='NotAllowedError'||n==='SecurityError')return 'カメラの使用が許可されていません。ブラウザーの設定でこのサイトのカメラを許可するか、上の欄にリンクを貼り付けてください。';
  if(n==='NotFoundError'||n==='OverconstrainedError'||n==='DevicesNotFoundError')return 'カメラが見つかりません。上の欄にリンクを貼り付けるか、手入力してください。';
  if(n==='NotReadableError'||n==='AbortError')return 'カメラを使えませんでした（ほかのアプリが使用中の可能性があります）。上の欄にリンクを貼り付けてください。';
  if(e&&e.message==='lib')return '読取り部品を読み込めませんでした。上の欄にリンクを貼り付けてください。';
  return 'カメラを開始できませんでした。上の欄にリンクを貼り付けてください。';
 }
 // create({onText, onChange}) → { el, active, start(), stop() }。elは作り直される画面の間も持ち回せる。
 function create({onText,onChange}){
  const el=document.createElement('div');el.id='scan-camera';el.hidden=true;
  const status=document.createElement('p');status.className='tiny muted';status.setAttribute('role','status');
  const video=document.createElement('video');video.setAttribute('playsinline','');video.muted=true;video.setAttribute('aria-label','カメラの映像（受付QRを枠に映してください）');video.setAttribute('style','display:block;width:100%;max-width:360px;aspect-ratio:1/1;object-fit:cover;background:#000');
  el.append(video,status);
  let stream=null,timer=0,run=0,canvas=null;
  const api={el,error:'',
   async start(){
    if(run>0||stream)return;api.error='';
    if(!supported()){api.error='このブラウザーではカメラを使えません（HTTPSが必要です）。上の欄にリンクを貼り付けてください。';status.textContent=api.error;el.hidden=false;onChange?.();return;}
    const my=++run;el.hidden=false;status.textContent='カメラを起動しています。';onChange?.();
    try{
     await loadLib();
     const s=await navigator.mediaDevices.getUserMedia({audio:false,video:{facingMode:{ideal:'environment'}}});
     if(my!==run){s.getTracks().forEach(t=>t.stop());return;}
     stream=s;video.srcObject=s;await video.play().catch(()=>{});
     status.textContent='受付QRを枠に映してください。映像は保存も送信もしません。';onChange?.();
     canvas=document.createElement('canvas');const cx=canvas.getContext('2d',{willReadFrequently:true});
     const tick=()=>{
      if(my!==run||!stream)return;
      const w=video.videoWidth,h=video.videoHeight;
      if(w>0&&h>0){
       const k=Math.min(1,MAX_SIDE/Math.max(w,h)),cw=Math.max(1,Math.round(w*k)),ch=Math.max(1,Math.round(h*k));
       if(canvas.width!==cw||canvas.height!==ch){canvas.width=cw;canvas.height=ch;}
       cx.drawImage(video,0,0,cw,ch);
       const r=window.jsQR(cx.getImageData(0,0,cw,ch).data,cw,ch,{inversionAttempts:'dontInvert'});
       if(r&&typeof r.data==='string'&&r.data!==''){const t=r.data;api.stop();onText(t);return;}
      }
      timer=setTimeout(tick,POLL_MS);
     };
     tick();
    }catch(e){if(my!==run)return;api.stop();api.error=failText(e);status.textContent=api.error;el.hidden=false;onChange?.();}
   },
   stop(){
    run++;clearTimeout(timer);timer=0;
    if(stream){stream.getTracks().forEach(t=>t.stop());stream=null;}
    video.srcObject=null;canvas=null;el.hidden=true;status.textContent='';onChange?.();
   }};
  return api;
 }
 window.SemCameraScan={create,supported};
})();
