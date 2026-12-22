import {readFileSync} from 'node:fs';
import assert from 'node:assert/strict';
const html = readFileSync(new URL('../../QuicNet.Shared/wwwroot/index.html', import.meta.url), 'utf8');
assert(!html.includes('value="webcodecs"'), 'Browser codecs must not remain selectable');
for (const id of ['screenCaptureGallery', 'screenCaptureSearch', 'screenCapturePreview', 'screenCaptureWindows', 'screenCaptureDisplays'])
  assert(html.includes('id="' + id + '"'), 'Missing visual source picker control: ' + id);
console.log('PASS source-picker controls');

assert(!html.includes('id="screenSourceSelect"'), 'Settings must not contain a second capture source selector');
assert(!html.includes('id="screenSourcePickerBtn"'), 'Source selection belongs to the share action');
