// The page around the app in tests: a real MCP Apps host built on AppBridge. Tests drive it through `window.host`.
import { AppBridge, PostMessageTransport } from '@modelcontextprotocol/ext-apps/app-bridge';

const frame = document.querySelector('iframe');
const log = { links: [], sizes: [], modes: [], tools: [] };

window.host = {
  log,
  async start({ context, input, result, capabilities = { openLinks: {}, serverTools: {} } }) {
    const bridge = new AppBridge(null, { name: 'test-host', version: '1.0.0' }, capabilities, { hostContext: context });
    this.bridge = bridge;
    let current = context;
    this.context = change => bridge.setHostContext(current = { ...current, ...change });
    bridge.oncalltool = async params => {
      log.tools.push(params);
      return window.callTool(params);
    };
    bridge.onopenlink = async ({ url }) => {
      log.links.push(url);
      return {};
    };
    bridge.onrequestdisplaymode = async ({ mode }) => {
      log.modes.push(mode);
      this.context({ displayMode: mode });
      window.layout?.(mode);
      return { mode };
    };
    bridge.onsizechange = ({ height }) => {
      log.sizes.push(height);
      if (height && current.displayMode !== 'fullscreen') frame.style.height = `${height}px`;
    };
    bridge.oninitialized = async () => {
      if (input) await bridge.sendToolInput({ arguments: input });
      if (result) await bridge.sendToolResult(result);
    };
    await bridge.connect(new PostMessageTransport(frame.contentWindow, frame.contentWindow));
    frame.src = '/app';
  },
};
