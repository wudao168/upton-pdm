import { beforeEach, vi } from 'vitest'
import { config } from '@vue/test-utils'
import { h } from 'vue'
import { stockedMaterial } from '../src/materialStockPlans'

// Icon rendering belongs to browser coverage. Keep component tests on the same
// Vue instance when the icon package and the test runner resolve Vue differently.
vi.mock('@lucide/vue', async importOriginal => {
  const icons = await importOriginal<Record<string, unknown>>()
  const icon = { render: () => h('svg', { fill: 'none' }) }
  return { ...Object.fromEntries(Object.keys(icons).map(name => [name, icon])), createLucideIcon: () => icon }
})

config.global.directives['stocked-material'] = stockedMaterial

class ResizeObserverMock {
  observe() {}
  unobserve() {}
  disconnect() {}
}

class IntersectionObserverMock {
  readonly root = null
  readonly rootMargin = ''
  readonly thresholds = []
  observe() {}
  unobserve() {}
  disconnect() {}
  takeRecords() { return [] }
}

vi.stubGlobal('ResizeObserver', ResizeObserverMock)
vi.stubGlobal('IntersectionObserver', IntersectionObserverMock)
// Some suites restore global stubs after each test; browser observers are still needed by shared controls.
beforeEach(() => {
  vi.stubGlobal('ResizeObserver', ResizeObserverMock)
  vi.stubGlobal('IntersectionObserver', IntersectionObserverMock)
})
vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new Error('API offline in unit tests')))
Object.defineProperty(window, 'matchMedia', {
  writable: true,
  value: vi.fn().mockImplementation((query: string) => ({
    matches: false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  })),
})
