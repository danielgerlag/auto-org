# Reusable Auto-Org Libraries (`libs/`)

Pre-generated `.aorg` `lib` declarations and starter TOML bindings for common MCP servers and CLIs.

Each library splits `readonly`, `sandboxed`, and `irreversible` operations and includes a default `policy` blocking direct agent calls to `*Irreversible` tools so mutations go through a verified actor gate.

## Available libraries

| Library | File | Companion bindings | Upstream backend | Default policy firewall |
| :--- | :--- | :--- | :--- | :--- |
| **Playwright** | [`playwright/playwright.aorg`](./playwright/playwright.aorg) | [`playwright/bindings.example.toml`](./playwright/bindings.example.toml) | Official Microsoft `@playwright/cli` (`backend = "cli"`) + pinned `SKILL.md` | None (`sandboxed`) |
| **Stripe** | [`stripe/stripe.aorg`](./stripe/stripe.aorg) | [`stripe/bindings.example.toml`](./stripe/bindings.example.toml) | Official `stripe` CLI (`backend = "cli"`) & hosted MCP (`https://mcp.stripe.com`) | `StripeControls` denies `StripeIrreversible`, `StripeMcpIrreversible` |
| **Google Ads** | [`google-ads/google-ads.aorg`](./google-ads/google-ads.aorg) | [`google-ads/bindings.example.toml`](./google-ads/bindings.example.toml) | Official `googleads/google-ads-mcp` (`backend = "mcp"`) + HTTP gateway template for spend mutations | `GoogleAdsControls` denies `GoogleAdsIrreversible` |
| **HubSpot** | [`hubspot/hubspot.aorg`](./hubspot/hubspot.aorg) | [`hubspot/bindings.example.toml`](./hubspot/bindings.example.toml) | Official `@hubspot/mcp-server` (`backend = "mcp"`) | `HubSpotControls` denies `HubSpotIrreversible` |
| **GitHub** | [`github/github.aorg`](./github/github.aorg) | [`github/bindings.example.toml`](./github/bindings.example.toml) | Official `github/github-mcp-server` (`https://api.githubcopilot.com/mcp/` or Docker stdio) | `GitHubControls` denies `GitHubIrreversible` |

## Usage

Import any library at the top of your `.aorg` organization spec:

```aorg
import "../../libs/stripe/stripe.aorg" as stripe

org SupportDesk version "1.0.0"
```

Then copy the matching `[tools."<alias>.*"]` blocks from the library's `bindings.example.toml` into your `bindings/aorg.<env>.toml` and supply credentials via environment variables.

To generate or refresh a library directly from any live stdio or Streamable HTTP MCP server, use [`aorg mcp import`](../docs/cli.md):

```bash
aorg mcp import --url https://your-mcp-server/mcp --name MyTool -o libs/my-tool/my-tool.aorg --emit-bindings libs/my-tool/bindings.example.toml
```
