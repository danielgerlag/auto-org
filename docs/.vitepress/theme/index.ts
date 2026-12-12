import DefaultTheme from 'vitepress/theme'
import OrgWorkflowDiagram from './components/OrgWorkflowDiagram.vue'
import './custom.css'

export default {
  extends: DefaultTheme,
  enhanceApp({ app }: { app: any }) {
    app.component('OrgWorkflowDiagram', OrgWorkflowDiagram)
  }
}
