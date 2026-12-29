import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';

const view = fs.readFileSync(new URL('../../src/CrmCommunity.Web/Views/ResourceLab/Index.cshtml', import.meta.url), 'utf8');

test('unified Media composes one input, output intent and saved filters without old forms', () => {
    assert.match(view, /id="media-pane"/);
    assert.doesNotMatch(view, /id="(?:videos-pane|audio-pane|videoUploadForm|audioInputMode)"/);
    assert.equal((view.match(/id="audioFileInput"/g) || []).length, 1);
    assert.match(view, /id="mediaOutput"/);
    assert.match(view, /id="mediaIntent"/);
    assert.match(view, /id="savedMediaList"/);
    assert.match(view, /id="mediaFilter"/);
    assert.doesNotMatch(view, /audioPlayer"[^>]*d-block/);
});
