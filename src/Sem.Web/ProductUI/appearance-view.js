'use strict';
// 固定mockのenhancements／event-features最終色計算。本人の解決済み4色だけを受け取る。
window.SemAppearanceView=(()=>{
 const root=document.documentElement,media=matchMedia('(prefers-color-scheme: dark)'),variables=['--green','--hero','--paper','--surface','--ink','--muted','--line','--soft','--accent-soft','--lime'];let saved=null,previewing=null,editor=null,editorGeneration=0,tip=null,tipAnchor=null;
 const helpCatalogue=fetch('/field-help.ja.json',{cache:'no-store',credentials:'same-origin'}).then(r=>r.ok?r.json():null).catch(()=>null);
 function hideHelp(){if(tipAnchor)tipAnchor.removeAttribute('aria-describedby');tip?.remove();tip=null;tipAnchor=null;}
 function showHelp(button){hideHelp();const text=button.closest('.field-help').querySelector('.help-text').textContent;if(!text)return;tip=document.createElement('div');tip.id='appearance-field-help';tip.className='help-float';tip.setAttribute('role','tooltip');tip.textContent=text;document.querySelector('#dialog').append(tip);tipAnchor=button;button.setAttribute('aria-describedby',tip.id);if(tip.showPopover){tip.popover='manual';tip.showPopover();}const r=button.getBoundingClientRect(),t=tip.getBoundingClientRect();tip.style.left=Math.max(8,Math.min(r.left,innerWidth-t.width-8))+'px';tip.style.top=(r.bottom+8+t.height>innerHeight?Math.max(8,r.top-t.height-8):r.bottom+8)+'px';}
 document.addEventListener('click',e=>{if(!e.target.closest('.field-help,.help-float'))hideHelp();});window.addEventListener('scroll',hideHelp,true);
 // 画面デザイン（A やわらか＝今の見た目／B クリーン／C トーナル／D シャープ）。形・余白・罫線だけを変え、色は配色（テーマ）の変数に従う。
 // <html data-style> で切り替える固定のスタイルシートで、利用者の入力をCSSへ入れない。A は何も上書きしない。
 const styles=Object.freeze([{id:'soft',name:'A やわらか（現在の見た目）'},{id:'clean',name:'B クリーン（高密度・業務向け）'},{id:'tonal',name:'C トーナル（大きな面と丸み）'},{id:'sharp',name:'D シャープ（角丸なし）'}].map(Object.freeze));
 const styleIds=styles.map(x=>x.id),validStyle=v=>styleIds.includes(v);
 const STYLE_CSS=`
html[data-style="clean"] :is(.stat,.panel,.table-wrap,.chip,.hero,dialog,.result,.notice){border-radius:8px!important}
html[data-style="clean"] :is(button,input,select,textarea,.badge,code,.cell,.null-cell){border-radius:6px!important}
html[data-style="clean"] :is(.panel){padding:16px!important}
html[data-style="clean"] :is(.stat){padding:12px 14px!important}
html[data-style="clean"] :is(td,th){padding:9px 12px!important}
html[data-style="clean"] button{padding:6px 12px}
html[data-style="clean"] :is(input,select,textarea){padding:7px 9px!important}
html[data-style="clean"] :is(.compact,.sort,.chip button,.demo-bar button){padding:4px 8px}
html[data-style="clean"] .badge{padding:2px 7px!important}
html[data-style="clean"] th{background:color-mix(in srgb,var(--ink) 4%,var(--surface,#fffefa))}
html[data-style="clean"] tbody tr:hover td{background:color-mix(in srgb,var(--ink) 3%,var(--surface,#fffefa))}
html[data-style="clean"] :is(input,select,textarea,button,.panel,.stat,.table-wrap){border-width:1px}
html[data-style="tonal"] :is(.stat,.panel,.hero){border-radius:24px!important}
html[data-style="tonal"] :is(.panel,.stat){border:0!important;background:color-mix(in srgb,var(--green) 6%,var(--surface,#fffefa))!important}
html[data-style="tonal"] .hero{border-radius:28px!important}
html[data-style="tonal"] dialog{border-radius:28px!important}
html[data-style="tonal"] .table-wrap{border-radius:18px!important}
html[data-style="tonal"] :is(input,select,textarea){border-radius:14px!important;padding:11px 14px!important}
html[data-style="tonal"] button{border-radius:999px!important;padding:10px 20px}
html[data-style="tonal"] :is(.compact,.sort,.chip button,.demo-bar button){padding:5px 12px}
html[data-style="tonal"] :is(.badge,.chip){border-radius:999px!important}
html[data-style="tonal"] :is(.notice,.result,.cell,.null-cell){border-radius:12px!important}
html[data-style="tonal"] main{padding-top:44px}
html[data-style="sharp"] *,html[data-style="sharp"] *::before,html[data-style="sharp"] *::after{border-radius:0!important}
html[data-style="sharp"] :is(.panel,.stat,.table-wrap,input,select,textarea,button,dialog,.chip,.notice,.result){border:1px solid var(--ink)!important}
html[data-style="sharp"] input:is([type="checkbox"],[type="radio"]){border:2px solid var(--ink)!important}
html[data-style] input[type="radio"]{border-radius:50%!important}
html[data-style="sharp"] .stat{border-left:6px solid var(--green)!important}
html[data-style="sharp"] :is(th){background:var(--ink)!important;color:var(--surface,#fff)!important}
html[data-style="sharp"] :is(th) :is(button,.sort){color:inherit!important;border:0!important}
html[data-style="sharp"] .badge{border:1px solid currentColor}
html[data-style="sharp"] dialog{box-shadow:8px 8px 0 #000!important}
html[data-style="sharp"] .meter{height:10px}
html[data-style="sharp"] main h1{display:inline-block;border-bottom:3px solid var(--green);padding-bottom:4px}
`;
 {const sheet=document.createElement('style');sheet.id='sem-design-style';sheet.textContent=STYLE_CSS;document.head.append(sheet);}
 const hex=v=>typeof v==='string'&&v.length===7&&/^#[0-9a-f]{6}$/i.test(v);
 const valid=v=>v&&Object.keys(v).filter(k=>k!=='style').sort().join(',')==='actorId,colors,eventId,mode,palette'&&(v.style===undefined||validStyle(v.style))&&typeof v.actorId==='string'&&(v.eventId===null||typeof v.eventId==='string')&&['green','blue','purple','amber'].includes(v.palette)&&['system','light','dark'].includes(v.mode)&&(v.colors===null||v.colors&&Object.keys(v.colors).sort().join(',')==='accent,background,surface,text'&&Object.values(v.colors).every(hex));
 const mix=(value,white)=>'#'+value.slice(1).match(/../g).map(h=>{const n=parseInt(h,16);return Math.round(n+(255-n)*white).toString(16).padStart(2,'0');}).join('');
 function paint(){variables.forEach(v=>root.style.removeProperty(v));const shown=previewing||saved;root.dataset.palette=shown?.palette||'green';root.dataset.style=validStyle(shown?.style)?shown.style:'soft';const mode=shown?.mode||'system';root.dataset.mode=mode==='system'?(media.matches?'dark':'light'):mode;const t=shown?.colors;if(!t)return;const values=root.dataset.mode==='dark'?{'--green':mix(t.accent,.5),'--hero':'#223039','--accent-soft':'#2b3c43','--lime':'#344853'}:{'--green':t.accent,'--hero':t.accent,'--paper':t.background,'--surface':t.surface,'--ink':t.text,'--muted':mix(t.text,.3),'--line':mix(t.text,.82),'--soft':t.background,'--accent-soft':mix(t.accent,.9),'--lime':mix(t.accent,.8)};for(const[k,v]of Object.entries(values))root.style.setProperty(k,v);}
 function reset(){previewing=null;hideHelp();editorGeneration++;editor?.controller.abort();editor=null;saved=null;paint();cssReset();}function apply(v,actorId,eventId){previewing=null;if(!valid(v)||v.actorId!==actorId||v.eventId!==eventId){reset();throw Error('appearance');}saved={...v,colors:v.colors?{...v.colors}:null};paint();if(!CSS_OFF&&cssActor!==actorId)cssLoad(actorId);}
 // 下書きのプレビュー（サービス管理のテーマ編集。WP22 PR⑥）。確定した値（saved）は変えず、CSS変数・data属性だけを重ねる。サーバーへは送らず、保存もしない。
 // 受け取るのは解決後の4色・明るさ・テーマID・組み込みか。組み込み4色で配色がサーバーの標準と一致するときは標準パレット（colors:null）として扱う（サーバーの選択肢と同じ判定）。
 const NATIVE={green:['#1E6557','#F5F7F3','#FFFEFA','#18312E'],blue:['#285F91','#F5F7F3','#FFFEFA','#18312E'],purple:['#775087','#F5F7F3','#FFFEFA','#18312E'],amber:['#906322','#F5F7F3','#FFFEFA','#18312E']};
 function preview(v){
  if(!saved||!v||Object.keys(v).filter(k=>k!=='style').sort().join(',')!=='builtIn,colors,mode,themeId'||(v.style!==undefined&&!validStyle(v.style))||typeof v.builtIn!=='boolean'||typeof v.themeId!=='string'||!['system','light','dark'].includes(v.mode)||!v.colors||Object.keys(v.colors).sort().join(',')!=='accent,background,surface,text'||!Object.values(v.colors).every(hex))return false;
  const c=v.colors,list=[c.accent,c.background,c.surface,c.text].map(x=>x.toUpperCase()),native=v.builtIn&&NATIVE[v.themeId]&&NATIVE[v.themeId].every((x,i)=>x===list[i]);
  previewing={actorId:saved.actorId,eventId:saved.eventId,palette:native?v.themeId:'green',mode:v.mode,style:v.style??saved.style,colors:native?null:{accent:list[0],background:list[1],surface:list[2],text:list[3]}};paint();return true;
 }
 function restore(){if(!previewing)return;previewing=null;paint();}
 const copy=v=>v?({...v,colors:v.colors?{...v.colors}:null}):null;
 const bound=(v,actorId,eventId)=>valid(v)&&v.actorId===actorId&&v.eventId===eventId;
 function editorValid(v,actorId,eventId){return v&&Object.keys(v).sort().join(',')==='actorId,choices,color,current,eventId,inherited,mode,style,version'&&(v.style===null||validStyle(v.style))&&Number.isSafeInteger(v.version)&&v.version>=0&&v.actorId===actorId&&v.eventId===eventId&&bound(v.current,actorId,eventId)&&bound(v.inherited,actorId,eventId)&&(v.mode===null||['system','light','dark'].includes(v.mode))&&Array.isArray(v.choices)&&v.choices.length>0&&v.choices.length<=1024&&v.choices.every(c=>c&&Object.keys(c).sort().join(',')==='colors,id,name,palette'&&typeof c.id==='string'&&c.id.length>0&&c.id.length<=128&&typeof c.name==='string'&&c.name.trim().length>0&&c.name.length<=256&&bound({actorId,eventId,palette:c.palette,mode:'system',colors:c.colors},actorId,eventId))&&new Set(v.choices.map(c=>c.id)).size===v.choices.length&&(v.color===null||v.choices.some(c=>c.id===v.color));}
 function closeEditor(){hideHelp();delete document.querySelector('#dialog').dataset.appearanceEditor;document.querySelector('#modal-submit').disabled=false;document.querySelector('#cancel').onclick=null;if(!editor)return;editorGeneration++;const current=editor;editor=null;current.controller.abort();if(saved&&current.original&&saved.actorId===current.actorId&&saved.eventId===current.eventId){saved=copy(current.original);paint();}document.querySelector('#modal-submit').disabled=false;document.querySelector('#modal-form')?.removeAttribute('aria-busy');document.querySelector('#cancel').onclick=null;document.querySelector('#menu')?.focus();}
 async function openEditor({actorId,eventId,onUnauthorized}){const dialog=document.querySelector('#dialog');if(editor||dialog.open||!bound(saved,actorId,eventId))return;const token=++editorGeneration,controller=new AbortController();editor={actorId,eventId,controller,original:copy(saved),version:0,initial:null,ready:false,busy:false,onUnauthorized};dialog.dataset.appearanceEditor='true';
 const $=s=>document.querySelector(s);$('#dialog-title').textContent='あなたの表示設定';$('#dialog-body').innerHTML='<p role="status">保存済み設定を読み込んでいます。</p>';$('#modal-error').textContent='';$('#cancel').hidden=false;$('#cancel').onclick=()=>dialog.close();$('#modal-submit').textContent='適用';$('#modal-submit').disabled=true;dialog.showModal();
 try{const response=await fetch(eventId===null?'/api/ui/appearance/editor':'/api/ui/events/'+encodeURIComponent(eventId)+'/appearance/editor',{cache:'no-store',credentials:'same-origin',signal:controller.signal});if(token!==editorGeneration||!dialog.open)return;if(response.status===401){reset();dialog.close();onUnauthorized();return;}if(!response.ok)throw Error('editor');const text=await response.text();if(text.length>1048576)throw Error('editor');const v=JSON.parse(text);if(!editorValid(v,actorId,eventId))throw Error('editor');if(token!==editorGeneration||!dialog.open)return;editor.original=copy(v.current);apply(v.current,actorId,eventId);
 $('#dialog-body').innerHTML='<div class="form-grid"><label><span class="compact-caption">配色<span class="field-status">任意</span></span><span class="field-help" data-help-key="appearance.color"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><select name="color"><option value="">既定設定に従う</option></select></label><label><span class="compact-caption">明るさ<span class="field-status">任意</span></span><span class="field-help" data-help-key="appearance.mode"><button type="button" class="help-button" aria-label="入力説明を表示">?</button><span class="help-text" role="tooltip"></span></span><select name="mode"><option value="">既定設定に従う</option><option value="system">端末設定に従う</option><option value="light">ライト</option><option value="dark">ダーク</option></select></label><label><span class="compact-caption">画面デザイン<span class="field-status">任意</span></span><select name="style"><option value="">既定設定に従う</option>'+styles.map(x=>'<option value="'+x.id+'">'+x.name+'</option>').join('')+'</select></label></div><p class="tiny muted" role="status">配色・画面デザインをプレビューできます。「適用」で保存すると、次回以降のログインでも使われます。保存せずにキャンセル・閉じる・Escape・背景の操作をすると元の配色に戻ります。</p>'+'<p><button type="button" class="compact" data-custom-css="personal" data-unlisted>カスタムCSSを編集…</button></p>';
 const color=$('#dialog-body select[name=color]'),mode=$('#dialog-body select[name=mode]'),style=$('#dialog-body select[name=style]');for(const choice of v.choices){const option=document.createElement('option');option.value=choice.id;option.textContent=choice.name;color.append(option);}color.value=v.color??'';mode.value=v.mode??'';style.value=v.style??'';editor.version=v.version;editor.initial={color:color.value,mode:mode.value,style:style.value};editor.ready=true;$('#modal-submit').disabled=false;
 const preview=()=>{if(token!==editorGeneration||!dialog.open)return;const choice=v.choices.find(c=>c.id===color.value),base=v.inherited;apply({actorId,eventId,palette:choice?.palette??base.palette,colors:choice?choice.colors:base.colors,mode:mode.value||base.mode,style:style.value||base.style},actorId,eventId);};color.onchange=preview;mode.onchange=preview;style.onchange=preview;for(const hint of $('#dialog-body').querySelectorAll('.field-help')){const button=hint.querySelector('button');button.onclick=e=>{e.preventDefault();e.stopPropagation();showHelp(button);};button.onfocus=()=>showHelp(button);button.onmouseenter=()=>showHelp(button);button.onmouseleave=hideHelp;button.onblur=hideHelp;}color.focus();const catalogue=await helpCatalogue;if(token===editorGeneration&&dialog.open)for(const hint of $('#dialog-body').querySelectorAll('.field-help'))hint.querySelector('.help-text').textContent=typeof catalogue?.[hint.dataset.helpKey]==='string'?catalogue[hint.dataset.helpKey]:'説明文を読み込めませんでした。';
 }catch{if(token!==editorGeneration||!dialog.open)return;$('#dialog-body').innerHTML='<p role="alert">表示設定を読み込めませんでした。対象・閲覧権限・通信状態を確認して開き直してください。</p>';}}

 // ---- 保存（個人の層だけ。サイト・イベントの層は触らない） ----
 const resolvedUrl=eventId=>eventId===null?'/api/ui/appearance':'/api/ui/events/'+encodeURIComponent(eventId)+'/appearance';
 async function csrfToken(signal){const r=await fetch('/api/auth/csrf',{cache:'no-store',credentials:'same-origin',signal});if(r.status===401)return null;if(!r.ok)throw Error('csrf');const j=await r.json();if(typeof j?.token!=='string')throw Error('csrf');return j.token;}
 // 保存後の合成結果（個人→イベント→サイト→既定）を読取APIから取り直す。失敗しても保存の成否は変えない。
 async function resolved(actorId,eventId){try{const r=await fetch(resolvedUrl(eventId),{cache:'no-store',credentials:'same-origin'});if(!r.ok)return null;const text=await r.text();if(text.length>65536)return null;const v=JSON.parse(text);return bound(v,actorId,eventId)?v:null;}catch{return null;}}
 const savedShape=(v,sent)=>v&&Object.keys(v).sort().join(',')==='mode,style,themeId,version'&&v.version===sent.expectedVersion+1&&v.themeId===sent.themeId&&v.mode===sent.mode&&v.style===sent.style;
 function setBusy(on){const dialog=document.querySelector('#dialog');document.querySelector('#modal-form')?.setAttribute('aria-busy',String(on));document.querySelector('#modal-submit').disabled=on;for(const e of dialog.querySelectorAll('#dialog-body select'))e.disabled=on;}
 async function submit(){const dialog=document.querySelector('#dialog'),current=editor;if(!current||!current.ready||current.busy||!dialog.open||dialog.dataset.appearanceEditor!=='true')return;const token=editorGeneration,{actorId,eventId}=current,$=s=>document.querySelector(s);
  const color=$('#dialog-body select[name=color]'),mode=$('#dialog-body select[name=mode]'),style=$('#dialog-body select[name=style]');if(!color||!mode||!style)return;
  if(color.value===current.initial.color&&mode.value===current.initial.mode&&style.value===current.initial.style){dialog.close();return;}
  const sent={expectedVersion:current.version,themeId:color.value===''?null:color.value,mode:mode.value===''?null:mode.value,style:style.value===''?null:style.value},error=text=>{if(token===editorGeneration&&dialog.open)$('#modal-error').textContent=text;};
  current.busy=true;setBusy(true);$('#modal-error').textContent='';
  let status=0,body=null;
  try{const csrf=await csrfToken();if(csrf===null)status=401;else{const r=await fetch('/api/ui/appearance/personal',{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf},body:JSON.stringify(sent)});status=r.status;try{const text=await r.text();body=text.length<=4096?JSON.parse(text):null;}catch{body=null;}}}catch{status=0;}
  current.busy=false;
  const live=token===editorGeneration&&dialog.open&&editor===current;
  if(status===200&&savedShape(body,sent)){const view=await resolved(actorId,eventId);
   if(token===editorGeneration&&dialog.open&&editor===current){if(view){current.original=copy(view);apply(view,actorId,eventId);}else if(saved){current.original=copy(saved);}dialog.close();}
   else if(view&&bound(saved,actorId,eventId))apply(view,actorId,eventId);
   return;}
  if(!live)return;
  setBusy(false);
  if(status===401){reset();dialog.close();current.onUnauthorized();return;}
  if(status===409){$('#modal-submit').disabled=true;error('表示設定は他の操作で更新されています。キャンセルして開き直し、最新の設定を確認してください。');return;}
  if(status===429){error('操作が多すぎます。時間をおいてもう一度お試しください。');return;}
  if(status===400){error('入力内容を保存できませんでした。選択肢が変更された可能性があります。キャンセルして開き直してください。');return;}
  if(status===200){$('#modal-submit').disabled=true;error('保存の結果を確認できませんでした。キャンセルして開き直し、現在の設定を確認してください。');return;}
  error(status===0?'通信に失敗しました。保存されたかどうかを確認できません。キャンセルして開き直し、現在の設定を確認してください。':'保存できませんでした。時間をおいてもう一度お試しください。');}
 // ---- カスタムCSS（サイト全体は管理者、自分の画面は本人。生のCSSをサーバーが検査して保存する） ----
 // 適用は <style> を2枚（サイト→個人）と、その後ろの保護規則1枚。保護規則は警告・確認ボタンなどの重要な表示を !important で守り、
 // 保存側が !important を拒否するため、利用者のCSSが保護規則を上書きすることはない。それでも重要な表示が消えた場合は、実測して自動で無効にする。
 // URLに sem-css=off を付けると、サイト・個人のCSSを適用せずに開ける（壊れたCSSで画面が操作できないときの逃げ道。保存値は変えない）。
 const CSS_LIMIT=16384,CSS_OFF=/[?&]sem-css=off(?:&|$)/.test(location.search);
 const CSS_ERRORS={size:'CSSが長すぎます（16384文字まで）。',control:'使えない制御文字が含まれています。',escape:'バックスラッシュ（\\）は使えません。',markup:'「<」は使えません。',comment:'コメントの「/* … */」が閉じていません。',url:'外部の読み込み（url()・image-set() など）は使えません。',import:'@import は使えません。',
  'at-rule':'使える @ ルールは @media・@supports・@keyframes だけです。',script:'実行や外部参照につながる記法は使えません。',important:'!important は使えません。',braces:'波かっこ「{ }」の数が合いません。',quote:'引用符が閉じていません。',enabled:'本文が空のままでは有効にできません。',body:'入力内容を保存できませんでした。'};
 const CRITICAL='[role="alert"]:not([hidden]),.notice:not([hidden]),#modal-submit:not([hidden]),#cancel:not([hidden]),#modal-error:not([hidden]),dialog[open]';
 const GUARD_CSS=`html :is([role="alert"],[role="status"],.notice,.result,#modal-error,#modal-submit,#cancel,dialog,.custom-css-dialog,.custom-css-dialog *){visibility:visible!important;opacity:1!important;clip-path:none!important;pointer-events:auto!important;transform:none!important;filter:none!important}`;
 let cssLayers={site:{css:'',enabled:false,version:0},personal:{css:'',enabled:false,version:0}},cssActor=null,cssBanner=null,cssTimer=0,cssOpen=null;
 function cssSheet(id){let e=document.getElementById(id);if(!e){e=document.createElement('style');e.id=id;document.head.append(e);}return e;}
 function cssSheets(){return[document.getElementById('sem-custom-css-site'),document.getElementById('sem-custom-css-personal')].filter(Boolean);}
 function cssApply(){
  if(CSS_OFF)return;
  const site=cssSheet('sem-custom-css-site'),personal=cssSheet('sem-custom-css-personal'),guard=cssSheet('sem-custom-css-guard');
  site.textContent=cssLayers.site.enabled?cssLayers.site.css:'';personal.textContent=cssLayers.personal.enabled?cssLayers.personal.css:'';guard.textContent=GUARD_CSS;
  site.disabled=personal.disabled=false;document.head.append(guard); // 保護規則を最後に置く
  if(cssBanner){cssBanner.remove();cssBanner=null;}
  cssAuditSoon();
 }
 function cssVisible(el){const r=el.getBoundingClientRect(),c=getComputedStyle(el);return c.display!=='none'&&c.visibility!=='hidden'&&Number(c.opacity)>0&&r.width>0&&r.height>0;}
 // 重要な表示（警告・確認ボタン・開いているダイアログ）が、CSSを外したときは見えていたのに、適用すると見えなくなったら、CSSを無効にして知らせる。
 function cssAudit(){
  const sheets=cssSheets().filter(x=>x.textContent);if(!sheets.length)return;
  const list=[...document.querySelectorAll(CRITICAL)];sheets.forEach(x=>{x.disabled=true;});const before=list.map(cssVisible);sheets.forEach(x=>{x.disabled=false;});
  if(!list.some((el,i)=>before[i]&&!cssVisible(el)))return;
  sheets.forEach(x=>{x.textContent='';});
  if(!cssBanner){cssBanner=document.createElement('p');cssBanner.setAttribute('role','alert');cssBanner.className='notice';cssBanner.id='custom-css-disabled';cssBanner.textContent='カスタムCSSが警告や確認ボタンなどの重要な表示を隠したため、このページでは適用を止めました。表示設定（管理者はサイトのテーマ設定）でCSSを直してください。';document.body.prepend(cssBanner);}
 }
 function cssAuditSoon(){clearTimeout(cssTimer);cssTimer=setTimeout(cssAudit,150);}
 new MutationObserver(()=>{if(cssSheets().some(x=>x.textContent))cssAuditSoon();}).observe(document.documentElement,{childList:true,subtree:true,attributes:true,attributeFilter:['hidden','open','class']});
 const cssLayerOk=l=>l&&Object.keys(l).sort().join(',')==='css,enabled,version'&&typeof l.css==='string'&&l.css.length<=CSS_LIMIT&&typeof l.enabled==='boolean'&&Number.isSafeInteger(l.version)&&l.version>=0;
 async function cssLoad(actorId){
  cssActor=actorId;
  try{const r=await fetch('/api/ui/custom-css',{cache:'no-store',credentials:'same-origin'});if(!r.ok||cssActor!==actorId)return;const text=await r.text();if(text.length>3*CSS_LIMIT+1024)return;const v=JSON.parse(text);
   if(!v||Object.keys(v).sort().join(',')!=='personal,site'||!cssLayerOk(v.site)||!cssLayerOk(v.personal))return;cssLayers={site:v.site,personal:v.personal};cssApply();}
  catch{/* CSSが読めなくても画面は標準の見た目で使える */}
 }
 function cssReset(){cssActor=null;cssLayers={site:{css:'',enabled:false,version:0},personal:{css:'',enabled:false,version:0}};for(const x of cssSheets())x.textContent='';if(cssBanner){cssBanner.remove();cssBanner=null;}}
 async function openCustomCss(scope){
  if(cssOpen||!['site','personal'].includes(scope)||!saved)return;
  const actorId=saved.actorId,site=scope==='site';
  const dlg=document.createElement('dialog');dlg.className='custom-css-dialog';dlg.setAttribute('aria-labelledby','custom-css-title');cssOpen=dlg;
  dlg.innerHTML='<form method="dialog"><h2 id="custom-css-title"></h2><p class="tiny muted" id="custom-css-note"></p><p role="status" id="custom-css-loading">読み込んでいます。</p></form>';
  document.body.append(dlg);dlg.addEventListener('close',()=>{dlg.remove();cssOpen=null;});dlg.showModal();
  const form=dlg.querySelector('form');form.querySelector('#custom-css-title').textContent=site?'サイトのカスタムCSS':'あなたのカスタムCSS';
  form.querySelector('#custom-css-note').textContent=(site?'全員の画面に適用されます。':'あなたの画面だけに適用されます。')+'生のCSSを書けます。外部の読み込み（url()・@import など）、!important、@media・@supports・@keyframes 以外の @ ルールは保存できません。警告や確認ボタンなどの重要な表示は隠せません。保存してもURLに ?sem-css=off を付ければ、CSSなしで開けます。';
  let current;
  try{const r=await fetch('/api/ui/custom-css',{cache:'no-store',credentials:'same-origin'});if(!r.ok)throw 0;const v=await r.json();if(!cssLayerOk(v?.[scope]))throw 0;current=v[scope];}
  catch{if(dlg.open){form.querySelector('#custom-css-loading').textContent='読み込めませんでした。開き直してください。';form.insertAdjacentHTML('beforeend','<div class="actions"><button value="cancel" class="compact">閉じる</button></div>');}return;}
  form.querySelector('#custom-css-loading').remove();
  form.insertAdjacentHTML('beforeend','<label><span class="compact-caption">CSS</span><textarea name="css" rows="12" spellcheck="false" style="width:100%;font-family:ui-monospace,Menlo,Consolas,monospace" maxlength="'+CSS_LIMIT+'"></textarea></label><label><input type="checkbox" name="enabled"> カスタムCSSを有効にする</label><p role="alert" id="custom-css-error"></p><div class="actions"><button type="submit" class="primary" id="custom-css-save">保存</button><button type="button" id="custom-css-cancel" class="compact">キャンセル</button></div>');
  const area=form.querySelector('textarea'),on=form.querySelector('[name=enabled]'),err=form.querySelector('#custom-css-error'),save=form.querySelector('#custom-css-save');
  area.value=current.css;on.checked=current.enabled;form.querySelector('#custom-css-cancel').onclick=()=>dlg.close();
  form.onsubmit=async e=>{e.preventDefault();if(save.disabled)return;save.disabled=true;err.textContent='';let status=0,body=null;
   try{const csrf=await csrfToken();if(csrf===null)status=401;else{const r=await fetch('/api/ui/custom-css/'+scope,{method:'POST',cache:'no-store',credentials:'same-origin',headers:{'Content-Type':'application/json','X-CSRF-TOKEN':csrf},body:JSON.stringify({expectedVersion:current.version,css:area.value,enabled:on.checked})});status=r.status;body=await r.json().catch(()=>null);}}catch{status=0;}
   if(!dlg.open)return;
   if(status===200&&cssLayerOk(body)&&body.version===current.version+1){if(cssActor===actorId){cssLayers={...cssLayers,[scope]:body};cssApply();}dlg.close();return;}
   save.disabled=false;
   if(status===400)err.textContent=CSS_ERRORS[body?.code]||CSS_ERRORS.body;
   else if(status===401)err.textContent='ログインし直してください。';
   else if(status===403)err.textContent='サイトのCSSを変更できるのは全体管理者だけです。';
   else if(status===409){save.disabled=true;err.textContent='CSSは他の操作で更新されています。キャンセルして開き直し、最新の内容を確認してください。';}
   else if(status===429)err.textContent='操作が多すぎます。時間をおいてもう一度お試しください。';
   else err.textContent=status===0?'通信に失敗しました。保存されたかどうかを確認できません。キャンセルして開き直してください。':'保存できませんでした。時間をおいてもう一度お試しください。';};
 }
 document.addEventListener('click',e=>{const b=e.target.closest?.('[data-custom-css]');if(b&&!b.disabled)openCustomCss(b.dataset.customCss);});

 document.querySelector('#dialog').addEventListener('close',closeEditor);
 media.addEventListener('change',paint);reset();return Object.freeze({styles,valid,apply,reset,preview,restore,openEditor,editorValid,closeEditor,submit,openCustomCss});
})();
