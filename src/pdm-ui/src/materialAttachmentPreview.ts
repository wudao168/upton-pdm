export const materialAttachmentPreviewWidth = 'min(1120px, calc(100vw - 24px))'
export const materialAttachmentPreviewTableHeight = 'min(28vh, 240px)'

export function materialAttachmentPreviewKind(fileName: string) {
  if (/\.pdf$/i.test(fileName)) return 'pdf'
  if (/\.(step|stp)$/i.test(fileName)) return 'step'
  if (/\.(png|jpe?g|gif|webp|bmp)$/i.test(fileName)) return 'image'
  if (/\.sld(asm|prt|drw)$/i.test(fileName)) return 'solidworks'
  return null
}
