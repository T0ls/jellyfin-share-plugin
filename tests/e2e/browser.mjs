// Drives headless Chrome over the DevTools protocol, with no dependencies: signs in as alice, opens her movie,
// then shares and unshares it with bob through the injected client. Then bob borrows the movie from the
// catalog, returns it from his copy's page and borrows it again, and alice revokes the borrow from her share
// dialog. Bob also follows Seerr links to the movie: listed, unlisted (borrow and return) and not lent. Expects alice's library to lend to bob (e2e.py leaves it so). Run through run.sh.
// Usage: node browser.mjs <debugging port> <Jellyfin URL> <movie ID> <media directory> [screenshot directory]
// With a screenshot directory, it saves the Borrow and Manage sharing dialogs in the dark and light themes.
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';

const [port, base, movieId, mediaDir, shotDir] = process.argv.slice(2);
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
// Switches Jellyfin Web's theme the way its display settings do on this device (localStorage
// "<userId>-appTheme"), reloads, and waits for that theme's stylesheet.
const setTheme = async name => {
    const current = await evaluate(`localStorage.getItem(ApiClient.getCurrentUserId() + '-appTheme') || 'dark'`);
    if (current === name) return;
    await evaluate(`localStorage.setItem(ApiClient.getCurrentUserId() + '-appTheme', '${name}')`);
    await send('Page.reload');
    await waitFor(`!!window.ApiClient?.accessToken() && !!document.querySelector('link[href*="themes/${name}/"]')`, `the ${name} theme`);
};
// The search field: one icon, drawn by the icon font (not as the word "search"), left of the typed text.
const searchIconCheck = `(() => {
    const box = document.querySelector('dialog.jfs-dialog .jfs-search-box');
    const icons = box ? box.querySelectorAll('.jfs-search-icon') : [];
    if (!box || icons.length !== 1) return 'icons: ' + icons.length;
    const icon = icons[0];
    const input = box.querySelector('input.jfs-search');
    const style = getComputedStyle(icon);
    const glyph = getComputedStyle(icon, '::before').content;
    const iconBox = icon.getBoundingClientRect();
    const inputBox = input.getBoundingClientRect();
    const textStart = inputBox.left + parseFloat(getComputedStyle(input).paddingLeft);
    if (icon.textContent.trim()) return 'text in the icon: ' + icon.textContent;
    if (!/material icons/i.test(style.fontFamily)) return 'font: ' + style.fontFamily;
    if (!glyph || glyph === 'none' || /search/i.test(glyph)) return 'glyph: ' + glyph;
    if (iconBox.width < 8 || iconBox.width > 40) return 'icon width: ' + iconBox.width;
    if (iconBox.right > textStart) return 'icon ends at ' + iconBox.right + ', text starts at ' + textStart;
    if (iconBox.top < inputBox.top || iconBox.bottom > inputBox.bottom) return 'icon outside the field vertically';
    return 'ok';
})()`;
const dialogSize = `(() => { const r = document.querySelector('dialog.jfs-dialog').getBoundingClientRect(); return Math.round(r.width) + 'x' + Math.round(r.height); })()`;
// Opens a dialog in each theme, checks the search icon, and saves screenshots. Leaves the dark theme on.
const themedShots = async (name, open, ready) => {
    let width = 0;
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 2, mobile: false });
    for (const theme of ['dark', 'light']) {
        await setTheme(theme);
        await waitFor(shown(name === 'borrow' ? 'jellyfin-share-borrow' : 'jellyfin-share-control'), `the ${name} button (${theme})`);
        await open();
        await waitFor(ready, `the ${name} dialog (${theme})`);
        // The share dialog shows its search field from 7 recipients on; show it to check the icon.
        await evaluate(`(() => { const s = document.querySelector('dialog.jfs-dialog input.jfs-search'); if (s) s.hidden = false; })()`);
        await sleep(500); // posters and the icon font
        const result = await evaluate(searchIconCheck);
        check(`${name} dialog (${theme}): the search icon renders once, left of the text`, result === 'ok', result);
        if (shotDir) {
            mkdirSync(shotDir, { recursive: true });
            const shot = await send('Page.captureScreenshot', { format: 'png' });
            writeFileSync(`${shotDir}/${name}-${theme}.png`, Buffer.from(shot.result.data, 'base64'));
        }
        const size = await evaluate(dialogSize);
        console.log(`      ${name} dialog (${theme}): ${size}`);
        // Dark themes keep #202020 with white text; light themes take the page's colours (class jfs-light).
        const colours = await evaluate(`(() => {
            const d = document.querySelector('dialog.jfs-dialog');
            const c = getComputedStyle(d);
            return c.backgroundColor + ' / ' + c.color + ' / ' + d.classList.contains('jfs-light');
        })()`);
        check(`${name} dialog (${theme}): follows the theme`, theme === 'dark'
            ? colours === 'rgb(32, 32, 32) / rgb(255, 255, 255) / false'
            : /^rgb\((2[0-4]\d|25[0-5]), /.test(colours) && colours.endsWith(' / true'), colours);
        // The colours the client chose, and those of the elements it derives them from.
        console.log(`      ${name} dialog (${theme}): ` + await evaluate(`(() => {
            const d = getComputedStyle(document.querySelector('dialog.jfs-dialog'));
            const bg = sel => { const e = document.querySelector(sel); return e ? sel + ' ' + getComputedStyle(e).backgroundColor : sel + ' missing'; };
            return 'background ' + d.backgroundColor + ', text ' + d.color + ' | '
                + ['.skinBody', '.backgroundContainer', 'body', 'html'].map(bg).join(', ');
        })()`));
        width = width || parseInt(size, 10);
        await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    }
    await setTheme('dark');
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    return width;
};

// Calls Jellyfin from Node as another user, for checks and administrator changes outside the page.
const tokens = {};
const auth = token => `MediaBrowser Client="jfs-e2e", Device="e2e", DeviceId="jfs-e2e-node", Version="1"${token ? `, Token="${token}"` : ''}`;
const apiAs = async (name, method, path, body) => {
    tokens[name] ??= (await (await fetch(`${base}/Users/AuthenticateByName`, {
        method: 'POST', headers: { Authorization: auth(), 'Content-Type': 'application/json' },
        body: JSON.stringify({ Username: name, Pw: name + 'pw' }) })).json()).AccessToken;
    const response = await fetch(base + path, { method, headers: { Authorization: auth(tokens[name]), 'Content-Type': 'application/json' },
        body: body === undefined ? undefined : JSON.stringify(body) });
    const text = await response.text();
    return { status: response.status, body: text ? JSON.parse(text) : null };
};
const until = async (fn, what, timeout = 20000) => {
    for (const end = Date.now() + timeout; Date.now() < end; await sleep(300)) {
        const value = await fn();
        if (value) return value;
    }
    throw new Error(`Timed out waiting for ${what}`);
};
const setOwnerEditing = async on => {
    const libraries = (await apiAs('admin', 'GET', '/JellyfinShare/Libraries')).body;
    const settings = Object.fromEntries(libraries.libraries.filter(l => l.setting).map(l => [l.id, l.setting]));
    return (await apiAs('admin', 'PUT', '/JellyfinShare/Libraries', { revision: libraries.revision, ownerEditing: on, libraries: settings })).status;
};
// The settings dialog in the user's preferences, and its fields by label.
// The settings dialog is the open one titled Jellyfin Share (the share and Borrow dialogs have other titles).
const settingsDialog = `[...document.querySelectorAll('dialog.jfs-dialog[open]')].find(d => d.querySelector('.jfs-title')?.textContent === 'Jellyfin Share')`;
const fieldInput = (text, scope = settingsDialog) => `[...(${scope}?.querySelectorAll('label.jfs-field') || [])]
    .find(l => l.querySelector('span')?.textContent === ${JSON.stringify(text)})?.querySelector('input')`;
const settingsLibrary = name => `[...(${settingsDialog}?.querySelectorAll('li.jfs-library') || [])]
    .find(l => l.querySelector('.jfs-library-name')?.firstChild?.textContent === ${JSON.stringify(name)})`;
// Reloads Jellyfin Web and opens the movie page. After a reload, Jellyfin's router may restore the previous route
// once it is ready, so the hash is set again until the details page really shows.
const reloadToMovie = async () => {
    await send('Page.reload');
    await waitFor(`!!window.ApiClient?.accessToken()`, 'the reload');
    for (const end = Date.now() + 30000; ;) {
        await evaluate(`location.hash.startsWith('#/details') || (location.hash = '#/details?id=${movieId}&serverId=' + ApiClient.serverId())`);
        await sleep(1000);
        if (await evaluate(`location.hash.startsWith('#/details') && !!document.querySelector('#itemDetailPage:not(.hide), .itemDetailPage:not(.hide)')`)) return;
        if (Date.now() > end) throw new Error('Timed out opening the movie page after a reload');
    }
};
const openSettings = async () => {
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    await evaluate(`location.hash = '#/home'`);
    await sleep(500);
    await evaluate(`location.hash = '#/mypreferencesmenu'`);
    await waitFor(`!!document.querySelector('#myPreferencesMenuPage #jellyfin-share-preferences')`, 'the Jellyfin Share entry in the preferences');
    await evaluate(`document.querySelector('#jellyfin-share-preferences').click()`);
    await waitFor(`!!${fieldInput('Show the Share and Borrow buttons')}`, 'the settings dialog');
};

// Changes alice's library setting as the administrator, through the plugin, keeping the other libraries.
const setAliceLending = async lending => {
    const auth = token => ({ Authorization: `MediaBrowser Client="jfs-e2e", Device="e2e", DeviceId="jfs-e2e-browser", Version="1"${token ? `, Token="${token}"` : ''}`,
        'Content-Type': 'application/json' });
    const admin = (await (await fetch(`${base}/Users/AuthenticateByName`, { method: 'POST', headers: auth(),
        body: JSON.stringify({ Username: 'admin', Pw: 'adminpw' }) })).json()).AccessToken;
    const current = await (await fetch(`${base}/JellyfinShare/Libraries`, { headers: auth(admin) })).json();
    const libraries = Object.fromEntries(current.libraries.filter(l => l.setting).map(l => [l.id, l.setting]));
    const alice = current.libraries.find(l => l.name === 'alice movies');
    libraries[alice.id] = { owners: alice.setting.owners, ...lending };
    const response = await fetch(`${base}/JellyfinShare/Libraries`, { method: 'PUT', headers: auth(admin),
        body: JSON.stringify({ revision: current.revision, libraries }) });
    return response.status;
};
// Seerr's "Play on Jellyfin" link to an item, which Jellyfin Web rewrites to #/details.
const seerrLink = id => `${base}/web/index.html#!/details?id=${id}&context=home&serverId=`;
const catalogDialog = `document.querySelector('dialog.jfs-dialog.jfs-dialog-catalog[open]')`;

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
    // e2e.py leaves carol owning her own library and viewing bob's: she sees bob's copy.
    await waitFor(`${row('carol')}?.querySelector('.jfs-state')?.textContent.includes('Already sees')`, 'carol seeing bob\'s copy');
    check('carol, who sees bob\'s copy, gets no Share button', await evaluate(`!${row('carol')}.querySelector('.jfs-action')`),
        await evaluate(`${row('carol')}.textContent`));
    check('bob\'s copy shows its viewers as stacked avatars', await evaluate(`(() => {
        const stack = ${row('bob')}.querySelector('.jfs-stack');
        return !!stack && [...stack.querySelectorAll('.jfs-avatar')].map(a => a.title).join(',') === 'bob,carol';
    })()`), await evaluate(`[...${row('bob')}.querySelectorAll('.jfs-avatar')].map(a => a.title).join(',')`));
    check('bob\'s row says carol also sees it', (await evaluate(`${row('bob')}.textContent`)).includes('Also seen by carol'),
        await evaluate(`${row('bob')}.textContent`));
    // The viewer stack, in both themes: hovering spreads the avatars over the text without moving it.
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 2, mobile: false });
    for (const theme of ['dark', 'light']) {
        await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
        await setTheme(theme);
        await waitFor(shown('jellyfin-share-control'), `the share button (${theme})`);
        await evaluate(`document.querySelector('#jellyfin-share-control').click()`);
        await waitFor(`${row('bob')}?.querySelector('.jfs-action')?.textContent === 'Unshare' && !!${row('bob')}.querySelector('.jfs-stack')`, `bob's row (${theme})`);
        await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 5, y: 5 });
        await sleep(400);
        const nameLeft = () => evaluate(`Math.round(${row('bob')}.querySelector('.jfs-name').getBoundingClientRect().left)`);
        const before = await nameLeft();
        if (shotDir) {
            mkdirSync(shotDir, { recursive: true });
            const shot = await send('Page.captureScreenshot', { format: 'png' });
            writeFileSync(`${shotDir}/share-stack-${theme}.png`, Buffer.from(shot.result.data, 'base64'));
        }
        const point = await evaluate(`(() => { const r = ${row('bob')}.querySelector('.jfs-stack .jfs-avatar').getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; })()`);
        await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: point[0], y: point[1] });
        await sleep(500);
        const after = await nameLeft();
        check(`viewer stack (${theme}): hovering does not move the name`, before === after, `${before} → ${after}`);
        // The last avatar spread furthest; whatever is drawn at its centre must be that avatar, not the text.
        const onTop = await evaluate(`(() => {
            const avatars = [...${row('bob')}.querySelectorAll('.jfs-stack .jfs-avatar')];
            const last = avatars[avatars.length - 1].getBoundingClientRect();
            const hit = document.elementFromPoint(last.left + last.width / 2, last.top + last.height / 2);
            return avatars.some(a => a === hit || a.contains(hit)) ? 'ok' : (hit?.className || hit?.tagName);
        })()`);
        check(`viewer stack (${theme}): spread avatars are drawn above the text`, onTop === 'ok', onTop);
        if (shotDir) {
            const shot = await send('Page.captureScreenshot', { format: 'png' });
            writeFileSync(`${shotDir}/share-stack-${theme}-hover.png`, Buffer.from(shot.result.data, 'base64'));
        }
        await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: 5, y: 5 });
    }
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    await setTheme('dark');
    await waitFor(shown('jellyfin-share-control'), 'the share button');
    await evaluate(`document.querySelector('#jellyfin-share-control').click()`);
    await waitFor(`${bobButton}?.textContent === 'Unshare'`, 'the dialog again');
    await evaluate(`${bobButton}.click()`);
    await waitFor(`${bobButton}?.textContent === 'Share'`, 'the unshare');
    check('Unshare removes the link', !existsSync(link));

    // Bob borrows from the catalog.
    await signOut();
    await signIn('bob');
    check('bob signs in', true);

    // Bob follows a Seerr link to alice's movie, which he cannot open (sidecar 3.5.0).
    // A full page load, as when Seerr opens the link in a new tab.
    const followLink = async () => {
        await send('Page.navigate', { url: 'about:blank' });
        await send('Page.navigate', { url: seerrLink(movieId) + serverId });
        await waitFor(`location.hash.startsWith('#/details') && !!window.ApiClient?.accessToken()`, 'the details route');
    };
    await followLink();
    await waitFor(`!!${catalogDialog} && ${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow'`,
        'the Borrow dialog from a link to a listed library');
    check('a link to a lent movie offers Borrow', true, await evaluate(dialogText));
    check('the link dialog lists only that movie', await evaluate(`document.querySelectorAll('dialog.jfs-dialog .jfs-row').length === 1`));
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);

    check('alice\'s library lends only through links', await setAliceLending({ lend: true, lendUnlisted: true }) === 200);
    await followLink();
    await waitFor(`!!${catalogDialog} && ${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow'`,
        'the Borrow dialog from a link to an unlisted library');
    await evaluate(`${row('Film')}.querySelector('.jfs-action:not(.jfs-keep)').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Return'`, 'the borrow from a link');
    check('Borrow from a link to an unlisted library creates the link', existsSync(link), await evaluate(dialogStatus));
    let linked = null;
    for (let i = 0; i < 90 && !linked; i++) {
        linked = (await evaluate(bobMovies))?.[0] || null;
        if (!linked) await sleep(1000);
    }
    check('the movie borrowed from a link appears in bob\'s library', !!linked);
    await evaluate(`${row('Film')}.querySelector('.jfs-action:not(.jfs-keep)').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow'`, 'the return from a link');
    check('Return from the link dialog removes the link', !existsSync(link));
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    // The same link again in the same tab only changes the hash, without a page load.
    await send('Page.navigate', { url: seerrLink(movieId) + serverId });
    await waitFor(`!!${catalogDialog} && ${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow'`,
        'the Borrow dialog from the same link in the same tab');
    check('the same link again in the same tab offers Borrow', true);
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);

    check('alice\'s library stops lending', await setAliceLending({ lend: false }) === 200);
    await followLink();
    await sleep(6000);
    check('a link to a movie that is not lent opens no dialog', await evaluate(`!${catalogDialog}`), await evaluate(dialogText));
    check('the details route stays as Jellyfin left it', await evaluate(`location.hash.startsWith('#/details?id=${movieId}')`),
        await evaluate('location.hash'));
    check('alice\'s library lends to everyone again', await setAliceLending({ lend: true }) === 200);
    await evaluate(`location.hash = '#/home'`);
    await waitFor(shown('jellyfin-share-borrow'), 'the Borrow button on the home page');
    check('Borrow appears on the home page', true);
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });
    const borrowWidth = await themedShots('borrow', () => evaluate(`document.querySelector('#jellyfin-share-borrow').click()`),
        `${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow' && !!document.querySelector('dialog.jfs-dialog.jfs-dialog-catalog')`);
    await waitFor(shown('jellyfin-share-borrow'), 'the Borrow button after the screenshots');
    await evaluate(`document.querySelector('#jellyfin-share-borrow').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow'`, 'the catalog');
    check('the catalog lists alice\'s movie', true);
    check('the catalog shows a poster', await evaluate(`(() => {
        const img = ${row('Film')}.querySelector('.jfs-poster img');
        return !img || img.src.includes('/Items/${movieId}/Images/Primary');
    })()`));
    await evaluate(`${row('Film')}.querySelector('.jfs-action:not(.jfs-keep)').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Return'`, 'the borrow');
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
    await waitFor(`${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Borrow'`, 'the catalog again');
    await evaluate(`${row('Film')}.querySelector('.jfs-action:not(.jfs-keep)').click()`);
    await waitFor(`${row('Film')}?.querySelector('.jfs-action:not(.jfs-keep)')?.textContent === 'Return'`, 'the second borrow');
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
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);
    const shareWidth = await themedShots('share', () => evaluate(`document.querySelector('#jellyfin-share-control').click()`),
        `${row('bob')}?.querySelector('.jfs-action')?.textContent === 'Share'`);
    check('the Borrow and share dialogs have the same width', borrowWidth === shareWidth, `${borrowWidth} vs ${shareWidth} px`);

    // Personal settings, in alice's own preferences (sidecar 3.1.0).
    await openSettings();
    check('the preferences menu has one Jellyfin Share entry, after Controls', await evaluate(`(() => {
        const entries = document.querySelectorAll('#jellyfin-share-preferences');
        const entry = entries[0];
        return entries.length === 1 && entry.previousElementSibling?.classList.contains('lnkControlsPreferences')
            && entry.textContent.trim() === 'Jellyfin Share' && entry.querySelector('.material-icons.share') !== null;
    })()`), await evaluate(`[...document.querySelectorAll('#jellyfin-share-preferences')].map(e => e.outerHTML).join(' ')`));
    check('alice sees her library in the dialog', !!(await evaluate(`!!${settingsLibrary('alice movies')}`)), await evaluate(dialogText));
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 2, mobile: false });
    for (const theme of ['dark', 'light']) {
        await setTheme(theme);
        await openSettings();
        await sleep(400);
        if (shotDir) {
            mkdirSync(shotDir, { recursive: true });
            const shot = await send('Page.captureScreenshot', { format: 'png' });
            writeFileSync(`${shotDir}/settings-${theme}.png`, Buffer.from(shot.result.data, 'base64'));
        }
    }
    await setTheme('dark');
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false });

    // Hiding the buttons.
    await openSettings();
    await evaluate(`${fieldInput('Show the Share and Borrow buttons')}.click()`);
    await until(async () => (await apiAs('alice', 'GET', '/JellyfinShare/Me/Preferences')).body?.showControls === false, 'the preference to be saved');
    await reloadToMovie();
    await sleep(5000);
    check('with the buttons hidden, the movie page has no Share button', !(await evaluate(shown('jellyfin-share-control'))));
    await openSettings();
    check('the dialog shows the buttons as hidden', await evaluate(`${fieldInput('Show the Share and Borrow buttons')}.checked === false`));
    await evaluate(`${fieldInput('Show the Share and Borrow buttons')}.click()`);
    await until(async () => (await apiAs('alice', 'GET', '/JellyfinShare/Me/Preferences')).body?.showControls === true, 'the preference to be saved');
    await reloadToMovie();
    try {
        await waitFor(shown('jellyfin-share-control'), 'the Share button to come back');
    } catch (error) {
        const api = await apiAs('alice', 'GET', '/JellyfinShare/Me/Preferences');
        const page = await evaluate(`(async () => {
            const c = document.querySelector('#jellyfin-share-control');
            const r = await ApiClient.fetch({ url: ApiClient.getUrl('JellyfinShare/Me/Preferences'), type: 'GET', dataType: 'json' }).catch(e => 'error ' + e.status);
            return JSON.stringify({ hash: location.hash, control: !!c, display: c && c.style.display, computed: c && getComputedStyle(c).display, pagePrefs: r });
        })()`);
        throw new Error(`${error.message}; API as alice: ${JSON.stringify(api.body)}; page: ${page}`);
    }
    check('turned back on, the Share button returns', true);

    // Lending from alice's own page: off, then to bob only.
    const bobCatalog = async () => (await apiAs('bob', 'GET', '/JellyfinShare/Catalog')).body?.libraries?.map(l => l.name).join(',');
    check('alice\'s library lends to everyone, as e2e.py left it', (await bobCatalog()) === 'alice movies', await bobCatalog());
    await openSettings();
    const lendInput = fieldInput('Lends: users can borrow from it', settingsLibrary('alice movies'));
    check('alice can edit her library', await evaluate(`${lendInput}.checked && !${lendInput}.disabled`));
    await evaluate(`${lendInput}.click()`);
    await waitFor(`${settingsDialog}.querySelector('.jfs-save') && !${settingsDialog}.querySelector('.jfs-save').disabled`, 'Save to be enabled');
    await evaluate(`${settingsDialog}.querySelector('.jfs-save').click()`);
    await until(async () => (await bobCatalog()) === '', 'lending to stop');
    check('alice stops lending from her page, and bob\'s catalog is empty', true);
    await openSettings();
    await evaluate(`${lendInput}.click()`);
    await waitFor(`!${fieldInput('Only to chosen users', settingsLibrary('alice movies'))}.disabled`, 'the chosen users option');
    await evaluate(`${fieldInput('Only to chosen users', settingsLibrary('alice movies'))}.click()`);
    const bobBox = `[...${settingsLibrary('alice movies')}.querySelectorAll('.jfs-users')].at(-1)?.querySelectorAll('label.jfs-field')`;
    await waitFor(`[...(${bobBox} || [])].some(l => l.querySelector('span').textContent === 'bob' && !l.querySelector('input').disabled)`, 'bob in the borrowers');
    await evaluate(`[...${bobBox}].find(l => l.querySelector('span').textContent === 'bob').querySelector('input').click()`);
    await waitFor(`${settingsLibrary('alice movies')}.querySelector('.jfs-summary')?.textContent.includes('bob')`, 'the preview');
    await evaluate(`${settingsDialog}.querySelector('.jfs-save').click()`);
    await until(async () => (await bobCatalog()) === 'alice movies', 'lending to bob');
    const aliceSetting = (await apiAs('admin', 'GET', '/JellyfinShare/Libraries')).body.libraries.find(l => l.name === 'alice movies').setting;
    const bobId = (await apiAs('bob', 'GET', '/Users/Me')).body.Id.replace(/-/g, '').toLowerCase();
    check('alice lends to bob only from her page, and bob\'s catalog lists her library',
        aliceSetting.lend === true && JSON.stringify(aliceSetting.lendTo) === JSON.stringify([bobId]), JSON.stringify(aliceSetting));

    // Owner editing off: alice's page becomes read-only.
    check('administrator turns owner editing off', (await setOwnerEditing(false)) === 200);
    await openSettings();
    check('with owner editing off, alice\'s page is read-only', await evaluate(`(() => {
        const inputs = [...${settingsLibrary('alice movies')}.querySelectorAll('input')];
        const save = ${settingsDialog}.querySelector('.jfs-save');
        return inputs.length > 0 && inputs.every(i => i.disabled) && (!save || save.hidden || save.closest('[hidden]'))
            && ${settingsDialog}.textContent.includes('An administrator manages the settings of your libraries.');
    })()`), await evaluate(dialogText));
    check('the buttons preference stays editable', await evaluate(`!${fieldInput('Show the Share and Borrow buttons')}.disabled`));
    check('administrator turns owner editing back on', (await setOwnerEditing(true)) === 200);
    await evaluate(`document.querySelector('dialog.jfs-dialog')?.close()`);

    // 403 on Borrows/{id}: the link lookup for a movie that is not lent.
    check('only plugin routes are used',
        pluginRequests.length > 0 && pluginRequests.every(r => /^200 \/JellyfinShare\/|^404 \/JellyfinShare\/Received\/|^403 \/JellyfinShare\/Borrows\/[0-9a-f]{32}$/.test(r)),
        pluginRequests.join(', '));
    check('no page exceptions', exceptions.length === 0, exceptions.join('; '));
} catch (error) {
    check('browser flow', false, `${error.message}; dialog: ${await evaluate(dialogText)}; requests: ${pluginRequests.slice(-6).join(', ')}; exceptions: ${exceptions.join('; ')}`);
}

ws.close();
process.exit(failures ? 1 : 0);
