#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include <pthread.h>
#include <unistd.h>

typedef struct qp_context qp_context;
typedef struct qp_stream qp_stream;
extern qp_context* qp_create_v2(const unsigned char*, unsigned, const unsigned char*, unsigned, int, int);
extern int qp_binding(qp_context*, unsigned char*);
extern int qp_authorize(qp_context*);
extern int qp_listen(qp_context*, unsigned short);
extern int qp_connect(qp_context*, const char*, unsigned short, unsigned short, const char*);
extern int qp_public_key_hash(const unsigned char*, unsigned, unsigned char*);
extern int qp_get_peer_certificate(qp_context*, unsigned char*, int);
extern int qp_is_stopped(qp_context*);
extern int qp_wait_connected(qp_context*, int);
extern qp_stream* qp_open_stream(qp_context*, int);
extern qp_stream* qp_accept_stream(qp_context*, int);
extern int qp_stream_write(qp_stream*, const unsigned char*, int);
extern int qp_stream_read(qp_stream*, unsigned char*, int, int);
extern uint64_t qp_stream_id(qp_stream*);
extern int qp_stream_set_priority(qp_stream*, unsigned short);
extern unsigned short qp_stream_get_priority(qp_stream*);
extern int qp_stream_flush(qp_stream*, int);
extern void qp_stream_complete(qp_stream*);
extern int qp_stream_writes_closed(qp_stream*);
extern void qp_stream_abort(qp_stream*, uint64_t);
extern void qp_stream_close(qp_stream*);
extern void qp_close(qp_context*);
extern int qp_send_datagram(qp_context*, const unsigned char*, int);
extern int qp_receive_datagram(qp_context*, unsigned char*, int, int);
extern int qp_datagram_state(qp_context*);
extern int qp_get_address(qp_context*, int, char*, int, unsigned short*);
extern int qp_get_tls(qp_context*, char*, int, unsigned short*);
extern uint32_t qp_get_tls_group(qp_context*);
extern int qp_get_stats(qp_context*, uint64_t*, int);

extern int qp_keygen(int,unsigned char*,int);
extern int qp_issue(const unsigned char*,int,const unsigned char*,int,int,unsigned,unsigned char*,int);
extern int qp_device_pfx(const unsigned char*,int,const unsigned char*,int,unsigned char*,int);
static int credential(unsigned char* der,int* dn,unsigned char* pfx) {
    unsigned char root[16384], device[16384];
    int rn=qp_keygen(0,root,sizeof(root)), kn=qp_keygen(0,device,sizeof(device));
    *dn=qp_issue(root,rn,device,kn,3,1,der,16384);
    int pn=qp_device_pfx(der,*dn,device,kn,pfx,32768);
    explicit_bzero(root,sizeof(root)); explicit_bzero(device,sizeof(device));
    return pn;
}

int main(int argc, char** argv) {
    const char* loopback = getenv("QP_TEST_IPV6") ? "::1" : "127.0.0.1";
    unsigned char pfx[32768], other[32768], der[16384], other_der[16384];
    int der_length, other_length;
    int pfx_length=credential(der,&der_length,pfx);
    int intruder_length=credential(other_der,&other_length,other);
    if (!pfx_length || !intruder_length) return 3;
    unsigned char hash[32];
    if (!qp_public_key_hash(der, der_length, hash)) return 3;
    if (argc>1 && strcmp(argv[1],"mismatch")==0 && !qp_public_key_hash(other_der,other_length,hash)) return 3;
    qp_context* server = qp_create_v2(pfx, pfx_length, hash, sizeof(hash), 1, 1);
    qp_context* client = qp_create_v2(pfx, pfx_length, hash, sizeof(hash), 0, 1);
    if (!server || !client) { fprintf(stderr, "create failed\n"); return 4; }
    int status = qp_listen(server, 44777);
    fprintf(stderr, "listen: 0x%x\n", status);
    if (status != 0) return 5;
    if (argc>1 && strcmp(argv[1],"intruder")==0) {
        qp_context* intruder = qp_create_v2(other,intruder_length,hash,sizeof(hash),0,1);
        if (!intruder || qp_connect(intruder, loopback, 44777, 44889, "cloudflare-quic.com") != 0) return 25;
        // In TLS 1.3 the client finishes before the server checks its certificate,
        // so the intruder may see CONNECTED; the server must still reject and close it.
        for (int i = 0; i < 100 && !qp_is_stopped(intruder); ++i) usleep(100 * 1000);
        fprintf(stderr, "intruder closed by server: %d\n", qp_is_stopped(intruder));
        if (!qp_is_stopped(intruder) || qp_wait_connected(server, 100) == 0) return 26;
        qp_close(intruder);
        explicit_bzero(other,sizeof(other));
        if (qp_is_stopped(server)) return 27;
        puts("PASS intruder rejected without blocking the listener");
    }
    status = qp_connect(client, loopback, 44777, 44888, "cloudflare-quic.com");
    fprintf(stderr, "connect start: 0x%x\n", status);
    if (status != 0) return 6;
    int server_status = -3, client_status = -3;
    // A rejected server certificate fails the client while the server keeps listening.
    for (int i = 0; i < 100 && (client_status == -3 || (client_status == 0 && server_status == -3)); ++i) {
        if (server_status == -3) server_status = qp_wait_connected(server, 100);
        if (client_status == -3) client_status = qp_wait_connected(client, 100);
    }
    fprintf(stderr, "TLS: server 0x%x, client 0x%x\n", server_status, client_status);
    if (server_status != 0 || client_status != 0) return 7;
    char address[64] = {0}; unsigned short endpoint_port = 0;
    if (!qp_get_address(client, 1, address, sizeof(address), &endpoint_port) ||
        strcmp(address, loopback) != 0 || endpoint_port != 44777) return 14;
    char alpn[32] = {0}; unsigned short cipher = 0;
    if (!qp_get_tls(client, alpn, sizeof(alpn), &cipher) || strcmp(alpn, "quicnet/2") != 0 || cipher == 0) return 20;
    uint32_t client_group = qp_get_tls_group(client), server_group = qp_get_tls_group(server);
    fprintf(stderr, "TLS groups: client %u, server %u\n", client_group, server_group);
    if (client_group != 4588 || server_group != 4588) return 24;
    unsigned char a[32], b[32];
    if (!qp_binding(server,a) || !qp_binding(client,b) || memcmp(a,b,32) ||
        !qp_authorize(server) || !qp_authorize(client) || qp_binding(client,a)) return 29;
    unsigned char peer_der[16384];
    int peer_length = qp_get_peer_certificate(server, peer_der, sizeof(peer_der));
    if (peer_length != (int)der_length || memcmp(peer_der, der, der_length) != 0) return 28;
    uint64_t stats[21] = {0};
    if (!qp_get_stats(client, stats, 21) || stats[4] < 1200 || stats[20] != 1) return 21;
    if (!qp_get_stats(server, stats, 21) || stats[20] != 1) return 29;
    fprintf(stderr, "BBR configured before handshake on client and server.\n");
    qp_stream* outbound = qp_open_stream(client, 1);
    if (!outbound) { fprintf(stderr, "open stream failed\n"); return 8; }
    if (!qp_stream_set_priority(outbound, 0xff00) || qp_stream_get_priority(outbound) != 0xff00) return 22;
    unsigned char payload[] = { 'Q', 'P' };
    status = qp_stream_write(outbound, payload, 2);
    fprintf(stderr, "send: %d\n", status);
    if (status != 2) return 9;
    status = -3;
    for (int i = 0; i < 100 && status == -3; ++i) status = qp_stream_flush(outbound, 100);
    if (status != 0) return 23;
    qp_stream* inbound = NULL;
    for (int i = 0; i < 100 && !inbound; ++i) inbound = qp_accept_stream(server, 100);
    if (!inbound) { fprintf(stderr, "accept stream timed out\n"); return 10; }
    unsigned char received[2];
    int count = -3;
    for (int i = 0; i < 100 && count == -3; ++i) count = qp_stream_read(inbound, received, 2, 100);
    fprintf(stderr, "receive: %d\n", count);
    if (count != 2 || memcmp(received, payload, 2) != 0) return 11;
    unsigned char response[] = { 'O', 'K' };
    if (qp_stream_write(inbound, response, 2) != 2) return 15;
    count = -3;
    for (int i = 0; i < 100 && count == -3; ++i)
        count = qp_stream_read(outbound, received, 2, 100);
    if (count != 2 || memcmp(received, response, 2) != 0) return 16;
    qp_stream_complete(outbound);
    int closed = 0;
    for (int i = 0; i < 500 && closed == 0; ++i) { closed = qp_stream_writes_closed(outbound); usleep(10000); }
    if (closed != 1) return 30;
    qp_stream* server_outbound = qp_open_stream(server, 1);
    if (!server_outbound || qp_stream_write(server_outbound, payload, 2) != 2) return 17;
    qp_stream* client_inbound = NULL;
    for (int i = 0; i < 100 && !client_inbound; ++i)
        client_inbound = qp_accept_stream(client, 100);
    if (!client_inbound || qp_stream_id(client_inbound) == qp_stream_id(outbound)) return 18;
    count = -3;
    for (int i = 0; i < 100 && count == -3; ++i)
        count = qp_stream_read(client_inbound, received, 2, 100);
    if (count != 2 || memcmp(received, payload, 2) != 0) return 19;
    int max_datagram = qp_datagram_state(client);
    fprintf(stderr, "datagrams: max %d\n", max_datagram);
    if (max_datagram < 2 || qp_send_datagram(client, payload, 2) != 2) return 12;
    count = -3;
    for (int i = 0; i < 100 && count == -3; ++i)
        count = qp_receive_datagram(server, received, 2, 100);
    if (count != 2 || memcmp(received, payload, 2) != 0) return 13;
    qp_stream_close(inbound);
    qp_stream_close(outbound);
    qp_stream_abort(server_outbound, 0x4D454449);
    qp_stream_close(server_outbound);
    qp_stream_close(client_inbound);
    qp_close(client);
    qp_close(server);
    explicit_bzero(pfx,sizeof(pfx)); explicit_bzero(other,sizeof(other));
    puts("PASS native MsQuic loopback");
    return 0;
}
