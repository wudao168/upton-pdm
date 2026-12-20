import themeCss from '../styles/tokens.css?raw'
import cycleCss from './cycleTime.css?raw'
import gageCss from '../components/gageStudy.css?raw'
import { fetchCalculatorReportPdf, PdmApiError } from '../api'
import { calculatorPdfTitle, type CalculatorPdfFields, type CalculatorReportType } from './calculatorPdfTitle'

const dialogCss = `
  .calculator-print-dialog {
    width: min(1200px, calc(100% - 32px));
    height: calc(100dvh - 32px);
    max-width: none;
    max-height: none;
    padding: 0;
    border: 0;
    border-radius: 20px;
    background: var(--pdm-surface);
    color: var(--pdm-text);
  }
  .calculator-print-dialog::backdrop { background: #0005; }
  .calculator-print-dialog[open] { display: flex; flex-direction: column; }
  .calculator-print-dialog header {
    display: flex; flex-wrap: wrap; gap: 8px; align-items: center;
    justify-content: space-between; padding: 12px 16px;
  }
  .calculator-print-dialog h2 { margin: 0; font-size: var(--pdm-font-size-heading); }
  .calculator-print-actions { display: flex; flex-wrap: wrap; gap: 8px; }
  .calculator-print-dialog [role='status']:empty { display: none; }
  .calculator-print-dialog [role='status'] { margin: 0; padding: 0 16px 8px; }
  .calculator-print-dialog .calculator-print-frame { flex: 1; min-height: 0; width: 100%; border: 0; }
`

const standalonePrintCss = `
  :root {
    --pdm-surface: #fff;
    --pdm-text: #162c27;
    --pdm-text-soft: #48605a;
    --pdm-border: #d7e1db;
    --pdm-theme-accent: #008a6b;
    --pdm-green: #15803d;
    --pdm-orange: #92400e;
    --pdm-danger: #a22b1c;
    color: var(--pdm-text);
    -webkit-print-color-adjust: exact;
    print-color-adjust: exact;
  }
  @page {
    size: A4 landscape;
    margin: 0 8mm 8mm;
    padding-top: 8mm;
    @bottom-left { content: ""; }
    @bottom-right { content: ""; }
    @bottom-center {
      content: counter(page) " / " counter(pages);
      font: 8pt/1.2 Arial, sans-serif;
    }
  }
  @media print {
    html.pdm-cycle-time-printing body > .cycle-time-print { page: auto; }
  }
  @media screen {
    body { margin: 0; padding: clamp(4px, 2vw, 8mm); background: #f2f4f3; }
    body > .cycle-time-print {
      display: block;
      box-sizing: border-box;
      max-width: 297mm;
      margin: auto;
      padding: 8mm;
      background: var(--pdm-surface);
    }
    .ct-paper-watermarks { display: none; }
  }
`

function preparePrintDocument(document: Document, title: string, report: HTMLElement) {
  document.open()
  document.write('<!doctype html><html lang="zh-CN" class="pdm-cycle-time-printing"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head><body></body></html>')
  document.title = title
  const style = document.createElement('style')
  style.textContent = [themeCss, cycleCss, gageCss, standalonePrintCss].join('\n')
  document.head.append(style)
  const content = document.importNode(report, true)
  document.body.append(content)
  document.close()
  return Promise.all([
    document.fonts?.ready,
    ...Array.from(content.querySelectorAll('img'), image => image.decode().catch(() => undefined)),
  ])
}

function previewButton(label: string, action: () => void) {
  const button = document.createElement('button')
  button.type = 'button'
  button.className = 'pdm-secondary-action'
  button.textContent = label
  button.addEventListener('click', action)
  return button
}

export async function showCalculatorPrintReport(report: HTMLElement, type: CalculatorReportType, token: string, fields: CalculatorPdfFields) {
  if (document.querySelector('.calculator-print-dialog[open]')) return
  const title = calculatorPdfTitle(type, fields)
  const snapshot = report.cloneNode(true) as HTMLElement
  const dialog = document.createElement('dialog')
  dialog.className = 'calculator-print-dialog'
  dialog.setAttribute('aria-label', '报告打印预览')
  const styles = document.createElement('style')
  styles.textContent = dialogCss
  const header = document.createElement('header')
  const heading = document.createElement('h2')
  heading.textContent = '报告打印预览'
  const actions = document.createElement('div')
  actions.className = 'calculator-print-actions'
  const status = document.createElement('p')
  status.setAttribute('role', 'status')
  const frame = document.createElement('iframe')
  frame.className = 'calculator-print-frame'
  frame.title = title
  const request = new AbortController()
  let pdfUrl: string | undefined
  let loadingPdf: Promise<string> | undefined

  const getPdfUrl = () => {
    loadingPdf ??= fetchCalculatorReportPdf(type, snapshot, token, request.signal).then(pdf => {
      request.signal.throwIfAborted()
      pdfUrl = URL.createObjectURL(pdf)
      return pdfUrl
    }).catch(error => {
      loadingPdf = undefined
      throw error
    })
    return loadingPdf
  }

  async function withPdf(button: HTMLButtonElement, action: (url: string) => void) {
    button.disabled = true
    status.textContent = '正在准备 PDF…'
    try {
      const url = await getPdfUrl()
      if (!dialog.open) return false
      status.textContent = ''
      action(url)
      return true
    } catch (error) {
      if (!request.signal.aborted) status.textContent = error instanceof PdmApiError ? error.message : '无法生成 PDF，请重试。'
      return false
    } finally {
      button.disabled = false
    }
  }

  async function print() {
    // A native dialog can block the report page in embedded browsers. Print from a separate window.
    const unavailable = '当前浏览器未能打开打印窗口，可点击「另存为 PDF」。'
    const popup = window.open('', '_blank')
    if (!popup) {
      status.textContent = unavailable
      return
    }
    try {
      popup.opener = null
      const printDocument = popup.document
      if ('CSSMarginRule' in window) {
        await preparePrintDocument(printDocument, title, snapshot)
        if (!popup.closed) popup.print()
      } else {
        // Firefox needs the fixed-layout document for current/total page numbers.
        const printed = await withPdf(printButton, url => {
          if (popup.closed) return
          printDocument.title = title
          printDocument.body.style.margin = '0'
          const pdf = printDocument.createElement('iframe')
          pdf.title = '报告打印预览'
          pdf.style.cssText = 'display:block;width:100%;height:100dvh;border:0'
          pdf.addEventListener('load', () => {
            try { pdf.contentWindow?.print() }
            catch { status.textContent = unavailable }
          }, { once: true })
          pdf.src = url
          printDocument.body.append(pdf)
        })
        if (!printed) popup.close()
      }
    } catch {
      popup.close()
      status.textContent = unavailable
    }
  }

  const printButton = previewButton('打印', () => { void print() })
  printButton.setAttribute('data-pdm-primary', '')
  // 同一预览重复另存时从 (2) 起编号。浏览器无法读取目标目录，既有文件冲突仍由保存端处理。
  let downloadNumber = 1
  const saveButton = previewButton('另存为 PDF', () => {
    void withPdf(saveButton, url => {
      const link = document.createElement('a')
      link.href = url
      const suffix = downloadNumber === 1 ? '' : ` (${downloadNumber})`
      link.download = `${title}${suffix}.pdf`
      link.click()
      downloadNumber++
    })
  })
  const closeButton = previewButton('关闭', () => dialog.close())
  actions.append(printButton, saveButton, closeButton)
  header.append(heading, actions)
  dialog.append(styles, header, status, frame)
  dialog.addEventListener('close', () => {
    request.abort()
    if (pdfUrl) URL.revokeObjectURL(pdfUrl)
    dialog.remove()
  }, { once: true })
  document.body.append(dialog)
  printButton.disabled = true
  try {
    dialog.showModal()
    const frameDocument = frame.contentDocument
    if (!frameDocument) throw new Error()
    await preparePrintDocument(frameDocument, title, snapshot)
    printButton.disabled = false
  } catch (error) {
    if (dialog.open) dialog.close()
    else dialog.remove()
    throw error
  }
}
