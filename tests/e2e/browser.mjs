// Drives headless Chrome over the DevTools protocol, with no dependencies: signs in as alice, opens her movie,
// then shares and unshares it with bob through the injected client. Then bob borrows the movie from the
// catalog, returns it from his copy's page and borrows it again, and alice revokes the borrow from her share
// dialog. Expects alice's library to lend to bob (e2e.py leaves it so). Run through run.sh.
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
    if (msg.method === 'Runtime.exceptionThrown') {
        const details = msg.params.exceptionDetails;
        const frame = details.stackTrace?.callFrames?.[0];
        const text = `${details.text} ${details.exception?.description || ''}${frame ? ` at ${frame.url}:${frame.lineNumber}` : ''}`.trim();
        // Jellyfin Web's own bundles can throw when the test navigates away from a page that is still loading
        // (seen on 12.4: home.*.chunk.js reading selectedIndex). Only errors outside them count.
        if (!/\/web\/[\w.-]+\.chunk\.js/.test(frame?.url || '') || /JellyfinShare/.test(text)) exceptions.push(text);
    }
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

const signIn = async name => {
    await send('Page.navigate', { url: `${base}/web/#/login` });
    await waitFor(`!!document.querySelector('#txtManualName, .btnManual')`, 'the login page');
    await evaluate(`(() => {
        const manual = document.querySelector('.btnManual');
        if (manual && !document.querySelector('#txtManualName')?.offsetParent) manual.click();
    })()`);
    await waitFor(`!!document.querySelector('#txtManualName')?.offsetParent`, 'the login form');
    await evaluate(`(() => {
        document.querySelector('#txtManualName').value = '${name}';
        document.querySelector('#txtManualPassword').value = '${name}pw';
        document.querySelector('.manualLoginForm').requestSubmit();
    })()`);
    await waitFor(`!!window.ApiClient?.accessToken() && !location.hash.includes('login')`, 'sign-in');
};
const signOut = async () => {
    await evaluate(`ApiClient.logout().catch(() => {}).then(() => { localStorage.clear(); sessionStorage.clear(); })`);
    await send('Page.navigate', { url: 'about:blank' });
};
const shown = id => `(() => {
    const control = document.querySelector('#${id}');
    return !!control?.isConnected && getComputedStyle(control).display !== 'none';
})()`;
const dialogText = `document.querySelector('dialog.jfs-dialog')?.textContent || ''`;
const dialogStatus = `document.querySelector('dialog.jfs-dialog .jfs-message')?.textContent || ''`;
// The row whose name is the given one or starts with it plus a space, without case: Jellyfin titles a movie
// from its file name as "Film (2020)" or "FILM", depending on what it has scanned.
const row = name => `[...document.querySelectorAll('dialog.jfs-dialog .jfs-row')].find(r => {
    const text = (r.querySelector('.jfs-name')?.textContent || '').toLowerCase();
    return text === ${JSON.stringify(name.toLowerCase())} || text.startsWith(${JSON.stringify(name.toLowerCase() + ' ')});
})`;
const link = `${mediaDir}/bob/movies/Film (2020)`;
// Bob's movies as Jellyfin lists them to him.
const bobMovies = `ApiClient.getItems(ApiClient.getCurrentUserId(), { recursive: true, includeItemTypes: 'Movie' }).then(r => r.Items.map(i => i.Id))`;

try {
    await send('Network.enable');
    await send('Runtime.enable');
    await signIn('alice');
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

    await evaluate(`${bobButton}.click()`);
    await waitFor(`${bobButton}?.textContent === 'Unshare'`, 'the share');
    check('Share creates the link', existsSync(link));
    await evaluate(`${bobButton}.click()`);
    await waitFor(`${bobButton}?.textContent === 'Share'`, 'the unshare');
    check('Unshare removes the link', !existsSync(link));

    // Bob borrows from the catalog.
    await signOut();
    await signIn('bob');
    check('bob signs in', true);
    await evaluate(`location.hash = '#/home'`);
    await waitFor(shown('jellyfin-share-borrow'), 'the Borrow button on the home page');
    check('Borrow appears on the home page', true);
    await evaluate(`document.querySelector('#jellyfin-share-borrow').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action')?.textContent === 'Borrow'`, 'the catalog');
    check('the catalog lists alice\'s movie', true);
    check('the catalog shows a poster', await evaluate(`(() => {
        const img = ${row('Film')}.querySelector('.jfs-poster img');
        return !img || img.src.includes('/Items/${movieId}/Images/Primary');
    })()`));
    await evaluate(`${row('Film')}.querySelector('.jfs-action').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action')?.textContent === 'Return'`, 'the borrow');
    check('Borrow creates the link', existsSync(link), await evaluate(dialogStatus));
    check('the dialog says where it went', (await evaluate(dialogStatus)).includes('appears in bob movies'), await evaluate(dialogStatus));

    // Bob opens his copy and returns it from its page.
    let copy = null;
    for (let i = 0; i < 90 && !copy; i++) {
        copy = (await evaluate(bobMovies))?.[0] || null;
        if (!copy) await sleep(1000);
    }
    check('the copy appears in bob\'s library', !!copy);
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    await evaluate(`location.hash = '#/details?id=${copy}&serverId=' + ApiClient.serverId()`);
    await waitFor(shown('jellyfin-share-control'), 'the share button on the copy');
    await evaluate(`document.querySelector('#jellyfin-share-control').click()`);
    await waitFor(`[...document.querySelectorAll('dialog.jfs-dialog .jfs-action')].some(b => b.textContent === 'Return')`, 'the Return button');
    check('the copy\'s dialog offers Return', (await evaluate(dialogText)).includes('Borrowed from alice movies'), await evaluate(dialogText));
    await evaluate(`[...document.querySelectorAll('dialog.jfs-dialog .jfs-action')].find(b => b.textContent === 'Return').click()`);
    await waitFor(`[...document.querySelectorAll('dialog.jfs-dialog .jfs-action')].some(b => b.textContent === 'Returned')`, 'the return');
    check('Return removes the link', !existsSync(link), await evaluate(dialogStatus));

    // Bob borrows again; alice revokes it from her share dialog.
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    await evaluate(`location.hash = '#/movies'`);
    await waitFor(shown('jellyfin-share-borrow'), 'the Borrow button on the movies page');
    await evaluate(`document.querySelector('#jellyfin-share-borrow').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action')?.textContent === 'Borrow'`, 'the catalog again');
    await evaluate(`${row('Film')}.querySelector('.jfs-action').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action')?.textContent === 'Return'`, 'the second borrow');
    check('bob borrows again from the movies page', existsSync(link));
    await signOut();
    await signIn('alice');
    await evaluate(`location.hash = '#/details?id=${movieId}&serverId=' + ApiClient.serverId()`);
    await waitFor(shown('jellyfin-share-control'), 'the share button for alice');
    await evaluate(`document.querySelector('#jellyfin-share-control').click()`);
    await waitFor(`${row('bob')}?.querySelector('.jfs-action')?.textContent === 'Unshare'`, 'bob as a borrower');
    check('alice sees bob with a Borrowed badge', await evaluate(`${row('bob')}.querySelector('.jfs-badge')?.textContent === 'Borrowed'`),
        await evaluate(`${row('bob')}.textContent`));
    await evaluate(`${row('bob')}.querySelector('.jfs-action').click()`);
    await waitFor(`${row('bob')}?.querySelector('.jfs-action')?.textContent === 'Share'`, 'the revoke');
    check('alice revokes the borrow', !existsSync(link));

    check('only plugin routes are used',
        pluginRequests.length > 0 && pluginRequests.every(r => /^200 \/JellyfinShare\/|^404 \/JellyfinShare\/Received\//.test(r)),
        pluginRequests.join(', '));
    check('no page exceptions', exceptions.length === 0, exceptions.join('; '));
} catch (error) {
    check('browser flow', false, `${error.message}; dialog: ${await evaluate(dialogText)}`);
}

ws.close();
process.exit(failures ? 1 : 0);
