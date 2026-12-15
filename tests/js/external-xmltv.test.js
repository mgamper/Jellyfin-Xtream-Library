'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { loadConfig } = require('./helpers/config-harness');

const projectRoot = path.resolve(__dirname, '../..');
const html = fs.readFileSync(path.join(projectRoot, 'Jellyfin.Xtream.Library/Configuration/Web/config.html'), 'utf8');
const hoursTag = html.match(/<input\b[^>]*id="txtExternalXmltvHours"[^>]*>/)[0];
const minHours = Number(hoursTag.match(/\bmin="(\d+)"/)[1]);
const maxHours = Number(hoursTag.match(/\bmax="(\d+)"/)[1]);
const clone = (value) => JSON.parse(JSON.stringify(value));
const PROVIDER_A = '11111111-1111-4111-8111-111111111111';
const PROVIDER_B = '22222222-2222-4222-8222-222222222222';
const SECRET_URL = 'https://guide.invalid/private?token=do-not-display';

function source(id = 'source-a', extra = {}) {
    return Object.assign({
        SourceId: id, SourceUrl: SECRET_URL, DisplayName: 'Guide', Enabled: true,
        RefreshIntervalHours: 24, EnableAutoMatch: true,
        ChannelMappings: [], AmbiguousMappings: [], UnmappedChannelIds: []
    }, extra);
}

function page(t, config = {}) {
    const ui = loadConfig();
    const previousDocument = global.document;
    const previousConfirm = global.confirm;
    class Element {
        constructor() {
            this.children = [];
            this.handlers = {};
            this.value = '';
            this.checked = false;
        }
        set textContent(value) { this.text = String(value); this.children = []; }
        get textContent() { return this.text || ''; }
        set innerHTML(_) { throw new Error('External guide data must not be inserted as HTML'); }
        get options() { return this.children; }
        appendChild(child) { this.children.push(child); }
        addEventListener(event, handler) { this.handlers[event] = handler; }
    }
    const elements = new Map();
    global.document = {
        getElementById(id) {
            if (!elements.has(id)) elements.set(id, new Element());
            return elements.get(id);
        },
        createElement() { return new Element(); }
    };
    document.getElementById('txtExternalXmltvHours').min = String(minHours);
    document.getElementById('txtExternalXmltvHours').max = String(maxHours);
    global.confirm = () => true;
    t.after(() => {
        if (previousDocument === undefined) delete global.document;
        else global.document = previousDocument;
        if (previousConfirm === undefined) delete global.confirm;
        else global.confirm = previousConfirm;
    });
    ui.providers = [
        { ProviderId: PROVIDER_A, Name: 'First', Password: 'unchanged-a' },
        { ProviderId: PROVIDER_B, Name: 'Second', Password: 'unchanged-b' }
    ];
    ui.initExternalXmltv();
    ui.loadExternalXmltv(config);
    return { ui, get: (id) => document.getElementById(id), elements };
}

test('opening and saving untouched settings does not create defaults or replace server data', (t) => {
    const { ui } = page(t, { ExternalXmltvSources: [source()] });
    const latest = {
        Providers: [{ ProviderId: PROVIDER_A, Password: 'provider-secret' }],
        ExternalXmltvSources: [source('source-a', { LastParseUtc: 'new-server-value', FutureField: { keep: true } })],
        Unrelated: { preserve: ['all', 'settings'] }
    };
    const before = clone(latest);
    const originalSources = latest.ExternalXmltvSources;
    ui.mergeExternalXmltv(latest);
    assert.deepEqual(latest, before);
    assert.equal(latest.ExternalXmltvSources, originalSources);
    assert.equal(Object.hasOwn(latest, 'EnableExternalXmltvSources'), false);
});

test('source edits merge only changed fields while preserving new diagnostics and credentials', (t) => {
    const { ui, get } = page(t, { ExternalXmltvSources: [source()] });
    get('txtExternalXmltvName').value = 'Edited guide';
    get('txtExternalXmltvName').oninput();
    get('chkEnableExternalXmltvSources').checked = true;
    get('chkExternalXmltvEnabled').checked = false;
    get('chkExternalXmltvEnabled').onchange();
    get('chkExternalXmltvAutoMatch').checked = false;
    get('chkExternalXmltvAutoMatch').onchange();
    const latest = {
        Providers: clone(ui.providers),
        ExternalXmltvSources: [source('source-a', {
            LastFetchError: 'server update', FutureSetting: true,
            ChannelMappings: [{ ExternalChannelId: 'new', ProviderId: PROVIDER_A, StreamId: 99 }]
        })],
        Other: 'untouched'
    };
    const providers = clone(latest.Providers);
    ui.mergeExternalXmltv(latest);
    assert.equal(latest.EnableExternalXmltvSources, true);
    assert.equal(latest.ExternalXmltvSources[0].SourceId, 'source-a');
    assert.equal(latest.ExternalXmltvSources[0].DisplayName, 'Edited guide');
    assert.equal(latest.ExternalXmltvSources[0].SourceUrl, SECRET_URL);
    assert.equal(latest.ExternalXmltvSources[0].Enabled, false);
    assert.equal(latest.ExternalXmltvSources[0].EnableAutoMatch, false);
    assert.equal(latest.ExternalXmltvSources[0].LastFetchError, 'server update');
    assert.equal(latest.ExternalXmltvSources[0].FutureSetting, true);
    assert.equal(latest.ExternalXmltvSources[0].ChannelMappings[0].StreamId, 99);
    assert.deepEqual(latest.Providers, providers);
    assert.equal(latest.Other, 'untouched');
});

test('add, reorder, edit URL and delete retain stable identities and a 24-hour default', (t) => {
    const { ui, get } = page(t, { ExternalXmltvSources: [source('source-a'), source('source-b')] });
    const descriptor = Object.getOwnPropertyDescriptor(globalThis, 'crypto');
    let counter = 0;
    Object.defineProperty(globalThis, 'crypto', {
        configurable: true,
        value: { getRandomValues(bytes) { bytes.fill(++counter); return bytes; } }
    });
    t.after(() => {
        if (descriptor) Object.defineProperty(globalThis, 'crypto', descriptor);
        else delete globalThis.crypto;
    });
    get('btnExternalXmltvAdd').onclick();
    const added = ui.externalXmltvSource();
    const id = added.SourceId;
    assert.match(id, /^[\da-f]{8}-[\da-f]{4}-4[\da-f]{3}-[89ab][\da-f]{3}-[\da-f]{12}$/);
    assert.equal(added.RefreshIntervalHours, 24);
    assert.equal(added.Enabled, true);
    get('txtExternalXmltvUrl').value = 'https://other.invalid/new?secret=hidden';
    get('txtExternalXmltvUrl').oninput();
    get('btnExternalXmltvUp').onclick();
    get('btnExternalXmltvUp').onclick();
    assert.equal(ui.externalXmltvSource().SourceId, id);
    ui.externalXmltvState.selected = 2;
    get('btnExternalXmltvDelete').onclick();
    const latest = { ExternalXmltvSources: [source('source-a'), source('source-b'), source('server-added')] };
    ui.mergeExternalXmltv(latest);
    assert.deepEqual(latest.ExternalXmltvSources.map((s) => s.SourceId), [id, 'source-a', 'server-added']);
    assert.equal(latest.ExternalXmltvSources[0].SourceUrl, 'https://other.invalid/new?secret=hidden');
});

test('invalid URLs and intervals fail generically without revealing source credentials', (t) => {
    const { ui } = page(t, { ExternalXmltvSources: [source()] });
    for (const url of ['file:///private/guide.xml', 'javascript:secret-token', 'not-a-url-secret']) {
        ui.editExternalXmltvField('SourceUrl', url);
        assert.throws(() => ui.mergeExternalXmltv({ ExternalXmltvSources: [source()] }), (error) => {
            assert.equal(error.message.includes(url), false);
            return /HTTP\(S\)/.test(error.message);
        });
    }
    ui.editExternalXmltvField('SourceUrl', SECRET_URL);
    for (const hours of [0, -1, 1.5, NaN, maxHours + 1, 1000000000, 2147483647]) {
        ui.editExternalXmltvField('RefreshIntervalHours', hours);
        assert.throws(() => ui.mergeExternalXmltv({ ExternalXmltvSources: [source()] }), /positive integer/);
    }
});

test('refresh interval editor matches backend bounds and accepts valid boundaries', (t) => {
    const model = fs.readFileSync(path.join(projectRoot, 'Jellyfin.Xtream.Library/Configuration/ExternalXmltvSource.cs'), 'utf8');
    assert.equal(minHours, Number(model.match(/MinRefreshIntervalHours\s*=\s*(\d+)/)[1]));
    assert.equal(maxHours, Number(model.match(/MaxRefreshIntervalHours\s*=\s*(\d+)/)[1]));
    const { ui } = page(t, { ExternalXmltvSources: [source()] });
    for (const hours of [minHours, 24, maxHours]) {
        ui.editExternalXmltvField('RefreshIntervalHours', hours);
        const latest = { ExternalXmltvSources: [source()] };
        ui.mergeExternalXmltv(latest);
        assert.equal(latest.ExternalXmltvSources[0].RefreshIntervalHours, hours);
    }
});

test('legacy out-of-range interval is visibly identified', (t) => {
    const { get } = page(t, { ExternalXmltvSources: [source('source-a', { RefreshIntervalHours: 1000000000 })] });
    assert.match(get('externalXmltvStatus').textContent, /outside the supported range/);
});

test('ambiguous confirmation binds the exact provider ID and stream ID even after provider reordering', (t) => {
    const { ui, get } = page(t, {
        ExternalXmltvSources: [source('source-a', {
            AmbiguousMappings: [{
                ExternalChannelId: 'same-local-id',
                Candidates: [
                    { ProviderId: PROVIDER_A, StreamId: 7 },
                    { ProviderId: PROVIDER_B, StreamId: 7 }
                ]
            }],
            UnmappedChannelIds: ['same-local-id', 'other']
        })]
    });
    ui.providers.reverse();
    ui.providers[0].Name = 'Renamed second provider';
    const candidateButton = get('externalXmltvMappings').children[1].children[1];
    assert.equal(candidateButton.textContent, 'Confirm candidate');
    candidateButton.handlers.click();
    const latest = {
        ExternalXmltvSources: [source('source-a', {
            AmbiguousMappings: [{ ExternalChannelId: 'same-local-id', Candidates: [] }, { ExternalChannelId: 'new-review', Candidates: [] }],
            UnmappedChannelIds: ['same-local-id', 'other', 'server-added'],
            ChannelMappings: [{ ExternalChannelId: 'server-mapping', ProviderId: PROVIDER_A, StreamId: 100 }]
        })]
    };
    ui.mergeExternalXmltv(latest);
    const merged = latest.ExternalXmltvSources[0];
    const manual = merged.ChannelMappings.find((m) => m.ExternalChannelId === 'same-local-id');
    assert.equal(manual.ProviderId, PROVIDER_B);
    assert.equal(manual.StreamId, 7);
    assert.equal(manual.IsManual, true);
    assert.equal(manual.MatchMethod, 'ManualMapping');
    assert.equal(merged.ChannelMappings.length, 2);
    assert.deepEqual(merged.UnmappedChannelIds, ['other', 'server-added']);
    assert.deepEqual(merged.AmbiguousMappings.map((m) => m.ExternalChannelId), ['new-review']);
});

test('manual creation, replacement and removal do not mutate unrelated mappings or invent channels', (t) => {
    const { ui, get } = page(t, { ExternalXmltvSources: [source()] });
    get('txtExternalXmltvChannel').value = ' exact-id ';
    get('selExternalXmltvProvider').value = PROVIDER_A;
    get('txtExternalXmltvStream').value = '123';
    get('btnExternalXmltvMap').onclick();
    assert.equal(ui.externalXmltvSource().ChannelMappings[0].ExternalChannelId, ' exact-id ');
    ui.setExternalXmltvMapping(' exact-id ', PROVIDER_B, 456);
    assert.equal(ui.externalXmltvSource().ChannelMappings.length, 1);
    assert.equal(ui.externalXmltvSource().ChannelMappings[0].ProviderId, PROVIDER_B);
    ui.changeExternalXmltvMapping(' exact-id ', null);
    const latest = { ExternalXmltvSources: [source('source-a', {
        ChannelMappings: [{ ExternalChannelId: ' exact-id ' }, { ExternalChannelId: 'leave-me' }]
    })] };
    ui.mergeExternalXmltv(latest);
    assert.deepEqual(latest.ExternalXmltvSources[0].ChannelMappings, [{ ExternalChannelId: 'leave-me' }]);
    assert.equal(ui.setExternalXmltvMapping('', PROVIDER_A, 1), false);
    assert.equal(ui.setExternalXmltvMapping('id', 'unknown-provider', 1), false);
    assert.equal(ui.setExternalXmltvMapping('id', PROVIDER_A, 1.5), false);
    assert.equal(ui.setExternalXmltvMapping('id', PROVIDER_A, 0), false);
    ui.providers.push({ ProviderId: PROVIDER_A });
    assert.equal(ui.setExternalXmltvMapping('id', PROVIDER_A, 1), false);
});

test('mapping review paginates candidates as well as channels and search resets the page', (t) => {
    const { ui, get } = page(t, {
        ExternalXmltvSources: [source('source-a', {
            ChannelMappings: [{ ExternalChannelId: 'manual-entry', IsManual: true, ProviderId: PROVIDER_A, StreamId: 42 }],
            AmbiguousMappings: [{
                ExternalChannelId: 'ambiguous-entry',
                Candidates: Array.from({ length: 3000 }, (_, i) => ({ ProviderId: PROVIDER_B, StreamId: i + 1 }))
            }],
            UnmappedChannelIds: ['unmapped-entry']
        })]
    });
    assert.equal(get('externalXmltvMappings').children.length, 25);
    assert.equal(ui.externalXmltvReviewPage('', 0).total, 3002);
    get('btnExternalXmltvNext').onclick();
    assert.equal(ui.externalXmltvState.page, 1);
    assert.equal(get('externalXmltvMappings').children.length, 25);
    get('txtExternalXmltvSearch').value = 'unmapped-entry';
    get('txtExternalXmltvSearch').oninput();
    assert.equal(ui.externalXmltvState.page, 0);
    assert.equal(get('externalXmltvMappings').children.length, 1);
    assert.equal(ui.externalXmltvReviewPage(PROVIDER_A, 0).total, 1);
    assert.equal(ui.externalXmltvReviewPage('Manual', 0).total, 1);
    assert.equal(ui.externalXmltvReviewPage('no results', 100).rows.length, 0);
    assert.equal(get('btnExternalXmltvNext').disabled, true);
});

test('secret URLs and raw error messages are not rendered as text and channel IDs remain inert text', (t) => {
    const payload = '<img src=x onerror=alert(1)>';
    const { get, elements } = page(t, {
        ExternalXmltvSources: [source('source-a', {
            DisplayName: SECRET_URL,
            LastFetchError: 'Request failed: ' + SECRET_URL,
            UnmappedChannelIds: [payload]
        })]
    });
    assert.equal(get('txtExternalXmltvUrl').value, SECRET_URL);
    assert.equal(get('txtExternalXmltvName').value, '[hidden URL]');
    assert.ok(get('externalXmltvMappings').children[0].children[0].textContent.includes(payload));
    function check(element) {
        assert.equal(element.textContent.includes(SECRET_URL), false);
        element.children.forEach(check);
    }
    elements.forEach(check);
    const html = fs.readFileSync(path.join(__dirname, '../../Jellyfin.Xtream.Library/Configuration/Web/config.html'), 'utf8');
    assert.match(html, /type="password" id="txtExternalXmltvUrl" autocomplete="new-password"/);
});

test('missing or duplicate identities are preserved read-only and concurrent deletion is not undone', (t) => {
    const existing = [source(''), source('duplicate'), source('duplicate')];
    const { ui, get } = page(t, { ExternalXmltvSources: existing });
    assert.equal(ui.externalXmltvSource(), null);
    assert.equal(get('externalXmltvEditor').hidden, true);
    const latest = { ExternalXmltvSources: clone(existing) };
    ui.mergeExternalXmltv(latest);
    assert.deepEqual(latest.ExternalXmltvSources, existing);
    ui.loadExternalXmltv({ ExternalXmltvSources: [source()] });
    ui.editExternalXmltvField('DisplayName', 'draft');
    assert.throws(() => ui.mergeExternalXmltv({ ExternalXmltvSources: [] }), /changed on the server/);
});
