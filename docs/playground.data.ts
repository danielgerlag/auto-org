import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { createHighlighter } from 'shiki'
import { defineLoader } from 'vitepress'
import grammar from '../editors/vscode-aorg/syntaxes/aorg.tmLanguage.json'

const recording = fileURLToPath(new URL('../examples/RefundPlayground/playground.trace.json', import.meta.url))

// Tokenize at build time so the browser only needs the recorded results and colored spans.
export default defineLoader({
  watch: [recording],
  async load() {
    const trace = JSON.parse(readFileSync(recording, 'utf8'))
    const themes = { light: 'github-light', dark: 'tokyo-night' }
    const highlighter = await createHighlighter({
      themes: Object.values(themes),
      langs: [{ ...grammar, name: 'aorg' }]
    })
    try {
      for (const variant of trace.variants) {
        variant.lines = highlighter.codeToTokensWithThemes(variant.source.trimEnd(), { lang: 'aorg', themes })
          .map(line => line.map(({ content, variants }) => [content, variants.light.color, variants.dark.color]))
      }
      return trace
    } finally {
      highlighter.dispose()
    }
  }
})
