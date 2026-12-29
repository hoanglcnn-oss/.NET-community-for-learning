// Run in Chromium against r2-browser-server.mjs via import('/__verify.mjs').
// Real DOM, File, media metadata, FormData, busy helper, WaveSurfer and hls.js.
export async function verifyMedia() {
    const evidence = [];
    const el = id => document.getElementById(id);
    const assert = (condition, message) => { if (!condition) throw new Error(message); };
    const until = async (predicate, message) => {
        const deadline = performance.now() + 10000;
        while (!predicate()) {
            if (performance.now() > deadline) throw new Error(message);
            await new Promise(resolve => setTimeout(resolve, 25));
        }
    };
    const choose = async (path, type) => {
        const blob = await (await fetch(`/fixture/${path}`)).blob();
        const file = new File([blob], path, { type });
        const transfer = new DataTransfer();
        transfer.items.add(file);
        el('audioFileInput').files = transfer.files;
        el('audioFileInput').dispatchEvent(new Event('change', { bubbles: true }));
        await until(() => !el('audioSend').disabled, `Draft did not become ready: ${path}`);
        return file;
    };
    const status = async () => (await fetch('/__status')).json();
    const configure = query => fetch(`/__configure?${query}`, { method: 'POST' });
    const requests = async () => (await status()).requests;
    const submit = async (endpoint, mode, expectedFile) => {
        const before = (await requests()).length;
        el('audioOwnerScope').value = 'LAB00002';
        el('audioContextId').value = 'unified-browser';
        el('audioSend').click();
        el('audioSend').click();
        await until(() => !el('audioFileInput').disabled, 'Upload did not return to idle');
        const after = await requests();
        assert(after.length === before + 1, 'Duplicate or missing POST');
        const request = after.at(-1);
        assert(request.endpoint === endpoint && request.inputMode === mode, 'Wrong upload route/mode');
        assert(request.filename === expectedFile && request.ownerScope === 'LAB00002' &&
            request.contextId === 'unified-browser' && request.token === 'mock-browser-token', 'Wrong payload/token');
        assert(el('audioMetadata').textContent === '', 'Successful draft was not cleared');
        evidence.push(request);
    };

    await configure('');
    for (const [path, type] of [['tone.wav', 'audio/wav'], ['audio.webm', 'video/webm'], ['audio.mp4', 'video/mp4']]) {
        const before = (await requests()).length;
        await choose(path, type);
        assert((await requests()).length === before, 'Selection auto-uploaded');
        assert(el('mediaOutputWrap').hidden && !el('audioPlayer').hidden, 'Audio output/preview incorrect');
        await submit('/resourcelab/audios/upload', 'Audio', path);
    }
    await choose('video.mp4', 'audio/mp4');
    assert(!el('mediaOutputWrap').hidden && el('audioVideoPlayer').hidden && el('audioPlayer').hidden,
        'Video classification or source-player hiding incorrect');
    await submit('/resourcelab/videos/upload', null, 'video.mp4');
    await choose('video.mp4', 'video/mp4');
    el('mediaOutput').value = 'VideoExtraction';
    el('mediaOutput').dispatchEvent(new Event('change'));
    assert(el('audioPlayer').hidden && el('audioVideoPlayer').hidden, 'Extraction loaded a visible source player');
    await submit('/resourcelab/audios/upload', 'VideoExtraction', 'video.mp4');

    await configure('failure=1&delay=250');
    await choose('tone.wav', 'audio/wav');
    const failedBefore = (await requests()).length;
    el('audioSend').click();
    assert(el('audioOwnerScope').disabled && el('audioContextId').disabled && el('mediaOutput').disabled,
        'Shared controls not locked');
    el('audioDiscard').click();
    el('audioStart').click();
    el('audioSend').click();
    await until(() => !el('audioFileInput').disabled, 'Failure did not recover');
    assert((await requests()).length === failedBefore + 1, 'Failure caused duplicate submission');
    assert(el('audioMetadata').textContent.includes('tone.wav') && !el('audioSend').disabled,
        'Failure lost the original draft');
    await configure('delay=1000');
    el('audioSend').click();
    await until(() => !el('mediaCancelUpload').hidden, 'Cancel request not available');
    el('mediaCancelUpload').click();
    await until(() => !el('audioFileInput').disabled, 'Cancellation did not recover');
    assert(el('audioMetadata').textContent.includes('tone.wav'), 'Cancellation lost the draft');
    evidence.push({ failureAndCancellation: 'draft preserved; controls recovered' });
    await configure('');
    el('audioDiscard').click();

    const originalCreate = WaveSurfer.create;
    const trackedWaves = [];
    WaveSurfer.create = function (...args) {
        const wave = originalCreate.apply(this, args);
        const destroy = wave.destroy.bind(wave);
        const state = { destroyed: false };
        trackedWaves.push(state);
        wave.destroy = () => { state.destroyed = true; return destroy(); };
        return wave;
    };
    const setFilter = value => {
        el('mediaFilter').value = value;
        el('mediaFilter').dispatchEvent(new Event('change'));
    };
    setFilter('Audio');
    assert(document.querySelector('[data-media-kind="Video"]').hidden, 'Audio filter failed');
    assert(trackedWaves.length === 1, 'Visible waveform missing');
    const oldAudio = document.querySelector('[data-saved-audio-player]');
    await oldAudio.play();
    const refreshesBefore = (await status()).refreshes;
    el('mediaRefresh').click();
    await until(() => !oldAudio.isConnected, 'Refresh did not replace saved cards');
    assert(oldAudio.paused && trackedWaves[0].destroyed, 'Refresh left stale audio/wave alive');
    assert(el('mediaFilter').value === 'Audio' && document.querySelector('[data-media-kind="Video"]').hidden,
        'Refresh lost the filter');
    assert((await status()).refreshes > refreshesBefore, 'Refresh did not fetch server markup');
    setFilter('All');
    playHlsVideo('v1', '/fixture/hls/master.m3u8', '', 'Synthetic HLS');
    await until(() => el('hlsVideoElement').readyState >= 2, 'Existing HLS player did not load');
    const activeHls = window.activeHls;
    assert(activeHls, 'Actual hls.js instance missing');
    const audio = document.querySelector('[data-saved-audio-player]');
    await audio.play();
    assert(el('hlsVideoElement').paused, 'Audio did not pause HLS');
    await el('hlsVideoElement').play();
    assert(audio.paused, 'HLS did not pause audio');
    setFilter('Video');
    assert(window.activeHls === null && el('hlsVideoElement').paused &&
        !el('hlsVideoElement').getAttribute('src'), 'Filter left HLS active');
    assert(trackedWaves.every(state => state.destroyed), 'Filter left stale WaveSurfer');
    setFilter('Audio');
    const lifecycleOldAudio = document.querySelector('[data-saved-audio-player]');
    const lifecycleRefreshes = (await status()).refreshes;
    await lifecyclePost('/resourcelab/lifecycle/attachments/a1/soft-delete');
    assert(!lifecycleOldAudio.isConnected && lifecycleOldAudio.paused &&
        !document.querySelector('[data-saved-audio-player]'), 'Lifecycle soft-delete did not refresh/clean saved media');
    await lifecyclePost('/resourcelab/lifecycle/attachments/a1/restore');
    assert(document.querySelector('[data-saved-audio-player]') &&
        (await status()).refreshes === lifecycleRefreshes + 2 &&
        el('mediaFilter').value === 'Audio', 'Lifecycle restore did not refresh media and preserve filter');
    setFilter('Video');
    assert(trackedWaves.every(state => state.destroyed), 'Lifecycle refresh left stale WaveSurfer');
    WaveSurfer.create = originalCreate;
    evidence.push({ filtersRefreshAndPlayback: 'real WaveSurfer destroyed, real HLS loaded/paused/destroyed, filter retained',
        lifecycle: 'production lifecyclePost + syncAllTabs refresh on soft-delete and restore' });
    return evidence;
}

export async function verifyMicrophone() {
    // Replace only the permission/device boundary. MediaRecorder and all UI handlers are real.
    const original = navigator.mediaDevices.getUserMedia;
    const context = new AudioContext();
    const destination = context.createMediaStreamDestination();
    const tone = context.createOscillator();
    tone.connect(destination);
    tone.start();
    navigator.mediaDevices.getUserMedia = async () => {
        await context.resume();
        return destination.stream;
    };
    const el = id => document.getElementById(id);
    const until = async predicate => {
        const deadline = performance.now() + 10000;
        while (!predicate()) {
            if (performance.now() > deadline) throw new Error(`Microphone fixture timed out: ${el('audioStatusAlert').textContent}`);
            await new Promise(resolve => setTimeout(resolve, 25));
        }
    };
    try {
        await fetch('/__configure', { method: 'POST' });
        const before = (await (await fetch('/__status')).json()).requests.length;
        el('audioStart').click();
        await until(() => !el('audioStop').disabled);
        await new Promise(resolve => setTimeout(resolve, 500));
        el('audioStop').click();
        await until(() => !el('audioSend').disabled);
        if (!el('mediaOutputWrap').hidden || el('audioPlayer').hidden) throw new Error('Microphone output/preview incorrect');
        el('audioOwnerScope').value = 'LAB00002';
        el('audioContextId').value = 'microphone-browser';
        el('audioSend').click();
        el('audioSend').click();
        await until(() => !el('audioFileInput').disabled);
        const requests = (await (await fetch('/__status')).json()).requests;
        const request = requests.at(-1);
        if (requests.length !== before + 1 || request.endpoint !== '/resourcelab/audios/upload' ||
            request.inputMode !== 'Audio' || request.filename !== 'Microphone recording.webm' ||
            request.ownerScope !== 'LAB00002' || request.contextId !== 'microphone-browser' ||
            !destination.stream.getTracks().every(track => track.readyState === 'ended') ||
            el('audioMetadata').textContent !== '') throw new Error('Microphone submission/cleanup incorrect');
        return request;
    } finally {
        navigator.mediaDevices.getUserMedia = original;
        destination.stream.getTracks().forEach(track => track.stop());
        tone.stop();
        await context.close();
    }
}
