(() => {
    'use strict';

    const pane = document.getElementById('audio-pane');
    if (!pane) return;

    const input = document.getElementById('audioFileInput');
    const inputMode = document.getElementById('audioInputMode');
    const recordingControls = document.getElementById('audioRecordingControls');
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
        videoBytes: Number(pane.dataset.maxVideoInputBytes || 100 * 1024 * 1024)
    };
    const formats = [
        { extensions: ['webm'], types: ['audio/webm', 'video/webm'] },
        { extensions: ['ogg', 'opus'], types: ['audio/ogg', 'audio/opus', 'application/ogg'] },
        { extensions: ['mp3'], types: ['audio/mpeg', 'audio/mp3'] },
        { extensions: ['m4a', 'aac'], types: ['audio/mp4', 'audio/x-m4a', 'audio/m4a', 'audio/aac', 'audio/x-aac', 'video/mp4'] },
        { extensions: ['wav'], types: ['audio/wav', 'audio/wave', 'audio/x-wav', 'audio/vnd.wave'] }
    ];
    const loadTimeoutMs = 15000;
    const permissionWaitMs = 30000;
    const recordingType = 'audio/webm;codecs=opus';
    let draft = null;
    let capture = null;
    let uploadState = null;
    let disposed = false;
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
    const videoSizeLimit = `${limits.videoBytes / (1024 * 1024)} MiB`;
    function currentInputMode() {
        return inputMode.value === 'VideoExtraction' ? 'VideoExtraction' : 'Audio';
    }
    function updateModeHelp() {
        const extraction = currentInputMode() === 'VideoExtraction';
        input.accept = extraction
            ? '.mp4,.mov,.webm,video/mp4,video/quicktime,video/webm'
            : '.webm,.ogg,.opus,.mp3,.m4a,.aac,.wav,audio/webm,audio/ogg,audio/opus,audio/mpeg,audio/mp4,audio/aac,audio/wav';
        document.getElementById('audioInputHelp').firstChild.textContent = extraction
            ? 'MP4/MOV or WebM. The original video is uploaded; only selected audio is saved. '
            : 'WebM/Opus, Ogg/Opus, MP3, M4A/AAC, WAV/PCM. ';
        document.getElementById('audioLimits').textContent = extraction
            ? `Video and selected audio up to ${videoDurationLimit}; input up to ${videoSizeLimit}.`
            : `Audio up to ${durationLimit}; input up to ${sizeLimit}.`;
        recordingControls.hidden = extraction;
        recordingHelp.hidden = extraction;
        send.textContent = extraction ? 'Extract & upload' : 'Send';
    }
    updateModeHelp();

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
        player.hidden = false;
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
        const duration = candidate.ready ? formatDuration(candidate.duration) : 'Checking duration…';
        metadata.textContent = `${candidate.name} · ${candidate.type} · ${formatBytes(candidate.blob.size)} · ${duration}`;
    }

    function showDraft(blob, name, type, { inspectVideo = false, reachedLimit = false } = {}) {
        clearDraft();
        const candidate = {
            blob, name, type, url: URL.createObjectURL(blob), events: new AbortController(),
            ready: false, checkingVideo: inspectVideo, mode: currentInputMode()
        };
        draft = candidate;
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
            rejectDraft('This audio is damaged or its format cannot be played in this browser. Choose another file.');
        }, options);
        const checkPlayback = () => {
            if (Number.isFinite(player.duration) && player.duration > limits.seconds) {
                rejectDraft(`Audio exceeds the ${durationLimit} duration limit.`);
                return;
            }
            if (candidate.checkingVideo || player.readyState < HTMLMediaElement.HAVE_FUTURE_DATA) return;
            const duration = Number.isFinite(player.duration) ? player.duration : candidate.decodedDuration;
            if (!candidate.ready && duration > 0) {
                if (duration > limits.seconds) {
                    rejectDraft(`Audio exceeds the ${durationLimit} duration limit.`);
                    return;
                }
                clearTimeout(candidate.timeout);
                candidate.duration = duration;
                candidate.ready = true;
                updateControls();
                showMetadata(candidate);
                if (!capture) status('info', reachedLimit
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
            rejectDraft('This browser could not verify playable audio and its duration. Choose another file.');
        }, loadTimeoutMs);
        player.src = candidate.url;
        player.load();
        if (inspectVideo) checkForVideoTrack(candidate, checkPlayback);
    }

    function showVideoDraft(file) {
        clearDraft();
        const candidate = {
            blob: file,
            name: file.name,
            type: file.type || 'video/mp4',
            url: URL.createObjectURL(file),
            events: new AbortController(),
            ready: false,
            mode: 'VideoExtraction'
        };
        draft = candidate;
        player.hidden = true;
        videoPlayer.hidden = false;
        updateControls();
        showMetadata(candidate);
        status('info', 'Checking local video duration…');
        videoPlayer.addEventListener('loadedmetadata', () => {
            if (draft !== candidate) return;
            clearTimeout(candidate.timeout);
            if (!Number.isFinite(videoPlayer.duration) || videoPlayer.duration <= 0 ||
                videoPlayer.duration > limits.videoSeconds) {
                rejectDraft(`Video must have a valid duration no longer than ${videoDurationLimit}.`);
                return;
            }
            candidate.duration = videoPlayer.duration;
            candidate.ready = true;
            updateControls();
            showMetadata(candidate);
            status('info', 'Video draft ready. The server will validate and extract its audio.');
        }, { signal: candidate.events.signal });
        videoPlayer.addEventListener('error', () => {
            if (draft === candidate) rejectDraft('The selected video cannot be previewed in this browser. Choose another file.');
        }, { signal: candidate.events.signal });
        candidate.timeout = setTimeout(() => {
            if (draft === candidate && !candidate.ready)
                rejectDraft('The browser could not verify video duration. Choose another file.');
        }, loadTimeoutMs);
        videoPlayer.src = candidate.url;
        videoPlayer.load();
    }

    function checkForVideoTrack(candidate, checkPlayback) {
        // The audio element can play the audio track of a video, so check local container metadata as well.
        const probe = document.createElement('video');
        const events = new AbortController();
        const cleanup = () => {
            events.abort();
            candidate.events.signal.removeEventListener('abort', cleanup);
            probe.removeAttribute('src');
            probe.load();
        };
        candidate.events.signal.addEventListener('abort', cleanup, { once: true });
        const finish = () => {
            const hasVideo = probe.videoWidth > 0;
            cleanup();
            if (hasVideo) {
                rejectDraft('The selected file contains video. Choose an audio-only file.');
                return;
            }
            candidate.checkingVideo = false;
            checkPlayback();
        };
        probe.addEventListener('loadedmetadata', finish, { signal: events.signal });
        probe.addEventListener('error', finish, { signal: events.signal });
        probe.preload = 'metadata';
        probe.src = candidate.url;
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
        if (currentInputMode() === 'VideoExtraction') {
            if (!file.size) {
                status('danger', 'The selected video is empty.');
                return;
            }
            if (file.size > limits.videoBytes) {
                status('danger', `Video exceeds the ${videoSizeLimit} size limit.`);
                return;
            }
            const extension = file.name.includes('.') ? file.name.split('.').pop().toLowerCase() : '';
            const type = file.type.split(';')[0].trim().toLowerCase();
            const supportedType = ['video/mp4', 'video/quicktime', 'video/webm', 'application/octet-stream', ''].includes(type);
            if (!['mp4', 'mov', 'webm'].includes(extension) || !supportedType) {
                status('danger', 'Choose an MP4, MOV or WebM video file.');
                return;
            }
            showVideoDraft(file);
            return;
        }
        if (!file.size) {
            status('danger', 'The selected audio file is empty.');
            return;
        }
        if (file.size > limits.bytes) {
            status('danger', `Audio exceeds the ${sizeLimit} size limit.`);
            return;
        }
        const extension = file.name.includes('.') ? file.name.split('.').pop().toLowerCase() : '';
        const type = file.type.split(';')[0].trim().toLowerCase();
        const byExtension = formats.find(format => format.extensions.includes(extension));
        const byType = formats.find(format => format.types.includes(type));
        const genericType = !type || type === 'application/octet-stream';
        if ((!byExtension && !byType) || (!genericType && (!byType || (byExtension && byExtension !== byType)))) {
            status('danger', 'Choose a supported WebM/Opus, Ogg/Opus, MP3, M4A/AAC or WAV/PCM audio file.');
            return;
        }
        const format = byType || byExtension;
        const inspectVideo = format.extensions.some(ext => ['webm', 'ogg', 'm4a'].includes(ext));
        showDraft(file, file.name, genericType ? format.types[0] : file.type, { inspectVideo });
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
        const extraction = currentInputMode() === 'VideoExtraction';
        inputMode.disabled = Boolean(capture || uploadState);
        start.disabled = Boolean(extraction || capture || uploadState || unavailableReason || (draft && !draft.ready));
        stop.disabled = capture?.phase !== 'recording';
        cancel.disabled = !capture;
        input.disabled = Boolean(capture || uploadState);
        preview.hidden = Boolean(capture) || !draft;
        send.disabled = Boolean(capture || uploadState || !draft?.ready || draft?.mode !== currentInputMode());
        discard.disabled = Boolean(capture || uploadState || !draft);
        elapsed.hidden = !capture?.recorder;
    }

    function pauseOtherPlayers(active) {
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
        player.pause();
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
    inputMode.addEventListener('change', () => {
        if (capture || uploadState) return;
        clearDraft();
        updateModeHelp();
        updateControls();
        status('info', currentInputMode() === 'VideoExtraction'
            ? 'Choose an MP4, MOV or WebM video containing audio.'
            : 'Choose an audio file or record from a microphone.');
    });
    discard.addEventListener('click', () => {
        if (capture || uploadState) return;
        clearDraft();
        status('info', 'Audio draft discarded.');
        input.focus();
    });
    send.addEventListener('click', async () => {
        if (capture || uploadState || !draft?.ready || send.disabled) return;

        const candidate = draft;
        const controller = new AbortController();
        const ownerScope = document.getElementById('audioOwnerScope')?.value || 'LAB00001';
        const contextId = document.getElementById('audioContextId')?.value?.trim() || 'audio-poc-01';
        const output = document.getElementById('audioMetadata');

        await withButtonBusy(send, 'Uploading...', async () => {
            uploadState = { candidate, controller };
            updateControls();
            status('info', candidate.mode === 'VideoExtraction'
                ? 'Uploading video for server-side audio extraction and canonical processing…'
                : 'Uploading audio for server validation and canonical processing…');
            try {
                const form = new FormData();
                form.append('file', candidate.blob, candidate.name || 'audio.webm');
                form.append('ownerScope', ownerScope);
                form.append('contextId', contextId);
                form.append('inputMode', candidate.mode);

                const response = await fetch('/resourcelab/audios/upload', {
                    method: 'POST',
                    body: form,
                    headers: { 'RequestVerificationToken': getLifecycleAntiForgeryToken() },
                    signal: controller.signal
                });
                const raw = await response.text();
                let data = null;
                try { data = JSON.parse(raw); } catch { }

                if (!response.ok || !data) {
                    const action = candidate.mode === 'VideoExtraction' ? 'Video audio extraction' : 'Audio upload';
                    status('danger', `${action} failed (HTTP ${response.status}): ${extractErrorMessage(raw, response.status)}`);
                    return;
                }

                if (data.outcome === 'PublishedNew' ||
                    data.outcome === 'ReusedReady' ||
                    data.outcome === 'RestoredFromPendingDeletion') {
                    if (draft === candidate) clearDraft();
                    const synced = typeof syncAllTabs === 'function'
                        ? await syncAllTabs()
                        : true;
                    const action = candidate.mode === 'VideoExtraction' ? 'Video audio extraction' : 'Audio upload';
                    status(synced ? 'success' : 'warning',
                        synced
                            ? `${action} succeeded (${data.outcome}).`
                            : `${action} succeeded (${data.outcome}), but the saved list could not be refreshed.`);
                    return;
                }

                output.textContent = data.detail || data.outcome || raw;
                status(data.outcome === 'AlreadyPending' ? 'info' : 'danger',
                    data.outcome === 'AlreadyPending'
                        ? 'Another request is processing this audio resource.'
                        : `Audio upload was not accepted: ${data.detail || data.outcome || 'unknown outcome'}`);
            } catch (error) {
                if (error?.name === 'AbortError') {
                    status('warning', 'Upload request canceled in the browser. The server may still finish processing it.');
                } else {
                    status('danger', 'Audio upload connection error. The draft is preserved; try again.');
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
    document.getElementById('audio-tab').addEventListener('hide.bs.tab', () => {
        player.pause();
        for (const saved of savedPlayers) saved.pause();
        uploadState?.controller.abort();
        if (capture) {
            releaseCapture(capture);
            status('info', 'Recording canceled when you left the Audio tab.');
        }
    }, { signal: lifecycleEvents.signal });
    window.addEventListener('pagehide', () => {
        disposed = true;
        uploadState?.controller.abort();
        if (capture) releaseCapture(capture);
        clearDraft();
        destroySavedAudio();
        lifecycleEvents.abort();
        document.getElementById('audioStatusAlert').replaceChildren();
        document.getElementById('audioStatusAlert').className = '';
    });

    initSavedAudio();
})();
