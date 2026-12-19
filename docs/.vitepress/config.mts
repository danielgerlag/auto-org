import { readFileSync } from 'node:fs'
import { dirname, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { defineConfig } from 'vitepress'

const __dirname = dirname(fileURLToPath(import.meta.url))
const aorgGrammarPath = resolve(__dirname, '../../editors/vscode-aorg/syntaxes/aorg.tmLanguage.json')
const rawAorgGrammar = JSON.parse(readFileSync(aorgGrammarPath, 'utf-8'))

const aorgLanguage = {
  ...rawAorgGrammar,
  name: 'aorg',
  aliases: ['.aorg']
}

const aorgOutputLanguage = {
  name: 'aorg-output',
  scopeName: 'source.aorg-output',
  patterns: [
    { match: '\\[(?:ERROR)\\]|\\b(?:FAIL|VIOLATED|VIOLATION|COUNTEREXAMPLE)\\b|\\bAORG\\d{3}\\b', name: 'markup.deleted.aorg-output' },
    { match: '\\[(?:OK)\\]|\\b(?:PASS|PROVED)\\b|✓', name: 'markup.inserted.aorg-output' },
    { match: '\\[(?:WARN)\\]', name: 'markup.changed.aorg-output' },
    { match: '\\[(?:PARSE|STATIC|SMT|MODEL|COVER|REDUCE|BOUNDS|LIMITS|ASSUME|PROPERTY|EFFECT|TRIGGER|INDUCT|MATRIX)\\]', name: 'keyword.control.aorg-output' },
    { match: '\\bStep \\d+:', name: 'entity.name.function.aorg-output' },
    { match: '\\b(?:states|transitions|handlers|branches|decision_rows|contract|law|keys)=', name: 'variable.parameter.aorg-output' },
    { match: '"(?:\\\\.|[^"\\\\])*"', name: 'string.quoted.double.aorg-output' },
    { match: '\\b\\d+(?:\\.\\d+)?(?:ms|s)?\\b', name: 'constant.numeric.aorg-output' },
    { match: '->|=>|<=|>=|==|!=|&&|\\|\\|', name: 'keyword.operator.aorg-output' },
    { match: '^\\s*[~+-]\\s', name: 'markup.changed.aorg-output' }
  ]
}

export default defineConfig({
  title: 'auto-org',
  description: 'Autonomous Organization Language (.aorg). Prompting is advice. Topology is law.',
  base: '/',
  appearance: 'dark',
  lastUpdated: true,
  cleanUrls: true,
  srcExclude: ['README.md'],

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: '/logo.svg' }],
    ['meta', { name: 'theme-color', content: '#080d18' }]
  ],

  markdown: {
    theme: {
      light: 'github-light',
      dark: 'tokyo-night'
    },
    languages: [aorgLanguage, aorgOutputLanguage]
  },

  themeConfig: {
    logo: '/logo.svg',
    siteTitle: 'auto-org',

    search: {
      provider: 'local'
    },

    outline: {
      level: [2, 3],
      label: 'On this page'
    },

    editLink: {
      pattern: 'https://github.com/danielgerlag/auto-org/edit/main/docs/:path',
      text: 'Edit this page on GitHub'
    },

    socialLinks: [
      { icon: 'github', link: 'https://github.com/danielgerlag/auto-org' }
    ],

    footer: {
      message: 'Prompting is Advice; Topology is Law.',
      copyright: 'auto-org · Autonomous Organization Language'
    },

    nav: [
      {
        text: 'Start',
        items: [
          { text: 'Overview', link: '/overview' },
          { text: 'Installing', link: '/installing' },
          { text: 'Language Basics', link: '/language-tutorial' },
          { text: 'Verification Walkthrough', link: '/verification-walkthrough' },
          { text: 'Running with aorg-server', link: '/server-tutorial' }
        ]
      },
      {
        text: 'SDKs',
        items: [
          { text: '.NET SDK (MAF)', link: '/maf-guide' },
          { text: 'Python SDK (LangGraph)', link: '/langgraph-guide' }
        ]
      },
      {
        text: 'Language',
        items: [
          { text: 'Language Reference Index', link: '/language' },
          { text: 'Lexical Grammar & Reserved Words', link: '/language/lexical-and-keywords' },
          { text: 'Core Declarations', link: '/language/declarations' },
          { text: 'Judges, Decisions, Agents & Actors', link: '/language/cognition-and-actors' },
          { text: 'Verification, Learning & Enterprise', link: '/language/verification-and-enterprise' },
          { text: 'Expressions & Diagnostics (AORG001-025)', link: '/language/expressions-and-diagnostics' }
        ]
      },
      {
        text: 'Verification',
        items: [
          { text: 'Overview & Verification Layers', link: '/verification' },
          { text: 'Verification Walkthrough', link: '/verification-walkthrough' },
          { text: 'Bounded Model Checking & Testing', link: '/verification/model-checking' },
          { text: 'Unbounded Proofs (aorg prove)', link: '/verification/unbounded-proofs' },
          { text: 'Assurance Policies & Certificates', link: '/verification/certificates-and-trust' },
          { text: 'External Verifiers & Assurance', link: '/verification/external-and-assurance' },
          { text: 'Examples Verification Dashboard', link: '/dashboard/', target: '_self' }
        ]
      },
      {
        text: 'Reference',
        items: [
          {
            text: 'Deployment',
            items: [
              { text: 'No-Code Server (aorg-server)', link: '/server' },
              { text: 'Deploying Custom SDK Apps', link: '/deploy-sdk' },
              { text: 'Deploying to Azure', link: '/deploy-azure' },
              { text: 'Deploying to AWS', link: '/deploy-aws' },
              { text: 'Deploying to Google Cloud', link: '/deploy-gcp' },
              { text: 'Deploying to Kubernetes', link: '/deploy-kubernetes' }
            ]
          },
          {
            text: 'Platform & Runtimes',
            items: [
              { text: 'Memory & Bindings', link: '/memory' },
              { text: 'Persistence & Recovery', link: '/persistence' },
              { text: 'Portable Agent Sandboxes', link: '/sandboxes' },
              { text: 'OpenTelemetry & Replay', link: '/observability' },
              { text: 'Learning, Curation & Shadow Mode', link: '/learning-and-curation' },
              { text: 'Enterprise-Scale Composition', link: '/enterprise-scale' },
              { text: 'Testing & Simulation', link: '/testing' },
              { text: 'Runtimes Overview', link: '/runtimes' },
              { text: 'Amazon Bedrock', link: '/bedrock' },
              { text: 'OpenRouter', link: '/openrouter' },
              { text: 'Google Vertex AI', link: '/vertex' },
              { text: 'GitHub Copilot', link: '/copilot' },
              { text: 'Runtime Target Spec', link: '/runtime-target-spec' },
              { text: 'CLI & Authoring Skills', link: '/cli' },
              { text: 'VS Code Extension', link: '/vscode-extension' }
            ]
          }
        ]
      },
      {
        text: 'Examples',
        items: [
          { text: 'Examples', link: '/examples' },
          { text: '6-Level Learning Curve', link: '/learning-curve' },
          { text: 'Live Treasury Bank', link: '/live-treasury-bank' },
          { text: 'MicroSaaS Company', link: '/micro-saas-company' },
          { text: 'Memory Compartments', link: '/memory-compartments' },
          { text: 'GitHub Software Factory', link: '/github-factory-tutorial' },
          { text: 'Self-Learning Loop', link: '/self-learning-tutorial' }
        ]
      }
    ],

    sidebar: [
      {
        text: 'Start',
        collapsed: false,
        items: [
          { text: 'Overview', link: '/overview' },
          { text: 'Installing', link: '/installing' },
          { text: 'Language Basics', link: '/language-tutorial' },
          { text: 'Verification Walkthrough', link: '/verification-walkthrough' },
          { text: 'Running with aorg-server', link: '/server-tutorial' }
        ]
      },
      {
        text: 'SDKs',
        collapsed: false,
        items: [
          { text: '.NET SDK (MAF)', link: '/maf-guide' },
          { text: 'Python SDK (LangGraph)', link: '/langgraph-guide' }
        ]
      },
      {
        text: 'Examples',
        collapsed: false,
        items: [
          { text: 'Examples', link: '/examples' },
          { text: '6-Level Learning Curve', link: '/learning-curve' },
          { text: 'Live Treasury Bank', link: '/live-treasury-bank' },
          { text: 'MicroSaaS Company', link: '/micro-saas-company' },
          { text: 'Memory Compartments', link: '/memory-compartments' },
          { text: 'GitHub Software Factory', link: '/github-factory-tutorial' },
          { text: 'Self-Learning Loop', link: '/self-learning-tutorial' }
        ]
      },
      {
        text: 'Formal Verification',
        collapsed: false,
        items: [
          { text: 'Overview & Layers', link: '/verification' },
          { text: 'Bounded Model Checking & Testing', link: '/verification/model-checking' },
          { text: 'Unbounded Proofs (aorg prove)', link: '/verification/unbounded-proofs' },
          { text: 'Assurance Policies & Certificates', link: '/verification/certificates-and-trust' },
          { text: 'External Verifiers & Assurance', link: '/verification/external-and-assurance' }
        ]
      },
      {
        text: 'Core Concepts',
        collapsed: false,
        items: [
          { text: 'Memory & Bindings', link: '/memory' },
          { text: 'Persistence & Recovery', link: '/persistence' },
          { text: 'Portable Agent Sandboxes', link: '/sandboxes' },
          { text: 'OpenTelemetry & Replay', link: '/observability' },
          { text: 'Learning, Curation & Shadow Mode', link: '/learning-and-curation' },
          { text: 'Enterprise-Scale Composition', link: '/enterprise-scale' },
          { text: 'Testing & Simulation', link: '/testing' }
        ]
      },
      {
        text: 'Reference',
        collapsed: false,
        items: [
          {
            text: 'Language Reference',
            collapsed: false,
            items: [
              { text: 'Index & Declaration Map', link: '/language' },
              { text: 'Lexical Grammar & Reserved Words', link: '/language/lexical-and-keywords' },
              { text: 'Core Declarations', link: '/language/declarations' },
              { text: 'Judges, Decisions, Agents & Actors', link: '/language/cognition-and-actors' },
              { text: 'Verification, Learning & Enterprise', link: '/language/verification-and-enterprise' },
              { text: 'Expressions & Diagnostics', link: '/language/expressions-and-diagnostics' }
            ]
          },
          {
            text: 'Deployment',
            collapsed: false,
            items: [
              { text: 'No-Code Server (aorg-server)', link: '/server' },
              { text: 'Deploying Custom SDK Apps', link: '/deploy-sdk' },
              { text: 'Deploying to Azure', link: '/deploy-azure' },
              { text: 'Deploying to AWS', link: '/deploy-aws' },
              { text: 'Deploying to Google Cloud', link: '/deploy-gcp' },
              { text: 'Deploying to Kubernetes', link: '/deploy-kubernetes' }
            ]
          },
          { text: 'Runtimes Overview', link: '/runtimes' },
          { text: 'Amazon Bedrock', link: '/bedrock' },
          { text: 'OpenRouter', link: '/openrouter' },
          { text: 'Google Vertex AI', link: '/vertex' },
          { text: 'GitHub Copilot', link: '/copilot' },
          { text: 'Runtime Target Spec', link: '/runtime-target-spec' },
          { text: 'CLI & Authoring Skills', link: '/cli' },
          { text: 'VS Code Extension', link: '/vscode-extension' }
        ]
      }
    ]
  }
})
