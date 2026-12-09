import { describe,it,expect } from 'vitest'
import { fresh,analyze,pasted,timing } from '../src/gageStudy'
const sample=()=>({...fresh('甲'),values:Array.from({length:50},(_,i)=>String(10+(i%5)*.001)),reference:'10',tolerance:'.1'})
describe('量具分析',()=>{
 it('计算样本标准差、偏倚和通用公式，支持独立阈值',()=>{
   const d=sample(),a=analyze(d).result!
   expect(a.mean).toBeCloseTo(10.002,10);expect(a.sd).toBeCloseTo(.01/7,10)
   expect(a.cg).toBeCloseTo(7/3,10);expect(a.cgk).toBeCloseTo(1.866666667,8)
   expect(analyze({...d,limits:true,upper:'10.05',lower:'9.95'}).result?.cg).toBeCloseTo(a.cg,10)
   expect(analyze({...d,cgMin:String(a.cg),strict:true}).result?.passG).toBe(false)
   expect(analyze({...d,cgMin:String(a.cg)}).result?.passG).toBe(true)
   expect(analyze({...d,reference:'11'}).result!.cgk).toBeLessThan(0)
   expect(analyze({...d,sigma:'4'}).result!.cg).toBeCloseTo(3.5)
 })
 it('拒绝缺测、非数字、非正公差、样本不足及零标准差',()=>{
   const d=sample()
   for(const v of [d.values.map(()=>''),d.values.map(()=>'0'),d.values.slice(0,9),['坏数据',...d.values]])expect(analyze({...d,values:v}).error).toBeTruthy()
   expect(analyze({...d,tolerance:'0'}).error).toBeTruthy()
 })
 it('Excel 多列依序展开，保留零值并拒绝跳过空单元格',()=>{
   expect(pasted('0\t3\n1\t4\n2\t5')).toEqual(['0','1','2','3','4','5'])
   expect(pasted('1\t\t3')).toBeNull()
   expect(pasted('0\t3\r\n1\t4\r\n\t\r\n  ')).toEqual(['0','1','3','4'])
   expect(pasted('1\r\n2\t\r\n')).toBeNull()
   expect(pasted('1\n\n2')).toBeNull()
   expect(pasted('\t\r\n  ')).toEqual([])
   expect(pasted('0    1.020    -2')).toEqual(['0','1.020','-2'])
 })
 it('计算跨日实际工时、预计时间、平均节拍',()=>{
   expect(timing({...sample(),seconds:'30',start:'2026-12-08T23:50:00',end:'2026-12-09T00:16:00'})).toMatchObject({actual:'26 分钟',expected:'25 分钟',delta:'1 分钟',average:'31.2 秒'})
 })
})
