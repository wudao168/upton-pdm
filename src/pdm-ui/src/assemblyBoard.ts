// 公开演示使用独立入口。不要加载主应用、会话、消息、诊断或业务接口。
import { createApp } from 'vue'
import './styles/tokens.css'
import './styles/themes.css'
import './styles/stat-cards.css'
import './styles/twenty-appearance.css'
import { applyPdmTheme, watchPdmSystemTheme } from './themes'
import PublicAssemblyBoard from './components/PublicAssemblyBoard.vue'

applyPdmTheme('a')
watchPdmSystemTheme(() => 'a')
createApp(PublicAssemblyBoard, { active: true }).mount('#app')
