import { readFileSync } from 'node:fs'
import { mount } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import CalculatorPrintFrame from '../src/components/CalculatorPrintFrame.vue'
import { fetchCalculatorReportPdf } from '../src/api'
import { calculatorPdfTitle } from '../src/designTools/calculatorPdfTitle'
import { preparePrint } from '../src/designTools/cycleTimeChart'
import { run, type CycleTimeConfig } from '../src/designTools/cycleTimeEngine'

const layout = readFileSync('src/designTools/cycleTime.css', 'utf8')

it('exports the selected Gantt grouping, cycle and zoom while keeping the report totals', () => {
  const config: CycleTimeConfig = {
    project: { number: 'CT-026', name: '检测线', customer: '', author: '', notes: '' },
    quantity: 4, feed: 12, feedQuantity: 2, stations: 1, resources: [], sharedResources: [],
    steps: [
      { id: 'load', name: '上料', resource: '检测站', resources: ['检测站'], duration: 3, preds: [], sync: '', handoff: 'none', target: '', buffer: '' },
      { id: 'test', name: '检测', resource: '检测站', resources: ['检测站'], duration: 4, preds: ['load'], sync: '', handoff: 'none', target: '', buffer: '' },
    ],
  }
  const result = run(config)
  const report = document.createElement('div')
  preparePrint(report, config, result, { chart: { view: 'step', cycle: 2, zoom: 4 } })
  expect([...report.querySelectorAll('h1')].map(title => title.textContent)).toEqual(['节拍分析报告 / Cycle Time Report'])
  const chart = [...report.querySelectorAll('section')].find(section => section.querySelector('h2')?.textContent === '工序甘特图')!
  expect(chart.querySelector('.ct-paper-section-head')?.textContent).toContain('按步骤 · 第 2 循环 · 第 3–4 件 · 400%')
  expect(chart.querySelector('.ct-legend')?.textContent).toContain('C2')
  expect(chart.textContent).not.toContain('C1')
  expect(chart.querySelector('.ct-paper-caption')?.textContent).toContain('9.5–14.25 s')
  expect(report.textContent).toContain('第 1 循环 · 第 1–2 件')

  preparePrint(report, config, result, { chart: { view: 'resource', expanded: new Set(['检测站']) } })
  const expanded = report.querySelector('.ct-paper-chart')!
  expect([...expanded.querySelectorAll('text title')].map(title => title.textContent)).toEqual(['检测站', '上料', '检测', '成品出线 / Output'])
  preparePrint(report, config, result)
  expect([...report.querySelectorAll('.ct-paper-chart text title')].map(title => title.textContent)).toEqual(['检测站', '成品出线 / Output'])
})

it('names cycle time PDFs with the analysis label and business date', () => {
  expect(calculatorPdfTitle('cycle-time', { project: 'CT/026', product: '检测线', detail: '历史方案', date: '2026-12-09' }))
    .toBe('CT-026_节拍分析_检测线_历史方案_2026-12-09')
  expect(calculatorPdfTitle('cycle-time', { project: '', detail: '方案1', date: '2026-12-09' }))
    .toBe('无项目号_节拍分析_方案1_2026-12-09')
})

it('keeps the calculator reports within 10 mm and reserves the bottom center for page counts', () => {
  const start = layout.indexOf('@page pdm-cycle-time')
  const page = layout.slice(start, layout.indexOf('@media print', start))
  const rule = page.match(/\bmargin:\s*([\d.]+mm(?:\s+[\d.]+mm){0,3})\s*;/)
  expect(rule).not.toBeNull()
  const margins = rule![1].split(/\s+/).map(value => Number.parseFloat(value))
  expect(margins.every(value => value > 0 && value <= 10)).toBe(true)
  expect(page).toMatch(/@bottom-center\s*\{\s*content:\s*counter\(page\)\s*" \/ "\s*counter\(pages\)/)
  for (const area of ['top-left', 'top-center', 'top-right', 'bottom-left', 'bottom-right']) {
    expect(page).toMatch(new RegExp(`@${area}\\s*\\{\\s*content:\\s*""`))
  }
})

it('reserves a nonwrapping field for the complete Cg/Cgk document number', () => {
  const documentNumber = 'CG-3453E29E-4BDE-40BA-8FB8-B58110C82E89'
  const frame = mount(CalculatorPrintFrame, {
    props: { printing: true, title: '量具能力分析报告', meta: ['项目', '产品', '测量项目'], documentNumber },
  })
  try {
    expect(frame.get('.ct-paper-page-meta.has-document-number .ct-paper-document-number').text()).toBe(documentNumber)
    expect(layout).toMatch(/\.has-document-number\s*\{[^}]*grid-template-columns:[^;}]*max-content/)
    expect(layout).toMatch(/\.ct-paper-document-number\s*\{[^}]*white-space:\s*nowrap/)
    expect(frame.find('tfoot, .ct-paper-footer').exists()).toBe(false)
  } finally {
    frame.unmount()
  }
})

it('returns PDF bytes on demand and preserves the Chinese renderer error on failure', async () => {
  const report = document.createElement('div')
  report.className = 'cycle-time-print'
  report.textContent = '节拍分析报告'
  const fetchPdf = vi.fn()
    .mockResolvedValueOnce(new Response('%PDF-1.7', { headers: { 'Content-Type': 'application/pdf' } }))
    .mockResolvedValueOnce(new Response(JSON.stringify({ detail: '报告 PDF 生成失败，请稍后重试。' }), { status: 400 }))
  const download = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined)
  vi.stubGlobal('fetch', fetchPdf)
  try {
    const read = () => fetchCalculatorReportPdf('cycle-time', report, 'test-token', new AbortController().signal)
    expect(await read()).toMatchObject({ size: 8, type: 'application/pdf' })
    const [requestUrl, request] = fetchPdf.mock.calls[0]
    expect(requestUrl).toMatch(/\/api\/design-tools\/cycle-time\/print$/)
    expect(request.headers.get('Authorization')).toBe('Bearer test-token')
    expect(JSON.parse(request.body).markup).toContain(report.textContent)
    expect(download).not.toHaveBeenCalled()
    await expect(read()).rejects.toThrow('报告 PDF 生成失败，请稍后重试。')
  } finally {
    vi.unstubAllGlobals()
    download.mockRestore()
  }
})
