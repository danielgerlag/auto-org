// Keycloak, set up from the realm file that operators use (infra/hosted/keycloak), with two people who can sign in.
import { execFileSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { newKey } from './hosted.mjs';
import { browserFor, call, root, until } from './harness.mjs';

const image = 'quay.io/keycloak/keycloak:26.8.3-0';
const docker = (...args) => execFileSync('docker', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
const form = fields => ({ method: 'POST', headers: { 'Content-Type': 'application/x-www-form-urlencoded' }, body: new URLSearchParams(fields).toString() });

export async function keycloak() {
  const secret = newKey(), container = docker('run', '-d', '--rm', '-p', '127.0.0.1::8080', '-e', 'KC_BOOTSTRAP_ADMIN_USERNAME=admin', '-e', `KC_BOOTSTRAP_ADMIN_PASSWORD=${secret}`,
    '-e', 'JAVA_OPTS_KC_HEAP=-Xms64m -Xmx384m', image, 'start-dev');
  const close = () => docker('rm', '-f', container);
  try {
    const base = `http://localhost:${docker('port', container, '8080/tcp').split('\n')[0].split(':').at(-1)}`, issuer = `${base}/realms/aorg`;
    await until('Keycloak', () => call(`${base}/realms/master`).then(reply => reply.ok, () => false), 120_000);
    const api = async (method, path, body) => {
      const { access_token } = await (await call(`${base}/realms/master/protocol/openid-connect/token`, form({ grant_type: 'password', client_id: 'admin-cli', username: 'admin', password: secret }))).json();
      const reply = await call(`${base}/admin/realms${path}`, { method, headers: { Authorization: `Bearer ${access_token}`, 'Content-Type': 'application/json' }, body: body && JSON.stringify(body) });
      if (!reply.ok) throw new Error(`Keycloak: ${method} ${path} answered ${reply.status} ${await reply.text()}`);
      return reply.headers.get('content-type')?.includes('json') ? reply.json() : null;
    };
    return {
      origin: issuer, api, close, signIn, allow, web: { client_id: 'aorg-approval-pages', client_secret: secret },
      introspection: `${issuer}/protocol/openid-connect/token/introspect`,
      /** Creates the realm as an import does, for a server at this address. */
      async serve(address) {
        await api('DELETE', '/aorg').catch(() => {});
        const realm = JSON.parse(readFileSync(join(root, 'infra/hosted/keycloak/aorg-realm.json'), 'utf8').replaceAll('${AORG_PUBLIC_URL}', address).replaceAll('${AORG_OIDC_CLIENT_SECRET}', secret));
        realm.users = ['Ana', 'Ben'].map(name => ({ username: name.toLowerCase(), firstName: name, lastName: 'Example', email: `${name.toLowerCase()}@example.com`, emailVerified: true, enabled: true,
          realmRoles: ['default-roles-aorg'], // as everybody added later gets
          credentials: [{ type: 'password', value: `${name}-password`, temporary: false }] }));
        await api('POST', '', realm);
      },
      user: async name => (await api('GET', `/aorg/users?username=${name}&exact=true`))[0],
    };
  } catch (error) { close(); throw error; }
}

/** Keycloak's password page. When it is shown again for a known person, the name is filled in already. */
async function enterPassword(page, name) {
  const user = page.locator('#username');
  if (await user.isVisible() && await user.isEditable()) await user.fill(name.toLowerCase());
  await page.locator('#password').fill(`${name}-password`);
  await page.locator('#kc-login').click();
}

/** Signs in to the approval pages. */
export async function signIn(page, name) {
  await page.locator('#password').waitFor();
  await enterPassword(page, name);
  await page.waitForURL(url => !url.pathname.startsWith('/realms/'));
}

/** Lets an app in from a browser of its own, as somebody who isn't signed in yet. Returns the address the app gets back, and what the person was asked. */
export async function allow(url, name, callback) {
  const context = await (await browserFor()).newContext(), page = await context.newPage();
  try {
    await page.goto(url);
    await enterPassword(page, name);
    const yes = page.getByRole('button', { name: 'Yes', exact: true });
    await yes.waitFor();
    const asked = await page.locator('body').innerText();
    // Nothing listens there, so the browser never arrives.
    const back = page.waitForRequest(request => request.url().startsWith(callback));
    await yes.click();
    return Object.assign(new URL((await back).url()), { asked });
  } finally { await context.close(); }
}
