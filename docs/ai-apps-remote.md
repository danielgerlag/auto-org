---
title: Run aorg for AI apps on a server
description: Host aorg for several people, so Claude, ChatGPT, VS Code and other MCP apps can use it by address from the web, a phone or a desktop.
---

# Run aorg for AI apps on a server

[Use aorg from your AI app](/ai-apps) runs everything on your computer. This page is for running it on a server instead: people add one address to their AI app, on the web, a phone or a desktop, and approve things in any browser. Each person has their own organizations, and nobody sees anyone else's.

You run the server. You need a host name with https, Postgres, and an OpenID Connect provider for sign-in.

## Start it

[`infra/hosted`](https://github.com/danielgerlag/auto-org/tree/main/infra/hosted) has a Docker Compose file with two replicas, Postgres, and Caddy for https:

```bash
cd infra/hosted
cp .env.example .env      # and fill it in
docker compose up -d --build
```

To run it another way, start any number of `aorg-server --profile hosted` processes with the same settings and database:

| Variable | Meaning |
| :--- | :--- |
| `AORG_PUBLIC_URL` | The address people use, such as `https://host`. Nothing after it. `http://localhost` works for trying it out |
| `AORG_POSTGRES` | Postgres connection string. Or `AORG_PG_HOST`, `AORG_PG_DATABASE`, `AORG_PG_USER`, `AORG_PG_PASSWORD` |
| `AORG_SECRET_KEYS` | Encrypts stored secrets. Make one with `openssl rand -base64 32`. Separate several with commas |
| `AORG_OIDC_ISSUER` | The provider's address, exactly as it calls itself |
| `AORG_OIDC_CLIENT_ID`, `AORG_OIDC_CLIENT_SECRET` | The client the provider knows the approval pages as |
| `AORG_OIDC_AUDIENCE` | What access tokens are made out to. Default: `AORG_PUBLIC_URL` + `/mcp` |
| `AORG_OIDC_SCOPE` | A scope that access tokens must have, and that apps are told to ask for. Default: none. Without one, some apps ask for every scope the provider has, and the provider can refuse |
| `AORG_OIDC_INTROSPECTION_URL` | Where to ask whether a token was withdrawn ([RFC 7662](https://www.rfc-editor.org/rfc/rfc7662)). Asked at most every 30 seconds per token. If there is no answer, the token is refused |
| `AORG_OIDC_MAX_TOKEN_MINUTES` | Without introspection, longer-lived tokens are refused. Default: 60 |
| `AORG_HOST`, `AORG_PORT` | Where it listens. Default: `127.0.0.1`, `8080` |

Every setting of the server's own also works with `_FILE` appended, for a mounted secret. If something is missing, the server says what and doesn't start.

**The proxy** ends https and must pass the `Host` header on unchanged. Any replica can answer any request, so no sticky sessions are needed. Don't buffer responses: the map uses a stream, and so do apps that [follow events](/ai-apps/how-it-works#let-your-app-react). Allow at least 60 seconds without data. An app's stream ends after 15 minutes, and the app opens it again with a valid token. `GET /healthz` is the health check.

**Postgres** holds everything, and each replica uses up to about 40 connections. Back it up, and keep `AORG_SECRET_KEYS` somewhere else.

### The sign-in provider

Two kinds of client use it:

1. **The approval pages.** Register a confidential web client with the redirect address `https://<host>/owner/callback`.
2. **People's AI apps.** Each registers itself, or you register it, depending on the app and provider: with dynamic registration, a client metadata document, or an id you paste into the app.

Access tokens must be JWTs signed with an RSA or elliptic-curve key, made out to the audience above, and short-lived. A provider that ignores the `resource` parameter needs its audience set by hand, there and in `AORG_OIDC_AUDIENCE`. Many social sign-in services only issue tokens for their own APIs. Put an identity service that can issue yours in front of those.

Anyone the provider lets in can use the server, so restrict who that is there.

### Use Keycloak

[`infra/hosted/keycloak/aorg-realm.json`](https://github.com/danielgerlag/auto-org/blob/main/infra/hosted/keycloak/aorg-realm.json) sets up a Keycloak realm that works with this server. Our tests sign in through it with Keycloak 26.8.

1. Make a client secret, for example with `openssl rand -hex 32`.
2. Import the realm. Keycloak fills in the two values from its environment:

   ```bash
   docker run -d -p 127.0.0.1:8081:8080 \
     -v "$PWD/infra/hosted/keycloak:/opt/keycloak/data/import:ro" \
     -e AORG_PUBLIC_URL=https://aorg.example.com \
     -e AORG_OIDC_CLIENT_SECRET=... \
     -e KC_BOOTSTRAP_ADMIN_USERNAME=admin -e KC_BOOTSTRAP_ADMIN_PASSWORD=... \
     quay.io/keycloak/keycloak:26.8.3-0 start-dev --import-realm
   ```

   `start-dev` is for trying it out. For real use, follow [Keycloak's production guide](https://www.keycloak.org/server/configuration-production).
3. Add people to the realm.
4. Give the aorg server these settings:

   ```bash
   AORG_OIDC_ISSUER=https://<keycloak>/realms/aorg
   AORG_OIDC_CLIENT_ID=aorg-approval-pages
   AORG_OIDC_CLIENT_SECRET=...
   AORG_OIDC_SCOPE=aorg
   AORG_OIDC_INTROSPECTION_URL=https://<keycloak>/realms/aorg/protocol/openid-connect/token/introspect
   ```

Apps register themselves, but only those on a list: Claude, ChatGPT, VS Code, and apps on a person's own computer. To let in another, add its host name under **Clients → Client registration → Trusted Hosts**. The first time an app signs in, Keycloak asks the person to agree.

Apps stay signed in until their access is withdrawn. To cut someone off, disable their account in Keycloak. Their apps stop working within 30 seconds.

### Use another provider

Check these four things, which providers do differently:

- **Audience.** The access token's `aud` has to contain `https://<host>/mcp`.
- **Registration.** Many providers refuse apps that register themselves until you allow it.
- **Staying signed in.** Apps ask for `offline_access`. If the provider refuses it, the sign-in fails.
- **Introspection.** Some providers answer only if the token also names the client that asks. Otherwise they call every token inactive.

## Connect an app

Give people the address `https://<host>/mcp`. The app finds the sign-in page by itself.

- **Claude:** **Explore → Plugins → Add → Add custom connector**. If that is greyed out, your plan allows no more custom connectors, so remove one first.
- **ChatGPT:** **Plugins → Add → Add custom MCP server**.
- **VS Code:** run **MCP: Add Server**, choose HTTP, and enter the address.
- **Copilot CLI:** run `copilot mcp add --transport http aorg https://<host>/mcp`.

We signed in, built an organization and sent it work with each of these four, in December 2026 on macOS. Claude, ChatGPT and VS Code also show the live map in the chat. Menus change, so if yours looks different, follow the app's own documentation.

## Approvals

An app can do the same as [on a desktop](/ai-apps/approvals), and the same things need a passkey. The app gives you a plain link; you sign in with your browser and use your passkey there.

- The first passkey needs a sign-in made just for it. Your app's token can't set one up, sign you in, or open these pages.
- Another passkey needs one you already have.
- **What happened here** on the approvals page lists who did what, through which app, and what came of it. It names the app by the id your provider gave it. The server only ever adds to it.

If your provider reports when you last typed your password, the server checks it before a first passkey. If it doesn't, the server relies on the provider to have really asked.

**Someone lost every passkey?** This removes them, returns that person's live organizations to draft, discards what was waiting, and signs them out. Nobody else is affected:

```bash
aorg-server hosted users                      # everyone, with the id first
aorg-server owner reset --user <id>
```

## What is different from a desktop

- **Tools are web services.** `http` and `mcp` tools need a public `https://` address. Programs, sandboxes, files, `[memories]`, `[skills]`, `[delivery]` and `[telemetry]` are refused. Addresses that lead to the server's own network are refused when connecting, so a DNS name can't get around it.
- **Models:** OpenRouter, GitHub Copilot, or an OpenAI-compatible service, with each person's own key. The server's own keys are never used.
- **No notifications.** Look at the approvals page, or ask the app what is waiting. The approvals page links to [work that keeps failing](/ai-apps/approvals#when-work-keeps-failing).
- Up to 100 organizations per person. The $2 a day per organization and $5 for all drafts are per person too.
- When a replica dies in the middle of something, another continues it after about 30 seconds. The work's receipt can stay `incomplete` although the work was done.

## Move an organization from a computer

Ask the app on your computer to move an organization to `https://<host>`. It then:

1. asks you to sign in to the server, on the connections page
2. asks for your passkey on this computer, and stops the organization
3. sends it, and gives you a link to accept it on the server, with your passkey there
4. gives it up on this computer, and only then starts it on the server

It never runs in both places. If either side stops in between, the move continues by itself. You can cancel until the organization is given up, which happens right after you accept it.

It takes along its records, waiting decisions, reminders, agent conversations and recent history. Secrets, passkeys, spending limits, the receipts of earlier work and deliveries that had failed for good stay behind. A live organization that is missing a secret or model arrives stopped, and says what to connect.

Organizations with memory, file messages or conservation rules can't be moved yet, and neither can state over 16 MB. There is no way back to a computer.

If the computer is lost after you accept but before it gives the organization up, the name stays reserved on the server.

## Upgrade from a version without events

A server that was started before apps could [follow events](/ai-apps/how-it-works#let-your-app-react) can't be upgraded one replica at a time. Stop every replica, then start the new version. An old replica that runs beside a new one sends results that no app is ever told of, and removes old ones without a sign that something is missing. Work that was accepted continues after the restart.

## Change the encryption key

With more than one replica, take three steps, restarting all replicas after each:

1. `AORG_SECRET_KEYS=old,new`: every replica can read both.
2. `AORG_SECRET_KEYS=new,old`: the first key encrypts, and everything stored is encrypted again.
3. `AORG_SECRET_KEYS=new`

## What it doesn't protect against

- **You.** Whoever runs the server can read its database and, with the keys, its secrets.
- **Overuse.** There is no rate limit. Put one in the proxy, above all for `/owner/login`.
- **Many busy people at once.** On each replica a person can have three pieces of work running that wait for a model or a service, and more wait their turn. One person can't stop the others that way, but four or more at the same time can slow everyone down. Add replicas for that.
- **Leftovers.** Deleting an organization removes it, but not every row of its old state from the database.
