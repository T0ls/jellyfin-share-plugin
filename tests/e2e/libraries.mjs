// Drives headless Chrome over the DevTools protocol, with no dependencies: signs in as the administrator,
// opens the plugin's settings page and changes library ownership against fake_sidecar.py, including a save
// that conflicts with another administrator's. Run through run-libraries.sh.
// Usage: node libraries.mjs <debugging port> <Jellyfin URL> <fake sidecar container> <screenshot path>
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';

const [port, base, sidecar, screenshot] = process.argv.slice(2);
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
const exceptions = [];
ws.addEventListener('message', ({ data }) => {
    const msg = JSON.parse(data);
    if (msg.id && pending.has(msg.id)) {
        pending.get(msg.id)(msg);
        pending.delete(msg.id);
    }
    if (msg.method === 'Runtime.exceptionThrown') exceptions.push(msg.params.exceptionDetails.exception?.description || msg.params.exceptionDetails.text);
});
const send = (method, params = {}) => new Promise(resolve => {
    const id = ++seq;
    pending.set(id, resolve);
    ws.send(JSON.stringify({ id, method, params }));
});
const evaluate = async expression => {
    const { result } = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (result?.exceptionDetails) throw new Error(`${result.exceptionDetails.exception?.description} in: ${expression}`);
    return result?.result?.value;
};
const waitFor = async (expression, what, timeout = 30000) => {
    for (const end = Date.now() + timeout; Date.now() < end; await sleep(250)) {
        if (await evaluate(expression)) return;
    }
    throw new Error(`Timed out waiting for ${what}`);
};
// JSON with object keys sorted, to compare settings regardless of key order.
const canonical = value => JSON.stringify(value, (_, v) => v && typeof v === 'object' && !Array.isArray(v)
    ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => a.localeCompare(b))) : v);
const A = 'a'.repeat(32), B = 'b'.repeat(32), C = 'c'.repeat(32), GONE = 'd'.repeat(32);
const fakeState = () => JSON.parse(execFileSync('docker', ['exec', sidecar, 'python3', '-c',
    "import urllib.request; print(urllib.request.urlopen('http://127.0.0.1:8000/test/state').read().decode())"]));

const page = '#JellyfinShareConfigPage';
const library = name => `[...document.querySelectorAll('${page} .jfs-library')].find(l => l.querySelector('h3').textContent.startsWith(${JSON.stringify(name)}))`;
const text = name => `${library(name)}?.textContent`;
// The summary of a library as "label: value. label: value.", for example "Can share now: Alice. Receives shares for: Alice."
const summary = name => `(() => {
    const items = [...(${library(name)}?.querySelector('.jfs-summary')?.children || [])];
    let out = '';
    for (let i = 0; i + 1 < items.length; i += 2) out += items[i].textContent + ': ' + items[i + 1].textContent + '. ';
    return out;
})()`;
const unsaved = name => `!${library(name)}.querySelector('.jfs-badge-unsaved').hidden`;
const statusText = `document.querySelector('${page} #JellyfinShareLibrariesStatus').textContent`;
const setMode = (name, mode) => evaluate(`(() => {
    const select = ${library(name)}.querySelector('select[id$="-mode"]');
    select.value = ${JSON.stringify(mode)};
    select.dispatchEvent(new Event('change'));
})()`);

try {
    await send('Runtime.enable');
    await send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 2000, deviceScaleFactor: 1, mobile: false });
    await send('Page.navigate', { url: `${base}/web/#/login` });

    await waitFor(`!!document.querySelector('#txtManualName, .btnManual')`, 'the login page');
    await evaluate(`(() => {
        const manual = document.querySelector('.btnManual');
        if (manual && !document.querySelector('#txtManualName')?.offsetParent) manual.click();
    })()`);
    await waitFor(`!!document.querySelector('#txtManualName')?.offsetParent`, 'the login form');
    await evaluate(`(() => {
        document.querySelector('#txtManualName').value = 'admin';
        document.querySelector('#txtManualPassword').value = 'adminpw';
        document.querySelector('.manualLoginForm').requestSubmit();
    })()`);
    await waitFor(`!!window.ApiClient?.accessToken() && !location.hash.includes('login')`, 'sign-in');

    await evaluate(`location.hash = '#/configurationpage?name=' + encodeURIComponent('Jellyfin Share')`);
    await waitFor(`document.querySelectorAll('${page} .jfs-library').length === 3`, 'the libraries');
    check('the settings page lists the libraries', true);
    await evaluate(`document.querySelector('${page} #JellyfinShareTest').click()`);
    await waitFor(`document.querySelector('${page} #JellyfinShareStatus').textContent === 'Connected to the sidecar (plugin API v1).'`,
        'the connection test');
    check('Test connection reports the sidecar', true);
    check('automatic ownership with several users is reported', (await evaluate(text('Family Movies'))).includes('2 users can open this library'));
    check('the automatic owner is shown', (await evaluate(summary('Movies Alice'))).includes('Can share now: Alice.'));
    check('a saved owner without access is kept and reported', await evaluate(`(() => {
        const l = ${library('Shows Bob')};
        const user = l.querySelector('select[id$="-user"]');
        return l.querySelector('select[id$="-mode"]').value === 'user' && user.value === '${'a'.repeat(32)}'
            && user.selectedOptions[0].textContent === 'A user without access to this library'
            && !user.closest('.selectContainer').hidden && l.textContent.includes('The owner cannot open this library');
    })()`));
    check('the owner list appears only for a specific user',
        await evaluate(`${library('Family Movies')}.querySelector('select[id$="-user"]').closest('.selectContainer').hidden`));
    check('saved senders are shown, including a removed user', await evaluate(`(() => {
        const l = ${library('Movies Alice')};
        return l.querySelector('.jfs-from').value === 'some' && !l.querySelector('.jfs-senders').hidden
            && [...l.querySelectorAll('.jfs-sender')].map(b => b.value + ':' + b.checked).join('|')
                === '${C}:false|${A}:false|${B}:false|${GONE}:true'
            && l.querySelector('.jfs-senders').textContent.includes('Removed or disabled user');
    })()`));
    check('a library receiving from everyone hides the user list', await evaluate(`(() => {
        const l = ${library('Family Movies')};
        return l.querySelector('.jfs-from').value === 'all' && l.querySelector('.jfs-senders').hidden;
    })()`));
    check('a library receiving only from a removed user receives for nobody',
        (await evaluate(summary('Movies Alice'))).includes('Receives shares for: Nobody.'), await evaluate(summary('Movies Alice')));

    // Family Movies: owned by Bob. Shows Bob: owned by Bob, receives no shares.
    const saved = JSON.stringify(fakeState().settings);
    await setMode('Family Movies', 'user');
    check('choosing a specific user shows the users who can open the library', await evaluate(`(() => {
        const user = ${library('Family Movies')}.querySelector('select[id$="-user"]');
        return !user.closest('.selectContainer').hidden
            && [...user.options].map(o => o.textContent).join('|') === 'Admin (access to all libraries)|Alice|Bob';
    })()`));
    await evaluate(`(() => {
        const user = ${library('Family Movies')}.querySelector('select[id$="-user"]');
        user.value = '${'b'.repeat(32)}';
        user.dispatchEvent(new Event('change'));
    })()`);
    await waitFor(`${summary('Family Movies')}.includes('Can share (after saving): Bob.')`, 'the preview of the new owner');
    await evaluate(`(() => {
        const l = ${library('Shows Bob')};
        const user = l.querySelector('select[id$="-user"]');
        user.value = '${'b'.repeat(32)}';
        user.dispatchEvent(new Event('change'));
        l.querySelector('.jfs-receive').click();
    })()`);
    await waitFor(`${summary('Shows Bob')}.includes('Receives shares for (after saving): Nobody.')`, 'the preview of receiving');
    let state = fakeState();
    const shows = await evaluate(text('Shows Bob'));
    check('changes are previewed, not saved', state.previews > 0 && JSON.stringify(state.settings) === saved,
        `${state.previews} previews, settings ${JSON.stringify(state.settings)}`);
    check('the preview updates owners and problems', (await evaluate(summary('Shows Bob'))).includes('Can share (after saving): Bob.')
        && !shows.includes('The owner cannot open this library'), shows);
    check('changed libraries are marked unsaved, others are not', await evaluate(unsaved('Family Movies'))
        && await evaluate(unsaved('Shows Bob')) && !(await evaluate(unsaved('Movies Alice'))));
    check('a library whose result does not change shows the current state',
        (await evaluate(summary('Movies Alice'))) === 'Can share now: Alice. Receives shares for: Nobody. ', await evaluate(summary('Movies Alice')));
    check('the page says the changes are unsaved', (await evaluate(statusText)).startsWith('Unsaved changes.'), await evaluate(statusText));
    check('turning receiving off hides the senders',
        await evaluate(`${library('Shows Bob')}.querySelector('.jfs-from').closest('.selectContainer').hidden`));
    await evaluate(`[...${library('Movies Alice')}.querySelectorAll('.jfs-sender')].find(b => b.value === '${B}').click()`);
    await waitFor(`${summary('Movies Alice')}.includes('Receives shares for (after saving): Alice (from Bob).')`, 'the preview of a chosen sender');
    check('choosing a sender previews whose shares land there', await evaluate(unsaved('Movies Alice')));
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText} === 'Library settings saved.'`, 'the save');
    state = fakeState();
    const b = B;
    check('the settings reach the sidecar', canonical(state.settings) === canonical({
        ['1'.repeat(32)]: { mode: 'user', receive: true, userId: B },
        ['2'.repeat(32)]: { mode: 'auto', receive: true, receiveFrom: [B, GONE] },
        ['3'.repeat(32)]: { mode: 'user', receive: false, userId: B },
    }), JSON.stringify(state.settings));
    check('the page shows the result', (await evaluate(summary('Family Movies'))).includes('Can share now: Bob.')
        && (await evaluate(summary('Shows Bob'))).includes('Receives shares for: Nobody.')
        && (await evaluate(summary('Movies Alice'))).includes('Receives shares for: Alice (from Bob).')
        && !(await evaluate(unsaved('Family Movies'))));

    // Another administrator saves in the meantime.
    execFileSync('docker', ['exec', sidecar, 'python3', '-c',
        "import urllib.request; urllib.request.urlopen(urllib.request.Request('http://127.0.0.1:8000/test/bump', method='POST'))"]);
    await setMode('Movies Alice', 'none');
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText}.startsWith('Another administrator changed')`, 'the conflict message');
    await waitFor(`${library('Movies Alice')}?.querySelector('select[id$="-mode"]').value === 'auto'`, 'the reload');
    check('a conflicting save is refused and the page reloads', fakeState().settings['2'.repeat(32)]?.mode === 'auto');
    await setMode('Movies Alice', 'everyone');
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText} === 'Library settings saved.'`, 'the second save');
    state = fakeState();
    check('saving again after the reload works', state.settings['2'.repeat(32)]?.mode === 'everyone'
        && state.settings['1'.repeat(32)]?.userId === b, JSON.stringify(state.settings));

    // A sidecar before 2.1.0 has no previews.
    execFileSync('docker', ['exec', sidecar, 'python3', '-c',
        "import urllib.request; urllib.request.urlopen(urllib.request.Request('http://127.0.0.1:8000/test/preview-off', method='POST'))"]);
    await setMode('Movies Alice', 'none');
    await waitFor(`${statusText}.includes('This sidecar cannot preview them')`, 'the no-preview notice');
    check('without previews the page asks to save', (await evaluate(summary('Movies Alice'))).includes('Can share now: Admin, Alice.'));
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesReload').click()`);
    await waitFor(`${library('Movies Alice')}?.querySelector('select[id$="-mode"]').value === 'everyone'`, 'the reload');

    const shot = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
    writeFileSync(screenshot, Buffer.from(shot.result.data, 'base64'));
    // Jellyfin Web's own query library throws CancelledError when navigation cancels a request.
    const ours = exceptions.filter(e => !e.startsWith('e: CancelledError'));
    check('no page exceptions', ours.length === 0, ours.join('; '));
} catch (error) {
    check('browser flow', false, error.message);
}

ws.close();
process.exit(failures ? 1 : 0);
