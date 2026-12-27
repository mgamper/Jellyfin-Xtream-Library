// Copyright (C) 2024  Roland Breitschaft
// SPDX-License-Identifier: GPL-3.0-or-later

'use strict';

const test = require('node:test');
const assert = require('node:assert/strict');
const { loadConfig, element, withDocument } = require('./helpers/config-harness');

const provider = (id, extra = {}) => ({
    ProviderId: id, Name: id, IsEnabled: true, BaseUrl: 'http://example.invalid', Username: 'user', ...extra,
});
const response = (value) => ({ ok: true, json: () => Promise.resolve(value) });

function install() {
    const config = loadConfig();
    const elements = {
        selLiveDiscoveryProvider: element(),
        liveDiscoveryWarning: element(),
        liveCategoryList: element(),
        liveCategoryLoadStatus: element(),
        liveSingleFolderSection: element(),
    };
    const restore = withDocument(elements);
    global.ApiClient = { getUrl: (url) => url, accessToken: () => 'offline-token' };
    const renders = [];
    config.renderCategoryList = (type, categories, selected) => {
        renders.push({ type, categories, selected: selected.slice() });
    };
    return { config, elements, renders, restore };
}

test.afterEach(() => {
    delete global.ApiClient;
    delete global.fetch;
    delete global.confirm;
});

test('selector excludes disabled, invalid and ambiguous identities without falling back after removal', () => {
    const { config, elements, restore } = install();
    try {
        config.selectedLiveCategoryIds = [10, 99];
        config.excludedLiveStreamIds = [100, 999];
        config.setLiveDiscoveryProviders([
            provider('disabled', { IsEnabled: false }),
            provider('invalid', { Username: '' }),
            provider('duplicate'), provider('duplicate', { IsEnabled: false }),
            provider('B'), provider('C'),
        ]);
        assert.deepEqual(config.liveDiscoveryProviders.map((p) => p.id), ['B', 'C']);
        assert.equal(elements.selLiveDiscoveryProvider.value, 'B');
        config.setLiveDiscoveryProviders([provider('C'), provider('B')]);
        assert.equal(config.liveDiscoveryProviderId, 'B');
        config.setLiveDiscoveryProviders([provider('C')]);
        assert.equal(config.liveDiscoveryProviderId, '');
        assert.match(elements.liveCategoryLoadStatus.textContent, /no longer available/);
        assert.deepEqual(config.getLiveCategoryIdsForSave(), [10, 99]);
        assert.deepEqual(config.excludedLiveStreamIds, [100, 999]);
    } finally {
        restore();
    }
});

test('switching isolates cached lists, preserves drafts and warns about observed numeric overlaps', async () => {
    const { config, elements, renders, restore } = install();
    const requests = [];
    global.fetch = (url) => {
        requests.push(url);
        const id = new URLSearchParams(url.split('?')[1]).get('providerId');
        if (url.includes('Categories/Live')) return Promise.resolve(response([{ CategoryId: 10, CategoryName: id }]));
        return Promise.resolve(response([{ StreamId: 100, Name: id }]));
    };
    const panel = element();
    const originalQuery = global.document.querySelector;
    global.document.querySelector = (selector) => selector.startsWith('.live-channel-list') ? panel : originalQuery(selector);
    config.renderLiveChannels = () => {};
    try {
        config.selectedLiveCategoryIds = [10, 99];
        config.excludedLiveStreamIds = [100, 999];
        config.setLiveDiscoveryProviders([provider('A'), provider('B')]);
        await config.loadLiveCategories();
        await config.fetchLiveChannelsForCategory(10);
        await config.selectLiveDiscoveryProvider('B');
        await config.fetchLiveChannelsForCategory(10);
        assert.equal(config.liveChannelsByCategory[10][0].Name, 'B');
        assert.match(elements.liveDiscoveryWarning.textContent, /Category ID overlap detected/);
        assert.match(elements.liveDiscoveryWarning.textContent, /Stream ID overlap detected/);
        config.setLiveCategorySelected(10, false);
        await config.selectLiveDiscoveryProvider('A');
        assert.equal(config.liveChannelsByCategory[10][0].Name, 'A');
        assert.deepEqual(renders.at(-1).selected, [99]);
        assert.deepEqual(config.excludedLiveStreamIds, [100, 999]);
        assert.equal(requests.length, 4, 'returning to cached provider must not fetch again');
        assert.ok(requests.every((url) => url.includes('providerId=')));
    } finally {
        restore();
    }
});

test('stale category success and failure cannot overwrite the current provider', async () => {
    const { config, elements, renders, restore } = install();
    const pending = [];
    global.fetch = (url) => new Promise((resolve, reject) => pending.push({ url, resolve, reject }));
    try {
        config.setLiveDiscoveryProviders([provider('A'), provider('B')]);
        const old = config.loadLiveCategories();
        const current = config.selectLiveDiscoveryProvider('B');
        pending[1].resolve(response([{ CategoryId: 2, CategoryName: 'B' }]));
        await current;
        pending[0].resolve(response([{ CategoryId: 1, CategoryName: 'A' }]));
        await old;
        assert.equal(renders.length, 1);
        assert.equal(renders[0].categories[0].CategoryName, 'B');
        assert.equal(elements.liveCategoryLoadStatus.textContent, 'Loaded 1 categories');

        const staleFailure = config.selectLiveDiscoveryProvider('A');
        await config.selectLiveDiscoveryProvider('B');
        pending[2].reject(new Error('offline failure'));
        await staleFailure;
        assert.equal(elements.liveCategoryLoadStatus.textContent, 'Loaded 1 categories');
    } finally {
        restore();
    }
});

test('stale channel responses and current request failures do not alter another provider', async () => {
    const { config, elements, restore } = install();
    const pending = [];
    global.fetch = (url) => new Promise((resolve, reject) => pending.push({ url, resolve, reject }));
    const panel = element();
    const originalQuery = global.document.querySelector;
    global.document.querySelector = (selector) => selector.startsWith('.live-channel-list') ? panel : originalQuery(selector);
    const rendered = [];
    config.renderLiveChannels = (id) => rendered.push(id);
    try {
        config.setLiveDiscoveryProviders([provider('A'), provider('B')]);
        const aCategories = config.loadLiveCategories();
        pending[0].resolve(response([{ CategoryId: 10, CategoryName: 'A' }]));
        await aCategories;
        const oldChannels = config.fetchLiveChannelsForCategory(10);
        const bCategories = config.selectLiveDiscoveryProvider('B');
        pending[2].resolve(response([{ CategoryId: 10, CategoryName: 'B' }]));
        await bCategories;
        pending[1].resolve(response([{ StreamId: 1, Name: 'A' }]));
        await oldChannels;
        assert.deepEqual(rendered, []);
        assert.equal(config.liveChannelsByCategory[10], undefined);

        const failing = config.loadLiveCategories();
        pending[3].resolve({ ok: false, status: 500 });
        await failing;
        assert.match(elements.liveCategoryLoadStatus.textContent, /Failed to load/);
        assert.deepEqual(config.getLiveCategoryIdsForSave(), []);
    } finally {
        restore();
    }
});

test('a failed channel request offers retry without changing global selections', async () => {
    const { config, restore } = install();
    const panel = element();
    const originalQuery = global.document.querySelector;
    global.document.querySelector = (selector) => selector.startsWith('.live-channel-list') ? panel : originalQuery(selector);
    global.fetch = () => Promise.resolve({ ok: false, status: 500 });
    try {
        config.setLiveDiscoveryProviders([provider('A')]);
        config.liveDiscoveryData.A = { categories: [], channels: {}, requests: Object.create(null) };
        config.liveChannelsByCategory = config.liveDiscoveryData.A.channels;
        config.selectedLiveCategoryIds = [10, 99];
        config.excludedLiveStreamIds = [100, 999];
        await config.fetchLiveChannelsForCategory(10);
        assert.match(panel.innerHTML, /Failed to load channels/);
        assert.match(panel.innerHTML, /Retry/);
        assert.deepEqual(config.getLiveCategoryIdsForSave(), [10, 99]);
        assert.deepEqual(config.excludedLiveStreamIds, [100, 999]);
    } finally {
        restore();
    }
});

test('bulk category actions affect visible rows only and preserve all stream exclusions', () => {
    const config = loadConfig();
    const checkbox = (id, visible, checked) => element({
        checked,
        closest: () => element({ style: { display: visible ? '' : 'none' } }),
        getAttribute: () => String(id),
    });
    const visible = checkbox(1, true, true);
    const hidden = checkbox(2, false, true);
    const selector = 'input[data-category-type="live"]';
    const restore = withDocument({}, { [selector]: [visible, hidden] });
    config.redrawExpandedLiveChannelPanels = () => {};
    config.selectedLiveCategoryIds = [1, 2, 99];
    config.excludedLiveStreamIds = [100, 999];
    try {
        config.deselectAllCategories('live');
        assert.deepEqual(config.getLiveCategoryIdsForSave(), [2, 99]);
        assert.equal(hidden.checked, true);
        config.selectAllCategories('live');
        assert.deepEqual(config.getLiveCategoryIdsForSave(), [2, 99, 1]);
        assert.deepEqual(config.excludedLiveStreamIds, [100, 999]);
    } finally {
        restore();
    }
});

test('category checkbox and shift-range handlers update the draft without touching hidden rows', () => {
    const config = loadConfig();
    const boxes = [1, 2, 3].map((id, index) => {
        const listeners = {};
        return element({
            checked: true,
            listeners,
            closest: () => element({ style: { display: id === 2 ? 'none' : '' } }),
            getAttribute: (name) => String(name === 'data-index' ? index : id),
            addEventListener: (name, callback) => { listeners[name] = callback; },
        });
    });
    const container = element({
        querySelectorAll: (selector) => selector === 'input[data-category-type="live"]' ? boxes : [],
    });
    const restore = withDocument({ liveCategoryList: container }, {
        'input[data-category-type="live"]': boxes,
    });
    config.selectedLiveCategoryIds = [1, 2, 3, 99];
    try {
        config.renderCategoryList('live', [1, 2, 3].map((id) => ({ CategoryId: id, CategoryName: String(id) })),
            config.selectedLiveCategoryIds);
        boxes[0].listeners.click({ shiftKey: false });
        boxes[2].checked = false;
        boxes[2].listeners.click({ shiftKey: true });
        boxes[2].listeners.change();
        assert.deepEqual(config.getLiveCategoryIdsForSave(), [2, 99]);
        assert.equal(boxes[1].checked, true);
    } finally {
        restore();
    }
});

test('global exclusion reset requires confirmation', () => {
    const config = loadConfig();
    const restore = withDocument({});
    config.excludedLiveStreamIds = [100, 999];
    config.redrawExpandedLiveChannelPanels = () => {};
    try {
        global.confirm = () => false;
        config.clearChannelExclusions();
        assert.deepEqual(config.excludedLiveStreamIds, [100, 999]);
        global.confirm = () => true;
        config.clearChannelExclusions();
        assert.deepEqual(config.excludedLiveStreamIds, []);
    } finally {
        restore();
    }
});
