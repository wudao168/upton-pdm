import {build} from 'vite'
import vue from '@vitejs/plugin-vue'
await build({configFile:false,plugins:[vue()],build:{outDir:'../../tmp/cg-study/ui',emptyOutDir:false,lib:{entry:'src/components/GageStudy.vue',formats:['es'],fileName:'gage'},rollupOptions:{external:['vue','../api']}}})
