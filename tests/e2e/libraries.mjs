// Drives headless Chrome over the DevTools protocol, with no dependencies: signs in as the administrator,
// opens the plugin's settings page and configures libraries against fake_sidecar.py (plugin API v2): owners and
// viewers, libraries that are not configured, senders and borrowers with their reasons, a save that conflicts with
// another administrator's, and sidecars that are too old or too new. Run through run-libraries.sh.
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
const FAMILY = '1'.repeat(32), MOVIES_ALICE = '2'.repeat(32), SHOWS_BOB = '3'.repeat(32), MOVIES_BOB = '4'.repeat(32);
const fakeState = () => JSON.parse(execFileSync('docker', ['exec', sidecar, 'python3', '-c',
    "import urllib.request; print(urllib.request.urlopen('http://127.0.0.1:8000/test/state').read().decode())"]));

const page = '#JellyfinShareConfigPage';
const library = name => `[...document.querySelectorAll('${page} .jfs-library')].find(l => l.querySelector('h3').textContent.startsWith(${JSON.stringify(name)}))`;
const text = name => `${library(name)}?.textContent`;
// The summary of a library as "label: value. label: value.", for example "Owners: Alice. Viewers: Admin."
const summary = name => `(() => {
    const items = [...(${library(name)}?.querySelector('.jfs-summary')?.children || [])].filter(e => !e.hidden);
    let out = '';
    for (let i = 0; i + 1 < items.length; i += 2) out += items[i].textContent + ': ' + items[i + 1].textContent + '. ';
    return out;
})()`;
const unsaved = name => `!${library(name)}.querySelector('.jfs-badge-unsaved').hidden`;
const statusText = `document.querySelector('${page} #JellyfinShareLibrariesStatus').textContent`;
const click = (name, selector) => evaluate(`${library(name)}.querySelector(${JSON.stringify(selector)}).click()`);
const tick = (name, cls, id) => evaluate(`[...${library(name)}.querySelectorAll('.${cls}')].find(b => b.value === '${id}').click()`);
const choose = (name, selector, value) => evaluate(`(() => {
    const select = ${library(name)}.querySelector(${JSON.stringify(selector)});
    select.value = ${JSON.stringify(value)};
    select.dispatchEvent(new Event('change'));
})()`);
// The checkboxes of a list as "id:checked:disabled:label|...".
const boxes = (name, cls) => evaluate(`[...${library(name)}.querySelectorAll('.${cls}')]
    .map(b => b.value + ':' + b.checked + ':' + b.disabled + ':' + b.parentElement.querySelector('span').textContent).join('|')`);
const configured = name => evaluate(`!${library(name)}.querySelector('.jfs-settings').hidden
    && ${library(name)}.querySelector('.jfs-unconfigured').hidden && ${library(name)}.querySelector('.jfs-badge-unconfigured').hidden`);
const fakePost = path => execFileSync('docker', ['exec', sidecar, 'python3', '-c',
    `import urllib.request; urllib.request.urlopen(urllib.request.Request('http://127.0.0.1:8000${path}', method='POST'))`]);
const save = async (what = 'the save') => {
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText} !== 'Saving…' && !${statusText}.startsWith('Unsaved')`, what);
};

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

    // The page is listed in the dashboard sidebar under Plugins; open it from there.
    const menuLink = `[...document.querySelectorAll('a[href*="configurationpage"]')].find(a => decodeURIComponent(a.getAttribute('href')).includes('name=Jellyfin Share'))`;
    await evaluate(`location.hash = '#/dashboard'`);
    await waitFor(`!!${menuLink}`, 'Jellyfin Share in the dashboard sidebar');
    check('the dashboard sidebar lists Jellyfin Share', true);
    await evaluate(`${menuLink}.click()`);
    await waitFor(`document.querySelectorAll('${page} .jfs-library').length === 4`, 'the libraries');
    check('the settings page lists the libraries', true);
    await evaluate(`document.querySelector('${page} #JellyfinShareTest').click()`);
    await waitFor(`document.querySelector('${page} #JellyfinShareStatus').textContent === 'Connected to the sidecar (plugin API v2).'`,
        'the connection test');
    check('Test connection reports plugin API v2', true);

    // As libraries.py left them.
    check('a library without settings shows as not configured', !(await configured('Family Movies'))
        && (await evaluate(text('Family Movies'))).includes('Configure it to choose its owners.'));
    check('a not configured library proposes its suggested owner', !(await configured('Shows Bob'))
        && (await evaluate(text('Shows Bob'))).includes('Configuring it proposes Bob as owner.'), await evaluate(text('Shows Bob')));
    check('owners are chosen among the users who can open the library, a saved owner without access stays ticked',
        (await boxes('Movies Bob', 'jfs-owner')) === `${C}:false:false:Admin (access to all libraries)|${B}:false:false:Bob|${A}:true:false:Alice (cannot open this library)`,
        await boxes('Movies Bob', 'jfs-owner'));
    check('the problem and the viewers are shown', (await evaluate(text('Movies Bob'))).includes('Alice cannot open this library')
        && (await evaluate(summary('Movies Bob'))).startsWith('Owners: Nobody. Viewers: Bob.'), await evaluate(summary('Movies Bob')));
    check('the owners note explains viewers', (await evaluate(text('Movies Alice'))).includes('sees everything in it, changes nothing'));
    check('senders who own no library of this kind are disabled with the reason; a removed sender stays ticked',
        (await boxes('Movies Alice', 'jfs-sender')) === [`${C}:false:true:Admin (owns no library of this kind)`, `${A}:false:false:Alice`,
            `${B}:false:true:Bob (owns no library of this kind)`, `${GONE}:true:false:Removed or disabled user`].join('|'),
        await boxes('Movies Alice', 'jfs-sender'));
    check('lending is off, so its choices are hidden', await evaluate(`${library('Movies Alice')}.querySelector('.jfs-to').closest('.selectContainer').hidden`));

    // Configure Shows Bob: the suggested owner is preselected.
    const saved = JSON.stringify(fakeState().settings);
    await click('Shows Bob', '.jfs-configure');
    check('configuring preselects the suggested owner', await configured('Shows Bob')
        && (await boxes('Shows Bob', 'jfs-owner')).includes(`${B}:true:false:Bob`) && await evaluate(unsaved('Shows Bob')),
        await boxes('Shows Bob', 'jfs-owner'));
    await waitFor(`${summary('Shows Bob')}.startsWith('Owners (after saving): Bob.')`, 'the preview of the new owner');

    // Movies Bob: Bob instead of Alice. Bob then owns a receiving movie library and can borrow from Movies Alice.
    await tick('Movies Bob', 'jfs-owner', B);
    await tick('Movies Bob', 'jfs-owner', A);
    await waitFor(`${summary('Movies Bob')}.startsWith('Owners (after saving): Bob. Viewers (after saving): Nobody.')`, 'the preview of Movies Bob');
    check('the preview clears the problem', !(await evaluate(text('Movies Bob'))).includes('cannot open this library.'));

    // Movies Alice lends to Bob only.
    await click('Movies Alice', '.jfs-lend');
    await choose('Movies Alice', '.jfs-to', 'some');
    await waitFor(`[...${library('Movies Alice')}.querySelectorAll('.jfs-borrower')].find(b => b.value === '${B}')?.disabled === false`,
        'Bob to become eligible to borrow');
    check('borrowers show why others cannot borrow, and become eligible in the preview',
        (await boxes('Movies Alice', 'jfs-borrower')) === [`${C}:false:true:Admin (can already open this library)`,
            `${A}:false:true:Alice (can already open this library)`, `${B}:false:false:Bob`].join('|'), await boxes('Movies Alice', 'jfs-borrower'));
    await tick('Movies Alice', 'jfs-borrower', B);
    await waitFor(`${summary('Movies Alice')}.includes('Can borrow (after saving): Bob.')`, 'the preview of lending');

    // Family Movies: no suggestion, so nobody is preselected.
    await click('Family Movies', '.jfs-configure');
    check('without a suggestion nobody is preselected', !(await boxes('Family Movies', 'jfs-owner')).includes(':true:'));
    await tick('Family Movies', 'jfs-owner', A);
    await tick('Family Movies', 'jfs-owner', B);
    await waitFor(`${summary('Family Movies')}.startsWith('Owners (after saving): Alice, Bob. Viewers (after saving): Nobody.')`, 'the preview of Family Movies');
    let state = fakeState();
    check('changes are previewed, not saved', state.previews > 0 && JSON.stringify(state.settings) === saved, `${state.previews} previews`);
    check('the page says the changes are unsaved', (await evaluate(statusText)).startsWith('Unsaved changes.'), await evaluate(statusText));

    await save();
    state = fakeState();
    const expected = {
        [FAMILY]: { owners: [A, B], receive: true, lend: false },
        [MOVIES_ALICE]: { owners: [A], receive: true, receiveFrom: [GONE], lend: true, lendTo: [B] },
        [MOVIES_BOB]: { owners: [B], receive: true, lend: false },
        [SHOWS_BOB]: { owners: [B], receive: true, lend: false },
    };
    check('the settings reach the sidecar', (await evaluate(statusText)) === 'Library settings saved.'
        && canonical(state.settings) === canonical(expected), JSON.stringify(state.settings));
    check('the page shows the result', (await evaluate(summary('Movies Alice'))).includes('Can borrow: Bob.')
        && await configured('Family Movies') && !(await evaluate(unsaved('Family Movies'))));

    // Setting a library back to not configured leaves it out of the PUT; the others are still sent.
    await click('Family Movies', '.jfs-unconfigure');
    check('a library can be set back to not configured', !(await configured('Family Movies')) && await evaluate(unsaved('Family Movies')));
    await save();
    state = fakeState();
    delete expected[FAMILY];
    check('only that library becomes not configured', canonical(state.settings) === canonical(expected), JSON.stringify(state.settings));

    // Another administrator saves in the meantime.
    fakePost('/test/bump');
    await tick('Movies Bob', 'jfs-owner', C);
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesSave').click()`);
    await waitFor(`${statusText}.startsWith('Another administrator changed')`, 'the conflict message');
    await waitFor(`[...(${library('Movies Bob')}?.querySelectorAll('.jfs-owner') || [])].find(b => b.value === '${C}')?.checked === false`, 'the reload');
    check('a conflicting save is refused and the page reloads', canonical(fakeState().settings) === canonical(expected));
    await tick('Movies Bob', 'jfs-owner', C);
    await save('the second save');
    state = fakeState();
    check('saving again after the reload works and keeps every library', canonical(state.settings[MOVIES_BOB]?.owners) === canonical([B, C].sort())
        && canonical(state.settings[MOVIES_ALICE]) === canonical(expected[MOVIES_ALICE]) && !!state.settings[SHOWS_BOB], JSON.stringify(state.settings));

    // Owner editing (sidecar 3.1.0): on by default, sent with every save.
    const ownerEditing = `document.querySelector('${page} #JellyfinShareOwnerEditing')`;
    check('the owner editing switch is shown, on', await evaluate(`!document.querySelector('${page} #JellyfinShareOwnerEditingContainer').hidden && ${ownerEditing}.checked`));
    await evaluate(`${ownerEditing}.click()`);
    check('turning it off is marked unsaved', (await evaluate(statusText)) === 'Unsaved changes.', await evaluate(statusText));
    await save('the owner editing save');
    state = fakeState();
    check('owner editing is saved, with every library', state.ownerEditing === false && JSON.parse(state.puts.at(-1).body).ownerEditing === false
        && Object.keys(state.settings).length === 3, JSON.stringify(state.puts.at(-1).body).slice(0, 200));
    check('the switch shows the saved value', !(await evaluate(`${ownerEditing}.checked`)));
    await evaluate(`${ownerEditing}.click()`);
    await save('turning owner editing back on');
    check('owner editing is back on', fakeState().ownerEditing === true);

    const shot = await send('Page.captureScreenshot', { format: 'png', captureBeyondViewport: true });
    writeFileSync(screenshot, Buffer.from(shot.result.data, 'base64'));

    // Sidecar 3.0.0: no ownerEditing (it would reject it) and no viewers field.
    fakePost('/test/v30');
    await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesReload').click()`);
    await waitFor(`document.querySelector('${page} #JellyfinShareOwnerEditingContainer').hidden && document.querySelectorAll('${page} .jfs-library').length === 4`, 'the 3.0.0 reload');
    check('3.0.0: the switch is hidden and viewers come from access', (await evaluate(summary('Movies Bob'))).startsWith('Owners: Bob, Admin. Viewers: Nobody.')
        || (await evaluate(summary('Movies Bob'))).startsWith('Owners: Admin, Bob. Viewers: Nobody.'), await evaluate(summary('Movies Bob')));
    check('3.0.0: viewers include users with access to all libraries', (await evaluate(summary('Movies Alice'))).startsWith('Owners: Alice. Viewers: Admin.'),
        await evaluate(summary('Movies Alice')));
    await tick('Movies Alice', 'jfs-owner', C);
    await save('the 3.0.0 save');
    check('3.0.0: saving sends no ownerEditing', (await evaluate(statusText)) === 'Library settings saved.'
        && !('ownerEditing' in JSON.parse(fakeState().puts.at(-1).body)), await evaluate(statusText));
    fakePost('/test/v31');

    // A sidecar before 3.0.0, then one that dropped v2.
    for (const [mode, advice] of [['too-old', 'Update jellyfin-share to 3.0.0 or later.'], ['gone', 'Update the Jellyfin Share plugin.']]) {
        fakePost(`/test/${mode}`);
        await evaluate(`document.querySelector('${page} #JellyfinShareLibrariesReload').click()`);
        await waitFor(`${statusText}.endsWith(${JSON.stringify(advice)})`, `the ${mode} message on the libraries`);
        check(`${mode}: the libraries say what to update`, (await evaluate(`document.querySelectorAll('${page} .jfs-library').length`)) === 0);
        await evaluate(`document.querySelector('${page} #JellyfinShareTest').click()`);
        await waitFor(`document.querySelector('${page} #JellyfinShareStatus').textContent.endsWith(${JSON.stringify(advice)})`, `the ${mode} connection test`);
        check(`${mode}: the connection test says what to update`, true, await evaluate(`document.querySelector('${page} #JellyfinShareStatus').textContent`));
    }
    fakePost('/test/normal');

    // Jellyfin Web's own query library throws CancelledError when navigation cancels a request.
    const ours = exceptions.filter(e => !e.startsWith('e: CancelledError'));
    check('no page exceptions', ours.length === 0, ours.join('; '));
} catch (error) {
    check('browser flow', false, error.message);
}

ws.close();
process.exit(failures ? 1 : 0);
