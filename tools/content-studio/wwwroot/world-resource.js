import { el, button, group } from './ui.js';
import { kinds, id, resource, definition, problems, simulate, gatherUses, brush } from './world-model.js';
import { mapView } from './world-map.js';
import { manifest, sourceOf } from './world-manifest.js';

function input(label,value,change,type='text') {
  const box=el('label',label), control=el('input');
  control.type=type;control.value=value;
  control.onchange=()=>change(type==='number'?control.valueAsNumber:control.value);
  box.append(control);return box;
}
function select(label,value,choices,change) {
  const box=el('label',label), control=el('select');
  for (const [key,text] of choices) {control.add(new Option(text,key));}
  control.value=value;control.onchange=()=>change(control.value);
  box.append(control);return box;
}
const pairs=obj=>Object.entries(obj ?? {}).map(([k,v])=>[k,v.name ?? k]);
const clone=value=>structuredClone(value);

export function mount(root,ctx) {
  const names=Object.keys(ctx.data);
  if (!names.length) {root.replaceChildren(el('p','当前配置没有可编辑场景。'));return;}
  const ui={name:names.find(k=>ctx.data[k].kind==='World') ?? names[0],selected:'',template:'',
    mode:'select',cx:0,cy:0,scale:25,candidates:[],invalid:new Set(),scene:()=>ctx.data[ui.name]};
  const undo=[], redo=[];
  let timeline=[], time=0, contenders=2, seed=1, density=6, spacing=2, dx=1, dy=0, note='';
  let saved=clone(ctx.data), version=ctx.version;
  const localKey='tgame.world-layout/'+location.pathname;
  const point=()=>ui.scene().spawns?.find(p=>p.key===ui.selected && resource(p));
  const resetPreview=()=>{timeline=[];time=0;ui.candidates=[];};
  function capture() {return {name:ui.name,data:clone(ui.scene()),selected:ui.selected};}
  function change(fn) {
    if (version!==ctx.version) {version=ctx.version;saved=clone(ctx.data);}
    undo.push(capture()); if (undo.length>60) {undo.shift();}
    redo.length=0;fn();resetPreview();ctx.changed();note='';render();
  }
  function history(from,to) {
    if (!from.length) {return;}
    const entry=from.pop();ui.name=entry.name;to.push(capture());
    ctx.data[entry.name]=entry.data;ui.selected=entry.selected;
    resetPreview();ctx.changed();render();
  }
  function focus(key,center=false) {
    ui.selected=key;ui.mode='select';resetPreview();note='';
    if (center) {
      const p=point() ?? ui.scene().resourceAreas?.[key]?.min;
      if (p) {ui.cx=p.x;ui.cy=p.y;}
    }
    render();
  }
  function place(p,template=ui.template) {
    if (!Object.hasOwn(ui.scene().resourceTemplates ?? {},template)) {note='请先选择资源模板。';render();return;}
    change(()=>{
      const entry={key:id('point'),resourceTemplate:template,...p};
      const area=ui.scene().resourceAreas?.[ui.selected];
      if (area && !area.excluded) {entry.areaId=ui.selected;}
      (ui.scene().spawns ??=[]).push(entry);ui.selected=entry.key;
    });
  }
  function rectangle(mode,bounds) {
    if (bounds.min.x===bounds.max.x || bounds.min.y===bounds.max.y) {note='请拖出有宽度和高度的矩形。';render();return;}
    change(()=>{
      const scene=ui.scene();
      if (mode==='corner') {Object.assign(scene.resourceAreas[ui.selected],bounds);return;}
      const key=id('area');
      (scene.resourceAreas ??={})[key]={name:mode==='exclude'?'禁放区':'新区域',excluded:mode==='exclude',...bounds};
      ui.selected=key;ui.mode='select';
    });
  }
  function validate() {
    const errors=problems(ctx.data,ctx.refs);
    if (errors.length) {throw Error(errors.map(e=>e.scene+' / '+e.key+' · '+e.message).join('\n'));}
  }
  ctx.validate=validate;
  function render() {
    if (version!==ctx.version) {version=ctx.version;saved=clone(ctx.data);}
    const scene=ui.scene(), templates=scene.resourceTemplates ?? {}, areas=scene.resourceAreas ?? {};
    if (!Object.hasOwn(templates,ui.template)) {ui.template=Object.keys(templates)[0] ?? '';}
    const errors=problems(ctx.data,ctx.refs);
    ui.invalid=new Set(errors.filter(e=>e.scene===ui.name).map(e=>e.key));
    const css=el('link');css.rel='stylesheet';css.href=new URL('./world-resource.css',import.meta.url);
    const panel=group('wr'), controls=group('wr-tools'), readout=el('output','坐标 0, 0');
    const layout=group('wr-layout'), stage=group('wr-stage'), inspector=group('wr-inspector');
    root.replaceChildren(css,panel);
    const switchScene=k=>{ui.name=k;ui.selected='';ui.template='';ui.mode='select';ui.cx=ui.cy=0;resetPreview();render();};
    controls.append(select('场景',ui.name,names.map(k=>[k,k]),switchScene));
    for (const [key,label] of [['select','选择 / 移动'],['pan','平移'],['place','放置'],['area','绘制区域'],['exclude','绘制禁放区']]) {
      const b=button(label,()=>{ui.mode=key;render();});
      b.setAttribute('aria-pressed',String(ui.mode===key));controls.append(b);
    }
    for (const [label,fn,disabled] of [['撤销',()=>history(undo,redo),!undo.length],['重做',()=>history(redo,undo),!redo.length]]) {
      const b=button(label,fn);b.disabled=disabled;controls.append(b);
    }
    const canvas=el('canvas');
    const mapbar=group('wr-tools',readout,button('−',()=>{ui.scale=Math.max(4,ui.scale/1.4);render();}),
      button('＋',()=>{ui.scale=Math.min(64,ui.scale*1.4);render();}),button('原点',()=>{ui.cx=ui.cy=0;render();}));
    stage.append(canvas,mapbar);
    layout.append(stage,inspector);panel.append(controls,layout);
    mapView(canvas,ui,{position:(p,x,y)=>{readout.textContent='坐标 '+p.x+', '+p.y+'　编辑格 '+x+', '+y;},
      select:focus,place,rectangle,move:(key,p)=>{
        const placed=scene.spawns.find(s=>s.key===key);
        if (placed.x===p.x && placed.y===p.y) {focus(key);return;}
        change(()=>Object.assign(placed,p));
      }});
    const placement=point(), area=areas[ui.selected];
    const choices=(scene.spawns ?? []).filter(resource).map(p=>[p.key,(definition(scene,p)?.name ?? '?')+' ('+p.x+', '+p.y+')']);
    inspector.append(select('定位对象',ui.selected,[['','选择放置点或区域'],...choices,...pairs(areas)],k=>focus(k,true)));
    const field=(name,o,key,type='text',fallback='')=>input(name,o[key] ?? fallback,v=>change(()=>{o[key]=v;}),type);
    const remove=(label,fn)=>button(label,()=>{if(confirm(label+'？')){change(fn);}},'danger');
    if (placement) {
      const t=definition(scene,placement);
      inspector.append(el('small',ui.name+' / '+placement.key),group('wr-fields',field('X',placement,'x','number'),field('Y',placement,'y','number')),
        select('所属区域',placement.areaId ?? '',[['','未绑定'],...pairs(areas).filter(([k])=>!areas[k].excluded)],
          k=>change(()=>{if(k){placement.areaId=k;}else{delete placement.areaId;}})));
      if (placement.resourceTemplate) {
        inspector.append(select('资源模板',placement.resourceTemplate,pairs(templates),k=>change(()=>{placement.resourceTemplate=k;})));
      } else {
        editTemplate(inspector,placement);
        inspector.append(button('提取为可复用模板',()=>change(()=>{
          const key=id('template'), template={};
          for (const prop of ['kind','name','itemId','capacity','refillSeconds','yieldQuantity']) {
            if (Object.hasOwn(placement,prop)) {template[prop]=placement[prop];delete placement[prop];}
          }
          (scene.resourceTemplates ??={})[key]=template;placement.resourceTemplate=key;ui.template=key;
        })));
      }
      const uses=gatherUses(ctx.refs.quests,t?.itemId);
      inspector.append(el('small','采集任务 · '+(uses.join('、') || '无')));
      inspector.append(group('wr-tools',button('复制放置点',()=>change(()=>{
        const copy=clone(placement);copy.key=id('point');copy.x++;scene.spawns.push(copy);ui.selected=copy.key;
      })),remove('删除放置点',()=>{scene.spawns.splice(scene.spawns.indexOf(placement),1);ui.selected='';})));
    } else if (area) {
      inspector.append(el('small',ui.selected),field('区域名称',area,'name'));
      for (const [key,label] of [['min','左下'],['max','右上']]) {
        inspector.append(group('wr-fields',field(label+' X',area[key],'x','number'),field(label+' Y',area[key],'y','number')));
      }
      const users=choices.filter(([k])=>scene.spawns.find(s=>s.key===k).areaId===ui.selected);
      inspector.append(el('small','区域引用 · '+(users.map(([k])=>k).join('、') || '无')));
      const members=(scene.spawns ?? []).filter(p=>p.areaId===ui.selected);
      inspector.append(group('wr-fields',input('平移 X',dx,v=>{dx=Math.trunc(v)||0;},'number'),
        input('平移 Y',dy,v=>{dy=Math.trunc(v)||0;},'number')),
        group('wr-tools',button('平移区域及绑定点',()=>change(()=>{
          for (const p of [area.min,area.max,...members]) {p.x+=dx;p.y+=dy;}
        })),button('旋转 90°',()=>change(()=>{
          const width=area.max.x-area.min.x, height=area.max.y-area.min.y;
          for (const p of members) {
            const x=p.x-area.min.x, y=p.y-area.min.y;
            p.x=area.min.x+height-y;p.y=area.min.y+x;
          }
          area.max={x:area.min.x+height,y:area.min.y+width};
        }))));
      if (members.length && ui.template) {
        inspector.append(button('将绑定点替换为当前模板',()=>{
          if (!confirm('替换 '+members.length+' 个资源的模板？')) {return;}
          change(()=>{
            for (const p of members) {
              for (const key of ['kind','name','itemId','capacity','refillSeconds','yieldQuantity']) {delete p[key];}
              p.resourceTemplate=ui.template;
            }
          });
        }));
      }
      const del=remove('删除区域',()=>{delete areas[ui.selected];ui.selected='';});del.disabled=users.length>0;inspector.append(del);
    } else {inspector.append(el('small','选择地图上的资源查看属性。拖动放置点可跨格移动，选中区域后可拖动角点。'));}
    function editTemplate(parent,t) {
      const items=Object.entries(ctx.refs.items ?? {});
      parent.append(field('名称',t,'name'),select('种类',t.kind,Object.entries(kinds),k=>change(()=>{t.kind=k;})),
        select('产出物品',t.itemId,items.map(([k,v])=>[k,k+' · '+v]),k=>change(()=>{t.itemId=k;})),
        group('wr-fields',field('容量',t,'capacity','number'),field('每次产量',t,'yieldQuantity','number',1),field('补货秒数',t,'refillSeconds','number')));
    }
    const shelf=group('wr-card',el('h3','资源模板')), chips=group('wr-tools');
    for (const [key,label] of Object.entries(kinds)) {
      chips.append(button('新建'+label,()=>change(()=>{
        const k=id('template'), item={Tree:'wood',Grass:'grass',Fish:'fish'}[key];
        (scene.resourceTemplates ??={})[k]={name:label,kind:key,itemId:Object.hasOwn(ctx.refs.items ?? {},item)?item:Object.keys(ctx.refs.items ?? {})[0] ?? '',
          capacity:1,yieldQuantity:1,refillSeconds:20};
        ui.template=k;ui.mode='place';
      })));
    }
    shelf.append(chips);
    if (ui.template) {
      const t=templates[ui.template], handle=button('拖到地图放置',()=>{ui.mode='place';render();});
      handle.draggable=true;handle.ondragstart=e=>e.dataTransfer.setData('application/x-tgame-template',ui.template);
      shelf.append(select('当前模板',ui.template,pairs(templates),k=>{ui.template=k;ui.candidates=[];render();}),handle);
      editTemplate(shelf,t);
      const users=(scene.spawns ?? []).filter(p=>p.resourceTemplate===ui.template);
      shelf.append(select('此模板的放置点','',[['','共 '+users.length+' 处'],...users.map(p=>[p.key,p.key])],k=>focus(k,true)));
      const del=remove('删除模板',()=>{delete templates[ui.template];ui.template='';});del.disabled=!!users.length;shelf.append(del);
    }
    const preview=group('wr-card',el('h3','库存预演'));
    const t=placement && definition(scene,placement);
    if (t && t.capacity>0 && t.refillSeconds>0) {
      const schedule=simulate(t,timeline,time);
      const advance=n=>{time=n;render();};
      preview.append(el('strong','第 '+schedule.round+' 轮　'+schedule.remaining+' / '+t.capacity),
        el('p','时间 '+time+' 秒 · '+(schedule.refillAt===null?'未开始补货':'到期 '+schedule.refillAt+' 秒')),
        el('small','成功 '+schedule.accepted+' / 请求 '+schedule.attempts+' · 产出 '+schedule.output),
        input('查看时刻（秒）',time,v=>advance(Math.max(0,Math.trunc(v)||0)),'number'),
        input('同时采集次数',contenders,v=>{contenders=Math.max(1,Math.min(10000,Math.trunc(v)||1));render();},'number'),
        group('wr-tools',button('模拟采集',()=>{timeline.push({time,count:contenders});timeline.sort((a,b)=>a.time-b.time);render();}),
          button('+1 秒',()=>advance(time+1)),button('+10 秒',()=>advance(time+10)),
          button('到期前 1 秒',()=>advance(Math.max(time,(schedule.refillAt ?? time+1)-1))),button('到期',()=>advance(schedule.refillAt ?? time))),
        group('wr-tools',button('回到第 0 秒',()=>advance(0)),button('跳至末次采集',()=>advance(timeline.at(-1)?.time ?? 0)),
          button('重置演练',()=>{resetPreview();render();})));
    } else {preview.append(el('p','请选择一个已配置的放置点。'));}
    const batch=group('wr-card',el('h3','区域铺设'));
    if (area && !area.excluded && ui.template) {
      batch.append(group('wr-fields',input('点数',density,v=>{density=Math.max(1,Math.min(200,v|0));ui.candidates=[];render();},'number'),
        input('最小间距',spacing,v=>{spacing=Math.max(1,v|0);ui.candidates=[];render();},'number'),
        input('种子',seed,v=>{seed=v|0;ui.candidates=[];render();},'number')),
        button('预览候选点',()=>{ui.candidates=brush(scene,area,density,spacing,seed);render();}));
      if (ui.candidates.length) {batch.append(button('应用 '+ui.candidates.length+' 个点',()=>change(()=>{
        for (const p of ui.candidates) {(scene.spawns ??=[]).push({...p,key:id('point'),resourceTemplate:ui.template,areaId:ui.selected});}
      })));}
    } else {batch.append(el('p','先建模板，再选中一个允许放置的区域。'));}
    panel.append(group('wr-cards',shelf,preview,batch));
    const review=group('wr-review',el('h3','发布检查'));
    const changed=Object.keys(ctx.data).filter(k=>JSON.stringify(ctx.data[k])!==JSON.stringify(saved[k]));
    review.append(el('p','源版本 '+ctx.version.slice(0,12)+' · 改动场景 '+(changed.join('、') || '无')));
    for (const e of errors) {review.append(button(e.scene+' / '+e.key+' · '+e.message,()=>{ui.name=e.scene;focus(e.key,true);},'danger'));}
    review.append(group('wr-tools',button('保存本机草稿',()=>{
      try {localStorage.setItem(localKey,JSON.stringify({version:ctx.version,scenes:ctx.data}));note='草稿已保存到本机浏览器';}
      catch(error){note=error.message;}render();
    }),button('恢复本机草稿',()=>{
      try {
        const draft=JSON.parse(localStorage.getItem(localKey) ?? 'null');
        if (!draft || draft.version!==ctx.version) {throw Error('没有匹配当前配置版本的草稿。');}
        if (!confirm('用上次保存的草稿替换当前编辑内容？')) {return;}
        ctx.data=draft.scenes;undo.length=redo.length=0;ui.selected='';resetPreview();ctx.changed();note='已恢复草稿';
      } catch(error){note=error.message;}render();
    }),button('校验并发布配置',async()=>{
      if (await ctx.save()) {note='已发布。新启动的场景进程将读取此版本。';render();}
    },'primary')));
    const archive=el('input');archive.type='file';archive.accept='.json';archive.hidden=true;
    archive.onchange=async()=>{
      try {
        const file=archive.files[0];
        if (!file) {return;}
        const old=JSON.parse(await file.text());
        if (old.schema!==1 || old.scene!==ui.name || !old.source.points.every(resource)) {
          throw Error('请选择当前场景的资源布局归档。');
        }
        const checked=await manifest(old.scene,old.source);
        if (scene!==ui.scene()) {throw Error('场景已切换，请重新载入归档。');}
        if (old.digest!==checked.digest) {throw Error('归档摘要不匹配。');}
        const layout=old.source, restored=new Map(layout.points.map(p=>[p.key,p]));
        if (restored.size!==layout.points.length) {throw Error('归档有重复放置 key。');}
        const points=[];
        for (const p of scene.spawns ?? []) {
          if (!resource(p)) {points.push(p);continue;}
          if (restored.has(p.key)) {points.push(restored.get(p.key));restored.delete(p.key);}
        }
        change(()=>{
          scene.spawns=points.concat([...restored.values()]);
          scene.resourceTemplates=layout.templates;scene.resourceAreas=layout.areas;ui.selected='';
        });
        note='已载入 '+old.digest.slice(0,12)+' 供比较；可撤销或校验后发布。';render();
      } catch(error){note=error.message;render();}
    };
    review.append(archive,group('wr-tools',button('导出已发布版本',async()=>{
      try {
        const sceneName=ui.name;
        if (version!==ctx.version) {version=ctx.version;saved=clone(ctx.data);}
        const release=await manifest(sceneName,sourceOf(saved[sceneName]));
        const link=el('a'), blob=new Blob([JSON.stringify(release,null,2)],{type:'application/json'});
        link.href=URL.createObjectURL(blob);link.download=release.scene+'-'+release.digest.slice(0,12)+'.json';
        link.click();setTimeout(()=>URL.revokeObjectURL(link.href),1000);
      } catch(error){note=error.message;render();}
    }),button('载入旧版对照',()=>archive.click())));
    for (const name of changed) {
      for (const [key,label] of [['resourceAreas','区域'],['resourceTemplates','模板']]) {
        const a=saved[name]?.[key] ?? {}, b=ctx.data[name][key] ?? {};
        for (const k of new Set([...Object.keys(a),...Object.keys(b)])) {
          if (JSON.stringify(a[k])!==JSON.stringify(b[k])) {review.append(el('small',name+' / '+label+' '+(b[k]?.name ?? a[k]?.name)+' · '+k));}
        }
      }
      const before=new Map((saved[name]?.spawns ?? []).filter(resource).map(p=>[p.key,p]));
      const after=new Map((ctx.data[name].spawns ?? []).filter(resource).map(p=>[p.key,p]));
      for (const key of new Set([...before.keys(),...after.keys()])) {
        const a=before.get(key), b=after.get(key);
        if (JSON.stringify(a)===JSON.stringify(b)) {continue;}
        const pos=p=>p?'('+p.x+', '+p.y+')':'∅';
        review.append(el('small',name+' / '+key+'　'+pos(a)+' → '+pos(b)));
      }
    }
    if (note) {review.append(el('output',note));}
    panel.append(review);
  }
  render();
}
