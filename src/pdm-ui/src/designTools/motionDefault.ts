import { allAxes, newMotion, validate, type MotionStudy } from './motion'
import { defaultReferenceRpm } from './motionAdvice'
import type { Controls } from './motionVerification'
import type { StudyHeader } from './useStudyRecord'

type Settings = Omit<MotionStudy,keyof StudyHeader> & Pick<StudyHeader,'item'>
type MotionDefault = {settings:Settings;controls:Controls}

const key=(scope:string)=>'pdm:motion-default:v1:'+scope

export function writeMotionDefault(scope:string,study:MotionStudy,controls:Controls) {
  const {id,revision,date,projectId,project,projectName,customer,product,tester,company,...settings}=study
  const snapshot:MotionDefault={settings,controls}
  localStorage.setItem(key(scope),JSON.stringify(snapshot))
}

export function readMotionDefault(scope:string) {
  if(!scope)return
  try {
    const raw=localStorage.getItem(key(scope))
    if(!raw)return
    const {settings,controls}=JSON.parse(raw) as MotionDefault
    if(typeof settings?.item!=='string'||typeof settings.notes!=='string')return
    for(const axis of allAxes){
      const control=controls?.[axis]
      if(typeof control?.autoSpeed!=='boolean'||typeof control.autoAccel!=='boolean'||
        (control.time!==null&&!Number.isFinite(control.time)))return
      if(!Number.isFinite(control.referenceRpm))control.referenceRpm=defaultReferenceRpm
    }
    const {id,revision,date,projectId,project,projectName,customer,product,tester,company}=newMotion()
    const study:MotionStudy={...settings,id,revision,date,projectId,project,projectName,customer,product,tester,company}
    validate(study)
    return {study,controls}
  } catch {
    return undefined
  }
}
