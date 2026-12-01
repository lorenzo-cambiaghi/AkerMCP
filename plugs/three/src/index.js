// attach() for an app that wants the plug in its own code (Mode A). `aker-mcp three <url>` needs none of this.
import './plug.js';

const plug = globalThis.AkerMcpThree;

/**
 * Connects this page's three.js scene to `aker-mcp remote`. Development only: whoever holds the bridge's token can
 * run any JavaScript in the page.
 * @param {{ scene: object, renderer: object, camera?: object, url: string, THREE?: object, project?: string,
 *           assets?: string, window?: string }} options
 * @returns {{ detach(): void, readonly connected: boolean }}
 */
export function attach(options) {
  return plug.attach(options);
}

export const version = plug.version;
