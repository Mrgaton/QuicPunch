// Render production PCM buffering with deterministic packet jitter. No audio device is opened.
import assert from 'node:assert/strict';
import {ScreenAudioBuffer} from '../../QuicNet.Shared/wwwroot/screen-audio-buffer.js';

function signal(start,length){return Float32Array.from({length},(_,i)=>.5*Math.sin(2*Math.PI*440*(start+i)/48000));}
function simulate(outputRate=48000,stall=false){
  const queue=new ScreenAudioBuffer(outputRate), packets=[];
  let sent=0,arrival=0,index=0;
  while(sent<480000){
    const size=[960,1024,480,1536][index%4],jitter=[0,35,0,10,45,0,20,0][index%8];
    const time=sent/48;
    arrival=Math.max(arrival,time+jitter+(stall&&time>=1000&&time<1300?300:0));
    packets.push({at:arrival,samples:signal(sent,size)});sent+=size;index++;
  }
  let next=0,maxBuffered=0;
  const output=new Float32Array(Math.ceil(outputRate*10.6/128)*128);
  for(let frame=0;frame<output.length;frame+=128){
    while(next<packets.length&&packets[next].at<=frame*1000/outputRate){queue.push(packets[next++].samples);maxBuffered=Math.max(maxBuffered,queue.bufferedFrames);}
    queue.render(output.subarray(frame,frame+128));
  }
  assert.ok(maxBuffered<=queue.maximumFrames,'Network bursts accumulated unbounded delay');
  assert.ok(output.every(Number.isFinite),'Invalid playback samples');
  let maxJump=0,zeroRun=0,longestSilence=0,power=0,crossings=0;
  const from=Math.round(outputRate*.25),to=Math.round(outputRate*9.9);
  for(let i=from;i<to;i++){
    maxJump=Math.max(maxJump,Math.abs(output[i]-output[i-1]));
    zeroRun=Math.abs(output[i])<.000001?zeroRun+1:0;longestSilence=Math.max(longestSilence,zeroRun);
    power+=output[i]*output[i];if(output[i]>=0&&output[i-1]<0)crossings++;
  }
  assert.ok(maxJump<.06,`Audible discontinuity between packets: ${maxJump}`);
  if(!stall){
    assert.ok(longestSilence<4,`Routine packet jitter caused an audible gap: ${longestSilence} samples`);
    assert.ok(Math.abs(Math.sqrt(power/(to-from))-Math.SQRT1_2*.5)<.01,'Waveform was attenuated or clipped');
    assert.ok(Math.abs(crossings/((to-from)/outputRate)-440)<2,'Clock handling changed the pitch');
  }
  else assert.ok(longestSilence>outputRate*.05,'The long outage was not exercised');
  return {maxJump,maxBuffered,longestSilence};
}
for(const rate of [44100,48000,96000])simulate(rate);
simulate(48000,true);
const queue=new ScreenAudioBuffer();queue.push(new Float32Array(100000).fill(.5));
assert.equal(queue.bufferedFrames,queue.targetFrames,'Oversized burst was not trimmed to fresh audio');
const block=new Float32Array(128);queue.render(block);queue.reset();
for(let i=0;i<5;i++)queue.render(block);
assert.ok(block.every(value=>value===0),'Reset retained old playback');
assert.equal(queue.bufferedFrames,0);
queue.configure(350);queue.push(signal(0,9600));queue.render(block);
assert.equal(queue.playing,false,'Screen audio ignored the longer video cushion');
queue.push(signal(9600,7200));queue.render(block);
assert.equal(queue.playing,true,'Screen audio did not start at the selected target');
queue.configure(0);
assert.equal(queue.targetFrames,1920,'The interactive option must still smooth short PCM bursts');
assert.equal(queue.bufferedFrames,0,'Changing profiles kept stale audio');
// Two interleaved channels keep their own sound, also after wrapping, trimming and an underrun.
const stereo=new ScreenAudioBuffer(48000,80,2),left=new Float32Array(480),right=new Float32Array(480);
for(let i=0;i<400;i++){
  stereo.push(Float32Array.from({length:960},(_,n)=>n%2?-.25:.5));stereo.render(left,right);
  if(i>20)assert.ok(left.every(v=>Math.abs(v-.5)<1e-6)&&right.every(v=>Math.abs(v+.25)<1e-6),'The channels were mixed');
}
stereo.push(new Float32Array(200000).fill(.1));
assert.equal(stereo.bufferedFrames,stereo.targetFrames,'An oversized stereo burst was not trimmed');
for(let i=0;i<20;i++)stereo.render(left,right);
assert.ok(left.every(v=>v===0)&&right.every(v=>v===0),'A stereo underrun did not fade out');
console.log('PASS screen audio playout: mixed packet sizes, 45ms jitter, 300ms outage/rebuffer, bounded bursts, smooth transitions, stable pitch/volume, 44.1/48/96kHz and reset');

// Thirty minutes of synthetic PCM per profile, with a burst every minute.
// This checks the queue and drift correction, not physical AV synchronisation.
function sustained(ms) {
  const pcm = new ScreenAudioBuffer(48000,ms), packet = new Float32Array(480).fill(.25);
  const out = new Float32Array(480);
  let gaps = 0, pending = 0;
  const deviations = [];
  for (let tick = 0; tick < 180000; tick++) {
    pending++;
    const inMinute = tick % 6000;
    const stallTicks = [30,130,330][Math.floor(tick/6000) % 3];
    if (inMinute < 3000 || inMinute >= 3000 + stallTicks) {
      while (pending > 0) { pcm.push(packet); pending--; }
    }
    if (tick % 100 === 0) pcm.sync(ms + Math.sin(tick) * 10);
    // Compare the queued PCM position to the ideal sample timeline. This
    // excludes capture, video presentation and audio device latency.
    if (tick > 510 && tick % 10 === 0 && pcm.playing)
      deviations.push(Math.abs((pcm.bufferedFrames + pending*480) / 48 - ms));
    pcm.render(out);
    if (tick > 510 && !pcm.playing) gaps++;
    assert.ok(pcm.bufferedFrames <= pcm.maximumFrames);
  }
  pcm.configure(350);
  assert.equal(pcm.bufferedFrames,0);
  deviations.sort((a,b)=>a-b);
  return {ms, gaps, queueErrorP95Ms:deviations[Math.floor(deviations.length*.95)]};
}
const trace = [80,1000,3000,5000].map(sustained);
assert.ok(trace[0].gaps > trace[1].gaps && trace[1].gaps > trace[2].gaps && trace[2].gaps > 0);
assert.equal(trace[3].gaps,0);
assert.ok(trace[3].queueErrorP95Ms < 80);
console.log('30 min synthetic trace, silent 10 ms blocks after precharge:',trace);
