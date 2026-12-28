import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const source = fs.readFileSync(new URL('../../src/CrmCommunity.Web/wwwroot/js/resourcelab-audio.js', import.meta.url), 'utf8');
const viewSource = fs.readFileSync(new URL('../../src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml', import.meta.url), 'utf8');
const busyHelperSource = viewSource.match(/async function withButtonBusy\(btn, busyLabel, fn\) \{[\s\S]*?\n    \}\r?\n\r?\n    async function refreshMediaTabsFromServer/)[0]
    .replace(/\r?\n\r?\n    async function refreshMediaTabsFromServer$/, '');

class FakeElement {
    constructor(id = '') {
        this.id = id;
        this.listeners = new Map();
        this.dataset = { maxDurationSeconds: '300', maxInputBytes: String(25 * 1024 * 1024) };
        this.files = [];
        this.disabled = false;
        this.readyState = 3;
        this.duration = 2;
        this.paused = true;
        this.children = [];
        this.childNodes = [];
        this.firstChild = { textContent: '' };
        this.isConnected = true;
        this.className = '';
        this.classList = { add() {}, remove() {} };
    }
    addEventListener(type, fn, options = {}) {
        const entries = this.listeners.get(type) ?? [];
        entries.push({ fn, signal: options.signal });
        this.listeners.set(type, entries);
    }
    removeEventListener(type, fn) {
        this.listeners.set(type, (this.listeners.get(type) ?? []).filter(x => x.fn !== fn));
    }
    dispatch(type, event = {}) {
        for (const entry of [...(this.listeners.get(type) ?? [])]) {
            if (!entry.signal?.aborted) entry.fn({ target: this, ...event });
        }
    }
    click() { this.dispatch('click'); }
    pause() { this.paused = true; }
    load() { queueMicrotask(() => this.dispatch('canplay')); }
    removeAttribute() {}
    replaceChildren(...nodes) { this.children = nodes; this.childNodes = nodes; }
    cloneNode() { return new FakeElement(`${this.id}-clone`); }
    focus() {}
    setAttribute() {}
}

class FakeFormData {
    constructor() { this.entries = []; }
    append(name, value, filename) { this.entries.push([name, value, filename]); }
}

function createHarness(fetchImpl) {
    const ids = ['audio-pane', 'audioFileInput', 'audioPreview', 'audioPlayer', 'audioWaveform', 'audioMetadata',
        'audioDiscard', 'audioSend', 'audioStart', 'audioStop', 'audioCancel', 'audioElapsed',
        'audioRecordingHelp', 'audioLimits', 'audioStatusAlert', 'audio-tab', 'audioOwnerScope', 'audioContextId',
        'audioInputMode', 'audioRecordingControls', 'audioInputHelp', 'audioVideoPlayer'];
    const elements = new Map(ids.map(id => [id, new FakeElement(id)]));
    elements.get('audio-pane').dataset = { maxDurationSeconds: '300', maxInputBytes: String(25 * 1024 * 1024) };
    elements.get('audioOwnerScope').value = 'LAB00001';
    elements.get('audioContextId').value = 'audio-r1';
    elements.get('audioInputMode').value = 'Audio';
    const windowListeners = new Map();
    const queried = [];
    const document = {
        getElementById: id => elements.get(id) ?? null,
        querySelectorAll: selector => selector === '[data-saved-audio-player]'
            ? queried.filter(x => x.kind === 'player')
            : selector === '.audio-saved-waveform' ? queried.filter(x => x.kind === 'wave') : [],
        createElement: () => new FakeElement(),
        createTextNode: text => ({ textContent: text }),
        addEventListener() {},
        queried
    };
    const window = {
        isSecureContext: false,
        addEventListener: (type, fn) => windowListeners.set(type, fn)
    };
    let waveCreates = 0;
    const waves = [];
    const WaveSurfer = {
        create: () => {
            waveCreates++;
            const wave = { destroyed: false, destroy() { this.destroyed = true; } , on() {} };
            waves.push(wave);
            return wave;
        }
    };
    window.WaveSurfer = WaveSurfer;
    const context = {
        document, window, console, AbortController, Blob, FormData: FakeFormData,
        URL: { createObjectURL: () => 'blob:test', revokeObjectURL() {} },
        HTMLMediaElement: { HAVE_FUTURE_DATA: 3 },
        navigator: {}, performance: { now: () => 1 },
        setTimeout, clearTimeout, setInterval, clearInterval,
        fetch: fetchImpl,
        setStatusAlert: () => {},
        getLifecycleAntiForgeryToken: () => 'token',
        formatBytes: size => `${size} bytes`,
        syncAllTabs: async () => true,
        WaveSurfer
    };
    vm.runInNewContext(busyHelperSource, context);
    vm.runInNewContext(source, context);
    return { elements, windowListeners, window, document, waves, get waveCreates() { return waveCreates; } };
}

test('video extraction mode keeps the original File and submits the explicit mode once', async () => {
    let requestOptions;
    let fetchCalls = 0;
    const { elements } = createHarness(async (_url, options) => {
        fetchCalls++;
        requestOptions = options;
        return { ok: true, status: 200, text: async () => '{"outcome":"PublishedNew"}' };
    });
    const mode = elements.get('audioInputMode');
    mode.value = 'VideoExtraction';
    mode.dispatch('change');
    assert.match(elements.get('audioLimits').textContent, /100 MiB/);
    assert.equal(elements.get('audioRecordingControls').hidden, true);
    assert.equal(elements.get('audioStart').disabled, true);
    assert.match(elements.get('audioFileInput').accept, /\.mp4/);

    let arrayBufferCalls = 0;
    const originalFile = {
        size: 1234,
        name: 'original.mov',
        type: 'video/quicktime',
        arrayBuffer: async () => { arrayBufferCalls++; throw new Error('must not read/copy video in browser'); }
    };
    const input = elements.get('audioFileInput');
    input.files = [originalFile];
    input.dispatch('change');
    const video = elements.get('audioVideoPlayer');
    video.duration = 4;
    video.dispatch('loadedmetadata');
    const send = elements.get('audioSend');
    assert.equal(send.disabled, false);
    assert.equal(video.hidden, false);
    send.click();
    await new Promise(resolve => setImmediate(resolve));

    assert.equal(fetchCalls, 1);
    assert.equal(arrayBufferCalls, 0);
    assert.equal(requestOptions.body.entries.find(([key]) => key === 'file')[1], originalFile);
    assert.deepEqual(requestOptions.body.entries.find(([key]) => key === 'inputMode').slice(0, 2), ['inputMode', 'VideoExtraction']);
    assert.equal(input.disabled, false);
    assert.equal(elements.get('audioInputMode').disabled, false);
});

test('active delayed upload locks draft actions and a failed response preserves its draft', async () => {
    let finishFetch;
    let requestOptions;
    let fetchCalls = 0;
    const { elements } = createHarness((_url, options) => {
        fetchCalls++;
        requestOptions = options;
        return new Promise(resolve => { finishFetch = resolve; });
    });
    const input = elements.get('audioFileInput');
    input.files = [{ size: 5, name: 'test.wav', type: 'audio/wav' }];
    input.dispatch('change');
    await new Promise(resolve => setImmediate(resolve));

    const send = elements.get('audioSend');
    assert.equal(send.disabled, false);
    send.click();
    await new Promise(resolve => setImmediate(resolve));

    assert.equal(input.disabled, true);
    assert.equal(send.disabled, true);
    assert.equal(requestOptions.headers.RequestVerificationToken, 'token');
    assert.ok(requestOptions.signal);
    send.click();
    elements.get('audioDiscard').click();
    input.disabled = false;
    input.files = [{ size: 4, name: 'replacement.wav', type: 'audio/wav' }];
    input.dispatch('change');
    assert.match(elements.get('audioMetadata').textContent, /test\.wav/);

    finishFetch({ ok: false, status: 500, text: async () => 'sensitive server detail' });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(fetchCalls, 1);
    assert.match(elements.get('audioMetadata').textContent, /test\.wav/);
    assert.equal(send.disabled, false);
    assert.equal(input.disabled, false);
});

test('successful upload clears only its draft and restores idle controls', async () => {
    let fetchCalls = 0;
    const { elements } = createHarness(async () => {
        fetchCalls++;
        return { ok: true, status: 200, text: async () => '{"outcome":"PublishedNew"}' };
    });
    const input = elements.get('audioFileInput');
    const send = elements.get('audioSend');
    input.files = [{ size: 5, name: 'success.wav', type: 'audio/wav' }];
    input.dispatch('change');
    await new Promise(resolve => setImmediate(resolve));
    send.click();
    await new Promise(resolve => setImmediate(resolve));
    await new Promise(resolve => setImmediate(resolve));

    assert.equal(fetchCalls, 1);
    assert.equal(input.disabled, false);
    assert.equal(send.disabled, true);
    assert.equal(elements.get('audioMetadata').textContent, '');
});

test('saved players pause each other and preview; repeated initialization and refresh cleanup manage WaveSurfer', () => {
    const { elements, window, document, waves } = createHarness(async () => ({ ok: true, status: 200, text: async () => '{}' }));
    const preview = elements.get('audioPlayer');
    const saved = new FakeElement('saved');
    saved.kind = 'player';
    const container = new FakeElement('wave');
    container.kind = 'wave';
    container.parentElement = { querySelector: () => saved };
    container.dataset = { peaks: '[0.1,0.5,0.2]', duration: '2' };
    document.queried.push(saved, container);
    window.resourceLabInitSavedAudio();
    window.resourceLabInitSavedAudio();
    assert.equal(waves.length, 1);
    preview.paused = false;
    saved.dispatch('play');
    assert.equal(preview.paused, true);
    const other = new FakeElement('other');
    other.kind = 'player';
    other.paused = false;
    document.queried.push(other);
    window.resourceLabInitSavedAudio();
    other.dispatch('play');
    assert.equal(saved.paused, true);
    const root = { contains: element => element === saved || element === container || element === other };
    window.resourceLabDestroySavedAudio(root);
    assert.equal(waves[0].destroyed, true);
    assert.equal(saved.paused, true);
    preview.dispatch('play');
    assert.equal(typeof elements.get('audio-tab'), 'object');
});

test('leaving Audio aborts the browser request without discarding the local draft', async () => {
    let failFetch;
    let requestOptions;
    const { elements } = createHarness((_url, options) => {
        requestOptions = options;
        return new Promise((_resolve, reject) => { failFetch = reject; });
    });
    const input = elements.get('audioFileInput');
    input.files = [{ size: 6, name: 'keep.wav', type: 'audio/wav' }];
    input.dispatch('change');
    await new Promise(resolve => setImmediate(resolve));
    elements.get('audioSend').click();
    await new Promise(resolve => setImmediate(resolve));

    elements.get('audio-tab').dispatch('hide.bs.tab');
    assert.equal(requestOptions.signal.aborted, true);
    const error = new Error('aborted');
    error.name = 'AbortError';
    failFetch(error);
    await new Promise(resolve => setImmediate(resolve));
    assert.match(elements.get('audioMetadata').textContent, /keep\.wav/);
    assert.equal(elements.get('audioFileInput').disabled, false);
    assert.equal(elements.get('audioSend').disabled, false);
});
