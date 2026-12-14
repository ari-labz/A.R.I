// A signed-in device for the API tests. It runs the app's own ARI.UI/public/e2ee.js, so the tests sign in and encrypt
// exactly as a browser does. Each device gets its own copy, because that file keeps one key per page.
import fs from "node:fs";
import { fileURLToPath } from "node:url";

const source = fs.readFileSync(fileURLToPath(new URL("../../ARI.UI/public/e2ee.js", import.meta.url)), "utf8");

export function makeDevice(base) {
  const device = { token: null, headers: {}, socketAddress: null };
  const url = new URL(base);
  const nothing = () => {};
  // What a browser does by cookie is done here with the Authorization header.
  const nativeFetch = (input, init = {}) => {
    const headers = new Headers(init.headers);
    if (device.token && !headers.has("Authorization")) headers.set("Authorization", `Bearer ${device.token}`);
    for (const [name, value] of Object.entries(device.headers)) headers.set(name, value);
    const { credentials, cache, keepalive, ...rest } = init;
    return fetch(new URL(input.url ?? input, base), { ...rest, headers, redirect: "manual" });
  };
  class NativeSocket { constructor(address) { device.socketAddress?.(address); } close() {} }
  const window = { fetch: nativeFetch, EventSource: class {}, WebSocket: NativeSocket, addEventListener: nothing, dispatchEvent: nothing };
  const location = { origin: url.origin, href: url.href, host: url.host, reload: nothing };
  const document = { documentElement: {}, addEventListener: nothing, querySelectorAll: () => [] };
  class MutationObserver { observe() {} }
  // With no indexedDB the key lives in memory, as it does in a private window.
  new Function("window", "location", "document", "MutationObserver", "indexedDB", "sessionStorage", source)(window, location, document, MutationObserver, undefined, undefined);

  device.fetch = (path, init) => window.fetch(new URL(path, base).href, init);
  device.login = async (username, password) => {
    const result = await window.ARIE2EE.login(username, password, false, "API tests");
    device.token = result.token;
    return result;
  };
  device.prove = (username, password) => window.ARIE2EE.reauth(username, password);
  /** The address a browser would open a live socket with: it carries a sealed proof in place of the query. */
  device.sealSocket = path => new Promise(resolve => {
    device.socketAddress = resolve;
    new window.WebSocket(new URL(path, base).href.replace(/^http/, "ws"));
  });
  return device;
}
