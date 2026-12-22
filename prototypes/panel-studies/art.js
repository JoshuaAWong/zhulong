'use strict';

// 图形只在换页或用户改变选择时生成。星图和仪表刻度合并为静态路径。
const glyphs = {
  overview: 'M3 13h4l3-9 4 16 3-10 2 3h2',
  temperature: 'M9 13V5a3 3 0 1 1 6 0v8a5 5 0 1 1-6 0M12 9v8m6-12h3m-3 4h2',
  usage: 'M12 6Q8 3 2 5v14q6-2 10 1 4-3 10-1V5q-6-2-10 1v14',
  events: 'M3 11a9 9 0 1 1 2 7m-2-7V5m0 6h5m4-4v6l3 2',
  arrow: 'm9 6 6 6-6 6',
  down: 'm6 9 6 6 6-6',
  close: 'm6 6 12 12M6 18 18 6',
  motion: 'M3 7h6a2 2 0 1 0-2-2M2 12h16a3 3 0 1 0-3-3M5 17h8a2 2 0 1 1-2 2',
  scene: 'm2 18 7-11 5 8 3-5 5 8ZM18 5a1.5 1.5 0 1 0 0 .1Z',
  info: 'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M12 11v5m0-9v.5',
  alert: 'M10 5q2-4 4 0l8 14H2ZM12 10v3m0 3v.1',
  check: 'm5 12 5 5L20 7',
  flag: 'M5 21V4q4-2 7 0t7 0v10q-3 2-7 0t-7 0',
  sort: 'M12 5v14m-5-5 5 5 5-5',
  clock: 'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0m-9-5v5l4 2',
  moon: 'M19 16A9 9 0 0 1 8 4a9 9 0 1 0 11 12Z'
};
function icon(name) {
  return `<svg class="icon" viewBox="0 0 24 24" aria-hidden="true"><path d="${glyphs[name]}"/></svg>`;
}
function appIcon(i) {
  const marks = [
    '<circle cx="12" cy="12" r="11" fill="#ebb63c"/><path d="M2 7A11 11 0 0 1 22 8H12l-4 7Z" fill="#df5849"/><path d="M2 7A11 11 0 0 0 11 23L17 12l-8 1Z" fill="#31a47b"/><circle cx="12" cy="12" r="5" fill="#387ad2" stroke="white" stroke-width="1.5"/>',
    '<path fill="#1777bd" d="M1 6l3-2 13 10V1l6 3v16l-6 3z"/><path fill="#31ace7" d="M1 18l3 2 13-10v13l6-3V4l-6-3z"/>',
    '<path fill="#298bd8" d="M1 3l10-1v9H1zm12-1 10-1v10H13zM1 13h10v9L1 21zm12 0h10v10l-10-1z"/>',
    '<rect x="1" y="3" width="22" height="18" rx="4" fill="#3c4654"/><path d="m5 8 4 4-4 4m6 0h7" stroke="white" stroke-width="1.8" fill="none"/>',
    '<path d="M1 5h9l3 3h10v12H1Z" fill="#da9130"/><path d="M1 10h22v11H1Z" fill="#f2c652"/>',
    '<circle cx="12" cy="12" r="11" fill="#7765ca"/><path fill="#fff" d="M6 8l3-2 3 6 3-6 3 2-6 10z"/>'
  ];
  return `<svg class="app-glyph" viewBox="0 0 24 24" aria-hidden="true">${marks[i]}</svg>`;
}
const repeat = (n, paint) => Array.from({length:n}, (_,i)=>paint(i)).join('');
function polar(x, y, r, a) {
  const angle = Math.PI * a / 180;
  return `${(x+Math.sin(angle)*r).toFixed(2)} ${(y-Math.cos(angle)*r).toFixed(2)}`;
}
function ticks(x, y, r, start, span, count, length) {
  return repeat(count+1, i=>{
    const angle = start + span * i / count;
    return `M${polar(x,y,r,angle)}L${polar(x,y,r-length,angle)}`;
  });
}

function waterMirror() {
  return `<svg class="mirror" viewBox="0 0 200 200" aria-hidden="true">
    <defs>
      <linearGradient id="jade" x2=".74" y2="1"><stop stop-color="#1c564f"/><stop offset=".6" stop-color="#163c3e"/><stop offset="1" stop-color="#39736a"/></linearGradient>
      <radialGradient id="milk"><stop stop-color="#fffffb"/><stop offset=".88" stop-color="#f8f9f3"/><stop offset="1" stop-color="#dde3d7"/></radialGradient>
    </defs>
    <g fill="none" stroke="#947846"><circle cx="100" cy="100" r="96" opacity=".55"/><circle cx="100" cy="100" r="76" opacity=".55"/>
      <path d="${ticks(100,100,91,0,360,120,3)}" opacity=".58"/><path d="${ticks(100,100,91,0,360,24,8)}"/>
      <circle cx="100" cy="100" r="80" stroke="#1a5c54" stroke-width="3.6" pathLength="100" stroke-dasharray="55 45" transform="rotate(-90 100 100)"/>
    </g>
    <circle cx="${polar(100,100,80,198).split(' ')[0]}" cy="${polar(100,100,80,198).split(' ')[1]}" r="4.6" fill="#a95038" stroke="#fff" stroke-width="1.6"/>
    <g class="fish">
      <circle cx="100" cy="100" r="72" fill="url(#milk)"/>
      <path d="M100 28a72 72 0 1 0 0 144a32.4 32.4 0 0 1 0-64.8a39.6 39.6 0 0 0 0-79.2" fill="url(#jade)"/>
      <circle cx="100" cy="67.6" r="10" fill="#fafaf1"/><circle cx="100" cy="139.6" r="10" fill="#214945"/>
    </g>
  </svg>`;
}

// 模拟浑仪和星宿，中心向右偏移，给曲线与读数留白。
function sky() {
  let seed = 724;
  const random = () => (seed = seed * 16807 % 2147483647) / 2147483647;
  const stars = repeat(3,k=>`<path opacity="${.36+k*.22}" fill="#f6ddae" d="${repeat(106-k*34,()=>{
    const x = Math.round(random()*1200), y = Math.round(random()*400), r = .55+k*.36;
    return `M${x} ${y}l${r} ${r} -${r} ${r} -${r} -${r}Z`;
  })}"/>`);
  const points = [[307,147],[356,104],[424,115],[458,148],[515,164],[577,141],[636,149],[992,99],[1063,114],[1096,65],[1150,84]];
  return `<svg class="sky" viewBox="0 0 1200 420" preserveAspectRatio="xMidYMid slice" aria-hidden="true">
    <defs>
      <radialGradient id="moonBody" cx=".29" cy=".23" r=".89"><stop stop-color="#fff8de"/><stop offset=".5" stop-color="#efc888"/><stop offset="1" stop-color="#bd8755"/></radialGradient>
      <radialGradient id="ray"><stop stop-color="#edc995" stop-opacity=".24"/><stop offset="1" stop-color="#efbd7d" stop-opacity="0"/></radialGradient>
    </defs>
    ${stars}
    <g stroke="#f2cf94" fill="none">
      <g opacity=".31"><circle cx="818" cy="140" r="111"/><circle cx="818" cy="140" r="118"/><circle cx="818" cy="140" r="176"/><circle cx="818" cy="140" r="180"/>
        <circle cx="818" cy="140" r="286"/><path d="${ticks(818,140,172,0,360,180,6)}"/>
        <path d="${ticks(818,140,172,0,360,36,17)}"/>
        <ellipse transform="rotate(-16 818 140)" cx="818" cy="140" rx="389" ry="96"/>
        <ellipse transform="rotate(22 818 140)" cx="818" cy="140" rx="322" ry="76"/>
        <path d="M818 0V308M596 140H1040" stroke-dasharray="2 6"/>
      </g>
      <path opacity=".56" d="M307 147 356 104 424 115 458 148 515 164 577 141 636 149 604 191 515 164M992 99 1063 114 1096 65 1150 84"/>
      ${points.map(([x,y],i)=>`<circle cx="${x}" cy="${y}" r="${i%3?2:3.1}" fill="#fae6b7"/>`).join('')}
      <g class="astrolabe"><circle cx="818" cy="140" r="78" stroke-dasharray="1 6" stroke-width="4" opacity=".8"/>
        <circle cx="818" cy="140" r="68" opacity=".45"/><circle cx="896" cy="140" r="4" fill="#ffdfa3"/>
        <path d="M818 51l4 11-4 10-4-10Z" fill="#ffdda6"/>
      </g>
    </g>
    <circle cx="818" cy="140" r="142" fill="url(#ray)"/>
    <circle cx="818" cy="140" r="53" fill="url(#moonBody)"/>
    <path d="M818 87a53 53 0 1 0 0 106a32 53 0 1 1 0-106" fill="#263955"/>
    <path d="M746 158h116q14 0 14-9t-8-9q-8 0-8 6t6 5m-46 14h103m-24-7h73m-180-49h-116m92-7h-64" stroke="#ebce97" fill="none" opacity=".72"/>
  </svg>`;
}
function meter() {
  const scale = (start, span, n, size) => ticks(170,185,144,start,span,n,size);
  return `<svg viewBox="0 0 340 198" class="meter" aria-hidden="true">
    <defs><linearGradient id="steel" x2=".3" y2="1"><stop stop-color="white"/><stop offset="1" stop-color="#aaaeb1"/></linearGradient></defs>
    <g fill="none" stroke="currentColor">
      <path stroke-width="1" d="${scale(-62,124,50,7)}"/>
      <path stroke-width="2.5" d="${scale(-62,124,10,14)}"/>
      <path stroke-width="3" stroke="#de5027" d="${scale(37.2,24.8,10,10)}"/>
      <path d="M41 116A146 146 0 0 1 299 116" opacity=".6"/>
      <path d="M262 64 A152 152 0 0 1 304 114" stroke="#de5027" stroke-width="4"/>
    </g>
    ${repeat(6,i=>{
      const [x,y] = polar(170,185,163,-62+i*24.8).split(' ');
      return `<text x="${x}" y="${+y+5}" font-size="15" text-anchor="middle" fill="currentColor">${i*20}</text>`;
    })}
    <text x="170" y="106" text-anchor="middle" font-size="13" fill="#5d6261">提 交 内 存　%</text>
    <g class="pointer"><path fill="#dd4a1d" d="M167 190 169.3 33h1.4L173 190Z"/></g>
    <circle cx="170" cy="185" r="12" fill="url(#steel)" stroke="#959996"/><circle cx="170" cy="185" r="6" fill="#363c3c"/>
  </svg>`;
}
