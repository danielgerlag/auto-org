import DefaultTheme from 'vitepress/theme'
import { useData, withBase } from 'vitepress'
import { onMounted, watch } from 'vue'
import OrgWorkflowDiagram from './components/OrgWorkflowDiagram.vue'
import VerificationPlayground from './components/VerificationPlayground.vue'
import './custom.css'

export default {
  extends: DefaultTheme,
  setup() {
    const { isDark } = useData()
    onMounted(() => {
      watch(isDark, dark => {
        const theme = dark ? 'dark' : 'light'
        document.querySelector('link[rel="icon"]')?.setAttribute('href', withBase(`/auto-org-icon-${theme}.svg`))
        document.querySelector('link[rel="apple-touch-icon"]')?.setAttribute('href', withBase(`/auto-org-icon-${theme}-256.png`))
        document.querySelector('meta[name="theme-color"]')?.setAttribute('content', dark ? '#080d18' : '#ffffff')
      }, { immediate: true })
    })
  },
  enhanceApp({ app }: { app: any }) {
    app.component('OrgWorkflowDiagram', OrgWorkflowDiagram)
    app.component('VerificationPlayground', VerificationPlayground)
  }
}
