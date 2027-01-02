// Isolated design preview. All identities and responses are fixtures; no P2P, VPN or microphone is started.
// Run: node scripts/preview-webui.mjs [--empty] [--interactive] [--call[=participants]] [--sharing] [--receiving] [--chat] [--port=5099]
import {previewSpeech} from './preview-speech.mjs';
import http from 'node:http';
import { readFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { resolve, extname, sep } from 'node:path';
import { createHash } from 'node:crypto';
import { createCallPreview } from './preview-call.mjs';
import { chatPreview } from './preview-chat.mjs';
import { previewPermissions } from './preview-permissions.mjs';
const root = fileURLToPath(new URL('../QuicNet.Shared/wwwroot/', import.meta.url));
const watchRoot = fileURLToPath(new URL('../QuicNet.Shared/Watch/wwwroot/', import.meta.url));
const port = Number(process.argv.find(a => a.startsWith('--port='))?.split('=')[1] ?? 5099);
const interactive = process.argv.includes('--interactive');
const caps = { platform: 'desktop', capabilities: Object.fromEntries(['peers','chat','voice','vpn','speedtest','watch','virtualDevices'].map(k => [k,{available:true}])) };
const people = ['Ana · Portátil', 'Mi ordenador', 'Dispositivo nuevo'].map((name,i) => ({id:`00000000-0000-0000-0000-00000000000${i+1}`,name,certHash:Buffer.alloc(32,i+1).toString('base64'),canonicalId:`aabbccdd0000000${i}`,isTrusted:i<2,isSaved:i<2,isQuicConnected:i===0,connectionState:i===0?'connected':'available',networkType:'Wan',addresses:['192.0.2.'+(i+1)],ports:[5000],endpoint:'192.0.2.1:5000',lastSeenSecondsAgo:1,unresponsiveSeconds:1,ping:i===0?24:null,hasCipher:true}));
let state={node:{id:'00000000-0000-0000-0000-000000000100',name:'Mi portátil · Vista de prueba',certHash:'A7'.repeat(32),torCertHash:'B8'.repeat(32),torName:'Mi perfil Tor',wanToken:'PREVIEW-INVITATION-NOT-A-REAL-TOKEN',torToken:'',listenerPort:5000,networkType:'Cone'},wan:{isStarted:true,running:true,enabled:true,desiredEnabled:true},tor:{running:false,enabled:false},discovery:{running:true,enabled:true,desiredEnabled:true,connectedRelays:2,relayCount:2},preferences:{WanEnabled:true},peers:process.argv.includes('--empty')?[]:people,savedPeers:process.argv.includes('--empty')?[]:people.slice(0,2),discoveredPeers:[],activeInterrogations:[],pendingPetitions:[],activeChats:[],activeVoiceCalls:[],notifications:[],logs:[],quicTelemetry:[],chatMessages:[],disappearingMessages:{},apps:{chat:{active:0},voice:{active:0}},stun:{publicAddresses:[],localAddresses:[],ports:[],exactMappings:[],serverCount:0}};
let failFirstTorMode = process.argv.includes('--mode-fail-first-tor');
let routerPortMode = 'automatic';
const firewallPreview = process.argv.includes('--firewall');
if (process.argv.includes('--network-problems')) state.wan.problems = [
  {code:'proxy-auth',title:'El proxy de esta red pide usuario y contraseña',why:'No hay salida directa y el proxy proxy.empresa.example:8080 (Negotiate, NTLM) exige identificarse. QuicNet todavía no puede usar proxies.',action:'Usa otra red o pide una salida directa a quien la administra.'},
  {code:'udp-blocked',title:'Esta red no deja pasar UDP',why:'Hay internet, pero ningún servidor contesta por UDP, que es lo que usan las conexiones directas, las llamadas y los archivos.',action:'Permite QuicNet en el cortafuegos, prueba sin VPN o usa otra red.'}
];
let firewallAllowed = false;
let routerPortRetrySucceeded = false;
function refreshRouterPorts() {
  const wan = state.wan.isStarted;
  const disabled = routerPortMode === 'disabled';
  const mapped = wan && !disabled && (routerPortMode !== 'natpmp' || routerPortRetrySucceeded);
  const method = { automatic: 'UPnP IGD', upnp: 'UPnP IGD', natpmp: 'NAT-PMP (RFC 6886)', pcp: 'PCP (RFC 6887)' }[routerPortMode];
  const timestamp = new Date();
  const expiresAt = new Date(+timestamp + 120000);
  const attempts = wan && !disabled ? [{ protocol: method, outcome: mapped ? 'mapped' : 'failed', timestamp,
    detail: mapped ? null : 'AddPortMapping: HTTP 500; 718 ConflictInMappingEntry.' }] : [];
  if (wan && routerPortMode === 'automatic') attempts.unshift(
    { protocol: 'PCP (RFC 6887)', outcome: 'timeout', timestamp },
    { protocol: 'NAT-PMP (RFC 6886)', outcome: 'failed', timestamp, detail: 'Gateway did not respond to NAT-PMP request.' }
  );
  state.directNetwork = {
    lanListening: wan, lanPort: 5555, mappingProtocol: mapped ? method : null, canCheckFirewall: firewallPreview, largeTransfersOverMobileData: state.directNetwork?.largeTransfersOverMobileData ?? false,
    routerPorts: {
      mode: routerPortMode,
      state: disabled ? 'disabled' : !wan ? 'wan-off' : mapped ? 'mapped' : 'unavailable',
      listenerPort: wan ? state.node.listenerPort : null,
      attempts,
      leases: mapped ? [
        { purpose: 'listener', protocol: method, internalPort: state.node.listenerPort, externalPort: 5021, externalAddress: '198.51.100.24', expiresAt },
        { purpose: 'tunnel', protocol: method, internalPort: 5012, externalPort: 5012, externalAddress: '198.51.100.24', expiresAt }
      ] : []
    }
  };
}
refreshRouterPorts();
const privacyPending = process.argv.includes('--privacy-pending');
state.preferences.SendErrorReports = privacyPending ? null : true;
let wanPrivacyPending = privacyPending;
if (privacyPending) Object.assign(state.discovery, {enabled:false, desiredEnabled:false, running:false, connectedRelays:0});
const torModeDelay = Number(process.argv.find(arg => arg.startsWith('--mode-tor-delay='))?.split('=')[1] ?? 200);
const sockets=new Set(), liveRequests=new Map();
const callOption=process.argv.find(arg=>/^--call(=\d)?$/.test(arg));
const call=callOption?createCallPreview({people,count:Number(callOption.split('=')[1]??2),sharing:process.argv.includes('--sharing'),
  receiving:process.argv.includes('--receiving'),notify:(type,data)=>{for(const socket of sockets)send(socket,{type,data});}}):null;
if(call)state.activeVoiceCalls=call.state.activeCalls;
if(process.argv.includes('--chat')){state.chatMessages=chatPreview(people);state.activeChats=[{peerId:people[0].id}];}
let statusRevision=0;
let previewProfile={customName:'',displayName:state.node.name,deviceName:'Mi portátil'};
let previewOutgoingTone = true;
let previewPreferences={startWithSystem:false,runInBackground:true,notifications:{enabled:true,newContacts:true,desktop:true,inApp:true,sound:true,preview:true,whileFocused:false,doNotDisturb:false,quietHours:false,tone:'soft',volume:50,quietStart:1320,quietEnd:480,doNotDisturbUntil:null,features:{},contacts:{}}};
if(interactive){
  state.presence={isAfk:false,acceptsNotifications:true,doNotDisturb:false,idleAfterMinutes:5,activitySource:'app'};
  state.peerPresence=Object.fromEntries(people.map(p=>[p.id,{isAfk:false,acceptsNotifications:true}]));
}
// Three example zones, so the private network can be reviewed without a VPN: two of this computer and one of a contact.
const vpnMember=(identity,name,address,reserved=false)=>({identity,name,address,reserved});
const vpnZone=(id,name,kind,subnet,enabled,members,{owner='local',allow='all',peers=[]}={})=>({zone:{id,name,kind,subnet,revision:1,allowAddressRequests:false,owner,members},
  state:enabled?'active':'paused',enabled,localIdentity:'local',owned:owner==='local',mtu:1420,file:id+'.conf',fileChanged:false,
  settings:{allow,uploadLimit:0,downloadLimit:0,forward:[],peers:peers.map(peer=>({blocked:false,uploadLimit:0,downloadLimit:0,routes:[],agreed:[],from:[],...peer}))},
  connectedPeers:enabled?members.length-1:0,connectedMembers:enabled?members.slice(1).map(m=>m.identity):[]});
const vpnWorkspace={requiresAdmin:false,folder:'C:\\QuicNet\\vpn',newFiles:['oficina.conf'],suggestions:['10.0.1.0/24','192.168.21.0/24'],contacts:[{identity:'ana',name:people[0].name}],zones:[
  vpnZone('games','Juegos con amigos',0,'10.0.2.0/24',true,[vpnMember('local','Mi portátil','10.0.2.10',true),vpnMember('ana',people[0].name,'10.0.2.11'),vpnMember('luis','Luis','10.0.2.12')],{peers:[{identity:'ana',allow:'udp/27000-27050',downloadLimit:20e6},{identity:'luis',blocked:true}]}),
  vpnZone('services','Servicios de casa',1,'192.168.20.0/24',false,[vpnMember('local','Mi portátil','192.168.20.10',true),vpnMember('nas','Servidor multimedia','192.168.20.11',true)]),
  vpnZone('office','Oficina',1,'10.44.0.0/24',true,[vpnMember('server','Servidor de la oficina','10.44.0.1',true),vpnMember('local','Mi portátil','10.44.0.20',true),vpnMember('print','Impresión','10.44.0.30',true)],
    {owner:'server',allow:'icmp',peers:[{identity:'server',routes:['192.168.50.0/24'],agreed:['192.168.50.0/24']}]})
]};
for(const item of vpnWorkspace.zones)if(item.enabled)Object.assign(item,{connectedMembers:item.zone.members.filter(m=>['ana','server'].includes(m.identity)).map(m=>m.identity),connectedPeers:1});
const vpnConfig=item=>`# Red privada de QuicNet. No contiene claves: cada equipo se reconoce por su identidad.

[Interface]
Name = ${item.zone.name}
Type = ${item.zone.kind?'services':'games'}
Address = ${item.zone.members.find(m=>m.identity==='local').address}/24
MTU = ${item.mtu}
Allow = ${item.settings.allow}

[Zone]
Id = ${item.zone.id}
${item.zone.members.filter(m=>m.identity!=='local').map(m=>`
[Peer]
Name = ${m.name}
Identity = ${m.identity}
AllowedIPs = ${[m.address+'/32',...item.settings.peers.find(p=>p.identity===m.identity)?.routes||[]].join(', ')}
`).join('')}`;
function vpnStats(){
  const wave=(i,base,phase)=>Math.round(base*(1+.55*Math.sin((i+phase)/6)+.3*Math.sin((i+phase)/2.3)));
  const now=Math.floor(Date.now()/1000);
  return {zones:vpnWorkspace.zones.map((item,z)=>{
    const peers=item.zone.members.filter(m=>m.identity!=='local').map((m,i)=>{
      const connected=item.connectedMembers.includes(m.identity);
      return {identity:m.identity,connected,lastSeen:i?new Date(Date.now()-72e5).toISOString():null,sent:connected?41e6:0,received:connected?183e6:0,totalSent:(i?3:412)*1e6,totalReceived:(i?11:2940)*1e6,
        sendRate:connected?wave(now,90e3,z):0,receiveRate:connected?wave(now,640e3,z*9):0,blockedPackets:connected?14:0,limitedPackets:0,unagreedPackets:0,mtu:connected?1372:0,localMtu:connected?1420:0,remoteMtu:connected?1372:0,
        rtt:connected?8.4:null,endpoint:connected?'203.0.113.7:41500':null,negotiated:connected,offers:m.identity==='server'&&connected?['192.168.50.0/24']:[],uses:[],access:'all',remoteLimit:0};
    });
    const sum=key=>peers.reduce((total,peer)=>total+peer[key],0),history=(base,phase)=>item.enabled?Array.from({length:90},(_,i)=>wave(now-89+i,base,phase)):[];
    return {id:item.zone.id,connected:item.connectedPeers,sent:sum('sent'),received:sum('received'),totalSent:sum('totalSent'),totalReceived:sum('totalReceived'),since:'2026-12-01T00:00:00Z',sendRate:sum('sendRate'),receiveRate:sum('receiveRate'),
      sendHistory:history(90e3,z),receiveHistory:history(640e3,z*9),peers};
  })};
}
const watchState={local:{peerId:'preview-local',name:state.node.name,token:state.node.wanToken},
  peers:people.slice(0,2).map(p=>({peerId:p.id,name:p.name,connected:p.isQuicConnected,inRoom:false,role:'Viewer'})),
  room:null,canPickMedia:false,canSelectPath:true};
const socialActions=process.argv.includes('--chat')?[{peerId:people[0].id,msgId:'m3',kind:'reaction',key:'🎉',active:true,mine:false,revision:1},{peerId:people[0].id,msgId:'m5',kind:'reaction',key:'❤️',active:true,mine:true,revision:1}]:[];
const chatDrafts=new Map();
function socialSnapshot(peerId){
  const messages=state.chatMessages.filter(m=>m.peerId===peerId&&(!m.deliveryState||m.deliveryState==='sent'));
  const states=socialActions.filter(a=>a.peerId===peerId&&messages.some(m=>m.msgId===a.msgId));
  const pins=messages.filter(m=>states.filter(a=>a.msgId===m.msgId&&a.kind==='pin').sort((a,b)=>b.revision-a.revision||Number(b.active)-Number(a.active))[0]?.active);
  return {success:true,peerId,states,pins};
}
function send(socket, data){const payload=Buffer.from(JSON.stringify(data));const header=Buffer.alloc(payload.length<126?2:payload.length<65536?4:10);header[0]=0x81;if(payload.length<126)header[1]=payload.length;else if(payload.length<65536){header[1]=126;header.writeUInt16BE(payload.length,2);}else{header[1]=127;header.writeBigUInt64BE(BigInt(payload.length),2);}if(!socket.destroyed)socket.write(Buffer.concat([header,payload]));}
function sendLiveStatus(socket){
 const request=liveRequests.get(socket);
 if(request?.id==null||request.revision===statusRevision)return;
 send(socket,{type:'live_updates',id:request.id,events:[{type:'status_updated',data:state}]});
 request.id=null;request.revision=statusRevision;
}
const speech=previewSpeech(process.argv.find(arg=>arg.startsWith('--speech='))?.slice(9));
function broadcast(){statusRevision++;for(const socket of sockets)sendLiveStatus(socket);}
async function html(file,base){let content=await readFile(resolve(base,file),'utf8');const matches=[...content.matchAll(/<!--\s*@include\s+([^\s]+)\s*-->/g)];for(const match of matches)content=content.replace(match[0],await html(match[1],base));return content;}
// --admins: un administrador al que se le quitó el código, otro con él y un contacto que pide código.
// El código 000000 se rechaza; cualquier otro de 6 cifras vale.
const permissions=previewPermissions(people,()=>broadcast(),process.argv.includes('--admins')&&!process.argv.includes('--empty'));
if(process.argv.includes('--requests'))state.pendingPetitions=[
  {requestId:'req-vpn',peerId:people[0].id,peerName:people[0].name,protocolId:'',protocolName:'VPN invitation',notify:true,capability:'vpn',canRemember:true,detail:'Unirte a «Casa» (10.77.0.0/24). Tu IP sería 10.77.0.3.'},
  {requestId:'req-speed',peerId:people[0].id,peerName:people[0].name,protocolId:'',protocolName:'SpeedTest',notify:true,capability:'speedtest',canRemember:true}];
if(call&&process.argv.includes('--requests'))state.pendingPetitions=[{requestId:'req-sound',peerId:people[0].id,peerName:people[0].name,protocolId:'',protocolName:'Sonido del equipo',
  notify:true,capability:'audio.listen',canRemember:true,detail:'Quiere oír lo que suena en este equipo. Tu micrófono no cambia.'},
  {requestId:'req-clip',peerId:people[1].id,peerName:people[1].name,protocolId:'',protocolName:'Portapapeles',notify:true,capability:'clipboard.write',canRemember:true,
    detail:'Quiere que lo que copie en su equipo se pueda pegar en este. Sustituye lo que tengas copiado.'}];
let remoteAdminUntil=0;
const noticePictures=new Map();
const systemServices=[['cron','Tareas programadas','active'],['nginx','Servidor web y proxy inverso','active'],['respaldo','Copia de seguridad nocturna','failed'],['ssh','Servidor OpenSSH','active'],['bluetooth','Bluetooth','inactive']]
  .map(([name,description,active])=>({name:name+'.service',description,active,detail:''}));
const adminContact=certHash=>people.find(p=>p.certHash===certHash);
const server=http.createServer(async(req,res)=>{
 try{
  const url=new URL(req.url,'http://127.0.0.1');const path=url.pathname;
  res.setHeader('Cross-Origin-Opener-Policy','same-origin');res.setHeader('Cross-Origin-Embedder-Policy','require-corp');
  let body={};if(req.method==='POST'){const parts=[];for await(const part of req)parts.push(part);const raw=Buffer.concat(parts);body=path==='/api/app/notice-pictures'?raw:JSON.parse(raw.toString()||'{}');}
  const json=(data,code=200)=>{res.writeHead(code,{'Content-Type':'application/json','Cache-Control':'no-store'});res.end(JSON.stringify(data));};
  if(path==='/api/status')return json(state);
  if(speech(path,req.method,res,json,url.searchParams))return;
  if(path==='/api/chat/disappearing'&&req.method==='POST'){
    const {peerId,seconds}=body;
    if(typeof peerId!=='string'||!peerId||![0,60,3600,86400,604800,2592000].includes(seconds))
      return json({error:'Preferencia de retención no válida.'},400);
    state.disappearingMessages={...state.disappearingMessages,[peerId]:seconds};
    state.chatRetentionRevision=(state.chatRetentionRevision??0)+1;
    broadcast();
    return json({success:true,peerId,seconds,revision:state.chatRetentionRevision});
  }
  if(path==='/api/onboarding'){
    if(req.method==='POST'){
      if(typeof body.sendErrorReports==='boolean') state.preferences.SendErrorReports=body.sendErrorReports;
      if(typeof body.wanDiscovery==='boolean'){
        wanPrivacyPending=false;
        state.discovery.enabled=state.discovery.desiredEnabled=state.discovery.running=body.wanDiscovery;
      }
      broadcast();
    }
    return json({required:false,saved:true,reportingDestination:'https://gato.ovh/logs/post',privacyVersion:1,
      sendErrorReports:state.preferences.SendErrorReports,reportsPending:state.preferences.SendErrorReports===null,
      wanDiscoveryPending:wanPrivacyPending,torDiscoveryPending:false,soloTor:!state.preferences.WanEnabled&&!!state.tor.desiredEnabled});
  }
  if (path === '/api/wan/mobile-data' && req.method === 'POST') {
    state.directNetwork.largeTransfersOverMobileData = body.largeTransfers === true;
    broadcast();
    res.writeHead(204);
    return res.end();
  }
  if ((path === '/api/wan/router-ports' || path === '/api/wan/router-ports/retry') && req.method === 'POST') {
    if (path.endsWith('/retry')) routerPortRetrySucceeded = true;
    else {
      if (!['automatic', 'pcp', 'natpmp', 'upnp', 'disabled'].includes(body.mode))
        return json({ error: 'Método de apertura de puertos desconocido.' }, 400);
      routerPortMode = body.mode;
      routerPortRetrySucceeded = false;
    }
    refreshRouterPorts();
    broadcast();
    res.writeHead(204);
    return res.end();
  }
  if(path==='/api/app/error-reporting'&&req.method==='POST'){
    if(typeof body.enabled!=='boolean') return json({error:'Indica si quieres enviar informes de errores.'},400);
    state.preferences.SendErrorReports=body.enabled;
    broadcast();res.writeHead(204);return res.end();
  }
  if(call&&path==='/api/voice/screen-share/preview'){res.writeHead(200,{'Content-Type':'image/svg+xml','Cache-Control':'no-store'});return res.end(call.thumbnail(url.searchParams.get('source')));}
  const callReply=call?.handle(path,req.method,body);
  if(callReply)return json(callReply);
  if(path==='/api/voice/native-video')return json({local:{available:false,engine:'Vista de prueba',decoderMask:0,hardwareMask:0,decoders:[]},peers:[],streams:[]});
  if(path==='/api/capabilities')return json(caps);
  if(interactive&&path==='/api/profile'){
    if(req.method==='POST'){previewProfile.customName=body.displayName||'';previewProfile.displayName=previewProfile.customName||previewProfile.deviceName;state.node.name=previewProfile.displayName;broadcast();}
    return json(previewProfile);
  }
  if(interactive&&path==='/api/app/preferences'){
    if(req.method==='POST'){
      previewPreferences=body;
      Object.assign(state.presence,{doNotDisturb:body.notifications.doNotDisturb,acceptsNotifications:body.notifications.enabled&&!body.notifications.doNotDisturb});
      broadcast();
    }
    return json({settings:previewPreferences,startupSupported:true,platformHelp:'Vista de demostración: estos cambios solo se guardan en memoria.'});
  }
  if(interactive&&path==='/api/profile/presence'){
    if(req.method==='POST'){
      Object.assign(state.presence,body,{acceptsNotifications:previewPreferences.notifications.enabled&&!body.doNotDisturb});
      previewPreferences.notifications.doNotDisturb=body.doNotDisturb;broadcast();
    }
    return json(state.presence);
  }
  if(path==='/api/app/feedback'){
    if(req.method==='POST'){res.writeHead(202);return res.end();}
    const minutes=count=>Date.now()-count*60000;
    return json({limit:5,errors:!interactive?[]:[
      {id:'preview-web',source:'web',title:'[/index.html] API /api/voice/screen-share: No se pudo iniciar la captura.',at:minutes(3),count:4,
        text:'[/index.html] API /api/voice/screen-share: No se pudo iniciar la captura.\n  > Error: No se pudo iniciar la captura.\n  >     at api (http://127.0.0.1/app.js:687:21)\n  >     at async startScreen (http://127.0.0.1/voice.js:1204:5)'},
      {id:'preview-app',source:'app',title:'Transporte: SocketException (NetworkUnreachable, native 10051)',at:minutes(41),count:1,
        text:'Transporte: SocketException (NetworkUnreachable, native 10051)\n   at System.Net.Sockets.Socket.SendTo(ReadOnlySpan`1 buffer, SocketFlags socketFlags, SocketAddress socketAddress)\n   at QuicPunch.QuicPunch.SendProbeAsync(CancellationToken token)'},
      {id:'preview-crash',source:'crash',title:'QuicNet 1.2.23 (54): System.NullReferenceException',at:minutes(1500),count:1,
        text:'QuicNet 1.2.23 (54): System.NullReferenceException\n   at QuicNet.WindowsNotificationIcon.ShowMenu()\n   at QuicNet.WindowsNotificationIcon.WindowProcedure(IntPtr window, UInt32 message)'}]});
  }
  if(interactive&&path==='/api/notifications/test')return json({sent:false,message:'Vista de demostración: no se envían notificaciones al sistema.',reason:'preview'});
  if(path==='/api/diagnostics/network'&&req.method==='POST'){state.wan.problems=(state.wan.problems||[]).slice(1);return json(state.wan.problems);}
  if(path==='/api/local-network/firewall'){
    if(req.method==='POST')firewallAllowed=true;
    return json([{name:'Private',enabled:'True',defaultInboundAction:'Block',allowInboundRules:'True',appRule:firewallAllowed?'Allow':'None',blocksApp:!firewallAllowed}]);
  }
  if(path==='/api/local-network/invitations')return json([['192.168.1.34','Wi-Fi'],['fe80::1c2a:7bff:fe12:9d04%12','Wi-Fi'],['172.24.96.1','vEthernet (WSL)']]
    .map(([address,network],i)=>({address,network,code:'qlan1.'+'AbCdEf0123456789'.repeat(4)+i})));
  if(path==='/api/vpn/zones/stats')return json(interactive?vpnStats():{zones:[]});
  if(path==='/api/vpn/zones/config'&&interactive){
    const params=new URL(req.url,'http://localhost').searchParams;
    if(req.method==='GET'){const item=vpnWorkspace.zones.find(entry=>entry.zone.id===params.get('id'))||vpnWorkspace.zones[1];return json({file:item.file,path:vpnWorkspace.folder+'\\'+item.file,text:vpnConfig(item),changed:false});}
    return json({kind:'update',id:'games',revision:1,name:'Juegos con amigos',changes:[{level:'change',text:'Los demás podrán abrir en este equipo: icmp, tcp/443 (antes todo).'},{level:'add',text:'Marta, con la IP 10.0.2.13.'},{level:'remove',text:'Luis deja de ser miembro.'},{level:'warn',text:'Redes de este equipo que se comparten: 192.168.1.0/24.'}]});
  }
  if(path==='/api/vpn/zones'){
    if(req.method==='GET')return json(interactive?vpnWorkspace:{...vpnWorkspace,zones:[]});
    const item=vpnWorkspace.zones.find(entry=>entry.zone.id===body.id);
    if(interactive&&item&&body.action==='preferences'){
      item.enabled=body.enabled;item.state=body.enabled?'active':'paused';
      item.connectedMembers=body.enabled?item.zone.members.slice(1).map(m=>m.identity):[];
      item.connectedPeers=item.connectedMembers.length;
      return json({success:true,workspace:vpnWorkspace});
    }
    if(interactive&&item&&body.action==='settings'){
      item.settings=body.settings;if(body.mtu)item.mtu=body.mtu;
      return json({success:true,workspace:vpnWorkspace});
    }
    return json({success:false,error:'La vista de ejemplo no modifica zonas.'},409);
  }
  if(path==='/api/virtual-disk/mounts')return json({autoSupported:true,connectedPeers:[],mounts:[]});
  if(interactive&&path==='/api/virtual-disk/operation'){
    const request=body.request||{};
    if(request.operation==='shares')return json({success:true,canExplore:false,shares:[{id:'preview-documents',name:'Documentos de ejemplo',root:'Carpeta de demostración',recipient:people[0].certHash,writable:true,allowDelete:false}]});
    if(request.operation==='audit')return json({success:true,entries:[]});
    if(request.operation==='list'){
      if(request.path==='No disponible')return json({success:false,error:'Esta carpeta ya no está disponible. Puedes seguir usando la ubicación anterior.',code:'NotFound'});
      return json({success:true,entries:request.path?[]:[{name:'Notas',path:'Notas',directory:true},{name:'No disponible',path:'No disponible',directory:true}],more:false});
    }
    return json({success:false,error:'Esta vista solo utiliza carpetas de ejemplo.'},400);
  }
  if(interactive&&path==='/api/virtual-disk/mount')return json({success:false,error:'No se puede montar esta carpeta de ejemplo. Puedes explorar sus archivos en esta vista.'},409);
  if(interactive&&path.startsWith('/watch/api/')){
    if(path.endsWith('/status'))return json(watchState);
    if(path.endsWith('/room/create')){
      const peers=watchState.peers.filter(p=>(body.peerIds||[]).includes(p.peerId));
      watchState.room={roomId:'preview-room',name:body.name,isOwner:true,myRole:'Owner',media:null,participants:[{peerId:watchState.local.peerId},...peers]};
      watchState.peers.forEach(p=>p.inRoom=peers.includes(p));return json(watchState);
    }
    if(path.endsWith('/room/leave')){watchState.room=null;watchState.peers.forEach(p=>p.inRoom=false);return json(watchState);}
    if(path.endsWith('/permission')){const peer=watchState.peers.find(p=>p.peerId===body.peerId);if(peer)peer.role=body.role;return json({success:true});}
    if(path.endsWith('/media/select-path'))return json({success:false,error:'No se encuentra el vídeo. Revisa la ruta y elige un archivo disponible en este dispositivo.'},404);
    if(path.endsWith('/token/connect'))return json({success:false,error:'Este código de invitación no es válido. Pide un código nuevo al contacto y vuelve a intentarlo.'},400);
    if(path.endsWith('/peer/connect')){const peer=watchState.peers.find(p=>p.peerId===body.peerId);if(peer)peer.connected=true;return json({success:true});}
    return json({success:true});
  }
  if(path==='/api/connection-mode') {
    if(!['wan','tor','both'].includes(body.mode)) return json({success:false,error:'Modo no válido'},400);
    const wan=body.mode!=='tor',tor=body.mode!=='wan';
    const previous=state.connectionMode;
    const phase=!tor&&previous?.phase==='applying'&&previous.target!=='wan'?'canceling-tor':'applying';
    const transition={id:(previous?.id ?? 0)+1,target:body.mode,phase};
    state.connectionMode=transition;
    Object.assign(state.wan,{desiredEnabled:wan,enabled:wan});
    Object.assign(state.tor,{desiredEnabled:tor,enabled:tor,lastError:'',bootstrapProgress:tor?(state.tor.isStarted?100:30):0});
    if(!wan)Object.assign(state.wan,{isStarted:false,running:false});
    if(!tor)Object.assign(state.tor,{isStarted:false,running:false});
    refreshRouterPorts();
    broadcast();
    setTimeout(()=>{
      if(state.connectionMode!==transition)return;
      if(tor&&failFirstTorMode){
        failFirstTorMode=false;
        state.tor.lastError='Tor no disponible en esta prueba';
        state.connectionMode={...transition,phase:'failed',error:state.tor.lastError};
      } else {
        Object.assign(state.wan,{isStarted:wan,running:wan});
        Object.assign(state.tor,{isStarted:tor,running:tor,bootstrapProgress:tor?100:0});
        state.node.wanToken=wan?'PREVIEW-INVITATION-NOT-A-REAL-TOKEN':'';
        state.node.torToken=tor?'PREVIEW-TOR-INVITATION-NOT-A-REAL-TOKEN':'';
        state.connectionMode={...transition,phase:'ready'};
      }
      refreshRouterPorts();
      broadcast();
    },tor&&!state.tor.isStarted?torModeDelay:200);
    return json(transition,202);
  }
  if(path==='/api/connect-token')return json({success:false,error:'Esta vista de prueba no conecta dispositivos reales.'},400);
  if(path==='/api/connect-peer'&&body.protocol==='chat'){
    if(body.peerId!==people[0].id)return json({success:false,error:'Este contacto de prueba está desconectado.'},409);
    setTimeout(()=>{state.activeChats=[{peerId:body.peerId}];broadcast();},500);
    return json({success:true});
  }
  if(path==='/api/chat/previews'){
    const ids=new Set(url.searchParams.get('peers')?.split(','));
    const latest=new Map();
    for(const m of state.chatMessages)if(ids.has(m.peerId)&&(!m.expiresAtUnixMs||m.expiresAtUnixMs>Date.now())){
      const last=latest.get(m.peerId);
      if(!last||m.timestampMs>=last.timestampMs)latest.set(m.peerId,m);
    }
    return json({messages:[...latest.values()],nextBefore:null});
  }
  if(path==='/api/chat/messages')return json({messages:state.chatMessages.filter(m=>m.peerId===url.searchParams.get('peerId')),nextBefore:null});
  if(path==='/api/chat/read'&&req.method==='POST'){
    for(const message of state.chatMessages)
      if(message.peerId===body.peerId&&!message.isMe&&body.msgIds.includes(message.msgId))message.isRead=true;
    return json({success:true});
  }
  if(path==='/api/chat/draft'){
    const peerId=url.searchParams.get('peerId');
    const current=chatDrafts.get(peerId)??{text:'',revision:null};
    if(req.method!=='POST'||body.revision!==current.revision)return json(current);
    const saved={text:body.text,revision:body.nextRevision};
    chatDrafts.set(peerId,saved);
    return json(saved);
  }
  if(path==='/api/chat/message'){const message=state.chatMessages.find(m=>m.peerId===url.searchParams.get('peerId')&&m.msgId===url.searchParams.get('msgId'));return message?json({success:true,message}):json({success:false,error:'Mensaje no disponible'},404);}
  if(path==='/api/chat/interactions'){
    if(req.method==='GET')return json(socialSnapshot(url.searchParams.get('peerId')));
    const message=state.chatMessages.find(m=>m.peerId===body.peerId&&m.msgId===body.msgId);
    if(!message||message.deliveryState&&message.deliveryState!=='sent')return json({success:false,error:'Mensaje no disponible'},409);
    const action={...body,mine:true,revision:Math.max(Date.now(),...socialActions.map(a=>a.revision+1))};
    const existing=socialActions.find(a=>a.peerId===body.peerId&&a.msgId===body.msgId&&a.kind===body.kind&&a.key===body.key&&a.mine);
    if(existing)Object.assign(existing,action);else socialActions.push(action);
    for(const socket of sockets)send(socket,{type:'chat_social_changed',data:{peerId:body.peerId}});
    return json(socialSnapshot(body.peerId));
  }
  if(path==='/api/chat/outbox'){
    let message=state.chatMessages.find(m=>m.peerId===body.peerId&&m.msgId===body.msgId);
    if(!message){message={...body,sender:'Tú',isMe:true,isConfirmed:false,time:'12:00',timestampMs:Date.now(),deliveryState:'pending'};state.chatMessages.push(message);}
    for(const socket of sockets)send(socket,{type:'chat_msg',data:message});
    json({success:true,message});
    if(state.activeChats.some(c=>c.peerId===body.peerId))setTimeout(()=>{
      if(!state.chatMessages.includes(message))return;
      message.deliveryState='sent';message.isConfirmed=true;for(const socket of sockets)send(socket,{type:'chat_msg',data:message});
    },250);
    return;
  }
  if(path==='/api/chat/message/delete'){
    const message=state.chatMessages.find(m=>m.peerId===body.peerId&&m.msgId===body.msgId);
    if(body.pendingOnly&&message?.deliveryState==='sent')return json({success:false,error:'El mensaje ya se ha enviado.'},409);
    state.chatMessages=state.chatMessages.filter(m=>m.peerId!==body.peerId||m.msgId!==body.msgId);
    for(const socket of sockets)send(socket,{type:'chat_message_deleted',data:{peerId:body.peerId,msgId:body.msgId}});
    return json({success:true});
  }
  if(path==='/api/app/notice-pictures'){
    if(url.searchParams.has('preview')){res.writeHead(200,{'Content-Type':'image/png'});return res.end(noticePictures.get(url.searchParams.get('preview'))?.body);}
    if(req.method!=='POST')return json(Object.fromEntries([...noticePictures].map(([id,picture])=>[id,picture.version])));
    noticePictures.set(url.searchParams.get('peer'),{version:url.searchParams.get('v'),body});res.writeHead(204);return res.end();
  }
  if(path==='/api/chat-send'){
    if(!state.activeChats.some(c=>c.peerId===body.peerId))return json({success:false,error:'Contacto de prueba desconectado.'},409);
    const message={peerId:body.peerId,msgId:String(Date.now()),message:body.message,sender:'Tú',isMe:true,isConfirmed:true,time:'12:00'};
    state.chatMessages.push(message);for(const socket of sockets)send(socket,{type:'chat_msg',data:message});
    return json({success:true,msgId:message.msgId});
  }
  if(permissions.handle(path,req.method,body,json))return;
  if(path.startsWith('/api/admin-2fa/')&&req.method==='POST'){
    const peer=adminContact(body.certHash),action=path.slice('/api/admin-2fa/'.length);
    if(!peer)return json({success:false,error:'Contacto no disponible'},404);
    if(action==='setup'){
      const own=(body.secret||'').replace(/[\s-]/g,'').toUpperCase(),secret=own||'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP';
      if(!/^[A-Z2-7]{16,64}$/.test(secret))return json({success:false,error:`La clave es demasiado corta: tiene ${secret.length} caracteres y necesita al menos 16.`},400);
      return json({success:true,secret,device:'Mi portátil',account:peer.name,
        uri:'otpauth://totp/QuicNet%20%28Mi%20port%C3%A1til%29:'+encodeURIComponent(peer.name)+'?secret='+secret+'&issuer=QuicNet%20%28Mi%20port%C3%A1til%29'});
    }
    if(action==='close'){if(peer.verification)peer.verification.activeUntilUtc=null;broadcast();return json({success:true});}
    if(body.code==='000000')return json({success:false,error:'El código no es correcto. Comprueba la hora de los dos dispositivos.'},403);
    if(action==='confirm'){
      peer.verification={configured:true,durationMinutes:body.minutes,recoveryCodesLeft:8,activeUntilUtc:null,scope:body.scope||'address'};permissions.waive(peer,false);
      return json({success:true,recoveryCodes:['K7Q2M-9TRXA','PF4HD-2NWCE','Z8VBL-6JYQS','3GTMA-RX5KD','HW9CF-4PNEB','QD2JX-7LMVG','5SYRT-KA8HZ','NB6EW-3CQFP']});
    }
    if(action==='configure'){Object.assign(peer.verification,{durationMinutes:body.minutes,scope:body.scope});broadcast();return json({success:true});}
    delete peer.verification;permissions.waive(peer,body.waive===true);return json({success:true});
  }
  if(path==='/api/admin-access'&&req.method==='POST'){
    const protectedPeer=process.argv.includes('--admins')&&body.peerId===people[0].id;
    let result=null;
    if(body.action==='unlock'){result=body.code==='000000'?'WrongCode':'Unlocked';if(result==='Unlocked')remoteAdminUntil=Date.now()+3600000;}
    if(body.action==='lock')remoteAdminUntil=0;
    return json({success:true,supported:true,level:protectedPeer?'protected':'none',result,activeSeconds:Math.max(0,Math.round((remoteAdminUntil-Date.now())/1000)),
      retrySeconds:0,attemptsLeft:4,durationMinutes:60,usedRecoveryCode:false});
  }
  if(path==='/api/system-admin'&&req.method==='POST'){
    const reply=(result,more)=>json({success:true,supported:true,reply:{result,...more}}),locked=process.argv.includes('--admins')&&body.peerId===people[0].id&&remoteAdminUntil<Date.now();
    if(body.peerId!==people[0].id)return reply('ok',{access:{view:'deny',manage:'deny',operations:['status'],services:[]}});
    if(body.operation==='access')return reply('ok',{access:{view:locked?'code':'allow',manage:locked?'code':'allow',
      operations:['status','services','service','logs','service.start','service.stop','service.restart','power.reboot'],services:['nginx.service','respaldo.service']}});
    if(locked)return reply('code');
    if(body.operation==='status')return reply('ok',{status:{host:'servidor',system:'Ubuntu 26.04 LTS',version:'1.2.30',architecture:'x64',processors:4,uptimeSeconds:1036800,load:[0.42,0.3,0.2],
      memoryTotal:8589934592,memoryAvailable:5368709120,disks:[{mount:'/',total:107374182400,free:6442450944},{mount:'/datos',total:2199023255552,free:1319413953331}],restartNeeded:true,nodeUptimeSeconds:86400,problems:[]}});
    if(body.operation==='services')return reply('ok',{services:systemServices});
    if(body.operation==='logs')return reply('ok',{lines:Array.from({length:30},(_,i)=>`2027-01-01T10:${String(i).padStart(2,'0')}:00 servidor ${body.target.replace('.service','')}[812]: línea ${i+1} del registro`)});
    const service=systemServices.find(item=>item.name===body.target);
    if(service)service.active=body.operation==='service.stop'?'inactive':'active';
    return reply('ok');
  }
  if(path==='/api/peer/trust'){const peer=state.peers.find(p=>p.id===body.peerId);if(peer){peer.isTrusted=body.trust;if(!body.trust)state.preferences.ReviewedUntrustedPeers=[...new Set([...(state.preferences.ReviewedUntrustedPeers||[]),peer.certHash])];}broadcast();return json({success:true});}
  if(path==='/api/chat/history')return json({messages:[],disappearingSeconds:0});
  if(path==='/api/voice/devices')return json({inputs:[{id:'default',name:'Micrófono predeterminado'}],outputs:[{id:'default',name:'Altavoces predeterminados'}],backend:'Vista de prueba'});
  if(path==='/api/voice/outgoing')return json([]);
  if(path==='/api/diagnostics/connection'){
    const at=seconds=>new Date(Date.now()-seconds*1000).toISOString();
    const stage=(title,status,detail)=>({title,status,detail});
    return json({name:'Contacto de ejemplo',state:'failing',summary:'Se queda en «Recibir respuesta».',
      stages:[stage('Tu red','ok','Sale a internet; el router cambia de puerto según el destino.'),stage('Localizar el equipo','ok','Publicó su presencia hace 40 s.'),
        stage('Recibir respuesta','failed','6 rondas de saludos sin respuesta.'),stage('Acordar la conexión','pending','Sin llegar a esta etapa.'),
        stage('Abrir el camino de datos','pending','Sin llegar a esta etapa.'),stage('Canal cifrado','pending','Sin llegar a esta etapa.')],
      causes:[{title:'Los dos routers cambian de puerto',why:'Es un NAT simétrico en ambos lados: cada uno saluda a un puerto que el otro ya no usa.',action:'Abre un puerto en uno de los dos routers, usa IPv6 si ambos lo tienen o conectad por Tor.',likelihood:'Muy probable'},
        {title:'Está en línea, pero los paquetes no llegan',why:'Ha publicado su presencia hace nada: algo entre los dos descarta el UDP.',action:'Permitid QuicNet en el cortafuegos de los dos equipos y probad desde otra red; como alternativa, Tor.',likelihood:'Probable'}],
      facts:['Puerto UDP de este equipo: 51820','Dirección pública según STUN: 203.0.113.24:40112','Tu router: cambia de puerto (NAT simétrico)','Apertura de puertos del router: el router no la ofrece','Servidores de descubrimiento conectados: 4','Direcciones suyas conocidas: 2','Su router: cambia de puerto'],
      log:[{utc:at(3),text:'Saludos enviados: 198.51.100.7 · 4 puerto(s)'},{utc:at(40),text:'Publicó su presencia: 2 candidato(s) públicos'}]});
  }
  if(path==='/api/voice/virtual-devices/support')return json({receiver:true,cameraError:null,microphoneError:null});
  if(path==='/api/voice/virtual-devices')return json({revision:0,session:null});
  if(path==='/api/voice/outgoing-tone'){
    if(typeof body.enabled==='boolean')previewOutgoingTone=body.enabled;
    return json({enabled:previewOutgoingTone,played:false});
  }
  if(path==='/api/voice/state')return json({activeCalls:[],isMuted:false,isDeafened:false,volume:1,backendName:'Vista de prueba'});
  if(path==='/api/voice/codec-settings')return json({bitrate:96000,requestedBitrate:96000});
  if(path==='/api/voice/screen-share/capabilities')return json({available:false,supported:false,reason:'Vista de prueba',codecs:[]});
  if(path==='/api/speedtest/status')return json({activeTests:[],history:[]});
  if(path==='/watch/api/status')return json({local:{name:'Mi portátil · Vista de prueba',token:state.node.wanToken},peers:[],room:null});
  if(path.startsWith('/api/')||path.startsWith('/watch/api/'))return json({success:true,items:[],messages:[],sources:[],codecs:[]});
  const watch=path.startsWith('/watch/');const base=watch&&path!=='/watch/diagnostics.js'?watchRoot:root;
  let file=watch?path.slice(7):path.slice(1);
  if(!file||['index.html','chat.html','call.html','voice.html','vpn.html','speedtest.html','watch.html','virtual-disk.html','settings.html'].includes(file))file='index.html';
  const absolute=resolve(base,file);if(!absolute.startsWith(resolve(base)+sep))return json({error:'Not found'},404);
  let data=extname(file)==='.html'?await html(file,base):await readFile(absolute);
  if(extname(file)==='.html'){data=data.replace('__QUICWATCH_CSRF__','preview').replace('</head>',`<script>window.__qp_csrf='preview';window.__qp_capabilities=${JSON.stringify(caps)};</script></head>`);}
  res.writeHead(200,{'Content-Type':({'.html':'text/html; charset=utf-8','.css':'text/css','.js':'application/javascript','.json':'application/json','.svg':'image/svg+xml','.png':'image/png','.ico':'image/x-icon','.mjs':'application/javascript','.wasm':'application/wasm','.woff2':'font/woff2'})[extname(file)]||'application/octet-stream','Cache-Control':'no-store'});res.end(data);
 }catch(error){res.writeHead(500,{'Content-Type':'text/plain'});res.end(error.message);}
});
server.on('upgrade',(req,socket)=>{
 const key=req.headers['sec-websocket-key'];if(!key)return socket.end();
 const accept=createHash('sha1').update(key+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
 socket.write('HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: '+accept+'\r\n\r\n');
 if(req.url.startsWith('/watch/'))send(socket,{type:'status',data:interactive?watchState:{local:{name:state.node.name,token:state.node.wanToken},peers:[],room:null}});
 else{sockets.add(socket);liveRequests.set(socket,{id:null,revision:-1});if(call)setTimeout(()=>{for(const [type,data] of call.welcome())send(socket,{type,data});},700);}
 let pending=Buffer.alloc(0);
 socket.on('data',chunk=>{
  pending=Buffer.concat([pending,chunk]);
  while(pending.length>=2){
   const opcode=pending[0]&15, masked=!!(pending[1]&128);let length=pending[1]&127, offset=2;
   if(length===126){if(pending.length<4)return;length=pending.readUInt16BE(2);offset=4;}
   if(length===127){socket.destroy();return;}
   const maskOffset=offset;if(masked)offset+=4;if(pending.length<offset+length)return;
   const payload=Buffer.from(pending.subarray(offset,offset+length));
   if(masked)for(let i=0;i<length;i++)payload[i]^=pending[maskOffset+i%4];
   pending=pending.subarray(offset+length);
   if(opcode===8){socket.end(Buffer.from([0x88,0]));return;}
   if(opcode!==1)continue;
   try{const message=JSON.parse(payload.toString());
    if(message.type==='sync'||message.type==='get_status')send(socket,{type:'status_updated',data:state});
    const live=liveRequests.get(socket);
    if(live&&message.type==='live_request'){
     live.id=message.id;if(message.refresh)live.revision=-1;sendLiveStatus(socket);
    }
    if(live&&message.type==='live_pause')live.id=null;
    if(message.type==='request')send(socket,{type:'response',id:message.id,success:message.command==='status.get',data:message.command==='status.get'?state:null,error:'Comando no disponible en esta vista de prueba.'});
   }catch{}
  }
 });
 const remove=()=>{sockets.delete(socket);liveRequests.delete(socket);};
 socket.on('error',remove);socket.on('close',remove);
});
server.listen(port,'127.0.0.1',()=>console.log(`QuicNet fixture preview: http://127.0.0.1:${server.address().port}/`));
setInterval(broadcast,10000).unref();

// Stop fixture servers even if an assertion or browser route aborts the parent test.
if (process.send) process.once('disconnect', () => process.exit(0));
