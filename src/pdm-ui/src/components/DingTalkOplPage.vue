<script setup lang="ts">
import UserSelect from './UserSelect'
import OplSpeechInput from './OplSpeechInput.vue'
import { appendOplFiles, oplAudioMime } from '../oplSpeech'
import { computed, nextTick, onMounted, ref } from 'vue'

type DingSdk = { env?: { platform?: string }; ready: (callback: () => void) => void; runtime: { permission: { requestAuthCode: (input: { corpId: string; onSuccess: (result: { code: string }) => void; onFail: () => void }) => void } } }
type ProjectOption = { id: string; code: string; name: string; subprojects: Array<{ id: string; code: string; name: string }> }
const query = new URLSearchParams(window.location.search)
const requestedProject = /^[\da-f-]{36}$/i.test(query.get('dingtalkOpl') || '') ? query.get('dingtalkOpl')! : ''
const projectId = ref(''), previousProject = ref(''), projects = ref<ProjectOption[]>([])
const selected = computed(() => projects.value.find(project => project.id === projectId.value))
const token = ref(''), user = ref(''), error = ref(''), notice = ref(''), pending = ref(false)
const description = ref(''), relatedProjectId = ref<string | null>(null), files = ref<File[]>([])
const recordingBusy = ref(false)
const hasAudio = computed(() => files.value.some(file => !!oplAudioMime(file.name)))
const priority = ref('普通'), status = ref('待处理'), owner = ref(''), dueDate = ref(''), solution = ref('')
const people = ref<Array<{ username: string; displayName: string }>>([])
const message = (cause: unknown, fallback: string) => cause instanceof Error && /[\u3400-\u9fff]/.test(cause.message) ? cause.message : fallback
async function withTimeout<T>(promise: Promise<T>): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined
  try { return await Promise.race([promise, new Promise<never>((_, reject) => { timer = setTimeout(() => reject(new Error('钉钉授权响应超时，请重新打开群内入口。')), 20000) })]) }
  finally { if (timer) clearTimeout(timer) }
}
async function request(path: string, init: RequestInit = {}) {
  const headers = new Headers(init.headers)
  if (token.value) headers.set('X-DingTalk-Session', token.value)
  const response = await fetch(path, { ...init, headers })
  if (!response.ok) {
    const problem = await response.json().catch(() => ({}))
    throw new Error(typeof problem.title === 'string' && /[\u3400-\u9fff]/.test(problem.title) ? problem.title : '操作失败，请重新打开群入口后重试。')
  }
  return response.json()
}
function resetInput() {
  description.value = ''; files.value = []; priority.value = '普通'; status.value = '待处理'; owner.value = ''; dueDate.value = ''; solution.value = ''
  const input = document.querySelector<HTMLInputElement>('#dingtalk-opl-files'); if (input) input.value = ''
}
async function loadPeople() {
  const subproject = relatedProjectId.value ? `?relatedProjectId=${encodeURIComponent(relatedProjectId.value)}` : ''
  people.value = projectId.value ? await request(`/api/integrations/dingtalk/opl/guest/projects/${projectId.value}/people${subproject}`) : []
}
async function changeRelatedProject() {
  pending.value = true
  people.value = []
  error.value = ''
  try { await loadPeople() }
  catch (cause) { error.value = message(cause, '负责人列表加载失败，可先保持待分派。') }
  finally {
    if (!people.value.some(person => person.username === owner.value)) owner.value = ''
    pending.value = false
  }
}
async function changeProject() {
  if ((description.value.trim() || solution.value.trim() || files.value.length) && !window.confirm('切换项目会清空尚未提交的问题，是否继续？')) { projectId.value = previousProject.value; return }
  resetInput(); relatedProjectId.value = null; error.value = ''; notice.value = ''; previousProject.value = projectId.value
  people.value = []; pending.value = true
  try { await loadPeople() } catch (cause) { error.value = message(cause, '负责人列表加载失败，可先保持待分派。') } finally { pending.value = false }
}
async function login() {
  pending.value = true
  try {
    const companyQuery = query.get('companyId') ? `?companyId=${encodeURIComponent(query.get('companyId')!)}` : ''
    const bootstrap = await request(`/api/integrations/dingtalk/opl/bootstrap${companyQuery}`)
    if (!bootstrap.enabled) throw new Error('钉钉提交尚未启用，请联系项目人员完成应用配置。')
    await withTimeout(new Promise<void>((resolve, reject) => {
      const script = document.createElement('script')
      // 多端SDK通过电脑钉钉容器识别PC，不依赖User-Agent中的DingTalk标记。
      script.src = 'https://g.alicdn.com/dingding/dingtalk-jsapi/3.0.25/dingtalk.open.js'
      script.onload = () => resolve(); script.onerror = () => reject(new Error('钉钉组件加载失败，请检查网络后重新打开。'))
      document.head.appendChild(script)
    }))
    const sdk = (window as unknown as { dd: DingSdk }).dd
    const inDingTalk = sdk?.env?.platform ? sdk.env.platform !== 'notInDingTalk' : /DingTalk/i.test(navigator.userAgent)
    if (!inDingTalk) throw new Error('请在钉钉内打开此入口，以记录提交姓名。')
    const code = await withTimeout(new Promise<string>((resolve, reject) => sdk.ready(() => sdk.runtime.permission.requestAuthCode({ corpId: bootstrap.corpId, onSuccess: result => resolve(result.code), onFail: () => reject(new Error('钉钉身份识别失败，请从已发布的钉钉应用或群入口重新打开。')) }))))
    const session = await request('/api/integrations/dingtalk/opl/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ projectId: requestedProject || null, companyId: bootstrap.companyId || null, groupId: query.get('groupId') || null, code }) })
    token.value = session.guestToken; user.value = session.displayName
    projects.value = await request('/api/integrations/dingtalk/opl/guest/projects')
    if (requestedProject && !projects.value.some(project => project.id === requestedProject)) throw new Error('项目入口已变更，请从群快捷入口重新打开。')
    projectId.value = requestedProject || (projects.value.length === 1 ? projects.value[0]!.id : '')
    previousProject.value = projectId.value
    await loadPeople()
  } catch (cause) { error.value = message(cause, '身份识别失败，请检查网络后重新打开。') }
  finally { pending.value = false }
}
async function submit() {
  if (pending.value || recordingBusy.value || !selected.value) return
  error.value = ''; notice.value = ''
  if (!description.value.trim() && !hasAudio.value) { error.value = '请填写问题描述或添加录音。'; return }
  if (!appendOplFiles([], files.value)) { error.value = '最多10个附件，单个不超过10MB，总大小不超过30MB。'; return }
  pending.value = true
  try {
    const body = new FormData(); body.append('data', JSON.stringify({ description: description.value, relatedProjectId: relatedProjectId.value, priority: priority.value, status: status.value, owner: owner.value, dueDate: dueDate.value || null, solution: solution.value })); files.value.forEach(file => body.append('files', file))
    const result = await request(`/api/integrations/dingtalk/opl/guest/projects/${projectId.value}/submit`, { method: 'POST', body })
    notice.value = `问题 #${result.number} 已提交，提交人：${result.submittedBy}。${result.notificationMessage || (result.notificationSent ? '群通知已发送。' : '群通知暂未送达，问题已保存，无需重复提交。')}可以继续提交其他问题。`
    resetInput()
    await nextTick(); document.querySelector<HTMLElement>('.ding-opl')?.scrollTo?.({ top: 0, behavior: 'smooth' })
  } catch (cause) { error.value = message(cause, '问题提交失败，请检查网络后重试。') }
  finally { pending.value = false }
}
function selectFiles(event: Event) {
  const input = event.target as HTMLInputElement
  const selectedFiles = appendOplFiles(files.value, Array.from(input.files || []))
  input.value = ''
  if (!selectedFiles) { error.value = '最多10个附件，单个不超过10MB，总大小不超过30MB。'; return }
  error.value = ''
  files.value = selectedFiles
}
onMounted(login)
</script>

<template>
  <main class="ding-opl">
    <header class="ding-header">
      <div>
        <h1>OPL 开口问题反馈</h1>
        <p v-if="user">提交人：{{ user }}</p>
      </div>
      <button v-if="token && selected" type="submit" form="dingtalk-opl-form" class="pdm-primary-action" data-pdm-primary :disabled="pending || recordingBusy">{{ pending ? '正在提交…' : '提交问题' }}</button>
    </header>
    <p v-if="error" role="alert" class="ding-message ding-error">{{ error }}</p>
    <p v-if="notice" role="status" class="ding-message ding-success">{{ notice }}</p>
    <p v-if="pending && !token" class="ding-message">正在识别钉钉姓名…</p>
    <div v-if="token" class="ding-fields ding-project-fields">
      <label>所属项目<select v-model="projectId" :disabled="pending || recordingBusy || projects.length === 1" @change="changeProject"><option v-if="projects.length !== 1" value="">请选择项目</option><option v-for="project in projects" :key="project.id" :value="project.id">{{ project.code }} · {{ project.name }}</option></select></label>
      <label v-if="selected">子项目（非必填）<select v-model="relatedProjectId" :disabled="pending" @change="changeRelatedProject"><option :value="null">项目整体</option><option v-for="project in selected.subprojects" :key="project.id" :value="project.id">{{ project.code }} · {{ project.name }}</option></select></label>
    </div>
    <p v-if="token && selected && query.get('groupId') && projects.length === 1" class="ding-message ding-hint">已自动关联当前群绑定的项目。</p>
    <p v-if="token && !pending && !projects.length" class="ding-message">当前入口尚未关联项目，请联系项目人员设置群绑定。</p>
    <form v-if="token && selected" id="dingtalk-opl-form" @submit.prevent="submit">
      <fieldset :disabled="pending">
        <div class="ding-description">
          <label>问题描述<textarea v-model="description" :required="!hasAudio" maxlength="2000" placeholder="填写描述，或直接录音" /></label>
          <OplSpeechInput :key="projectId" v-model:files="files" :disabled="pending" @busy="recordingBusy = $event" />
        </div>
        <div class="ding-fields">
          <label>优先级<select v-model="priority"><option v-for="value in ['紧急','高','普通','低']" :key="value">{{ value }}</option></select></label>
          <label>实施状态<select v-model="status"><option v-for="value in ['待处理','处理中','待确认','已完成','已作废']" :key="value">{{ value }}</option></select></label>
          <label>负责人<UserSelect v-model="owner"><option value="">待分派</option><option v-for="person in people" :key="person.username" :value="person.username">{{ person.displayName }}</option></UserSelect></label>
          <label>需求完成日期<input v-model="dueDate" type="date"></label>
        </div>
        <label>解决措施<textarea v-model="solution" maxlength="4000" :required="status === '待确认'" placeholder="请填写处理过程和解决结果" /></label>
        <div class="ding-attachment-field">
          <div class="ding-attachment-controls">
            <label class="ding-attachment-picker pdm-primary-action">图片和附件<input id="dingtalk-opl-files" type="file" multiple @change="selectFiles"></label>
            <small class="ding-hint">最多10个附件，单个不超过10MB，总大小不超过30MB。</small>
          </div>
          <ul v-if="files.length" class="ding-attachments"><li v-for="(file, index) in files" :key="index"><span>{{ file.name }}</span><button class="pdm-text-action" type="button" :disabled="recordingBusy" @click="files.splice(index, 1)">移除</button></li></ul>
        </div>
      </fieldset>
    </form>
  </main>
</template>
<style scoped>
.ding-opl {
  max-width: 720px;
  height: 100vh;
  height: 100dvh;
  box-sizing: border-box;
  margin: 0 auto;
  padding: 0 12px max(10px, env(safe-area-inset-bottom));
  overflow: auto;
  scroll-padding-block-start: 58px;
  color: var(--pdm-text);
  background: var(--pdm-surface);
}
.ding-header {
  position: sticky;
  top: 0;
  z-index: 1;
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 8px;
  padding: max(6px, env(safe-area-inset-top)) 0 6px;
  margin-bottom: 6px;
  background: var(--pdm-surface);
  border-bottom: 1px solid var(--pdm-container-border, var(--pdm-border));
}
.ding-header h1 { margin: 0; font-size: 18px; line-height: 1.3; }
.ding-header p { margin: 3px 0 0; color: var(--pdm-text-soft); font-size: 12px; }
.ding-header .pdm-primary-action { flex: 0 0 auto; white-space: nowrap; }
.ding-fields { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 6px 10px; }
.ding-project-fields { margin-bottom: 6px; }
fieldset { display: grid; gap: 7px; border: 0; margin: 0; padding: 0; min-width: 0; }
fieldset:disabled { opacity: .65; }
label { display: grid; gap: 3px; min-width: 0; font-size: 14px; }
:is(select, input[type='date'], textarea) {
  width: 100%;
  min-width: 0;
  box-sizing: border-box;
  border: 1px solid var(--pdm-container-border, var(--pdm-border));
  background: var(--pdm-surface);
  color: var(--pdm-text);
  font: inherit;
  font-size: 16px;
}
:is(select, input[type='date']) { height: 28px; padding: 0 8px; border-radius: 999px; }
textarea { height: 50px; min-height: 44px; padding: 5px 8px; border-radius: 8px; resize: vertical; }
.ding-description :deep(.opl-speech) { gap: 4px; margin-top: 4px; }
.ding-description :deep(.opl-speech__actions audio) { flex: 1 1 160px; min-width: 0; }
.ding-message { margin: 0 0 6px; font-size: 13px; line-height: 1.4; overflow-wrap: anywhere; }
.ding-hint { color: var(--pdm-text-soft); font-size: 12px; }
.ding-error { color: var(--pdm-danger); }
.ding-success { background: var(--pdm-green-soft); padding: 6px 8px; border-radius: 8px; }
.ding-attachment-controls { display: flex; flex-wrap: wrap; align-items: center; gap: 3px 7px; }
.ding-attachment-picker {
  position: relative;
  flex: 0 0 80px;
  padding-inline: 0;
  border-radius: 999px;
  cursor: pointer;
  font-size: 12px;
  white-space: nowrap;
}
.ding-attachment-picker:focus-within { outline: 2px solid var(--pdm-theme-accent); outline-offset: 2px; }
.ding-attachment-picker input { position: absolute; inset: 0; width: 100%; opacity: 0; cursor: inherit; }
.ding-attachment-controls small { flex: 1 1 170px; }
.ding-attachments { margin: 3px 0 0; padding: 0; max-height: 84px; overflow: auto; list-style: none; font-size: 12px; }
.ding-attachments li { display: flex; gap: 6px; align-items: center; justify-content: space-between; overflow-wrap: anywhere; }
</style>
