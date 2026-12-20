<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as T from 'three'
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js'
import { SVGRenderer } from 'three/examples/jsm/renderers/SVGRenderer.js'
import { isDemand } from '../designTools/motionDemand'
import { activeAxes, fmt, startOf, titleOf, type Axis, type Frame, type MotionResult, type MotionStudy } from '../designTools/motion'
import { geometryKey, mechanism, type Part, type Picked } from './motionMechanism'

const props=defineProps<{study:MotionStudy; result?:MotionResult; axis:Axis; frame?:Frame; active:boolean; expanded:boolean}>()
const emit=defineEmits<{select:[axis:Axis]}>()
const viewport=ref<HTMLElement>()
const selected=ref<Picked>()
const fallback=ref(false)
const caption=computed(()=>{
  if(!selected.value)return ''
  const {axis,part}=selected.value, a=props.study.axes[axis], result=props.result?.byAxis[axis]
  const stage=props.frame&&props.result?.stages[props.frame.stage]
  const named=(p:typeof a.gear)=>isDemand(props.study)?'':titleOf(p)+' · '
  const details:Record<Part,string>={
    actuator:(axis==='Z'?'出杆滑台式电缸 · ':'')+(a.actuator.kind==='belt'?'同步带':'滚珠丝杠')+' · '+named(a.actuator)+'行程 '+fmt(props.study.axes[axis].stroke)+' mm',
    gear:'减速机 · '+named(a.gear)+'减速比 '+fmt(a.gear?.params.ratio??1)+' ∶ 1',
    motor:'电机 · '+(result ? named(a.motor)+'最高转速 '+fmt(result.rpm,1)+' rpm · 工况峰值 '+fmt(result.peak,3)+' N·m（未计安全系数）' : titleOf(a.motor)),
    guide:'导轨 · 行程 '+fmt(props.study.axes[axis].stroke)+' mm',
    bridge:'横梁 · '+(props.study.mode.startsWith('双列')?'跨距 '+fmt(props.study.span)+' mm':'单列支承'),
    slide:(axis==='Y'?'前向安装滑块':'滑台')+(result?' · 总移动质量 '+fmt(result.mass)+' kg':''),
    payload:'末端 · 夹具 '+fmt(props.study.tool)+' kg · 当前工件 '+fmt(stage?.loaded?props.study.payload:0)+' kg',
    gripper:'夹爪 · 安装在滑台底部端面 · '+(stage?.loaded?'夹持':'张开'),
    shaft:'同步轴 · 机械联动 · 跨距 '+fmt(props.study.span)+' mm',
  }
  return axis+' 轴 · '+details[part]
})
const scene=new T.Scene()
const camera=new T.OrthographicCamera(-1,1,1,-1,.01,150)
const ray=new T.Raycaster()
const views=['轴测','正视','俯视','侧视'] as const
type View=typeof views[number]
let model:ReturnType<typeof mechanism>|undefined
let renderer:T.WebGLRenderer|SVGRenderer|undefined,controls:OrbitControls|undefined
let pending=0, observer:ResizeObserver|undefined
let down:T.Vector2|undefined
const dims=new T.Vector3(),target=new T.Vector3()
function draw(){
  if(pending||!props.active||!model||!renderer)return
  pending=requestAnimationFrame(()=>{
    pending=0
    if(!renderer||!model||!props.active)return
    const f=props.frame
    if(f){
      const {X,Y,Z}=f.axes
      model.pose({X:X.position,Y:Y.position,Z:Z.position},!!props.result?.stages[f.stage]?.loaded)
    }else model.pose(startOf(props.study),false)
    renderer.render(scene,camera)
  })
}
function fit(){
  const w=viewport.value?.clientWidth,h=viewport.value?.clientHeight
  if(!w||!h||!model||!renderer)return
  camera.updateMatrixWorld()
  const edge=.55*Math.max(dims.y,dims.x*h/w)
  Object.assign(camera,{top:edge,bottom:-edge,left:-edge*w/h,right:edge*w/h})
  camera.updateProjectionMatrix()
  renderer.setSize(w,h)
  draw()
}
function view(key:View){
  if(!controls||!model)return
  const axes=activeAxes(props.study)
  const flat=axes.length===1&&axes[0]==='X'
  const hasY=axes.includes('Y')
  const angles:Record<View,[number,number,number]>={
    轴测:hasY?[2.5,2.3,2]:flat?[.6,1.45,3]:[1.45,1.32,3.1],
    正视:hasY?[1,0,0]:[0,0,1], 俯视:[0,1,.00001], 侧视:hasY?[0,0,1]:[1,0,0],
  }
  controls.target.copy(target)
  camera.zoom=1
  camera.position.set(...angles[key]).normalize().multiplyScalar(35).add(target)
  controls.update()
  const projection=model.projectedBounds(camera.quaternion)
  projection.getSize(dims)
  const center=projection.getCenter(new T.Vector3()).applyQuaternion(camera.quaternion)
  camera.position.add(center).sub(target)
  controls.target.copy(center)
  controls.update()
  fit()
}
function zoom(factor:number){
  if(!controls)return
  camera.zoom=T.MathUtils.clamp(camera.zoom*factor,controls.minZoom,controls.maxZoom)
  camera.updateProjectionMatrix()
  draw()
}
function rebuild(){
  if(!renderer)return
  selected.value=undefined
  if(model){scene.remove(model.root);model.dispose()}
  model=mechanism(props.study,fallback.value)
  scene.add(model.root)
  model.bounds.getCenter(target)
  view('轴测')
}
function pick(e:PointerEvent){
  if(!down||!model||!viewport.value||down.distanceTo(new T.Vector2(e.clientX,e.clientY))>5)return
  down=undefined
  const b=viewport.value.getBoundingClientRect()
  ray.setFromCamera(new T.Vector2((e.clientX-b.left)*2/b.width-1,1-(e.clientY-b.top)*2/b.height),camera)
  const hit=ray.intersectObject(model.root,true).find(i=>i.object.visible)
  const part=hit?.object.parent?.userData as Picked|undefined
  selected.value=part
  if(part)emit('select',part.axis)
}
function dispose(){
  cancelAnimationFrame(pending)
  pending=0
  controls?.dispose()
  if(model){scene.remove(model.root);model.dispose();model=undefined}
  if(renderer instanceof T.WebGLRenderer){
    renderer.domElement.removeEventListener('webglcontextlost',useSvg)
    renderer.dispose()
    renderer.forceContextLoss()
  }
  renderer?.domElement.remove()
  renderer=undefined
}
function install(out:T.WebGLRenderer|SVGRenderer){
  if(!viewport.value)return
  renderer=out
  viewport.value.prepend(out.domElement)
  controls=new OrbitControls(camera,out.domElement)
  controls.enablePan=false
  controls.minZoom=.5
  controls.maxZoom=5
  controls.addEventListener('change',draw)
  rebuild()
}
function useSvg(){
  dispose()
  fallback.value=true
  // SVGRenderer 不应用材质的物理光照归一化，沿用 WebGL 灯光会导致铝型材过曝。
  for(const light of scene.children){
    if(light instanceof T.AmbientLight)light.color.multiplyScalar(.4)
    if(light instanceof T.DirectionalLight)light.intensity/=Math.PI
  }
  const svg=new SVGRenderer()
  svg.setPrecision(2)
  install(svg)
}
onMounted(()=>{
  if(!viewport.value)return
  const main=new T.DirectionalLight(0xffffff,1.84)
  main.position.set(3,8,4)
  const rim=new T.DirectionalLight(0xe4f1ff,1.16)
  rim.position.set(-5,4,-4)
  scene.add(new T.AmbientLight(0xeaf3ff,1.13),main,rim)
  const canvas=document.createElement('canvas')
  let webgl:T.WebGLRenderer|undefined
  try{
    const context=canvas.getContext('webgl2',{alpha:true,antialias:true})
    if(context)webgl=new T.WebGLRenderer({canvas,context,alpha:true,antialias:true})
  }catch{ /* 图形驱动不可用时由矢量渲染器绘制同一机构。 */ }
  if(webgl){
    webgl.setPixelRatio(Math.min(2,devicePixelRatio))
    canvas.addEventListener('webglcontextlost',useSvg)
    install(webgl)
  }else useSvg()
  observer=new ResizeObserver(fit)
  observer.observe(viewport.value)
})
watch(()=>props.frame,draw)
watch(()=>props.active,v=>{if(v)fit()},{flush:'post'})
watch(()=>props.axis,a=>{if(a!==selected.value?.axis)selected.value=undefined})
watch([()=>props.study,()=>geometryKey(props.study)],rebuild)
onBeforeUnmount(()=>{observer?.disconnect();dispose()})
</script>
<template>
  <div class="mo-assembly">
    <div class="gs-line mo-camera">
      <small>{{fallback?'矢量渲染 · ':''}}拖动旋转 · 滚轮缩放</small>
      <button v-for="key in views" :key="key" class="pdm-text-action" :title="key==='轴测'?'复位视角':key+'图'" @click="view(key)">{{key}}</button>
      <button class="pdm-text-action" aria-label="缩小视图" @click="zoom(.8)">−</button>
      <button class="pdm-text-action" aria-label="放大视图" @click="zoom(1.25)">＋</button>
    </div>
    <div ref="viewport" class="mo-viewport" :class="{large:expanded}" role="img" :aria-label="study.mode+' · '+study.drive+'三维机构'"
      @pointerdown="down=new T.Vector2($event.clientX,$event.clientY)" @pointercancel="down=undefined" @pointerup="pick"/>
    <div class="mo-caption" aria-live="polite">
      <span v-if="caption">{{caption}}</span>
      <small v-else>点击部件查看参数 · 机构示意，非等比例</small>
      <button v-if="caption" aria-label="关闭部件信息" class="pdm-text-action" @click="selected=undefined">×</button>
    </div>
  </div>
</template>
<style scoped>
.mo-assembly{border-radius:12px;overflow:hidden;min-width:0;background:radial-gradient(ellipse at center,var(--pdm-surface),var(--pdm-surface-muted))}
.mo-assembly .mo-camera{gap:3px;padding:4px 9px;justify-content:flex-end}
.mo-camera small{margin-right:auto;color:var(--pdm-text-soft)}
.mo-assembly .pdm-text-action{width:auto;min-width:28px;height:26px;padding:0 6px}
.mo-viewport{height:clamp(184px,22vh,260px);min-width:0;touch-action:none;cursor:grab}
.mo-viewport.large{height:clamp(220px,33vh,370px)}
.mo-viewport:active{cursor:grabbing}
.mo-viewport :deep(canvas),.mo-viewport :deep(svg){display:block;touch-action:none;background:transparent!important}
.mo-viewport :deep(svg path){pointer-events:none}
.mo-caption{display:flex;align-items:center;justify-content:center;gap:6px;min-height:29px;padding:2px 8px;text-align:center;overflow-wrap:anywhere}
.mo-caption small{color:var(--pdm-text-soft)}
</style>
