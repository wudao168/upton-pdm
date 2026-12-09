import { projectHeaderCss, projectHeaderHtml, type ProjectExportMetadata } from './exportFormat'

export interface ValidationPlanPrintData {
  header: ProjectExportMetadata
  items: Array<{
    categoryName: string
    validationContent: string
    validationStandard: string
    informationSource: string
    validationDate: string | null
    result: string
    reviewer: string
    responsiblePerson: string
    remark: string
  }>
}

const escapeHtml = (value: string | null) => (value ?? '').replace(/[&<>"']/g, character =>
  ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[character]!)

const columns = ['序号', '验证内容', '验证标准', '信息来源', '验证日期', '结果（如有数据需填入）', '审核人', '责任人', '备注']
const signatures = ['项目经理', '机械负责人', '电气负责人', '装配钳工', '调试工程师', '生产经理', '技术经理', '质量经理']

export function validationPlanPrintHtml({ header, items }: ValidationPlanPrintData): string {
  const groups = new Map<string, typeof items>()
  for (const item of items) {
    if (!groups.has(item.categoryName)) groups.set(item.categoryName, [])
    groups.get(item.categoryName)!.push(item)
  }
  let sequence = 0
  const rows = [...groups].map(([category, entries]) => {
    const details = entries.map(item => {
      const cells = [String(++sequence), item.validationContent, item.validationStandard, item.informationSource,
        item.validationDate, item.result, item.reviewer, item.responsiblePerson, item.remark]
      return '<tr>' + cells.map(cell => '<td>' + escapeHtml(cell) + '</td>').join('') + '</tr>'
    }).join('')
    return '<tr class="category"><th colspan="9" scope="rowgroup">' + escapeHtml(category) + '</th></tr>' + details
  }).join('')
  const blanks = Array.from({ length: 5 }, () => '<tr><td>' + (++sequence) + '</td>' + '<td></td>'.repeat(8) + '</tr>').join('')
  return `<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>${escapeHtml(header.title)}</title><style>
    ${projectHeaderCss}
    @page{size:A4 landscape;margin:8mm;@bottom-right{content:"第 " counter(page) " 页 / 共 " counter(pages) " 页";font-size:9px}}
    *{box-sizing:border-box}body{margin:0;color:#243e66;font:11px/1.45 "Microsoft YaHei",sans-serif;print-color-adjust:exact}
    table{width:100%;table-layout:fixed;border-collapse:collapse}thead{display:table-header-group}
    th,td{border:1px solid #bbc9da;padding:5px;text-align:center;vertical-align:middle;overflow-wrap:anywhere;white-space:pre-wrap}
    th{background:#f1f5fa}.category th{text-align:left}.category{break-after:avoid}tr{break-inside:avoid}
    .review{break-inside:avoid;margin-top:12px}.signatures td{height:36px}.toolbar{text-align:right;margin-bottom:10px}
    @media screen{body{max-width:1120px;margin:16px auto;padding:0 12px}}
    @media print{.toolbar{display:none}}
    </style></head><body>
    <div class="toolbar"><button type="button" onclick="window.print()">打印 / 另存为 PDF</button></div>
    ${projectHeaderHtml(header)}
    <table><colgroup>${[5, 22, 19, 9, 10, 14, 7, 7, 7].map(width => '<col style="width:' + width + '%">').join('')}</colgroup>
    <thead><tr>${columns.map(column => '<th scope="col">' + column + '</th>').join('')}</tr></thead><tbody>${rows}${blanks}</tbody></table>
    <section class="review"><p>评审结果　□ 本次项目验证计划通过　　□ 本次项目验证计划不通过</p>
    <table class="signatures" aria-label="会签"><thead><tr>${signatures.map(person => '<th scope="col">' + person + '</th>').join('')}</tr></thead><tbody><tr>${'<td></td>'.repeat(signatures.length)}</tr></tbody></table>
    <p>签字确认前须核对验证内容及结果，技术经理和质量经理负责监督和确认。</p></section>
    <script>window.addEventListener('load',()=>window.print())<\/script></body></html>`
}
