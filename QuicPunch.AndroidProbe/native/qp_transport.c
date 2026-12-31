#define QUIC_API_ENABLE_PREVIEW_FEATURES
#include <msquic.h>
#include <openssl/evp.h>
#include <openssl/x509.h>
#include "qp_platform.h"
#include <stdlib.h>
#include <string.h>


#include <time.h>
#include <errno.h>
#include "qp_datagram_queue.h"
#include "qp_identity.h"


#if defined(__ANDROID__)
#include <android/log.h>
#define QERROR(...) __android_log_print(ANDROID_LOG_WARN, "qp_transport", __VA_ARGS__)
#else
#include <stdio.h>
#define QERROR(...) fprintf(stderr, __VA_ARGS__), fputc('\n', stderr)
#endif
#if defined(QP_TRANSPORT_TRACE) && defined(__ANDROID__)
#include <android/log.h>
#define QLOG(...) __android_log_print(ANDROID_LOG_INFO, "qp_transport", __VA_ARGS__)
#elif defined(QP_TRANSPORT_TRACE)
#include <stdio.h>
#define QLOG(...) fprintf(stderr, __VA_ARGS__), fputc('\n', stderr)
#else
#define QLOG(...) ((void)0)
#endif

static struct timespec deadline_ms(int ms) {
    struct timespec t;
    timespec_get(&t, TIME_UTC);
    t.tv_nsec += (long)(ms % 1000) * 1000000L;
    t.tv_sec += ms / 1000 + t.tv_nsec / 1000000000L;
    t.tv_nsec %= 1000000000L;
    return t;
}

#define QP_PENDING_HANDSHAKES 32
typedef struct qp_stream qp_stream;
typedef struct qp_context qp_context;
static const QUIC_API_TABLE* process_api;
// Called once by the managed bridge before opening registrations/bindings.
// This reports the requested policy, not whether an XDP driver owns the path.
QP_EXPORT int qp_initialize(int request_xdp) {
    const QUIC_API_TABLE* api = NULL;
    if (QUIC_FAILED(MsQuicOpen2(&api))) return 0;
    // Keep one API reference for the process. Closing the last reference here
    // would discard global policy before the first registration is opened.
#ifdef _WIN32
    const QUIC_API_TABLE* previous = (const QUIC_API_TABLE*)InterlockedCompareExchangePointer(
        (PVOID volatile*)&process_api, (PVOID)api, NULL);
    if (previous) { MsQuicClose(api); api = previous; }
#else
    const QUIC_API_TABLE* previous = NULL;
    if (!__atomic_compare_exchange_n(&process_api, &previous, api, 0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        MsQuicClose(api); api = previous;
    }
#endif
    QUIC_SETTINGS settings = {0};
    settings.IsSet.XdpEnabled = TRUE;
    settings.XdpEnabled = request_xdp != 0;
    int enabled = 0;
    if (QUIC_SUCCEEDED(api->SetParam(NULL, QUIC_PARAM_GLOBAL_SETTINGS, sizeof(settings), &settings))) {
        uint32_t length = sizeof(settings);
        if (QUIC_SUCCEEDED(api->GetParam(NULL, QUIC_PARAM_GLOBAL_SETTINGS, &length, &settings)))
            enabled = settings.XdpEnabled;
    }
    return enabled;
}
typedef struct qp_chunk { struct qp_chunk* next; size_t size, offset; unsigned char data[]; } qp_chunk;
typedef struct qp_send { QUIC_BUFFER buffer; unsigned char data[]; } qp_send;
typedef void (*qp_notify)(void* state);

typedef struct qp_signal {
    qp_notify notify;
    void* state;
} qp_signal;

// The caller holds the object's mutex. Unregistering waits for any callback
// already running, so managed code can then release the callback's state.
static void signal_waiter(const qp_signal* signal) {
    if (signal->notify) signal->notify(signal->state);
}

struct qp_stream {
    qp_context* owner;
    HQUIC handle;
    pthread_mutex_t mutex;
    pthread_cond_t condition;
    qp_signal read_signal, write_signal;
    int read_error, send_blocked;
    qp_chunk *head, *tail;
    size_t buffered_bytes;
    size_t pending_send_bytes;
    qp_stream* next;
    int eof, stopped, started, start_status, writes_closed, send_shutdown_complete, receive_paused;
    // released: the application let go of it. finished: MsQuic will not use it again. The second of the two frees it.
    int released, closing, finished;
    uint64_t id;
    int bidi, can_write;
};
struct qp_context {
    const QUIC_API_TABLE* api;
    HQUIC registration, configuration, listener, connection;
    pthread_mutex_t mutex;
    pthread_cond_t condition;
    qp_signal connection_signal;
    qp_signal datagram_signal, path_signal;
    uint64_t path_revision, migration_generation;
    qp_stream *streams_head, *streams_tail;
    int open_streams, closing_streams;
    // Handshakes that are not the session yet. Their callbacks use this context, so it outlives them.
    HQUIC pending[QP_PENDING_HANDSHAKES];
    int pending_count, handshakes;
    qp_datagram_queue datagrams;
    size_t pending_datagram_bytes, buffer_bytes;
    int scope, authorized, masked, local_only;
    unsigned char mask[32];
    unsigned char binding[32];
    unsigned char expected_hash[32];
    // DER of the certificate that passed pinning, and the handshake it belongs to.
    unsigned char* peer_cert;
    int peer_cert_length;
    HQUIC validated;
    HQUIC datagram_state_owner;
    int server, connected, stopped, error, datagram_send_enabled;
    unsigned short max_datagram_length;
    unsigned short negotiated_cipher;
    uint32_t negotiated_group;
    char negotiated_alpn[32];
};

// Every registration starts its own worker threads. All connections share one while there is any.
#ifdef _WIN32
static SRWLOCK registration_mutex = SRWLOCK_INIT;
#define REGISTRATION_LOCK() AcquireSRWLockExclusive(&registration_mutex)
#define REGISTRATION_UNLOCK() ReleaseSRWLockExclusive(&registration_mutex)
#else
static pthread_mutex_t registration_mutex = PTHREAD_MUTEX_INITIALIZER;
#define REGISTRATION_LOCK() pthread_mutex_lock(&registration_mutex)
#define REGISTRATION_UNLOCK() pthread_mutex_unlock(&registration_mutex)
#endif
static HQUIC shared_registration;
static unsigned registration_users;

static HQUIC acquire_registration(const QUIC_API_TABLE* api) {
    REGISTRATION_LOCK();
    if (!shared_registration) {
        QUIC_REGISTRATION_CONFIG config = { "quicpunch", QUIC_EXECUTION_PROFILE_LOW_LATENCY };
        if (QUIC_FAILED(api->RegistrationOpen(&config, &shared_registration))) shared_registration = NULL;
    }
    HQUIC result = shared_registration;
    if (result) ++registration_users;
    REGISTRATION_UNLOCK();
    return result;
}

static void release_registration(const QUIC_API_TABLE* api) {
    REGISTRATION_LOCK();
    if (--registration_users == 0) { api->RegistrationClose(shared_registration); shared_registration = NULL; }
    REGISTRATION_UNLOCK();
}

typedef struct qp_datagram_send { QUIC_BUFFER buffer; qp_context* owner; unsigned char data[]; } qp_datagram_send;
static void release_datagram_send(void* context) {
    if (!context) return;
    qp_datagram_send* send = context;
    pthread_mutex_lock(&send->owner->mutex);
    send->owner->pending_datagram_bytes -= send->buffer.Length;
    pthread_mutex_unlock(&send->owner->mutex);
    free(send);
}

// Blocks are owned by one queue until drained. Keep at most 2 MiB idle.
// The global lock never enters MsQuic or waits on a stream lock.
#define QP_BLOCK 16384u
#define QP_MIB 1048576u
#ifdef _WIN32
static SRWLOCK pool_mutex = SRWLOCK_INIT;
#define POOL_LOCK() AcquireSRWLockExclusive(&pool_mutex)
#define POOL_UNLOCK() ReleaseSRWLockExclusive(&pool_mutex)
#else
static pthread_mutex_t pool_mutex = PTHREAD_MUTEX_INITIALIZER;
#define POOL_LOCK() pthread_mutex_lock(&pool_mutex)
#define POOL_UNLOCK() pthread_mutex_unlock(&pool_mutex)
#endif
static qp_chunk* pool_free;
static size_t pool_idle, pool_active, pair_bytes[256];
static uint64_t pool_peak, pool_alloc, pool_reuse, pool_waits, pool_rejected, pool_copied;
static unsigned pair_bucket(qp_context* q) { return q->expected_hash[0]; }

QP_EXPORT int qp_memory_stats(uint64_t* values, unsigned n) {
    if (!values || n<8) return 0;
    POOL_LOCK();
    values[0]=pool_active; values[1]=pool_peak; values[2]=pool_idle;
    values[3]=pool_alloc; values[4]=pool_reuse; values[5]=pool_waits;
    values[6]=pool_rejected; values[7]=pool_copied;
    POOL_UNLOCK();
    return 1;
}

static int reserve_payload(qp_stream* s, size_t length) {
    qp_context* q=s->owner;
    unsigned slot=pair_bucket(q);
    int control = s->id==0 || s->id==4;
    POOL_LOCK();
    int ok = length<=4*QP_MIB && q->buffer_bytes+length<=(control ? 32u : 30u)*QP_MIB &&
        pair_bytes[slot]+length<=(control ? 64u : 60u)*QP_MIB &&
        pool_active+length<=(control ? 256u : 240u)*QP_MIB;
    if (ok) {
        q->buffer_bytes+=length; pair_bytes[slot]+=length; pool_active+=length;
        if (pool_active>pool_peak) pool_peak=pool_active;
    } else ++pool_rejected;
    POOL_UNLOCK();
    return ok;
}

static void release_payload(qp_stream* s,size_t bytes) {
    POOL_LOCK();
    s->owner->buffer_bytes-=bytes; pair_bytes[pair_bucket(s->owner)]-=bytes; pool_active-=bytes;
    POOL_UNLOCK();
}

static qp_chunk* acquire_chunk(qp_stream* s) {
    if (!reserve_payload(s,QP_BLOCK)) return NULL;
    POOL_LOCK();
    qp_chunk* c=pool_free;
    if (c) { pool_free=c->next; pool_idle-=QP_BLOCK; ++pool_reuse; }
    else ++pool_alloc;
    POOL_UNLOCK();
    if (!c) c=malloc(sizeof(*c)+QP_BLOCK);
    if (!c) { release_payload(s,QP_BLOCK); return NULL; }
    c->next=NULL; c->offset=c->size=0;
    return c;
}

static void recycle_chunk(qp_stream* s,qp_chunk* c) {
    OPENSSL_cleanse(c->data,c->size);
    release_payload(s,QP_BLOCK);
    POOL_LOCK();
    if (pool_idle<2*QP_MIB) { c->next=pool_free; pool_free=c; pool_idle+=QP_BLOCK; c=NULL; }
    POOL_UNLOCK();
    free(c);
}

// Allocate the entire accepted prefix before exposing any byte to the reader.
static int append_receive(qp_stream* s,const QUIC_STREAM_EVENT* event) {
    uint64_t total=event->RECEIVE.TotalBufferLength;
    if (!total) return 1;
    if (total>4*QP_MIB || total+s->buffered_bytes>4*QP_MIB) return 0;
    size_t tail_space=s->tail ? QP_BLOCK-s->tail->size : 0;
    qp_chunk* first=NULL;
    qp_chunk* last=NULL;
    for (size_t allocated=tail_space;allocated<total;allocated+=QP_BLOCK) {
        qp_chunk* next=acquire_chunk(s);
        if (!next) {
            while (first) { qp_chunk* tmp=first; first=first->next; recycle_chunk(s,tmp); }
            return 0;
        }
        if (last) last->next=next; else first=next;
        last=next;
    }
    qp_chunk* dest=tail_space ? s->tail : first;
    if (first) {
        if (s->tail) s->tail->next=first; else s->head=first;
        s->tail=last;
    }
    size_t remaining=(size_t)total;
    for (uint32_t i=0;remaining && i<event->RECEIVE.BufferCount;++i) {
        const QUIC_BUFFER* b=&event->RECEIVE.Buffers[i];
        for (size_t j=0;remaining && j<b->Length;) {
            if (dest->size==QP_BLOCK) dest=dest->next;
            size_t n=QP_BLOCK-dest->size;
            if (n>b->Length-j) n=b->Length-j;
            if (n>remaining) n=remaining;
            remaining-=n;
            memcpy(dest->data+dest->size,b->Buffer+j,n);
            dest->size+=n; j+=n;
        }
    }
    s->buffered_bytes+=(size_t)total;
    POOL_LOCK(); pool_copied+=total; POOL_UNLOCK();
    return 1;
}

QP_EXPORT void qp_stream_close(qp_stream* s);

QP_EXPORT void qp_set_connection_signal(qp_context* q, qp_notify notify, void* state) {
    pthread_mutex_lock(&q->mutex);
    q->connection_signal = (qp_signal){ notify, state };
    pthread_mutex_unlock(&q->mutex);
}

QP_EXPORT void qp_set_stream_write_signal(qp_stream* s, qp_notify notify, void* state) {
    pthread_mutex_lock(&s->mutex);
    s->write_signal = (qp_signal){ notify, state };
    pthread_mutex_unlock(&s->mutex);
}

QP_EXPORT void qp_set_stream_read_signal(qp_stream* s, qp_notify notify, void* state) {
    pthread_mutex_lock(&s->mutex);
    s->read_signal = (qp_signal){ notify, state };
    pthread_mutex_unlock(&s->mutex);
}

QP_EXPORT void qp_set_datagram_signal(qp_context* q, qp_notify notify, void* state) {
    pthread_mutex_lock(&q->mutex);
    q->datagram_signal = (qp_signal){ notify, state };
    pthread_mutex_unlock(&q->mutex);
}

// Only WAN laboratory fixtures call this helper. The transport uses its own scope.
QP_EXPORT int qp_public_key_hash(const unsigned char* der, unsigned der_len, unsigned char* hash) {
    return der_len<=QP_CERT_LIMIT && qp_validate(der,(int)der_len,3,hash)>0;
}

static int is_active(qp_context* q, HQUIC h) {
    pthread_mutex_lock(&q->mutex);
    int active = q->connection == h;
    pthread_mutex_unlock(&q->mutex);
    return active;
}

static QUIC_STATUS QUIC_API discard_stream_event(HQUIC handle, void* context, QUIC_STREAM_EVENT* event) {
    qp_context* q = context;
    if (event->Type == QUIC_STREAM_EVENT_SHUTDOWN_COMPLETE) q->api->StreamClose(handle);
    return QUIC_STATUS_SUCCESS;
}

static void destroy_stream(qp_stream* s) {
    qp_context* q = s->owner;
    q->api->StreamClose(s->handle);
    qp_chunk* c = s->head;
    while (c) { qp_chunk* next = c->next; recycle_chunk(s,c); c = next; }
    int closing = s->closing;
    pthread_cond_destroy(&s->condition);
    pthread_mutex_destroy(&s->mutex);
    free(s);
    pthread_mutex_lock(&q->mutex);
    --q->open_streams;
    if (closing) --q->closing_streams;
    pthread_cond_broadcast(&q->condition);
    pthread_mutex_unlock(&q->mutex);
}

static QUIC_STATUS QUIC_API stream_event(HQUIC handle, void* context, QUIC_STREAM_EVENT* event) {
    qp_stream* s = context;
    QLOG("stream event type %d", event->Type);
    if (event->Type == QUIC_STREAM_EVENT_START_COMPLETE) {
        pthread_mutex_lock(&s->mutex);
        s->id = event->START_COMPLETE.ID;
        s->started = 1;
        signal_waiter(&s->write_signal);
        s->start_status = event->START_COMPLETE.Status;
        if (QUIC_FAILED(event->START_COMPLETE.Status)) {
            s->stopped = 1;
            signal_waiter(&s->read_signal);
        }
        pthread_cond_broadcast(&s->condition);
        pthread_mutex_unlock(&s->mutex);
    } else if (event->Type == QUIC_STREAM_EVENT_RECEIVE) {
        pthread_mutex_lock(&s->mutex);
        // MsQuic disables receive synchronously on a partial indication. Queuing
        // SetEnabled(FALSE) here would race additional callbacks on this worker.
        size_t available=4*QP_MIB-s->buffered_bytes;
        int partial=event->RECEIVE.TotalBufferLength>available;
        if (partial) {
            event->RECEIVE.TotalBufferLength=available;
            s->receive_paused=1;
        }
        if (!append_receive(s,event)) {
            // The memory shared by all streams is in use. Take nothing: MsQuic keeps the data, flow control slows the
            // peer down, and the reader asks again. Aborting here would lose a transfer that is only waiting its turn.
            partial=1;
            event->RECEIVE.TotalBufferLength=0;
            s->receive_paused=1;
        }
        if (!partial && (event->RECEIVE.Flags & QUIC_RECEIVE_FLAG_FIN)) s->eof = 1;
        signal_waiter(&s->read_signal);
        pthread_cond_broadcast(&s->condition);
        pthread_mutex_unlock(&s->mutex);
    } else if (event->Type == QUIC_STREAM_EVENT_SEND_COMPLETE) {
        qp_send* send = event->SEND_COMPLETE.ClientContext;
        if (send) {
            pthread_mutex_lock(&s->mutex);
            s->pending_send_bytes -= send->buffer.Length;
            release_payload(s,send->buffer.Length);
            if (s->pending_send_bytes<=2*QP_MIB && s->send_blocked) {
                s->send_blocked=0;
                signal_waiter(&s->write_signal);
            }
            OPENSSL_cleanse(send->data,send->buffer.Length);
            pthread_cond_broadcast(&s->condition);
            pthread_mutex_unlock(&s->mutex);
            free(send);
        }
    } else if (event->Type == QUIC_STREAM_EVENT_PEER_SEND_SHUTDOWN ||
               event->Type == QUIC_STREAM_EVENT_PEER_SEND_ABORTED ||
               event->Type == QUIC_STREAM_EVENT_SHUTDOWN_COMPLETE) {
        pthread_mutex_lock(&s->mutex);
        if (event->Type==QUIC_STREAM_EVENT_PEER_SEND_ABORTED ||
            (event->Type==QUIC_STREAM_EVENT_SHUTDOWN_COMPLETE && !s->eof)) s->read_error=1;
        s->eof = 1;
        signal_waiter(&s->write_signal);
        int complete = event->Type == QUIC_STREAM_EVENT_SHUTDOWN_COMPLETE;
        if (complete) s->stopped = s->finished = 1;
        signal_waiter(&s->read_signal);
        pthread_cond_broadcast(&s->condition);
        int destroy = complete && s->closing;
        pthread_mutex_unlock(&s->mutex);
        if (destroy) destroy_stream(s);
    } else if (event->Type == QUIC_STREAM_EVENT_SEND_SHUTDOWN_COMPLETE) {
        pthread_mutex_lock(&s->mutex);
        s->send_shutdown_complete = event->SEND_SHUTDOWN_COMPLETE.Graceful ? 1 : -1;
        signal_waiter(&s->write_signal);
        pthread_cond_broadcast(&s->condition);
        int released = s->released;
        pthread_mutex_unlock(&s->mutex);
        // Nobody reads it any more: once our data is acknowledged, stop receiving too.
        if (released) s->owner->api->StreamShutdown(handle, QUIC_STREAM_SHUTDOWN_FLAG_ABORT_RECEIVE, 0);
    }
    return QUIC_STATUS_SUCCESS;
}

static qp_stream* new_stream(qp_context* q, HQUIC h, int bidi, int inbound) {
    qp_stream* s = calloc(1, sizeof(*s));
    if (!s) return NULL;
    s->owner = q; s->handle = h; s->bidi = bidi; s->can_write = bidi || !inbound;
    pthread_mutex_init(&s->mutex, NULL);
    pthread_cond_init(&s->condition, NULL);
    q->api->SetCallbackHandler(h, (void*)stream_event, s);
    uint32_t len = sizeof(s->id);
    q->api->GetParam(h, QUIC_PARAM_STREAM_ID, &len, &s->id);
    pthread_mutex_lock(&q->mutex);
    ++q->open_streams;
    pthread_mutex_unlock(&q->mutex);
    return s;
}

// The caller holds the context's mutex.
static int forget_handshake(qp_context* q, HQUIC h) {
    for (int i = 0; i < q->pending_count; ++i)
        if (q->pending[i] == h) { q->pending[i] = q->pending[--q->pending_count]; return 1; }
    return 0;
}

static QUIC_STATUS QUIC_API connection_event(HQUIC h, void* context, QUIC_CONNECTION_EVENT* event) {
    qp_context* q = context;
    QLOG("connection event type %d", event->Type);
    if (event->Type == QUIC_CONNECTION_EVENT_PEER_CERTIFICATE_RECEIVED) {
        const QUIC_BUFFER* cert = (const QUIC_BUFFER*)event->PEER_CERTIFICATE_RECEIVED.Certificate;
        unsigned char hash[32];
        const QUIC_BUFFER* chain = (const QUIC_BUFFER*)event->PEER_CERTIFICATE_RECEIVED.Chain;
        if ((chain && chain->Length > 32768) || !cert || !cert->Buffer || cert->Length > QP_CERT_LIMIT ||
            !qp_validate(cert->Buffer,(int)cert->Length,q->scope+2,hash) ||
            CRYPTO_memcmp(hash,q->expected_hash,32)) return QUIC_STATUS_BAD_CERTIFICATE;
        int size = (int)cert->Length;
        unsigned char* der = malloc(size);
        if (!der) return QUIC_STATUS_OUT_OF_MEMORY;
        memcpy(der,cert->Buffer,size);
        pthread_mutex_lock(&q->mutex);
        if (!q->connected) {
            free(q->peer_cert);
            q->peer_cert = der; der = NULL;
            q->peer_cert_length = size;
            q->validated = h;
        }
        pthread_mutex_unlock(&q->mutex);
        free(der);
    } else if (event->Type == QUIC_CONNECTION_EVENT_CONNECTED) {
        QUIC_HANDSHAKE_INFO info = {0};
        uint32_t info_length = sizeof(info);
        QUIC_STATUS tls_status = q->api->GetParam(h, QUIC_PARAM_TLS_HANDSHAKE_INFO, &info_length, &info);
        unsigned char binding[32] = {0};
        const QUIC_KEYING_MATERIAL_CONFIG exporter = {"EXPORTER-Channel-Binding",0,NULL,32};
        int secure = QUIC_SUCCEEDED(tls_status) && info.TlsGroup == 4588 &&
            !event->CONNECTED.SessionResumed && event->CONNECTED.NegotiatedAlpnLength == 9 &&
            !memcmp(event->CONNECTED.NegotiatedAlpn,"quicnet/2",9) &&
            q->api->ConnectionExportKeyingMaterial &&
            QUIC_SUCCEEDED(q->api->ConnectionExportKeyingMaterial(h,&exporter,binding));
        BOOLEAN datagram_enabled = FALSE;
        uint32_t datagram_size = sizeof(datagram_enabled);
        q->api->GetParam(h, QUIC_PARAM_CONN_DATAGRAM_SEND_ENABLED, &datagram_size, &datagram_enabled);
        pthread_mutex_lock(&q->mutex);
        // A server may see several handshakes on the punched port; only the
        // first one that passed pinning becomes the session.
        int accept = secure && q->validated == h && !q->stopped && (q->connection == NULL || q->connection == h);
        if (accept) {
            if (forget_handshake(q, h)) --q->handshakes;
            q->connection = h;
            // A server's initial DATAGRAM_STATE_CHANGED can precede installation
            // of our listener callback. On a minimum-MTU path no later MTU event
            // repairs that missed notification. Query the public negotiated flag.
            // 1150 fits our minimum path MTU with worst-case QUIC/IP overhead;
            // DatagramSend still validates the peer's negotiated limit.
            if (q->datagram_state_owner != h || !q->max_datagram_length)
                q->max_datagram_length = datagram_enabled ? 1150 : 0;
            q->datagram_send_enabled = datagram_enabled;
            q->datagram_state_owner = h;
            if (QUIC_SUCCEEDED(tls_status)) {
                q->negotiated_cipher = info.CipherSuite;
                q->negotiated_group = info.TlsGroup;
            }
            unsigned alpn_length = event->CONNECTED.NegotiatedAlpnLength;
            if (alpn_length >= sizeof(q->negotiated_alpn)) alpn_length = sizeof(q->negotiated_alpn) - 1;
            if (alpn_length) memcpy(q->negotiated_alpn, event->CONNECTED.NegotiatedAlpn, alpn_length);
            q->negotiated_alpn[alpn_length] = 0;
            memcpy(q->binding,binding,32);
            q->connected = 1;
        } else if (q->connection == h) {
            q->error = QUIC_STATUS_BAD_CERTIFICATE;
        }
        signal_waiter(&q->connection_signal);
        pthread_cond_broadcast(&q->condition);
        pthread_mutex_unlock(&q->mutex);
        OPENSSL_cleanse(binding,sizeof(binding));
        // The return value of CONNECTED is ignored by MsQuic, so close explicitly.
        if (!accept) q->api->ConnectionShutdown(h, QUIC_CONNECTION_SHUTDOWN_FLAG_NONE, 0);
    } else if (!is_active(q, h)) {
        // Server-side handshake that did not become the session.
        if (event->Type == QUIC_CONNECTION_EVENT_PEER_STREAM_STARTED) {
            HQUIC stream = event->PEER_STREAM_STARTED.Stream;
            q->api->SetCallbackHandler(stream, (void*)discard_stream_event, q);
            q->api->StreamShutdown(stream, QUIC_STREAM_SHUTDOWN_FLAG_ABORT, 0);
        } else if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_STATE_CHANGED) {
            // Transport parameters arrive before CONNECTED; keep them for the pending session.
            pthread_mutex_lock(&q->mutex);
            if (!q->connection) {
                q->datagram_state_owner = h;
                q->datagram_send_enabled = event->DATAGRAM_STATE_CHANGED.SendEnabled;
                q->max_datagram_length = event->DATAGRAM_STATE_CHANGED.MaxSendLength;
            }
            pthread_mutex_unlock(&q->mutex);
        } else if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_SEND_STATE_CHANGED) {
            if (QUIC_DATAGRAM_SEND_STATE_IS_FINAL(event->DATAGRAM_SEND_STATE_CHANGED.State))
                release_datagram_send(event->DATAGRAM_SEND_STATE_CHANGED.ClientContext);
        } else if (event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_TRANSPORT) {
            QLOG("rejected handshake ended: 0x%x", event->SHUTDOWN_INITIATED_BY_TRANSPORT.Status);
        } else if (event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_COMPLETE) {
            pthread_mutex_lock(&q->mutex);
            if (q->validated == h) q->validated = NULL;
            forget_handshake(q, h);
            pthread_mutex_unlock(&q->mutex);
            q->api->ConnectionClose(h);
            pthread_mutex_lock(&q->mutex);
            --q->handshakes;
            pthread_cond_broadcast(&q->condition);
            pthread_mutex_unlock(&q->mutex);
        }
    } else if (event->Type == QUIC_CONNECTION_EVENT_PEER_STREAM_STARTED) {
        QLOG("peer stream started");
        qp_stream* s = new_stream(q, event->PEER_STREAM_STARTED.Stream,
            !(event->PEER_STREAM_STARTED.Flags & QUIC_STREAM_OPEN_FLAG_UNIDIRECTIONAL), 1);
        if (!s) return QUIC_STATUS_OUT_OF_MEMORY;
        pthread_mutex_lock(&q->mutex);
        if (q->streams_tail) q->streams_tail->next = s; else q->streams_head = s;
        q->streams_tail = s;
        signal_waiter(&q->connection_signal);
        pthread_cond_broadcast(&q->condition);
        pthread_mutex_unlock(&q->mutex);
    } else if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_STATE_CHANGED) {
        pthread_mutex_lock(&q->mutex);
        q->datagram_state_owner = h;
        q->datagram_send_enabled = event->DATAGRAM_STATE_CHANGED.SendEnabled;
        q->max_datagram_length = event->DATAGRAM_STATE_CHANGED.MaxSendLength;
        pthread_cond_broadcast(&q->condition);
        pthread_mutex_unlock(&q->mutex);
    } else if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_RECEIVED) {
        const QUIC_BUFFER* b = event->DATAGRAM_RECEIVED.Buffer;
        if (b && b->Length && b->Length <= 65535) {
            pthread_mutex_lock(&q->mutex);
            if (q->authorized && !q->stopped && qp_datagram_enqueue(&q->datagrams, b->Buffer, b->Length, monotonic_ms())) {
                signal_waiter(&q->datagram_signal);
                pthread_cond_broadcast(&q->condition);
            }
            pthread_mutex_unlock(&q->mutex);
        }
    } else if (event->Type == QUIC_CONNECTION_EVENT_PEER_ADDRESS_CHANGED ||
               event->Type == QUIC_CONNECTION_EVENT_LOCAL_ADDRESS_CHANGED) {
        pthread_mutex_lock(&q->mutex);
        ++q->path_revision;
        signal_waiter(&q->path_signal);
        pthread_mutex_unlock(&q->mutex);
    } else if (event->Type == QUIC_CONNECTION_EVENT_DATAGRAM_SEND_STATE_CHANGED) {
        if (QUIC_DATAGRAM_SEND_STATE_IS_FINAL(event->DATAGRAM_SEND_STATE_CHANGED.State))
            release_datagram_send(event->DATAGRAM_SEND_STATE_CHANGED.ClientContext);
    } else if (event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_TRANSPORT) {
        pthread_mutex_lock(&q->mutex);
        QERROR("Transport shutdown: status=0x%x, QUIC error=0x%llx",
            event->SHUTDOWN_INITIATED_BY_TRANSPORT.Status,
            (unsigned long long)event->SHUTDOWN_INITIATED_BY_TRANSPORT.ErrorCode);
        q->error = event->SHUTDOWN_INITIATED_BY_TRANSPORT.Status;
        q->stopped = 1;
        signal_waiter(&q->connection_signal);
        signal_waiter(&q->datagram_signal);
        pthread_cond_broadcast(&q->condition);
        pthread_mutex_unlock(&q->mutex);
    } else if (event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_PEER ||
               event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_COMPLETE) {
        if (event->Type == QUIC_CONNECTION_EVENT_SHUTDOWN_INITIATED_BY_PEER)
            QERROR("Peer shutdown: QUIC application error=0x%llx",
                (unsigned long long)event->SHUTDOWN_INITIATED_BY_PEER.ErrorCode);
        pthread_mutex_lock(&q->mutex);
        q->stopped = 1;
        signal_waiter(&q->connection_signal);
        signal_waiter(&q->datagram_signal);
        pthread_cond_broadcast(&q->condition);
        pthread_mutex_unlock(&q->mutex);
    }
    (void)h;
    return QUIC_STATUS_SUCCESS;
}

static QUIC_STATUS QUIC_API listener_event(HQUIC h, void* context, QUIC_LISTENER_EVENT* event) {
    qp_context* q = context;
    if (event->Type == QUIC_LISTENER_EVENT_NEW_CONNECTION) {
        HQUIC conn = event->NEW_CONNECTION.Connection;
        pthread_mutex_lock(&q->mutex);
        int refuse = q->connection != NULL || q->stopped || q->pending_count == QP_PENDING_HANDSHAKES;
        if (!refuse) { q->pending[q->pending_count++] = conn; ++q->handshakes; }
        pthread_mutex_unlock(&q->mutex);
        // Stray or unauthenticated handshakes no longer occupy the session slot:
        // each is pinned independently and closed on SHUTDOWN_COMPLETE if it loses.
        if (refuse) return QUIC_STATUS_CONNECTION_REFUSED;
        q->api->SetCallbackHandler(conn, (void*)connection_event, q);
        QUIC_STATUS status = q->api->ConnectionSetConfiguration(conn, q->configuration);
        if (QUIC_FAILED(status)) {
            pthread_mutex_lock(&q->mutex);
            if (forget_handshake(q, conn)) --q->handshakes;
            pthread_mutex_unlock(&q->mutex);
        }
        return status;
    }
    (void)h;
    return QUIC_STATUS_SUCCESS;
}

QP_EXPORT int qp_binding(qp_context* q, unsigned char* output) {
    if (!q || !output) return 0;
    pthread_mutex_lock(&q->mutex);
    int ok = q->connected && !q->stopped && !q->authorized && q->validated == q->connection;
    if (ok) memcpy(output,q->binding,32);
    pthread_mutex_unlock(&q->mutex);
    return ok;
}

QP_EXPORT int qp_authorize(qp_context* q) {
    if (!q) return 0;
    pthread_mutex_lock(&q->mutex);
    int ok = q->connected && !q->stopped && !q->authorized && q->validated == q->connection;
    if (ok) { q->authorized = 1; OPENSSL_cleanse(q->binding,32); }
    pthread_mutex_unlock(&q->mutex);
    return ok;
}

QP_EXPORT qp_context* qp_create_v2(const unsigned char* pfx, unsigned pfx_len,
        const unsigned char* expected_hash, unsigned expected_len, int server, int scope) {
    if (qp_identity_abi()!=2 || (scope != 1 && scope != 2)) return NULL;
    if (!pfx || !pfx_len || !expected_hash || expected_len != sizeof(((qp_context*)0)->expected_hash)) return NULL;
    qp_context* q = calloc(1, sizeof(*q));
    if (!q) return NULL;
    pthread_mutex_init(&q->mutex, NULL);
    pthread_cond_init(&q->condition, NULL);
    memcpy(q->expected_hash, expected_hash, expected_len);
    q->server = server;
    q->scope = scope;
    if (QUIC_FAILED(MsQuicOpen2(&q->api))) goto fail;
    if (!(q->registration = acquire_registration(q->api))) goto fail;
    uint8_t a[] = "quicnet/2";
    QUIC_BUFFER alpn[] = { { 9, a } };
    QUIC_SETTINGS settings = {0};
    // Match desktop before the handshake: changing the stored CC setting after
    // ConnectionStart does not replace MsQuic's active congestion controller.
    settings.IsSet.CongestionControlAlgorithm = TRUE;
    settings.CongestionControlAlgorithm = QUIC_CONGESTION_CONTROL_ALGORITHM_BBR;
    settings.IsSet.ConnFlowControlWindow = TRUE;
    settings.ConnFlowControlWindow = 16 * 1024 * 1024;
    settings.IsSet.StreamRecvWindowDefault = TRUE;
    settings.StreamRecvWindowDefault = 4 * 1024 * 1024;
    settings.IsSet.StreamRecvBufferDefault = TRUE;
    settings.StreamRecvBufferDefault = 64 * 1024;
    settings.IsSet.MigrationEnabled = TRUE; settings.MigrationEnabled = scope == 1;
    settings.IsSet.GreaseQuicBitEnabled = TRUE; settings.GreaseQuicBitEnabled = TRUE;
    settings.IsSet.SendBufferingEnabled = TRUE;
    settings.SendBufferingEnabled = TRUE;
    settings.IsSet.PacingEnabled = TRUE;
    settings.PacingEnabled = TRUE;
    settings.IsSet.MaxAckDelayMs = TRUE;
    settings.MaxAckDelayMs = 10;
    settings.IsSet.PeerBidiStreamCount = TRUE;
    settings.PeerBidiStreamCount = 512;
    settings.IsSet.PeerUnidiStreamCount = TRUE;
    settings.PeerUnidiStreamCount = 512;
    settings.IsSet.DatagramReceiveEnabled = TRUE;
    settings.DatagramReceiveEnabled = TRUE;
    settings.IsSet.MinimumMtu = TRUE; settings.MinimumMtu = 1248;
    settings.IsSet.MaximumMtu = TRUE; settings.MaximumMtu = 1500;
    settings.IsSet.EcnEnabled = TRUE; settings.EcnEnabled = TRUE;
    settings.IsSet.KeepAliveIntervalMs = TRUE;
    settings.KeepAliveIntervalMs = 19000;
    if (scope == 2) {
        // Tor carries QUIC over a reliable circuit. A delayed burst can exceed
        // MsQuic's 10s handshake and 16s loss detection deadlines. Keep both
        // within the managed 45s bootstrap budget and let the control heartbeat
        // detect a stalled established circuit first.
        settings.IsSet.HandshakeIdleTimeoutMs = TRUE;
        settings.HandshakeIdleTimeoutMs = 30000;
        settings.IsSet.DisconnectTimeoutMs = TRUE;
        settings.DisconnectTimeoutMs = 35000;
    }
    // Same as desktop (QuicPunchConnection: IdleTimeout = 10 min). Without it MsQuic's
    // 30 s default wins the negotiation and sessions drop whenever keep-alives stall.
    settings.IsSet.IdleTimeoutMs = TRUE;
    settings.IdleTimeoutMs = 10 * 60 * 1000;
    if (QUIC_FAILED(q->api->ConfigurationOpen(q->registration, alpn, 1, &settings, sizeof(settings), NULL, &q->configuration))) goto fail;
    QUIC_CERTIFICATE_PKCS12 pkcs12 = { pfx, pfx_len, NULL };
    QUIC_CREDENTIAL_CONFIG credential = {0};
    credential.Type = QUIC_CREDENTIAL_TYPE_CERTIFICATE_PKCS12;
    credential.CertificatePkcs12 = &pkcs12;
    credential.Flags = QUIC_CREDENTIAL_FLAG_NO_CERTIFICATE_VALIDATION |
        QUIC_CREDENTIAL_FLAG_INDICATE_CERTIFICATE_RECEIVED |
        QUIC_CREDENTIAL_FLAG_USE_PORTABLE_CERTIFICATES |
        (server ? QUIC_CREDENTIAL_FLAG_REQUIRE_CLIENT_AUTHENTICATION : QUIC_CREDENTIAL_FLAG_CLIENT);
    if (QUIC_FAILED(q->api->ConfigurationLoadCredential(q->configuration, &credential))) goto fail;
    return q;
fail:
    if (q->configuration) q->api->ConfigurationClose(q->configuration);
    if (q->registration) release_registration(q->api);
    if (q->api) MsQuicClose(q->api);
    pthread_cond_destroy(&q->condition);
    pthread_mutex_destroy(&q->mutex);
    OPENSSL_cleanse(q->binding,32);
    free(q);
    return NULL;
}

// Stable bridge ABI: QUIC_SETTINGS layout stays on the native side, compiled
// against the pinned public header. Never inspect System.Net.Quic objects.
typedef struct qp_policy {
    uint32_t Size, Version;
    uint64_t Present;
    uint32_t MinimumMtu,
        MaximumMtu,
        ConnFlowControlWindow,
        StreamRecvWindowDefault,
        KeepAliveIntervalMs,
        MtuDiscoveryMissingProbeCount,
        InitialWindowPackets,
        PacingEnabled,
        EcnEnabled,
        HyStartEnabled,
        CongestionControlAlgorithm,
        MigrationEnabled,
        DatagramReceiveEnabled,
        SendBufferingEnabled,
        GreaseQuicBitEnabled;
    uint32_t Reserved;
    uint64_t MtuDiscoverySearchCompleteTimeoutUs;
} qp_policy;

QP_EXPORT int qp_read_policy(qp_context* q, int active, qp_policy* v, unsigned bytes) {
    if (!q || !v || bytes != sizeof(*v)) return 0;
    HQUIC h = active ? q->connection : q->configuration;
    QUIC_SETTINGS s = {0};
    uint32_t n = sizeof(s);
    if (!h || QUIC_FAILED(q->api->GetParam(h, active ? QUIC_PARAM_CONN_SETTINGS : QUIC_PARAM_CONFIGURATION_SETTINGS, &n, &s))) return 0;
    v->Size = sizeof(*v); v->Version = 2; v->Present = 0xffff;
    v->MinimumMtu = s.MinimumMtu;
    v->MaximumMtu = s.MaximumMtu;
    v->ConnFlowControlWindow = s.ConnFlowControlWindow;
    v->StreamRecvWindowDefault = s.StreamRecvWindowDefault;
    v->KeepAliveIntervalMs = s.KeepAliveIntervalMs;
    v->MtuDiscoveryMissingProbeCount = s.MtuDiscoveryMissingProbeCount;
    v->InitialWindowPackets = s.InitialWindowPackets;
    v->PacingEnabled = s.PacingEnabled;
    v->EcnEnabled = s.EcnEnabled;
    v->HyStartEnabled = s.HyStartEnabled;
    v->CongestionControlAlgorithm = s.CongestionControlAlgorithm;
    v->MigrationEnabled = s.MigrationEnabled;
    v->DatagramReceiveEnabled = s.DatagramReceiveEnabled;
    v->SendBufferingEnabled = s.SendBufferingEnabled;
    v->GreaseQuicBitEnabled = s.GreaseQuicBitEnabled;
    v->MtuDiscoverySearchCompleteTimeoutUs = s.MtuDiscoverySearchCompleteTimeoutUs;
    return 1;
}

QP_EXPORT int qp_configure_v2(qp_context* q, const qp_policy* v) {
    if (!q || !v || v->Size != sizeof(*v) || v->Version != 2 || v->Present != 0xffff || v->Reserved ||
        q->connection || q->listener || v->CongestionControlAlgorithm > 1 ||
        (v->HyStartEnabled && v->CongestionControlAlgorithm != 0) || (q->scope == 2 && v->MigrationEnabled) ||
        v->MinimumMtu < 1248 || v->MaximumMtu < v->MinimumMtu || v->MaximumMtu > 65527 ||
        !v->ConnFlowControlWindow || v->StreamRecvWindowDefault < 65536 ||
        (v->StreamRecvWindowDefault & (v->StreamRecvWindowDefault-1)) || !v->InitialWindowPackets ||
        !v->MtuDiscoveryMissingProbeCount || v->MtuDiscoveryMissingProbeCount > 255 || !v->MtuDiscoverySearchCompleteTimeoutUs ||
        (v->HyStartEnabled | v->MigrationEnabled | v->GreaseQuicBitEnabled | v->DatagramReceiveEnabled |
         v->SendBufferingEnabled | v->PacingEnabled | v->EcnEnabled) > 1) return 0;
    QUIC_SETTINGS s = {0};
    s.IsSet.MinimumMtu = TRUE; s.MinimumMtu = (uint16_t)v->MinimumMtu;
    s.IsSet.MaximumMtu = TRUE; s.MaximumMtu = (uint16_t)v->MaximumMtu;
    s.IsSet.ConnFlowControlWindow = TRUE; s.ConnFlowControlWindow = v->ConnFlowControlWindow;
    s.IsSet.StreamRecvWindowDefault = TRUE; s.StreamRecvWindowDefault = v->StreamRecvWindowDefault;
    s.IsSet.KeepAliveIntervalMs = TRUE; s.KeepAliveIntervalMs = v->KeepAliveIntervalMs;
    s.IsSet.MtuDiscoveryMissingProbeCount = TRUE; s.MtuDiscoveryMissingProbeCount = (uint8_t)v->MtuDiscoveryMissingProbeCount;
    s.IsSet.InitialWindowPackets = TRUE; s.InitialWindowPackets = v->InitialWindowPackets;
    s.IsSet.PacingEnabled = TRUE; s.PacingEnabled = v->PacingEnabled != 0;
    s.IsSet.EcnEnabled = TRUE; s.EcnEnabled = v->EcnEnabled != 0;
    s.IsSet.HyStartEnabled = TRUE; s.HyStartEnabled = v->HyStartEnabled != 0;
    s.IsSet.CongestionControlAlgorithm = TRUE; s.CongestionControlAlgorithm = (uint16_t)v->CongestionControlAlgorithm;
    s.IsSet.MigrationEnabled = TRUE; s.MigrationEnabled = v->MigrationEnabled != 0;
    s.IsSet.DatagramReceiveEnabled = TRUE; s.DatagramReceiveEnabled = v->DatagramReceiveEnabled != 0;
    s.IsSet.SendBufferingEnabled = TRUE; s.SendBufferingEnabled = v->SendBufferingEnabled != 0;
    s.IsSet.GreaseQuicBitEnabled = TRUE; s.GreaseQuicBitEnabled = v->GreaseQuicBitEnabled != 0;
    s.IsSet.MtuDiscoverySearchCompleteTimeoutUs = TRUE; s.MtuDiscoverySearchCompleteTimeoutUs = v->MtuDiscoverySearchCompleteTimeoutUs;
    return QUIC_SUCCEEDED(q->api->SetParam(q->configuration, QUIC_PARAM_CONFIGURATION_SETTINGS, sizeof(s), &s));
}

QP_EXPORT int qp_get_param(qp_context* q, uint32_t param, uint32_t* length, void* value) {
    return q && q->connection && QUIC_SUCCEEDED(q->api->GetParam(q->connection, param, length, value));
}
QP_EXPORT int qp_set_param(qp_context* q, uint32_t param, uint32_t length, const void* value) {
    if (param != QUIC_PARAM_CONN_SEND_DSCP && param != QUIC_PARAM_CONN_STREAM_SCHEDULING_SCHEME) return 0;
    return q && q->connection && QUIC_SUCCEEDED(q->api->SetParam(q->connection, param, length, value));
}
QP_EXPORT int qp_global_get_param(uint32_t param, uint32_t* length, void* value) {
    const QUIC_API_TABLE* api = NULL;
    if (QUIC_FAILED(MsQuicOpen2(&api))) return 0;
    int result = QUIC_SUCCEEDED(api->GetParam(NULL, param, length, value));
    MsQuicClose(api); return result;
}
QP_EXPORT int qp_tune(qp_context* q, int option, uint64_t a, uint64_t b, uint64_t c, uint64_t d) {
    if (!q || !q->connection) return 0;
    QUIC_SETTINGS s = {0};
    if (option == 0) { s.IsSet.KeepAliveIntervalMs = TRUE; s.KeepAliveIntervalMs = (uint32_t)a; }
    else if (option == 1) {
        if (!a || !b || a > UINT32_MAX || b > UINT32_MAX) return 0;
        s.IsSet.ConnFlowControlWindow = TRUE; s.ConnFlowControlWindow = (uint32_t)a;
        s.IsSet.StreamRecvWindowDefault = TRUE; s.StreamRecvWindowDefault = (uint32_t)b;
    } else if (option == 2) {
        QUIC_SETTINGS current = {0}; uint32_t size = sizeof(current);
        if (QUIC_FAILED(q->api->GetParam(q->connection, QUIC_PARAM_CONN_SETTINGS, &size, &current)) ||
            current.MinimumMtu != a || current.MaximumMtu != b || !d || d > 255) return 0;
        s.IsSet.MtuDiscoverySearchCompleteTimeoutUs = TRUE; s.MtuDiscoverySearchCompleteTimeoutUs = c;
        s.IsSet.MtuDiscoveryMissingProbeCount = TRUE; s.MtuDiscoveryMissingProbeCount = (uint8_t)d;
    } else return 0;
    return QUIC_SUCCEEDED(q->api->SetParam(q->connection, QUIC_PARAM_CONN_SETTINGS, sizeof(s), &s));
}

// Private parameters of msquic-mask.patch. An unpatched library rejects them.
#define QP_PARAM_GLOBAL_MASK_VERSION 0x0100FF52
#define QP_PARAM_LISTENER_MASK_KEY 0x0400FF52
#define QP_PARAM_CONN_MASK_KEY 0x0500FF52

QP_EXPORT int qp_mask_supported(void) {
    const QUIC_API_TABLE* api = NULL;
    if (QUIC_FAILED(MsQuicOpen2(&api))) return 0;
    uint32_t version = 0, length = sizeof(version);
    int supported = QUIC_SUCCEEDED(api->GetParam(NULL, QP_PARAM_GLOBAL_MASK_VERSION, &length, &version)) && version == 1;
    MsQuicClose(api);
    return supported;
}

// Call before listening or connecting. Both ends need the same 32-byte key.
QP_EXPORT int qp_set_mask(qp_context* q, const unsigned char* key) {
    if (!q || !key || q->listener || q->connection || !qp_mask_supported()) return 0;
    memcpy(q->mask, key, sizeof(q->mask));
    q->masked = 1;
    return 1;
}

static int qp_listen_on(qp_context* q, unsigned short port, int loopback) {
    if (!q) return -1;
    if (!q->listener && QUIC_FAILED(q->api->ListenerOpen(q->registration, listener_event, q, &q->listener))) return -2;
    uint8_t a[] = "quicnet/2";
    QUIC_BUFFER alpn[] = { { 9, a } };
    QUIC_ADDR addr = {0};
    // MsQuic listener matching uses AF_UNSPEC for both families. AF_INET6
    // alone opens a dual UDP binding but rejects IPv4 clients with ALPN failure.
    addr.Ipv6.sin6_family = AF_UNSPEC; addr.Ipv6.sin6_port = htons(port);
    if (loopback) {
        addr.Ipv4.sin_family = AF_INET;
        addr.Ipv4.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        addr.Ipv4.sin_port = htons(port);
    }
    QUIC_STATUS status = q->masked
        ? q->api->SetParam(q->listener, QP_PARAM_LISTENER_MASK_KEY, sizeof(q->mask), q->mask) : QUIC_STATUS_SUCCESS;
    if (QUIC_SUCCEEDED(status)) status = q->api->ListenerStart(q->listener, alpn, 1, &addr);
    if (QUIC_FAILED(status)) {
        q->api->ListenerClose(q->listener);
        q->listener = NULL;
        return (int)status;
    }
    q->local_only = loopback;
    return 0;
}

QP_EXPORT int qp_listen(qp_context* q, unsigned short port) { return qp_listen_on(q, port, q && q->scope == 2); }

// Only reachable from this device: the owner of the network sockets relays the packets (MultipathLink).
QP_EXPORT int qp_listen_local(qp_context* q, unsigned short port) { return qp_listen_on(q, port, 1); }

static int qp_connect_address(qp_context* q, const QUIC_ADDR* remote, unsigned short local_port, const char* sni) {
    if (!q || !sni || q->connection) return -1;
    int family = QuicAddrGetFamily(remote);
    QUIC_STATUS status = q->api->ConnectionOpen(q->registration, connection_event, q, &q->connection);
    if (QUIC_FAILED(status)) { q->connection = NULL; return (int)status; }
    if (q->masked) {
        status = q->api->SetParam(q->connection, QP_PARAM_CONN_MASK_KEY, sizeof(q->mask), q->mask);
        if (QUIC_FAILED(status)) return (int)status;
    }
    status = q->api->SetParam(q->connection, QUIC_PARAM_CONN_REMOTE_ADDRESS, sizeof(*remote), remote);
    if (QUIC_FAILED(status)) return (int)status;
    if (local_port || q->scope == 2) {
        QUIC_ADDR local = {0};
        if (family == AF_INET) { local.Ipv4.sin_family = AF_INET; local.Ipv4.sin_port = htons(local_port); }
        else { local.Ipv6.sin6_family = AF_INET6; local.Ipv6.sin6_port = htons(local_port); }
        if (q->scope == 2) {
            if (family != AF_INET || remote->Ipv4.sin_addr.s_addr != htonl(INADDR_LOOPBACK)) return -1;
            local.Ipv4.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
        }
        status = q->api->SetParam(q->connection, QUIC_PARAM_CONN_LOCAL_ADDRESS, sizeof(local), &local);
        if (QUIC_FAILED(status)) return (int)status;
    }
    // On Windows LOCAL_INTERFACE also writes the index into the local
    // sockaddr. With an explicit port this would bind ::%index (WSAEADDRNOTAVAIL).
    // The scoped remote already selects the link. Keep the local wildcard unscoped.
    if (family == AF_INET6 && remote->Ipv6.sin6_scope_id != 0
#ifdef _WIN32
        && !local_port
#endif
    ) {
        uint32_t scope = remote->Ipv6.sin6_scope_id;
        status = q->api->SetParam(q->connection, QUIC_PARAM_CONN_LOCAL_INTERFACE, sizeof(scope), &scope);
        if (QUIC_FAILED(status)) return (int)status;
    }
    // With the remote address already set, MsQuic uses the name only for SNI.
    status = q->api->ConnectionStart(q->connection, q->configuration,
        family == AF_INET ? QUIC_ADDRESS_FAMILY_INET : QUIC_ADDRESS_FAMILY_INET6, sni, QuicAddrGetPort(remote));
    return QUIC_FAILED(status) ? (int)status : 0;
}

// The original literal-address entry point remains available to the native probe.
QP_EXPORT int qp_connect(qp_context* q, const char* host, unsigned short port,
        unsigned short local_port, const char* server_name) {
    if (!host) return -1;
    QUIC_ADDR remote = {0};
    if (inet_pton(AF_INET, host, &remote.Ipv4.sin_addr) == 1) {
        remote.Ipv4.sin_family = AF_INET; remote.Ipv4.sin_port = htons(port);
    } else if (inet_pton(AF_INET6, host, &remote.Ipv6.sin6_addr) == 1) {
        remote.Ipv6.sin6_family = AF_INET6; remote.Ipv6.sin6_port = htons(port);
    } else {
        return -1;
    }
    return qp_connect_address(q, &remote, local_port, server_name && *server_name ? server_name : host);
}

QP_EXPORT int qp_connect_scoped(qp_context* q, const unsigned char address[16], uint32_t scope,
        unsigned short port, unsigned short local_port, const char* server_name) {
    if (!address || scope == 0 || address[0] != 0xfe || (address[1] & 0xc0) != 0x80) return -1;
    QUIC_ADDR remote = {0};
    remote.Ipv6.sin6_family = AF_INET6;
    remote.Ipv6.sin6_port = htons(port);
    remote.Ipv6.sin6_scope_id = scope;
    memcpy(&remote.Ipv6.sin6_addr, address, 16);
    return qp_connect_address(q, &remote, local_port, server_name);
}

// Copies the pinned peer certificate (DER). Returns its length, the negated
// required length when capacity is too small, or 0 before a session exists.
QP_EXPORT int qp_get_peer_certificate(qp_context* q, unsigned char* output, int capacity) {
    if (!q) return 0;
    pthread_mutex_lock(&q->mutex);
    int length = q->connected && q->peer_cert ? q->peer_cert_length : 0;
    if (length > 0) {
        if (output && capacity >= length) memcpy(output, q->peer_cert, length);
        else length = -length;
    }
    pthread_mutex_unlock(&q->mutex);
    return length;
}

QP_EXPORT int qp_wait_connected(qp_context* q, int timeout_ms) {
    if (!q) return -1;
    pthread_mutex_lock(&q->mutex);
    struct timespec deadline = deadline_ms(timeout_ms);
    while (timeout_ms > 0 && !q->connected && !q->stopped && pthread_cond_timedwait(&q->condition, &q->mutex, &deadline) != ETIMEDOUT) {}
    int result = q->connected ? 0 : (q->stopped ? (q->error ? q->error : -2) : -3);
    pthread_mutex_unlock(&q->mutex);
    return result;
}

QP_EXPORT qp_stream* qp_open_stream(qp_context* q, int bidi) {
    if (!q || !q->connection || !q->connected) return NULL;
    HQUIC h = NULL;
    QUIC_STATUS status = q->api->StreamOpen(q->connection,
        bidi ? QUIC_STREAM_OPEN_FLAG_NONE : QUIC_STREAM_OPEN_FLAG_UNIDIRECTIONAL,
        stream_event, NULL, &h);
    if (QUIC_FAILED(status)) return NULL;
    qp_stream* s = new_stream(q, h, bidi, 0);
    if (!s) { q->api->StreamClose(h); return NULL; }
    // SHUTDOWN_ON_FAIL: a stream that cannot start also ends with SHUTDOWN_COMPLETE, the event that frees it.
    status = q->api->StreamStart(h, QUIC_STREAM_START_FLAG_FAIL_BLOCKED | QUIC_STREAM_START_FLAG_SHUTDOWN_ON_FAIL);
    if (QUIC_FAILED(status)) { destroy_stream(s); return NULL; }
    return s;
}

QP_EXPORT int qp_stream_start_status(qp_stream* s) {
    if (!s) return -2;
    pthread_mutex_lock(&s->mutex);
    int result = s->stopped ? -2 : !s->started ? -3 : QUIC_FAILED(s->start_status) ? -2 : 0;
    pthread_mutex_unlock(&s->mutex);
    return result;
}

QP_EXPORT qp_stream* qp_accept_stream(qp_context* q, int timeout_ms) {
    if (!q) return NULL;
    pthread_mutex_lock(&q->mutex);
    struct timespec deadline = deadline_ms(timeout_ms);
    while (timeout_ms > 0 && !q->streams_head && !q->stopped && pthread_cond_timedwait(&q->condition, &q->mutex, &deadline) != ETIMEDOUT) {}
    qp_stream* s = q->streams_head;
    if (s) {
        q->streams_head = s->next;
        if (!q->streams_head) q->streams_tail = NULL;
        s->next = NULL;
    }
    pthread_mutex_unlock(&q->mutex);
    return s;
}

QP_EXPORT int qp_stream_read(qp_stream* s, unsigned char* data, int capacity, int timeout_ms) {
    if (!s || !data || capacity <= 0) return -1;
    pthread_mutex_lock(&s->mutex);
    struct timespec deadline = deadline_ms(timeout_ms);
    while (timeout_ms > 0 && !s->head && !s->eof && !s->stopped && pthread_cond_timedwait(&s->condition, &s->mutex, &deadline) != ETIMEDOUT) {}
    int result = (!s->head && !s->eof && !s->stopped) ? -3 : 0;
    if (s->read_error) result=-2;
    else if (s->head) {
        qp_chunk* c = s->head;
        result = (int)((c->size - c->offset) < (size_t)capacity ? c->size - c->offset : (size_t)capacity);
        memcpy(data, c->data + c->offset, result);
        c->offset += result;
        s->buffered_bytes -= result;
        if (c->offset == c->size) {
            s->head = c->next;
            if (!s->head) s->tail = NULL;
            recycle_chunk(s,c);
        }
    }
    // Nothing to read and the receive is paused: it was the shared memory, which frees up without a signal for this stream.
    if (result==-3 && s->receive_paused) result=-5;
    int resume_receive = s->receive_paused && s->buffered_bytes < 2 * 1024 * 1024;
    if (resume_receive) s->receive_paused = 0;
    pthread_mutex_unlock(&s->mutex);
    if (resume_receive) s->owner->api->StreamReceiveSetEnabled(s->handle, TRUE);
    return result;
}

QP_EXPORT int qp_stream_write(qp_stream* s, const unsigned char* data, int length) {
    if (!s || !data || length < 0) return -1;
    if (!s->can_write) return -2;
    pthread_mutex_lock(&s->mutex);
    if (s->stopped || s->writes_closed) { pthread_mutex_unlock(&s->mutex); return -2; }
    if (length>4*QP_MIB) { pthread_mutex_unlock(&s->mutex); return -4; }
    if (s->send_blocked || s->pending_send_bytes + length > 4*QP_MIB) {
        s->send_blocked=1;
        POOL_LOCK(); ++pool_waits; POOL_UNLOCK();
        pthread_mutex_unlock(&s->mutex); return -3;
    }
    if (!reserve_payload(s,length)) {
        // The memory shared by all streams is in use. It frees up without a signal for this stream: the caller tries again.
        POOL_LOCK(); ++pool_waits; POOL_UNLOCK();
        pthread_mutex_unlock(&s->mutex); return -5;
    }
    s->pending_send_bytes += length;
    pthread_mutex_unlock(&s->mutex);
    qp_send* send = malloc(sizeof(qp_send) + length);
    if (!send) {
        pthread_mutex_lock(&s->mutex);
        s->pending_send_bytes -= length;
        release_payload(s,length);
        s->send_blocked=0;
        signal_waiter(&s->write_signal);
        pthread_mutex_unlock(&s->mutex);
        return -4;
    }
    send->buffer.Buffer = send->data;
    send->buffer.Length = length;
    memcpy(send->data, data, length);
    POOL_LOCK(); pool_copied+=length; POOL_UNLOCK();
    QUIC_STATUS status = s->owner->api->StreamSend(s->handle, &send->buffer, 1, QUIC_SEND_FLAG_NONE, send);
    QLOG("stream send status 0x%x length %d", status, length);
    if (QUIC_FAILED(status)) {
        pthread_mutex_lock(&s->mutex);
        s->pending_send_bytes -= length;
        release_payload(s,length);
        s->send_blocked=0;
        signal_waiter(&s->write_signal);
        pthread_mutex_unlock(&s->mutex);
        OPENSSL_cleanse(send->data,length);
        free(send);
        return -4;
    }
    return length;
}

QP_EXPORT void qp_stream_complete(qp_stream* s) {
    if (!s) return;
    pthread_mutex_lock(&s->mutex);
    int complete = s->can_write && !s->writes_closed && !s->stopped;
    if (complete) s->writes_closed = 1;
    pthread_mutex_unlock(&s->mutex);
    if (complete) s->owner->api->StreamShutdown(s->handle, QUIC_STREAM_SHUTDOWN_FLAG_GRACEFUL, 0);
}

QP_EXPORT int qp_stream_writes_closed(qp_stream* s) {
    if (!s) return -1;
    pthread_mutex_lock(&s->mutex);
    int result = s->send_shutdown_complete == 1 ? 1 : (s->stopped || s->send_shutdown_complete < 0 ? -1 : 0);
    pthread_mutex_unlock(&s->mutex);
    return result;
}

QP_EXPORT void qp_stream_abort(qp_stream* s, uint64_t error) {
    if (!s) return;
    pthread_mutex_lock(&s->mutex);
    s->stopped = 1;
    signal_waiter(&s->write_signal);
    signal_waiter(&s->read_signal);
    pthread_cond_broadcast(&s->condition);
    pthread_mutex_unlock(&s->mutex);
    s->owner->api->StreamShutdown(s->handle,
        s->can_write ? QUIC_STREAM_SHUTDOWN_FLAG_ABORT : QUIC_STREAM_SHUTDOWN_FLAG_ABORT_RECEIVE, error);
}

QP_EXPORT int qp_stream_flush(qp_stream* s, int timeout_ms) {
    if (!s) return -1;
    pthread_mutex_lock(&s->mutex);
    struct timespec deadline = deadline_ms(timeout_ms);
    while (s->pending_send_bytes && !s->stopped &&
           pthread_cond_timedwait(&s->condition, &s->mutex, &deadline) != ETIMEDOUT) {}
    int result = s->pending_send_bytes == 0 ? 0 : (s->stopped ? -2 : -3);
    pthread_mutex_unlock(&s->mutex);
    return result;
}

// Never waits. Data already accepted keeps travelling and MsQuic reports when it has finished with the stream.
QP_EXPORT void qp_stream_close(qp_stream* s) {
    if (!s) return;
    qp_context* q = s->owner;
    pthread_mutex_lock(&s->mutex);
    int graceful = s->can_write && !s->stopped;
    int sent = s->send_shutdown_complete;
    s->stopped = s->released = 1;
    pthread_cond_broadcast(&s->condition);
    pthread_mutex_unlock(&s->mutex);
    // The handle stays valid until "closing" is set below, even if the stream finishes meanwhile.
    if (graceful && !sent) q->api->StreamShutdown(s->handle, QUIC_STREAM_SHUTDOWN_FLAG_GRACEFUL, 0);
    else if (s->can_write && !sent) q->api->StreamShutdown(s->handle, QUIC_STREAM_SHUTDOWN_FLAG_ABORT, 0);
    else q->api->StreamShutdown(s->handle, QUIC_STREAM_SHUTDOWN_FLAG_ABORT_RECEIVE, 0);
    pthread_mutex_lock(&q->mutex);
    ++q->closing_streams;
    pthread_mutex_unlock(&q->mutex);
    pthread_mutex_lock(&s->mutex);
    s->closing = 1;
    int finished = s->finished;
    pthread_mutex_unlock(&s->mutex);
    if (finished) destroy_stream(s);
}

// Streams the application has closed whose last data is still on its way.
QP_EXPORT int qp_closing_streams(qp_context* q) {
    if (!q) return 0;
    pthread_mutex_lock(&q->mutex);
    int count = q->closing_streams;
    pthread_mutex_unlock(&q->mutex);
    return count;
}

QP_EXPORT uint64_t qp_stream_id(qp_stream* s) {
    if (!s) return 0;
    uint64_t id = s->id;
    uint32_t length = sizeof(id);
    if (!QUIC_FAILED(s->owner->api->GetParam(s->handle, QUIC_PARAM_STREAM_ID, &length, &id)))
        s->id = id;
    return s->id;
}
QP_EXPORT int qp_stream_bidi(qp_stream* s) { return s ? s->bidi : 0; }
QP_EXPORT int qp_stream_set_priority(qp_stream* s, unsigned short priority) {
    if (!s) return 0;
    return !QUIC_FAILED(s->owner->api->SetParam(s->handle, QUIC_PARAM_STREAM_PRIORITY, sizeof(priority), &priority));
}
QP_EXPORT unsigned short qp_stream_get_priority(qp_stream* s) {
    if (!s) return 0;
    unsigned short priority = 0x7fff;
    uint32_t length = sizeof(priority);
    s->owner->api->GetParam(s->handle, QUIC_PARAM_STREAM_PRIORITY, &length, &priority);
    return priority;
}
QP_EXPORT int qp_stream_get_stats(qp_stream* s, uint32_t* length, void* output) {
    return s && QUIC_SUCCEEDED(s->owner->api->GetParam(s->handle, QUIC_PARAM_STREAM_STATISTICS, length, output));
}
QP_EXPORT int qp_is_stopped(qp_context* q) { if (!q) return 1; pthread_mutex_lock(&q->mutex); int stopped = q->stopped; pthread_mutex_unlock(&q->mutex); return stopped; }

QP_EXPORT int qp_send_datagram(qp_context* q, const unsigned char* data, int length) {
    if (!q || !q->connection || !data || length <= 0 || length > 65535) return -1;
    pthread_mutex_lock(&q->mutex);
    int allowed = !q->stopped && q->datagram_send_enabled && length <= q->max_datagram_length &&
        q->pending_datagram_bytes + (size_t)length <= QP_DATAGRAM_MAX_BYTES;
    if (allowed) q->pending_datagram_bytes += (size_t)length;
    pthread_mutex_unlock(&q->mutex);
    if (!allowed) return -2;
    qp_datagram_send* send = malloc(sizeof(*send) + length);
    if (!send) {
        pthread_mutex_lock(&q->mutex); q->pending_datagram_bytes -= (size_t)length; pthread_mutex_unlock(&q->mutex);
        return -3;
    }
    send->owner = q; send->buffer.Buffer = send->data; send->buffer.Length = length;
    memcpy(send->data, data, length);
    QUIC_STATUS status = q->api->DatagramSend(q->connection, &send->buffer, 1,
        QUIC_SEND_FLAG_DGRAM_PRIORITY | QUIC_SEND_FLAG_CANCEL_ON_BLOCKED, send);
    if (QUIC_FAILED(status)) { release_datagram_send(send); return (int)status; }
    return length;
}

QP_EXPORT int qp_receive_datagram(qp_context* q, unsigned char* data, int capacity, int timeout_ms) {
    if (!q || !data || capacity <= 0) return -1;
    pthread_mutex_lock(&q->mutex);
    struct timespec deadline = deadline_ms(timeout_ms);
    while (timeout_ms > 0 && !q->datagrams.head && !q->stopped && pthread_cond_timedwait(&q->condition, &q->mutex, &deadline) != ETIMEDOUT) {}
    int result = q->stopped ? -2 : -3;
    if (!q->stopped) result = qp_datagram_dequeue(&q->datagrams, data, (size_t)capacity, monotonic_ms());
    pthread_mutex_unlock(&q->mutex);
    return result;
}

QP_EXPORT int qp_datagram_state(qp_context* q) {
    if (!q) return 0;
    pthread_mutex_lock(&q->mutex);
    int state = q->datagram_send_enabled ? q->max_datagram_length : 0;
    pthread_mutex_unlock(&q->mutex);
    return state;
}

QP_EXPORT void qp_set_path_signal(qp_context* q, qp_notify notify, void* state) {
    pthread_mutex_lock(&q->mutex);
    q->path_signal=(qp_signal){notify,state};
    pthread_mutex_unlock(&q->mutex);
}
QP_EXPORT uint64_t qp_path_revision(qp_context* q) {
    pthread_mutex_lock(&q->mutex);
    uint64_t value=q->path_revision;
    pthread_mutex_unlock(&q->mutex);
    return value;
}
#define QP_PARAM_CONN_FORCE_CID_UPDATE 0x85000001 // msquicp.h, no payload.
QP_EXPORT int qp_migrate(qp_context* q, uint64_t generation, const uint8_t* bytes, unsigned n) {
    if (!q || !generation || !bytes || (n!=4 && n!=16)) return 0;
    pthread_mutex_lock(&q->mutex);
    HQUIC h=q->connection;
    int allowed=h && q->connected && q->authorized && !q->stopped && !q->server &&
        q->scope==1 && q->migration_generation<generation;
    if (allowed) q->migration_generation=generation;
    pthread_mutex_unlock(&q->mutex);
    if (!allowed) return 0;
    QUIC_ADDR remote={0}, local={0};
    uint32_t length=sizeof(remote);
    if (QUIC_FAILED(q->api->GetParam(h,QUIC_PARAM_CONN_REMOTE_ADDRESS,&length,&remote))) return 0;
    if (n==4 && QuicAddrGetFamily(&remote)==AF_INET && bytes[0] && bytes[0]!=127 && bytes[0]<224) {
        local.Ipv4.sin_family=AF_INET;
        memcpy(&local.Ipv4.sin_addr,bytes,4);
    } else if (n==16 && QuicAddrGetFamily(&remote)==AF_INET6 && bytes[0]!=0xff &&
               (bytes[0]!=0xfe || (bytes[1]&0xc0)!=0x80) && memcmp(bytes,&local.Ipv6.sin6_addr,15)!=0) {
        local.Ipv6.sin6_family=AF_INET6;
        memcpy(&local.Ipv6.sin6_addr,bytes,16);
    } else return 0;
    // RFC 9000 9.5: a connection ID must not be used from two local addresses.
    // The provider keeps the current one when it changes binding, so retire it
    // first. Without a spare ID the caller reconnects instead.
    QUIC_STATUS status=q->api->SetParam(h,QP_PARAM_CONN_FORCE_CID_UPDATE,0,NULL);
    if (QUIC_FAILED(status)) return -3;
    // The pinned provider enforces handshake confirmation, peer transport
    // parameters and nonzero CIDs immediately before replacing its binding.
    status=q->api->SetParam(h,QUIC_PARAM_CONN_LOCAL_ADDRESS,sizeof(local),&local);
    if (QUIC_FAILED(status)) return status==QUIC_STATUS_INVALID_STATE ? -1 : -2;
    pthread_mutex_lock(&q->mutex);
    ++q->path_revision;
    signal_waiter(&q->path_signal);
    pthread_mutex_unlock(&q->mutex);
    return 1;
}

QP_EXPORT int qp_get_endpoint(qp_context* q, int remote, unsigned char address[16],
        unsigned short* port, uint32_t* scope) {
    if (!q || !address || !port || !scope) return 0;
    if (q->local_only && !remote && q->listener) {
        QUIC_ADDR actual = {0};
        uint32_t size = sizeof(actual);
        if (QUIC_FAILED(q->api->GetParam(q->listener,QUIC_PARAM_LISTENER_LOCAL_ADDRESS,&size,&actual))) return 0;
        *port = QuicAddrGetPort(&actual); *scope = 0;
        address[0]=127; address[1]=0; address[2]=0; address[3]=1;
        return 4;
    }
    if (!q->connection) return 0;
    QUIC_ADDR addr = {0};
    uint32_t length = sizeof(addr);
    QUIC_STATUS status = q->api->GetParam(q->connection,
        remote ? QUIC_PARAM_CONN_REMOTE_ADDRESS : QUIC_PARAM_CONN_LOCAL_ADDRESS,
        &length, &addr);
    if (QUIC_FAILED(status)) return 0;
    *port = QuicAddrGetPort(&addr);
    *scope = 0;
    if (QuicAddrGetFamily(&addr) == AF_INET) {
        memcpy(address, &addr.Ipv4.sin_addr, 4);
        return 4;
    }
    if (QuicAddrGetFamily(&addr) != AF_INET6) return 0;
    memcpy(address, &addr.Ipv6.sin6_addr, 16);
    if (address[0] == 0xfe && (address[1] & 0xc0) == 0x80) {
        *scope = addr.Ipv6.sin6_scope_id;
        if (remote && !*scope) {
            QUIC_ADDR local = {0};
            length = sizeof(local);
            if (QUIC_SUCCEEDED(q->api->GetParam(q->connection, QUIC_PARAM_CONN_LOCAL_ADDRESS, &length, &local)))
                *scope = local.Ipv6.sin6_scope_id;
        }
    }
    return 16;
}

QP_EXPORT int qp_get_address(qp_context* q, int remote, char* output, int capacity, unsigned short* port) {
    if (!output || capacity < 16) return 0;
    unsigned char address[16];
    uint32_t scope;
    int length = qp_get_endpoint(q, remote, address, port, &scope);
    return length != 0 && inet_ntop(length == 4 ? AF_INET : AF_INET6, address, output, capacity) != NULL;
}

QP_EXPORT int qp_get_stats(qp_context* q, uint64_t* output, int capacity) {
    if (!q || !q->connection || !output || capacity < 20) return 0;
    QUIC_STATISTICS_V2 stats = {0};
    uint32_t length = sizeof(stats);
    if (QUIC_FAILED(q->api->GetParam(q->connection, QUIC_PARAM_CONN_STATISTICS_V2, &length, &stats))) return 0;
    output[0] = stats.Rtt;
    output[1] = stats.MinRtt;
    output[2] = stats.MaxRtt;
    output[3] = stats.RttVariance;
    output[4] = stats.SendPathMtu;
    output[5] = stats.SendTotalPackets;
    output[6] = stats.SendSuspectedLostPackets;
    output[7] = stats.SendSpuriousLostPackets;
    output[8] = stats.SendTotalBytes;
    output[9] = stats.RecvTotalPackets;
    output[10] = stats.RecvTotalBytes;
    output[11] = stats.RecvDroppedPackets;
    output[12] = stats.RecvDecryptionFailures;
    output[13] = stats.SendCongestionWindow;
    output[14] = stats.SendCongestionCount;
    output[15] = stats.RecvValidAckFrames;
    output[16] = stats.RecvReorderedPackets;
    output[17] = stats.RecvDuplicatePackets;
    output[18] = stats.SendTotalStreamBytes;
    output[19] = stats.RecvTotalStreamBytes;
    if (capacity > 20) {
        QUIC_SETTINGS settings = {0};
        uint32_t settings_length = sizeof(settings);
        int settings_valid = QUIC_SUCCEEDED(q->api->GetParam(q->connection, QUIC_PARAM_CONN_SETTINGS,
            &settings_length, &settings));
        output[20] = settings_valid ? settings.CongestionControlAlgorithm : UINT64_MAX;
        if (capacity >= 30) {
            output[21] = stats.EcnCapable;
            output[22] = settings_valid ? settings.EcnEnabled : UINT64_MAX;
            output[23] = stats.SendEcnCongestionCount;
            output[24] = stats.SendRetransmittablePackets;
            output[25] = stats.SendPersistentCongestionCount;
            output[26] = stats.CorrelationId;
            output[27] = settings_valid ? settings.PacingEnabled : UINT64_MAX;
            output[28] = stats.GreaseBitNegotiated;
            output[29] = stats.EncryptionOffloaded;
            return 2;
        }
    }
    return 1;
}

QP_EXPORT int qp_get_tls(qp_context* q, char* alpn, int capacity, unsigned short* cipher) {
    if (!q || !q->connection || !alpn || capacity < 32 || !cipher) return 0;
    pthread_mutex_lock(&q->mutex);
    memcpy(alpn, q->negotiated_alpn, sizeof(q->negotiated_alpn));
    *cipher = q->negotiated_cipher;
    pthread_mutex_unlock(&q->mutex);
    return *cipher != 0;
}

QP_EXPORT uint32_t qp_get_tls_group(qp_context* q) {
    if (!q) return 0;
    pthread_mutex_lock(&q->mutex);
    uint32_t group = q->negotiated_group;
    pthread_mutex_unlock(&q->mutex);
    return group;
}

// Managed disposal still owns the context and all open streams. Retire
// the connection before aborting streams, so the peer sees transport loss
// rather than an application RESET_STREAM on a still-healthy connection.
QP_EXPORT void qp_begin_close(qp_context* q, uint64_t error) {
    if (!q) return;
    pthread_mutex_lock(&q->mutex);
    HQUIC connection = q->connection;
    q->stopped = 1;
    q->authorized = 0;
    signal_waiter(&q->connection_signal);
    signal_waiter(&q->datagram_signal);
    signal_waiter(&q->path_signal);
    pthread_cond_broadcast(&q->condition);
    pthread_mutex_unlock(&q->mutex);
    if (connection)
        q->api->ConnectionShutdown(connection, QUIC_CONNECTION_SHUTDOWN_FLAG_NONE,
            error <= QUIC_UINT62_MAX ? error : 0);
}

QP_EXPORT void qp_close(qp_context* q) {
    if (!q) return;
    pthread_mutex_lock(&q->mutex);
    q->stopped = 1;
    pthread_cond_broadcast(&q->condition);
    pthread_mutex_unlock(&q->mutex);
    if (q->listener) { q->api->ListenerStop(q->listener); q->api->ListenerClose(q->listener); }
    qp_stream* pending = q->streams_head;
    q->streams_head = q->streams_tail = NULL;
    while (pending) {
        qp_stream* next = pending->next;
        qp_stream_close(pending);
        pending = next;
    }
    pthread_mutex_lock(&q->mutex);
    HQUIC connection = q->connection;
    // Server handshakes that never became the session close themselves on SHUTDOWN_COMPLETE.
    // Their handles are valid while they are listed, and the lock keeps them listed here.
    for (int i = 0; i < q->pending_count; ++i)
        q->api->ConnectionShutdown(q->pending[i], QUIC_CONNECTION_SHUTDOWN_FLAG_SILENT, 0);
    pthread_mutex_unlock(&q->mutex);
    if (connection) q->api->ConnectionShutdown(connection, QUIC_CONNECTION_SHUTDOWN_FLAG_NONE, 0);
    // The shutdown ends every stream and handshake. Their last callbacks still use this context.
    struct timespec deadline = deadline_ms(5000);
    pthread_mutex_lock(&q->mutex);
    while ((q->open_streams || q->handshakes) &&
           pthread_cond_timedwait(&q->condition, &q->mutex, &deadline) != ETIMEDOUT) {}
    int unfinished = q->open_streams || q->handshakes;
    pthread_mutex_unlock(&q->mutex);
    if (unfinished) {
        // Leaking one context is harmless; freeing it under a callback is not.
        QERROR("Closing timed out: %d streams, %d handshakes", q->open_streams, q->handshakes);
        return;
    }
    if (connection) q->api->ConnectionClose(connection);
    if (q->configuration) q->api->ConfigurationClose(q->configuration);
    if (q->registration) release_registration(q->api);
    if (q->api) MsQuicClose(q->api);
    while (q->datagrams.head) qp_datagram_drop(&q->datagrams);
    free(q->peer_cert);
    pthread_cond_destroy(&q->condition);
    pthread_mutex_destroy(&q->mutex);
    OPENSSL_cleanse(q->binding,32);
    OPENSSL_cleanse(q->mask,32);
    free(q);
}
