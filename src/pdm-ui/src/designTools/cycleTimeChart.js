/* Cycle-time timeline and paginated A4 report, without network dependencies. */
import { savedSyncGroups } from './cycleTimeEngine.js';
import { cycleTimeReportName } from './calculatorPdfTitle';
import printLogo from '../assets/upton-nav-lockup.svg?inline';

export const cycleTimeReportTitle = `${cycleTimeReportName}报告`;

const ns = 'http://www.w3.org/2000/svg';
const colors = ['#10b981', '#2672d8', '#995128', '#715487', '#436f3a', '#94681c', '#4d6083', '#954b59'];
const cycleColor = n => colors[(Math.max(1, Number(n)||1)-1) % colors.length];
const axisHeight = 30;
const rowHeight = 40;
const outputRadius = 7;
let drawId = 0;
const mounted = new WeakMap();
const numberFormat = new Intl.NumberFormat('zh-CN', {maximumFractionDigits: 6, useGrouping: false});
const number = value => Number.isFinite(value) ? numberFormat.format(value) : '—';
const seconds = value => Number.isFinite(value) ? number(value) + ' s' : '—';
export function cyclePieceRange({firstPiece,pieceCount}) {
  return pieceCount===1?String(firstPiece):firstPiece+'–'+(firstPiece+pieceCount-1);
}
export const cycleReference = (cycle,batched) => (batched?'C':'P')+cycle;
const el = (tag, cls, value) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (value != null) node.textContent = value;
  return node;
};
function svg(tag, attrs, value) {
  const node = document.createElementNS(ns, tag);
  for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, v);
  if (value != null) node.textContent = value;
  return node;
}
const kinds = {
  work: '加工 / Work',
  hold: '占机等待 / Hold',
  buffer: '缓冲等待 / Buffer'
};
function equipment(step) {
  const list=Array.isArray(step?.resources)?step.resources.filter(Boolean):[];
  return list.length ? [...new Set(list)] : step?.resource?[step.resource]:[];
}
const stationName = n => '工位 ' + n + ' / Station ' + n;
function moduleScope(resource) {
  const match = /^(工位 (\d+) \/ Station \2|公用 \/ Shared) · (.*)$/s.exec(resource);
  const sortLast=Number.MAX_SAFE_INTEGER;
  if (!match) return {label:resource, scope:'', groupOrder:sortLast};
  return {label:match[3], scope:match[1], groupOrder:match[2] ? Number(match[2]) : sortLast};
}
const activityKey=e=>JSON.stringify([e.cycle,e.stepId,e.kind||'work',e.start,e.end]);
// A buffer with overlapping entries can share one display lane.
function bufferSegments(events) {
  const points=[];
  for(const event of events) points.push([event.start,1,event],[event.end,0,event]);
  points.sort((a,b)=>a[0]-b[0]||a[1]-b[1]);
  const active=new Set(), out=[];
  for(let i=0;i<points.length;) {
    const start=points[i][0];
    while(i<points.length&&points[i][0]===start) {
      const [,enter,c]=points[i++];
      if(enter) active.add(c); else active.delete(c);
    }
    if(active.size&&i<points.length) {
      const sample=[];
      for(const c of active){sample.push(c);if(sample.length===3)break;}
      out.push({...sample[0],start,end:points[i][0],sample,count:active.size});
    }
  }
  return out;
}
const orderMode = view => view === 'step' ? 'step' : 'module';
function orderedRows(groups, outputs) {
  return groups.flatMap((group,index) => {
    group.rows[0].groupIndex=index;
    return group.rows;
  }).concat(outputs);
}
function build(config, result, view, selectedCycle, expanded=new Set(), rowOrder=config.ganttRowOrder) {
  const parallel = Number(config.stations) > 1;
  const batched = Number(config.feedQuantity) > 1;
  const steps = new Map(config.steps.map(step => [String(step.id), step]));
  const visibleCycles = selectedCycle ? result.cycles.filter(cycle => cycle.cycle === selectedCycle) : result.cycles;
  const pieceRanges = batched ? new Map(visibleCycles.map(cycle => [cycle.cycle,cyclePieceRange(cycle)])) : null;
  const stations = parallel ? new Map(visibleCycles.map(cycle => [cycle.cycle,cycle.station])) : null;
  const groups = new Map();
  function group(stepId, name, resource, station) {
    const byStep = view==='step';
    const key = byStep ? JSON.stringify([stepId,station]) : resource;
    if (!groups.has(key)) {
      const info = byStep
        ? {label:name, scope:station ? stationName(station) : '', groupOrder:station || 0}
        : parallel ? moduleScope(resource) : {label:resource, scope:'', groupOrder:0};
      groups.set(key, {...info, key, stepId, events:[]});
    }
    return groups.get(key);
  }
  const activities=new Map();
  let end = 0;
  for (const source of result.events) {
    if ((selectedCycle && source.cycle !== selectedCycle) || !Number.isFinite(source.start) || !Number.isFinite(source.end)) continue;
    const step = steps.get(String(source.stepId));
    const kind = source.kind || 'work';
    const name = source.name || step?.name || String(source.stepId);
    const resource = source.resource || equipment(step)[0] || name;
    const station = source.station ?? stations?.get(source.cycle);
    const activity=view==='step'&&kind!=='buffer'?activityKey(source):null;
    const existing=activity&&activities.get(activity);
    if(existing) {
      existing.devices.push(resource);
    } else {
      const event={...source,name,resource,kind,station,devices:[resource],color:cycleColor(source.cycle),pieceRange:pieceRanges?.get(source.cycle)};
      group(source.stepId,name,resource,station).events.push(event);
      if(activity) activities.set(activity,event);
    }
    end = Math.max(end, source.end);
  }
  // Group ordering stays stable even when the event engine interleaves cycles.
  const configuredOrder = new Map();
  const remember = key => { if (!configuredOrder.has(key)) configuredOrder.set(key,configuredOrder.size); };
  for (const s of config.steps) {
    if(view==='step') remember(s.id);
    else {
      const devices=equipment(s);
      for(const r of devices.length?devices:[s.name,s.name+' ['+s.id+']']) remember(r);
      if(s.handoff==='buffer') remember(s.buffer || s.name+' · 缓存');
    }
  }
  const rank = item => configuredOrder.get(view==='step' ? item.stepId : item.label) ?? configuredOrder.size;
  const customOrder=new Map((rowOrder?.[orderMode(view)] || []).map((key,index) => [key,index]));
  const ordered = [...groups.values()].sort((a,b) =>
    (customOrder.get(a.key) ?? customOrder.size)-(customOrder.get(b.key) ?? customOrder.size)
    || a.groupOrder-b.groupOrder || rank(a)-rank(b));
  const rowGroups=[];
  function appendLanes(rows,label,events,toggle='',isChild=false,scope='') {
    const lanes=[], heap=[];
    for (const event of events) {
      let lane=heap[0];
      if (!lane || lane.end > event.start) {
        lane={end:event.end,events:[event]};lanes.push(lane);
        let i=heap.length;
        while(i>0) {
          const parent=Math.floor((i-1)/2);
          if(heap[parent].end<=lane.end) break;
          heap[i]=heap[parent];i=parent;
        }
        heap[i]=lane;continue;
      }
      lane.events.push(event);
      lane.end = event.end;
      let i=0;
      while(2*i+1<heap.length) {
        let child=2*i+1;
        if(child+1<heap.length&&heap[child+1].end<heap[child].end) child++;
        if(heap[child].end>=lane.end) break;
        heap[i]=heap[child];i=child;
      }
      heap[i]=lane;
    }
    if(lanes.length>4&&events.some(e=>e.kind==='buffer')) {
      const buffer=events.filter(e=>e.kind==='buffer'),other=events.filter(e=>e.kind!=='buffer');
      if(other.length) appendLanes(rows,label,other,toggle,isChild,scope);
      rows.push({label:(other.length?'缓冲 / Buffer · ':'')+label,scope,events:bufferSegments(buffer),isChild:!!other.length});
      return;
    }
    lanes.forEach((lane,i)=>rows.push({label:label+(lanes.length>1?' · '+(i+1):''),scope,events:lane.events,toggle:i===0?toggle:'',open:expanded.has(toggle),isChild}));
  }
  for (const group of ordered) {
    group.events.sort((a,b) => a.start - b.start || a.end - b.end || a.cycle - b.cycle);
    const children=new Map();
    if(view==='resource') for(const e of group.events) {
      if(!children.has(e.stepId)) children.set(e.stepId,[]);
      children.get(e.stepId).push(e);
    }
    const toggle=children.size>1?group.key:'';
    const rows=[];
    appendLanes(rows,group.label,group.events,toggle,false,group.scope);
    if(toggle&&expanded.has(toggle)) for(const events of children.values()) appendLanes(rows,events[0].name,events,'',true,group.scope);
    rowGroups.push({key:group.key,rows});
  }
  const outputs = visibleCycles.filter(o => Number.isFinite(o.time)).map(o => ({
    cycle:o.cycle,station:o.station,start:o.time,end:o.time,kind:'output',name:'成品出线 / Output',
    pieceRange:pieceRanges?.get(o.cycle)
  }));
  const outputRows=[];
  if (outputs.length) {
    const byStation=new Map();
    for(const output of outputs) {
      const station=parallel ? output.station : undefined;
      if(!byStation.has(station)) byStation.set(station,[]);
      byStation.get(station).push(output);
    }
    for(const [station,events] of [...byStation.entries()].sort(([a],[b])=>(a||0)-(b||0))) {
      outputRows.push({label:'成品出线 / Output', scope:station?stationName(station):'', events});
    }
    end = Math.max(end, outputs[outputs.length-1].end);
  }
  return {rows:orderedRows(rowGroups,outputRows),groups:rowGroups,outputRows,end:Math.max(0,end),batched};
}
function legend(cycleCount,selectedCycle,batched,visibleKinds) {
  const line = el('div','ct-legend');
  const cycles = selectedCycle ? [selectedCycle] : Array.from({length:Math.min(4,cycleCount)},(_,i)=>i+1);
  for (const cycle of cycles) {
    const item = el('span'), swatch = el('i','ct-key');
    swatch.style.backgroundColor = cycleColor(cycle);
    item.append(swatch,document.createTextNode('第 '+cycle+(batched?' 循环 / ':' 件 / ')+cycleReference(cycle,batched)));
    line.appendChild(item);
  }
  for (const [key,label] of [['hold',kinds.hold],['buffer',kinds.buffer],['out','出料 / Output']]) {
    if(!visibleKinds.has(key)) continue;
    const item = el('span');
    item.append(el('i','ct-key ct-key-' + key),document.createTextNode(label));
    line.appendChild(item);
  }
  return line;
}
function interval(raw) {
  const pow = 10 ** Math.floor(Math.log10(Math.max(raw, 1e-9)));
  return ([1,2,5,10].find(n => n * pow >= raw) || 10) * pow;
}
function shorten(str,max) {
  let width = 0;
  const chars = [];
  for (const c of String(str)) {
    width += c.codePointAt(0)>255 ? 12 : 7;
    if (width > max - 8) return chars.join('') + '…';
    chars.push(c);
  }
  return chars.join('');
}
function detail(e,batched) {
  const identify = item => cycleReference(item.cycle,batched)
    +(item.pieceRange?' · 第 '+item.pieceRange+' 件':'')+(item.station?' · '+stationName(item.station):'');
  const operation = batched || e.station ? identify(e) : '#'+e.cycle;
  if (e.kind === 'output') return '出料 / Output  ' + operation + '\n' + seconds(e.start);
  if(e.kind==='buffer'&&e.sample) return kinds.buffer+' · '+e.resource+'\n'+seconds(e.start)+' → '+seconds(e.end)+'\n'+e.count+(batched?' 个循环 / cycles　':' 件 / pcs　')+e.sample.map(c=>identify(c)+' '+c.name).join(', ')+(e.count>e.sample.length?' …':'');
  return operation + ' · ' + e.name + '\n' + (kinds[e.kind] || kinds.work) + ' · ' + (e.devices?.join(' + ')||e.resource) + '\n' + seconds(e.start) + ' → ' + seconds(e.end) + '  (' + seconds(e.end-e.start) + ')';
}
function firstVisible(events, start) {
  let lo = 0, hi = events.length;
  while (lo < hi) {
    const mid = lo + Math.floor((hi-lo)/2);
    if (events[mid].end < start) lo=mid+1; else hi=mid;
  }
  return lo;
}
// One viewport renderer supplies both the scrolling timeline and static paper slices.
function plot(model, {w,h,left,t0,t1,top=0,offset=0,printing=false,sortable=false,rowSize=rowHeight,axisSize=axisHeight}, visibleKinds) {
  const rowHeight = rowSize, axisHeight = axisSize;
  const id = 'ct' + (++drawId);
  const root = svg('svg',{xmlns:ns,viewBox:'0 0 ' + w + ' ' + h,width:w,height:h,role:printing?'img':'group','aria-label':'工序甘特图 / Process timeline'});
  const defs = svg('defs',{});
  for (const [kind,diagonal] of [['hold','M-1 1L1 -1 M0 6L6 0 M5 7L7 5'],['buffer','M-1 5L1 7 M0 0L6 6 M5 -1L7 1']]) {
    for(const [index,fg] of colors.entries()) {
      const pat = svg('pattern',{id:id+kind+index,patternUnits:'userSpaceOnUse',width:6,height:6});
      pat.append(svg('rect',{width:6,height:6,fill:'#fff'}),svg('rect',{width:6,height:6,fill:fg,opacity:0.12}),svg('path',{d:diagonal,stroke:fg,'stroke-width':1.4,opacity:0.7}));
      defs.appendChild(pat);
    }
  }
  const clip = svg('clipPath',{id:id+'plot'});
  clip.appendChild(svg('rect',{x:left+1,y:axisHeight,width:w-left-1,height:Math.max(0,h-axisHeight)}));defs.appendChild(clip);
  // Center output symbols on their time ticks, including the first and last tick.
  const outputClip = svg('clipPath',{id:id+'output'});
  outputClip.appendChild(svg('rect',{x:left-outputRadius,y:axisHeight,width:w-left+outputRadius,height:Math.max(0,h-axisHeight)}));
  defs.appendChild(outputClip);
  const tone=(variable, paper)=>printing?paper:'var(--'+variable+', '+paper+')';
  root.append(defs,svg('rect',{width:w,height:h,fill:tone('panel','#fff')}));
  const plotWidth = Math.max(1,w-left-8);
  const toX = t => left+(t-t0)/(t1-t0)*plotWidth;
  function label(text,x,y,other={}) {
    return svg('text',{x,y,fill:tone('ink','#333832'),'font-size':11,...other},text);
  }
  const grid = svg('g',{}), marks = svg('g',{'clip-path':'url(#'+id+'plot)'});
  const outputMarks = svg('g',{'clip-path':'url(#'+id+'output)'});
  const labels = svg('g',{});
  for(let i=top;i<model.rows.length;i++) {
    const y=axisHeight+(i-top)*rowHeight-offset;
    if(y>=h) break;
    const row=model.rows[i];
    if(y+rowHeight<=axisHeight) continue;
    if(i%2===1) grid.appendChild(svg('rect',{x:0,y:Math.max(axisHeight,y),width:w,height:Math.min(rowHeight,y+rowHeight-axisHeight),fill:tone('subtle','#f5f6f3')}));
    grid.appendChild(svg('line',{x1:0,x2:w,y1:y+rowHeight,y2:y+rowHeight,stroke:tone('line','#dedfd8')}));
    const disclosure=!printing&&row.toggle ? (row.open?'▾ ':'▸ ') : '';
    const indent=row.isChild?20:7;
    const rowTitle=row.scope?row.scope+' · '+row.label:row.label;
    const displayName=printing&&row.events[0]?.kind==='output'?'成品出线':row.label;
    const reorder=sortable&&row.groupIndex!==undefined&&model.groups.length>1;
    const rowLabel = label(disclosure+shorten(displayName,left-indent-10-(disclosure?12:0)-(reorder?37:0)),indent,y+(row.scope?(printing?13:16):rowHeight/2+4),{'font-size':12});
    if(disclosure) {
      rowLabel.setAttribute('role','button');rowLabel.setAttribute('tabindex','0');rowLabel.dataset.ctToggle=row.toggle;
      rowLabel.setAttribute('aria-label',rowTitle+' · '+(row.open?'收起步骤 / Collapse steps':'展开步骤 / Expand steps'));
      rowLabel.setAttribute('aria-expanded',String(row.open));
    }
    rowLabel.appendChild(svg('title',{},rowTitle));
    labels.appendChild(rowLabel);
    if(row.scope) {
      labels.appendChild(label(shorten(row.scope,left-indent-10-(reorder?37:0)),indent,y+rowHeight-9,{class:'ct-row-scope',fill:tone('muted','#51615b'),'font-size':10}));
    }
    if(reorder) for(const direction of [-1,1]) {
      const next=row.groupIndex+direction;
      if(next<0||next>=model.groups.length) continue;
      const name=(direction<0?'上移':'下移')+'「'+rowTitle+'」';
      const control=svg('g',{
        class:'ct-row-move',role:'button',tabindex:0,'aria-label':name,
        'data-ct-row-index':row.groupIndex,'data-ct-row-direction':direction,
        transform:'translate('+(left-(direction<0?40:21))+','+(y+rowHeight/2-9)+')'
      });
      control.append(svg('rect',{x:0,y:0,width:18,height:18,rx:4}),svg('path',{
        d:direction<0?'M9 13V5m-3 3 3-3 3 3':'M9 5v8m-3-3 3 3 3-3'
      }),svg('title',{},name));
      labels.appendChild(control);
    }
    const begin=firstVisible(row.events,t0);
    let previousSubpixel=-Infinity;
    for(let j=begin;j<row.events.length;j++) {
      const e=row.events[j];
      if(e.start>t1) break;
      if(e.start===t1 && e.end>e.start) continue;
      if(e.end<=t0 && e.start<e.end) continue;
      const x=Math.max(left+1,toX(e.start)), right=Math.min(w-7,toX(e.end));
      if(!printing && right-x<1 && Math.floor(x)===previousSubpixel) continue;
      previousSubpixel=right-x<1?Math.floor(x):-Infinity;
      const barWidth=Math.max(1,right-x);
      let mark;
      if(e.end===e.start) {
        const isOutput=e.kind==='output', radius=isOutput?outputRadius:4;
        const centerX=isOutput?toX(e.start):x;
        if(isOutput) visibleKinds.add('out');
        const cy=y+rowHeight/2;
        mark=svg('path',{d:'M'+centerX+' '+(cy-radius)+'l'+radius+' '+radius+' '+(-radius)+' '+radius+' '+(-radius)+' '+(-radius)+'z',fill:isOutput?'#ac482c':e.color});
      } else {
        const wait=e.kind==='hold'||e.kind==='buffer';
        if(wait) visibleKinds.add(e.kind);
        mark=svg('g',{});
        const index=(e.cycle-1)%colors.length, ink=wait?'#182926':index===0?'#102f25':'#fff';
        const fill=wait?'url(#'+id+e.kind+index+')':e.color;
        mark.appendChild(svg('rect',{x,y:y+7,width:barWidth,height:rowHeight-14,rx:2,fill}));
        if(barWidth>=22) {
          const range=number(e.start)+'–'+number(e.end)+(printing?'':' s'), p=cycleReference(e.cycle,model.batched);
          const str=e.count>1 ? '×'+e.count :
            barWidth>=(p.length+range.length+2)*7+10 ? p+'  '+range : barWidth>=range.length*7+10 ? range : p;
          const text=label(shorten(str,barWidth-4),x+barWidth/2,y+rowHeight/2+4,{fill:ink,'font-size':11,'font-weight':600,'text-anchor':'middle'});
          if(wait) {text.setAttribute('paint-order','stroke');text.setAttribute('stroke','#fff');text.setAttribute('stroke-width',2);}
          mark.appendChild(text);
        }
        if(printing && (e.start<t0 || e.end>t1)) {
          const cy=y+rowHeight/2;
          if(e.start<t0) mark.appendChild(svg('path',{d:'M'+(x+6)+' '+(cy-4)+'l-4 4 4 4',fill:'none',stroke:ink,'stroke-width':1.5}));
          if(e.end>t1) mark.appendChild(svg('path',{d:'M'+(right-6)+' '+(cy-4)+'l4 4 -4 4',fill:'none',stroke:ink,'stroke-width':1.5}));
        }
      }
      if(!printing) {
        const description = detail(e,model.batched);
        mark.dataset.ctTip = description;
        mark.appendChild(svg('title', {}, description));
      }
      (e.kind==='output'?outputMarks:marks).appendChild(mark);
    }
  }
  const axis=svg('g',{});
  axis.appendChild(svg('rect',{width:w,height:axisHeight,fill:tone('header','#eff1ec')}));
  const axisLabelY=axisHeight/2+4;
  axis.appendChild(label(printing?'时间（s）':'时间 / Time (s)',7,axisLabelY,{'font-weight':600}));
  const step=interval((t1-t0)/Math.max(1,plotWidth/76));
  const base=Math.ceil(t0/step-1e-8);
  for(let i=0;i<100;i++) {
    const tick=(base+i)*step;
    if(tick>t1+step*1e-8) break;
    const x=toX(tick);
    grid.appendChild(svg('line',{x1:x,x2:x,y1:axisHeight,y2:h,stroke:tone('border','#d6d9cf'),'stroke-dasharray':'3 3'}));
    if (x < w-40) axis.appendChild(label(number(tick),x,axisLabelY,{'text-anchor':x<left+15?'start':'middle','font-family':'Consolas,monospace'}));
  }
  axis.appendChild(label(number(t1),w-5,axisLabelY,{'text-anchor':'end','font-family':'Consolas,monospace'}));
  root.append(grid,marks,labels,axis,svg('line',{x1:left,x2:left,y1:0,y2:h,stroke:'#8f9182'}),outputMarks);
  return root;
}
export function render(mount,config,result,options={}) {
  clear(mount);
  if(!result) return;
  const expanded=options.expanded??new Set();
  const view=options.view||'resource', selectedCycle=Number(options.cycle)||0;
  const sortable=typeof options.onRowOrderChange==='function';
  let rowOrder=options.rowOrder??config.ganttRowOrder;
  let fullKeys;
  const currentModel=()=>build(config,result,view,selectedCycle,expanded,rowOrder);
  let model=currentModel();
  if(!model.rows.length) {mount.appendChild(el('div','ct-empty','暂无排程 / No scheduled events'));return;}
  const scroll=el('div','ct-scroll');
  scroll.tabIndex=0;scroll.setAttribute('aria-label','工序时间轴 / Process timeline');
  const stage=el('div','ct-stage'), viewport=el('div','ct-viewport');
  const legendHost = el('div', 'ct-legend');
  let legendSignature = null;
  stage.appendChild(viewport);
  scroll.appendChild(stage);
  mount.append(scroll);
  (options.legendMount ?? mount).appendChild(legendHost);
  const tip = el('div', 'cycle-time-chart-tooltip');
  tip.hidden = true;
  document.body.appendChild(tip);
  const scrollHost = mount.closest('.cycle-time');
  let frame=0;
  function paint() {
    frame=0;tip.hidden=true;
    const w=scroll.clientWidth;
    if(w<=0) return;
    const parallel=Number(config.stations)>1;
    const left=parallel?Math.min(235,Math.floor(w*.4)):Math.min(175,Math.floor(w*.34));
    const zoom=Math.max(0.25,Number(options.zoom)||1);
    const totalTime=Math.max(1,model.end);
    const virtualPlot=Math.max(1,(w-left-8)*zoom);
    const virtualWidth=Math.max(w,Math.ceil(left+virtualPlot+8));
    const fullHeight=axisHeight+model.rows.length*rowHeight+2;
    stage.style.width=virtualWidth+'px';stage.style.height=fullHeight+'px';
    // Keep every row in the document flow. Very tall charts paint only the
    // part near the page viewport while retaining their full page height.
    const overscan=4*rowHeight, windowed=model.rows.length>96;
    const viewportTop = scrollHost?.getBoundingClientRect().top ?? 0;
    const viewportHeight = scrollHost?.clientHeight ?? window.innerHeight;
    const topRowOffset = Math.floor(viewportTop - scroll.getBoundingClientRect().top) - overscan;
    const y = windowed ? Math.max(0, Math.min(fullHeight - axisHeight - rowHeight, topRowOffset)) : 0;
    const h = windowed ? Math.min(fullHeight - y, viewportHeight + 2 * overscan + axisHeight) : fullHeight;
    const scale=totalTime/Math.max(1,virtualWidth-left-8);
    const t0=scroll.scrollLeft*scale, t1=t0+Math.max(1,w-left-8)*scale;
    viewport.style.width=w+'px';viewport.style.height=h+'px';
    viewport.style.transform=y?'translateY('+y+'px)':'none';
    const visibleKinds=new Set();
    viewport.replaceChildren(plot(model,{w,h,left,t0,t1,top:Math.floor(y/rowHeight),offset:y%rowHeight,sortable},visibleKinds));
    const signature=[...visibleKinds].sort().join(',');
    if(signature!==legendSignature){
      const items=legend(result.cycles.length,selectedCycle,model.batched,visibleKinds);
      legendHost.replaceChildren(...items.childNodes);
      legendSignature=signature;
    }
  }
  function requestPaint(){if(!frame)frame=requestAnimationFrame(paint);}
  function moveGroup(control) {
    const index=Number(control.dataset.ctRowIndex), direction=Number(control.dataset.ctRowDirection);
    const next=index+direction, groups=model.groups;
    if(!sortable||!groups[index]||!groups[next]) return;
    if(selectedCycle&&!fullKeys) fullKeys=build(config,result,view,0,new Set(),rowOrder).groups.map(group=>group.key);
    [groups[index], groups[next]]=[groups[next], groups[index]];
    const visibleKeys=groups.map(group=>group.key);
    if(fullKeys) {
      const visible=new Set(visibleKeys);
      let position=0;
      fullKeys=fullKeys.map(key=>visible.has(key)?visibleKeys[position++]:key);
    }
    rowOrder={module:[],step:[],...rowOrder,[orderMode(view)]:fullKeys??visibleKeys};
    model.rows=orderedRows(groups,model.outputRows);
    options.onRowOrderChange(rowOrder);
    paint();
    const matching=Array.from(scroll.querySelectorAll('[data-ct-row-index="'+next+'"]'));
    (matching.find(element=>Number(element.dataset.ctRowDirection)===direction)??matching[0])?.focus({preventScroll:true});
  }
  function handleChartAction(e) {
    if(e.type==='keydown'&&!['Enter',' '].includes(e.key)) return;
    const control=e.target.closest?.('[data-ct-row-index]');
    if(control) {
      e.preventDefault();
      moveGroup(control);
      return;
    }
    const key=e.target.closest?.('[data-ct-toggle]')?.dataset.ctToggle;
    if(!key) return;
    e.preventDefault();
    if(expanded.has(key)) expanded.delete(key);else expanded.add(key);
    model=currentModel();paint();
    if(e.type==='keydown') {
      const target=Array.from(scroll.querySelectorAll('[data-ct-toggle]')).find(node=>node.dataset.ctToggle===key);
      target?.focus({preventScroll:true});
    }
  }
  scroll.addEventListener('click',handleChartAction);scroll.addEventListener('keydown',handleChartAction);
  function showTip(e) {
    const value=e.target.closest?.('[data-ct-tip]')?.dataset.ctTip;
    if(!value){tip.hidden=true;return;}
    tip.textContent=value;tip.hidden=false;
    tip.style.left=Math.max(3,Math.min(e.clientX+12,innerWidth-tip.offsetWidth-7))+'px';
    tip.style.top=Math.max(3,Math.min(e.clientY+12,innerHeight-tip.offsetHeight-7))+'px';
  }
  scroll.addEventListener('scroll',requestPaint,{passive:true});
  scroll.addEventListener('pointermove',showTip);scroll.addEventListener('pointerdown',showTip);
  scroll.addEventListener('pointerleave',()=>{tip.hidden=true;});
  const observer=typeof ResizeObserver==='function'?new ResizeObserver(requestPaint):null;
  observer?.observe(scroll);
  window.addEventListener('resize',requestPaint);
  function pageScrolled(){if(model.rows.length>96) requestPaint();else tip.hidden=true;}
  window.addEventListener('scroll', pageScrolled, { passive: true });
  scrollHost?.addEventListener('scroll', pageScrolled, { passive: true });
  mounted.set(mount, () => {
    observer?.disconnect();
    cancelAnimationFrame(frame);
    window.removeEventListener('resize', requestPaint);
    window.removeEventListener('scroll', pageScrolled);
    scrollHost?.removeEventListener('scroll', pageScrolled);
    legendHost.remove();
    tip.remove();
  });
  paint();
}
function paperLabel(label,value) {
  const cell=el('div','ct-paper-field');
  cell.append(el('span','',label),el('strong','',value || '—'));
  return cell;
}
function paperTable(parent,headers,widths,rows) {
  const table=el('table'), cols=el('colgroup'), head=el('thead'), heading=el('tr'), body=el('tbody');
  headers.forEach((name,index)=>{
    const col=el('col');
    col.style.setProperty('width',widths[index]+'%','important');
    cols.appendChild(col);
    const th=el('th','',name);
    th.scope='col';
    heading.appendChild(th);
  });
  head.appendChild(heading);
  for(const values of rows) {
    const row=el('tr');
    for(const value of values) row.appendChild(el('td','',value));
    body.appendChild(row);
  }
  table.append(cols,head,body);
  parent.appendChild(table);
}
function paperSection(paper,title,subheading='') {
  const section=el('section','ct-paper-section'), heading=el('div','ct-paper-section-head');
  heading.appendChild(el('h2','',title));
  if (subheading) heading.appendChild(el('span','',subheading));
  section.appendChild(heading);
  paper.appendChild(section);
  return section;
}
function reportMetrics(section,config,result) {
  const grid=el('div','ct-paper-kpis');
  const {steady,capacity}=result, target=Number(config.project.requiredCycleTime);
  const partsPerCycle=Number(config.feedQuantity)||1, batched=partsPerCycle>1;
  for(const [label,value,unit] of [
    ['当前供料稳态节拍',steady?.value,' s/件'],
    ['供料充足稳态节拍',capacity?.value,' s/件'],
    ['整批完成',result.total,' s'],['平均出件间隔',result.mean,batched?' s/件':' s']
  ]) {
    const cell=el('div'), reading=el('div','ct-paper-reading');
    cell.append(el('span','',label),reading);
    reading.append(el('b','',Number.isFinite(value)?number(value):'—'));
    if (Number.isFinite(value)) reading.append(el('small','',unit));
    if (label==='当前供料稳态节拍'&&target>0&&steady) {
      const delta=steady.value-target;
      cell.classList.toggle('ct-paper-late',delta>0);
      reading.append(el('span','ct-paper-target',delta>0?'未达标，超出需求 '+number(delta)+' s/件':'达标'));
    }
    grid.appendChild(cell);
  }
  section.appendChild(grid);
  const notes=[];
  if (batched) notes.push('稳态节拍按每循环 '+partsPerCycle+' 件折算。');
  if (!steady&&result.steadyReason) notes.push('当前供料稳态节拍暂无法估算。'+result.steadyReason.zh);
  else if (steady) {
    if(batched) notes.push('当前供料 '+seconds(steady.period)+' 出 '+steady.count+' 件。');
    if(steady.cycleCount>1) {
      const gaps=steady.intervals.slice(0,8).map(number).join(' / ')+(steady.cycleCount>8?' / …':'');
      notes.push((batched?'当前供料循环出料间隔 ':'当前供料周期内出件间隔 ')+gaps+' s。');
    }
  }
  if (!capacity&&result.capacityReason) notes.push('供料充足稳态节拍暂无法估算。'+result.capacityReason.zh);
  else if (capacity&&(capacity.count>1||capacity.period!==capacity.value)) notes.push('满供料模拟 '+seconds(capacity.period)+' 出 '+capacity.count+' 件');
  if (config.steps.some(step=>step.handoff==='buffer')) notes.push('缓存按不限容量计算。');
  if (notes.length) section.appendChild(el('p','ct-paper-caption',notes.join('　')));
}
const reportHeaderValueLimit = 36;
function projectReportFields(project) {
  return [
    ['项目号', 'Project No.', project.number],
    ['项目名称', 'Project Name', project.name],
    ['客户名称', 'Customer', project.customer],
    ['方案人员', 'Prepared by', project.author],
  ].map(([label, english, value]) => {
    const characters = Array.from(value || '');
    const abbreviated = characters.length > reportHeaderValueLimit;
    return { label, english, value, abbreviated, summary: abbreviated ? characters.slice(0, reportHeaderValueLimit).join('') + '…' : value };
  });
}
function reportHeader(fields, date) {
  const header = el('header', 'ct-paper-header');
  const heading = el('div', 'ct-paper-heading');
  const logo = el('img');
  logo.src = printLogo;
  logo.alt = 'PLM · UPTON';
  const title = el('h1', '', `${cycleTimeReportTitle} / Cycle Time Report`);
  heading.append(logo, title);
  if (date) {
    const time = el('time', '', '生成日期 / Date ' + date);
    time.dateTime = date;
    heading.appendChild(time);
  }
  const meta = el('div', 'ct-paper-page-meta');
  for (const { label, english, summary } of fields) meta.appendChild(paperLabel(label + ' / ' + english, summary));
  header.append(heading, meta);
  return header;
}
export function preparePrint(mount,config,result,{date='',companyName='',chart:chartView={}}={}) {
  mount.replaceChildren();
  if(!result) return;
  const project=config.project, stationCount=Number(config.stations)||1, parallel=stationCount>1;
  const batched=Number(config.feedQuantity)>1, cycleCount=result.cycles.length;
  const paper=el('article','ct-paper');
  const projectFields = projectReportFields(project);

  const job=paperSection(paper,'项目信息'), meta=el('div','ct-paper-meta');
  const required=Number(project.requiredCycleTime);
  for (const [label,value] of [
    ...projectFields.filter(field => field.abbreviated).map(field => [field.label, field.value]),
    ['需求节拍',required>0?number(required)+' s/件':''],['产品名称',project.productName]
  ]) meta.appendChild(paperLabel(label,value));
  job.appendChild(meta);
  const notes=el('div','ct-paper-notes');
  notes.append(el('span','','备注信息'),el('p','',project.notes?.trim()?project.notes:'—'));
  job.appendChild(notes);

  const setup=paperSection(paper,'工序设置'), params=el('div','ct-paper-params');
  const configuredModules=new Set(config.steps.flatMap(equipment));
  const sharedNames=(config.sharedResources||[]).filter(name=>configuredModules.has(name)).join('、');
  for(const [label,value] of [
    ['生产件数',config.quantity+' 件'],['来料间隔',seconds(Number(config.feed))],['投料数量',(config.feedQuantity??1)+' 件/循环'],['工位数',String(stationCount)],
    ['公用模块',sharedNames||'无']
  ]) params.appendChild(paperLabel(label,value));
  setup.appendChild(params);
  const stepsById=new Map(), nextById=new Map();
  config.steps.forEach((step,index)=>{
    stepsById.set(step.id,String(index+1).padStart(2,'0')+' '+step.name);
    for(const id of step.preds) if(!nextById.has(id)) nextById.set(id,step.id);
  });
  const nameOf=id=>stepsById.get(id)||'—';
  const timed=cycleCount<=2;
  const headers=['序号','工序名称','模块或设备',batched?'循环时长（s）':'时长（s）','前置步骤','交接方式'];
  const widths=timed?(cycleCount===2?[6,20,16,8,20,14,8,8]:[6,22,19,8,20,15,10]):[6,23,20,9,24,18];
  const workTimes=new Map();
  if(timed) {
    for(let cycle=1;cycle<=cycleCount;cycle++) headers.push('第 '+cycle+(batched?' 循环（s）':' 件（s）'));
    for(const event of result.events) {
      if(event.kind==='work') workTimes.set(JSON.stringify([event.cycle,event.stepId]),number(event.start)+'–'+number(event.end));
    }
  }
  const stepRows=config.steps.map((step,index)=>{
    const after=step.preds.map(nameOf).join('、');
    const target=step.target||nextById.get(step.id);
    const handoff=step.handoff==='buffer'
      ? '经缓存 · '+(step.buffer||step.name+' · 缓存')+' → '+nameOf(target)
      : step.handoff==='direct'?'直接 → '+nameOf(target):'普通';
    const values=[String(index+1).padStart(2,'0'),step.name,equipment(step).join('、')||'—',number(Number(step.duration)),after||'无',handoff];
    if(timed) for(let cycle=1;cycle<=cycleCount;cycle++) values.push(workTimes.get(JSON.stringify([cycle,step.id]))||'—');
    return values;
  });
  paperTable(setup,headers,widths,stepRows);
  const syncGroups=savedSyncGroups(config);
  if(syncGroups.length) {
    paperTable(paperSection(paper,'同步关系'),['名称','同时开始的工序'],[24,76],
      syncGroups.map(([name,members])=>[name,members.map(member=>member.label).join('、')]));
  }

  reportMetrics(paperSection(paper,'计算结果'),config,result);
  const view=chartView.view??'resource';
  const selected=result.cycles.find(cycle=>cycle.cycle===chartView.cycle);
  const selectedCycle=selected?.cycle??0;
  const zoom=Math.min(8,Math.max(1,Number(chartView.zoom)||1));
  const model=build(config,result,view,selectedCycle,chartView.expanded);
  const full=Math.max(1,model.end);
  let baseWindow=full;
  if(!selected&&cycleCount>2) {
    const distinctWork=new Set();
    let elapsed=0;
    for(const event of result.events) {
      if(event.kind!=='work'||event.end<=event.start) continue;
      const key=activityKey(event);
      if(distinctWork.has(key)) continue;
      distinctWork.add(key);
      elapsed+=event.end-event.start;
    }
    const averageWork=distinctWork.size?elapsed/distinctWork.size:full;
    baseWindow=interval(Math.max(averageWork*24,full/64));
  }
  const targetWindow=Math.max(full/64,Math.min(full,baseWindow/zoom));
  const windowCount=Math.max(1,Math.ceil(full/targetWindow)), rowsPerPage=9;
  const scope=selected
    ? batched ? '第 '+selectedCycle+' 循环 · 第 '+cyclePieceRange(selected)+' 件' : '第 '+cyclePieceRange(selected)+' 件'
    : batched?'全部循环':'全部工件';
  const chart=paperSection(paper,'工序甘特图',[view==='step'?'按步骤':'按模块或设备',scope,Math.round(zoom*100)+'%'].join(' · '));
  let firstChart=true;
  for(let win=0;win<windowCount;win++) {
    const t0=win*targetWindow,t1=Math.min(full,(win+1)*targetWindow);
    for(let top=0;top<model.rows.length;top+=rowsPerPage) {
      const count=Math.min(rowsPerPage,model.rows.length-top);
      if(windowCount>1&&!model.rows.slice(top,top+count).some(row=>{
        const event=row.events[firstVisible(row.events,t0)];
        return event&&event.start<=t1;
      })) continue;
      const slice=el('div','ct-paper-chart-slice'), visibleKinds=new Set();
      const showSlice=windowCount>1||model.rows.length>rowsPerPage;
      const rowSize=parallel?35:31, axisSize=23;
      const graphic=plot(model,{w:1040,h:axisSize+count*rowSize,left:parallel?218:126,t0,t1,top,printing:true,rowSize,axisSize},visibleKinds);
      graphic.classList.add('ct-paper-chart');
      if(showSlice) slice.appendChild(el('p','ct-paper-caption','工序甘特图　'+number(t0)+'–'+number(t1)+' s　·　第 '+(top+1)+'–'+(top+count)+' 行'));
      if(showSlice||firstChart) slice.appendChild(legend(cycleCount,selectedCycle,batched,visibleKinds));
      slice.appendChild(graphic);
      chart.appendChild(slice);
      firstChart=false;
    }
  }
  const output=paperSection(paper,batched?'循环出料明细':'逐件出料明细',result.conflicts?.length?'':(batched?'本次模拟无跨循环等待':'本次模拟无跨件等待'));
  const outputRows=result.cycles.map((out,index)=>{
    const pieces='第 '+cyclePieceRange(out)+' 件';
    const fields=[batched?'第 '+out.cycle+' 循环 · '+pieces:pieces];
    if(parallel) fields.push(number(out.station));
    return [...fields,number(out.arrival),number(out.time),number(out.time-out.arrival),index?number(out.time-result.cycles[index-1].time):'—'];
  });
  if (outputRows.length<=2) {
    const group=el('div','ct-paper-output-summary');
    for(const [piece,...details] of outputRows) {
      const station=parallel?details.shift():'', [arrival,completion,lead,gap]=details;
      const item=el('div');
      item.append(el('span','',piece+(station?' · 工位 '+station:'')),el('strong','','出料 '+completion+' s'),
        el('span','','到料 '+arrival+' s · 流经 '+lead+' s · '+(gap==='—'?(batched?'首循环出料':'首件出料'):(batched?'距上一循环 ':'距上件 ')+gap+' s')));
      group.appendChild(item);
    }
    output.appendChild(group);
  } else {
    const headers=[batched?'循环 · 件号':'件号'];
    if(parallel) headers.push('工位');
    paperTable(output,[...headers,'到料（s）','出料（s）','流经时间（s）',batched?'循环出料间隔（s）':'出件间隔（s）'],
      batched?(parallel?[23,12,15,15,17,18]:[26,18,18,18,20]):(parallel?[10,12,18,18,20,22]:[13,20,22,22,23]),outputRows);
  }
  if(result.conflicts?.length) {
    const waits=paperSection(paper,'模块争用明细',result.conflictsTruncated?'已达到明细记录上限':'');
    paperTable(waits,['占用模块','等待方','占用方','阻塞时段（s）','就绪（s）','实际开工（s）'],[17,21,21,15,13,13],
      result.conflicts.map(item=>[item.resource,cycleReference(item.cycle,batched)+' · '+item.name,cycleReference(item.blockerCycle,batched)+' · '+item.blockerName,
        number(item.start)+'–'+number(item.end),number(item.readyAt),number(item.actualStart)]));
  }
  const reportCompany=companyName?.replace(/\s+/g,' ').trim();
  const pages = el('table', 'ct-paper-pages');
  pages.setAttribute('role', 'presentation');
  pages.createTHead().insertRow().insertCell().appendChild(reportHeader(projectFields, date));
  pages.createTBody().insertRow().insertCell().appendChild(paper);
  const watermarks=el('div','ct-paper-watermarks');
  watermarks.setAttribute('aria-hidden','true');
  for(let index=0;index<16;index++) watermarks.appendChild(el('span','',reportCompany||'PLM'));
  mount.append(pages, watermarks);
}

export function clear(mount) {
  mounted.get(mount)?.();
  mounted.delete(mount);
  mount.replaceChildren();
}
