'use strict';
const app = document.querySelector('#app');
const dialog = document.querySelector('dialog');
const reduce = matchMedia('(prefers-reduced-motion: reduce)');
const designs = {A:'水镜', B:'星图', C:'机芯', D:'云衡'};
const pages = {overview:'系统总览',temperature:'设备温度',usage:'AI 账本',events:'事件记录'};
const designFromHash = ()=>Object.hasOwn(designs,location.hash.slice(1))?location.hash.slice(1):'D';
const state = {design:designFromHash(),page:'overview',motion:true,scene:true,metric:0,range:0,rank:0,platform:0,wide:false};
state.night = new URLSearchParams(location.search).has('night');
const procs = [
  ['Chrome',4.82,286,6.4,1.2,24],
  ['VS Code',2.36,148,3.1,6.7,12],
  ['系统服务',1.87,24,1.2,2.8,9],
  ['Terminal',1.15,312,.6,3.1,4],
  ['文件资源管理器',.76,18,.4,.3,2],
  ['Vivaldi',.52,72,.8,1.6,5]
];
const ranks = ['提交','增长','CPU','I/O'];
const units = ['GB','MB','%','MB/s'];
const events = [
  ['14:02','提交内存升至 76%','已回落','alert','持续约 2 分钟，14:04 回落到 58%。当前提交内存为 26.4 GB，占系统上限的 55%。'],
  ['13:48','标记桌面卡顿','已记录','flag','标记前后 30 秒内，桌面帧间隔最大为 386 ms。单次间隔无法确定卡顿原因。'],
  ['09:00','启动系统监控','正常','check','本次演示从 09:00 开始记录，包含进程占用、资源采样和事件。']
];
const platforms = ['Codex','Kimi Code','GLM','DeepSeek'];
const movement = ()=>state.motion && !reduce.matches;
function choice(key,labels,selected,label) {
  return `<div role="group" class="choose" aria-label="${label}">${labels.map((t,i)=>`<button data-${key}="${i}" aria-pressed="${selected===i}">${t}</button>`).join('')}</div>`;
}
function heading() {
  return `<header>
    <div class="brand"><svg class="seal" viewBox="0 0 100 100" aria-hidden="true"><path fill="currentColor" fill-rule="evenodd" d="M71 23C58 9 35 12 22 29C8 48 18 76 42 83C62 90 81 77 83 60C84 44 72 36 60 39C47 42 44 54 51 61C55 66 62 66 68 61C57 64 52 58 55 51C59 41 72 46 72 58C72 70 58 77 44 72C26 67 20 49 28 35C37 20 56 17 67 28L64 33Q76 32 84 25L76 22L78 17L70 21ZM73 24a1.5 1.5 0 1 0 0 3a1.5 1.5 0 1 0 0-3Z"/><path d="M66 23L61 13L66 15L67 8M74 29Q86 34 91 29" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"/></svg>烛龙</div>
    <nav aria-label="主导航">${Object.entries(pages).map(([id,label])=>`<button data-page="${id}" aria-pressed="${id===state.page}">${icon(id)}${label}</button>`).join('')}</nav>
    <div class="tools">
      <div class="variants" role="group" aria-label="原型对照">${Object.entries(designs).map(([key,name],i)=>`<button data-design="${key}" title="${name}（按 ${i+1}）" aria-pressed="${key===state.design}">${key}<span>${name}</span></button>`).join('')}</div>
      ${state.design==='D'?`<button data-tone title="切换昼夜" aria-label="夜间模式" aria-pressed="${state.night}">
        <svg class="icon sun" viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="4"/><path d="M12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.5 1.5m11 11L19 19M5 19l1.5-1.5m11-11L19 5"/></svg>
        ${icon('moon')}<span class="to-day">日间</span><span class="to-night">夜间</span>
      </button>`:''}
      <button data-scene title="背景装饰" aria-label="背景装饰" aria-pressed="${state.scene}">${icon('scene')}</button>
      <button data-motion title="${reduce.matches?'跟随系统减少动态效果':movement()?'关闭动效':'开启动效'}" aria-label="动效" aria-pressed="${movement()}" ${reduce.matches?'disabled':''}>${icon('motion')}</button>
    </div>
    <div class="sample">${icon('clock')} 演示数据 <time>14:32</time></div>
  </header>`;
}
function landscape() {
  return `<section class="landscape">
    <button class="mirror-btn" data-status aria-label="查看提交内存详情">${waterMirror()}</button>
    <div class="waterline">
      <div class="detail-label">提交内存 <span>平稳</span></div>
      <strong>55<small>%</small></strong>
      <p>已提交 <b>26.4</b> GB　上限 <b>48.0</b> GB</p>
    </div>
  </section>`;
}
function consoleFace() {
  return `<div class="console">
    <button data-status class="instrument" aria-label="查看提交内存详情">${meter()}
      <div class="lcd"><b>55<small>%</small></b><span>已提交 / 上限<br><strong>26.4 / 48.0 GB</strong></span></div>
    </button>
    ${resourceStrip()}
  </div>`;
}
function rankValue(proc,i) {
  return `${i===1?'+':''}${proc[i+1].toFixed([2,0,1,1][i])}<small>${units[i]}</small>`;
}
function ranking() {
  const {rank,design} = state;
  const list = [...procs].sort((a,b)=>b[rank+1]-a[rank+1]);
  const table = design==='C'||design==='D';
  return `<section class="ranking${table?' matrix':''}">
    <div class="cap"><h2>进程占用</h2>${table?'<span>按应用合并</span>':''}${choice('rank',ranks,rank,'排行口径')}</div>
    ${table?`<div class="columns"><span>应用</span>${ranks.map((r,i)=>`<button data-rank="${i}" aria-pressed="${rank===i}">${r}${rank===i?icon('sort'):''}</button>`).join('')}</div>`:''}
    ${list.slice(0,table?6:5).map(p=>{
      const i = procs.indexOf(p);
      return `<button class="proc" data-proc="${i}">
        <span class="proc-title">${appIcon(i)}${p[0]}</span>
        ${table?ranks.map((_,j)=>`<span class="number ${j===rank?'highlight':''}" style="--amount:${p[j+1]/list[0][rank+1]*100}%">${rankValue(p,j)}</span>`).join(''):
        `<span class="bar"><i style="--amount:${p[rank+1]/list[0][rank+1]*100}%"></i></span><span class="number">${rankValue(p,rank)}</span>`}
        ${icon('arrow')}</button>`;
    }).join('')}
  </section>`;
}
function journal(full=false) {
  return `<section class="journal">
    <div class="cap"><h2>${full?'事件记录':'最近事件'}</h2>${full?'<span>今天</span>':`<button data-all>全部 ${icon('arrow')}</button>`}</div>
    <div class="entries">${events.map(([time,title,note,symbol,desc],i)=>`
      <button data-event="${i}">${icon(symbol)}<time>${time}</time><span>${title}${full?`<p>${desc}</p>`:''}</span><em>${note}</em>${icon('arrow')}</button>`).join('')}
    </div></section>`;
}
function overview() {
  if (state.design==='C') return `${consoleFace()}<div class="bench">${ranking()}${trend()}</div>${journal()}`;
  if (state.design==='B') return `${trend()}${resourceStrip()}<div class="pair">${ranking()}${journal()}</div>`;
  return `${landscape()}${resourceStrip()}<div class="pair">${trend()}${ranking()}</div>${journal()}`;
}
function temperatures() {
  const devices = [['CPU 封装',56,72],['显卡核心',48,64],['系统盘 C',41,48],['数据盘 D',38,42]];
  return `<section class="thermals"><div class="cap"><h2>设备温度</h2><span>4 个测点</span></div>
    <div class="readout labels"><span>传感器</span><span>0 – 100 °C</span><span>当前</span><span>今日最高</span></div>
    ${devices.map(([label,now,max])=>`<div class="readout"><b>${label}</b><span class="bar" style="--highest:${max}%"><i style="--amount:${now}%"></i></span><strong>${now} °C</strong><span>${max} °C</span></div>`).join('')}</section>`;
}
function usage() {
  const p = state.platform;
  const rows = [
    [['5 小时',72,'2 小时 18 分'],['7 天',46,'3 天 6 小时']],
    [['月度',60,'18 天'],['7 天',42,'2 天 5 小时'],['5 小时',31,'1 小时 42 分']],
    [['5 小时',55,'2 小时 8 分'],['7 天',38,'2 天']],
    []
  ][p];
  return `<section class="usage"><div class="cap"><h2>AI 账本</h2>${choice('platform',platforms,p,'平台')}</div>
    <div class="tokens"><span>今日用量</span><strong>${['862,140','310,670','91,280','62,370'][p]}<small> Tokens</small></strong></div>
    ${rows.length?`<div class="readout labels"><span>用量周期</span><span>剩余额度</span><span>剩余比例</span><span>距重置</span></div>
      ${rows.map(([title,n,time])=>`<div class="readout"><b>${title}</b><span class="bar"><i style="--amount:${n}%"></i></span><strong>${n}%</strong><span>${time}</span></div>`).join('')}`:'<p>暂无套餐额度读数。</p>'}</section>`;
}
function showDetail(title,body) {
  dialog.innerHTML=`<div class="cap"><h2 id="detail-title">${title}</h2><button data-close autofocus aria-label="关闭详情">${icon('close')}</button></div>${body}`;
  dialog.showModal();
  enter(dialog,'translateX(32px)');
}
function openDetail(button) {
  const data = button.dataset;
  if ('proc' in data) {
    const p=procs[+data.proc];
    showDetail(p[0],`<p>${p[5]} 个进程合计</p>${ranks.map((r,i)=>`<div class="fact">${i===1?'近一小时提交增长':r}<b>${rankValue(p,i)}</b></div>`).join('')}`);
  } else if ('event' in data) {
    const [time,title,note,,desc]=events[+data.event];
    showDetail(title,`<p>${time}　${note}</p><p>${desc}</p>${+data.event===0?'<button class="jump" data-jump>回看提交内存曲线</button>':''}`);
  } else if ('peak' in data) {
    const values=samples(state.metric,state.range), max=Math.max(...values);
    if (!state.metric && !state.range) return openDetail({dataset:{event:0}});
    showDetail(metrics[state.metric][0],`<p>${sampleTime(values.indexOf(max))}　峰值 ${max}${metrics[state.metric][2]}</p><p>${metrics[state.metric][4]}</p>`);
  } else if ('status' in data) {
    showDetail('提交内存',`<p>${metrics[0][4]}</p><p>${metrics[1][4]}</p><button class="jump" data-jump>查看一小时趋势</button>`);
  }
}
function enter(target,from) {
  if (!movement() || document.hidden) return;
  target.animate([{opacity:.45,transform:from},{opacity:1,transform:'none'}],{duration:240,easing:'cubic-bezier(.2,.75,.22,1)'});
}
function render(focus,animate=true) {
  document.body.className=(state.design==='D'?'D A':state.design)+(movement()?'':' still')+(state.scene?'':' plain');
  document.body.classList.toggle('night',state.design==='D' && state.night);
  document.title=`烛龙 · ${designs[state.design]} · ${pages[state.page]}`;
  const view = {overview,temperature:temperatures,usage,events:()=>journal(true)}[state.page];
  const backdrop=state.page!=='overview' && state.design==='B'?sky():'';
  app.innerHTML=heading()+`<main class="${state.page==='overview'?'overview':'secondary'}">${backdrop}${view()}</main>`;
  bindPlot();
  if (animate) enter(app.querySelector('main'),state.design==='B'?'translateX(-9px)':'translateY(6px)');
  if (focus) app.querySelector(focus)?.focus({preventScroll:true});
}
function replaceSection(selector,content,focus) {
  const previous = new Map();
  if (selector==='.ranking' && movement()) {
    app.querySelectorAll('[data-proc]').forEach(row=>previous.set(row.dataset.proc,row.getBoundingClientRect().top));
  }
  app.querySelector(selector).outerHTML=content;
  const target=app.querySelector(selector);
  const active = [...target.querySelectorAll(focus)].find(b=>b.offsetWidth);
  active?.focus({preventScroll:true});
  if (selector==='.trend') {
    bindPlot();
    const plot=target.querySelector('.plot');
    if (movement()) plot.animate([{opacity:.3,clipPath:'inset(0 85% -40px -40px)'},{opacity:1,clipPath:'inset(-45px -45px -40px -40px)'}],{duration:320,easing:'ease-out'});
  } else if (previous.size) {
    target.querySelectorAll('[data-proc]').forEach(row=>{
      const offset=previous.get(row.dataset.proc)-row.getBoundingClientRect().top;
      if (offset!==0) enter(row,`translateY(${Number.isFinite(offset)?offset:10}px)`);
    });
  } else enter(target,'translateX(6px)');
}
function switchDesign() {
  state.design=designFromHash();
  render(`[data-design="${state.design}"]`);
  window.scrollTo(0,0);
}
window.addEventListener('hashchange',switchDesign);
reduce.addEventListener('change',()=>render(null,false));
document.addEventListener('keydown',e=>{
  if (!dialog.open && !e.ctrlKey && !e.altKey && !e.metaKey && ['1','2','3','4'].includes(e.key)) location.hash=Object.keys(designs)[+e.key-1];
});
document.addEventListener('click',e=>{
  if (e.target===dialog) {
    if (e.clientX<dialog.getBoundingClientRect().left) dialog.close();
    return;
  }
  const button=e.target.closest('button');
  if (!button) return;
  const d=button.dataset;
  if (d.design) { location.hash=d.design; return; }
  if ('tone' in d) {
    state.night=!state.night;
    document.body.classList.toggle('night',state.night);
    button.setAttribute('aria-pressed',state.night);
    return;
  }
  if ('wide' in d) {
    state.wide=!state.wide;
    replaceSection('.trend',trend(),'[data-wide]');
    app.querySelector('.trend').scrollIntoView({block:'nearest'});
    return;
  }
  if ('close' in d) {dialog.close();return;}
  if ('scene' in d || 'motion' in d) {
    const k='scene' in d?'scene':'motion';
    state[k]=!state[k];
    document.body.classList.toggle(k==='scene'?'plain':'still',!state[k]);
    button.setAttribute('aria-pressed',state[k]);
    if (k==='motion') {
      button.title=movement()?'关闭动效':'开启动效';
      if (!movement()) document.getAnimations().forEach(a=>a.cancel());
    }
    return;
  }
  if ('jump' in d) {
    dialog.close();
    Object.assign(state,{page:'overview',metric:0,range:0});
    render('.peak');
    app.querySelector('.peak').scrollIntoView({block:'center'});
    return;
  }
  if (d.page || 'all' in d) {
    state.page=d.page||'events';
    render(`[data-page="${state.page}"]`);
    window.scrollTo(0,0);
    return;
  }
  for (const k of ['rank','metric','range','platform']) {
    if (!(k in d)) continue;
    if (state[k]===+d[k]) return;
    state[k]=+d[k];
    const focus=`[data-${k}="${state[k]}"]`;
    if (k==='rank') replaceSection('.ranking',ranking(),focus);
    if (k==='platform') replaceSection('.usage',usage(),focus);
    if (k==='metric') {
      app.querySelectorAll('[data-metric]').forEach(b=>b.setAttribute('aria-pressed',b===button));
      if (matchMedia('(max-width: 760px)').matches) app.querySelector('.trend').scrollIntoView({block:'center'});
    }
    if (k==='metric'||k==='range') replaceSection('.trend',trend(),focus);
    return;
  }
  openDetail(button);
});
render();
