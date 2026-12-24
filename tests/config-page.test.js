// Runs the script of the settings page against a small stand-in for the browser and the Jellyfin client.
// Usage: node --test tests/config-page.test.js
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');

const pagePath = process.env.CONFIG_PAGE
    || path.join(__dirname, '..', 'Jellyfin.Plugin.FirstAdded', 'Configuration', 'configPage.html');
const html = fs.readFileSync(pagePath, 'utf8');
const script = html.split('<script>')[1].split('</script>')[0];
const MOVIES = { Id: 'AAAAAAAA-0000-0000-0000-000000000001', Name: 'Movies' };
const SHOWS = { Id: 'BBBBBBBB-0000-0000-0000-000000000002', Name: 'Shows' };
const MOVIES_ID = 'aaaaaaaa000000000000000000000001';
const SHOWS_ID = 'bbbbbbbb000000000000000000000002';

function element() {
    return {
        listeners: {}, dataset: {}, children: [], checked: false, disabled: false, content: '',
        get textContent() { return this.content; },
        set textContent(value) { this.content = value; this.children = []; },
        addEventListener(type, listener) { this.listeners[type] = listener; },
        appendChild(child) { this.children.push(child); },
        setAttribute() {},
    };
}

async function open({ libraries = [MOVIES, SHOWS], failing = {}, preview = [] } = {}) {
    const elements = {};
    const find = (selector) => (elements[selector] ??= element());
    const buttons = [...html.matchAll(/data-action="(\w+)"/g)].map(([, action]) => Object.assign(element(), { dataset: { action } }));
    const boxes = () => find('#FirstAddedLibraries').children.flatMap((label) => label.children).filter((child) => child.dataset.library);
    const page = Object.assign(element(), {
        querySelector: find,
        querySelectorAll: (selector) => selector === '[data-action]' ? buttons
            : selector === '[data-library]' ? boxes() : boxes().filter((box) => box.checked),
    });
    const view = { alerts: [], saved: null, failing, boxes, find };
    const stored = { Enabled: true, IncludeMovies: true, IncludeEpisodes: true, RespectManualDateEdits: true, LibraryIds: [MOVIES_ID, SHOWS_ID] };
    const answer = (name, value) => failing[name] ? Promise.reject(new Error('HTTP 500')) : Promise.resolve(structuredClone(value));
    const status = { Records: 1, Backups: 0, InitializedScopes: [], PendingWrites: 0, Libraries: libraries };
    const globals = {
        document: { querySelector: () => page, createElement: element },
        window: { confirm: () => true },
        Dashboard: { showLoadingMsg() {}, hideLoadingMsg() {}, alert: (message) => view.alerts.push(message) },
        ApiClient: {
            getUrl: (url) => url,
            getPluginConfiguration: () => answer('configuration', stored),
            updatePluginConfiguration: async (id, value) => { view.saved = structuredClone(value); },
            ajax: ({ url }) => url.endsWith('Status') ? answer('status', status)
                : url.endsWith('Preview') ? answer('preview', preview) : answer('action', { Recorded: 1, Restored: 2, Skipped: 3 }),
        },
    };
    const settled = () => new Promise((resolve) => setTimeout(resolve, 5));
    new Function(...Object.keys(globals), script)(...Object.values(globals));
    view.show = () => { page.listeners.pageshow(); return settled(); };
    view.submit = () => { find('form').listeners.submit({ preventDefault() {} }); return settled(); };
    view.press = (action) => { buttons.find((button) => button.dataset.action === action).listeners.click(); return settled(); };
    await view.show();
    return view;
}

test('saves the ticked libraries', async () => {
    const view = await open();
    assert.equal(view.boxes().length, 2);
    view.boxes()[1].checked = false;
    await view.submit();
    assert.deepEqual(view.saved.LibraryIds, [MOVIES_ID]);
});

test('keeps the library selection when the libraries could not be loaded', async () => {
    const view = await open({ failing: { status: true } });
    view.find('#Enabled').checked = false;
    await view.submit();
    assert.deepEqual(view.saved?.LibraryIds, [MOVIES_ID, SHOWS_ID]);
    assert.equal(view.saved.Enabled, false, 'preservation can still be disabled');
    assert.match(view.find('#FirstAddedStatus').textContent, /could not be loaded/);
});

test('saves nothing before the settings are loaded', async () => {
    const view = await open({ failing: { configuration: true } });
    await view.submit();
    assert.equal(view.saved, null);
    assert.equal(view.find('button[type="submit"]').disabled, true);
    assert.match(html, /<button[^>]*type="submit"[^>]* disabled/, 'the button starts disabled');
    view.failing.configuration = false;
    await view.show();
    assert.equal(view.find('button[type="submit"]').disabled, false);
    await view.submit();
    assert.deepEqual(view.saved.LibraryIds, [MOVIES_ID, SHOWS_ID]);
});

test('keeps a selected library that is not listed now', async () => {
    const view = await open({ libraries: [MOVIES] });
    view.boxes()[0].checked = false;
    await view.submit();
    assert.deepEqual(view.saved.LibraryIds, [SHOWS_ID]);
});

test('a library without an ID does not hide the others', async () => {
    const view = await open({ libraries: [{ Id: null, Name: 'Broken' }, MOVIES, SHOWS] });
    assert.equal(view.boxes().length, 2);
    await view.submit();
    assert.deepEqual(view.saved.LibraryIds, [MOVIES_ID, SHOWS_ID]);
});

test('a saved change is not reported as failed when only the status is missing', async () => {
    const view = await open();
    view.failing.status = true;
    await view.submit();
    assert.equal(view.alerts.length, 1);
    assert.match(view.alerts[0], /Settings saved/);
    await view.press('Reconcile');
    assert.match(view.find('#FirstAddedResults').textContent, /restored: 2/);
    assert.equal(view.alerts.length, 1);
});

test('a failed action is reported', async () => {
    const view = await open({ failing: { action: true } });
    await view.press('Rollback');
    assert.equal(view.alerts.length, 1);
    assert.match(view.alerts[0], /could not finish/);
});

test('preview lists the items that need attention and counts the rest', async () => {
    const row = (Action, Name) => ({ Action, Name, CurrentDateUtc: '2026-10-01T09:00:00Z', FirstAddedUtc: '2024-02-03T12:34:56Z' });
    const view = await open({ preview: [row('Keep', 'Quiet'), row('Restore', 'Changed'), row('Identity conflict', 'Wrong'), row('Keep', 'Silent')] });
    await view.press('Preview');
    const text = view.find('#FirstAddedResults').textContent;
    assert.match(text, /Restore: Changed/);
    assert.match(text, /Identity conflict: Wrong/);
    assert.doesNotMatch(text, /Quiet|Silent/);
    assert.match(text, /2 items keep their date/);
});

test('preview gives the reason for skipped and conflicting items', async () => {
    const view = await open({ preview: [
        { Action: 'Skipped', Name: 'Home video', CurrentDateUtc: '2026-10-01T09:00:00Z', FirstAddedUtc: null, Reason: 'no usable provider ID' },
        { Action: 'Identity conflict', Name: 'Wrong', CurrentDateUtc: '2026-10-02T09:00:00Z', FirstAddedUtc: null, Reason: '<b>changed</b>' },
        { Action: 'Record new title', Name: 'New', CurrentDateUtc: '2026-10-03T09:00:00Z', FirstAddedUtc: null },
    ] });
    await view.press('Preview');
    assert.deepEqual(view.find('#FirstAddedResults').textContent.split('\n'), [
        'Skipped: Home video | no usable provider ID',
        'Identity conflict: Wrong | <b>changed</b>',
        'Record new title: New | 2026-10-03T09:00:00Z → (new title)',
        '0 items keep their date.',
    ]);
});
