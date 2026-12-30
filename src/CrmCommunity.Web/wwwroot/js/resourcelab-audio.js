(() => {
    'use strict';

    const pane = document.getElementById('media-pane');
    if (!pane) return;

    const input = document.getElementById('audioFileInput');
    const outputChoice = document.getElementById('mediaOutput');
    const intentChoice = document.getElementById('mediaIntent');
    const ownerScopeControl = document.getElementById('audioOwnerScope');
    const contextControl = document.getElementById('audioContextId');
    const cancelUpload = document.getElementById('mediaCancelUpload');
    const preview = document.getElementById('audioPreview');
    const player = document.getElementById('audioPlayer');
    const videoPlayer = document.getElementById('audioVideoPlayer');
    const waveform = document.getElementById('audioWaveform');
    const metadata = document.getElementById('audioMetadata');
    const discard = document.getElementById('audioDiscard');
    const send = document.getElementById('audioSend');
    const start = document.getElementById('audioStart');
    const stop = document.getElementById('audioStop');
    const cancel = document.getElementById('audioCancel');
    const elapsed = document.getElementById('audioElapsed');
    const recordingHelp = document.getElementById('audioRecordingHelp');
    const limits = {
        seconds: Number(pane.dataset.maxDurationSeconds),
        bytes: Number(pane.dataset.maxInputBytes),
        videoSeconds: Number(pane.dataset.maxVideoDurationSeconds || 300),
        videoHlsSeconds: Number(pane.dataset.maxVideoHlsDurationSeconds || 600),
        videoBytes: Number(pane.dataset.maxVideoInputBytes || 100 * 1024 * 1024)
    };
    const loadTimeoutMs = 15000;
    const permissionWaitMs = 30000;
    const recordingType = 'audio/webm;codecs=opus';
    let draft = null;
    let capture = null;
    let uploadState = null;
    let disposed = false;
    let pendingJob = null;
    const lifecycleEvents = new AbortController();
    const savedWaves = new Map();
    const savedPlayers = new Set();
    const playerListeners = new Map();

    const unavailableReason = recordingUnavailableReason();
    if (unavailableReason) recordingHelp.textContent = unavailableReason;
    updateControls();

    function status(level, message) {
        setStatusAlert('audioStatusAlert', level, message);
    }

    function formatDuration(seconds) {
        const tenths = Math.round(seconds * 10);
        const minutes = Math.floor(tenths / 600);
        const remainder = ((tenths % 600) / 10).toFixed(1).padStart(4, '0');
        return `${minutes}:${remainder}`;
    }

    const durationLimit = formatDuration(limits.seconds);
    const sizeLimit = `${limits.bytes / (1024 * 1024)} MiB`;
    const videoDurationLimit = formatDuration(limits.videoSeconds);
    const videoHlsDurationLimit = formatDuration(limits.videoHlsSeconds);
    const videoSizeLimit = `${limits.videoBytes / (1024 * 1024)} MiB`;
    function clearDraft() {
        if (!draft) return;
        const previous = draft;
        draft = null;
        previous.events.abort();
        clearTimeout(previous.timeout);
        hideWaveform(previous);
        player.pause();
        player.removeAttribute('src');
        player.load();
        videoPlayer.pause();
        videoPlayer.removeAttribute('src');
        videoPlayer.load();
        videoPlayer.hidden = true;
        player.hidden = true;
        URL.revokeObjectURL(previous.url);
        if (previous.seekableUrl) URL.revokeObjectURL(previous.seekableUrl);
        metadata.textContent = '';
        updateControls();
    }

    function rejectDraft(message) {
        clearDraft();
        status('danger', message);
    }

    function showMetadata(candidate) {
        const duration = Number.isFinite(candidate.duration) ? formatDuration(candidate.duration) : 'Duration unavailable; server will validate';
        metadata.textContent = `${candidate.name} · ${candidate.type} · ${formatBytes(candidate.blob.size)} · ${duration}`;
    }

    //tạo local draft, object URL, thiết lập player và kiểm tra khả năng preview.
    function showDraft(blob, name, type, { explicitAudio = false, reachedLimit = false } = {}) {
        clearDraft();
        const candidate = {
            blob, name, type, url: URL.createObjectURL(blob), events: new AbortController(),
            ready: explicitAudio, mode: 'Audio', kind: 'Audio'
        };
        draft = candidate;
        player.hidden = false;
        updateControls();
        showMetadata(candidate);
        status('info', 'Checking local audio preview…');

        const options = { signal: candidate.events.signal };
        player.addEventListener('error', () => {
            if (!player.error) return;
            if (candidate.seekableUrl) {
                URL.revokeObjectURL(candidate.seekableUrl);
                candidate.seekableUrl = null;
                player.src = candidate.url;
                player.load();
                return;
            }
            if (explicitAudio) {
                player.hidden = true;
                if (!uploadState) status('warning', 'Local audio preview is unavailable. Your explicit Audio intent will be validated by the server.');
            } else rejectDraft('This audio is damaged or its format cannot be played in this browser. Choose another file.');
        }, options);
        const checkPlayback = () => {
            if (Number.isFinite(player.duration) && player.duration > limits.seconds) {
                rejectDraft(`Audio exceeds the ${durationLimit} duration limit.`);
                return;
            }
            if (player.readyState < HTMLMediaElement.HAVE_FUTURE_DATA) return;
            const duration = Number.isFinite(player.duration) ? player.duration : candidate.decodedDuration;
            if (!candidate.duration && duration > 0) {
                if (duration > limits.seconds) {
                    rejectDraft(`Audio exceeds the ${durationLimit} duration limit.`);
                    return;
                }
                clearTimeout(candidate.timeout);
                candidate.duration = duration;
                candidate.ready = true;
                updateControls();
                showMetadata(candidate);
                if (!capture && !uploadState) status('info', reachedLimit
                    ? `Recording stopped at the ${durationLimit} limit. Local draft ready to preview.`
                    : 'Local audio draft ready to preview.');
            }
            if (!candidate.analysisStarted) {
                candidate.analysisStarted = true;
                analyzeAudio(candidate, checkPlayback);
            }
            if (candidate.ready && candidate.peaks) renderWaveform(candidate);
        };
        player.addEventListener('durationchange', checkPlayback, options);
        player.addEventListener('canplay', checkPlayback, options);
        candidate.timeout = setTimeout(() => {
            if (!candidate.ready) rejectDraft('This browser could not verify playable audio and its duration. Choose another file.');
        }, loadTimeoutMs);
        player.src = candidate.url;
        player.load();
    }

    function showMediaDraft(file) {
        clearDraft();
        const candidate = {
            blob: file,
            name: file.name,
            type: file.type || 'unknown media',
            url: URL.createObjectURL(file),
            events: new AbortController(),
            ready: false,
            mode: null,
            kind: 'Checking'
        };
        draft = candidate;
        player.hidden = true;
        videoPlayer.hidden = true;
        updateControls();
        showMetadata(candidate);
        status('info', 'Checking local media streams…');
        const resolve = kind => {
            if (draft !== candidate || candidate.kind !== 'Checking') return;
            clearTimeout(candidate.timeout);
            candidate.duration = Number.isFinite(videoPlayer.duration) && videoPlayer.duration > 0
                ? videoPlayer.duration : null;
            videoPlayer.removeAttribute('src');
            videoPlayer.load();
            if (kind === 'Audio') {
                if (file.size > limits.bytes) {
                    rejectDraft(`Audio exceeds the ${sizeLimit} size limit.`);
                    return;
                }
                showDraft(file, file.name, file.type);
                return;
            }
            candidate.kind = kind;
            candidate.mode = kind === 'Video' ? 'Video' : null;
            outputChoice.value = 'Video';
            intentChoice.value = '';
            candidate.ready = kind === 'Video';
            const maxDuration = candidate.mode === 'VideoExtraction' ? limits.videoSeconds : limits.videoHlsSeconds;
            if (candidate.duration > maxDuration) {
                rejectDraft(`Video exceeds the ${candidate.mode === 'VideoExtraction' ? videoDurationLimit : videoHlsDurationLimit} duration limit.`);
                return;
            }
            updateControls();
            showMetadata(candidate);
            status('info', kind === 'Video'
                ? 'Video selected. Choose Video or Audio output, then submit. No source video player is loaded.'
                : 'Browser classification is inconclusive. Resolve input/output intent before submission; the server will validate it.');
        };
        videoPlayer.addEventListener('loadedmetadata', () => {
            if (videoPlayer.videoWidth > 0 && videoPlayer.videoHeight > 0) resolve('Video');
            else if (Number.isFinite(videoPlayer.duration) && videoPlayer.duration > 0 &&
                (videoPlayer.videoWidth === 0 || videoPlayer.audioTracks?.length > 0)) resolve('Audio');
            else resolve('Unknown');
        }, { signal: candidate.events.signal });
        videoPlayer.addEventListener('error', () => resolve('Unknown'), { signal: candidate.events.signal });
        candidate.timeout = setTimeout(() => resolve('Unknown'), loadTimeoutMs);
        videoPlayer.src = candidate.url;
        videoPlayer.load();
    }

    async function analyzeAudio(candidate, checkPlayback) {
        if (!window.OfflineAudioContext || (candidate.ready && !window.WaveSurfer)) return;
        try {
            // Decode off the playback path at a lower sample rate for preview peaks.
            const bytes = await candidate.blob.arrayBuffer();
            if (draft !== candidate) return;
            const decoder = new OfflineAudioContext(1, 1, 8000);
            const decoded = await decoder.decodeAudioData(bytes);
            if (draft !== candidate) return;
            candidate.decodedDuration = decoded.duration;
            if (!candidate.ready && decoded.duration > limits.seconds) {
                rejectDraft(`Audio exceeds the ${durationLimit} duration limit.`);
                return;
            }

            if (window.WaveSurfer) candidate.peaks = audioPeaks(decoded);
            if (!candidate.ready && decoded.duration > 0 && await prepareSeekablePreview(candidate)) return;
            if (draft === candidate) checkPlayback();
        } catch {
            // Native playback remains available whenever it can validate the draft.
        }
    }

    async function prepareSeekablePreview(candidate) {
        if (Number.isFinite(player.duration) || !/^(audio|video)\/webm\b/i.test(candidate.type) || !window.ysFixWebmDuration) return false;
        try {
            // Some recorders omit the duration needed for native seeking. Patch only the local playback copy.
            const playable = await window.ysFixWebmDuration(candidate.blob, candidate.decodedDuration * 1000, { logger: false });
            if (draft !== candidate || playable === candidate.blob) return false;
            candidate.seekableUrl = URL.createObjectURL(playable);
            player.src = candidate.seekableUrl;
            player.load();
            return true;
        } catch {
            return false;
        }
    }

    //function tự viết để tính các peak values
    //từ dữ liệu audio được decode bằng OfflineAudioContext
    //xong mới đưa vào WaveSurfer để vẽ waveform
    function audioPeaks(decoded) {
        const peaks = new Float32Array(Math.min(320, decoded.length));
        for (let channel = 0; channel < decoded.numberOfChannels; channel++) {
            const samples = decoded.getChannelData(channel);
            for (let index = 0; index < samples.length; index++) {
                const bin = Math.floor(index * peaks.length / samples.length);
                peaks[bin] = Math.max(peaks[bin], Math.abs(samples[index]));
            }
        }
        return peaks;
    }

    function renderWaveform(candidate) {
        const peaks = candidate.peaks;
        candidate.peaks = null;
        try {
            waveform.hidden = false;
            candidate.wave = WaveSurfer.create({
                container: waveform,
                media: player,
                peaks: [peaks],
                duration: candidate.duration,
                height: 64,
                barWidth: 2,
                waveColor: '#8d99a8',
                progressColor: '#0d6efd'
            });
            candidate.wave.on('error', () => {
                if (draft === candidate) hideWaveform(candidate);
            });
        } catch {
            hideWaveform(candidate);
        }
    }

    function hideWaveform(candidate) {
        candidate.wave?.destroy();
        candidate.wave = null;
        waveform.hidden = true;
    }

    function renderSavedWaveform(container) {
        if (!container || !window.WaveSurfer) return;
        if (container.closest('[data-media-kind]')?.hidden) return;

        let peaks;
        try {
            peaks = JSON.parse(container.dataset.peaks || 'null');
        } catch {
            return;
        }

        if (!Array.isArray(peaks) || peaks.length === 0 ||
            peaks.length > 2048 ||
            peaks.some(peak => !Number.isFinite(peak) || peak < 0 || peak > 1)) return;
        const media = container.parentElement?.querySelector('[data-saved-audio-player]');
        if (!media) return;
        if (savedWaves.has(container)) return;

        try {
            container.hidden = false;
            container.dataset.waveInitialized = 'true';
            const wave = WaveSurfer.create({
                container,
                media,
                peaks: [Float32Array.from(peaks)],
                duration: Number(container.dataset.duration) || undefined,
                height: 48,
                barWidth: 2,
                waveColor: '#8d99a8',
                progressColor: '#0d6efd'
            });
            savedWaves.set(container, wave);
            wave.on('error', () => {
                container.hidden = true;
                wave.destroy();
                savedWaves.delete(container);
            });
        } catch {
            container.hidden = true;
        }
    }

    function initSavedAudio() {
        if (disposed) return;
        for (const media of document.querySelectorAll('[data-saved-audio-player]')) {
            if (media.closest('[data-media-kind]')?.hidden) continue;
            if (savedPlayers.has(media)) continue;
            const listener = () => pauseOtherPlayers(media);
            media.addEventListener('play', listener);
            savedPlayers.add(media);
            playerListeners.set(media, listener);
        }
        document.querySelectorAll('.audio-saved-waveform').forEach(renderSavedWaveform);
    }

    window.resourceLabInitSavedAudio = initSavedAudio;

    function pickFile(file) {
        if (uploadState || capture) return;
        clearDraft();
        if (!file.size) {
            status('danger', 'The selected media file is empty.');
            return;
        }
        if (file.size > limits.videoBytes) {
            status('danger', `Media exceeds the ${videoSizeLimit} size limit.`);
            return;
        }
        const extension = file.name.includes('.') ? file.name.split('.').pop().toLowerCase() : '';
        const type = file.type.split(';')[0].trim().toLowerCase();
        if (!['webm', 'mp4', 'mov', 'ogg', 'opus', 'mp3', 'm4a', 'aac', 'wav'].includes(extension) &&
            !/^(audio|video)\//.test(type)) {
            status('danger', 'Choose a supported media file.');
            return;
        }
        showMediaDraft(file);
    }

    function recordingUnavailableReason() {
        if (!window.isSecureContext || !navigator.mediaDevices?.getUserMedia) {
            return 'Microphone access needs HTTPS or localhost and a compatible browser. You can still choose an audio file.';
        }
        if (!window.MediaRecorder?.isTypeSupported?.(recordingType)) {
            return 'This browser cannot record WebM/Opus. You can still choose an audio file.';
        }
        return '';
    }

    function updateControls() {
        const busy = Boolean(capture || uploadState);
        outputChoice.disabled = busy;
        if (draft?.kind === 'Video') outputChoice.value = draft.mode;
        intentChoice.disabled = busy;
        ownerScopeControl.disabled = busy;
        contextControl.disabled = busy;
        cancelUpload.hidden = !uploadState;
        document.getElementById('videoResumePollBtn').disabled = busy;
        document.getElementById('mediaOutputWrap').hidden = draft?.kind !== 'Video';
        document.getElementById('mediaIntentWrap').hidden = draft?.kind !== 'Unknown';
        document.getElementById('mediaAudioOutput').hidden = draft?.mode !== 'Audio';
        start.disabled = Boolean(capture || uploadState || unavailableReason || (draft && !draft.ready));
        stop.disabled = capture?.phase !== 'recording';
        cancel.disabled = !capture;
        input.disabled = Boolean(capture || uploadState);
        preview.hidden = Boolean(capture) || !draft;
        send.disabled = Boolean(capture || uploadState || !draft?.ready || !draft?.mode);
        if (!uploadState) send.textContent = draft?.mode === 'VideoExtraction' ? 'Extract & upload' : 'Process & upload';
        discard.disabled = Boolean(capture || uploadState || !draft);
        elapsed.hidden = !capture?.recorder;
    }

    function pauseOtherPlayers(active) {
        for (const media of document.querySelectorAll('#media-pane audio, #media-pane video')) {
            if (media !== active) media.pause();
        }
        if (active === player) {
            for (const saved of savedPlayers) saved.pause();
            return;
        }
        player.pause();
        for (const saved of savedPlayers) {
            if (saved !== active) saved.pause();
        }
    }

    function destroySavedAudio(root = document) {
        for (const [container, wave] of savedWaves) {
            if (root === document || root.contains(container)) {
                wave.destroy();
                savedWaves.delete(container);
            }
        }
        for (const media of [...savedPlayers]) {
            if (root === document || root.contains(media)) {
                const listener = playerListeners.get(media);
                if (listener) media.removeEventListener('play', listener);
                playerListeners.delete(media);
                media.pause();
                savedPlayers.delete(media);
            }
        }
    }

    window.resourceLabDestroySavedAudio = destroySavedAudio;

    const filter = document.getElementById('mediaFilter');
    function applyMediaFilter() {
        destroySavedAudio();
        window.resourceLabDestroyHls?.();
        for (const card of document.querySelectorAll('[data-media-kind]')) {
            card.hidden = filter.value !== 'All' && card.dataset.mediaKind !== filter.value;
        }
        initSavedAudio();
    }
    window.resourceLabApplyMediaFilter = applyMediaFilter;
    filter.addEventListener('change', applyMediaFilter);
    document.getElementById('mediaRefresh').addEventListener('click', async event => {
        await withButtonBusy(event.target, 'Refreshing...', async () => {
            try { await refreshMediaTabsFromServer(); }
            catch { status('warning', 'Saved media could not be refreshed. Try again.'); }
        });
    });
    document.getElementById('hlsVideoElement').addEventListener('play',
        event => pauseOtherPlayers(event.target), { signal: lifecycleEvents.signal });

    // Polling never re-POSTs automatically. AlreadyPending needs an explicit retry
    // after completion to create this requester's attachment, as in the Video pipeline.
    async function pollVideoJob(controller) {
        const job = pendingJob;
        const resumeWrap = document.getElementById('videoPollResumeWrap');
        const out = document.getElementById('videoUploadResult');
        resumeWrap.classList.add('d-none');
        out.classList.remove('d-none');
        try {
            for (let index = 0; index < 180; index++) {
                controller.signal.throwIfAborted();
                const response = await fetch(`/resourcelab/videos/jobs/${job.jobId}`,
                    { cache: 'no-store', signal: controller.signal });
                if (!response.ok) throw new Error(`HTTP ${response.status}`);
                const data = await response.json();
                controller.signal.throwIfAborted();
                out.textContent = `Job ${job.jobId}: ${data.status}`;
                if (data.status === 'Succeeded') {
                    pendingJob = null;
                    if (!job.needsAttachment && draft === job.candidate) clearDraft();
                    const synced = await syncAllTabs();
                    status(synced ? 'success' : 'warning', job.needsAttachment
                        ? 'Existing video job completed. Submit again explicitly to attach the saved video to this context.'
                        : `Video processing succeeded.${synced ? '' : ' Saved media refresh failed; refresh again.'}`);
                    return;
                }
                if (!['Queued', 'Running'].includes(data.status)) {
                    pendingJob = null;
                    status('danger', `Video job ${data.status}: ${data.errorSummary || 'Processing failed.'} Draft preserved for retry.`);
                    return;
                }
                status('info', `Video job ${job.jobId}: ${data.status}.`);
                await new Promise((resolve, reject) => {
                    const abort = () => { clearTimeout(timer); reject(new DOMException('Canceled', 'AbortError')); };
                    const timer = setTimeout(() => {
                        controller.signal.removeEventListener('abort', abort);
                        resolve();
                    }, 2000);
                    controller.signal.addEventListener('abort', abort, { once: true });
                });
            }
            status('warning', 'UI polling timed out; the video job may still run. Resume polling to check it.');
        } catch (error) {
            status('warning', error?.name === 'AbortError'
                ? 'Browser request canceled; the video job may still run. Resume polling to check it.'
                : 'Video status check failed; the job may still run. Resume polling to check it.');
        } finally {
            if (pendingJob === job) resumeWrap.classList.remove('d-none');
        }
    }

    document.getElementById('videoResumePollBtn').addEventListener('click', async event => {
        if (!pendingJob || uploadState || capture) return;
        const controller = new AbortController();
        await withButtonBusy(event.target, 'Polling...', async () => {
            uploadState = { candidate: pendingJob.candidate, controller };
            updateControls();
            try { await pollVideoJob(controller); }
            finally {
                if (uploadState?.controller === controller) uploadState = null;
                updateControls();
            }
        });
    });

    function releaseTracks(stream) {
        stream?.getTracks().forEach(track => track.stop());
    }

    function releaseCapture(session) {
        session.events.abort();
        clearInterval(session.clock);
        clearTimeout(session.deadline);
        if (session.recorder && session.recorder.state !== 'inactive') session.recorder.stop();
        releaseTracks(session.stream);
        session.chunks.length = 0;
        capture = null;
        updateControls();
    }

    function captureFailed(session, message) {
        if (capture !== session) return;
        releaseCapture(session);
        status('danger', message);
    }

    function finishCapture(session, reachedLimit = false) {
        if (session?.phase !== 'recording') return;
        session.phase = 'finalizing';
        session.reachedLimit = reachedLimit;
        clearInterval(session.clock);
        clearTimeout(session.deadline);
        session.deadline = setTimeout(() => {
            captureFailed(session, 'The browser could not finish this recording. Try again.');
        }, loadTimeoutMs);
        if (session.recorder.state !== 'inactive') session.recorder.stop();
        releaseTracks(session.stream);
        updateControls();
        status('info', 'Finishing local recording…');
    }

    function microphoneError(error) {
        switch (error.name) {
            case 'NotAllowedError':
            case 'SecurityError':
                return 'Microphone access was denied. Allow microphone access in browser settings and try again, or choose a file.';
            case 'NotFoundError':
                return 'No microphone was found. Connect a microphone or choose a file.';
            case 'NotReadableError':
            case 'AbortError':
                return 'The microphone is unavailable or in use. Check the device and try again, or choose a file.';
            default:
                return 'Microphone recording could not start. Try again or choose a file.';
        }
    }

    async function startCapture() {
        if (start.disabled) return;
        const session = { phase: 'requesting', chunks: [], bytes: 0, events: new AbortController() };
        capture = session;
        pauseOtherPlayers(null);
        updateControls();
        status('info', 'Waiting for microphone permission. You can cancel and choose a file.');
        session.deadline = setTimeout(() => {
            captureFailed(session, 'The microphone request timed out. Respond to the browser prompt and try again, or choose a file.');
        }, permissionWaitMs);
        try {
            const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
            if (capture !== session) {
                releaseTracks(stream);
                return;
            }
            clearTimeout(session.deadline);
            session.stream = stream;
            const tracks = stream.getAudioTracks();
            if (!tracks.some(track => track.readyState === 'live')) {
                captureFailed(session, 'No microphone audio is available. Reconnect the device or choose a file.');
                return;
            }
            const options = { signal: session.events.signal };
            for (const track of tracks) {
                track.addEventListener('ended', () => {
                    if (session.phase === 'recording') captureFailed(session, 'The microphone disconnected. Reconnect it and try again.');
                }, options);
            }
            const recorder = new MediaRecorder(stream, { mimeType: recordingType });
            session.recorder = recorder;
            recorder.addEventListener('dataavailable', event => {
                if (!event.data.size) return;
                session.bytes += event.data.size;
                if (session.bytes > limits.bytes) {
                    captureFailed(session, `Recording exceeds the ${sizeLimit} size limit. Try a shorter recording.`);
                    return;
                }
                session.chunks.push(event.data);
                if (session.phase === 'recording' && performance.now() >= session.endsAt) finishCapture(session, true);
            }, options);
            recorder.addEventListener('error', () => {
                captureFailed(session, 'Recording stopped because of a browser or microphone error. Try again.');
            }, options);
            recorder.addEventListener('stop', () => {
                if (session.phase !== 'finalizing') {
                    captureFailed(session, 'The microphone stopped unexpectedly. Check the device and try again.');
                    return;
                }
                const actualType = session.chunks[0]?.type || recorder.mimeType;
                if (!/^audio\/webm(?:\s*;\s*codecs\s*=\s*"?opus"?)?$/i.test(actualType)) {
                    captureFailed(session, 'The browser produced an unsupported recording format. Choose an audio file instead.');
                    return;
                }
                const blob = new Blob(session.chunks, { type: actualType });
                releaseCapture(session);
                if (!blob.size) {
                    status('danger', 'The recording contains no audio. Record for a little longer and try again.');
                    return;
                }
                showDraft(blob, 'Microphone recording.webm', blob.type, { reachedLimit: session.reachedLimit });
            }, options);

            recorder.start(250);
            session.phase = 'recording';
            const startedAt = performance.now();
            const limitMs = limits.seconds * 1000;
            // Leave room for the encoder's final audio frames, then validate the finished duration.
            const stopAfterMs = limitMs - Math.min(150, limitMs / 10);
            session.endsAt = startedAt + stopAfterMs;
            elapsed.textContent = formatDuration(0);
            session.clock = setInterval(() => {
                elapsed.textContent = formatDuration(Math.min(limits.seconds, (performance.now() - startedAt) / 1000));
            }, 100);
            session.deadline = setTimeout(() => finishCapture(session, true), stopAfterMs);
            updateControls();
            status('info', 'Recording microphone audio…');
        } catch (error) {
            captureFailed(session, microphoneError(error));
        }
    }

    input.addEventListener('change', () => {
        const file = input.files[0];
        input.value = '';
        if (file && !capture) pickFile(file);
    });
    outputChoice.addEventListener('change', () => {
        if (capture || uploadState) return;
        if (draft?.kind !== 'Video') return;
        draft.mode = outputChoice.value === 'VideoExtraction' ? 'VideoExtraction' : 'Video';
        const durationLimitSeconds = draft.mode === 'VideoExtraction' ? limits.videoSeconds : limits.videoHlsSeconds;
        draft.ready = !Number.isFinite(draft.duration) || draft.duration <= durationLimitSeconds;
        updateControls();
        if (!draft.ready) {
            status('danger', `Video exceeds the ${draft.mode === 'VideoExtraction' ? videoDurationLimit : videoHlsDurationLimit} duration limit for this output. Choose another output or file.`);
        } else {
            status('info', draft.mode === 'VideoExtraction'
                ? 'Video metadata is within the audio extraction limit. Submit to extract canonical audio.'
                : 'Video metadata is within the HLS limit. Submit to process the video.');
        }
    });
    intentChoice.addEventListener('change', () => {
        if (capture || uploadState || draft?.kind !== 'Unknown') return;
        const mode = intentChoice.value;
        if (!['Audio', 'Video', 'VideoExtraction'].includes(mode)) {
            draft.mode = null;
            draft.ready = false;
        } else if (mode === 'Audio') {
            const candidate = draft;
            if (candidate.blob.size > limits.bytes) {
                status('danger', `Audio exceeds the ${sizeLimit} size limit.`);
                draft.mode = null;
                draft.ready = false;
            } else {
                showDraft(candidate.blob, candidate.name, candidate.type, { explicitAudio: true });
                return;
            }
        } else {
            draft.mode = mode;
            const durationLimitSeconds = mode === 'VideoExtraction' ? limits.videoSeconds : limits.videoHlsSeconds;
            draft.ready = !Number.isFinite(draft.duration) || draft.duration <= durationLimitSeconds;
            if (!draft.ready) {
                status('danger', `Video exceeds the ${mode === 'VideoExtraction' ? videoDurationLimit : videoHlsDurationLimit} duration limit for this output.`);
            }
        }
        updateControls();
    });
    cancelUpload.addEventListener('click', () => uploadState?.controller.abort());
    discard.addEventListener('click', () => {
        if (capture || uploadState) return;
        clearDraft();
        status('info', 'Media draft discarded.');
        input.focus();
    });
    send.addEventListener('click', async () => {
        if (capture || uploadState || !draft?.ready || send.disabled) return;
        if (pendingJob?.candidate === draft) {
            status('info', 'This video already has a job. Use Resume Polling; no second upload was sent.');
            return;
        }
        if (draft.mode === 'Video' && pendingJob) {
            status('warning', `Video job ${pendingJob.jobId} is still unresolved. Resume polling before submitting another video.`);
            return;
        }

        const candidate = draft;
        const controller = new AbortController();
        const ownerScope = document.getElementById('audioOwnerScope')?.value || 'LAB00001';
        const contextId = document.getElementById('audioContextId')?.value?.trim() || 'media-poc-01';

        await withButtonBusy(send, 'Uploading...', async () => {
            uploadState = { candidate, controller };
            updateControls();
            status('info', candidate.mode === 'Video' ? 'Uploading video for the existing asynchronous HLS pipeline…' : candidate.mode === 'VideoExtraction'
                ? 'Uploading video for server-side audio extraction and canonical processing…'
                : 'Uploading audio for server validation and canonical processing…');
            try {
                const form = new FormData();
                form.append('file', candidate.blob, candidate.name || 'audio.webm');
                form.append('ownerScope', ownerScope);
                form.append('contextId', contextId);
                if (candidate.mode !== 'Video') form.append('inputMode', candidate.mode);

                const response = await fetch(candidate.mode === 'Video' ? '/resourcelab/videos/upload' : '/resourcelab/audios/upload', {
                    method: 'POST',
                    body: form,
                    headers: { 'RequestVerificationToken': getLifecycleAntiForgeryToken() },
                    signal: controller.signal
                });
                const raw = await response.text();
                controller.signal.throwIfAborted();
                let data = null;
                try { data = JSON.parse(raw); } catch { }

                if (!response.ok || !data) {
                    const action = candidate.mode === 'Video' ? 'Video upload' : candidate.mode === 'VideoExtraction' ? 'Video audio extraction' : 'Audio upload';
                    status('danger', `${action} failed (HTTP ${response.status}): ${extractErrorMessage(raw, response.status)}`);
                    return;
                }

                if (candidate.mode === 'Video') {
                    if (data.jobId && ['QueuedNew', 'AlreadyPending'].includes(data.outcome)) {
                        pendingJob = { jobId: data.jobId, candidate, needsAttachment: data.outcome === 'AlreadyPending' };
                        await pollVideoJob(controller);
                        return;
                    }
                }

                if (data.outcome === 'PublishedNew' ||
                    data.outcome === 'ReusedReady' ||
                    data.outcome === 'RestoredFromPendingDeletion') {
                    if (draft === candidate) clearDraft();
                    const synced = typeof syncAllTabs === 'function'
                        ? await syncAllTabs()
                        : true;
                    const action = candidate.mode === 'Video' ? 'Video upload' : candidate.mode === 'VideoExtraction' ? 'Video audio extraction' : 'Audio upload';
                    status(synced ? 'success' : 'warning',
                        synced
                            ? `${action} succeeded (${data.outcome}).`
                            : `${action} succeeded (${data.outcome}), but the saved list could not be refreshed.`);
                    return;
                }

                status(data.outcome === 'AlreadyPending' ? 'info' : 'danger',
                    data.outcome === 'AlreadyPending'
                        ? 'Another request is processing this audio resource.'
                        : `Media upload was not accepted: ${data.detail || data.outcome || 'unknown outcome'}`);
            } catch (error) {
                if (error?.name === 'AbortError') {
                    status('warning', 'Upload request canceled in the browser. The server may still finish processing it.');
                } else {
                    status('danger', 'Media upload connection error. The draft is preserved; try again.');
                }
            } finally {
                if (uploadState?.controller === controller) uploadState = null;
                updateControls();
            }
        });
        updateControls();
    });
    start.addEventListener('click', startCapture);
    stop.addEventListener('click', () => finishCapture(capture));
    cancel.addEventListener('click', () => {
        if (!capture) return;
        releaseCapture(capture);
        status('info', 'Recording canceled.');
        start.focus();
    });
    player.addEventListener('play', () => pauseOtherPlayers(player), { signal: lifecycleEvents.signal });
    document.getElementById('media-tab').addEventListener('hide.bs.tab', () => {
        player.pause();
        for (const saved of savedPlayers) saved.pause();
        window.resourceLabDestroyHls?.();
        uploadState?.controller.abort();
        if (capture) {
            releaseCapture(capture);
            status('info', 'Recording canceled when you left the Media tab.');
        }
    }, { signal: lifecycleEvents.signal });
    window.addEventListener('pagehide', () => {
        disposed = true;
        uploadState?.controller.abort();
        if (capture) releaseCapture(capture);
        clearDraft();
        destroySavedAudio();
        window.resourceLabDestroyHls?.();
        lifecycleEvents.abort();
        document.getElementById('audioStatusAlert').replaceChildren();
        document.getElementById('audioStatusAlert').className = '';
    });

    initSavedAudio();
})();
