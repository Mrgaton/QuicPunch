import {launchBrowser} from '../Fixtures/BrowserFixture.mjs';
import {createServer} from 'node:http';
import {readFileSync, writeFileSync, mkdirSync} from 'node:fs';
import {resolve, extname} from 'node:path';
import {createHash, generateKeyPairSync, sign} from 'node:crypto';
import {spawnSync} from 'node:child_process';
import assert from 'node:assert/strict';
const directory=resolve('.artifacts/download-page-test');mkdirSync(directory,{recursive:true});
const raw=Buffer.from('QuicNet actualización firmada · '.repeat(8000));
writeFileSync(resolve(directory,'app.exe'),raw);
const toolArgs = ['run', '--project', 'QuicNet.ReleaseTools/QuicNet.ReleaseTools.csproj', '-c', 'Release'];
if (process.env.QUICNET_TEST_NO_BUILD === '1') toolArgs.push('--no-build');
toolArgs.push('--', 'compress', resolve(directory, 'app.exe'), resolve(directory, 'app.exe.zst'));
const tool=spawnSync('dotnet',toolArgs,{encoding:'utf8',windowsHide:true,env:{...process.env,DOTNET_CLI_TELEMETRY_OPTOUT:'1'}});
assert.equal(tool.status, 0, tool.error?.message ?? tool.stdout + tool.stderr);
const packed=readFileSync(resolve(directory,'app.exe.zst')),hash=bytes=>createHash('sha256').update(bytes).digest('hex');
const {privateKey,publicKey}=generateKeyPairSync('rsa',{modulusLength:2048});
const pq=generateKeyPairSync('ml-dsa-65');
const anchor=pq.publicKey.export({type:'spki',format:'der'}).toString('base64');
const sha3=bytes=>createHash('sha3-384').update(bytes).digest('hex');
let corrupt=false,badRaw=false,badSignature=false,unsafe=false,challenge=false;
let missingStable=false,missingArm64=false,stripBeta=false,badPq=false,badDigest=false;
const requests=[];
function manifest(channel){
  const artifacts={};
  for(const [platform,extension] of [['win-x64','.exe'],['linux-x64','.bin'],['linux-arm64','.bin'],['android-arm64','.apk']]){
    if(missingArm64&&platform==='linux-arm64')continue;
    artifacts[platform]={url:'releases/test/app'+extension,sha256:badRaw?'0'.repeat(64):hash(raw),
      sha3_384:sha3(raw),size:raw.length,compressed:{algorithm:'zstd',
        url:unsafe?'../evil'+extension+'.zst':'releases/test/app'+extension+'.zst',
        sha256:hash(packed),sha3_384:badDigest?'0'.repeat(96):sha3(packed),size:packed.length,windowLog:27}};
  }
  const payload=Buffer.from(JSON.stringify({schema:1,channel,signaturePolicy:'rsa+mldsa65-v2',
    legacyBridge:true,version:'1.2.3',build:channel==='stable'?14:15,artifacts}));
  const proof=sign(null,payload,pq.privateKey);
  if(badPq)proof[0]^=1;
  return JSON.stringify({payload:payload.toString('base64'),
    signature:(badSignature?Buffer.alloc(256):sign('sha256',payload,privateKey)).toString('base64'),
    mlDsa65:stripBeta&&channel==='beta'?undefined:proof.toString('base64')});
}
const server=createServer((req,res)=>{
  const path=new URL(req.url,'http://localhost').pathname.replace(/^\/QuicNet\//,'');
  requests.push(path);
  res.setHeader('Cache-Control','no-store');
  if(path==='release-public.pem')return res.end(publicKey.export({type:'spki',format:'pem'}));
  if(path==='latest-v2.json'||path==='latest-v2-beta.json'){
    if(challenge){res.writeHead(403,{'cf-mitigated':'challenge'});return res.end('Browser verification required');}
    if(missingStable&&path==='latest-v2.json'){res.writeHead(404);return res.end();}
    res.setHeader('Content-Type','application/json');
    return res.end(manifest(path==='latest-v2.json'?'stable':'beta'));
  }
  if(path.endsWith('.zst')){
    const bytes=Buffer.from(packed);
    if(corrupt)bytes[bytes.length-1]^=1;
    res.setHeader('Content-Length',bytes.length);
    return res.end(bytes);
  }
  const file=resolve('scripts/download-page',path||'index.html');
  if(!file.startsWith(resolve('scripts/download-page'))){res.writeHead(404);return res.end();}
  try{
    res.setHeader('Content-Type',({'.html':'text/html','.js':'application/javascript','.css':'text/css'})[extname(file)]||'text/plain');
    res.end(readFileSync(file,'utf8').replaceAll('__ASSET_PREFIX__','.').replace('__RELEASE_MLDSA65__',anchor));
  }catch{res.writeHead(404);res.end();}
});
await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
let browser;
try{
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1280,height:900}}),errors=[];page.on('pageerror',error=>errors.push(error.message));
  const url=`http://127.0.0.1:${server.address().port}/QuicNet/`;
  await page.goto(url);await page.waitForFunction(()=>!document.getElementById('download').disabled);
  assert.match(await page.locator('#release').textContent(),/Build 14.*Release/);
  await page.locator('#channel').selectOption('beta');assert.match(await page.locator('#release').textContent(),/Build 15.*Beta/);
  for(const platform of ['win-x64','android-arm64','linux-x64','linux-arm64']){
    await page.locator('#platform').selectOption(platform);
    assert.equal(await page.locator('#linuxHelp').isVisible(),platform.startsWith('linux-'));
    const pending=page.waitForEvent('download');await page.locator('#download').click();const download=await pending;
    const stream=await download.createReadStream(),chunks=[];for await(const chunk of stream)chunks.push(chunk);
    assert.deepEqual(Buffer.concat(chunks),raw,'Browser did not save the verified decompressed bytes');
  }
  // A release without the added architecture stays valid and never hands over the other one.
  missingArm64=true;await page.reload();await page.waitForFunction(()=>!document.getElementById('platform').disabled);
  await page.locator('#platform').selectOption('linux-arm64');
  assert.match(await page.locator('#release').textContent(),/No hay una versión disponible/);assert.ok(await page.isDisabled('#download'));
  await page.locator('#platform').selectOption('linux-x64');assert.ok(await page.isEnabled('#download'));missingArm64=false;
  await page.reload();await page.waitForFunction(()=>!document.getElementById('download').disabled);
  const linux='Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36';
  const hints=(architecture,bitness)=>({platform:'Linux',architecture,bitness});
  for(const [userAgent,values,expected] of [
    [linux,hints('x86','64'),'linux-x64'],[linux,hints('arm','64'),'linux-arm64'],[linux,hints('arm','32'),'linux-x64'],[linux,hints('',''),'linux-x64'],[linux,null,'linux-x64'],
    ['Mozilla/5.0 (X11; Linux aarch64; rv:146.0) Gecko/20100101 Firefox/146.0',null,'linux-arm64'],
    ['Mozilla/5.0 (Linux; Android 16; Pixel) AppleWebKit/537.36 Chrome/143.0.0.0 Mobile Safari/537.36',hints('arm','64'),'android-arm64'],
    ['Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/143.0.0.0 Safari/537.36',null,'win-x64']]){
    const context=await browser.newContext({userAgent}),other=await context.newPage();
    await other.addInitScript(value=>Object.defineProperty(navigator,'userAgentData',{configurable:true,
      value:value?{getHighEntropyValues:async()=>value}:undefined}),values);
    await other.goto(url);await other.waitForFunction(()=>!document.getElementById('download').disabled);
    assert.equal(await other.locator('#platform').inputValue(),expected,userAgent+JSON.stringify(values));
    await context.close();
  }
  corrupt=true;await page.locator('#download').click();await page.locator('#status.error').filter({hasText:'integridad'}).waitFor();corrupt=false;
  badRaw=true;await page.reload();await page.waitForFunction(()=>!document.getElementById('download').disabled);await page.locator('#download').click();await page.locator('#status.error').filter({hasText:'descomprimido'}).waitFor();badRaw=false;
  unsafe=true;await page.reload();await page.waitForFunction(()=>!document.getElementById('download').disabled);await page.locator('#download').click();await page.locator('#status.error').filter({hasText:'CDN'}).waitFor();unsafe=false;
  badSignature=true;await page.reload();await page.locator('#status.error').filter({hasText:'Firma'}).waitFor();assert.equal(await page.locator('#download').isDisabled(),true);badSignature=false;
  badPq=true;await page.reload();await page.locator('#status.error').filter({hasText:'ML-DSA'}).waitFor();
  assert.ok(await page.isDisabled('#download'));badPq=false;
  stripBeta=true;await page.reload();await page.locator('#status.error').filter({hasText:'doble firma'}).waitFor();
  assert.match(await page.textContent('#release'),/Build 14/);assert.ok(await page.isEnabled('#download'));stripBeta=false;
  missingStable=true;await page.reload();await page.locator('#release').filter({hasText:'estable v2'}).waitFor();
  assert.ok(await page.isDisabled('#download'));await page.selectOption('#channel','beta');
  assert.match(await page.textContent('#release'),/Build 15/);missingStable=false;
  badDigest=true;await page.reload();await page.click('#download');await page.locator('#status.error').filter({hasText:'SHA3-384'}).waitFor();badDigest=false;
  assert.ok(!requests.some(path=>['latest.json','latest-beta.json'].includes(path)));
  challenge=true;await page.reload();await page.locator('#verification').waitFor();assert.match(await page.locator('#verifyBrowser').getAttribute('href'),/latest-v2\.json/);challenge=false;await page.locator('#retry').click();await page.waitForFunction(()=>!document.getElementById('download').disabled);
  for(const colorScheme of ['dark'])for(const width of [1280,390,320]){await page.emulateMedia({colorScheme});await page.setViewportSize({width,height:900});assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));await page.screenshot({path:`.artifacts/cdn-download-${colorScheme}-${width}.png`});}
  assert.deepEqual(errors,[]);console.log('PASS CDN download page: signed stable/beta, all platforms, real WASM Zstandard, both hashes, tamper/path rejection and responsive dark layouts');
}finally{await browser?.close();await new Promise(resolve=>server.close(resolve));}
