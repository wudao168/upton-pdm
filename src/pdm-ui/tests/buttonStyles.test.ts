import { afterEach, expect, it } from 'vitest'
import { createApp, h, nextTick, ref, type App } from 'vue'
import { installButtonStyles } from '../src/buttonStyles'

let app: App | undefined
const settle = () => new Promise(resolve => setTimeout(resolve, 0))
function install(html: string) {
  document.body.innerHTML = html
  app = createApp({ render: () => null })
  installButtonStyles(app)
  app.mount(document.createElement('div'))
}
afterEach(() => { app?.unmount(); document.body.innerHTML = '' })

it('指定完整按钮文字时显示新增物料，其他按钮沿用短标题', async () => {
  install('<button data-pdm-full-label>新增物料</button><button>新增物料</button>')
  const [full, compact] = document.querySelectorAll('button')
  expect(full.dataset.pdmButtonLabel).toBe('新增物料')
  expect(compact.dataset.pdmButtonLabel).toBe('新增')
  full.removeAttribute('data-pdm-full-label')
  await settle()
  expect(full.dataset.pdmButtonLabel).toBe('新增')
})

it('质量验收的报告名和更多保留文字，不改变其他操作列的图标', () => {
  install('<table><tbody><tr><td><div class="project-report-cell"><button>删除间隙后复测</button><button>更多</button></div></td><td><button>更多</button></td></tr></tbody></table>')
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmActionIcon)).toEqual([undefined, undefined, 'more'])
  expect(buttons[0]?.dataset.pdmButtonKind).toBeUndefined()
})

it('适用关系保留文字，权限名称的编辑或删除前缀不触发行内图标', () => {
  install('<table><tbody><tr><td><button class="authorization-scope-trigger" aria-label="编辑图档适用关系">不限项目分工</button><button class="authorization-scope-trigger" aria-label="删除图档适用关系">不限项目分工</button><button>编辑</button><button>删除</button></td></tr></tbody></table>')
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmActionIcon)).toEqual([undefined, undefined, 'edit', 'delete'])
  expect(buttons.slice(0, 2).map(button => button.textContent)).toEqual(['不限项目分工', '不限项目分工'])
})

it('recognizes operation types without styling navigation, content rows or unrelated links', () => {
  install('<button>新增物料</button><button>确认保存</button><button>删除</button><button>刷新</button><button class="is-link">查看资料</button><nav><button>新增记录</button></nav><button role="treeitem">添加组件</button><button class="production-workbench__project">项目一</button><aside class="pdm-bom-release-history"><button>RP-P700016-1-20261027-0001<small>ECN-P700016-1-20261027-93679717</small><em>已发布</em></button></aside>')
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmButtonKind)).toEqual(['add', 'confirm', 'delete', 'outline', undefined, undefined, undefined, undefined, undefined])
})

it('信息展示与BOM内容链接不套用操作按钮外框', () => {
  install('<button class="wr-next"><span>下一节点</span></button><button class="pdm-plan-summary-action"><strong>阶段进度</strong></button><button class="bom-overview__link">标准件BOM</button><button class="pdm-bom-issue-button">未填写料号</button><button class="pdm-bom-files-link">查看（3）</button><table class="pdm-bom-table"><tbody><tr><td></td><td></td><td><button class="pdm-inspect-link pdm-text-action">1</button></td></tr></tbody></table><button class="drawing-review-candidate"><span>✓</span><strong>A01-100</strong><em>待发起审核</em></button>')
  for (const button of document.querySelectorAll('button')) expect(button.dataset.pdmButtonKind).toBeUndefined()
  expect(document.querySelector('.wr-next span')!.textContent).toBe('下一节点')
})

it('快捷查找结果作为内容行展示，不因物料名称触发操作按钮样式', () => {
  install('<ul class="pdm-command-results"><li><button>新增项目零件<small>资料说明</small></button></li></ul>')
  expect(document.querySelector('button')!.dataset.pdmButtonKind).toBeUndefined()
})

it('进度条与部门分类恢复原样式，不再套用普通按钮边框和颜色', () => {
  install('<div class="pdm-overview-timeline"><button class="pdm-overview-timeline__segment">设计</button><button class="pdm-overview-timeline__milestone" aria-label="计划里程碑"></button></div><div class="wh-department-options"><button>生产部<span>参与填报</span></button></div><button class="production-workbench__all-categories">全部分类</button>')
  for (const button of document.querySelectorAll('button')) expect(button.dataset.pdmButtonKind).toBeUndefined()
  expect(document.body.textContent).toContain('参与填报')
})

it('扫码流程图节点和标签关闭按钮不显示操作按钮的方框', () => {
  install('<button class="production-scan-settings__node">包装接收</button><button class="el-tag__close" aria-label="关闭此标签">×</button>')
  for (const button of document.querySelectorAll('button')) expect(button.dataset.pdmButtonKind).toBeUndefined()
})

it('全局表格、树、侧栏和分组折叠控件去掉操作外框，菜单触发按钮保持业务样式', async () => {
  install('<button class="el-table__expand-icon" aria-expanded="false"></button><button class="pdm-tree-toggle">›</button><button class="pdm-category-sidebar__toggle">‹</button><button aria-expanded="true">分组标题</button><button>展开全部</button><button class="pdm-theme-trigger" aria-label="切换深浅色主题"><svg aria-hidden="true"></svg></button><button aria-haspopup="menu" aria-expanded="false">操作</button>')
  const buttons = [...document.querySelectorAll('button')]
  for (const button of buttons.slice(0, 5)) { expect(button.dataset.pdmFoldControl).toBe('true'); expect(button.dataset.pdmButtonKind).toBeUndefined() }
  for (const button of buttons.slice(5)) { expect(button.dataset.pdmFoldControl).toBeUndefined() }
  buttons[3]!.removeAttribute('aria-expanded'); await settle()
  expect(buttons[3]!.dataset.pdmFoldControl).toBeUndefined()
})

it('工具栏胶囊按钮在折叠和展开状态都使用业务按钮样式', async () => {
  install('<button class="pdm-secondary-action pdm-capsule-action" aria-expanded="true" aria-label="折叠全部三类BOM">折叠</button>')
  const button = document.querySelector('button')!
  expect(button.dataset.pdmFoldControl).toBeUndefined()
  expect(button.dataset.pdmButtonKind).toBe('outline')
  button.textContent = '展开'
  button.setAttribute('aria-expanded', 'false')
  button.setAttribute('aria-label', '展开全部三类BOM')
  await settle()
  expect(button.dataset.pdmFoldControl).toBeUndefined()
  expect(button.dataset.pdmButtonKind).toBe('outline')
})

it('updates asynchronous dialog labels and icon-only accessibility labels', async () => {
  install('')
  const dialog = document.createElement('div')
  dialog.innerHTML = '<button aria-label="删除图片"><svg></svg></button><button>新增字段</button>'
  document.body.append(dialog)
  await settle()
  const [remove, action] = [...dialog.querySelectorAll('button')]
  expect(remove!.dataset.pdmButtonKind).toBe('delete')
  expect(remove!.dataset.pdmButtonIconOnly).toBe('true')
  action!.firstChild!.textContent = '确认修改'
  await settle()
  expect(action!.dataset.pdmButtonKind).toBe('confirm')
  expect(action!.dataset.pdmButtonLabel).toBe('确认修改')
  action!.textContent = '取消'
  await settle()
  expect(action!.dataset.pdmButtonKind).toBe('outline')
  expect(action!.dataset.pdmButtonLabel).toBeUndefined()
})

it('keeps deletion confirmations red and standard-library inclusion green', () => {
  install('<button>确认移除</button><button>确认清空</button><button>加入标准库</button><button>确认保存</button><button>批量加入指定分类</button>')
  expect([...document.querySelectorAll('button')].map(button => button.dataset.pdmButtonKind)).toEqual(['delete', 'delete', 'add', 'confirm', 'add'])
})

it('统一抽屉和弹窗的关闭文字按钮，图标及页面操作保持原样', async () => {
  install(`
    <div class="el-dialog"><button aria-label="关闭此对话框" class="el-dialog__headerbtn">×</button><button disabled><span>关闭</span></button></div>
    <div class="el-drawer"><button class="el-drawer__close-btn"><svg><title>关闭</title></svg></button><button>关闭</button></div>
    <div role="dialog"><button aria-label="关闭"><svg><title>关闭</title></svg></button><button class="pdm-secondary-action">关闭</button></div>
    <dialog><button>关闭</button></dialog><div role="alertdialog"><button>关闭</button></div>
    <div class="el-message-box"><button class="el-message-box__headerbtn">×</button><button data-pdm-primary>关闭</button></div>
    <button id="page-close">关闭</button>
  `)
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmButtonKind)).toEqual([undefined, 'delete', undefined, 'delete', 'outline', 'delete', 'delete', 'delete', undefined, 'delete', 'outline'])
  for (const button of buttons.filter(item => item.dataset.pdmButtonKind === 'delete')) {
    expect(button.dataset.pdmButtonLabel).toBe('关闭')
    expect(button.dataset.pdmTextOnly).toBe('true')
  }
  expect(buttons[1]!.disabled).toBe(true)
  const moved = document.getElementById('page-close')!
  document.querySelector('dialog')!.append(moved)
  await settle()
  expect(moved.dataset.pdmButtonKind).toBe('delete')
  moved.textContent = '取消'
  await settle()
  expect(moved.dataset.pdmButtonKind).toBe('outline')
})

it('识别删除、编辑和更多操作，保留原有文字及可访问名称', async () => {
  install('<button>批量删除</button><table><tbody><tr><td><button class="pdm-text-action">编辑</button><details class="pdm-more-actions"><summary>更多操作</summary></details></td></tr></tbody></table><button aria-expanded="false">更多操作</button><div class="pdm-row-actions"><button class="pdm-project-action-trigger" aria-label="操作项目P1">操作</button><button>更多操作</button></div><button>清空筛选</button><button>编辑子计划</button><div class="pdm-row-actions"><button>删除</button></div><details class="pdm-more-actions"><summary>更多操作</summary></details>')
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmActionIcon)).toEqual([undefined, 'edit', undefined, 'more', 'more', undefined, undefined, 'delete'])
  expect([...document.querySelectorAll('summary')].map(summary => summary.dataset.pdmActionIcon)).toEqual(['more', undefined])
  expect(buttons[0]!.textContent).toBe('批量删除')
  expect(buttons[1]!.title).toBe('编辑')
  expect(buttons[2]!.textContent).toBe('更多操作')
  expect(buttons[2]!.dataset.pdmButtonKind).toBe('outline')
  expect(buttons[3]!.getAttribute('aria-label')).toBe('操作项目P1')
  buttons[1]!.textContent = '查看'
  await settle()
  expect(buttons[1]!.dataset.pdmActionIcon).toBeUndefined()
  expect(buttons[1]!.title).toBe('')
})

it('preserves Vue-owned nodes, click handlers and disabled pending states', async () => {
  const pending = ref(false)
  const clicks = ref(0)
  const host = document.createElement('div')
  document.body.append(host)
  app = createApp({ render: () => h('button', { disabled: pending.value, onClick: () => { clicks.value++; pending.value = true } }, [h('span', pending.value ? '正在保存…' : '保存BOM')]) })
  installButtonStyles(app)
  app.mount(host)
  await settle()
  const button = host.querySelector('button')!
  const span = button.firstElementChild
  expect(button.dataset.pdmButtonKind).toBe('confirm')
  expect(button.dataset.pdmButtonLabel).toBe('保存')
  expect(button.title).toBe('保存BOM')
  button.click()
  await nextTick(); await settle()
  expect(clicks.value).toBe(1)
  expect(button.disabled).toBe(true)
  expect(button.dataset.pdmButtonKind).toBe('confirm')
  expect(button.dataset.pdmButtonLabel).toBe('正在保存…')
  expect(button.firstElementChild).toBe(span)
  pending.value = false
  await nextTick(); await settle()
  expect(button.textContent).toBe('保存BOM')
  expect(button.dataset.pdmButtonLabel).toBe('保存')
  expect(button.title).toBe('保存BOM')
})

it('removes operation decoration when an existing control becomes a tab', async () => {
  install('<div><button>添加</button></div>')
  const button = document.querySelector('button')!
  expect(button.dataset.pdmButtonKind).toBe('add')
  button.parentElement!.className = 'pdm-tabs'
  await settle()
  expect(button.dataset.pdmButtonKind).toBeUndefined()
  expect(button.dataset.pdmButtonLabel).toBeUndefined()
})

it('表头排序不套用操作按钮外观，保留原尖角节点和点击事件', async () => {
  install('<div class="el-table"><button class="caret-wrapper" aria-label="按 物料编码 排序"><i class="sort-caret ascending"></i><i class="sort-caret descending"></i></button></div>')
  const button = document.querySelector<HTMLButtonElement>('button')!
  const caret = button.firstElementChild
  let clicks = 0
  button.addEventListener('click', () => { clicks++ })
  expect(button.dataset.pdmButtonKind).toBeUndefined()
  button.firstElementChild!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
  expect(clicks).toBe(1)
  expect(button.firstElementChild).toBe(caret)
  button.classList.add('is-active'); await settle()
  expect(button.dataset.pdmButtonKind).toBeUndefined()
})

it('统一标记文字、图标和链接刷新按钮，保留文字与可访问名称', () => {
  install('<button>刷新</button><button>刷新BOM</button><button>立即全量刷新</button><button aria-label="刷新设计树"><svg></svg></button><button title="刷新审核状态"><svg></svg></button><button class="el-button--text" aria-label="刷新标准结构"><i class="el-icon"><svg></svg></i></button><button>恢复</button>')
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmButtonRefresh)).toEqual(['true', 'true', 'true', 'true', 'true', 'true', undefined])
  expect(buttons[1]!.textContent).toBe('刷新BOM')
  expect(buttons[3]!.getAttribute('aria-label')).toBe('刷新设计树')
  expect(buttons[5]!.dataset.pdmButtonKind).toBeUndefined()
})

it('刷新时保留 Vue 图标节点、点击与禁用状态，切换为其他操作时移除刷新图标', async () => {
  const pending = ref(false)
  const clicks = ref(0)
  const host = document.createElement('div')
  document.body.append(host)
  app = createApp({ render: () => h('button', { disabled: pending.value, onClick: () => { clicks.value++; pending.value = true } }, [h('svg'), h('span', pending.value ? '刷新中…' : '刷新')]) })
  installButtonStyles(app)
  app.mount(host)
  await settle()
  const button = host.querySelector('button')!
  const icon = button.firstElementChild
  button.click()
  await nextTick(); await settle()
  expect(clicks.value).toBe(1)
  expect(button.disabled).toBe(true)
  expect(button.dataset.pdmButtonRefresh).toBe('true')
  expect(button.firstElementChild).toBe(icon)
  button.click()
  expect(clicks.value).toBe(1)
  button.textContent = '搜索'
  await settle()
  expect(button.dataset.pdmButtonRefresh).toBeUndefined()
})

it('导航和内容行不添加刷新图标，控件移入导航后清除标记', async () => {
  install('<nav><button>刷新</button></nav><button role="treeitem">刷新组件</button><div><button>刷新</button></div>')
  const buttons = [...document.querySelectorAll('button')]
  expect(buttons.map(button => button.dataset.pdmButtonRefresh)).toEqual([undefined, undefined, 'true'])
  buttons[2]!.parentElement!.className = 'pdm-tabs'
  await settle()
  expect(buttons[2]!.dataset.pdmButtonRefresh).toBeUndefined()
})

it('手机预览保留实际移动端的图标和按钮样式', () => {
  install('<div class="layout-phone"><nav><button><svg id="preview-nav-icon"></svg>首页</button></nav><button>处理审批</button></div>')
  expect(document.getElementById('preview-nav-icon')?.hasAttribute('data-pdm-leading-icon')).toBe(false)
  expect(document.querySelector('.layout-phone > button')?.hasAttribute('data-pdm-button-kind')).toBe(false)
})

it('文字按钮和业务页签隐藏前置图标，保留导航、纯图标、尾部箭头及状态', async () => {
  install('<aside class="pdm-sidebar"><button><svg id="nav-icon"></svg>项目中心</button></aside><button id="action"><svg id="prefix"></svg>导出<svg id="suffix"></svg></button><button aria-label="刷新"><svg id="icon-only"><title>刷新</title></svg></button><div role="tab"><span><svg id="tab-icon"></svg>料品主档</span></div><button aria-expanded="false"><svg id="fold"></svg>分组</button><button class="pdm-global-status"><svg id="status"></svg>成功</button><button><svg id="loading" class="is-loading"></svg>保存中</button>')
  for(const id of ['prefix','tab-icon']) expect(document.getElementById(id)?.hasAttribute('data-pdm-leading-icon')).toBe(true)
  for(const id of ['nav-icon','suffix','icon-only','fold','status','loading']) expect(document.getElementById(id)?.hasAttribute('data-pdm-leading-icon')).toBe(false)
  const action=document.getElementById('action')!
  document.getElementById('prefix')!.classList.add('is-loading')
  await settle()
  expect(document.getElementById('prefix')?.hasAttribute('data-pdm-leading-icon')).toBe(false)
  document.getElementById('prefix')!.classList.remove('is-loading')
  await settle()
  expect(document.getElementById('prefix')?.hasAttribute('data-pdm-leading-icon')).toBe(true)
  action.childNodes[1]!.textContent=''
  await settle()
  expect(action.hasAttribute('data-pdm-text-only')).toBe(false)
  expect(document.getElementById('prefix')?.hasAttribute('data-pdm-leading-icon')).toBe(false)
})
