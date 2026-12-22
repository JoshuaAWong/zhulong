'use strict';

const metrics = [
  ['提交内存',55,'%','26.4 / 48.0 GB','已提交 26.4 GB，距离系统上限还有 21.6 GB。'],
  ['物理内存',60,'%','19.2 / 32.0 GB','物理内存已用 19.2 GB，可用 12.8 GB。'],
  ['处理器',14,'%','最高单核 32%','整机 CPU 占用 14%，单个逻辑核心最高 32%。'],
  ['显卡',6,'%','显存 2.1 GB','图形处理器温度 48 °C，显存已用 2.1 GB。'],
  ['磁盘读写',18.3,'MB/s','读 12.1  /  写 6.2','读取 12.1 MB/s，写入 6.2 MB/s。'],
  ['网络下载',1.8,'MB/s','上传 0.4 MB/s','当前上传速率为 0.4 MB/s，往返延迟 24 ms。']
];
const periods = ['1 小时','24 小时','7 天','30 天'];
const minutes = [60,1440,10080,43200];
const count = 120;
const scales = [[30,90],[30,90],[0,60],[0,40],[0,50],[0,6]];
function sampleTime(i) {
  const n = 14*60+32-Math.round((1-i/count)*minutes[state.range]);
  const day = Math.floor(n/1440), hm = n-day*1440;
  const padded = x=>String(x).padStart(2,'0');
  const clock = `${padded(Math.floor(hm/60))}:${padded(hm%60)}`;
  if (state.range<2) return (day<0?'昨 ':'')+clock;
  return day ? `${-day} 天前` : '今天';
}
// 演示曲线仅用于比较布局，最后一个点与总览读数一致。
function samples(m, range) {
  const [base, amplitude, spike] = [[49,4,76],[55,4,68],[18,7,52],[9,4,32],[14,7,41],[1.5,.8,5.6]][m];
  const peak = [60,87,38,72][range];
  return Array.from({length:count+1},(_,i)=>{
    if (i===count) return metrics[m][1];
    const t = i+m*21+range*18;
    const wave = Math.sin(t*.17)+.46*Math.sin(t*.59)+.25*Math.sin(t*1.52)+.19*Math.cos(t*3.8);
    const steady = base + amplitude*wave + (m<2 && i>peak ? 5 : 0);
    const bump = Math.exp(-Math.pow((i-peak)/(m<2?3:2),2));
    if (m===0 && range===0 && i===64) return 58;
    return +Math.max(0,steady*(1-bump)+spike*bump).toFixed(m===5?1:0);
  });
}
function spark(m) {
  const a = samples(m,0).slice(-48);
  const lo = Math.min(...a), high = Math.max(...a);
  const line = a.map((v,i)=>`${i*2},${(26-22*(v-lo)/(high-lo)).toFixed(1)}`).join(' ');
  return `<svg class="spark" viewBox="0 0 94 32" aria-hidden="true"><polygon points="0,32 ${line} 94,32" fill="currentColor" opacity=".09"/><polyline points="${line}" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linejoin="round"/></svg>`;
}
function resourceStrip() {
  return `<div class="resources" aria-label="选择趋势指标">${metrics.map(([title,value,unit],m)=>`
    <button data-metric="${m}" aria-pressed="${m===state.metric}">
      <span>${title}</span><b>${value}<small>${unit}</small></b>${spark(m)}
    </button>`).join('')}</div>`;
}
function trend() {
  const {metric:m, range, design} = state;
  const [title,value,unit,note] = metrics[m];
  const values = samples(m,range);
  const max = Math.max(...values), peak = values.indexOf(max);
  const [low,high] = scales[m];
  const y = v=>100-(v-low)*100/(high-low);
  const line = values.map((v,i)=>`${i*8},${(2*y(v)).toFixed(1)}`).join(' ');
  const large = design==='B';
  const expandLabel = state.wide?'收起趋势图':'展开趋势图';
  const mean = +(values.reduce((sum,x)=>sum+x,0)/values.length).toFixed(1);
  return `<section class="trend" aria-label="资源趋势">
    ${large?sky():''}
    <div class="cap"><h2>${title}${large?'':'趋势'}</h2>
      ${choice('range',periods,range,'时间范围')}
      ${design==='D'?`<button data-wide aria-expanded="${state.wide}" title="${expandLabel}" aria-label="${expandLabel}">
        <svg class="icon" viewBox="0 0 24 24" aria-hidden="true"><path d="${state.wide?'M3 9h6V3m6 0v6h6M3 15h6v6m6 0v-6h6':'M3 9V3h6m6 0h6v6M3 15v6h6m6 0h6v-6'}"/></svg>
      </button>`:''}
    </div>
    <div class="chart-info">${large||(design==='D'&&state.wide)?`<strong>${value}<small>${unit}</small></strong><span>${note}</span>`:
      `<span>平均 <b>${mean}${unit}</b></span><span>最低 <b>${Math.min(...values)}${unit}</b></span><span>峰值 <b>${max}${unit}</b></span>`}</div>
    <div class="plot" style="--peak:${peak/count*100}%;--top:${y(max)}%">
      ${[0,1,2,3].map(i=>`<div class="guide" style="top:${i*100/3}%"><span>${+(high-(high-low)*i/3).toFixed(1)}</span></div>`).join('')}
      <svg class="trace" viewBox="0 0 960 200" preserveAspectRatio="none" aria-hidden="true">
        <defs><linearGradient id="fill" x2="0" y2="1"><stop stop-color="currentColor" stop-opacity=".32"/><stop offset="1" stop-color="currentColor" stop-opacity=".015"/></linearGradient></defs>
        <polygon points="0,200 ${line} 960,200" fill="url(#fill)"/>
        <polyline points="${line}" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linejoin="round" vector-effect="non-scaling-stroke"/>
      </svg>
      <div class="axis">${[0,30,60,90,120].map(i=>`<span>${sampleTime(i)}</span>`).join('')}</div>
      <span class="tip-end" style="top:${y(value)}%"></span>
      <button class="peak" data-peak aria-label="查看峰值详情"><span>${sampleTime(peak)}　${max}${unit}</span></button>
      <div class="track" role="slider" aria-label="${title}历史读数" aria-valuemin="0" aria-valuemax="${count}" aria-valuenow="${count}" aria-valuetext="14:32 ${value}${unit}" tabindex="0">
        <div class="hair" hidden><output></output></div>
      </div>
    </div>
  </section>`;
}
function bindPlot() {
  const track = document.querySelector('.track');
  if (!track) return;
  const hair = track.firstElementChild;
  const values = samples(state.metric,state.range);
  function locate(n) {
    const i = Math.max(0,Math.min(count,n)), x = 100*i/count;
    const text = `${sampleTime(i)}　${values[i]}${metrics[state.metric][2]}`;
    track.setAttribute('aria-valuenow',i);
    track.setAttribute('aria-valuetext',text);
    hair.hidden=false;
    hair.style.left=x+'%';
    const [low,high] = scales[state.metric];
    hair.style.setProperty('--point',100-(values[i]-low)*100/(high-low)+'%');
    hair.firstElementChild.textContent=text;
    hair.firstElementChild.style.transform=`translateX(-${x}%)`;
  }
  track.onpointermove = e=>locate(Math.round(e.offsetX/track.clientWidth*count));
  track.onpointerdown = track.onpointermove;
  track.onpointerleave = track.onblur = ()=>hair.hidden=true;
  track.onkeydown = e=>{
    if (['ArrowLeft','ArrowRight','Home','End'].includes(e.key)) {
      e.preventDefault();
      const current = +track.getAttribute('aria-valuenow');
      locate(({ArrowLeft:current-1,ArrowRight:current+1,Home:0,End:count})[e.key]);
    }
  };
}
