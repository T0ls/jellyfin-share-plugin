// Drives headless Chrome over the DevTools protocol, with no dependencies: signs in as alice, opens her movie,
// then shares and unshares it with bob through the injected client. Run through run.sh.
// Usage: node browser.mjs <debugging port> <Jellyfin URL> <movie ID> <media directory>
import { existsSync } from 'node:fs';

const [port, base, movieId, mediaDir] = process.argv.slice(2);
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
let failures = 0;
const check = (name, ok, detail = '') => {
    if (!ok) failures++;
    console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  (${detail})` : ''}`);
};

const target = await (await fetch(`http://127.0.0.1:${port}/json/new?about:blank`, { method: 'PUT' })).json();
const ws = new WebSocket(target.webSocketDebuggerUrl);
await new Promise(resolve => ws.addEventListener('open', resolve, { once: true }));

let seq = 0;
const pending = new Map();
const pluginRequests = [];
const exceptions = [];
ws.addEventListener('message', ({ data }) => {
    const msg = JSON.parse(data);
    if (msg.id && pending.has(msg.id)) {
        pending.get(msg.id)(msg);
        pending.delete(msg.id);
    }
    if (msg.method === 'Network.responseReceived' && /\/(JellyfinShare|jellyfin-share)\//.test(msg.params.response.url)) {
        pluginRequests.push(`${msg.params.response.status} ${new URL(msg.params.response.url).pathname}`);
    }
    if (msg.method === 'Runtime.exceptionThrown') exceptions.push(msg.params.exceptionDetails.text);
});
const send = (method, params = {}) => new Promise(resolve => {
    const id = ++seq;
    pending.set(id, resolve);
    ws.send(JSON.stringify({ id, method, params }));
});
const evaluate = async expression =>
    (await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true })).result?.result?.value;
const waitFor = async (expression, what, timeout = 30000) => {
    for (const end = Date.now() + timeout; Date.now() < end; await sleep(250)) {
        if (await evaluate(expression)) return;
    }
    throw new Error(`Timed out waiting for ${what}`);
};

try {
    await send('Network.enable');
    await send('Runtime.enable');
    await send('Page.navigate', { url: `${base}/web/#/login` });

    await waitFor(`!!document.querySelector('#txtManualName, .btnManual')`, 'the login page');
    await evaluate(`(() => {
        const manual = document.querySelector('.btnManual');
        if (manual && !document.querySelector('#txtManualName')?.offsetParent) manual.click();
    })()`);
    await waitFor(`!!document.querySelector('#txtManualName')?.offsetParent`, 'the login form');
    await evaluate(`(() => {
        document.querySelector('#txtManualName').value = 'alice';
        document.querySelector('#txtManualPassword').value = 'alicepw';
        document.querySelector('.manualLoginForm').requestSubmit();
    })()`);
    await waitFor(`!!window.ApiClient?.accessToken() && !location.hash.includes('login')`, 'sign-in');
    check('alice signs in', true);
    check('the page loads the client once',
        await evaluate(`document.querySelectorAll('script[src="../JellyfinShare/client.js"]').length === 1`));

    const serverId = await evaluate('ApiClient.serverId()');
    await evaluate(`location.hash = '#/details?id=${movieId}&serverId=${serverId}'`);
    // The control is position: fixed, so offsetParent is always null; check its display instead.
    await waitFor(`(() => {
        const control = document.querySelector('#jellyfin-share-control');
        return control?.isConnected && getComputedStyle(control).display !== 'none';
    })()`, 'the Manage sharing button');
    check('Manage sharing appears on the movie page', true);

    await evaluate(`document.querySelector('#jellyfin-share-control').click()`);
    const bobButton = `[...document.querySelectorAll('dialog li')]
        .find(li => (li.querySelector('.jfs-name') || li.querySelector('span'))?.textContent === 'bob')?.querySelector('button')`;
    await waitFor(`${bobButton}?.textContent === 'Share'`, 'bob in the dialog');
    check('the dialog lists bob', true);

    const link = `${mediaDir}/bob/movies/Film (2020)`;
    await evaluate(`${bobButton}.click()`);
    await waitFor(`${bobButton}?.textContent === 'Unshare'`, 'the share');
    check('Share creates the link', existsSync(link));
    await evaluate(`${bobButton}.click()`);
    await waitFor(`${bobButton}?.textContent === 'Share'`, 'the unshare');
    check('Unshare removes the link', !existsSync(link));

    check('only plugin routes are used',
        pluginRequests.length > 0 && pluginRequests.every(r => /^200 \/JellyfinShare\//.test(r)), pluginRequests.join(', '));
    check('no page exceptions', exceptions.length === 0, exceptions.join('; '));
} catch (error) {
    check('browser flow', false, error.message);
}

ws.close();
process.exit(failures ? 1 : 0);
