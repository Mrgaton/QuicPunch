// Incoming call card and the notices that go with it: answer, decline, full screen, small phones and one notice for each thing.
import assert from 'node:assert/strict';
import {mkdir} from 'node:fs/promises';
import {launchBrowser,startPreviewServer,closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server=startPreviewServer(['--interactive']);let browser;
try {
  const url=await server.ready;browser=await launchBrowser();
  const page=await browser.newPage({viewport:{width:1280,height:800}});
  const errors=[],answers=[];page.on('pageerror',error=>errors.push(error.message));
  await page.route('**/api/respond-petition',route=>{answers.push(route.request().postDataJSON());return route.fulfill({json:{success:true}});});
  await page.goto(url);await page.waitForFunction(()=>QP.state.status&&QP.isWsConnected);
  await mkdir('.artifacts/incoming-call',{recursive:true});
  const ana='00000000-0000-0000-0000-000000000001',other='00000000-0000-0000-0000-000000000002';
  const ring=(...calls)=>page.evaluate(calls=>{
    QP.state.status={...QP.state.status,pendingPetitions:calls.map(([requestId,peerId])=>({requestId,peerId,peerName:'Contacto',protocolName:'VoiceCall'}))};
    QP.emit('status_updated',QP.state.status);
  },calls);
  const card=page.getByRole('alertdialog',{name:'Ana · Portátil'});
  const answer=card.getByRole('button',{name:'Contestar'}),decline=card.getByRole('button',{name:'Rechazar'});

  await ring(['one',ana]);await card.waitFor();
  assert.equal(await page.locator('#incomingCallText').textContent(),'Llamada entrante');
  assert.equal(await page.getByRole('heading',{name:'Solicitudes pendientes'}).isVisible(),false,'the call is offered twice');
  await page.waitForTimeout(250);await page.screenshot({path:'.artifacts/incoming-call/desktop.png'});
  await ring(['one',ana],['two',other]);
  assert.equal(await page.locator('#incomingCallText').textContent(),'Llamada entrante · 1 más en espera');
  await decline.click();
  assert.deepEqual(answers.at(-1),{requestId:'one',accept:false});
  await ring(['two',other]);
  await page.getByRole('alertdialog',{name:'Mi ordenador'}).waitFor();
  await ring();await page.locator('#incomingCallBanner').waitFor({state:'hidden'});

  // The card is in the top layer, over a video that fills the screen.
  await page.evaluate(()=>{const video=document.body.appendChild(Object.assign(document.createElement('div'),{id:'fullVideo'}));video.style.background='#222';});
  await page.locator('#fullVideo').evaluate(video=>video.requestFullscreen());
  await page.waitForFunction(()=>document.fullscreenElement?.id==='fullVideo');
  await ring(['three',ana]);await answer.waitFor();
  const reachable=()=>page.waitForFunction(()=>{const button=document.getElementById('acceptIncomingCallBtn'),box=button.getBoundingClientRect();
    return button.contains(document.elementFromPoint(box.x+box.width/2,box.y+box.height/2));},null,{timeout:5000});
  await reachable();
  await page.evaluate(()=>document.exitFullscreen());await page.waitForFunction(()=>!document.fullscreenElement);await reachable();
  await page.locator('#fullVideo').evaluate(video=>video.remove());
  // Nor does a dialog that opens while it rings leave the call out of reach.
  await decline.focus();
  await page.evaluate(()=>document.getElementById('openNotificationHistory').click());await reachable();
  await page.evaluate(()=>document.getElementById('notificationHistory').close());await reachable();
  await page.waitForFunction(()=>document.getElementById('incomingCallBanner').contains(document.activeElement)||document.activeElement.id==='openNotificationHistory');

  for(const viewport of [{width:320,height:568},{width:390,height:844},{width:667,height:375}]) {
    await page.setViewportSize(viewport);
    for(const button of [answer,decline]) {
      const box=await button.boundingBox();
      assert.ok(box.height>=44&&box.x>=0&&box.y>=0&&box.x+box.width<=viewport.width&&box.y+box.height<=viewport.height,JSON.stringify({viewport,box}));
    }
    await page.screenshot({path:`.artifacts/incoming-call/${viewport.width}.png`});
  }
  await answer.click();
  await page.waitForFunction(()=>QP.currentPage==='voice');
  assert.deepEqual(answers.at(-1),{requestId:'three',accept:true});
  await ring();

  // A video that starts is already in view in the call. Elsewhere, the latest notice about it takes the place of the previous one.
  const video=id=>page.evaluate(id=>QP.emit('app_notice',{id,category:'screen',title:'Ana',message:'Ha compartido su pantalla '+id,url:'/call.html',tag:'video:AA'}),id);
  await video('a');assert.equal(await page.locator('.toast').count(),0);
  // Somebody new does not interrupt a call: the notice waits in the list.
  const stranger=id=>page.evaluate(id=>QP.emit('app_notice',{id,category:'system',title:'Contacto por revisar',message:id+' quiere contactar contigo.',url:'/',tag:'review:'+id}),id);
  await stranger('Nora');assert.equal(await page.locator('.toast').count(),0);
  await page.evaluate(()=>QP.navigate('/'));
  await stranger('Iris');
  await page.locator('.toast').getByRole('button',{name:'Revisar',exact:true}).click();
  assert.equal(await page.locator('[data-contact-filter="review"]').getAttribute('aria-pressed'),'true','The notice opens the contacts to review');
  assert.equal(await page.locator('.toast').count(),0);
  await video('b');await video('c');
  assert.equal(await page.locator('.toast').count(),1);
  assert.match(await page.locator('.toast').textContent(),/pantalla c/);
  await page.evaluate(()=>QP.emit('app_notice',{id:'missed',category:'calls',title:'Ana',message:'Llamada perdida',url:'/call.html',tag:'missed:AA',call:'missed'}));
  await page.getByRole('button',{name:'Ver llamadas'}).waitFor();
  await page.evaluate(()=>document.getElementById('openNotificationHistory').click());
  const entries=await page.locator('#notificationHistoryList li p').allTextContents();
  assert.equal(entries.filter(text=>/pantalla/.test(text)).length,1);
  assert.ok(['Nora','Iris'].every(name=>entries.some(text=>text.includes('Contacto por revisar: '+name))));
  assert.ok(entries.some(text=>/Llamada perdida/.test(text)));
  assert.deepEqual(errors,[]);
  console.log('PASS incoming call card: answer, decline, waiting calls, over full screen video and dialogs, 3 phone sizes, one notice for each thing');
}finally{await closeBrowserFixture(browser,server);}
