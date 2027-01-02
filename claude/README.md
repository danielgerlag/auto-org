# auto-org

auto-org turns a plain-language request into an organization of AI agents, deterministic steps and human approvals. The design is checked by a formal verifier before it runs, new organizations start as drafts with mock tools, and approvals always stay with you. Organizations run in a local background host, so they keep working after the chat closes.

## Use it

Ask in your own words, for example:

- "Set up an organization for a process I describe, and show me its map"
- "How are my organizations doing?"
- "What is waiting for my approval?"

New organizations start as drafts: every tool is mocked until you approve going live. Your AI app can propose
changes and list approvals, but only you can answer them.

## What it runs and sends

The package contains a small launcher, not the server itself. On first start the launcher uses an installed
`aorg-server` that is compatible with version 0.1.0-preview.14, or downloads that version from
https://github.com/danielgerlag/auto-org/releases/download/v0.1.0-preview.14 and refuses to run it unless its SHA-256 matches the
one built into this package. Later starts use the copy already on your computer.

The first download is about 80 MB. If your AI app stops waiting before it finishes, start the server again; the
download continues where it left off. To avoid the wait, install `aorg-server` first: https://auto-org.io/installing

The server runs on your computer. It contacts a model provider or another service only when an organization you
run is configured to use one.

Documentation: https://auto-org.io/server

Help: https://github.com/danielgerlag/auto-org/issues
