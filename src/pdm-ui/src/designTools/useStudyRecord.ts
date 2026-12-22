import { nextTick, onBeforeUnmount, ref, watch, type Ref } from 'vue'
import { PdmApiError, requestJson } from '../api'
import { createClientUuid } from '../clientId'
import type { GageSummary } from '../gageStudy'
import type { ProjectSummary } from '../types'
import { showCalculatorPrintReport } from './calculatorPrint'
import type { CalculatorReportType } from './calculatorPdfTitle'

export type StudyHeader = {
  id:string; revision:number; date:string; projectId:string; project:string; projectName:string
  customer:string; product:string; item:string; tester:string; company:string
}
export type StudyProps = {token:string; active:boolean; author:string; companyName?:string; projects?:readonly ProjectSummary[]}
export function useStudyRecord<T extends StudyHeader>(props:StudyProps, study:Ref<T>, config:{
  type:CalculatorReportType; route:string; name:string; invalid:()=>string
  revisions?: readonly number[]; maxRecordLength?:number; snapshot?:(study:T)=>T
  create:(example:boolean)=>T; restore:(data:T)=>T; changed:()=>void; replaced:()=>void
}) {
  const tab = ref('input')
  const busy = ref(false), printing = ref(false), dirty = ref(false), message = ref('')
  const saved = ref<GageSummary>()
  const printRoot = ref<HTMLElement>()
  function identify(s:T) {
    s.company = props.companyName || ''
    s.tester = props.author.trim() || '姓名待补充'
  }
  identify(study.value)
  const authorFields = () => [props.companyName,props.author]
  watch(authorFields,()=>{ if (!saved.value) identify(study.value) })

  let request:AbortController|undefined
  watch(()=>props.token,()=>request?.abort())
  onBeforeUnmount(()=>{request?.abort()})

  // Keep saved reports immutable, including retries after a lost response.
  let submitted = ''
  let replacing = false
  watch(study,()=>{
    if (replacing) return
    config.changed()
    dirty.value = true
    message.value = ''
    if (saved.value || submitted === study.value.id) {
      saved.value = undefined
      submitted = ''
      study.value.id = createClientUuid()
      identify(study.value)
    }
  },{deep:true,flush:'sync'})
  function replace(s:T, record?:GageSummary) {
    replacing = true
    config.changed()
    if (!record) identify(s)
    study.value = s
    saved.value = record
    dirty.value = false
    submitted = ''
    message.value = ''
    config.replaced()
    replacing = false
    tab.value = record ? 'report' : 'input'
  }
  function reset(example=false,create=config.create) {
    if (dirty.value && !window.confirm('当前修改尚未保存，确定替换当前方案？')) return
    replace(create(example))
  }
  async function perform(action:(signal:AbortSignal)=>Promise<void>,fallback:string) {
    if (busy.value) return
    const controller = request = new AbortController()
    busy.value = true
    message.value = ''
    try { await action(controller.signal) }
    catch (e) {
      if (!controller.signal.aborted) message.value = e instanceof PdmApiError && /[\u3400-\u9fff]/.test(e.message) ? e.message : fallback
    } finally { busy.value = false }
  }
  const recordBody = () => JSON.stringify(config.snapshot ? config.snapshot(study.value) : study.value)
  function save() {
    if (config.invalid() || saved.value) return
    if (!study.value.item.trim()) {tab.value='input';message.value='请填写方案名称。';return}
    const id = study.value.id
    const body = recordBody()
    if (config.maxRecordLength && body.length>config.maxRecordLength) {
      message.value = config.name+'方案超出保存容量，请精简'+(config.type==='helium'?'各组抽速曲线':'参数')+'或备注后重试。'
      return
    }
    submitted = id
    void perform(async signal => {
      const record = await requestJson<GageSummary>(config.route+'/records?id='+encodeURIComponent(id),{method:'POST',body,signal},props.token)
      if (signal.aborted || body!==recordBody()) return
      replacing = true
      saved.value = record
      study.value.tester = record.author
      replacing = false
      dirty.value = false
      message.value = config.name+'方案已保存。'
    },config.name+'方案保存失败，请检查网络及当前公司权限后重试。')
  }
  function openRecord(id:string) {
    if (dirty.value && !window.confirm('当前修改尚未保存，确定打开历史记录？')) return
    void perform(async signal=>{
      const saved = await requestJson<{summary:GageSummary;content:string}>(config.route+'/records/'+encodeURIComponent(id),{signal,cache:'no-store'},props.token)
      if (signal.aborted) return
      const data = JSON.parse(saved.content)
      if (saved.summary.id!==id || data.id!==id || !(config.revisions??[1]).includes(data.revision)) throw new Error()
      const restored = config.restore(data)
      replace(restored,saved.summary)
    },'无法读取'+config.name+'方案，请检查权限和数据完整性后重试。')
  }
  function print() {
    if (config.invalid() || !props.active) return
    void perform(async signal=>{
      printing.value = true
      try {
        await nextTick()
        if (signal.aborted || !props.active || !printRoot.value) return
        const {project,product,item,date} = study.value
        await showCalculatorPrintReport(printRoot.value,config.type,props.token,{project,product,detail:item,date})
      } finally {printing.value=false}
    },'无法打开'+config.name+'报告预览，请重试。')
  }
  return {tab,busy,printing,dirty,message,saved,printRoot,replace,reset,save,openRecord,print}
}
