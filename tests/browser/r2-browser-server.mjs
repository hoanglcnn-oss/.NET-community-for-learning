// Local browser fixture only: production markup/helpers, synthetic responses, no DB/S3.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const webroot = path.join(root, 'src/CrmCommunity.Web/wwwroot');
const view = fs.readFileSync(path.join(root, 'src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml'), 'utf8');
const helpers = view.slice(view.indexOf('    async function withButtonBusy('), view.indexOf('    function showRawJson('));
const hlsHelpers = view.slice(view.indexOf('    window.activeHls = null;'), view.indexOf('    function getLifecycleAntiForgeryToken('));
const lifecyclePost = view.slice(view.indexOf('    async function lifecyclePost('), view.indexOf('    async function lifecycleReleaseEarly('));
const mediaForm = view.slice(view.indexOf('    <div class="tab-pane fade" id="media-pane"'),
    view.indexOf('        <div id="savedMediaList"'));
const requests = [];
let failure = false;
let jobStatus = 'Succeeded';
let uploadDelay = 0;
let refreshes = 0;
let audioCount = 0;
let videoCount = 0;
let nextOutcome = null;
let audioActive = true;
const fixtureDir = process.env.MEDIA_FIXTURE_DIR || path.dirname(fileURLToPath(import.meta.url));

function markup() {
    const audioCard = `<div class="col-md-6" data-media-kind="Audio" data-audio-attachment-id="a1">
      <div class="card"><div class="card-body"><h6>Saved audio (${audioCount})</h6>
      <div class="audio-saved-waveform" hidden data-peaks="[0.1,0.6,0.2,0.8]" data-duration="1"></div>
      <audio controls src="/fixture/audio.webm" data-saved-audio-player></audio><a href="/meta">Meta</a></div></div></div>`;
    const videoCard = `<div class="col-md-6" data-media-kind="Video" data-video-attachment-id="v1">
      <div class="card"><div class="card-body"><h6>Saved video (${videoCount})</h6>
      <button onclick="playHlsVideo('v1','/fixture/hls/master.m3u8','','Synthetic video')">Play HLS</button>
      <a href="/meta">Meta</a></div></div></div>`;
    return `<button id="media-tab">Media (${audioCount + videoCount})</button>${mediaForm}
      <div id="savedMediaList" class="row g-3">${videoCard}${audioActive ? audioCard : ''}</div></div>`;
}

function html() {
    return `<!doctype html><html lang="en"><head><meta charset="utf-8"><title>06D-M browser fixture</title>
      <link rel="stylesheet" href="/lib/bootstrap/dist/css/bootstrap.min.css">
      <style>#media-pane { display:block; opacity:1; } body { padding:24px; }</style></head><body>
      ${markup()}
      <div id="lifecycleStatusAlert"></div>
      <form id="lifecycleAntiForgeryForm"><input name="__RequestVerificationToken" value="mock-browser-token"></form>
      <script>
        ${helpers}
        ${hlsHelpers}
        ${lifecyclePost}
        function getLifecycleAntiForgeryToken() { return document.querySelector('[name="__RequestVerificationToken"]').value; }
        function setStatusAlert(id, level, message) { const el=document.getElementById(id); el.className='alert alert-'+level; el.textContent=message; }
        function formatBytes(value) { return value+' bytes'; }
        function extractErrorMessage() { return 'Fixture rejection'; }
        async function refreshLifecycleOverview() {}
        function hideLifecycleSummary() {}
        function showRawJson() {}
      </script>
      <script src="/lib/hls/hls.min.js"></script>
      <script src="/lib/wavesurfer/wavesurfer.min.js"></script>
      <script src="/lib/fix-webm-duration/fix-webm-duration.js"></script>
      <script src="/js/resourcelab-audio.js"></script>
      </body></html>`;
}

const server = http.createServer(async (request, response) => {
    const url = new URL(request.url, 'http://localhost');
    const json = value => { response.writeHead(200, { 'content-type': 'application/json' }); response.end(JSON.stringify(value)); };
    if (request.method === 'GET' && url.pathname === '/') {
        response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
        response.end(html());
    } else if (request.method === 'GET' && url.pathname === '/__verify.mjs') {
        response.writeHead(200, { 'content-type': 'text/javascript' });
        response.end(fs.readFileSync(path.join(root, 'tests/browser/media-browser-check.mjs')));
    } else if (request.method === 'GET' && url.pathname === '/ResourceLab') {
        refreshes++;
        response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
        response.end(markup());
    } else if (request.method === 'GET' && url.pathname === '/__status') {
        json({ requests, refreshes, audioCount, videoCount });
    } else if (request.method === 'POST' && url.pathname === '/__configure') {
        failure = url.searchParams.get('failure') === '1';
        uploadDelay = Number(url.searchParams.get('delay') || 0);
        jobStatus = url.searchParams.get('jobStatus') || 'Succeeded';
        nextOutcome = url.searchParams.get('outcome');
        json({ failure, uploadDelay, jobStatus, nextOutcome });
    } else if (request.method === 'POST' && url.pathname.startsWith('/resourcelab/lifecycle/attachments/a1/')) {
        audioActive = url.pathname.endsWith('/restore');
        json({ outcome: audioActive ? 'Restored' : 'SoftDeleted' });
    } else if (request.method === 'GET' && url.pathname.startsWith('/resourcelab/videos/jobs/')) {
        json({ status: jobStatus, attachmentId: 'v1' });
    } else if (request.method === 'POST' && ['/resourcelab/audios/upload', '/resourcelab/videos/upload'].includes(url.pathname)) {
        const chunks = [];
        for await (const chunk of request) chunks.push(chunk);
        const body = Buffer.concat(chunks).toString('latin1');
        const field = name => body.match(new RegExp(`name="${name}"\\r\\n\\r\\n([^\\r]+)`))?.[1] || null;
        requests.push({ endpoint: url.pathname, inputMode: field('inputMode'), ownerScope: field('ownerScope'),
            contextId: field('contextId'), filename: body.match(/filename="([^"]+)"/)?.[1],
            token: request.headers.requestverificationtoken });
        const outcome = nextOutcome || (url.pathname.includes('/videos/') ? 'QueuedNew' : 'PublishedNew');
        const respond = () => {
            if (!failure) {
                if (url.pathname.includes('/videos/')) videoCount++;
                else audioCount++;
            }
            response.writeHead(failure ? 500 : 200, { 'content-type': 'application/json' });
            response.end(JSON.stringify(failure ? { detail: 'Synthetic failure' } : { outcome, jobId: 'fixture-job' }));
        };
        if (uploadDelay) setTimeout(respond, uploadDelay);
        else respond();
    } else if (request.method === 'POST' && url.pathname === '/__shutdown') {
        response.end('stopping');
        server.close();
    } else if (request.method === 'GET' && (url.pathname.startsWith('/lib/') || url.pathname.startsWith('/js/') || url.pathname.startsWith('/fixture/'))) {
        const fixture = url.pathname.startsWith('/fixture/');
        const base = fixture ? fixtureDir : webroot;
        const relative = decodeURIComponent(fixture ? url.pathname.slice('/fixture/'.length) : url.pathname.slice(1));
        const file = path.resolve(base, relative);
        if (!file.startsWith(path.resolve(base) + path.sep) || !fs.existsSync(file)) {
            response.writeHead(404); response.end(); return;
        }
        const contentType = relative === 'audio.webm' ? 'audio/webm' : { '.js': 'text/javascript', '.css': 'text/css', '.wav': 'audio/wav',
            '.mp4': 'video/mp4', '.webm': 'video/webm', '.m3u8': 'application/vnd.apple.mpegurl', '.ts': 'video/mp2t' }[path.extname(file)] || 'application/octet-stream';
        response.writeHead(200, { 'content-type': contentType });
        fs.createReadStream(file).pipe(response);
    } else {
        response.writeHead(404); response.end();
    }
});
server.listen(Number(process.env.PORT || 4179), '127.0.0.1', () => {
    console.log(`06D-M browser fixture at http://127.0.0.1:${server.address().port}`);
});
