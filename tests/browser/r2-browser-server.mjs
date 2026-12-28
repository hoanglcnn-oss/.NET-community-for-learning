import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const jsPath = path.join(root, 'src/CrmCommunity.Web/wwwroot/js/resourcelab-audio.js');
const viewPath = path.join(root, 'src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml');
const viewSource = fs.readFileSync(viewPath, 'utf8');
const helper = viewSource.match(/async function withButtonBusy\(btn, busyLabel, fn\) \{[\s\S]*?\n    \}\r?\n\r?\n    async function refreshMediaTabsFromServer/)[0]
    .replace(/\r?\n\r?\n    async function refreshMediaTabsFromServer$/, '');
let uploads = 0;
let lastToken = null;
let receivedExtractionMode = false;
let receivedFileName = null;

const html = `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><title>06D-X video extraction browser harness</title></head>
<body>
  <div id="audio-pane" data-max-duration-seconds="300" data-max-input-bytes="26214400" data-max-video-duration-seconds="300" data-max-video-input-bytes="104857600">
    <select id="audioInputMode"><option value="Audio">Audio file / Microphone</option><option value="VideoExtraction">Extract audio from video</option></select>
    <input id="audioFileInput" type="file" accept="audio/*">
    <p id="audioInputHelp">Audio file. <span id="audioLimits"></span></p>
    <div id="audioRecordingControls"><button id="audioStart" type="button">Record</button></div>
    <div id="audioPreview"><audio id="audioPlayer" controls></audio><video id="audioVideoPlayer" controls hidden></video><div id="audioWaveform" hidden></div></div>
    <div id="audioMetadata"></div>
    <button id="audioDiscard" type="button">Discard</button>
    <button id="audioSend" type="button" disabled>Send</button>
    <button id="audioStop" type="button" disabled>Stop</button>
    <button id="audioCancel" type="button" disabled>Cancel recording</button>
    <span id="audioElapsed" hidden></span>
    <p id="audioRecordingHelp"></p>
    <select id="audioOwnerScope"><option value="LAB00001" selected>LAB00001</option></select>
    <input id="audioContextId" value="browser-r2">
    <div id="audioStatusAlert" role="status"></div>
  </div>
  <div id="audio-tab"></div>
  <form id="lifecycleAntiForgeryForm"><input name="__RequestVerificationToken" value="mock-browser-token"></form>
  <script>
    ${helper}
    function getLifecycleAntiForgeryToken() {
      return document.querySelector('#lifecycleAntiForgeryForm input[name="__RequestVerificationToken"]').value;
    }
    function setStatusAlert(id, level, message) {
      const alert = document.getElementById(id);
      alert.className = level;
      alert.textContent = message;
    }
    function formatBytes(value) { return value + ' bytes'; }
    function extractErrorMessage(raw) { return raw; }
    async function syncAllTabs() { return true; }
  </script>
  <script src="/resourcelab-audio.js"></script>
</body></html>`;

const server = http.createServer((request, response) => {
    if (request.method === 'GET' && request.url === '/') {
        response.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
        response.end(html);
        return;
    }
    if (request.method === 'GET' && request.url === '/resourcelab-audio.js') {
        response.writeHead(200, { 'content-type': 'text/javascript; charset=utf-8' });
        response.end(fs.readFileSync(jsPath));
        return;
    }
    if (request.method === 'GET' && request.url === '/tone.wav') {
        response.writeHead(200, { 'content-type': 'audio/wav' });
        response.end(fs.readFileSync(path.join(root, 'tests/browser/tone.wav')));
        return;
    }
    if (request.method === 'POST' && request.url === '/resourcelab/audios/upload') {
        uploads++;
        lastToken = request.headers['requestverificationtoken'] ?? null;
        const chunks = [];
        request.on('data', chunk => chunks.push(chunk));
        request.on('end', () => {
            const body = Buffer.concat(chunks).toString('latin1');
            receivedExtractionMode = body.includes('name="inputMode"') && body.includes('VideoExtraction');
            const filenameMatch = body.match(/filename="([^"]+)"/);
            receivedFileName = filenameMatch?.[1] ?? null;
            response.writeHead(200, { 'content-type': 'application/json' });
            response.end(JSON.stringify({ outcome: 'PublishedNew' }));
        });
        return;
    }
    if (request.method === 'GET' && request.url === '/__status') {
        response.writeHead(200, { 'content-type': 'application/json' });
        response.end(JSON.stringify({ uploads, lastToken, receivedExtractionMode, receivedFileName }));
        return;
    }
    if (request.method === 'POST' && request.url === '/__shutdown') {
        response.writeHead(200);
        response.end('stopping');
        server.close();
        return;
    }
    response.writeHead(404);
    response.end();
});

server.listen(Number(process.env.PORT ?? 4179), '127.0.0.1', () => {
    console.log(`06D-R2 browser harness listening on http://127.0.0.1:${server.address().port}`);
});
