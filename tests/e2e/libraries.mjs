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
const fakeState = () => JSON.parse(execFileSync('docker', ['exec', sidecar, 'python3', '-c',
    "import urllib.request; print(urllib.request.urlopen('http://127.0.0.1:8000/test/state').read().decode())"]));

const page = '#JellyfinShareConfigPage';
const library = name => `[...document.querySelectorAll('${page} .jfs-library')].find(l => l.querySelector('h3').textContent.startsWith(${JSON.stringify(name)}))`;
const text = name => `${library(name)}?.textContent`;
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
    check('the automatic owner is shown', (await evaluate(text('Movies Alice'))).includes('Can share now: Alice.'));
    check('a saved owner without access is kept and reported', await evaluate(`(() => {
        const l = ${library('Shows Bob')};
        const user = l.querySelector('select[id$="-user"]');
        return l.querySelector('select[id$="-mode"]').value === 'user' && user.value === '${'a'.repeat(32)}'
            && user.selectedOptions[0].textContent === 'A user without access to this library'
            && !user.closest('.selectContainer').hidden && l.textContent.includes('The owner cannot open this library');
    })()`));
    check('the owner list appears only for a specific user',
        await evaluate(`${library('Family Movies')}.querySelector('select[id$="-user"]').closest('.selectContainer').hidden`));

    // Family Movies: owned by Bob. Shows Bob: owned by Bob, receives no shares.
    await setMode('Family Movies', 'user');
    check('choosing a specific user shows the users who can open the library', await evaluate(`(() => {
        const user = ${library('Family Movies')}.querySelector('select[id$="-user"]');
        return !user.closest('.selectContainer').hidden
            && [...user.options].map(o => o.textContent).join('|') === 'Admin (access to all libraries)|Alice|Bob';
    })()`));
    await evaluate(`${library('Family Movies')}.querySelector('select[id$="-user"]').value = '${'b'.repeat(32)}'`);
    await evaluate(`(() => {
        const l = ${library('Shows Bob')};
        l.querySelector('select[id$="-user"]').value = '${'b'.repeat(32)}';
        l.querySelector('input[type=checkbox]').click();
    })()`);
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText} === 'Library settings saved.'`, 'the save');
    let state = fakeState();
    const b = 'b'.repeat(32);
    check('the settings reach the sidecar', JSON.stringify(state.settings) === JSON.stringify({
        ['1'.repeat(32)]: { mode: 'user', receive: true, userId: b },
        ['3'.repeat(32)]: { mode: 'user', receive: false, userId: b },
    }), JSON.stringify(state.settings));
    check('the page shows the result', (await evaluate(text('Family Movies'))).includes('Can share now: Bob.')
        && (await evaluate(text('Shows Bob'))).includes('Receives shares for: nobody.'));

    // Another administrator saves in the meantime.
    execFileSync('docker', ['exec', sidecar, 'python3', '-c',
        "import urllib.request; urllib.request.urlopen(urllib.request.Request('http://127.0.0.1:8000/test/bump', method='POST'))"]);
    await setMode('Movies Alice', 'none');
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText}.startsWith('Another administrator changed')`, 'the conflict message');
    await waitFor(`${library('Movies Alice')}?.querySelector('select[id$="-mode"]').value === 'auto'`, 'the reload');
    check('a conflicting save is refused and the page reloads', fakeState().settings['2'.repeat(32)] === undefined);
    await setMode('Movies Alice', 'everyone');
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText} === 'Library settings saved.'`, 'the second save');
    state = fakeState();
    check('saving again after the reload works', state.settings['2'.repeat(32)]?.mode === 'everyone'
        && state.settings['1'.repeat(32)]?.userId === b, JSON.stringify(state.settings));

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
