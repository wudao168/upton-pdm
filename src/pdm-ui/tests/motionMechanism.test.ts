import { describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import { Box3, Vector3, type Object3D } from 'three'
import MotionPlot, {motionPlots,type PlotKind} from '../src/components/MotionPlot.vue'
import { geometryKey, mechanism } from '../src/components/motionMechanism'
import { countMotors, demoUnit, makeSteps, modes, newMotion, setMode } from '../src/designTools/motion'
import { analyze } from '../src/designTools/motionSizing'

describe('直线运动三维机构',()=>{
  it('替换载荷、速度和铭牌时保持视角，几何变更时重建机构',()=>{
    const s=newMotion()
    let before=geometryKey(s)
    s.payload=0
    s.axes.X.speed+=100
    s.axes.X.motor.model='验收电机'
    s.angle+=5
    expect(geometryKey(s)).toBe(before)
    for(const edit of [
      ()=>s.span++,()=>s.drive='机械联动',()=>s.axes.Z.stroke++,()=>s.axes.Z.actuator.params.lead=16,
      ()=>s.axes.Z.gear=demoUnit('gear'),()=>setMode(s,'倾斜单轴'),()=>s.angle++,
    ]){
      edit()
      expect(geometryKey(s)).not.toBe(before)
      before=geometryKey(s)
    }
  })
  for(const mode of modes)it(mode+'：末端按实际装配方向随父级运动',()=>{
    const study=newMotion()
    setMode(study,mode)
    study.steps=makeSteps(study,true)
    const r=analyze(study)
    const m=mechanism(study)
    const point=()=>m.root.getObjectByName(r.axes.at(-1)+'-payload')!.getWorldPosition(new Vector3())
    const zero={X:0,Y:0,Z:0}
    m.pose(zero,false)
    const start=point()
    const motors:Object3D[]=[]
    m.root.traverse(g=>{if(g.userData.part==='motor')motors.push(g)})
    expect(motors).toHaveLength(r.axes.reduce((n,k)=>n+countMotors(study,k),0))
    for(const a of r.axes){
      m.pose({...zero,[a]:study.axes[a].stroke},true)
      const end=point()
      expect(m.bounds.containsPoint(end)).toBe(true)
      const d=end.clone().sub(start).normalize()
      const expected=a==='X'?new Vector3(1,0,0):a==='Y'?new Vector3(0,0,-1):new Vector3(0,1,0)
      if(mode==='倾斜单轴')expected.applyAxisAngle(new Vector3(0,0,1),study.angle*Math.PI/180)
      expect(d.distanceTo(expected)).toBeLessThan(1e-8)
      m.pose({...zero,[a]:study.axes[a].stroke/2},true)
      expect(point().distanceTo(start)).toBeCloseTo(end.distanceTo(start)/2,6)
    }
    m.dispose()
    expect(m.root.children).toHaveLength(0)
  })
  it('机械联动仅有一台 X 轴电机，单侧驱动不绘制从动丝杠',()=>{
    const study=newMotion()
    study.axes.X.kind='screw'
    study.axes.X.actuator=demoUnit('screw')
    for(const drive of ['机械联动','单侧驱动'] as const){
      study.drive=drive
      const m=mechanism(study,true)
      const parts:string[]=[]
      m.root.traverse(n=>{if(n.name)parts.push(n.name)})
      expect(parts.filter(n=>n==='X-motor')).toHaveLength(1)
      expect(parts.includes('X-shaft')).toBe(drive==='机械联动')
      expect(parts.filter(n=>n==='X-slide')).toHaveLength(2)
      m.dispose()
    }
  })
  it.each([false,true])('Y 滑块朝前且对准收回的 Z 缸，夹爪随滑台升降（简化模型 %s）',lightweight=>{
    const study=newMotion()
    study.drive='单侧驱动'
    const m=mechanism(study,lightweight)
    const retracted={X:0,Y:0,Z:study.axes.Z.stroke}
    m.pose(retracted,false)
    const x=m.root.getObjectByName('X-slide')!
    const beam=m.root.getObjectByName('X-bridge')!
    const y=m.root.getObjectByName('Y-actuator')!
    const height=(part:Object3D)=>part.getWorldPosition(new Vector3()).y
    expect(height(beam)-height(x)).toBeLessThan(.05)
    const yBase=y.children.find(part=>part.type==='Mesh')!
    expect(new Box3().setFromObject(yBase).min.y).toBeCloseTo(new Box3().setFromObject(beam.children[0]).max.y,6)
    const ySlide=m.root.getObjectByName('Y-slide')!
    const normal=new Vector3(0,0,1).transformDirection(ySlide.matrixWorld)
    expect(normal.distanceTo(new Vector3(1,0,0))).toBeLessThan(1e-8)
    const body=m.root.getObjectByName('Z-actuator')!
    const slide=m.root.getObjectByName('Z-slide')!
    const gripper=m.root.getObjectByName('Z-gripper')!
    const bodyCenter=body.getWorldPosition(new Vector3())
    const sliderCenter=ySlide.getWorldPosition(new Vector3())
    expect(bodyCenter.y).toBeCloseTo(sliderCenter.y,6)
    expect(bodyCenter.z).toBeCloseTo(sliderCenter.z,6)
    expect(bodyCenter.x).toBeGreaterThan(sliderCenter.x)
    const face=new Box3().setFromObject(slide.children[1]).min.y
    expect(new Box3().setFromObject(gripper).max.y).toBeCloseTo(face,6)
    const initial=height(gripper), housing=height(body), offset=height(slide)-initial
    m.pose({X:0,Y:study.axes.Y.stroke,Z:0},true)
    expect(height(body)).toBeCloseTo(housing,6)
    expect(body.getWorldPosition(new Vector3()).z).toBeCloseTo(ySlide.getWorldPosition(new Vector3()).z,6)
    expect(height(gripper)).toBeLessThan(initial)
    expect(height(slide)-height(gripper)).toBeCloseTo(offset,6)
    m.dispose()
  })
})
describe('运动曲线和工艺时间轴',()=>{
  const study=newMotion(), result=analyze(study)
  for(const kind of Object.keys(motionPlots) as PlotKind[])it(kind+' 的打印图不含播放游标和无效坐标',()=>{
    const chart=mount(MotionPlot,{props:{kind,study,result,printing:true}})
    expect(chart.find('svg').exists()).toBe(true)
    expect(chart.html()).not.toMatch(/NaN|Infinity/)
    expect(chart.find('circle').exists()).toBe(false)
    if(kind==='envelope')expect(chart.text()).toContain('额定扭矩')
    if(kind==='gantt'){
      const runs=chart.findAll('rect title')
      expect(runs).toHaveLength(result.stages.reduce((total,st)=>total+st.axes.length,0))
      const block=result.stages.find(st=>st.wait>0&&st.axes.length>0)!
      const run=runs[0].element.parentElement!
      const span=Number(run.getAttribute('width'))
      expect(span).toBeLessThan((block.end-block.start)*498/result.cycle)
    }
    chart.unmount()
  })
})
