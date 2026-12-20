<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import * as THREE from 'three'
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js'
import { SVGRenderer } from 'three/examples/jsm/renderers/SVGRenderer.js'
import type { Geometry } from '../designTools/pressFit'

const props = defineProps<{ geometry: Geometry; ratio: number; active: boolean }>()
const host = ref<HTMLDivElement>()
const cut = ref(true)
const unavailable = ref(false)
const scene = new THREE.Scene()
const camera = new THREE.OrthographicCamera(-1,1,1,-1,0.01,100)
const parts = new THREE.Group()
const shaft = new THREE.Group()
let renderer: THREE.WebGLRenderer | SVGRenderer | undefined
let controls: OrbitControls | undefined
let resize: ResizeObserver | undefined
let travel = 1
let pending = 0
let span = 1
let cpu = false

// Local Z is the insertion axis. The two radial walls close the cut face and the bore is a true through hole.
function tube(outer: number, inner: number, length: number, section: boolean, color: number) {
  const shape = new THREE.Shape()
  if (section) {
    shape.absarc(0,0,outer,Math.PI,2.5*Math.PI,false)
    shape.lineTo(0,inner)
    shape.absarc(0,0,inner,2.5*Math.PI,Math.PI,true)
    shape.closePath()
  } else {
    shape.absarc(0,0,outer,0,2*Math.PI,false)
    if (inner > 0) {
      const bore = new THREE.Path()
      bore.absarc(0,0,inner,0,2*Math.PI,true)
      shape.holes.push(bore)
    }
  }
  const geometry = new THREE.ExtrudeGeometry(shape, { depth:length, bevelEnabled:false, curveSegments:cpu?20:52 })
  const skin = new THREE.MeshPhongMaterial({ color, shininess:42, specular:0x405266 })
  const mesh = new THREE.Mesh(geometry, skin)
  const edge = new THREE.LineSegments(new THREE.EdgesGeometry(geometry, 24), new THREE.LineBasicMaterial({ color:0x39576b, opacity:.68, transparent:true }))
  mesh.add(edge)
  return mesh
}
function releaseParts() {
  parts.traverse(o => {
    if (o instanceof THREE.Mesh || o instanceof THREE.LineSegments) {
      o.geometry.dispose()
      o.material.dispose()
    }
  })
  shaft.clear()
  parts.clear()
}
function rebuild() {
  releaseParts()
  const {d, D, inner, length} = props.geometry
  const scale = 1 / Math.max(D,length)
  const r = d * scale / 2, R = D * scale / 2
  travel = length * scale
  // The unmeasured free end is a schematic extension. Only the fitted length enters the calculation.
  const pinLength = travel + .68 * R
  const sleeve = tube(R,r,travel,cut.value,0x729bb3)
  const pin = tube(r,inner*scale/2,pinLength,false,0x76bfaf)
  pin.position.z = -pinLength
  shaft.add(pin)
  parts.add(sleeve,shaft)
  parts.rotation.y = Math.PI/2
  parts.position.x = (pinLength-travel)/2
  span = travel + pinLength
  fitCamera()
}
function home() {
  camera.position.set(3,2.3,5.6)
  camera.zoom = 1
  camera.lookAt(0,0,0)
  controls?.target.set(0,0,0)
  controls?.update()
  fitCamera()
}
function fitCamera() {
  const w = host.value?.clientWidth || 0, h = host.value?.clientHeight || 0
  if (!w || !h || !renderer) return
  const aspect = w / h
  const R = props.geometry.D / Math.max(props.geometry.D,props.geometry.length) / 2
  const half = Math.max((span*.47 + R*.58) / aspect, R + span*.12) * 1.14
  Object.assign(camera,{left:-half*aspect,right:half*aspect,top:half,bottom:-half})
  camera.updateProjectionMatrix()
  renderer.setSize(w,h)
  if (cpu) renderer.domElement.style.backgroundColor = 'transparent'
  schedule()
}
function schedule() {
  if (!renderer || !props.active || pending) return
  pending = requestAnimationFrame(() => {
    pending = 0
    if (!props.active) return
    shaft.position.z = travel * props.ratio
    renderer?.render(scene,camera)
    if (cpu && renderer) renderer.domElement.style.backgroundColor = 'transparent'
  })
}
onMounted(() => {
  if (!host.value) return
  try {
    const canvas = document.createElement('canvas')
    const context = canvas.getContext('webgl2',{alpha:true,antialias:true})
    if (context) {
      renderer = new THREE.WebGLRenderer({canvas,context,alpha:true,antialias:true})
      renderer.setPixelRatio(Math.min(devicePixelRatio,2))
    } else {
      cpu = true
      renderer = new SVGRenderer()
      renderer.setPrecision(2)
    }
    host.value.append(renderer.domElement)
    controls = new OrbitControls(camera,renderer.domElement)
    controls.enablePan = false
    controls.minZoom = .5
    controls.maxZoom = 5
    controls.addEventListener('change',schedule)
    const key = new THREE.DirectionalLight(0xffffff,2.3)
    key.position.set(4,7,3)
    const rim = new THREE.DirectionalLight(0xcbecff,1.5)
    rim.position.set(-3,2,-3)
    scene.add(new THREE.HemisphereLight(0xf6fbff,0xabc2d2,1.35),key,rim,parts)
    rebuild()
    home()
    resize = new ResizeObserver(fitCamera)
    resize.observe(host.value)
  } catch {
    unavailable.value = true
  }
})
watch([()=>props.geometry,cut],rebuild)
watch(()=>props.ratio,schedule)
watch(()=>props.active,v=>{if(v)fitCamera()},{flush:'post'})
onBeforeUnmount(()=>{
  resize?.disconnect()
  cancelAnimationFrame(pending)
  controls?.dispose()
  releaseParts()
  if (renderer instanceof THREE.WebGLRenderer) {
    renderer.dispose()
    renderer.forceContextLoss()
  }
  renderer?.domElement.remove()
})
</script>

<template>
  <section class="gs-panel pf-assembly">
    <div class="gs-line">
      <h3>三维装配</h3>
      <label><input v-model="cut" type="checkbox">剖切轴套</label>
      <button type="button" class="pdm-secondary-action" @click="home">复位视角</button>
    </div>
    <div v-if="unavailable" role="alert">当前设备无法绘制三维装配，请查看二维剖面或重试。</div>
    <div v-else ref="host" class="pf-viewport" aria-label="三维轴套装配模型，拖动旋转，滚轮缩放" />
    <small>拖动旋转 · 滚轮缩放 · 轴伸为示意，配合面按公称直径显示</small>
  </section>
</template>

<style scoped>
.pf-viewport{min-width:0;height:clamp(240px,31vh,380px);background:radial-gradient(ellipse at center,var(--pdm-surface),var(--pdm-surface-muted));border-radius:12px;overflow:hidden}
.pf-viewport :deep(:is(canvas,svg)){display:block;cursor:grab;touch-action:none}
.pf-viewport :deep(:active){cursor:grabbing}
</style>
