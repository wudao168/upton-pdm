<script setup lang="ts">
import { computed } from 'vue'
import { applyMaterial, applyYield, materialOptions, selectedPreset, fits, lubricationOptions, materials, modes, recommendFriction, short, standardFit, updateFriction, type NumericKey, type PressFit, type PressResult } from '../designTools/pressFit'

const props = defineProps<{ study: PressFit; result?: PressResult }>()
const s = computed(() => props.study)
const standard = computed(() => standardFit(Number(s.value.diameter),s.value.fit))
const recommendation = computed(() => recommendFriction(s.value))
type Field = readonly [NumericKey, string, string]
const dimensions = computed<Field[]>(() => {
  const mode = s.value.mode
  const fields: Field[] = mode === 'diameters' ? [['outer','轴外径','mm'],['bore','套内径','mm']] : [['diameter','配合直径','mm']]
  if (mode === 'direct') fields.push(['delta','直径过盈量','μm'])
  fields.push(['inner','轴内径（实心填 0）','mm'],['hub','套外径','mm'],['length','有效压合长度','mm'])
  if (mode==='diameters'||mode==='direct') fields.push(['spread','过盈量浮动','± μm'])
  return fields
})
const deviations = [['shaftLow','轴下偏差'],['shaftHigh','轴上偏差'],['holeLow','孔下偏差'],['holeHigh','孔上偏差']] as const
const materialFields = [['E','弹性模量 GPa'],['Nu','泊松比'],['Yield','屈服强度 MPa']] as const
const sides = [['shaft','轴'],['hub','套']] as const
const conditionFields: Field[] = [['friction','动摩擦系数 μ',''],['frictionSpread','摩擦系数浮动','±'],['limit','设备参考力','kN']]
const choices = [['Grade','牌号'],['Temper','热处理状态']] as const
function modeChanged(mode: PressFit['mode']) {
  const old = props.result?.g
  if (!old) return
  const m = s.value
  m.diameter = short(old.d)
  m.spread = short((old.max-old.min)/2)
  if (mode === 'direct') m.delta = short(old.delta)
  if (mode === 'diameters') {
    m.bore = short(old.d)
    m.outer = short(old.d + old.delta/1000)
  }
  if (mode === 'limits') for (const [key] of deviations) m[key] = short(old.offsets[key])
}
</script>

<template>
  <div class="gs-stack pf-form">
    <section class="gs-panel">
      <div class="gs-line"><h3>配合尺寸</h3>
        <el-select v-model="s.mode" aria-label="过盈量输入方式" @change="modeChanged">
          <el-option v-for="(name,key) in modes" :key="key" :label="name" :value="key"/>
        </el-select>
      </div>
      <div class="pf-fields">
        <label v-if="s.mode==='iso'">标准配合
          <el-select v-model="s.fit" aria-label="标准配合">
            <el-option v-for="fit in fits" :key="fit" :value="fit" :label="'H7/'+fit"/>
          </el-select>
        </label>
        <label v-for="[key,name,unit] in dimensions" :key="key">{{name}}
          <input v-model.trim="s[key]" :aria-label="name" inputmode="decimal" maxlength="24"><small>{{unit}}</small>
        </label>
      </div>
      <div v-if="s.mode==='limits'||s.mode==='iso'" class="pf-fields">
        <label v-for="[key,name] in deviations" :key="key">{{name}}
          <input v-if="s.mode==='limits'" v-model.trim="s[key]" :aria-label="name" inputmode="decimal" maxlength="24">
          <b v-else>{{standard?.[key] ?? '—'}}</b><small>μm</small>
        </label>
      </div>
      <small v-if="s.mode==='iso'">ISO 286-2 常用配合，3 mm ＜ 直径 ≤ 250 mm</small>
      <div class="gs-line"><span>直径过盈量</span>
        <b v-if="result" class="pf-delta">{{short(result.g.delta)}} μm （{{short(result.g.min)}} ～ {{short(result.g.max)}} μm）</b>
        <span v-else>待计算</span>
      </div>
    </section>
    <section class="gs-panel">
      <div class="gs-line"><h3>材料参数</h3><small>按牌号和状态预填，换材后请复核手动值</small></div>
      <table aria-label="轴套材料">
        <thead><tr><th>参数</th><th>压入件 · 轴</th><th>被压件 · 套</th></tr></thead>
        <tbody>
          <tr><th>材料</th>
            <td v-for="[side,label] in sides" :key="side">
              <el-select v-model="s[`${side}Material`]" :aria-label="label+'材料'" filterable allow-create default-first-option @change="applyMaterial(s,side)">
                <el-option v-for="(_,name) in materials" :key="name" :value="name"/>
              </el-select>
            </td>
          </tr>
          <tr v-for="[field,title] in choices" :key="field"><th>{{title}}</th>
            <td v-for="[side,label] in sides" :key="side">
              <el-select v-model="s[`${side}${field}`]" :aria-label="label+title" filterable allow-create default-first-option
                placeholder="选择或输入" @change="applyMaterial(s,side,field)">
                <el-option v-for="item in materialOptions(s,side,field)" :key="item" :value="item"/>
              </el-select>
            </td>
          </tr>
          <tr v-for="[key,name] in materialFields" :key="key"><th>{{name}}</th>
            <td v-for="[side,label] in sides" :key="side">
              <input v-model.trim="s[`${side}${key}`]" inputmode="decimal" maxlength="24" :aria-label="label+name" :placeholder="key==='Yield'?'选填':''" @input="key==='Yield' && (s[`${side}YieldBasis`] = '')">
            </td>
          </tr>
          <tr><th>屈服强度来源</th>
            <td v-for="[side,label] in sides" :key="side">
              <small v-if="s[`${side}YieldBasis`]">{{s[`${side}YieldBasis`]}}</small>
              <template v-else>
                <small>{{s[`${side}Yield`]?'手动输入':'未填写'}}</small>
                <button v-if="selectedPreset(s,side)" type="button" class="pdm-secondary-action"
                  :aria-label="label+'恢复屈服参考值'" @click="applyYield(s,side)">恢复参考</button>
              </template>
            </td>
          </tr>
        </tbody>
      </table>
    </section>
    <section class="gs-panel">
      <div class="gs-line pf-friction">
        <h3>压装工况</h3>
        <span role="status">{{s.frictionMode==='auto' ? (recommendation?(recommendation.estimated?'自动估算':'自动推荐'):'待匹配') : s.frictionMode==='saved'?'沿用原值':'手动输入'}}</span>
        <button v-if="s.frictionMode!=='auto'" class="pdm-secondary-action" type="button"
          :disabled="!recommendation" title="按当前材料和润滑状态恢复摩擦系数及浮动" @click="updateFriction(s,true)">恢复推荐</button>
      </div>
      <div class="pf-fields">
        <label>润滑状态
          <el-select v-model="s.lube" aria-label="润滑状态" filterable allow-create default-first-option @change="updateFriction(s)">
            <el-option v-for="name in lubricationOptions" :key="name" :value="name"/>
          </el-select>
        </label>
        <label v-for="[key,name,unit] in conditionFields" :key="key">{{name}}
          <input v-model.trim="s[key]" :aria-label="name" inputmode="decimal" maxlength="24" :placeholder="key==='limit'?'选填':''"
            @input="key !== 'limit' && (s.frictionMode='manual')">
          <small v-if="unit">{{unit}}</small>
        </label>
      </div>
      <small v-if="recommendation" class="pf-reference">
        {{recommendation.category}} · 参考 {{recommendation.range}} · 推荐 μ {{recommendation.friction}} ± {{recommendation.frictionSpread}} · {{recommendation.source}}
      </small>
      <small v-else class="pf-reference">{{s.lube==='未指定'?'请选择润滑状态':'此组合暂无参考值'}}，{{s.frictionMode==='auto'?'也可手动填写摩擦系数':'请核对保留的摩擦系数及浮动'}}。</small>
      <small>{{s.frictionMode==='auto'?'按材料类别与润滑估算，未区分热处理。可按试装结果修改。':'已保留系数及浮动，切换材料或润滑状态后请复核。'}}</small>
    </section>
  </div>
</template>

<style scoped>
.pf-form .pf-friction{min-height:28px}
.pf-friction span{color:var(--pdm-theme-accent)}
.pf-friction button{margin-left:auto}
.pf-fields{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,205px),1fr));gap:9px 12px}
.pf-form .pf-fields :is(input,.el-select,b){min-width:0;flex:1;width:100%}
@layer pdm-button-sizing {
  .pf-form .pf-fields input[inputmode=decimal]{border-radius:999px !important}
}
.pf-form .pf-fields b{text-align:center}
.pf-form .gs-line>.el-select{width:min(164px,100%)}
.pf-form .pf-delta{margin-left:auto;color:var(--pdm-theme-accent)}
.pf-form td :deep(.el-select__wrapper){min-height:24px;height:24px}
.pf-form td :deep(.el-select__selected-item){text-align:center}
.pf-form .gs-panel table{min-width:0}
</style>
