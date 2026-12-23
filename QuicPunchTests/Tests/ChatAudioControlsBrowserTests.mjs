import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';
// Reproduce a real MediaRecorder WebM without duration metadata; no microphone.

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
 const url = await server.ready;
 browser = await launchBrowser();
 const page=await browser.newPage({viewport:{width:2560,height:1200}}),errors=[];
 page.on('pageerror',error=>errors.push(error.message));
 const peerId='00000000-0000-0000-0000-000000000001';
 await page.goto(url+'chat.html?peer='+peerId);
 await page.waitForFunction(()=>!document.getElementById('messageInput').disabled);
 // The generator uses an oscillator connected only to a MediaStreamDestination.
 // It never connects to speakers or requests permission for a microphone.
 const recording=await page.evaluate(async()=>{
  const context=new AudioContext();await context.resume();
  const stream=context.createMediaStreamDestination(),oscillator=context.createOscillator();
  const gain=context.createGain(),start=context.currentTime;
  for(const [offset,level] of [[0,0],[.12,.8],[.22,.25],[.33,.75],[.49,0],[.59,0],[.67,.6],[.76,.2],[.86,.8],[.96,.4],[1.08,.7],[1.2,0]])
   gain.gain.linearRampToValueAtTime(level,start+offset);
  oscillator.connect(gain);gain.connect(stream);oscillator.start();
  const recorder=new MediaRecorder(stream.stream,{mimeType:'audio/webm;codecs=opus'}),chunks=[];
  const stopped=new Promise(resolve=>recorder.addEventListener('stop',resolve,{once:true}));
  recorder.addEventListener('dataavailable',event=>{if(event.data.size)chunks.push(event.data);});recorder.start(100);
  await new Promise(resolve=>setTimeout(resolve,1300));recorder.stop();await stopped;
  oscillator.stop();stream.stream.getTracks().forEach(track=>track.stop());await context.close();
  const blob=new Blob(chunks,{type:recorder.mimeType}),reader=new FileReader();
  const data=await new Promise(resolve=>{reader.onload=()=>resolve(reader.result);reader.readAsDataURL(blob);});
  const probe=new Audio();probe.preload='metadata';probe.src=data;
  await new Promise((resolve,reject)=>{probe.onloadedmetadata=resolve;probe.onerror=reject;});
  const nativeInfinite=probe.duration===Infinity;
  probe.removeAttribute('src');probe.load();
  return {data,mime:recorder.mimeType,nativeInfinite};
 });
 assert.equal(recording.nativeInfinite,true,'Fixture did not reproduce a durationless MediaRecorder file');
 await page.evaluate(({peerId,recording})=>onRealtimeMessage({peerId,msgId:'legacy-webm',message:JSON.stringify({type:'audio',name:'Voice note',mime:recording.mime,data:recording.data}),timestampMs:Date.now(),sender:'Ana',isMe:false}),{peerId,recording});
 const card=page.locator('[data-message-id="legacy-webm"] .chat-voice-card');
 await page.waitForFunction(()=>document.querySelector('[data-message-id="legacy-webm"] .chat-voice-card')?.dataset.audioState==='ready');
 const total=Number(await card.locator('.chat-audio-progress').getAttribute('max'));
 const waveform=card.locator('.chat-audio-waveform');
 const bars=waveform.locator('.chat-audio-waveform-bars:not(.chat-audio-waveform-played) span');
 const played=waveform.locator('.chat-audio-waveform-played');
 assert.equal(await waveform.isVisible(),true);
 assert.equal(await waveform.getAttribute('aria-hidden'),'true');
 const heights=await bars.evaluateAll(nodes=>nodes.map(bar=>parseFloat(bar.style.height)));
 assert.equal(heights.length,36);
 assert.ok(Math.max(...heights)>15&&Math.min(...heights)<5,'Waveform must show both speech peaks and quiet intervals');
 const clip=()=>played.evaluate(layer=>getComputedStyle(layer).clipPath);
 const initialClip=await clip();
 assert.ok(total>1&&total<3,`Decoded duration is not the actual recording length: ${total}`);
 assert.equal(await card.locator('.chat-voice-duration').textContent(),'0:02');
 assert.equal(await card.locator('.chat-audio-time').textContent(),'0:00 / 0:02');
 assert.equal(await card.locator('audio').evaluate(audio=>audio.duration===Infinity),true,'Test must exercise the custom finite range over an infinite native duration');
 await card.getByRole('button',{name:'Reproducir nota de voz',exact:true}).click();
 // The media clock advances between timeupdate events. Wait for the first
 // progress update during playback before comparing the waveform.
 await page.waitForFunction(()=>{
   const card=document.querySelector('[data-message-id="legacy-webm"]');
   const audio=card.querySelector('audio');
   return audio.currentTime>.15 && !audio.ended && Number(card.querySelector('.chat-audio-progress').value)>0;
 },null,{timeout:3000});
 assert.notEqual(await clip(),initialClip,'Playback must reveal the played portion');
 assert.equal(Number(await card.locator('.chat-audio-progress').getAttribute('max')),total,'The progress endpoint grew during playback');
 await card.getByRole('button',{name:'Pausar nota de voz',exact:true}).click();
 await card.locator('.chat-audio-progress').evaluate((input,total)=>{input.value=String(total*.65);input.dispatchEvent(new Event('input',{bubbles:true}));},total);
 await page.waitForFunction(()=>document.querySelector('[data-message-id="legacy-webm"] audio').currentTime>.6);
 const playedPercent=await played.evaluate(layer=>parseFloat(getComputedStyle(layer).getPropertyValue('--audio-progress')));
 assert.ok(Math.abs(playedPercent-65)<1,'Seeking must update the played portion');
 const range=card.getByRole('slider',{name:'Posición de la nota de voz'});
 await range.focus();
 await page.keyboard.press('Home');
 await page.waitForFunction(()=>document.querySelector('[data-message-id="legacy-webm"] audio').currentTime===0);
 assert.equal(await clip(),initialClip);
 await range.click({position:{x:(await range.boundingBox()).width*.65,y:12}});
 await page.waitForFunction(()=>document.querySelector('[data-message-id="legacy-webm"] audio').currentTime>.6);
 assert.equal(Number(await card.locator('.chat-audio-progress').getAttribute('max')),total);
 await card.getByRole('button',{name:'Reproducir nota de voz',exact:true}).click();
 await page.waitForFunction(()=>document.querySelector('[data-message-id="legacy-webm"] audio').ended);
 assert.equal(await card.locator('.chat-audio-time').textContent(),'0:02 / 0:02');
 assert.equal(await card.getByRole('button',{name:'Reproducir nota de voz',exact:true}).count(),1);
 await card.locator('.chat-audio-volume summary').click();
 await card.locator('.chat-audio-volume input').fill('0.5');
 assert.equal(await card.locator('audio').evaluate(audio=>audio.volume),.5);
 await card.locator('.chat-audio-volume summary').click();
 const speed=card.getByRole('button',{name:/Cambiar velocidad/});
 for(const rate of [1.5,2,1]){
   await speed.click();
   assert.equal(await card.locator('audio').evaluate(audio=>audio.playbackRate),rate);
 }
 await range.press('Home');
 await range.press('ArrowRight');
 assert.ok(Math.abs(await card.locator('audio').evaluate(audio=>audio.currentTime)-total/10)<.02);
 await page.evaluate(({peerId,recording})=>onRealtimeMessage({peerId,msgId:'second-note',message:JSON.stringify({type:'audio',name:'Voice note',mime:recording.mime,data:recording.data}),timestampMs:Date.now(),sender:'Ana',isMe:false}),{peerId,recording});
 const second=page.locator('[data-message-id="second-note"] .chat-voice-card');
 await second.locator('.chat-audio-play').waitFor();
 await card.locator('.chat-audio-play').click();
 await second.locator('.chat-audio-play').click();
 await page.waitForFunction(()=>document.querySelector('[data-message-id="legacy-webm"] audio').paused && !document.querySelector('[data-message-id="second-note"] audio').paused);
 await second.locator('audio').evaluate(audio=>audio.pause());
 await card.locator('.chat-audio-volume summary').click();
 await card.locator('.chat-audio-volume input').fill('0');
 assert.equal(await card.locator('.chat-audio-volume use').getAttribute('href'),'#chat-icon-muted');
 await page.keyboard.press('Escape');
 assert.equal(await card.locator('.chat-audio-volume').evaluate(el=>el.open),false);
 // Equal actual outer dimensions, including their box model and focusable hit area.
 for(const viewport of [{width:2560,height:1200},{width:1440,height:900},{width:390,height:844},{width:320,height:568}]){
  await page.setViewportSize(viewport);
  assert.ok(await page.locator('#messages').evaluate(box=>box.scrollWidth<=box.clientWidth+1),'Audio overflow at '+viewport.width);
  assert.ok((await waveform.boundingBox()).width>=64,`Waveform is too narrow at ${viewport.width}px`);
  const size=await page.evaluate(()=>{
   const search=document.getElementById('chatSearchToggleBtn').getBoundingClientRect();
   const more=document.querySelector('#chatOptionsMenu>summary').getBoundingClientRect();
   const messages=document.getElementById('messages'),composer=document.querySelector('.direct-composer');
   return {search:[search.width,search.height],more:[more.width,more.height],padding:parseFloat(getComputedStyle(messages).paddingLeft),composerPadding:parseFloat(getComputedStyle(composer).paddingLeft),overflow:document.documentElement.scrollWidth-innerWidth};
  });
  assert.deepEqual(size.more,[44,44]);
  assert.deepEqual(size.search,viewport.width>680?size.more:[0,0],'On a phone the search lives in the options menu');
  assert.ok(size.padding<=24&&size.composerPadding<=24,`Wide chat margins returned at ${viewport.width}px`);
  assert.ok(size.overflow<=1);
 }
 await page.setViewportSize({width:1440,height:900});
 let saveCount=0, rejectSave=false;
 await page.route('**/api/chat/disappearing',async route=>{
  saveCount++;
  if(rejectSave)return route.fulfill({status:500,json:{error:'No se pudo guardar la preferencia'}});
  return route.fulfill({json:{success:true,...route.request().postDataJSON()}});
 });
 // One click opens all the actual choices; there is no nested select or reflow.
 const heightBefore=await page.locator('#messages').evaluate(box=>box.clientHeight);
 await page.locator('#chatHistoryHelp>summary').click();
 assert.equal(await page.getByRole('option',{name:'Borrar tras 1 día',exact:true}).isVisible(),true);
 assert.equal(await page.locator('#messages').evaluate(box=>box.clientHeight),heightBefore,'Opening the choice popup shrank the conversation');
 assert.equal(await page.locator('#chatHistoryHelp select').count(),0);
 await page.getByRole('option',{name:'Borrar tras 1 día',exact:true}).click();
 await page.waitForFunction(()=>document.getElementById('chatExpirySelect').value==='86400'&&!document.getElementById('chatExpirySelect').disabled);
 assert.equal(saveCount,1);assert.equal(await page.locator('#chatHistoryHelp').evaluate(menu=>menu.open),false);
 await page.locator('#chatHistoryHelp>summary').click();
 assert.equal(await page.getByRole('option',{name:'Borrar tras 1 día',exact:true}).getAttribute('aria-selected'),'true');
 await page.keyboard.press('Home');await page.keyboard.press('Enter');
 await page.waitForFunction(()=>document.getElementById('chatExpirySelect').value==='0'&&!document.getElementById('chatExpirySelect').disabled);
 rejectSave=true;await page.locator('#chatHistoryHelp>summary').click();
 await page.getByRole('option',{name:'Borrar tras 1 hora',exact:true}).click();
 await page.waitForFunction(()=>document.getElementById('chatExpirySelect').value==='0'&&!document.getElementById('chatExpirySelect').disabled);
 assert.doesNotMatch(await page.locator('.toast-host').textContent(),/No se pudo guardar/);
 const conversationUrl = page.url();
 await page.evaluate(()=>QP.navigate('/'));
 await page.getByRole('button',{name:'Notificaciones',exact:true}).click();
 assert.match(await page.locator('#notificationHistoryList').textContent(),/No se pudo guardar/);
 await page.keyboard.press('Escape');
 await page.evaluate(url=>QP.navigate(new URL(url).pathname + new URL(url).search),conversationUrl);
 await page.evaluate(()=>document.querySelector('.toast-host').replaceChildren());
 await page.setViewportSize({width:2560,height:1200});
 await page.screenshot({path:'.artifacts/chat-audio-fixed-duration-desktop.png',animations:'disabled'});
 await page.setViewportSize({width:390,height:844});
 await page.locator('#chatHistoryHelp>summary').click();
 await page.screenshot({path:'.artifacts/chat-history-direct-menu-mobile.png',animations:'disabled'});
 assert.deepEqual(errors,[]);
 console.log('PASS audio controls: real durationless WebM, decoded total, fixed range, play/pause/seek/end/volume; equal header buttons, full-width chat, direct history options, keyboard and failed saves');
} finally {await closeBrowserFixture(browser, server);}
