import assert from 'node:assert/strict';
import {launchBrowser, startPreviewServer, closeBrowserFixture} from '../Fixtures/BrowserFixture.mjs';

const server = startPreviewServer();
let browser;
try {
  const url = await server.ready;
  browser = await launchBrowser();
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const alice = '00000000-0000-0000-0000-000000000001';
  await page.goto(url + 'chat.html?peer=' + alice);
  await page.waitForFunction(id => messagePages.get(id)?.loaded && !activePreviewBatches, alice);
  const result = await page.evaluate(async peerId => {
    const original = QP.api;
    const item = msgId => ({peerId, msgId, sender:'Ana', message:msgId, timestampMs:1000, isMe:true, isConfirmed:true});
    const snapshots = [];
    for (const kind of ['initial', 'older', 'failed']) {
      QP.emit('chat_cleared', {peerId});
      let release, reject;
      const delayed = new Promise((ok, fail) => {release=ok;reject=fail;});
      QP.api = (path, opts) => path.startsWith('/api/chat/messages?') ? delayed :
        path === '/api/chat/clear' ? Promise.resolve({success:true}) : original(path, opts);
      if (kind === 'older') messagePages.set(peerId, {loaded:true,nextBefore:'older'});
      const load = kind === 'older' ? loadOlderMessages(peerId) : loadConversation(peerId);
      if (kind === 'older') selectChatPeer('00000000-0000-0000-0000-000000000002');
      if (kind === 'initial') {
        clearConversation(peerId);
        await confirmClearConversation();
      } else {
        QP.emit('chat_cleared', {peerId});
        QP.emit('chat_cleared', {peerId});
      }
      QP.emit('chat_msg', item('new'));
      if (kind === 'failed') reject(new Error('discard this response'));
      else release({messages:[item('old')],uploads:[{peerId,fileId:'old'}],nextBefore:'stale'});
      await load;
      if (kind === 'older') selectChatPeer(peerId);
      snapshots.push([conversationItems(peerId).map(m => m.msgId), messagePages.has(peerId), fileTransfers.has(fileTransferKey('old',peerId))]);
    }
    let reads = 0, release;
    QP.api = (path, opts) => {
      if (!path.startsWith('/api/chat/messages?')) return original(path,opts);
      if (++reads === 1) return new Promise(ok => {release=ok;});
      return Promise.resolve({messages:[item('final')]});
    };
    const first = loadConversation(peerId);
    for (let i=0;i<100;i++) QP.emit('chat_sync',{peerId});
    QP.emit('chat_sync_done',{peerId});
    release({messages:[item('new')]});
    await first;
    await new Promise(resolve => setTimeout(resolve,200));
    const synced = conversationItems(peerId).map(m=>m.msgId);
    const readsAfterDone = reads;
    for (let i=0;i<20;i++) QP.emit('chat_sync',{peerId});
    await new Promise(resolve=>setTimeout(resolve,200));
    QP.emit('chat_cleared',{peerId});
    mergeHistory(['😀','a','A','a'].map(item));
    mergeHistory(['ñ','\uE000','a'].map(item));
    const order = conversationItems(peerId).map(m=>m.msgId);
    QP.api = original;
    return {snapshots, readsAfterDone, reads, synced, order};
  }, alice);
  assert.deepEqual(result.snapshots, Array.from({length:3}, () => [['new'],false,false]));
  assert.equal(result.readsAfterDone,2);
  assert.equal(result.reads,3,'older peers without a completion signal still trigger one final read');
  assert.deepEqual(result.synced,['final','new']);
  assert.deepEqual(result.order,['A','a','ñ','\uE000','😀']);

  const batches = await page.evaluate(async peerId => {
    const original = QP.api;
    const status = structuredClone(chatStatus);
    const source = status.peers.find(p=>p.id===peerId);
    status.peers = [source,...Array.from({length:249},(_,i)=>({...source,id:crypto.randomUUID()}))];
    status.savedPeers = [];
    status.chatTransport = {nostrEnabled:false};
    let active=0, peak=0, started=false;
    const calls = [];
    QP.api = async (path, opts) => {
      if (path === '/api/status') return status;
      if (path.startsWith('/api/chat/messages?')) {
        calls.push('selected');
        await new Promise(resolve=>setTimeout(resolve,10));
        started = true;
        return {messages:[]};
      }
      if (!path.startsWith('/api/chat/previews?')) return original(path,opts);
      const ids = new URL(path,location.href).searchParams.get('peers').split(',');
      calls.push(started ? ids.length : 'early');
      peak = Math.max(peak,++active);
      await new Promise(resolve=>setTimeout(resolve,20));
      active--;
      return {messages:ids.map(id=>({peerId:id,msgId:'preview',message:'preview',timestampMs:1,unreadCount:2}))};
    };
    await refreshChat();
    const id = status.peers[1].id;
    QP.emit('chat_cleared',{peerId:id});
    while (activePreviewBatches) await new Promise(resolve=>setTimeout(resolve,10));
    QP.api = original;
    return {calls,peak,stale:chatPreviews.has(id),unread:chatUnreadCount(status.peers[2].id)};
  },alice);
  assert.deepEqual(batches,{calls:['selected',50,50,50,50,49],peak:4,stale:false,unread:2});
  const compatibility = await page.evaluate(async () => {
    const original = QP.api;
    const ids = Array.from({length:6}, () => crypto.randomUUID());
    const limits = [];
    QP.api = async (path, opts) => {
      if (path.startsWith('/api/chat/previews?')) throw Object.assign(new Error('legacy'), {status:404});
      if (!path.startsWith('/api/chat/messages?')) return original(path, opts);
      const params = new URL(path,location.href).searchParams;
      limits.push(params.get('limit'));
      return {messages:[{peerId:params.get('peerId'),msgId:'old-server',message:'preview'}]};
    };
    queuePreviews(ids);
    while (activePreviewBatches) await new Promise(resolve=>setTimeout(resolve,10));
    QP.api = original;
    return [limits,ids.every(id=>chatPreviews.get(id)?.msgId==='old-server' && !messagePages.has(id))];
  });
  assert.deepEqual(compatibility,[Array(6).fill('1'),true]);
  assert.deepEqual(errors,[]);
  console.log('PASS chat history: stale pages, sync coalescing, binary order and bounded sidebar requests');
} finally { await closeBrowserFixture(browser, server); }
