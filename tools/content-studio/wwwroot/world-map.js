import { contains, definition, gridOf, gridSize, resource } from './world-model.js';

const palette = {Tree:'#2b6553',Grass:'#75823b',Fish:'#207789',Npc:'#916d57',Monster:'#ac5652'};
export function mapView(canvas, state, actions) {
  const g = canvas.getContext('2d');
  let drag;
  const width = 760, height = 490;
  canvas.width = width * 2;
  canvas.height = height * 2;
  canvas.setAttribute('aria-label','资源地图，坐标向右和向上递增。也可在下方列表选择并编辑坐标。');
  const px = x => width/2 + (x-state.cx)*state.scale;
  const py = y => height/2 - (y-state.cy)*state.scale;
  function cell(e) {
    const b = canvas.getBoundingClientRect();
    return {x:Math.round(state.cx + ((e.clientX-b.left)*width/b.width-width/2)/state.scale),
      y:Math.round(state.cy - ((e.clientY-b.top)*height/b.height-height/2)/state.scale)};
  }
  function rect(a,color) {
    const l=px(a.min.x)-state.scale/2, t=py(a.max.y)-state.scale/2;
    const w=(a.max.x-a.min.x+1)*state.scale, h=(a.max.y-a.min.y+1)*state.scale;
    g.fillStyle=color+'22'; g.fillRect(l,t,w,h);
    g.strokeStyle=color; g.setLineDash([6,4]); g.strokeRect(l,t,w,h); g.setLineDash([]);
    g.fillStyle=color; g.fillText(a.name ?? '',l+5,t+14);
  }
  function draw() {
    const scene = state.scene(), s = state.scale;
    g.setTransform(2,0,0,2,0,0);
    g.fillStyle='#e9eee3'; g.fillRect(0,0,width,height);
    g.font='11px Inter, sans-serif';
    for (let x=Math.floor(state.cx-width/(2*s))-1;x<state.cx+width/(2*s)+1;x++) {
      const l=px(x)-s/2;
      g.strokeStyle=x%gridSize===0?'#93ac9e':'#d2ddce'; g.beginPath();g.moveTo(l,0);g.lineTo(l,height);g.stroke();
      if (x%4===0) {g.fillStyle='#536d60';g.fillText(String(x),px(x)+2,12);}
    }
    for (let y=Math.floor(state.cy-height/(2*s))-1;y<state.cy+height/(2*s)+1;y++) {
      const t=py(y)+s/2;
      g.strokeStyle=y%gridSize===0?'#93ac9e':'#d2ddce';g.beginPath();g.moveTo(0,t);g.lineTo(width,t);g.stroke();
      if (y%4===0) {g.fillStyle='#536d60';g.fillText(String(y),3,py(y)-2);}
    }
    for (const c of scene.blockedCells ?? []) {
      g.fillStyle='#858b7c'; g.fillRect(px(c.x)-s/2,py(c.y)-s/2,s,s);
    }
    for (const [key,a] of Object.entries(scene.resourceAreas ?? {})) {
      rect(a,a.excluded?'#ab554e':'#548d78');
      if (state.selected===key) {
        for (const c of [a.min,a.max]) { g.fillStyle='#185949';g.fillRect(px(c.x)-4,py(c.y)-4,8,8); }
      }
    }
    for (const p of scene.spawns ?? []) {
      const type=definition(scene,p)?.kind;
      const pos=drag?.mode==='move' && drag.key===p.key ? drag.end : p;
      const x=px(pos.x), y=py(pos.y), r=Math.min(10,s*.40);
      g.fillStyle=palette[type] ?? '#675d74';
      g.beginPath();
      if (type==='Tree') { g.moveTo(x,y-r);g.lineTo(x+r,y+r);g.lineTo(x-r,y+r);g.closePath(); }
      else if (type==='Fish') { g.ellipse(x,y,r,r*.6,0,0,Math.PI*2); }
      else if (type==='Grass') {g.moveTo(x-r,y-r*.5);g.lineTo(x,y+r);g.lineTo(x+r,y-r);g.lineTo(x,y);g.closePath();}
      else { g.rect(x-r*.6,y-r*.6,r*1.2,r*1.2); }
      g.fill();
      if (p.key===state.selected || state.invalid.has(p.key)) {
        g.lineWidth=2;g.strokeStyle=state.invalid.has(p.key)?'#c43835':'#173c37';
        g.strokeRect(x-r-3,y-r-3,2*r+6,2*r+6);g.lineWidth=1;
      }
    }
    for (const p of state.candidates) {g.strokeStyle='#237b6a';g.strokeRect(px(p.x)-5,py(p.y)-5,10,10);}
    if (drag && ['area','exclude','corner'].includes(drag.mode)) {
      rect(bounds(drag.start,drag.end),drag.mode==='exclude'?'#ab554e':'#367967');
    }
  }
  function bounds(a,b) {
    return {min:{x:Math.min(a.x,b.x),y:Math.min(a.y,b.y)},max:{x:Math.max(a.x,b.x),y:Math.max(a.y,b.y)}};
  }
  canvas.onpointerdown=e=>{
    if (e.button!==0) {return;}
    const p=cell(e), scene=state.scene();
    const hit=(scene.spawns ?? []).findLast(s=>resource(s) && s.x===p.x && s.y===p.y);
    const area=scene.resourceAreas?.[state.selected];
    let mode=state.mode, start=p;
    if (mode==='select') {
      if (area && [area.min,area.max].some(c=>c.x===p.x && c.y===p.y)) {
        start=area.min.x===p.x && area.min.y===p.y ? area.max : area.min;
        mode='corner';
      } else if (hit) {
        state.selected=hit.key; mode='move';
      } else {
        const entry=Object.entries(scene.resourceAreas ?? {}).findLast(([,a])=>contains(a,p));
        actions.select(entry?.[0] ?? '');return;
      }
    }
    canvas.setPointerCapture(e.pointerId);
    drag={mode,start,end:p,key:state.selected, cx:state.cx,cy:state.cy,screen:[e.clientX,e.clientY]};
    draw();
  };
  canvas.onpointermove=e=>{
    const p=cell(e);
    actions.position(p,gridOf(p.x),gridOf(p.y));
    if (!drag) {return;}
    drag.end=p;
    if (drag.mode==='pan') {
      const b=canvas.getBoundingClientRect();
      state.cx=drag.cx-(e.clientX-drag.screen[0])*width/b.width/state.scale;
      state.cy=drag.cy+(e.clientY-drag.screen[1])*height/b.height/state.scale;
    }
    draw();
  };
  canvas.onpointerup=e=>{
    if (!drag) {return;}
    const {mode,start,key}=drag, p=cell(e);
    drag=null;
    if (mode==='move') {actions.move(key,p);}
    else if (mode==='place') {actions.place(p);}
    else if (['area','exclude','corner'].includes(mode)) {actions.rectangle(mode,bounds(start,p));}
    else {draw();}
  };
  canvas.onpointercancel=()=>{drag=null;draw();};
  canvas.ondragover=e=>e.preventDefault();
  canvas.ondrop=e=>{e.preventDefault();const template=e.dataTransfer.getData('application/x-tgame-template');if(template){actions.place(cell(e),template);}};
  draw();
  return draw;
}
