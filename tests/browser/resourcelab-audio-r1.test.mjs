import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const source = fs.readFileSync(new URL('../../src/CrmCommunity.Web/wwwroot/js/resourcelab-audio.js', import.meta.url), 'utf8');
const viewSource = fs.readFileSync(new URL('../../src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml', import.meta.url), 'utf8');
const busyHelperSource = viewSource.match(/async function withButtonBusy\(btn, busyLabel, fn\) \{[\s\S]*?\n    \}\r?\n\r?\n    async function refreshMediaTabsFromServer/)[0]
    .replace(/\r?\n\r?\n    async function refreshMediaTabsFromServer$/, '');

export class FakeElement {
    constructor(id = '') {
        this.id = id;
        this.listeners = new Map();
        this.dataset = { maxDurationSeconds: '300', maxInputBytes: String(25 * 1024 * 1024) };
        this.files = [];
        this.disabled = false;
        this.readyState = 3;
        this.duration = 2;
        this.videoWidth = 0;
        this.videoHeight = 0;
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
    load() { queueMicrotask(() => { this.dispatch('loadedmetadata'); this.dispatch('canplay'); }); }
    removeAttribute() {}
    replaceChildren(...nodes) { this.children = nodes; this.childNodes = nodes; }
    cloneNode() { return new FakeElement(`${this.id}-clone`); }
    focus() {}
    setAttribute() {}
    closest() { return this.card; }
}

class FakeFormData {
    constructor() { this.entries = []; }
    append(name, value, filename) { this.entries.push([name, value, filename]); }
}

export function createHarness(fetchImpl, { microphone = false } = {}) {
    const ids = ['media-pane', 'audioFileInput', 'audioPreview', 'audioPlayer', 'audioWaveform', 'audioMetadata',
        'audioDiscard', 'audioSend', 'audioStart', 'audioStop', 'audioCancel', 'audioElapsed',
        'audioRecordingHelp', 'audioLimits', 'audioStatusAlert', 'media-tab', 'audioOwnerScope', 'audioContextId',
        'mediaOutput', 'mediaIntent', 'mediaOutputWrap', 'mediaIntentWrap', 'mediaAudioOutput',
        'mediaCancelUpload', 'mediaFilter', 'mediaRefresh', 'hlsVideoElement', 'videoUploadResult',
        'videoPollResumeWrap', 'videoResumePollBtn', 'audioRecordingControls', 'audioInputHelp', 'audioVideoPlayer'];
    const elements = new Map(ids.map(id => [id, new FakeElement(id)]));
    elements.get('media-pane').dataset = {
        maxDurationSeconds: '300',
        maxInputBytes: String(25 * 1024 * 1024),
        maxVideoInputBytes: String(100 * 1024 * 1024),
        maxVideoDurationSeconds: '300',
        maxVideoHlsDurationSeconds: '600'
    };
    elements.get('audioOwnerScope').value = 'LAB00001';
    elements.get('audioContextId').value = 'audio-r1';
    elements.get('mediaFilter').value = 'All';
    const windowListeners = new Map();
    const queried = [];
    const document = {
        getElementById: id => elements.get(id) ?? null,
        querySelectorAll: selector => selector === '[data-saved-audio-player]'
            ? queried.filter(x => x.kind === 'player')
            : selector === '.audio-saved-waveform' ? queried.filter(x => x.kind === 'wave')
            : selector === '[data-media-kind]' ? queried.filter(x => x.kind === 'card')
            : selector === '#media-pane audio, #media-pane video'
                ? [elements.get('audioPlayer'), elements.get('hlsVideoElement'), ...queried.filter(x => x.kind === 'player')] : [],
        createElement: () => new FakeElement(),
        createTextNode: text => ({ textContent: text }),
        addEventListener() {},
        queried
    };
    class Recorder extends FakeElement {
        static isTypeSupported() { return true; }
        constructor() { super(); this.state = 'inactive'; this.mimeType = 'audio/webm;codecs=opus'; }
        start() { this.state = 'recording'; }
        stop() {
            this.state = 'inactive';
            queueMicrotask(() => {
                this.dispatch('dataavailable', { data: new Blob(['recording'], { type: this.mimeType }) });
                this.dispatch('stop');
            });
        }
    }
    const track = new FakeElement();
    track.readyState = 'live';
    track.stop = () => { track.stopped = true; };
    const window = {
        isSecureContext: microphone,
        MediaRecorder: Recorder,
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
        document, window, console, AbortController, DOMException, Blob, FormData: FakeFormData, MediaRecorder: Recorder,
        URL: { createObjectURL: () => 'blob:test', revokeObjectURL() {} },
        HTMLMediaElement: { HAVE_FUTURE_DATA: 3 },
        navigator: microphone ? { mediaDevices: { getUserMedia: async () => ({ getTracks: () => [track], getAudioTracks: () => [track] }) } } : {},
        performance: { now: () => 1 },
        setTimeout, clearTimeout, setInterval, clearInterval,
        fetch: fetchImpl,
        setStatusAlert: (_id, _level, message) => { elements.get('audioStatusAlert').textContent = message; },
        getLifecycleAntiForgeryToken: () => 'token',
        formatBytes: size => `${size} bytes`,
        syncAllTabs: async () => true,
        extractErrorMessage: () => 'Request failed',
        WaveSurfer
    };
    vm.runInNewContext(busyHelperSource, context);
    vm.runInNewContext(source, context);
    return { elements, windowListeners, window, document, waves, track, context, get waveCreates() { return waveCreates; } };
}

test('video extraction mode keeps the original File and submits the explicit mode once', async () => {
    let requestOptions;
    let fetchCalls = 0;
    const { elements } = createHarness(async (_url, options) => {
        fetchCalls++;
        requestOptions = options;
        return { ok: true, status: 200, text: async () => '{"outcome":"PublishedNew"}' };
    });
    const video = elements.get('audioVideoPlayer');
    video.videoWidth = 640;
    video.videoHeight = 360;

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
    video.duration = 4;
    video.dispatch('loadedmetadata');
    const mode = elements.get('mediaOutput');
    mode.value = 'VideoExtraction';
    mode.dispatch('change');
    const send = elements.get('audioSend');
    assert.equal(send.disabled, false);
    assert.equal(video.hidden, true);
    assert.equal(elements.get('audioPlayer').hidden, true);
    send.click();
    await new Promise(resolve => setImmediate(resolve));

    assert.equal(fetchCalls, 1);
    assert.equal(arrayBufferCalls, 0);
    assert.equal(requestOptions.body.entries.find(([key]) => key === 'file')[1], originalFile);
    assert.deepEqual(requestOptions.body.entries.find(([key]) => key === 'inputMode').slice(0, 2), ['inputMode', 'VideoExtraction']);
    assert.equal(input.disabled, false);
    assert.equal(elements.get('mediaOutput').disabled, false);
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
    assert.equal(typeof elements.get('media-tab'), 'object');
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

    elements.get('media-tab').dispatch('hide.bs.tab');
    assert.equal(requestOptions.signal.aborted, true);
    const error = new Error('aborted');
    error.name = 'AbortError';
    failFetch(error);
    await new Promise(resolve => setImmediate(resolve));
    assert.match(elements.get('audioMetadata').textContent, /keep\.wav/);
    assert.equal(elements.get('audioFileInput').disabled, false);
    assert.equal(elements.get('audioSend').disabled, false);
});

const tick = () => new Promise(resolve => setImmediate(resolve));
const published = () => ({ ok: true, status: 200, text: async () => '{"outcome":"PublishedNew"}' });

test('microphone recording uses the real capture/stop handlers and exactly one Audio POST', async () => {
    const requests = [];
    const { elements, track } = createHarness(async (url, options) => {
        requests.push({ url, options });
        return published();
    }, { microphone: true });
    elements.get('audioStart').click();
    await tick();
    assert.equal(elements.get('audioFileInput').disabled, true);
    elements.get('audioStop').click();
    await tick();
    assert.equal(track.stopped, true);
    assert.equal(elements.get('mediaOutputWrap').hidden, true);
    assert.equal(elements.get('audioSend').disabled, false);
    elements.get('audioSend').click();
    elements.get('audioSend').click();
    await tick();
    assert.equal(requests.length, 1);
    assert.equal(requests[0].url, '/resourcelab/audios/upload');
    assert.equal(requests[0].options.body.entries.find(x => x[0] === 'inputMode')[1], 'Audio');
    assert.equal(requests[0].options.body.entries.find(x => x[0] === 'file')[2], 'Microphone recording.webm');
});

for (const extension of ['webm', 'mp4']) {
    for (const video of [false, true]) {
        test(`${extension} ${video ? 'video' : 'audio-only'} is classified by metadata, not extension/MIME`, async () => {
            const requests = [];
            const { elements } = createHarness(async (url, options) => {
                requests.push({ url, options });
                return { ...published(), text: async () => '{"outcome":"ReusedReady"}' };
            });
            const probe = elements.get('audioVideoPlayer');
            probe.videoWidth = video ? 640 : 0;
            probe.videoHeight = video ? 360 : 0;
            const file = { name: `input.${extension}`, type: video ? 'audio/mp4' : 'video/webm', size: 1234 };
            elements.get('audioFileInput').files = [file];
            elements.get('audioFileInput').dispatch('change');
            await tick();
            assert.equal(requests.length, 0, 'selection must not upload');
            assert.equal(elements.get('mediaOutputWrap').hidden, !video);
            assert.equal(elements.get('mediaIntentWrap').hidden, true);
            assert.equal(elements.get('audioPlayer').hidden, video);
            assert.equal(elements.get('audioVideoPlayer').hidden, true);
            elements.get('audioOwnerScope').value = 'LAB00002';
            elements.get('audioContextId').value = ' shared-context ';
            elements.get('audioSend').click();
            elements.get('audioSend').click();
            await tick();
            assert.equal(requests.length, 1);
            assert.equal(requests[0].url, video ? '/resourcelab/videos/upload' : '/resourcelab/audios/upload');
            const fields = Object.fromEntries(requests[0].options.body.entries);
            assert.equal(fields.inputMode, video ? undefined : 'Audio');
            assert.equal(fields.ownerScope, 'LAB00002');
            assert.equal(fields.contextId, 'shared-context');
            assert.equal(fields.file, file);
            assert.equal(requests[0].options.headers.RequestVerificationToken, 'token');
        });
    }
}

for (const mode of ['Audio', 'Video', 'VideoExtraction']) {
    test(`inconclusive browser classification requires explicit ${mode} intent and only one endpoint`, async () => {
        const requests = [];
        const { elements } = createHarness(async (url, options) => {
            requests.push({ url, options });
            return published();
        });
        elements.get('audioVideoPlayer').duration = NaN;
        elements.get('audioFileInput').files = [{ name: 'unknown.webm', type: '', size: 123 }];
        elements.get('audioFileInput').dispatch('change');
        await tick();
        assert.equal(elements.get('mediaIntentWrap').hidden, false);
        assert.equal(elements.get('audioSend').disabled, true);
        elements.get('audioSend').click();
        assert.equal(requests.length, 0);
        elements.get('mediaIntent').value = mode;
        elements.get('mediaIntent').dispatch('change');
        await tick();
        assert.equal(elements.get('audioSend').disabled, false);
        elements.get('audioSend').click();
        await tick();
        assert.equal(requests.length, 1);
        assert.equal(requests[0].url, mode === 'Video' ? '/resourcelab/videos/upload' : '/resourcelab/audios/upload');
        assert.equal(Object.fromEntries(requests[0].options.body.entries).inputMode, mode === 'Video' ? undefined : mode);
    });
}

test('video extraction above 25 MiB uses original File; scope/output/input remain locked through cancellation', async () => {
    const requests = [];
    const { elements } = createHarness((url, options) => {
        requests.push({ url, options });
        return new Promise((_resolve, reject) => options.signal.addEventListener('abort',
            () => reject(new DOMException('Canceled', 'AbortError')), { once: true }));
    });
    const probe = elements.get('audioVideoPlayer');
    probe.videoWidth = 640;
    probe.videoHeight = 360;
    const original = { name: 'large.mp4', type: 'video/mp4', size: 30 * 1024 * 1024 };
    elements.get('audioFileInput').files = [original];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('mediaOutput').value = 'VideoExtraction';
    elements.get('mediaOutput').dispatch('change');
    elements.get('audioSend').click();
    assert.equal(elements.get('audioOwnerScope').disabled, true);
    assert.equal(elements.get('audioContextId').disabled, true);
    assert.equal(elements.get('mediaOutput').disabled, true);
    elements.get('mediaOutput').value = 'Video';
    elements.get('mediaOutput').dispatch('change');
    elements.get('audioStart').click();
    elements.get('audioDiscard').click();
    elements.get('audioSend').click();
    assert.equal(requests.length, 1);
    assert.equal(Object.fromEntries(requests[0].options.body.entries).inputMode, 'VideoExtraction');
    elements.get('mediaCancelUpload').click();
    await tick();
    assert.match(elements.get('audioMetadata').textContent, /large.mp4/);
    assert.equal(elements.get('audioSend').disabled, false);
    assert.equal(elements.get('audioOwnerScope').disabled, false);
    assert.equal(elements.get('audioContextId').disabled, false);
});

test('Video queued job polls existing endpoint, retains draft on failure and explicit retry submits once', async () => {
    const requests = [];
    let jobStatus = 'Failed';
    const { elements } = createHarness(async (url, options) => {
        requests.push({ url, options });
        return url.includes('/jobs/')
            ? { ok: true, json: async () => ({ status: jobStatus }) }
            : { ...published(), text: async () => '{"outcome":"QueuedNew","jobId":"job-1"}' };
    });
    elements.get('audioVideoPlayer').videoWidth = 640;
    elements.get('audioVideoPlayer').videoHeight = 360;
    elements.get('audioFileInput').files = [{ name: 'hls.mp4', type: 'video/mp4', size: 100 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    assert.deepEqual(requests.map(x => x.url), ['/resourcelab/videos/upload', '/resourcelab/videos/jobs/job-1']);
    assert.match(elements.get('audioMetadata').textContent, /hls.mp4/);
    assert.equal(elements.get('audioSend').disabled, false);
    jobStatus = 'Succeeded';
    elements.get('audioSend').click();
    await tick();
    assert.equal(requests.filter(x => x.options.method === 'POST').length, 2);
    assert.equal(elements.get('audioMetadata').textContent, '');
});

test('AlreadyPending polls once without automatic re-upload; explicit retry creates attachment', async () => {
    let posts = 0;
    const { elements } = createHarness(async url => {
        if (url.includes('/jobs/')) return { ok: true, json: async () => ({ status: 'Succeeded' }) };
        posts++;
        return { ...published(), text: async () => posts === 1
            ? '{"outcome":"AlreadyPending","jobId":"existing"}' : '{"outcome":"ReusedReady"}' };
    });
    elements.get('audioVideoPlayer').videoWidth = 640;
    elements.get('audioVideoPlayer').videoHeight = 360;
    elements.get('audioFileInput').files = [{ name: 'pending.mp4', type: 'video/mp4', size: 100 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    assert.equal(posts, 1);
    assert.match(elements.get('audioMetadata').textContent, /pending.mp4/);
    elements.get('audioSend').click();
    await tick();
    assert.equal(posts, 2);
    assert.equal(elements.get('audioMetadata').textContent, '');
});

test('saved filters destroy previous waves/HLS and initialize only visible audio cards', () => {
    const { elements, window, document, waves } = createHarness(async () => published());
    let destroyedHls = 0;
    window.resourceLabDestroyHls = () => { destroyedHls++; elements.get('hlsVideoElement').pause(); };
    const card = new FakeElement();
    card.kind = 'card';
    card.dataset.mediaKind = 'Audio';
    const videoCard = new FakeElement();
    videoCard.kind = 'card';
    videoCard.dataset.mediaKind = 'Video';
    const saved = new FakeElement();
    saved.card = card;
    saved.kind = 'player';
    const wave = new FakeElement();
    wave.kind = 'wave';
    wave.card = card;
    wave.dataset = { peaks: '[0.1,0.5]', duration: '2' };
    wave.parentElement = { querySelector: () => saved };
    document.queried.push(card, videoCard, saved, wave);
    window.resourceLabInitSavedAudio();
    saved.paused = false;
    elements.get('mediaFilter').value = 'Video';
    elements.get('mediaFilter').dispatch('change');
    assert.equal(card.hidden, true);
    assert.equal(videoCard.hidden, false);
    assert.equal(saved.paused, true);
    assert.equal(waves.length, 1);
    assert.equal(waves[0].destroyed, true);
    elements.get('mediaFilter').value = 'Audio';
    elements.get('mediaFilter').dispatch('change');
    assert.equal(card.hidden, false);
    assert.equal(videoCard.hidden, true);
    assert.equal(waves.length, 2);
    elements.get('hlsVideoElement').paused = false;
    saved.dispatch('play');
    assert.equal(elements.get('hlsVideoElement').paused, true);
    saved.paused = false;
    elements.get('hlsVideoElement').dispatch('play');
    assert.equal(saved.paused, true);
    assert.equal(destroyedHls, 2);
});

test('cancellation during a late response body cannot clear the canceled draft', async () => {
    let completeBody;
    const { elements } = createHarness(async () => ({
        ok: true, status: 200,
        text: () => new Promise(resolve => { completeBody = resolve; })
    }));
    elements.get('audioFileInput').files = [{ name: 'late.wav', type: 'audio/wav', size: 123 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    elements.get('mediaCancelUpload').click();
    completeBody('{"outcome":"PublishedNew"}');
    await tick();
    assert.match(elements.get('audioMetadata').textContent, /late.wav/);
    assert.equal(elements.get('audioSend').disabled, false);
});

test('poll cancellation/resume owns the original draft and cannot clear a replacement audio draft', async () => {
    let posts = 0;
    let pollingStarted;
    const started = new Promise(resolve => { pollingStarted = resolve; });
    let running = true;
    const { elements } = createHarness(async (url, options) => {
        if (options.method === 'POST') {
            posts++;
            return { ...published(), text: async () => '{"outcome":"QueuedNew","jobId":"resume-job"}' };
        }
        pollingStarted();
        return { ok: true, json: async () => ({ status: running ? 'Running' : 'Succeeded' }) };
    });
    elements.get('audioVideoPlayer').videoWidth = 640;
    elements.get('audioVideoPlayer').videoHeight = 360;
    elements.get('audioFileInput').files = [{ name: 'original.mp4', type: 'video/mp4', size: 123 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await started;
    await tick();
    elements.get('mediaCancelUpload').click();
    await tick();
    assert.equal(posts, 1);
    assert.match(elements.get('audioMetadata').textContent, /original.mp4/);
    elements.get('audioSend').click();
    assert.equal(posts, 1, 'unfinished job must not re-POST');
    elements.get('audioVideoPlayer').videoWidth = 0;
    elements.get('audioVideoPlayer').videoHeight = 0;
    elements.get('audioFileInput').files = [{ name: 'replacement.wav', type: 'audio/wav', size: 123 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    running = false;
    elements.get('videoResumePollBtn').click();
    await tick();
    assert.equal(posts, 1);
    assert.match(elements.get('audioMetadata').textContent, /replacement.wav/);
    assert.equal(elements.get('audioSend').disabled, false);
});

test('poll timeout makes 180 bounded status checks and Resume never uploads again', async () => {
    let polls = 0;
    let posts = 0;
    const { elements, context } = createHarness(async (_url, options) => {
        if (options.method === 'POST') {
            posts++;
            return { ...published(), text: async () => '{"outcome":"QueuedNew","jobId":"timeout-job"}' };
        }
        polls++;
        return { ok: true, json: async () => ({ status: 'Running' }) };
    });
    const realTimeout = context.setTimeout;
    context.setTimeout = (fn, ms) => ms === 2000 ? (queueMicrotask(fn), 0) : realTimeout(fn, ms);
    elements.get('audioVideoPlayer').videoWidth = 640;
    elements.get('audioVideoPlayer').videoHeight = 360;
    elements.get('audioFileInput').files = [{ name: 'timeout.mp4', type: 'video/mp4', size: 123 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    assert.equal(posts, 1);
    assert.equal(polls, 180);
    assert.equal(elements.get('audioFileInput').disabled, false);
    elements.get('videoResumePollBtn').click();
    await tick();
    assert.equal(posts, 1);
    assert.equal(polls, 360);
    assert.match(elements.get('audioMetadata').textContent, /timeout.mp4/);
});

test('late local preview events cannot replace active upload status', async () => {
    let finish;
    const { elements } = createHarness(() => new Promise(resolve => { finish = resolve; }));
    elements.get('audioFileInput').files = [{ name: 'preview.wav', type: 'audio/wav', size: 123 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    const uploading = elements.get('audioStatusAlert').textContent;
    elements.get('audioPlayer').dispatch('canplay');
    assert.equal(elements.get('audioStatusAlert').textContent, uploading);
    finish(published());
    await tick();
});

test('420-second video remains valid for HLS; switching to extraction blocks submission without losing draft', async () => {
    let submissions = 0;
    const { elements } = createHarness(async () => {
        submissions++;
        return published();
    });
    const probe = elements.get('audioVideoPlayer');
    probe.duration = 420;
    probe.videoWidth = 1280;
    probe.videoHeight = 720;
    const file = { name: '420-seconds.mp4', type: 'video/mp4', size: 1000 };
    elements.get('audioFileInput').files = [file];
    elements.get('audioFileInput').dispatch('change');
    await tick();

    assert.equal(elements.get('audioSend').disabled, false, '420s HLS must remain selectable');
    assert.match(elements.get('audioMetadata').textContent, /420-seconds\.mp4/);
    elements.get('mediaOutput').value = 'VideoExtraction';
    elements.get('mediaOutput').dispatch('change');
    assert.equal(elements.get('audioSend').disabled, true, '420s extraction must not be submittable');
    assert.match(elements.get('audioMetadata').textContent, /420-seconds\.mp4/, 'output switch must keep the file');
    elements.get('mediaOutput').value = 'Video';
    elements.get('mediaOutput').dispatch('change');
    assert.equal(elements.get('audioSend').disabled, false, 'switching back restores valid HLS submission');
    assert.match(elements.get('audioMetadata').textContent, /420-seconds\.mp4/);
    elements.get('audioSend').click();
    await tick();
    assert.equal(submissions, 1);
});

test('inconclusive 420-second input revalidates explicit Video versus VideoExtraction intent', async () => {
    const { elements } = createHarness(async () => published());
    elements.get('audioVideoPlayer').duration = 420;
    elements.get('audioVideoPlayer').videoWidth = undefined;
    elements.get('audioVideoPlayer').videoHeight = undefined;
    elements.get('audioFileInput').files = [{ name: 'intent.webm', type: '', size: 1000 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    assert.equal(elements.get('mediaIntentWrap').hidden, false);

    elements.get('mediaIntent').value = 'Video';
    elements.get('mediaIntent').dispatch('change');
    assert.equal(elements.get('audioSend').disabled, false);
    elements.get('mediaIntent').value = 'VideoExtraction';
    elements.get('mediaIntent').dispatch('change');
    assert.equal(elements.get('audioSend').disabled, true);
    assert.match(elements.get('audioMetadata').textContent, /intent\.webm/);
    elements.get('mediaIntent').value = 'Video';
    elements.get('mediaIntent').dispatch('change');
    assert.equal(elements.get('audioSend').disabled, false);
    assert.match(elements.get('audioMetadata').textContent, /intent\.webm/);
});

test('unresolved pending HLS job is preserved across replacement Video and Audio submissions', async () => {
    const posts = [];
    const jobRequests = [];
    let jobStatus = 'Running';
    const { elements } = createHarness(async (url, options) => {
        if (options.method === 'POST') {
            posts.push(url);
            return { ...published(), text: async () => url.includes('/videos/')
                ? '{"outcome":"QueuedNew","jobId":"owned-job"}' : '{"outcome":"PublishedNew"}' };
        }
        jobRequests.push(url);
        return { ok: true, json: async () => ({ status: jobStatus }) };
    });
    const probe = elements.get('audioVideoPlayer');
    probe.videoWidth = 640;
    probe.videoHeight = 360;
    elements.get('audioFileInput').files = [{ name: 'first.mp4', type: 'video/mp4', size: 100 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    assert.deepEqual(posts, ['/resourcelab/videos/upload']);

    // Poll once to expose the owned job, then cancel only the browser status request.
    elements.get('mediaCancelUpload').click();
    await tick();
    assert.equal(elements.get('videoResumePollBtn').disabled, false);

    probe.duration = 2;
    probe.videoWidth = 640;
    probe.videoHeight = 360;
    elements.get('audioFileInput').files = [{ name: 'second.mp4', type: 'video/mp4', size: 100 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    assert.deepEqual(posts, ['/resourcelab/videos/upload'], 'new HLS submission must be blocked while prior job unresolved');
    assert.equal(elements.get('videoResumePollBtn').disabled, false);

    probe.videoWidth = 0;
    probe.videoHeight = 0;
    elements.get('audioFileInput').files = [{ name: 'independent.wav', type: 'audio/wav', size: 100 }];
    elements.get('audioFileInput').dispatch('change');
    await tick();
    elements.get('audioSend').click();
    await tick();
    assert.deepEqual(posts, ['/resourcelab/videos/upload', '/resourcelab/audios/upload']);
    assert.equal(elements.get('videoResumePollBtn').disabled, false, 'Audio request must not overwrite or lock pending HLS job');
    jobStatus = 'Succeeded';
    elements.get('videoResumePollBtn').click();
    await tick();
    assert.equal(jobRequests.at(-1), '/resourcelab/videos/jobs/owned-job', 'Resume must still target original pending job');
    assert.deepEqual(posts, ['/resourcelab/videos/upload', '/resourcelab/audios/upload']);
});
