import * as T from 'three'
import { activeAxes, isDual, type Axis, type MotionStudy, type Pos, type UnitKey } from '../designTools/motion'
import { leadOf } from '../designTools/motionSizing'

export type Part = UnitKey | 'guide' | 'bridge' | 'payload' | 'shaft' | 'slide' | 'gripper'
export type Picked = {axis:Axis;part:Part}
type Point = [number,number,number]
const turn=Math.PI/2
const yModuleRotation=new T.Quaternion().setFromEuler(new T.Euler(turn,0,turn,'ZYX'))
const yMountHeight=.43
const ink={X:0x0ba58b,Y:0x397fd1,Z:0xe98b37}
const steel=0xafc3d2,silver=0xe1ebf2,shadow=0x556d81,graphite=0x293b4b,dark=0x142637

// 载荷、速度、部件铭牌和校核结果只更新姿态与说明，保留相机和已选部件。
export function geometryKey(s:MotionStudy){
  return JSON.stringify([s.mode,isDual(s)?[s.drive,s.span]:null,s.mode==='倾斜单轴'?s.angle:null,
    ...activeAxes(s).map(k=>{
      const a=s.axes[k]
      return [k,a.stroke,a.kind,leadOf(a),!!a.gear]
    })])
}

// 建模采用机械坐标（Z 向上）。各轴行程按比例压缩，小行程设可见下限，位移和转角仍取自运动学结果。
export function mechanism(s:MotionStudy,lightweight=false){
  const root=new T.Group()
  root.rotation.x=-turn
  const updates:Array<(p:Pos,loaded:boolean)=>void>=[]
  const materials=new Map<number,T.MeshPhongMaterial>()
  const cube=new T.BoxGeometry()
  const round=new T.CylinderGeometry(1,1,1,lightweight?8:20)
  function group(parent:T.Group,p:Point,axis:Axis,part:Part){
    const g=new T.Group()
    g.position.set(...p)
    g.userData={axis,part}
    g.name=axis+'-'+part
    parent.add(g)
    return g
  }
  function mesh(parent:T.Group,p:Point,size:Point,color:number,geometry:T.BufferGeometry){
    if(!materials.has(color))materials.set(color,new T.MeshPhongMaterial({color,shininess:35,specular:0x334656}))
    const m=new T.Mesh(geometry,materials.get(color))
    m.position.set(...p);m.scale.set(...size)
    parent.add(m)
    return m
  }
  function box(parent:T.Group,p:Point,size:Point,color:number){
    return mesh(parent,p,size,color,cube)
  }
  function rod(parent:T.Group,p:Point,radius:number,length:number,color:number,along:'x'|'y'|'z'='x'){
    const m=mesh(parent,p,[radius,length,radius],color,round)
    if(along==='x')m.rotation.z=turn
    if(along==='z')m.rotation.x=turn
    return m
  }
  const axes=activeAxes(s)
  const dual=isDual(s),hasY=axes.includes('Y'),hasZ=axes.includes('Z'),hasX=axes.includes('X')
  const longest=Math.max(...axes.map(a=>s.axes[a].stroke),dual?s.span:0)
  const scale=(d:number)=>Math.max(1.65,6.8*d/longest)
  const travel={X:scale(s.axes.X.stroke),Y:scale(s.axes.Y.stroke),Z:scale(s.axes.Z.stroke)}
  const span=dual?Math.max(2.5,scale(s.span)):0
  const form=group(root,[0,0,0],axes[0],'guide')
  if(s.mode==='倾斜单轴')form.rotation.y=-s.angle*Math.PI/180
  function servo(parent:T.Group,a:Axis,p:Point,angle:number){
    const gear=!!s.axes[a].gear
    if(gear){
      const g=group(parent,p,a,'gear')
      g.rotation.z=angle
      box(g,[.04,0,0],[.08,.5,.5],shadow)
      rod(g,[.23,0,0],.24,.32,steel)
      rod(g,[.32,0,0],.246,.04,ink[a])
      box(g,[.42,0,0],[.08,.51,.51],silver)
    }
    const m=group(parent,p,a,'motor')
    m.rotation.z=angle
    m.translateX(gear ? .46 : 0)
    box(m,[.045,0,0],[.09,.54,.54],shadow)
    box(m,[.43,0,0],[.72,.465,.465],graphite)
    box(m,[.78,0,0],[.085,.48,.48],dark)
    box(m,[.84,0,0],[.065,.455,.455],shadow)
    rod(m,[.885,0,0],.14,.04,graphite)
    box(m,[.66,0,.278],[.16,.17,.1],dark)
    if(!lightweight)for(const i of [-1,1]){
      for(const j of [-1,1]){
        rod(m,[.092,i*.232,j*.232],.023,.018,silver)
        box(m,[.41,.236*i,.15*j],[.59,.027,.035],shadow)
      }
      box(m,[.405,i*.154,.236],[.62,.038,.018],shadow)
    }
    box(m,[.34,0,.237],[.31,.19,.014],steel)
  }
  function axisModule(parent:T.Group,a:'X'|'Y',p:Point,passive=false,powered=true,reverse=false){
    const g=group(parent,p,a,passive?'guide':'actuator')
    const L=travel[a],c=L/2,len=L+1.4
    const input=s.axes[a]
    const belt=input.kind==='belt'
    const lead=leadOf(input)
    if(a==='Y')g.quaternion.copy(yModuleRotation)
    const along=(x:number)=>x/input.stroke*L
    const rotation=(x:number)=>lead?x/lead*2*Math.PI:0
    const slide=group(g,[0,0,.47],a,'slide')
    updates.push(pos=>{slide.position.x=along(pos[a])})
    // 型材、侧槽、两根导轨和螺栓。长边分段以保持矢量渲染时的遮挡顺序。
    function extrusion(y:number,z:number,w:number,h:number,color:number){
      const segments=lightweight?Math.ceil(len/.85):1
      for(let i=0;i<segments;i++)box(g,[-.7+(i+.5)*len/segments,y,z],[len/segments,w,h],color)
    }
    // Y 模组侧装，型材的下缘直接落在低型安装板上。
    if(a==='Y')extrusion(-yMountHeight/2+.365/2,.11,yMountHeight+.365,.22,steel)
    else extrusion(0,.11,.73,.22,steel)
    extrusion(0,.225,.61,.03,shadow)
    for(const side of [-1,1]){
      if(!lightweight){
        box(g,[c,side*.367,.1],[len-.04,.012,.045],shadow)
        box(g,[c,side*.37,.192],[len-.04,.014,.017],silver)
      }
      extrusion(side*.253,.27,.084,.07,silver)
      for(let i=0;!lightweight&&i<Math.floor(len/.45);i++){
        rod(g,[-.5+i*.45,side*.253,.307],.019,.007,graphite,'z')
      }
      box(slide,[0,side*.253,-.13],[.71,.18,.08],shadow)
    }
    box(slide,[0,0,-.046],[.81,.84,.1],ink[a])
    box(slide,[0,0,.024],[.74,.74,.04],silver)
    if(!lightweight)for(const x of [-.315,.315])for(const y of [-.312,.312])rod(slide,[x,y,.046],.028,.01,dark,'z')
    if(passive)return slide
    const ends:[number,number]=[-.53,L+.53]
    for(const x of ends){
      box(g,[x,0,.255],[.31,.76,.16],shadow)
      if(belt){
        rod(g,[x,0,.285],.141,.48,graphite,'y')
        for(const sign of [-1,1]){
          rod(g,[x,sign*.388,.25],.124,.044,steel,'y')
          rod(g,[x,sign*.411,.25],.07,.018,dark,'y')
          const mark=box(g,[x,sign*.425,.25],[.019,.01,.105],ink[a])
          updates.push(pos=>{mark.rotation.y=rotation(pos[a])})
        }
      }else{
        box(g,[x,0,.29],[.245,.39,.184],graphite)
        rod(g,[x,0,.308],.103,.27,steel)
      }
    }
    if(belt){
      box(g,[c,0,.326],[L+1.08,.272,.067],dark)
      box(g,[c,0,.361],[L+1.08,.145,.009],ink[a])
      // 白色节距标记按皮带上行段的直线位移循环。
      const n=Math.ceil((L+1)/.34),step=(L+1)/n
      const bars=Array.from({length:n},()=>box(g,[0,0,.368],[.024,.236,.009],steel))
      updates.push(pos=>bars.forEach((b,i)=>{b.position.x=i*step+along(pos[a])%step-.5}))
    }else{
      rod(g,[c,0,.31],.064,L+1,steel)
      const thread=group(g,[0,0,.31],a,'actuator')
      const n=Math.ceil((L+.7)/(lightweight ? .19 : .115))
      for(let i=0;i<n;i++){
        const x=(i+.5)*(L+.7)/n-.35
        const ring=lightweight?box(thread,[x,0,0],[.024,.115,.14],shadow):rod(thread,[x,0,0],.071,.027,shadow)
        ring.rotation.z=lightweight ? .24 : turn+.24
      }
      updates.push(pos=>{thread.rotation.x=rotation(pos[a])})
    }
    if(powered){
      const x=ends[0]
      const above=reverse||a==='Y'
      if(belt)servo(g,a,[x,above ? .43 : -.43,.25],above?turn:-turn)
      else servo(g,a,[x-.15,0,.31],Math.PI)
    }
    return slide
  }

  function rodCylinder(mount:T.Group){
    const stroke=travel.Z, length=stroke+.53, face=-length/2
    const radialOffset=hasY ? .49 : hasX ? .72 : 0
    const lowerFace=stroke+.78
    const bodyCenter=hasY ? 0 : lowerFace+length/2
    const body=group(mount,[radialOffset,0,bodyCenter],'Z','actuator')
    const carriage=group(body,[0,0,0],'Z','slide')
    const mountPlate=group(mount,[0,0,0],'Z','guide')
    if(hasY){
      // 缩回时缸体中心对准 Y 滑块端面的中心，安装板连接两个端面。
      box(mountPlate,[.085,0,0],[.17,.68,.69],shadow)
    }else{
      box(mountPlate,[radialOffset-.43,0,(lowerFace+.14)/2],[.10,.60,lowerFace+.14],shadow)
      box(mountPlate,[radialOffset-.35,0,lowerFace+.11],[.26,.61,.20],steel)
    }
    box(body,[0,0,0],[.64,.54,length],steel)
    box(body,[0,0,face+.06],[.74,.62,.12],graphite)
    box(body,[0,0,face+length],[.72,.61,.10],shadow)
    for(const side of [-1,1]){
      box(body,[side*.322,0,face+length/2],[.032,.2,length-.18],ink.Z)
      box(body,[0,side*.277,face+length/2],[.32,.018,length-.25],silver)
      rod(body,[side*.215,0,face-.015],.090,.055,graphite,'z')
    }
    rod(body,[0,0,face-.036],.14,.072,shadow,'z')
    const shafts=[[-.215,.054],[0,.088],[.215,.054]].map(([offset,radius])=>rod(body,[offset,0,0],radius,1,silver,'z'))
    box(carriage,[0,0,0],[.84,.63,.11],graphite)
    box(carriage,[0,0,-.058],[.73,.56,.025],ink.Z)
    for(const side of [-1,1])rod(carriage,[side*.215,0,.068],.09,.038,steel,'z')
    const drive=group(body,[0,0,face+length+.055],'Z','actuator')
    drive.rotation.y=-turn
    servo(drive,'Z',[0,0,0],0)
    updates.push(pos=>{
      const end=face-.21-stroke*(1-pos.Z/s.axes.Z.stroke)
      carriage.position.z=end
      const top=end+.055
      for(const shaft of shafts){
        shaft.position.z=(face+top)/2
        shaft.scale.y=face-top
      }
    })
    return carriage
  }

  let support=form
  let base:Point=[0,0,0]
  if(hasX){
    const carriage=axisModule(form,'X',[0,0,0])
    support=carriage
    base=[0,0,.045]
    if(dual){
      axisModule(form,'X',[0,span,0],s.drive==='单侧驱动',s.drive==='双伺服同步',true)
      if(s.drive==='机械联动'){
        const shaft=group(form,[-.53,0,s.axes.X.kind==='belt' ? .25 : .31],'X','shaft')
        rod(shaft,[0,span/2,0],.067,span-.65,shadow,'y')
        for(const y of [.46,span-.46]){
          rod(shaft,[0,y,0],.109,.167,silver,'y')
          rod(shaft,[0,y,0],.112,.047,ink.X,'y')
        }
      }
    }
    if(dual||hasY){
      const bridge=group(carriage,[0,0,.045],'X','bridge')
      const plate=hasY ? .075 : .12
      const len=Math.max(span+.84,hasY?travel.Y+1.4:0)
      // 横梁底面落在两侧 X 滑座端面，Y 模组直接贴合安装板。
      box(bridge,[0,span/2,plate/2],[.75,len,plate],shadow)
      for(const side of [-1,1])box(bridge,[.375*side,span/2,plate/2],[.012,len,.032],steel)
      support=bridge
      base=[0,span/2,plate]
      if(hasY){
        support=axisModule(bridge,'Y',[0,(span-travel.Y)/2,base[2]+yMountHeight])
        base=[0,0,.045]
      }
    }
  }
  if(hasZ){
    const mount=group(support,base,'Z','guide')
    // Z 的伸缩沿整机竖直方向，跟随 Y 滑块平移。
    if(hasY)mount.quaternion.copy(yModuleRotation).invert()
    else if(hasX)box(mount,[.28,0,.047],[1.24,.68,.094],steel)
    else box(mount,[-.24,0,.065],[1.18,1.12,.13],shadow)
    support=rodCylinder(mount)
    base=[0,0,-.0705]
  }
  const tool=group(support,base,axes[axes.length-1],'payload')
  const direction=hasZ?-1:1
  const holder=hasZ?group(tool,[0,0,0],'Z','gripper'):tool
  box(holder,[0,0,direction*.085],[.72,.7,.17],graphite)
  const jaws=[-1,1].map(()=>box(holder,[0,0,direction*.262],[.083,.4,.26],shadow))
  const load=box(tool,[0,0,direction*.316],[.47,.43,.27],0xe6a257)
  updates.push((_,loaded)=>{
    load.visible=loaded&&s.payload>0
    jaws.forEach((jaw,i)=>{jaw.position.x=(i===0?-1:1)*(load.visible ? .28 : .34)})
  })
  function pose(pos:Pos,loaded:boolean){
    updates.forEach(fn=>fn(pos,loaded))
    root.updateMatrixWorld()
  }
  // 父级带动下级，包围盒只需在行程两端求一次，并覆盖所有中间位置。
  const bounds=new T.Box3()
  for(const end of [false,true]){
    pose({X:end?s.axes.X.stroke:0,Y:end?s.axes.Y.stroke:0,Z:end?s.axes.Z.stroke:0},true)
    bounds.expandByObject(root)
  }
  // 轴测图按整个运动范围在相机平面的投影取景，避免用外包长方体的空角挤小模型。
  function projectedBounds(rotation:T.Quaternion){
    const view=new T.Matrix4().makeRotationFromQuaternion(rotation.clone().invert())
    const matrix=new T.Matrix4(),out=new T.Box3(),local=new T.Box3()
    for(let mask=0;mask<2**axes.length;mask++){
      const point={X:0,Y:0,Z:0}
      axes.forEach((a,i)=>{if(mask&(1<<i))point[a]=s.axes[a].stroke})
      pose(point,true)
      root.traverse(child=>{
        if(child instanceof T.Mesh){
          matrix.multiplyMatrices(view,child.matrixWorld)
          out.union(local.copy(child.geometry.boundingBox).applyMatrix4(matrix))
        }
      })
    }
    return out
  }
  return {root,pose,bounds,projectedBounds,dispose(){
    cube.dispose();round.dispose()
    materials.forEach(m=>m.dispose())
    root.clear()
  }}
}
