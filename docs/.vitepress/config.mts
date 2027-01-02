import { bundledThemes } from 'shiki'
import { defineConfig } from 'vitepress'
// Imported (not read from disk) so the dev server restarts when the grammar changes.
import rawAorgGrammar from '../../editors/vscode-aorg/syntaxes/aorg.tmLanguage.json'

const messagingPages = [
  { text: 'Overview', link: '/messaging/overview' },
  { text: 'Process orders with Kafka', link: '/messaging/getting-started' },
  { text: 'Message mappings', link: '/messaging' },
  { text: 'Kafka', link: '/messaging/kafka' },
  { text: 'AMQP 1.0', link: '/messaging/amqp' },
  { text: 'AWS SQS and SNS', link: '/messaging/aws' },
  { text: 'Azure Storage Queues', link: '/messaging/azure-storage' },
  { text: 'Scaling and reliability', link: '/messaging/scaling' },
  { text: 'Build a provider', link: '/messaging/providers' }
]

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

// github-light leaves punctuation uncolored; give .aorg brackets and separators their own colors.
const githubLight = (await bundledThemes['github-light']()).default
const aorgLightTheme = {
  ...githubLight,
  name: 'github-light-aorg',
  tokenColors: [
    ...(githubLight.tokenColors ?? []),
    {
      scope: ['source.aorg punctuation.section', 'source.aorg punctuation.definition.typeparameters'],
      settings: { foreground: '#e36209' }
    },
    {
      scope: ['source.aorg punctuation.separator', 'source.aorg punctuation.terminator', 'source.aorg punctuation.accessor'],
      settings: { foreground: '#6a737d' }
    }
  ]
}

const startPages = [
  { text: 'Overview', link: '/overview' },
  { text: 'Core concepts', link: '/core-concepts' },
  { text: 'Installing', link: '/installing' },
  { text: 'VS Code Extension (optional)', link: '/vscode-extension' },
  { text: 'Language Basics', link: '/language-tutorial' },
  { text: 'Verification Walkthrough', link: '/verification-walkthrough' },
  { text: 'Working Paper', link: '/paper' },
  { text: 'Running with aorg-server', link: '/server-tutorial' }
]

const aiAppPages = [
  { text: 'Get Started', link: '/ai-apps' },
  { text: 'Tutorial: Your Other Apps', link: '/ai-apps/tutorial' },
  { text: 'How It Works', link: '/ai-apps/how-it-works' },
  { text: 'Tools, Models & Secrets', link: '/ai-apps/connect' },
  { text: 'Approvals & Safety', link: '/ai-apps/approvals' },
  { text: 'Run on a Server', link: '/ai-apps-remote' }
]

export default defineConfig({
  title: 'auto-org',
  description: 'Program autonomous organizations with AI agents, stateful actors, and human teams.',
  base: '/',
  appearance: 'dark',
  lastUpdated: true,
  cleanUrls: true,
  srcExclude: ['README.md'],

  head: [
    ['link', { rel: 'icon', type: 'image/svg+xml', href: '/auto-org-icon-dark.svg' }],
    ['link', { rel: 'apple-touch-icon', href: '/auto-org-icon-dark-256.png' }],
    ['meta', { name: 'theme-color', content: '#080d18' }]
  ],

  markdown: {
    theme: {
      light: aorgLightTheme,
      dark: 'tokyo-night'
    },
    languages: [aorgLanguage, aorgOutputLanguage]
  },

  themeConfig: {
    logo: {
      light: '/auto-org-mark-light.svg',
      dark: '/auto-org-mark-dark.svg',
      alt: 'auto-org'
    },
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
      { icon: 'github', link: 'https://github.com/danielgerlag/auto-org' },
      { icon: 'discord', link: 'https://discord.gg/39d3tYAwgY', ariaLabel: 'Discord' },
      { icon: 'youtube', link: 'https://www.youtube.com/@auto-org', ariaLabel: 'YouTube' }
    ],

    footer: {
      message: 'Rules enforced by math, not prompts.',
      copyright: 'auto-org · Autonomous Organization Language'
    },

    nav: [
      {
        text: 'Start',
        items: startPages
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
          { text: 'Working Paper', link: '/paper' },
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
              { text: 'Server: Bindings & WASM', link: '/server/bindings' },
              { text: 'Server: HTTP API & Durable Inbox', link: '/server/http-api' },
              { text: 'Server: Clustering & Security', link: '/server/clustering-and-security' },
              { text: 'Server: Multi-Org (--mode api)', link: '/server/multi-org' },
              { text: 'Server: Inbound MCP ([mcp_server])', link: '/server/mcp' },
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
              { text: 'Tool Libraries & MCP Import', link: '/tool-libraries' },
              { text: 'Persistence & Recovery', link: '/persistence' },
              { text: 'Portable Agent Sandboxes', link: '/sandboxes' },
              { text: 'OpenTelemetry & Replay', link: '/observability' },
              { text: 'Learning, Curation & Shadow Mode', link: '/learning-and-curation' },
              { text: 'Structural Redesign', link: '/structural-redesign' },
              { text: 'Enterprise-Scale Composition', link: '/enterprise-scale' },
              { text: 'Testing & Simulation', link: '/testing' },
              { text: 'Runtimes Overview', link: '/runtimes' },
              { text: 'Messaging', link: '/messaging/overview' },
              { text: 'Runtime Target Spec', link: '/runtime-target-spec' },
              { text: 'CLI & Authoring Skills', link: '/cli' }
            ]
          },
          {
            text: 'Model Providers',
            items: [
              { text: 'Microsoft Foundry', link: '/foundry' },
              { text: 'Amazon Bedrock', link: '/bedrock' },
              { text: 'OpenRouter', link: '/openrouter' },
              { text: 'Google Vertex AI', link: '/vertex' },
              { text: 'GitHub Copilot', link: '/copilot' }
            ]
          },
          {
            text: 'Use from AI Apps (Preview)',
            items: aiAppPages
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
          { text: 'SLA Reminder Desk', link: '/sla-reminder-desk' },
          { text: 'GitHub Software Factory', link: '/github-factory-tutorial' },
          { text: 'Self-Learning Loop', link: '/self-learning-tutorial' }
        ]
      },
      {
        text: 'Community',
        items: [
          { text: 'Discord', link: 'https://discord.gg/39d3tYAwgY' },
          { text: 'GitHub Discussions', link: 'https://github.com/danielgerlag/auto-org/discussions' },
          { text: 'YouTube', link: 'https://www.youtube.com/@auto-org' },
          { text: 'Report an Issue', link: 'https://github.com/danielgerlag/auto-org/issues' },
          { text: 'Contributing', link: 'https://github.com/danielgerlag/auto-org/blob/main/CONTRIBUTING.md' }
        ]
      }
    ],

    sidebar: [
      {
        text: 'Start',
        collapsed: false,
        items: startPages
      },
      {
        text: 'Concepts in depth',
        collapsed: false,
        items: [
          { text: 'Actors & the Outbox', link: '/concepts/actors-and-outbox' },
          { text: 'Agents & Policies', link: '/concepts/agents-and-policies' },
          { text: 'Judges & Decisions', link: '/concepts/judges-and-decisions' },
          { text: 'Human Roles & Approvals', link: '/concepts/roles-and-approvals' },
          { text: 'The Three Planes', link: '/concepts/three-planes' }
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
          { text: 'SLA Reminder Desk', link: '/sla-reminder-desk' },
          { text: 'GitHub Software Factory', link: '/github-factory-tutorial' },
          { text: 'Self-Learning Loop', link: '/self-learning-tutorial' }
        ]
      },
      {
        text: 'SDKs',
        collapsed: false,
        items: [
          {
            text: '.NET SDK (MAF)',
            collapsed: true,
            items: [
              { text: 'Quickstart & Wiring', link: '/maf-guide' },
              { text: 'Hosting, Orleans & Mission Control', link: '/sdk/dotnet-hosting' },
              { text: 'Sandboxes & Custom Plugins', link: '/sdk/dotnet-extensibility' },
              { text: 'Server Plugin SDK', link: '/sdk/server-plugins' },
              { text: 'Plugin Testing and Compatibility', link: '/sdk/plugin-testing' },
              { text: 'Storage Capabilities', link: '/sdk/storage-plugins' },
              { text: 'Model Connections', link: '/sdk/plugin-model-auth' },
              { text: 'Plugin Lockfiles', link: '/sdk/plugin-lockfiles' },
              { text: 'Testing & Compatibility', link: '/sdk/plugin-testing' },
              {
                text: 'API Reference',
                collapsed: true,
                items: [
                  { text: 'AutoOrg.Core', link: '/api/dotnet/autoorg-core' },
                  { text: 'AutoOrg.Verify', link: '/api/dotnet/autoorg-verify' },
                  { text: 'AutoOrg.Runtime', link: '/api/dotnet/autoorg-runtime' },
                  { text: 'AutoOrg.Runtime.Maf', link: '/api/dotnet/autoorg-runtime-maf' },
                  { text: 'AutoOrg.Runtime.Foundry', link: '/api/dotnet/autoorg-runtime-foundry' },
                  { text: 'AutoOrg.Runtime.Bedrock', link: '/api/dotnet/autoorg-runtime-bedrock' },
                  { text: 'AutoOrg.Runtime.Vertex', link: '/api/dotnet/autoorg-runtime-vertex' },
                  { text: 'AutoOrg.Runtime.OpenRouter', link: '/api/dotnet/autoorg-runtime-openrouter' },
                  { text: 'AutoOrg.Runtime.GitHubCopilot', link: '/api/dotnet/autoorg-runtime-githubcopilot' },
                  { text: 'AutoOrg.Runtime.Orleans', link: '/api/dotnet/autoorg-runtime-orleans' }
                ]
              }
            ]
          },
          {
            text: 'Python SDK (LangGraph)',
            collapsed: true,
            items: [
              { text: 'Quickstart & Wiring', link: '/langgraph-guide' },
              { text: 'Deep Agents, Clustering & Mission Control', link: '/sdk/python-hosting' },
              { text: 'Sandboxes & Custom Plugins', link: '/sdk/python-extensibility' },
              {
                text: 'API Reference',
                collapsed: true,
                items: [
                  { text: 'autoorg-core', link: '/api/python/autoorg-core' },
                  { text: 'autoorg-langgraph', link: '/api/python/autoorg-langgraph' }
                ]
              }
            ]
          }
        ]
      },
      {
        text: 'Formal Verification',
        collapsed: false,
        items: [
          { text: 'Overview & Layers', link: '/verification' },
          { text: 'Working Paper', link: '/paper' },
          { text: 'Bounded Model Checking & Testing', link: '/verification/model-checking' },
          { text: 'Unbounded Proofs (aorg prove)', link: '/verification/unbounded-proofs' },
          { text: 'Assurance Policies & Certificates', link: '/verification/certificates-and-trust' },
          { text: 'External Verifiers & Assurance', link: '/verification/external-and-assurance' },
          { text: 'Testing & Simulation', link: '/testing' }
        ]
      },
      {
        text: 'Runtime & Operations',
        collapsed: false,
        items: [
          { text: 'Memory & Bindings', link: '/memory' },
          { text: 'Tool Libraries & MCP Import', link: '/tool-libraries' },
          { text: 'Persistence & Recovery', link: '/persistence' },
          { text: 'Portable Agent Sandboxes', link: '/sandboxes' },
          { text: 'OpenTelemetry & Replay', link: '/observability' },
          { text: 'Learning, Curation & Shadow Mode', link: '/learning-and-curation' },
          { text: 'Structural Redesign', link: '/structural-redesign' },
          { text: 'Enterprise-Scale Composition', link: '/enterprise-scale' }
        ]
      },
      {
        text: 'Use from AI Apps (Preview)',
        collapsed: true,
        items: aiAppPages
      },
      {
        text: 'Reference',
        collapsed: false,
        items: [
          {
            text: 'Language Reference',
            collapsed: true,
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
            collapsed: true,
            items: [
              {
                text: 'No-Code Server (aorg-server)',
                collapsed: true,
                items: [
                  { text: 'Overview & Appliance Mode', link: '/server' },
                  { text: 'Bindings & WebAssembly Externs', link: '/server/bindings' },
                  { text: 'HTTP API, Ingress & Durable Inbox', link: '/server/http-api' },
                  { text: 'Clustering & Security', link: '/server/clustering-and-security' },
                  { text: 'Multi-Org Control Plane (--mode api)', link: '/server/multi-org' },
                  { text: 'Inbound MCP Server ([mcp_server])', link: '/server/mcp' }
                ]
              },
              { text: 'Deploying Custom SDK Apps', link: '/deploy-sdk' },
              { text: 'Deploying to Azure', link: '/deploy-azure' },
              { text: 'Deploying to AWS', link: '/deploy-aws' },
              { text: 'Deploying to Google Cloud', link: '/deploy-gcp' },
              { text: 'Deploying to Kubernetes', link: '/deploy-kubernetes' }
            ]
          },
          {
            text: 'Model Providers',
            collapsed: true,
            items: [
              { text: 'Microsoft Foundry', link: '/foundry' },
              { text: 'Amazon Bedrock', link: '/bedrock' },
              { text: 'OpenRouter', link: '/openrouter' },
              { text: 'Google Vertex AI', link: '/vertex' },
              { text: 'GitHub Copilot', link: '/copilot' }
            ]
          },
          { text: 'Runtimes Overview', link: '/runtimes' },
          { text: 'Messaging', collapsed: true, items: messagingPages },
          { text: 'Runtime Target Spec', link: '/runtime-target-spec' },
          { text: 'CLI & Authoring Skills', link: '/cli' }
        ]
      }
    ]
  }
})
