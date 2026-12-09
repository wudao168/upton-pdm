export function normalizedFileName(fileName: string) {
  return fileName.trim().toLocaleLowerCase('zh-CN')
}

export function projectFileExtension(fileName: string) {
  const extensionIndex = fileName.lastIndexOf('.')
  return extensionIndex > 0 ? normalizedFileName(fileName.slice(extensionIndex)) : ''
}

function dateTimeSuffix(now = new Date()) {
  const part = (value: number) => String(value).padStart(2, '0')
  return `${now.getFullYear()}${part(now.getMonth() + 1)}${part(now.getDate())}-${part(now.getHours())}${part(now.getMinutes())}${part(now.getSeconds())}`
}

export function fileWithDateSuffix(file: File, usedNames: Set<string>) {
  const extensionIndex = file.name.lastIndexOf('.')
  const baseName = extensionIndex > 0 ? file.name.slice(0, extensionIndex) : file.name
  const extension = extensionIndex > 0 ? file.name.slice(extensionIndex) : ''
  const suffix = dateTimeSuffix()
  let sequence = 1
  let fileName = `${baseName}_${suffix}${extension}`
  while (usedNames.has(normalizedFileName(fileName))) {
    sequence += 1
    fileName = `${baseName}_${suffix}-${sequence}${extension}`
  }
  return new File([file], fileName, { type: file.type, lastModified: file.lastModified })
}
