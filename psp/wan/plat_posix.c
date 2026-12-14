/* POSIX platform layer: runs the same bridge on Linux for psp/wan/test_bridge.py.
 * Environment: PREMO_WAN_DIR (with trailing '/'), PREMO_WAN_LOCAL_PORT, PREMO_WAN_REMOTE_PORT,
 * PREMO_WAN_DNS ("a.b.c.d:port"). */
#define _GNU_SOURCE
#include <arpa/inet.h>
#include <errno.h>
#include <fcntl.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <pthread.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

#include "bridge.h"
#include "plat.h"

static pthread_mutex_t g_mutex = PTHREAD_MUTEX_INITIALIZER;

void plat_lock(void) { pthread_mutex_lock(&g_mutex); }
void plat_unlock(void) { pthread_mutex_unlock(&g_mutex); }

uint64_t plat_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000 + (uint64_t)ts.tv_nsec / 1000000;
}

void plat_sleep_ms(int ms)
{
    struct timespec ts = {ms / 1000, (long)(ms % 1000) * 1000000};
    nanosleep(&ts, NULL);
}

typedef struct {
    void (*fn)(void *);
    void *arg;
} trampoline;

static void *thread_entry(void *p)
{
    trampoline t = *(trampoline *)p;
    free(p);
    t.fn(t.arg);
    return NULL;
}

int plat_thread_start(const char *name, void (*fn)(void *), void *arg, int stack_kb)
{
    (void)name;
    trampoline *t = malloc(sizeof *t);
    if (!t) return -1;
    t->fn = fn;
    t->arg = arg;
    pthread_attr_t attr;
    pthread_attr_init(&attr);
    pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED);
    pthread_attr_setstacksize(&attr, (size_t)(stack_kb < 64 ? 64 : stack_kb) * 1024);
    pthread_t th;
    int r = pthread_create(&th, &attr, thread_entry, t);
    pthread_attr_destroy(&attr);
    if (r) free(t);
    return r ? -1 : 0;
}

static int env_port(const char *name, int fallback)
{
    const char *v = getenv(name);
    return v ? atoi(v) : fallback;
}

const char *plat_dir(void)
{
    const char *d = getenv("PREMO_WAN_DIR");
    return d ? d : "./";
}
uint16_t plat_local_port(void) { return (uint16_t)env_port("PREMO_WAN_LOCAL_PORT", 9293); }
int plat_net_ready(void) { return 1; }

int plat_dns_servers(uint32_t ip[2], uint16_t port[2])
{
    const char *v = getenv("PREMO_WAN_DNS");
    char host[64];
    int p = 53;
    if (!v || sscanf(v, "%63[0-9.]:%d", host, &p) < 1) return 0;
    struct in_addr a;
    if (inet_pton(AF_INET, host, &a) != 1) return 0;
    ip[0] = ntohl(a.s_addr);
    port[0] = (uint16_t)p;
    return 1;
}

uint32_t plat_own_ip(void)
{
    const char *v = getenv("PREMO_WAN_OWN_IP");
    struct in_addr a;
    return v && inet_pton(AF_INET, v, &a) == 1 ? ntohl(a.s_addr) : 0;
}

static struct sockaddr_in addr4(uint32_t ip, uint16_t port)
{
    struct sockaddr_in a;
    memset(&a, 0, sizeof a);
    a.sin_family = AF_INET;
    a.sin_port = htons(port);
    a.sin_addr.s_addr = htonl(ip);
    return a;
}

static int again(void) { return errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR || errno == EINPROGRESS; }

int plat_tcp_socket(void) { return socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0); }
int plat_udp_socket(void) { return socket(AF_INET, SOCK_DGRAM | SOCK_CLOEXEC, 0); }
int plat_set_nonblock(int s) { return fcntl(s, F_SETFL, fcntl(s, F_GETFL) | O_NONBLOCK); }

int plat_set_nodelay(int s)
{
    int one = 1;
    return setsockopt(s, IPPROTO_TCP, TCP_NODELAY, &one, sizeof one);
}

int plat_set_broadcast(int s)
{
    int one = 1;
    return setsockopt(s, SOL_SOCKET, SO_BROADCAST, &one, sizeof one);
}

int plat_bind_any(int s, uint16_t port)
{
    int one = 1;
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    struct sockaddr_in a = addr4(0, port);
    return bind(s, (struct sockaddr *)&a, sizeof a);
}

int plat_listen(int s, int backlog) { return listen(s, backlog); }

int plat_accept(int s, uint32_t *ip)
{
    struct sockaddr_in a;
    socklen_t len = sizeof a;
    memset(&a, 0, sizeof a);
    int r = accept4(s, (struct sockaddr *)&a, &len, SOCK_CLOEXEC);
    *ip = ntohl(a.sin_addr.s_addr);
    return r;
}

int plat_connect_start(int s, uint32_t ip, uint16_t port)
{
    struct sockaddr_in a = addr4(ip, port);
    if (connect(s, (struct sockaddr *)&a, sizeof a) == 0) return 0;
    return again() ? 1 : -1;
}

int plat_connect_result(int s)
{
    int err = 0;
    socklen_t len = sizeof err;
    if (getsockopt(s, SOL_SOCKET, SO_ERROR, &err, &len) < 0) return -1;
    return err;
}

int plat_recv(int s, void *buf, size_t len)
{
    ssize_t r = recv(s, buf, len, 0);
    if (r >= 0) return (int)r;
    return again() ? PLAT_AGAIN : PLAT_ERR;
}

int plat_send(int s, const void *buf, size_t len)
{
    ssize_t r = send(s, buf, len, MSG_NOSIGNAL);
    if (r >= 0) return (int)r;
    return again() ? PLAT_AGAIN : PLAT_ERR;
}

int plat_recvfrom4(int s, void *buf, size_t len, uint32_t *ip, uint16_t *port)
{
    struct sockaddr_in a;
    socklen_t alen = sizeof a;
    ssize_t r = recvfrom(s, buf, len, 0, (struct sockaddr *)&a, &alen);
    if (r < 0) return again() ? PLAT_AGAIN : PLAT_ERR;
    *ip = ntohl(a.sin_addr.s_addr);
    *port = ntohs(a.sin_port);
    return (int)r;
}

int plat_sendto4(int s, const void *buf, size_t len, uint32_t ip, uint16_t port)
{
    struct sockaddr_in a = addr4(ip, port);
    ssize_t r = sendto(s, buf, len, 0, (struct sockaddr *)&a, sizeof a);
    if (r >= 0) return (int)r;
    return again() ? PLAT_AGAIN : PLAT_ERR;
}

void plat_shutdown_wr(int s) { shutdown(s, SHUT_WR); }
void plat_close(int s) { close(s); }

int plat_wait(plat_pollfd *fds, int n, int timeout_ms)
{
    struct pollfd p[8];
    for (int i = 0; i < n; i++) {
        p[i].fd = fds[i].want_read || fds[i].want_write ? fds[i].fd : -1;
        p[i].events = (short)((fds[i].want_read ? POLLIN : 0) | (fds[i].want_write ? POLLOUT : 0));
        p[i].revents = 0;
    }
    int r = poll(p, (nfds_t)n, timeout_ms);
    if (r < 0) return errno == EINTR ? 0 : -1;
    int ready = 0;
    for (int i = 0; i < n; i++) {
        short ev = p[i].revents;
        fds[i].readable = fds[i].want_read && (ev & (POLLIN | POLLHUP | POLLERR));
        fds[i].writable = fds[i].want_write && (ev & (POLLOUT | POLLERR));
        if (!fds[i].want_read && (ev & (POLLHUP | POLLERR))) fds[i].writable = fds[i].want_write;
        ready += fds[i].readable || fds[i].writable;
    }
    return ready;
}

static void on_signal(int sig)
{
    (void)sig;
    bridge_request_stop();
}

int main(void)
{
    uint8_t seed[BRIDGE_SEED_LEN];
    FILE *f = fopen("/dev/urandom", "rb");
    if (!f || fread(seed, 1, sizeof seed, f) != sizeof seed) return 1;
    fclose(f);
    signal(SIGTERM, on_signal);
    signal(SIGINT, on_signal);
    signal(SIGPIPE, SIG_IGN);
    /* stands in for the route block premo_direct.prx patches into Remote Play */
    static uint32_t selected = 1, searches;
    static char host[16] = "127.0.0.1";
    const char *start = getenv("PREMO_WAN_ROUTE_HOST");
    if (start) snprintf(host, sizeof host, "%s", start);
    const char *chosen = getenv("PREMO_WAN_ROUTE_SELECTED"); /* 0: the user picked "via private network" */
    if (chosen) selected = (uint32_t)atoi(chosen);
    bridge_route route = {&selected, &searches, host};
    bridge_run(seed, &route);
    return 0;
}
