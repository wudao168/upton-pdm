import {recommend} from './motionSizing'
import type {MotionStudy} from './motion'
import type {Product} from './motionCatalog'

self.onmessage=({data}:MessageEvent<{study:MotionStudy;library:Product[]}>)=>{
  try{ self.postMessage(recommend(data.study,data.library)) }
  catch{ self.postMessage(null) }
}
