'use strict';
// 日付・時刻の「選んで入力」部品（共通）。画面の配置には触れず、入力欄に data-sem-picker を付けるだけで使える。
// 値は入力欄そのもの（打ち込んでも選んでもよい）。選ぶ操作は端末のネイティブ選択UI（showPicker）に任せる：
//   モバイルは各端末のUI、PCはブラウザーの日付・時刻の選択UI。showPicker が使えない環境では隠し入力を一時的に見せて操作できるようにする。
// data-sem-picker の値：
//   "datetime"＝文字入力欄（yyyy/MM/dd HH:mm）。内部ではdatetime-localを使い、選んだ値を同じ書式へ戻す。
//   "date"／"time"＝type=date／type=time の入力欄。欄を押すと showPicker を呼ぶ（ボタン・ラッパーは足さない）。
// 守ること：値・内容はconsole・URL・端末保存へ出さない。localStorage／sessionStorageを使わない。選択は入力欄へ input／change を送るだけで、送信・保存はしない。
(()=>{
  const MARK='semPickerReady';
  const KINDS={datetime:'datetime-local',date:'date',time:'time'};
  const LABELS={datetime:'カレンダーから日時を選択',date:'カレンダーから日付を選択',time:'時計から時刻を選択'};
  const ICONS={datetime:'📅',date:'📅',time:'🕒'};
  const pad=(n,w=2)=>String(n).padStart(w,'0');
  // 画面の書式（yyyy/MM/dd HH:mm）⇔ datetime-local の値（yyyy-MM-ddTHH:mm）。形式が違えば空にする（推測で補わない）。
  const toNative=text=>{const m=/^(\d{4})\/(\d{2})\/(\d{2}) (\d{2}):(\d{2})$/.exec(String(text||'').trim());return m?`${m[1]}-${m[2]}-${m[3]}T${m[4]}:${m[5]}`:'';};
  const toText=value=>{const m=/^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(String(value||''));return m?`${m[1]}/${m[2]}/${m[3]} ${m[4]}:${m[5]}`:'';};
  function style(){
    if(document.getElementById('sem-picker-style'))return;
    const s=document.createElement('style');s.id='sem-picker-style';
    s.textContent='.sem-picker-wrap{display:inline-flex;align-items:center;gap:4px;position:relative;max-width:100%}'
      +'.sem-picker-wrap>input:not(.sem-picker-proxy){flex:1 1 auto;min-width:0}'
      +'.sem-picker-button{flex:0 0 auto;min-width:32px;min-height:32px;padding:0 6px;line-height:1;cursor:pointer}'
      +'.sem-picker-proxy{position:absolute;right:0;bottom:0;width:1px;height:1px;opacity:0;pointer-events:none;border:0;padding:0}'
      +'.sem-picker-proxy.sem-picker-visible{position:static;width:auto;height:auto;opacity:1;pointer-events:auto}';
    document.head.appendChild(s);
  }
  function show(input){
    try{input.showPicker();return true;}catch{return false;}
  }
  function enhance(field){
    const kind=field.dataset.semPicker||(field.dataset.datetime?'datetime':'');
    if(!KINDS[kind]||field.dataset[MARK]||!field.parentNode)return;
    field.dataset[MARK]='true';
    // date／time は入力欄そのものがネイティブの選択UIを持つ。画面の構造・寸法を変えないため、ボタンは足さず、欄を押したときにも選択UIを開く。
    if(kind!=='datetime'){
      field.addEventListener('click',()=>{if(!field.disabled&&!field.readOnly)show(field);});
      return;
    }
    const wrap=document.createElement('span');wrap.className='sem-picker-wrap';
    field.parentNode.insertBefore(wrap,field);wrap.appendChild(field);
    const button=document.createElement('button');button.type='button';button.className='sem-picker-button compact';
    button.setAttribute('aria-label',LABELS[kind]);button.title=LABELS[kind];button.textContent=ICONS[kind];
    wrap.appendChild(button);
    let proxy=null;
    if(kind==='datetime'){
      proxy=document.createElement('input');proxy.type='datetime-local';proxy.className='sem-picker-proxy';proxy.tabIndex=-1;
      proxy.setAttribute('aria-label',LABELS[kind]);proxy.setAttribute('aria-hidden','true');proxy.setAttribute('data-sem-picker-proxy','');
      // 隠し入力はフォームの値に含めない（name無し）。min/maxは元の入力欄のdata-min／data-maxを引き継ぐ。
      if(field.dataset.min)proxy.min=field.dataset.min;if(field.dataset.max)proxy.max=field.dataset.max;
      wrap.appendChild(proxy);
      proxy.addEventListener('change',()=>{
        const text=toText(proxy.value);proxy.classList.remove('sem-picker-visible');
        if(!text)return;
        field.value=text;field.dispatchEvent(new Event('input',{bubbles:true}));field.dispatchEvent(new Event('change',{bubbles:true}));field.focus({preventScroll:true});
      });
    }
    button.addEventListener('click',()=>{
      if(field.disabled||field.readOnly)return;
      if(proxy){
        proxy.value=toNative(field.value);
        if(!show(proxy)){proxy.classList.add('sem-picker-visible');proxy.focus();}
      }else if(!show(field)){field.focus();}
    });
  }
  function scan(root){
    if(!root||!root.querySelectorAll)return;
    style();
    if(root.matches&&root.matches('[data-sem-picker],[data-datetime]'))enhance(root);
    for(const field of root.querySelectorAll('[data-sem-picker],[data-datetime]'))enhance(field);
  }
  // 描画の直後（マイクロタスク。次の描画・入力操作より前）に付ける。遅らせると、入力中の欄を後から包み直してフォーカスを失わせうる。
  const observer=new MutationObserver(()=>scan(document.body));
  const start=()=>{scan(document.body);observer.observe(document.body,{childList:true,subtree:true});};
  if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',start);else start();
  window.SemPicker={enhance:scan,toNative,toText};
})();
