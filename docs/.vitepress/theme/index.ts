import DefaultTheme from 'vitepress/theme'
import OrgWorkflowDiagram from './components/OrgWorkflowDiagram.vue'
import VerificationPlayground from './components/VerificationPlayground.vue'
import './custom.css'

export default {
  extends: DefaultTheme,
  enhanceApp({ app }: { app: any }) {
    app.component('OrgWorkflowDiagram', OrgWorkflowDiagram)
    app.component('VerificationPlayground', VerificationPlayground)
  }
}
