import { run, type CycleTimeConfig, type CycleTimeWorkerResponse } from './cycleTimeEngine.js'

self.addEventListener('message', (event: MessageEvent<CycleTimeConfig>) => {
  let response: CycleTimeWorkerResponse
  try {
    response = { data: run(event.data) }
  } catch (error) {
    response = { error: error instanceof Error ? error.message : '排程未完成。' }
  }
  self.postMessage(response)
})
