import { readFileSync } from 'node:fs'
import { mount } from '@vue/test-utils'
import { expect, it, vi } from 'vitest'
import CalculatorPrintFrame from '../src/components/CalculatorPrintFrame.vue'
import { fetchCalculatorReportPdf } from '../src/api'

const layout = readFileSync('src/designTools/cycleTime.css', 'utf8')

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
  report.textContent = '生产节拍分析报告'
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
