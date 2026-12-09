import { readPlmStorage } from './plmStorage'
import { installGlobalScrollbars } from './globalScrollbars'
import { installContainerBorders } from './containerBorders'
import { installCapsuleTabs } from './capsuleTabs'
import { installButtonTypography } from './buttonTypography'
import { installButtonStyles } from './buttonStyles'
import { installPanelHeaderActions } from './panelHeaderActions'
import { installColumnResize, syncTableHeaderStyle } from './columnResize'
import { observeControlChanges } from './activeDom'
import { installDatePickers } from './datePickers'
import './styles/column-resize.css'
import { createApp, defineAsyncComponent } from 'vue'
import ElementPlus from 'element-plus'
import zhCn from 'element-plus/es/locale/lang/zh-cn'
import 'element-plus/dist/index.css'
import './styles/tokens.css'
import './styles/themes.css'
import './styles/app.css'
import './styles/drawer-motion.css'
import './styles/ui-consistency.css'
import './styles/tabs.css'
import './styles/business.css'
import './styles/interaction.css'
import './styles/stat-cards.css'
import './styles/material-stock-plans.css'
import './styles/capsule-tabs.css'
import './styles/capsule-fields.css'
import './styles/twenty-appearance.css'
import './styles/global-accent.css'
import './styles/project-list-alignment.css'
import './styles/shell-frame.css'
import './styles/navigation-group-dividers.css'
import './styles/primary-tabs-inset.css'
import './styles/table-action-frames.css'
import { stockedMaterial } from './materialStockPlans'
import { installClientDiagnostics } from './clientDiagnostics'
import { applyPdmTheme, isPdmTheme, watchPdmSystemTheme } from './themes'

const App = defineAsyncComponent(() => import('./App.vue'))
const query = new URLSearchParams(window.location.search)
const savedTheme = readPlmStorage(window.localStorage, 'plm_theme')
applyPdmTheme(isPdmTheme(savedTheme) ? savedTheme : 'g')
const reportPreview = query.get('projectReportPreview') === '1'
const bindingScan = query.get('dingtalkBinding') === '1'
const root = reportPreview
  ? defineAsyncComponent(() => import('./components/ProjectReportPreview.vue'))
  : bindingScan
  ? defineAsyncComponent(() => import('./components/DingTalkBindingScan.vue'))
  : query.has('dingtalkOffice')
  ? defineAsyncComponent(() => import('./components/MobileOfficeApp.vue'))
  : query.has('dingtalkOpl')
  ? defineAsyncComponent(() => import('./components/DingTalkOplPage.vue'))
  : query.has('productionScan')
    ? defineAsyncComponent(() => import('./components/ProductionScanPage.vue')) : App
const app = createApp(root).use(ElementPlus, { locale: zhCn })
app.directive('stocked-material', stockedMaterial)
app.onUnmount(watchPdmSystemTheme(() => { const theme = document.documentElement.dataset.pdmTheme; return isPdmTheme(theme) ? theme : 'g' }))
if (!reportPreview && !bindingScan) installClientDiagnostics(app)
if (!query.has('dingtalkOffice') && !bindingScan) {
  installPanelHeaderActions(app)
  installColumnResize(app)
  installDatePickers(app)
  installButtonTypography(app)
  installButtonStyles(app)
  installGlobalScrollbars(app)
  app.onUnmount(installContainerBorders())
  app.onUnmount(installCapsuleTabs())
} else {
  app.onUnmount(observeControlChanges('table', [], syncTableHeaderStyle))
}
app.mount('#app')
