<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as T from 'three'
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js'
import { mergeGeometries } from 'three/examples/jsm/utils/BufferGeometryUtils.js'
import type { HeliumSample } from '../designTools/helium'
import {model as displayModel, type Plan} from '../designTools/heliumDisplay'
import type { HeliumFlow, PipeState } from './HeliumScene.vue'

const props=defineProps<{study:Plan;frame:HeliumSample;state:(key:keyof HeliumFlow,index?:number)=>PipeState;
  direction:(key:keyof HeliumFlow)=>number;indices:number[];active:boolean;gasInPart:boolean;opening:number}>()
const emit=defineEmits<{unavailable:[]}>()
type Branch=keyof HeliumFlow
type Point=[number,number,number]
const host=ref<HTMLDivElement>()
const showTags=ref(true)
const scene=new T.Scene()
const model=new T.Group()
const camera=new T.OrthographicCamera(-1,1,1,-1,.01,100)
type Tag={label:string;key:Branch;index?:number}
const tags=ref<(Tag & {x:number;y:number})[]>([])
const anchors:(Tag & {pos:T.Vector3})[]=[]
const rowDepth=2.2
let renderer:T.WebGLRenderer|undefined
let controls:OrbitControls|undefined
let resize:ResizeObserver|undefined
let pending=0
let reposition=true
const colors:Record<PipeState,number>={air:0x06b58b,he:0x2787f8,nitrogen:0x9456dc,aux:0xff9624,off:0xa2b1bc}
const changes:((t:number)=>void)[]=[]
const vector=(p:Point)=>new T.Vector3(...p)

function release(){
  const geometries = new Set<T.BufferGeometry>()
  const materials = new Set<T.Material>()
  model.traverse(obj=>{
    if (obj instanceof T.Mesh) {
      geometries.add(obj.geometry)
      materials.add(obj.material)
    }
  })
  geometries.forEach(g=>g.dispose())
  materials.forEach(m=>m.dispose())
  model.clear()
  changes.length=anchors.length=0
}
function rebuild(){
  if(!renderer) return
  release()
  const s=props.study
  const surface=(color:number)=>new T.MeshPhongMaterial({color,shininess:48,specular:0x5e6f78})
  const steel=surface(0xb4c6d1), edge=surface(0x405766), ivory=surface(0xe1ebed), blue=surface(0x2a669e)
  const dark=surface(0x192d3a), green=surface(0x037568), copper=surface(0xe79d50), light=surface(0xf6faff)
  const glass=new T.MeshPhongMaterial({color:0x9ad5e7,transparent:true,opacity:.23,depthWrite:false,side:T.DoubleSide,shininess:85})
  const lid=new T.Group()
  const cube=new T.BoxGeometry(), round=new T.CylinderGeometry(1,1,1,24), sphere=new T.SphereGeometry(1,10,8)
  function place(geo:T.BufferGeometry,position:Point,scale:Point,mat:T.Material,parent=model) {
    const mesh=new T.Mesh(geo,mat)
    mesh.position.set(...position)
    mesh.scale.set(...scale)
    parent.add(mesh)
    return mesh
  }
  const box=(p:Point,size:Point,m:T.Material,g=model)=>place(cube,p,size,m,g)
  const cylinder=(p:Point,r:number,h:number,m:T.Material,g=model)=>place(round,p,[r,h,r],m,g)
  function pipeBetween(a:Point,b:Point,r:number,m:T.Material) {
    const u=vector(a),v=vector(b),delta=v.clone().sub(u)
    const tube=cylinder([0,0,0],r,delta.length(),m)
    tube.position.lerpVectors(u,v,.5)
    tube.quaternion.setFromUnitVectors(new T.Vector3(0,1,0),delta.normalize())
    return tube
  }
  function tag(key:Branch,label:string,x:number,y:number,z:number,index?:number) {
    anchors.push({key,label,pos:new T.Vector3(x,y,z),index})
  }
  // Keep pipes tied to their actual endpoints. Valve handles, moving markers and the schematic use one clock.
  const moving=new Set<T.Object3D>()
  function pipe(key:Branch,points:Point[],valveSegment=-1,r=.076,index?:number) {
    const mat=surface(colors.off)
    const path=new T.CurvePath<T.Vector3>()
    let handle:T.Mesh|undefined
    let valveAxis:'x'|'y'|'z'='x'
    for(let n=1;n<points.length;n++) {
      const a=points[n-1],b=points[n]
      const segment=new T.LineCurve3(vector(a),vector(b))
      path.add(segment)
      pipeBetween(a,b,r,mat)
      if(n!==points.length-1) place(sphere,b,[r,r,r],mat)
      if(n-1===valveSegment) {
        const pos=segment.getPoint(.5)
        const valve=cylinder(pos.toArray(),r+.075,.32,edge)
        valve.quaternion.setFromUnitVectors(new T.Vector3(0,1,0),segment.getTangent(.5))
        const vertical=a[1]!==b[1]
        valveAxis=vertical?'y':a[2]!==b[2]?'z':'x'
        handle=box([pos.x,pos.y+(vertical?0:r+.12),pos.z+(vertical?r+.12:0)],[.31,.095,.13],mat)
        moving.add(handle)
      }
    }
    const length=path.getLength()
    const beads=Array.from({length:Math.max(1,Math.round(length/.72))},()=>{
      const dot=place(sphere,points[0],[r*1.13,r*1.13,r*1.13],light)
      moving.add(dot)
      return dot
    })
    changes.push(t=>{
      const state=props.state(key,index),on=state!=='off'
      mat.color.setHex(colors[state])
      mat.emissive.copy(mat.color).multiplyScalar(on?.18:0)
      if(handle){
        // The open handle is parallel to its pipe, including the vertical air inlets.
        const alongDepth=valveAxis==='z'?on:valveAxis==='x' && !on
        handle.rotation.set(0,alongDepth?Math.PI/2:0,valveAxis==='y' && on?Math.PI/2:0)
      }
      for(const [i,dot] of beads.entries()) {
        dot.visible=on
        if(on){
          const f=(i/beads.length+t*1.36/length)%1
          path.getPoint(props.direction(key)<0?1-f:f,dot.position)
        }
      }
    })
  }

  // Vacuum chamber. Scale the envelope within a fixed equipment footprint to keep the diagram legible.
  const x=-1.7, cylindrical=s.shape==='圆柱', direct=s.shape==='直接输入'
  const ratio=direct?1:Math.min(1.35,Math.max(.7,Number(s.height)/(cylindrical?+s.diameter:+s.length)*1.45))
  const a=cylindrical?1.4:1.6,d=cylindrical?a:direct?1.25:Math.min(1.55,Math.max(.9,+s.width/+s.length*1.6))
  const h=1.2+ratio,top=h+.27,mid=.27+h*.5
  box([x,.12,0],[2*a+.35,.22,2*d+.35],edge)
  if(cylindrical){
    cylinder([x,mid,0],a,h,glass)
    cylinder([x,.28,0],a+.07,.15,steel)
    cylinder([x,top,0],a+.08,.18,steel,lid)
    cylinder([x,top+.1,0],a-.18,.07,ivory,lid)
    for(let i=0;i<14;i++){
      const angle=i*Math.PI/7
      cylinder([x+a*Math.cos(angle),top+.10,a*Math.sin(angle)],.045,.09,edge,lid)
    }
  } else {
    box([x,mid,0],[2*a,h,2*d],glass)
    box([x,.28,0],[2*a+.12,.18,2*d+.12],steel)
    box([x,top,0],[2*a+.17,.18,2*d+.17],steel,lid)
    box([x,top+.1,0],[2*a-.22,.07,2*d-.22],ivory,lid)
    for(const i of [-1,1])for(const j of [-1,1]){
      box([x+i*a,mid,j*d],[.1,h,.1],steel)
      cylinder([x+i*(a-.04),top+.11,j*(d-.04)],.055,.09,edge,lid)
    }
  }
  for(const sign of [-1,1]){
    box([x,top+.28,sign*d*.55],[.78,.1,.11],edge,lid)
    for(const side of [-1,1])box([x+.34*side,top+.2,sign*d*.55],[.1,.19,.11],edge,lid)
    box([x+.49*sign,(mid+.18)/2,0],[.22,mid-.59,.51],edge)
  }
  const work=surface(0x7195ae)
  cylinder([x,mid,0],.48,1.62,work).rotation.z=Math.PI/2
  for(const i of [-1,1])cylinder([x+i*.69,mid,0],.56,.09,steel).rotation.z=Math.PI/2
  model.add(lid)
  changes.push(()=>{
    lid.position.y=.65*props.opening
    work.color.setHex(props.gasInPart?0x288aff:0x7195ae)
  })
  tag('stub','工件'+(+s.quantity>1?' ×'+s.quantity:''),x,mid,0)
  function airInlet(key:'vent'|'partVent',px:number,y:number,outlet:number,title:string) {
    pipe(key,[[px,y,0],[px,outlet,0]],0)
    cylinder([px,y-.08,0],.15,.16,edge)
    cylinder([px,y,0],.17,.045,steel)
    tag(key,title,px,y+.31,0)
  }
  airInlet('vent',x-.77,3.96,top-.05,'箱体复压')
  const nitrogen=surface(colors.nitrogen)
  const particles=Array.from({length:7},()=>{
    const obj=place(sphere,[0,0,0],[.06,.06,.06],blue)
    moving.add(obj)
    return obj
  })
  const sweep=Array.from({length:8},()=>{
    const obj=place(sphere,[0,0,0],[.068,.068,.068],nitrogen)
    moving.add(obj)
    return obj
  })
  changes.push(t=>{
    particles.forEach((obj,i)=>{
      obj.visible=props.state('leak')==='he'
      const b=(t+i/7)%1
      obj.position.set(x+.81+.48*b,mid+.5*b*Math.sin(7*i),.41*b*Math.cos(3*i))
    })
    sweep.forEach((obj,i)=>{
      obj.visible=props.frame.purging
      if(!obj.visible)return
      const b=(t*.78+i/sweep.length)%1
      obj.position.set(x+a*b,mid+.44+.29*Math.sin(Math.PI*b),-d+(d-.52)*b)
    })
  })

  // Rotary vane / Roots pump with motor, cooling fins, bearing end plates and isolation feet.
  function pump(key:Branch,px:number,pz:number,title:string,index?:number) {
    const roots=key==='roots', color=roots?green:blue
    box([px,.105,pz],[1.97,.17,1],edge)
    for(const sign of [-1,1])box([px+.66*sign,.23,pz],[.27,.13,.68],steel)
    box([px-.39,.63,pz],[1.05,.82,.86],color)
    box([px-.39,1.06,pz],[.94,.08,.92],steel)
    for(const sign of (roots?[-1,1]:[0])){
      const bx=px-.39+.226*sign
      cylinder([bx,.64,pz+.45],roots?.217:.34,.09,ivory).rotation.x=Math.PI/2
      cylinder([bx,.64,pz+.51],roots?.13:.195,.06,edge).rotation.x=Math.PI/2
      const rotor=box([bx,.64,pz+.56],[roots?.184:.29,.049,.04],light)
      moving.add(rotor)
      changes.push(t=>{rotor.rotation.z=props.state(key,index)!=='off'?t*(sign||1)*4:0})
    }
    cylinder([px+.54,.63,pz],.36,.83,edge).rotation.z=Math.PI/2
    for(let n=0;n<7;n++)cylinder([px+.27+.087*n,.63,pz],.387,.036,steel).rotation.z=Math.PI/2
    box([px+.53,1,pz],[.31,.18,.32],edge)
    tag(key,title,px,1.43,pz,index)
  }
  const rear=-2.22,front=2.25,main=2.10,back=5.36
  const parallel=s.connection==='箱侧并抽',shared=s.mainConnection==='共用主抽阀'
  const pipeRadius=(diameter:string)=>Math.min(.14,Math.max(.07,Math.sqrt(+diameter/100)*.12))
  const header=.32,level=mid+.44
  if(shared){
    const end=rear-(props.indices.length-1)*rowDepth
    pipe('main',[[x+a-.2,level,-.52],[header,level,-.52],[header,level,-1.8],[header,level,end]],1,pipeRadius(s.mainDiameter))
  }
  // Visible rows are a window into the complete circuit. Use the original group index for every valve and rotor.
  props.indices.forEach((index,i)=>{
    const group=s.pumpGroups[index],boosted=group.wau!=='无'
    const r=pipeRadius(group.mainDiameter),z=rear-i*rowDepth,port=-.34-i*.20
    const tap=shared?header:1.04-i*.3
    const title=s.pumpGroups.length>1?(index+1)+'组 · ':''
    const inlet:Point=[tap,level,z],tee:Point=[tap,.65,z]
    const start:Point[]=shared?[]:[[x+a-.42,level,port],[tap,level,port]]
    pipe('main',[...start,inlet,tee],shared?-1:1,r,index)
    pump('main',back,z,title+displayModel(group,'sv'),index)
    if(boosted) {
      pump('roots',main,z,title+displayModel(group,'wau'),index)
      pipe('roots',[tee,[main-.86,.65,z]],-1,r,index)
      pipe('roots',[[main+.84,.65,z],[3.64,.65,z]],-1,r,index)
      pipe('bypass',[tee,[tap,.65,z-.66],[3.64,.65,z-.66],[3.64,.65,z]],1,.083,index)
    }
    pipe('main',[[boosted?3.64:tap,.65,z],[back-.86,.65,z]],-1,r,index)
  })
  box([main,.54,0],[1.88,.96,.95],ivory)
  box([main,.11,0],[1.99,.19,1.04],edge)
  box([main,.62,.49],[1.71,.64,.06],dark)
  const display=surface(colors.air)
  box([main-.28,.62,.53],[.89,.43,.025],display)
  changes.push(()=>display.color.setHex(colors[props.state('test')]))
  for(let n=0;n<4;n++)box([main+.55,.47+.09*n,.53],[.34,.032,.025],steel)
  cylinder([main,1.18,0],.38,.37,steel)
  cylinder([main,1.38,0],.43,.08,edge)
  tag('test',displayModel(s,'detector'),main,1.72,0)
  pipe('test',[[x+a-.08,mid,.06],[main-.96,mid,.06],[main-.96,.7,.06],[main-.82,.7,.06]],0)
  pump('fore',back,0,'仪器前级 '+displayModel(s,'backing'))
  pipe('fore',[[main+.85,.63,0],[back-.85,.63,0]])
  if(s.holding!=='无'){
    const px=parallel?main:back
    pump('hold',px,front,s.connection+' '+displayModel(s,'holding'))
    pipe('hold',parallel?[[x+a-.27,mid-.43,.65],[.42,mid-.43,.65],[.42,mid-.43,front],[.42,.63,front],[px-.84,.63,front]]
      :[[3.73,.63,0],[3.73,.63,front],[px-.84,.63,front]],parallel?1:0)
  }
  const tank=-6.12,tee=-4.32
  function bottle(key:'fill'|'purge',px:number,pz:number,material:T.Material,title:string) {
    cylinder([px,1.16,pz],.36,2.16,material)
    place(sphere,[px,2.24,pz],[.36,.24,.36],material)
    for(const y of [.12,1.69])cylinder([px,y,pz],.375,.091,steel)
    cylinder([px,2.52,pz],.14,.26,copper)
    tag(key,title,px,2.94,pz)
  }
  bottle('fill',tank,rear,blue,'He '+s.concentration+'%')
  const purgeX=x+1.16,purgeZ=rear-.45
  bottle('purge',purgeX,purgeZ,nitrogen,'N₂ 清扫')
  pipe('purge',[[purgeX,2.53,purgeZ],[x,2.53,purgeZ],[x,mid+.44,purgeZ],[x,mid+.44,-d+.02]],0)
  pump('part',tank,0,'工件预抽')
  pump('return',tank,front,'氦回收')
  pipe('fill',[[tank,2.53,rear],[tee,2.53,rear],[tee,mid,rear],[tee,mid,0]],0)
  airInlet('partVent',tee,3.35,mid,'工件复压')
  pipe('stub',[[tee,mid,0],[x-.81,mid,0]])
  pipe('part',[[tee,mid,0],[tee,.63,0],[tank+.88,.63,0]],0)
  pipe('return',[[tee,mid,0],[tee,mid,front],[tee,.63,front],[tank+.88,.63,front]],0)

  // Merge rigid pieces sharing the same finish. Keep valves and moving elements independent.
  const batches=new Map<T.Material,T.BufferGeometry[]>()
  for (const obj of [...model.children]) {
    if(!(obj instanceof T.Mesh) || moving.has(obj) || obj.material===glass)continue
    obj.updateMatrix()
    const group=batches.get(obj.material)??[]
    group.push(obj.geometry.clone().applyMatrix4(obj.matrix))
    batches.set(obj.material,group)
    model.remove(obj)
  }
  batches.forEach((pieces,mat)=>{
    model.add(new T.Mesh(mergeGeometries(pieces),mat))
    pieces.forEach(g=>g.dispose())
  })
  reposition=true
  schedule()
}

function projectLabels(){
  const element=host.value
  if(!element)return
  const w=element.clientWidth,h=element.clientHeight
  const visible:typeof tags.value=[]
  const tagWidth=(a:Tag)=>Math.min(105,a.label.replace(/[^\x00-\x7f]/g,'xx').length*6.5)+22+(a.key==='roots'?25:0)
  for(const a of anchors) {
    const p=a.pos.clone().project(camera)
    if(Math.abs(p.x)>1 || Math.abs(p.y)>1)continue
    const half=tagWidth(a)/2
    const x=Math.max(half,Math.min(w-half,(p.x+1)*w/2))
    const center=Math.max(14,Math.min(h-14,(1-p.y)*h/2))
    const choices=['vent','purge','partVent'].includes(a.key)?[center,center-24,center+24]:[center]
    const y=choices.find(y=>y>=14 && y<=h-14 && !visible.some(b=>Math.abs(b.x-x)<half+tagWidth(b)/2 && Math.abs(b.y-y)<23))
    if(y!==undefined)visible.push({label:a.label,key:a.key,index:a.index,x,y})
  }
  tags.value=visible
}
function schedule(){
  if (!props.active || pending || !renderer)return
  pending=requestAnimationFrame(()=>{
    pending=0
    if(!props.active || !renderer)return
    changes.forEach(update=>update(props.frame.time))
    renderer.render(scene,camera)
    if(reposition){projectLabels();reposition=false}
  })
}
function fit(){
  const w=host.value?.clientWidth,h=host.value?.clientHeight
  if(!w||!h||!renderer)return
  const scale=Math.max(3.75+.66*(props.indices.length-1),8.2*h/w)
  Object.assign(camera,{left:-scale*w/h,right:scale*w/h,top:scale,bottom:-scale})
  camera.updateProjectionMatrix()
  renderer.setSize(w,h)
  reposition=true
  schedule()
}
function home(){
  const shift=-rowDepth*(props.indices.length-1)/2
  camera.position.set(3.5,16.5,21+shift)
  camera.zoom=1
  controls?.target.set(-.25,1.45,shift)
  controls?.update()
  fit()
}
function fallback(){emit('unavailable')}
onMounted(()=>{
  if(!host.value)return
  try {
    const canvas=document.createElement('canvas')
    const context=canvas.getContext('webgl2',{alpha:true,antialias:true})
    if(!context){fallback();return}
    renderer=new T.WebGLRenderer({canvas,context,alpha:true,antialias:true})
    renderer.setPixelRatio(Math.min(devicePixelRatio,2))
    canvas.addEventListener('webglcontextlost',fallback)
    host.value.prepend(canvas)
    controls=new OrbitControls(camera,canvas)
    controls.enablePan=false
    controls.minZoom=.65
    controls.maxZoom=4
    controls.addEventListener('change',()=>{reposition=true;schedule()})
    const key=new T.DirectionalLight(0xffffff,2.0)
    key.position.set(4,8,5)
    const rim=new T.DirectionalLight(0xcceaff,1.55)
    rim.position.set(-4,5,-3)
    scene.add(new T.HemisphereLight(0xecf8ff,0xacc8db,1.43),key,rim,model)
    rebuild()
    home()
    resize=new ResizeObserver(fit)
    resize.observe(host.value)
  }catch{fallback()}
})
watch(()=>props.frame,schedule)
watch(()=>props.active,on=>{if(on)fit()},{flush:'post'})
watch(()=>{
  const s=props.study
  return [s.shape,s.length,s.width,s.height,s.diameter,s.quantity,s.mainConnection,s.mainDiameter,s.backing,
    s.holding,s.connection,s.detector,s.concentration,s.detectorName,s.holdingName,s.backingName,
    ...props.indices.flatMap(i=>{const g=s.pumpGroups[i];return [i,g.sv,g.wau,g.svName,g.wauName,g.mainDiameter]})]
},rebuild)
watch(()=>props.indices.length,home,{flush:'post'})
onBeforeUnmount(()=>{
  resize?.disconnect()
  cancelAnimationFrame(pending)
  controls?.dispose()
  release()
  renderer?.domElement.removeEventListener('webglcontextlost',fallback)
  renderer?.dispose()
  renderer?.forceContextLoss()
  renderer?.domElement.remove()
})
</script>

<template>
  <div class="he-assembly">
    <div class="he-assembly-actions">
      <span>拖动旋转 · 滚轮缩放</span>
      <label><input v-model="showTags" type="checkbox">设备名称</label>
      <button type="button" class="pdm-secondary-action" @click="home">复位视角</button>
    </div>
    <div ref="host" class="he-viewport" :style="{'--extra':(indices.length-1)*54+'px'}" aria-label="真空箱及泵组的三维气路模型">
      <template v-if="showTags">
        <span v-for="tag in tags" :key="tag.key+(tag.index??'')" class="he-tag" :style="{left:tag.x+'px',top:tag.y+'px'}">
          <i :class="state(tag.key,tag.index)"/><span>{{tag.label}}</span>
          <b v-if="tag.key==='roots' && state('bypass',tag.index)==='air'">旁通</b>
        </span>
      </template>
    </div>
  </div>
</template>

<style scoped>
.he-assembly{background:radial-gradient(ellipse at center,var(--pdm-surface),var(--pdm-surface-muted))}
.he-assembly-actions {display:flex;flex-wrap:wrap;align-items:center;justify-content:flex-end;gap:6px 12px;padding:6px 8px 0}
.he-assembly-actions span{margin-right:auto;color:var(--pdm-text-soft);font-size:var(--pdm-font-size-caption)}
.he-assembly-actions label{display:inline-flex;gap:4px;align-items:center}
.he-viewport{height:calc(clamp(270px,33vh,440px) + var(--extra));position:relative;overflow:hidden;min-width:0}
.he-viewport :deep(canvas){display:block;touch-action:none;cursor:grab}
.he-viewport :deep(canvas:active){cursor:grabbing}
.he-tag{position:absolute;display:flex;align-items:center;gap:4px;pointer-events:none;white-space:nowrap;
  font-size:var(--pdm-font-size-caption);color:var(--pdm-text);padding:2px 5px;border-radius:5px;
  background:color-mix(in srgb,var(--pdm-surface) 90%,transparent);transform:translate(-50%,-50%)}
.he-tag i{width:6px;height:6px;border-radius:50%;background:var(--edge)}
.he-tag span{max-width:105px;overflow:hidden;text-overflow:ellipsis}
.he-tag .he{background:var(--he)}
.he-tag .nitrogen{background:var(--nitrogen)}
.he-tag .air{background:#06b58b}
.he-tag .aux{background:#ff9624}
</style>
