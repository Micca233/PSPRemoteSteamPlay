/* PSP side of the WAN link (docs/09-wan.md).
 *
 * The PSP's own Remote Play is pointed at this PSP itself (127.0.0.1, or its own Wi-Fi address when the network stack
 * does not deliver loopback; a self-test decides). This bridge answers it there, on port 9293:
 *   UDP  "SRCH"  -> the host's 156-byte discovery answer, fetched once over TLS (op 'D') and cached
 *   TCP  stream  -> one TLS connection per stream to the PC (op 'T', or a ready 'P' one): its Tailscale Funnel name, or
 *                   a self-configured server that forwards TCP to the PC
 * Each TLS connection is verified against roots.pem (or the PC's own certificate, pc.pem) and the expected name, then opens with
 * "PRW1" + op + the 64-hex-digit token from wan.txt + LF. Nothing leaves the PSP before the
 * certificate checked out. */
#include "bridge.h"
#include "plat.h"

#include <mbedtls/ctr_drbg.h>
#include <mbedtls/net_sockets.h>
#include <mbedtls/platform_util.h>
#include <mbedtls/sha256.h>
#include <mbedtls/ssl.h>
#include <mbedtls/x509_crt.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define FRAME_LEN 70
#define RESP_LEN 156
#define TOKEN_LEN 64
#define MAX_STREAMS 6
#define RELAY_BUF 8192
#define TLS_DEADLINE_MS 30000 /* first handshake over the Funnel relay: seconds of round trips plus P-384 checks on the PSP */
#define CONNECT_TIMEOUT_MS 8000
#define LINGER_MS 10000
#define TICK_MS 200
#define STREAM_STACK_KB 32
#define LOG_LINES 16
#define LOG_WIDTH 120

static struct {
    char host[254];               /* line 1: DNS name or dotted IPv4 */
    char token[TOKEN_LEN + 1];    /* line 2 */
    uint16_t port;                /* line 3, default 443 */
    char name[254];               /* line 4: the name the PC's certificate must carry, default line 1 */
    uint32_t ip;                  /* line 1 when it is an IPv4 address: no DNS lookup */
    int pinned;                   /* pc.pem present: trust only the PC's own certificate */
} g_cfg;
static uint8_t g_master[BRIDGE_SEED_LEN];
static mbedtls_x509_crt g_ca;
static volatile int g_quit;

/* Everything below is guarded by plat_lock(). */
static int g_threads;        /* worker threads alive */
static int g_streams;        /* open TCP streams */
static int g_pool_count;     /* ready connections waiting at the gateway (see pool_fill) */
static uint32_t g_own_ip;    /* the PSP's Wi-Fi address, 0 = unknown */
static int g_probe_bits;     /* PROBE_* datagrams of the self-test that arrived */
static int g_listening;      /* port 9293 open */
static char g_route_text[16] = "-"; /* where Remote Play's Internet search goes */
static uint32_t g_conn_seq;  /* numbers TLS connections; also separates their random streams */
static uint32_t g_remote_ip; /* the PC's resolved address, 0 = unknown */
static int g_resp_valid;
static uint8_t g_resp[RESP_LEN];
static mbedtls_ssl_session g_session; /* last TLS session, offered for resumption */
static int g_have_session;
static char g_log[LOG_LINES][LOG_WIDTH];
static int g_log_next, g_log_count, g_dirty;
static const char *g_state = "starting";
static struct {
    unsigned srch, answered, streams, refused, failed, foreign, private_srch;
    unsigned long long up, down;
} g_stat;
static volatile int g_fetch_now;
static uint64_t g_t0;
static const bridge_route *g_route; /* set once before the threads start */

static void note(const char *fmt, ...)
{
    char line[LOG_WIDTH];
    uint64_t ms = plat_ms() - g_t0;
    int n = snprintf(line, sizeof line, "%5lu.%lu ", (unsigned long)(ms / 1000), (unsigned long)(ms % 1000 / 100));
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(line + n, sizeof line - n, fmt, ap);
    va_end(ap);
    plat_lock();
    memcpy(g_log[g_log_next], line, sizeof line);
    g_log_next = (g_log_next + 1) % LOG_LINES;
    if (g_log_count < LOG_LINES) g_log_count++;
    g_dirty = 1;
    plat_unlock();
}

static void set_state(const char *state)
{
    plat_lock();
    if (g_state != state) g_dirty = 1;
    g_state = state;
    plat_unlock();
}

static void write_status(void)
{
    char path[160];
    snprintf(path, sizeof path, "%swan-status.txt", plat_dir());
    char lines[LOG_LINES][LOG_WIDTH];
    plat_lock();
    const char *state = g_state;
    uint32_t ip = g_remote_ip;
    int resp = g_resp_valid, count = g_log_count, next = g_log_next, streams = g_streams, ready = g_pool_count;
    __typeof__(g_stat) st = g_stat;
    memcpy(lines, g_log, sizeof lines);
    char route[16];
    memcpy(route, g_route_text, sizeof route);
    g_dirty = 0;
    plat_unlock();

    FILE *f = fopen(path, "w");
    if (!f) return;
    fprintf(f, "PremoWan 0.3.1\nstate: %s\nserver: %s port %u -> %u.%u.%u.%u (%s)\n", state,
            g_cfg.host[0] ? g_cfg.host : "-", (unsigned)g_cfg.port, (unsigned)(ip >> 24), (unsigned)(ip >> 16 & 255),
            (unsigned)(ip >> 8 & 255), (unsigned)(ip & 255), g_cfg.pinned ? "the PC's own certificate" : "public certificate");
    fprintf(f, "host answer cached: %s\nsearches: %u seen, %u answered (Remote Play searches %s)\n", resp ? "yes" : "no",
            st.srch, st.answered, route);
    if (st.private_srch) fprintf(f, "private-network searches left to the PC on this Wi-Fi: %u\n", st.private_srch);
    if (st.foreign) fprintf(f, "ignored from other devices on the Wi-Fi: %u\n", st.foreign);
    fprintf(f, "streams: %u total, %d open, %u refused (limit %d), %u failed\n", st.streams, streams, st.refused,
            MAX_STREAMS, st.failed);
    fprintf(f, "ready connections: %d\n", ready);
    fprintf(f, "bytes: %lu KB up, %lu KB down\n\nrecent:\n", (unsigned long)(st.up / 1024),
            (unsigned long)(st.down / 1024));
    for (int i = 0; i < count; i++) fprintf(f, "%s\n", lines[(next - count + i + LOG_LINES) % LOG_LINES]);
    fclose(f);
}

/* ------------------------------------------------------------------ configuration */

static void trim(char *s)
{
    size_t n = strlen(s);
    while (n && (s[n - 1] == '\r' || s[n - 1] == ' ' || s[n - 1] == '\t')) s[--n] = 0;
}

/* DNS name: lowercase labels of letters, digits and inner hyphens. */
static int valid_name(const char *h)
{
    size_t n = strlen(h), label = 0;
    if (n == 0 || n > 253) return 0;
    for (size_t i = 0; i < n; i++) {
        char c = h[i];
        if (c == '.') {
            if (label == 0 || h[i - 1] == '-') return 0;
            label = 0;
        } else if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || (c == '-' && label > 0)) {
            if (++label > 63) return 0;
        } else {
            return 0;
        }
    }
    return label > 0 && h[n - 1] != '-';
}

static int ipv4_literal(const char *s, uint32_t *out)
{
    uint32_t ip = 0;
    for (int i = 0; i < 4; i++) {
        int v = 0, digits = 0;
        while (*s >= '0' && *s <= '9' && digits < 3) v = v * 10 + (*s++ - '0'), digits++;
        if (!digits || v > 255 || (i < 3 && *s++ != '.')) return 0;
        ip = ip << 8 | (uint32_t)v;
    }
    if (*s || ip == 0) return 0;
    *out = ip;
    return 1;
}

static void lower(char *s)
{
    for (; *s; s++)
        if (*s >= 'A' && *s <= 'Z') *s += 'a' - 'A';
}

/* wan.txt, one item per line:
 *   1  the PC's address: its Tailscale Funnel name (*.ts.net), or for a self-configured server a DNS name or IPv4 address
 *   2  the 64-hex-digit key
 *   3  optional: TCP port, default 443
 *   4  optional: the name in the PC's certificate, default line 1 (required when line 1 is an address)
 * With pc.pem next to it the PSP trusts only that certificate (the PC's own, self-signed) instead of roots.pem. */
static int load_config(void)
{
    char path[160], buf[1024];
    snprintf(path, sizeof path, "%swan.txt", plat_dir());
    FILE *f = fopen(path, "rb");
    if (!f) {
        note("cannot open %s", path);
        return 0;
    }
    size_t n = fread(buf, 1, sizeof buf - 1, f);
    fclose(f);
    buf[n] = 0;
    int ok = 0, fields = 0;
    char *field[4] = {NULL, NULL, NULL, NULL};
    char *p = buf;
    if (n == sizeof buf - 1) goto done;
    if ((unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF) p += 3;
    while (p) {
        char *next = strchr(p, '\n');
        if (next) *next++ = 0;
        while (*p == ' ' || *p == '\t') p++;
        trim(p);
        if (*p) {
            if (fields == 4) goto done;
            field[fields++] = p;
        }
        p = next;
    }
    if (fields < 2 || strlen(field[0]) > 253 || strlen(field[1]) != TOKEN_LEN) goto done;
    lower(field[0]);
    lower(field[1]);
    for (int i = 0; i < TOKEN_LEN; i++)
        if (!((field[1][i] >= '0' && field[1][i] <= '9') || (field[1][i] >= 'a' && field[1][i] <= 'f'))) goto done;
    uint32_t ip = 0;
    int literal = ipv4_literal(field[0], &ip);
    if (!literal && !valid_name(field[0])) goto done;
    long port = 443;
    if (fields >= 3) {
        char *end;
        port = strtol(field[2], &end, 10);
        if (*end || port < 1 || port > 65535) goto done;
    }
    const char *name = field[0];
    if (fields == 4) {
        lower(field[3]);
        if (!valid_name(field[3])) goto done;
        name = field[3];
    } else if (literal) {
        goto done; /* a certificate names a host, not an address */
    }
    strcpy(g_cfg.host, field[0]);
    memcpy(g_cfg.token, field[1], TOKEN_LEN + 1);
    g_cfg.port = (uint16_t)port;
    strcpy(g_cfg.name, name);
    g_cfg.ip = literal ? ip : 0;
    ok = 1;
done:
    mbedtls_platform_zeroize(buf, sizeof buf);
    if (!ok)
        note("wan.txt: line 1 the PC's address, line 2 the 64-digit key, optional line 3 the port, line 4 the certificate name");
    return ok;
}

static int load_roots(void)
{
    char path[160];
    snprintf(path, sizeof path, "%spc.pem", plat_dir());
    FILE *probe = fopen(path, "rb");
    int pinned = probe != NULL;
    if (probe) fclose(probe);
    else snprintf(path, sizeof path, "%sroots.pem", plat_dir());
    int ret = mbedtls_x509_crt_parse_file(&g_ca, path);
    if (ret != 0) {
        note("%s unusable (%d)", pinned ? "pc.pem" : "roots.pem", ret);
        return 0;
    }
    g_cfg.pinned = pinned;
    note(pinned ? "trusting only the PC's own certificate (pc.pem), name %s"
                : "trusting public certificates (roots.pem), name %s",
         g_cfg.name);
    return 1;
}

/* ------------------------------------------------------------------ randomness */

/* Independent stream per TLS connection: SHA-256(master || label || id || counter). */
typedef struct {
    uint32_t id, counter;
} entropy_src;

static void put32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v >> 24);
    p[1] = (uint8_t)(v >> 16);
    p[2] = (uint8_t)(v >> 8);
    p[3] = (uint8_t)v;
}

static int entropy(void *ctx, unsigned char *out, size_t len)
{
    entropy_src *e = ctx;
    uint8_t in[BRIDGE_SEED_LEN + 16], h[32];
    memcpy(in, g_master, BRIDGE_SEED_LEN);
    memcpy(in + BRIDGE_SEED_LEN, "PRW1rng\0", 8);
    put32(in + BRIDGE_SEED_LEN + 8, e->id);
    while (len) {
        put32(in + BRIDGE_SEED_LEN + 12, e->counter++);
        if (mbedtls_sha256_ret(in, sizeof in, h, 0) != 0) return MBEDTLS_ERR_CTR_DRBG_ENTROPY_SOURCE_FAILED;
        size_t k = len < sizeof h ? len : sizeof h;
        memcpy(out, h, k);
        out += k;
        len -= k;
    }
    mbedtls_platform_zeroize(in, sizeof in);
    mbedtls_platform_zeroize(h, sizeof h);
    return 0;
}

static uint32_t next_conn_id(void)
{
    plat_lock();
    uint32_t id = ++g_conn_seq;
    plat_unlock();
    return id;
}

/* ------------------------------------------------------------------ waiting */

/* 1 ready, 0 deadline passed or stop requested, -1 error. */
static int wait_io(int fd, int rd, int wr, uint64_t deadline)
{
    for (;;) {
        uint64_t now = plat_ms();
        if (g_quit || now >= deadline) return 0;
        plat_pollfd p = {fd, rd, wr, 0, 0};
        int r = plat_wait(&p, 1, deadline - now > TICK_MS ? TICK_MS : (int)(deadline - now));
        if (r < 0) return -1;
        if (p.readable || p.writable) return 1;
    }
}

static uint64_t min_u64(uint64_t a, uint64_t b) { return a < b ? a : b; }

/* ------------------------------------------------------------------ DNS */

static int skip_name(const uint8_t *m, int len, int *off)
{
    for (int hops = 0; hops < 128 && *off < len; hops++) {
        uint8_t l = m[*off];
        if (l == 0) {
            (*off)++;
            return 0;
        }
        if ((l & 0xC0) == 0xC0) {
            *off += 2;
            return *off <= len ? 0 : -1;
        }
        if (l & 0xC0) return -1;
        *off += 1 + l;
    }
    return -1;
}

static int dns_query(int s, const char *host, uint32_t server, uint16_t port, uint32_t *out)
{
    uint8_t q[300], a[512];
    uint8_t rnd[2];
    entropy_src e = {next_conn_id(), 0};
    entropy(&e, rnd, sizeof rnd);
    memset(q, 0, 12);
    q[0] = rnd[0];
    q[1] = rnd[1];
    q[2] = 0x01; /* recursion desired */
    q[5] = 1;    /* one question */
    int n = 12;
    for (const char *p = host; *p;) {
        const char *dot = strchr(p, '.');
        int l = dot ? (int)(dot - p) : (int)strlen(p);
        q[n++] = (uint8_t)l;
        memcpy(q + n, p, l);
        n += l;
        p += l + (dot ? 1 : 0);
    }
    q[n++] = 0;
    q[n++] = 0, q[n++] = 1; /* A */
    q[n++] = 0, q[n++] = 1; /* IN */
    if (plat_sendto4(s, q, n, server, port) != n) return -1;
    uint64_t deadline = plat_ms() + 2000;
    while (wait_io(s, 1, 0, deadline) == 1) {
        uint32_t from;
        uint16_t from_port;
        int len = plat_recvfrom4(s, a, sizeof a, &from, &from_port);
        if (len == PLAT_AGAIN) continue;
        if (len < 12 || from != server || from_port != port || a[0] != q[0] || a[1] != q[1]) continue;
        if (!(a[2] & 0x80) || (a[3] & 0x0F)) return -1; /* not a response, or an error code */
        int qd = a[4] << 8 | a[5], an = a[6] << 8 | a[7], off = 12;
        for (int i = 0; i < qd; i++)
            if (skip_name(a, len, &off) || (off += 4) > len) return -1;
        for (int i = 0; i < an; i++) {
            if (skip_name(a, len, &off) || off + 10 > len) return -1;
            int type = a[off] << 8 | a[off + 1], klass = a[off + 2] << 8 | a[off + 3];
            int rdlen = a[off + 8] << 8 | a[off + 9];
            off += 10;
            if (off + rdlen > len) return -1;
            if (type == 1 && klass == 1 && rdlen == 4) {
                *out = (uint32_t)a[off] << 24 | (uint32_t)a[off + 1] << 16 | (uint32_t)a[off + 2] << 8 | a[off + 3];
                return 0;
            }
            off += rdlen;
        }
        return -1;
    }
    return -1;
}

static int resolve(void)
{
    if (g_cfg.ip) {
        plat_lock();
        g_remote_ip = g_cfg.ip;
        g_dirty = 1;
        plat_unlock();
        return 0;
    }
    uint32_t servers[2];
    uint16_t ports[2];
    int n = plat_dns_servers(servers, ports);
    if (n <= 0) {
        note("no DNS server from the access point");
        return -1;
    }
    int s = plat_udp_socket();
    if (s < 0) return -1;
    plat_set_nonblock(s);
    uint32_t ip = 0;
    int ok = -1;
    for (int attempt = 0; attempt < 2 * n && ok != 0 && !g_quit; attempt++)
        ok = dns_query(s, g_cfg.host, servers[attempt % n], ports[attempt % n], &ip);
    plat_close(s);
    if (ok != 0 || ip == 0) {
        note("DNS: no address for %s", g_cfg.host);
        return -1;
    }
    plat_lock();
    g_remote_ip = ip;
    g_dirty = 1;
    plat_unlock();
    note("DNS: %s is %u.%u.%u.%u", g_cfg.host, (unsigned)(ip >> 24), (unsigned)(ip >> 16 & 255),
         (unsigned)(ip >> 8 & 255), (unsigned)(ip & 255));
    return 0;
}

/* ------------------------------------------------------------------ TLS */

typedef struct {
    int fd;
    mbedtls_ssl_context ssl;
    mbedtls_ssl_config conf;
    mbedtls_ctr_drbg_context drbg;
    entropy_src ent;
} tls_conn;

static int bio_send(void *ctx, const unsigned char *buf, size_t len)
{
    int r = plat_send(*(int *)ctx, buf, len);
    if (r >= 0) return r;
    return r == PLAT_AGAIN ? MBEDTLS_ERR_SSL_WANT_WRITE : MBEDTLS_ERR_NET_SEND_FAILED;
}

static int bio_recv(void *ctx, unsigned char *buf, size_t len)
{
    int r = plat_recv(*(int *)ctx, buf, len);
    if (r >= 0) return r;
    return r == PLAT_AGAIN ? MBEDTLS_ERR_SSL_WANT_READ : MBEDTLS_ERR_NET_RECV_FAILED;
}

static void tls_init(tls_conn *t)
{
    memset(t, 0, sizeof *t);
    t->fd = -1;
    mbedtls_ssl_init(&t->ssl);
    mbedtls_ssl_config_init(&t->conf);
    mbedtls_ctr_drbg_init(&t->drbg);
}

static void tls_free(tls_conn *t)
{
    mbedtls_ssl_free(&t->ssl);
    mbedtls_ssl_config_free(&t->conf);
    mbedtls_ctr_drbg_free(&t->drbg);
    if (t->fd >= 0) plat_close(t->fd);
    t->fd = -1;
}

static void describe(char *err, size_t len, const char *what, int ret, const tls_conn *t)
{
    if (ret == MBEDTLS_ERR_X509_CERT_VERIFY_FAILED) {
        char info[160];
        mbedtls_x509_crt_verify_info(info, sizeof info, "", mbedtls_ssl_get_verify_result(&t->ssl));
        char *nl = strchr(info, '\n');
        if (nl) *nl = 0;
        snprintf(err, len, "%s: certificate rejected (%.60s)", what, info);
    } else {
        snprintf(err, len, "%s: -0x%04X", what, (unsigned)-ret);
    }
}

static int tls_write_all(tls_conn *t, const unsigned char *b, size_t len, uint64_t deadline)
{
    while (len) {
        int r = mbedtls_ssl_write(&t->ssl, b, len);
        if (r > 0) {
            b += r;
            len -= r;
        } else if (r == MBEDTLS_ERR_SSL_WANT_WRITE || r == MBEDTLS_ERR_SSL_WANT_READ) {
            if (wait_io(t->fd, r == MBEDTLS_ERR_SSL_WANT_READ, r == MBEDTLS_ERR_SSL_WANT_WRITE, deadline) != 1) return -1;
        } else {
            return r;
        }
    }
    return 0;
}

static int tls_read_exact(tls_conn *t, unsigned char *b, size_t len, uint64_t deadline)
{
    while (len) {
        int r = mbedtls_ssl_read(&t->ssl, b, len);
        if (r > 0) {
            b += r;
            len -= r;
        } else if (r == MBEDTLS_ERR_SSL_WANT_READ || r == MBEDTLS_ERR_SSL_WANT_WRITE) {
            if (wait_io(t->fd, r == MBEDTLS_ERR_SSL_WANT_READ, r == MBEDTLS_ERR_SSL_WANT_WRITE, deadline) != 1) return -1;
        } else {
            return -1; /* includes the gateway closing: it refused the key */
        }
    }
    return 0;
}

static void remember_session(const tls_conn *t)
{
    mbedtls_ssl_session s;
    mbedtls_ssl_session_init(&s);
    if (mbedtls_ssl_get_session(&t->ssl, &s) != 0) {
        mbedtls_ssl_session_free(&s);
        return;
    }
    plat_lock();
    if (g_have_session) mbedtls_ssl_session_free(&g_session);
    g_session = s; /* takes over the copies get_session made */
    g_have_session = 1;
    plat_unlock();
}

static void forget_session(void)
{
    plat_lock();
    if (g_have_session) mbedtls_ssl_session_free(&g_session);
    mbedtls_ssl_session_init(&g_session);
    g_have_session = 0;
    plat_unlock();
}

/* Certificate dates are not checked; the name and the chain to roots.pem are. The PSP's clock is often off by hours
 * (time zone set to Japan while the clock shows local time) or years (reset after the battery ran flat), and a Funnel
 * certificate is first used within minutes of being issued: a PSP an hour behind rejected it as "not yet valid". */
static int ignore_dates(void *ctx, mbedtls_x509_crt *crt, int depth, uint32_t *flags)
{
    (void)ctx;
    (void)crt;
    (void)depth;
    *flags &= ~(uint32_t)(MBEDTLS_X509_BADCERT_FUTURE | MBEDTLS_X509_BADCERT_EXPIRED);
    return 0;
}

/* Connects, verifies the PC's certificate (Funnel's public one, or the PC's own with pc.pem) and sends the frame. */
static int tls_open(tls_conn *t, char op, char *err, size_t errlen)
{
    uint64_t deadline = plat_ms() + TLS_DEADLINE_MS;
    plat_lock();
    uint32_t ip = g_remote_ip;
    plat_unlock();
    if (!ip) {
        snprintf(err, errlen, "the PC's address is not known yet");
        return -1;
    }
    t->ent.id = next_conn_id();
    int ret = mbedtls_ctr_drbg_seed(&t->drbg, entropy, &t->ent, (const unsigned char *)"premo-wan", 9);
    if (!ret) ret = mbedtls_ssl_config_defaults(&t->conf, MBEDTLS_SSL_IS_CLIENT, MBEDTLS_SSL_TRANSPORT_STREAM,
                                                MBEDTLS_SSL_PRESET_DEFAULT);
    if (ret) {
        describe(err, errlen, "TLS setup", ret, t);
        return -1;
    }
    mbedtls_ssl_conf_authmode(&t->conf, MBEDTLS_SSL_VERIFY_REQUIRED);
    mbedtls_ssl_conf_ca_chain(&t->conf, &g_ca, NULL);
    mbedtls_ssl_conf_verify(&t->conf, ignore_dates, NULL);
    mbedtls_ssl_conf_rng(&t->conf, mbedtls_ctr_drbg_random, &t->drbg);
    mbedtls_ssl_conf_min_version(&t->conf, MBEDTLS_SSL_MAJOR_VERSION_3, MBEDTLS_SSL_MINOR_VERSION_3);
    mbedtls_ssl_conf_session_tickets(&t->conf, MBEDTLS_SSL_SESSION_TICKETS_ENABLED);
    if ((ret = mbedtls_ssl_setup(&t->ssl, &t->conf)) || (ret = mbedtls_ssl_set_hostname(&t->ssl, g_cfg.name))) {
        describe(err, errlen, "TLS setup", ret, t);
        return -1;
    }

    if ((t->fd = plat_tcp_socket()) < 0 || plat_set_nonblock(t->fd) < 0) {
        snprintf(err, errlen, "no socket");
        return -1;
    }
    int c = plat_connect_start(t->fd, ip, g_cfg.port);
    if (c < 0 || (c == 1 && (wait_io(t->fd, 0, 1, min_u64(deadline, plat_ms() + CONNECT_TIMEOUT_MS)) != 1 ||
                             plat_connect_result(t->fd) != 0))) {
        snprintf(err, errlen, "cannot reach %.60s port %u", g_cfg.host, (unsigned)g_cfg.port);
        plat_lock();
        g_remote_ip = 0; /* resolve again: the address may have changed */
        plat_unlock();
        return -1;
    }
    plat_set_nodelay(t->fd);
    mbedtls_ssl_set_bio(&t->ssl, &t->fd, bio_send, bio_recv, NULL);

    plat_lock();
    int offered = g_have_session && mbedtls_ssl_set_session(&t->ssl, &g_session) == 0;
    plat_unlock();
    while ((ret = mbedtls_ssl_handshake(&t->ssl)) != 0) {
        if (ret == MBEDTLS_ERR_SSL_WANT_READ || ret == MBEDTLS_ERR_SSL_WANT_WRITE) {
            if (wait_io(t->fd, ret == MBEDTLS_ERR_SSL_WANT_READ, ret == MBEDTLS_ERR_SSL_WANT_WRITE, deadline) == 1)
                continue;
            snprintf(err, errlen, "TLS handshake timed out");
        } else {
            describe(err, errlen, "TLS handshake", ret, t);
        }
        if (offered) forget_session();
        return -1;
    }
    remember_session(t);

    unsigned char frame[FRAME_LEN];
    memcpy(frame, "PRW1", 4);
    frame[4] = (unsigned char)op;
    memcpy(frame + 5, g_cfg.token, TOKEN_LEN);
    frame[FRAME_LEN - 1] = '\n';
    ret = tls_write_all(t, frame, sizeof frame, deadline);
    mbedtls_platform_zeroize(frame, sizeof frame);
    if (ret) {
        snprintf(err, errlen, "sending the key failed");
        return -1;
    }
    return 0;
}

/* ------------------------------------------------------------------ discovery answer */

static int fetch_resp(void)
{
    tls_conn *t = malloc(sizeof *t);
    if (!t) return -1;
    tls_init(t);
    char err[LOG_WIDTH - 24];
    uint8_t resp[RESP_LEN];
    uint64_t t0 = plat_ms();
    int ok = tls_open(t, 'D', err, sizeof err) == 0;
    if (ok && tls_read_exact(t, resp, sizeof resp, plat_ms() + TLS_DEADLINE_MS) != 0) {
        snprintf(err, sizeof err, "the PC refused the search (key in wan.txt, or PspRemoteHost not running)");
        ok = 0;
    }
    if (ok && (resp[4] != 1 || memcmp(resp + 144, "NPXS01003_00", 12) != 0)) {
        snprintf(err, sizeof err, "the PC's answer is not a Remote Play host answer");
        ok = 0;
    }
    if (ok) {
        mbedtls_ssl_close_notify(&t->ssl);
        plat_lock();
        memcpy(g_resp, resp, sizeof resp);
        g_resp_valid = 1;
        plat_unlock();
        note("host answer fetched in %lu ms", (unsigned long)(plat_ms() - t0));
    } else {
        note("search failed: %s", err);
    }
    tls_free(t);
    free(t);
    return ok ? 0 : -1;
}

/* ------------------------------------------------------------------ relay */

typedef struct {
    unsigned long long up, down;
    uint64_t first_reply_ms; /* when the first byte from the PC reached the PSP, 0 = none */
} relay_count;

/* Copies both ways until both ends finished. The first byte from the gateway is its 0x01 go-ahead; the PSP's data
 * has already been sent behind the start byte, so a stream costs no extra round trip over the relay.
 * Returns 1 when the gateway closed instead of answering (wrong key, or the PC's PREMO server not running). */
static int relay(int local, tls_conn *t, relay_count *count)
{
    unsigned char *up = malloc(RELAY_BUF), *down = malloc(RELAY_BUF);
    size_t up_off = 0, up_len = 0, dn_off = 0, dn_len = 0;
    int local_eof = 0, remote_eof = 0, local_shut = 0, notify_sent = 0;
    int tls_want_read = 0, tls_want_write = 0, awaiting_go = 1, refused = 0;
    uint64_t linger_until = 0;
    if (!up || !down) goto out;
    plat_set_nonblock(local);
    plat_set_nodelay(local);

    while (!g_quit) {
        int progress = 0;
        tls_want_read = tls_want_write = 0;

        /* Funnel -> PSP */
        if (!remote_eof && dn_len == 0) {
            int r = mbedtls_ssl_read(&t->ssl, down, RELAY_BUF);
            if (r > 0) {
                dn_off = awaiting_go ? 1 : 0;
                dn_len = (size_t)r - dn_off;
                if (awaiting_go && down[0] != 1) {
                    refused = 1;
                    break;
                }
                awaiting_go = 0;
                progress = 1;
            } else if (r == 0 || r == MBEDTLS_ERR_SSL_PEER_CLOSE_NOTIFY || r == MBEDTLS_ERR_SSL_CONN_EOF) {
                if (awaiting_go) {
                    refused = 1;
                    break;
                }
                remote_eof = progress = 1;
            } else if (r == MBEDTLS_ERR_SSL_WANT_READ) {
                tls_want_read = 1;
            } else if (r == MBEDTLS_ERR_SSL_WANT_WRITE) {
                tls_want_write = 1;
            } else {
                break;
            }
        }
        if (dn_len) {
            int r = plat_send(local, down + dn_off, dn_len);
            if (r > 0) {
                if (!count->first_reply_ms) count->first_reply_ms = plat_ms();
                dn_off += r;
                dn_len -= r;
                count->down += r;
                progress = 1;
            } else if (r != PLAT_AGAIN) {
                break;
            }
        }
        if (remote_eof && !dn_len && !local_shut) {
            plat_shutdown_wr(local);
            local_shut = progress = 1;
        }

        /* PSP -> Funnel */
        if (!local_eof && up_len == 0) {
            int r = plat_recv(local, up, RELAY_BUF);
            if (r > 0) {
                up_off = 0;
                up_len = (size_t)r;
                progress = 1;
            } else if (r == 0) {
                local_eof = progress = 1;
            } else if (r != PLAT_AGAIN) {
                break;
            }
        }
        if (up_len) {
            int r = mbedtls_ssl_write(&t->ssl, up + up_off, up_len);
            if (r > 0) {
                up_off += r;
                up_len -= r;
                count->up += r;
                progress = 1;
            } else if (r == MBEDTLS_ERR_SSL_WANT_WRITE) {
                tls_want_write = 1;
            } else if (r == MBEDTLS_ERR_SSL_WANT_READ) {
                tls_want_read = 1;
            } else {
                break;
            }
        }
        if (local_eof && !up_len && !notify_sent) {
            int r = mbedtls_ssl_close_notify(&t->ssl);
            if (r == 0) {
                notify_sent = progress = 1;
            } else if (r == MBEDTLS_ERR_SSL_WANT_WRITE) {
                tls_want_write = 1;
            } else if (r != MBEDTLS_ERR_SSL_WANT_READ) {
                break;
            }
        }

        if (local_eof && remote_eof && !up_len && !dn_len) break;
        /* The PC finished and the PSP was told; give the PSP a while to close its end. */
        if (remote_eof && local_shut) {
            if (!linger_until) linger_until = plat_ms() + LINGER_MS;
            if (plat_ms() >= linger_until) break;
        }
        if (progress) continue;

        plat_pollfd p[2] = {
            {local, !local_eof && up_len == 0, dn_len > 0, 0, 0},
            {t->fd, tls_want_read, tls_want_write, 0, 0},
        };
        if (plat_wait(p, 2, TICK_MS) < 0) break;
    }
out:
    free(up);
    free(down);
    return refused;
}

/* ------------------------------------------------------------------ ready connections */

/* Opening a TLS connection over the Funnel relay takes seconds, longer than the PSP's 3 s pad timeout. Once the PSP has
 * searched here (it chose "via Internet"), a couple of authenticated connections wait at the gateway ('P'); a stream then
 * only sends one byte ('T'). The gateway drops an unused one after 60 s, so they are replaced after 40 s. */
#define POOL_SIZE 2
#define POOL_MAX_AGE_MS 40000

static struct {
    tls_conn *t;
    uint64_t born;
} g_pool[POOL_SIZE];
static volatile int g_want_pool;

static void pool_close(tls_conn *t)
{
    mbedtls_ssl_close_notify(&t->ssl);
    tls_free(t);
    free(t);
}

/* The gateway sends nothing on a ready connection: anything readable means it was closed. */
static int still_open(const tls_conn *t)
{
    plat_pollfd p = {t->fd, 1, 0, 0, 0};
    return plat_wait(&p, 1, 0) == 0;
}

static tls_conn *pool_take(void)
{
    for (;;) {
        tls_conn *t = NULL;
        uint64_t born = 0;
        plat_lock();
        if (g_pool_count) {
            g_pool_count--;
            t = g_pool[g_pool_count].t;
            born = g_pool[g_pool_count].born;
            g_dirty = 1;
        }
        plat_unlock();
        if (!t) return NULL;
        int old = plat_ms() - born >= POOL_MAX_AGE_MS;
        if (!old && still_open(t)) return t;
        note("dropped a ready connection (%s)", old ? "too old" : "closed by the other end");
        pool_close(t);
    }
}

/* Control thread only: replaces old ready connections and tops the pool up. */
static void pool_fill(void)
{
    tls_conn *old[POOL_SIZE];
    int n_old = 0;
    plat_lock();
    uint64_t now = plat_ms();
    for (int i = 0; i < g_pool_count;) {
        if (now - g_pool[i].born >= POOL_MAX_AGE_MS) {
            old[n_old++] = g_pool[i].t;
            g_pool[i] = g_pool[--g_pool_count];
        } else {
            i++;
        }
    }
    int missing = POOL_SIZE - g_pool_count;
    plat_unlock();
    for (int i = 0; i < n_old; i++) pool_close(old[i]);
    while (missing-- > 0 && !g_quit) {
        tls_conn *t = malloc(sizeof *t);
        if (!t) return;
        tls_init(t);
        char err[LOG_WIDTH - 24];
        if (tls_open(t, 'P', err, sizeof err) != 0) {
            note("ready connection failed: %s", err);
            tls_free(t);
            free(t);
            return;
        }
        plat_lock();
        if (g_pool_count < POOL_SIZE) {
            g_pool[g_pool_count].t = t;
            g_pool[g_pool_count].born = plat_ms();
            g_pool_count++;
            t = NULL;
        }
        g_dirty = 1;
        plat_unlock();
        if (t) pool_close(t);
    }
}

static void pool_drain(void)
{
    tls_conn *all[POOL_SIZE];
    plat_lock();
    int n = g_pool_count;
    for (int i = 0; i < n; i++) all[i] = g_pool[i].t;
    g_pool_count = 0;
    plat_unlock();
    for (int i = 0; i < n; i++) pool_close(all[i]);
}

/* ------------------------------------------------------------------ streams */

static void stream_thread(void *arg)
{
    int local = (int)(intptr_t)arg;
    char err[LOG_WIDTH - 24];
    relay_count count = {0, 0, 0};
    int ok = 0, ready = 0;
    uint64_t t0 = plat_ms();
    tls_conn *t = pool_take();
    if (t) {
        static const unsigned char start = 'T';
        if (tls_write_all(t, &start, 1, plat_ms() + TLS_DEADLINE_MS) == 0) {
            ready = 1;
        } else {
            tls_free(t);
            free(t);
            t = NULL;
        }
    }
    if (!t && (t = malloc(sizeof *t)) != NULL) {
        tls_init(t);
        if (tls_open(t, 'T', err, sizeof err) != 0) {
            note("stream failed: %s", err);
            tls_free(t);
            free(t);
            t = NULL;
        }
    }
    if (t) {
        if (relay(local, t, &count)) {
            note("stream refused by the PC (key in wan.txt, or PspRemoteHost not running)");
        } else {
            ok = 1;
            note("stream (%s): first reply after %ld ms, %lu KB up, %lu KB down", ready ? "ready connection" : "new connection",
                 count.first_reply_ms ? (long)(count.first_reply_ms - t0) : -1L, (unsigned long)(count.up / 1024),
                 (unsigned long)(count.down / 1024));
        }
        tls_free(t);
        free(t);
    }
    plat_close(local);
    plat_lock();
    if (!ok) g_stat.failed++;
    g_stat.up += count.up;
    g_stat.down += count.down;
    g_streams--;
    g_threads--;
    g_dirty = 1;
    plat_unlock();
}

/* ------------------------------------------------------------------ local endpoint */

/* Remote Play runs on this PSP, so it reaches port 9293 through loopback or through the PSP's own Wi-Fi address,
 * whichever the network stack delivers (the self-test finds out). The port listens on every address; everything
 * from other devices on the Wi-Fi is turned away. */
#define LOOPBACK_IP 0x7f000001u
#define PROBE_LOOPBACK 1
#define PROBE_OWN 2
#define PROBE_BROADCAST 4

static void ip_text(uint32_t ip, char out[16])
{
    snprintf(out, 16, "%u.%u.%u.%u", (unsigned)(ip >> 24), (unsigned)(ip >> 16 & 255), (unsigned)(ip >> 8 & 255),
             (unsigned)(ip & 255));
}

static int local_peer(uint32_t ip)
{
    plat_lock();
    int ok = ip == LOOPBACK_IP || (g_own_ip && ip == g_own_ip);
    plat_unlock();
    return ok;
}

static void note_foreign(uint32_t ip, const char *what)
{
    plat_lock();
    unsigned n = ++g_stat.foreign;
    g_dirty = 1;
    plat_unlock();
    if (n <= 3) {
        char text[16];
        ip_text(ip, text);
        note("ignored %s from %s (another device)", what, text);
    }
}

static int open_udp(void)
{
    int s = plat_udp_socket();
    if (s < 0) return -1;
    if (plat_set_nonblock(s) < 0 || plat_bind_any(s, plat_local_port()) < 0) {
        plat_close(s);
        return -1;
    }
    return s;
}

static int open_tcp(void)
{
    int s = plat_tcp_socket();
    if (s < 0) return -1;
    if (plat_set_nonblock(s) < 0 || plat_bind_any(s, plat_local_port()) < 0 || plat_listen(s, 8) < 0) {
        plat_close(s);
        return -1;
    }
    return s;
}

static void on_datagram(int udp)
{
    uint8_t buf[64];
    uint32_t ip;
    uint16_t port;
    int n = plat_recvfrom4(udp, buf, sizeof buf, &ip, &port);
    if (n < 0) return;
    if (!local_peer(ip)) {
        note_foreign(ip, "a datagram");
    } else if (n == 4 && memcmp(buf, "PRB", 3) == 0 && buf[3] >= '1' && buf[3] <= '3') {
        plat_lock();
        g_probe_bits |= 1 << (buf[3] - '1');
        plat_unlock();
    } else if (n >= 4 && memcmp(buf, "SRCH", 4) == 0 && g_route && !*g_route->selected) {
        /* "via private network" broadcasts its search and this port hears it too (self-test: broadcast delivered).
         * Leave it to the PC on the same Wi-Fi: answering it would pull a home session through the Funnel relay. */
        plat_lock();
        unsigned left = ++g_stat.private_srch;
        g_dirty = 1;
        plat_unlock();
        if (left == 1) note("left a private-network search to the PC on this Wi-Fi (only \"via Internet\" is answered)");
    } else if (n >= 4 && memcmp(buf, "SRCH", 4) == 0) {
        uint8_t resp[RESP_LEN];
        plat_lock();
        int have = g_resp_valid;
        if (have) memcpy(resp, g_resp, sizeof resp);
        g_stat.srch++;
        g_want_pool = 1; /* the PSP chose "via Internet": keep connections ready from now on */
        if (have) g_stat.answered++;
        g_dirty = 1;
        plat_unlock();
        if (have) plat_sendto4(udp, resp, sizeof resp, ip, port);
        else g_fetch_now = 1;
    } else {
        note("unexpected %d-byte datagram on port %u", n, (unsigned)plat_local_port());
    }
}

static void on_connection(int tcp)
{
    uint32_t ip = 0;
    int s = plat_accept(tcp, &ip);
    if (s < 0) return;
    if (!local_peer(ip)) {
        plat_close(s);
        note_foreign(ip, "a connection");
        return;
    }
    plat_lock();
    int allowed = g_streams < MAX_STREAMS;
    if (allowed) {
        g_streams++;
        g_threads++;
        g_stat.streams++;
    } else {
        g_stat.refused++;
    }
    g_dirty = 1;
    plat_unlock();
    if (!allowed) {
        plat_close(s);
    } else if (plat_thread_start("PremoWanStream", stream_thread, (void *)(intptr_t)s, STREAM_STACK_KB) != 0) {
        plat_close(s);
        plat_lock();
        g_streams--;
        g_threads--;
        g_stat.failed++;
        plat_unlock();
    }
}

static void listener_thread(void *arg)
{
    (void)arg;
    int udp = -1, tcp = -1, reported = 0;
    while (!g_quit) {
        if (udp < 0) udp = open_udp();
        if (tcp < 0) tcp = open_tcp();
        if (udp < 0 || tcp < 0) {
            if (!reported) note("waiting to open port %u (network not started yet?)", (unsigned)plat_local_port());
            reported = 1;
            plat_sleep_ms(500);
            continue;
        }
        if (reported != 2) {
            note("listening on port %u", (unsigned)plat_local_port());
            plat_lock();
            g_listening = 1;
            plat_unlock();
        }
        reported = 2;

        plat_pollfd p[2] = {{udp, 1, 0, 0, 0}, {tcp, 1, 0, 0, 0}};
        if (plat_wait(p, 2, TICK_MS) < 0) {
            plat_close(udp);
            plat_close(tcp);
            udp = tcp = -1;
            reported = 0;
            plat_lock();
            g_listening = 0;
            plat_unlock();
            plat_sleep_ms(500);
            continue;
        }
        if (p[0].readable) on_datagram(udp);
        if (p[1].readable) on_connection(tcp);
    }
    if (udp >= 0) plat_close(udp);
    if (tcp >= 0) plat_close(tcp);
    plat_lock();
    g_listening = 0;
    g_threads--;
    plat_unlock();
}

static const char *outcome(int got, int sent, int bit)
{
    return got & bit ? "delivered" : sent & bit ? "not delivered" : "send failed";
}

/* Sends a datagram to port 9293 through loopback, the own address and broadcast, sees which arrive, and points
 * Remote Play's Internet search at the first address that works. Runs whenever Wi-Fi connects. */
static void self_test(const bridge_route *route)
{
    uint32_t own = plat_own_ip();
    plat_lock();
    g_own_ip = own;
    g_probe_bits = 0;
    plat_unlock();
    char own_text[16] = "-";
    if (own) ip_text(own, own_text);
    int s = plat_udp_socket();
    if (s < 0) {
        note("self-test: no socket");
        return;
    }
    plat_set_broadcast(s);
    uint16_t port = plat_local_port();
    int sent = 0, got = 0;
    if (plat_sendto4(s, "PRB1", 4, LOOPBACK_IP, port) == 4) sent |= PROBE_LOOPBACK;
    if (own && plat_sendto4(s, "PRB2", 4, own, port) == 4) sent |= PROBE_OWN;
    if (plat_sendto4(s, "PRB3", 4, 0xffffffffu, port) == 4) sent |= PROBE_BROADCAST;
    for (int i = 0; i < 10 && (got & sent) != sent; i++) {
        plat_sleep_ms(100);
        plat_lock();
        got = g_probe_bits;
        plat_unlock();
    }
    plat_close(s);
    note("self-test: 127.0.0.1 %s; own address %s %s; broadcast %s", outcome(got, sent, PROBE_LOOPBACK), own_text,
         own ? outcome(got, sent, PROBE_OWN) : "unknown", outcome(got, sent, PROBE_BROADCAST));

    const char *target = got & PROBE_LOOPBACK ? "127.0.0.1" : got & PROBE_OWN ? own_text : NULL;
    if (!target) {
        note("no address of this PSP reaches port %u: Remote Play's search cannot arrive", (unsigned)port);
    } else if (route && strncmp(route->host, target, 16) != 0) {
        memcpy(route->host, target, strlen(target) + 1);
        note("Remote Play's Internet search now goes to %s", target);
    }
    plat_lock();
    snprintf(g_route_text, sizeof g_route_text, "%s", target ? target : "nowhere");
    g_dirty = 1;
    plat_unlock();
}

/* premo_direct's route counts every search Remote Play starts; it tells "never searched" from "search lost". */
static void watch_route(const bridge_route *route, uint32_t *seen)
{
    uint32_t n = *route->searches;
    if (n == *seen) return;
    *seen = n;
    char host[16];
    memcpy(host, route->host, sizeof host);
    host[sizeof host - 1] = 0;
    note("Remote Play started search %lu (%s, to %s)", (unsigned long)n,
         *route->selected ? "via Internet" : "private network", *route->selected ? host : "its own choice");
}

/* ------------------------------------------------------------------ control */

void bridge_request_stop(void) { g_quit = 1; }

void bridge_run(const uint8_t *seed, const bridge_route *route)
{
    g_route = route;
    g_t0 = plat_ms();
    mbedtls_x509_crt_init(&g_ca);
    mbedtls_ssl_session_init(&g_session);
    int ready = 0;
    if (!seed) {
        note("started without the hardware random seed; not running");
    } else {
        memcpy(g_master, seed, sizeof g_master);
        ready = load_config() && load_roots();
    }
    set_state(ready ? "waiting for Wi-Fi" : "configuration error (see below)");
    time_t clock_now = time(NULL);
    struct tm utc;
    if (gmtime_r(&clock_now, &utc))
        note("PSP clock: %04d-%02d-%02d %02d:%02d UTC (certificate dates are not checked)", utc.tm_year + 1900,
             utc.tm_mon + 1, utc.tm_mday, utc.tm_hour, utc.tm_min);
    if (!route) note("premo_direct.prx did not pass its route: Remote Play's search target cannot be checked");
    if (ready) {
        plat_lock();
        g_threads++;
        plat_unlock();
        if (plat_thread_start("PremoWanListen", listener_thread, NULL, 16) != 0) {
            plat_lock();
            g_threads--;
            plat_unlock();
            note("cannot start the listener thread");
            set_state("error");
            ready = 0;
        }
    }

    uint64_t next_try = 0, last_write = 0, net_since = 0;
    int backoff = 2000, net_was = 0, failures = 0, tested = 0;
    uint32_t seen_searches = 0;
    while (!g_quit) {
        uint64_t now = plat_ms();
        if (ready) {
            int net = plat_net_ready();
            if (net != net_was) {
                note(net ? "Wi-Fi connected" : "Wi-Fi not connected");
                net_was = net;
                next_try = now;
                net_since = now;
            }
            /* first, before the slow lookups: Remote Play searches right after Wi-Fi connects */
            if (!net) {
                tested = 0;
            } else if (!tested) {
                plat_lock();
                int listening = g_listening;
                plat_unlock();
                if (listening) {
                    self_test(route);
                    tested = 1;
                }
            }
            if (route) watch_route(route, &seen_searches);
            plat_lock();
            int have_ip = g_remote_ip != 0, have_resp = g_resp_valid;
            plat_unlock();
            if (!net) {
                set_state("waiting for Wi-Fi");
                pool_drain();
            } else if (!tested && now - net_since < 2000) {
                /* the self-test runs first (the listener may need a moment): the lookups below take seconds */
            } else if (now >= next_try || (g_fetch_now && !have_resp)) {
                g_fetch_now = 0;
                if (!have_ip) {
                    set_state("looking up the PC's address");
                    have_ip = resolve() == 0;
                }
                if (have_ip && !have_resp) {
                    set_state("asking the PC for its Remote Play answer");
                    have_resp = fetch_resp() == 0;
                }
                if (have_ip && have_resp) {
                    set_state("ready: choose \"via Internet\" on the PSP");
                    failures = 0;
                    backoff = 2000;
                    next_try = (uint64_t)-1;
                } else {
                    set_state("cannot reach the PC yet (retrying)");
                    if (++failures >= 3) {
                        plat_lock();
                        g_remote_ip = 0;
                        plat_unlock();
                        failures = 0;
                    }
                    next_try = plat_ms() + backoff;
                    if (backoff < 15000) backoff *= 2;
                }
            }
            plat_lock();
            int usable = net && g_remote_ip != 0 && g_resp_valid;
            plat_unlock();
            if (usable && g_want_pool) pool_fill();
        }
        plat_lock();
        int dirty = g_dirty;
        plat_unlock();
        if (dirty && plat_ms() - last_write >= 1000) {
            write_status();
            last_write = plat_ms();
        }
        plat_sleep_ms(100);
    }

    pool_drain();
    for (int i = 0; i < 50; i++) {
        plat_lock();
        int alive = g_threads;
        plat_unlock();
        if (!alive) break;
        plat_sleep_ms(100);
    }
    set_state("stopped");
    note("stopped");
    write_status();
    plat_lock();
    if (g_have_session) mbedtls_ssl_session_free(&g_session);
    g_have_session = 0;
    plat_unlock();
    mbedtls_x509_crt_free(&g_ca);
    mbedtls_platform_zeroize(g_master, sizeof g_master);
    mbedtls_platform_zeroize(&g_cfg, sizeof g_cfg);
}
