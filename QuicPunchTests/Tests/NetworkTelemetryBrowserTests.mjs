import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

import assert from 'node:assert/strict';
const server = startPreviewServer([]);
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page=await browser.newPage({viewport:{width:1440,height:1000},hasTouch:true}),errors=[],telemetryRequests=[];
  page.on('pageerror',error=>errors.push(error.message));page.on('request',request=>{if(new URL(request.url()).pathname==='/api/telemetry')telemetryRequests.push(request.url());});
  await page.goto(url+'settings.html');await page.waitForFunction(()=>window.NetworkTelemetry&&typeof renderQuicTelemetry==='function');
  await page.evaluate(()=>{
    renderQuicMobility({authenticated:1,recent:[{state:'changing'}],p50Ms:null,p95Ms:25,peakBytes:0,settings:[]});
    if (document.querySelector('#quicPathState').textContent!=='Cambiando de red' ||
        !document.querySelector('#quicSecurityState').textContent.includes('ML-DSA-65') ||
        !document.querySelector('#quicPathTimes').textContent.includes('sin muestras')) throw Error('Mobility diagnostics');
    renderQuicMobility({authenticated:0,recent:[{state:'uncertain'}]});
    if (document.querySelector('#quicSecurityState').textContent.includes('verificada')) throw Error('Stale authorization');
    window.seedNetworkCharts=()=>{
      const start=Date.now()-300000;
      let sessions;
      for(let i=0;i<=120;i++) {
        sessions=Array.from({length:i<30?1:i<80?2:3},(_,n)=>({peerId:['67f46acb-9ec0-4d19-8f10-8dd5c8ea7188','2945137a-e777-44be-94cd-175ecae52cb0','8aea346e-ca07-464a-8285-58ad121468ed'][n],peerName:['Portátil','Móvil','Servidor'][n],protocolId:'direct',protocolName:'QUIC directo',transportType:n===2?'Tor':'Wan',telemetry:{
          nativeLocalEndpoint:'192.0.2.1:5000',nativeRemoteEndpoint:'192.0.2.'+(n+2)+':5000',rttMs:6+n*8+Math.sin(i/8)*2,minRttMs:4,
          maxRttMs:n===1&&i>=119?340:32,rttVarianceMs:1,packetLossPercentage:n===1?2.45:0,
          pathMtu:1350,cipherSuite:'TLS_AES_256_GCM_SHA384',alpn:'quicnet',handshakeDurationMs:28,ecnEnabled:true,ecnCapable:n===1,xdpRequested:n===1,
          sendTotalBytes:i*4096*(n+1),recvTotalBytes:i*16384*(n+1),sendTotalPackets:i*100*(n+1),sendSuspectedLostPackets:Math.floor(i/17)*(n+1),
          sendCongestionCount:n===1&&i>=119?23:20,sendPersistentCongestionCount:n===1&&i>=119?2:1,
          sendEcnCongestionCount:n===1&&i>=119?1:0,recvReorderedPackets:n===1&&i>=119?4:0,recvDroppedPackets:n===1&&i>=119?2:0,
          sendCongestionWindow:(10000+Math.sin(i/6)*4000)*(n+1),congestionAlgorithm:n===0?'CUBIC':'BBR'
        }}));
        NetworkTelemetry.update(sessions,start+i*2500);
      }
      renderQuicTelemetry({quicTelemetry:[...sessions,{...sessions[0],protocolId:'voice',protocolName:'Llamadas'}]});
    };
    window.seedNetworkCharts();
  });
  assert.equal(await page.locator('[data-net-chart] path').count(),0,'Collapsed diagnostics still draws charts');
  await page.locator('#settings-tab-diagnostics').click();
  await page.locator('#networkDiagnostics').evaluate(details=>details.open=true);
  await page.locator('#quicTelemetrySection').scrollIntoViewIfNeeded();
  await page.waitForFunction(()=>document.querySelectorAll('[data-net-chart] path').length===9);
  assert.equal(await page.locator('#kpiQuicConnections').textContent(),'3','Protocols counted as physical connections');
  const connections = page.locator('#quicTelemetryBody .quic-session');
  assert.equal(await connections.count(),3);
  const mobile = connections.filter({hasText:'Móvil'});
  const mobileSummary = mobile.locator('summary');
  assert.equal(await mobile.locator('[data-field=loss]').textContent(),'2,45 %');
  assert.match(await mobile.locator('[data-field=rtt]').textContent(),/^\d+,\d{1,2} ms$/);
  await mobileSummary.press('Enter');
  assert.equal(await mobile.locator('[data-field=endpoint]').textContent(),'192.0.2.3:5000');
  assert.equal(await mobile.locator('[data-field=cipher]').textContent(),'TLS_AES_256_GCM_SHA384');
  assert.equal(await mobile.locator('[data-field=maxRtt]').textContent(),'340 ms');
  await page.evaluate(()=>window.seedNetworkCharts());
  assert.ok(await mobile.evaluate(details=>details.open && details.firstElementChild === document.activeElement),
    'Live updates must preserve expanded details and keyboard focus');
  await mobileSummary.blur();
  await page.locator('.diagnostics-sessions').screenshot({path:'.artifacts/diagnostico-quic-escritorio.png'});
  assert.match(await page.locator('#kpiQuicThroughput').textContent(),/9,6 KB\/s.*38,4 KB\/s/);
  assert.match(await page.locator('#kpiQuicRttTail').textContent(),/P99.*ms/);
  assert.equal(await page.locator('[data-net-chart=video]').count(),0);
  assert.match(await page.locator('#kpiQuicAlgorithm').textContent(),/CUBIC.*BBR/);
  assert.ok(await page.locator('[data-net-chart] path').evaluateAll(paths=>paths.every(path=>!/[IN]aN|Infinity/.test(path.getAttribute('d')))),'Invalid graph coordinates');
  const graph=page.locator('[data-net-chart=traffic]');await graph.focus();await page.keyboard.press('Home');
  const tip=graph.locator('..').locator('.net-chart-tip');assert.equal(await tip.isVisible(),true);assert.match(await tip.textContent(),/↑.*↓/);
  await page.keyboard.press('ArrowRight');assert.ok((await tip.textContent()).includes('KB/s'));
  await page.keyboard.press('Escape');assert.equal(await tip.isVisible(),false);
  const scope=page.locator('#telemetryConnection');
  await scope.focus();
  assert.ok(await scope.evaluate(select=>{
    const style=getComputedStyle(select);
    const width=parseFloat(style.outlineWidth);
    return select.matches(':focus-visible') && width>=2 && width+parseFloat(style.outlineOffset)<=0;
  }),'The keyboard focus indicator must fit inside the connection select');
  await scope.selectOption({label:'Móvil · WAN · 192.0.2.3:5000'});
  await page.waitForFunction(()=>document.getElementById('kpiQuicConnections').textContent==='1');
  const rtt=page.locator('[data-net-chart=rtt]');
  await rtt.focus();await page.keyboard.press('End');await page.keyboard.press('ArrowLeft');
  assert.match(await page.locator('#telemetryReadingTime').textContent(),/Muestra de las/);
  assert.equal(await page.locator('#kpiQuicRttPeak').textContent(),'Pico 340,0 ms');
  assert.equal(await page.locator('#kpiQuicCongestion').textContent(),'3');
  assert.equal(await page.locator('#kpiQuicCongestionDetails').textContent(),'1 persistente · 1 ECN');
  assert.match(await page.locator('#kpiQuicLossDetails').textContent(),/Rx 2 descartes/);
  assert.equal(await page.locator('#kpiQuicPackets').textContent(),'4 paquetes recibidos fuera de orden');
  assert.equal(await page.locator('.net-chart-cursor:not([visibility=hidden])').count(),6,'Charts did not share the selected sample');
  await page.locator('#telemetryLive').click();
  assert.equal(await page.locator('#telemetryReadingTime').textContent(),'Última muestra');
  await scope.selectOption('');
  await page.locator('#telemetryRange').selectOption('1');
  await page.waitForFunction(()=>document.querySelector('[data-net-chart] text').closest('svg').textContent.includes('−1 min'));
  await page.locator('#telemetryRange').selectOption('10');
  await page.waitForFunction(()=>document.querySelector('[data-net-chart]').textContent.includes('−10 min'));
  for(const theme of ['dark']) {
    await page.evaluate(theme=>document.documentElement.dataset.theme=theme,theme);
    for(const width of [2048,1280,390,320]) {
      await page.setViewportSize({width,height:1000});
      await page.evaluate(()=>window.seedNetworkCharts());
      await page.locator('#quicTelemetrySection').scrollIntoViewIfNeeded();
      await page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
      assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'Diagnostics overflow horizontally');
      assert.ok(await page.locator('[data-net-chart]').evaluateAll(graphs=>graphs.every(graph=>graph.getBoundingClientRect().width>160)),'Graphs too narrow');
      if (width === 390) {
        await mobile.scrollIntoViewIfNeeded();
        await mobile.screenshot({path:'.artifacts/diagnostico-quic-movil.png'});
        await page.locator('#quicTelemetrySection').scrollIntoViewIfNeeded();
      }
      assert.equal(await page.locator('#kpiQuicThroughput').evaluate(rate=>{
        const graphs=()=>[...document.querySelectorAll('[data-net-chart]')].map(g=>g.getBoundingClientRect().y).join(',');
        const before=graphs(), values=[...rate.children].map(field=>field.textContent);
        for (const field of rate.children) field.textContent='↓ 1000.9 GB/s';
        const after=graphs();
        [...rate.children].forEach((field,i)=>field.textContent=values[i]);
        return before===after;
      }),true,'Large throughput values shifted the plots');
      await page.screenshot({path:`.artifacts/network-telemetry-${theme}-${width}.png`});
    }
  }
  await page.locator('[data-net-chart=rtt]').tap({position:{x:140,y:50}});
  assert.equal(await page.locator('.net-chart-cursor:not([visibility=hidden])').count(),6,'Touch inspection must select one sample across all graphs');
  const before=await page.locator('[data-net-chart=connections] path').getAttribute('d');
  await page.locator('#networkDiagnostics').evaluate(details=>details.open=false);
  await page.evaluate(()=>NetworkTelemetry.update([],Date.now()+3000));
  await page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(resolve)));
  assert.equal(await page.locator('[data-net-chart=connections] path').getAttribute('d'),before,'Closed panel keeps drawing');
  await page.locator('#networkDiagnostics').evaluate(details=>details.open=true);
  await page.locator('[data-subtab="tab-stun-mapping"]').click();
  await page.evaluate(() => renderStun({
    publicAddresses: ['198.51.100.27', '2001:db8:14:2:1af4:9f92:cb21:7a0d', '2001:db8:14:2:ca52:2ee0:bf8c:a615'],
    localAddresses: ['192.168.1.34', 'fe80::a38c:6af2:d842:7890'],
    ports: [23421, 23430], serverCount: 462,
    exactMappings: [
      {endpoint: '198.51.100.27:23421', address: '198.51.100.27', port: 23421, hits: 24},
      '[2001:db8:14:2::20]:23430'
    ]
  }, {}));
  assert.equal(await page.locator('#stunAddresses li code').count(),3);
  assert.equal(await page.locator('#localAddresses li code').count(),2);
  assert.equal(await page.locator('#stunMappings li').count(),2);
  assert.equal(await page.locator('#stunMappings li code').first().textContent(),'198.51.100.27:23421');
  assert.equal(await page.locator('#stunMappings .stun-response-count').first().textContent(),'24 respuestas');
  assert.equal(await page.locator('#stunServerCount').textContent(),'462');
  const responses = page.getByRole('button',{name:'Ver respuestas STUN'});
  await responses.press('Enter');
  const dialog = page.getByRole('dialog',{name:'Respuestas STUN'});
  assert.ok(await dialog.isVisible());
  await page.evaluate(()=>Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async text=>{window.stunClipboard=text;}}}));
  await dialog.getByRole('button',{name:'Copiar [2001:db8:14:2::20]:23430'}).click();
  assert.equal(await page.evaluate(()=>window.stunClipboard),'[2001:db8:14:2::20]:23430');
  await dialog.getByRole('button',{name:'Copiar todo'}).click();
  assert.equal(await page.evaluate(()=>window.stunClipboard),'198.51.100.27:23421\n[2001:db8:14:2::20]:23430');
  assert.equal(await dialog.getByRole('status').textContent(),'Copiado al portapapeles.');
  assert.ok(await dialog.evaluate(el=>el.scrollWidth <= el.clientWidth));
  await page.keyboard.press('Escape');
  await dialog.waitFor({state:'hidden'});
  assert.ok(await responses.evaluate(button=>button === document.activeElement));
  await responses.blur();
  await page.mouse.move(0,0);
  for (const width of [1440, 390, 320]) {
    await page.setViewportSize({width,height:1000});
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth <= innerWidth),'STUN overflow at '+width);
    if (width > 320) {
      await page.evaluate(()=>window.scrollTo(0,0));
      await page.screenshot({path:`.artifacts/diagnostico-stun-${width}.png`});
    }
  }
  assert.deepEqual(telemetryRequests,[],'Charts added telemetry polling');assert.deepEqual(errors,[]);
  console.log('PASS network charts: physical QUIC filtering, RTT peaks, congestion and loss, synchronized keyboard inspection and 320–2048px layouts');
} finally {await closeBrowserFixture(browser, server);}
