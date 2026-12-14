/* PSP platform layer and module entry points of premo_wan.prx (user mode, loaded into the VSH by
 * premo_direct.prx while Remote Play runs). Uses only what Remote Play itself has initialised:
 * sceNetInet sockets and the access point state; no network init/term here. */
#include <pspkernel.h>
#include <pspnet_apctl.h>
#include <pspnet_inet.h>
#include <pspsdk.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <sys/select.h>
#include <sys/socket.h>
#include <errno.h>
#include <string.h>

#include <mbedtls/platform_util.h>

#include "bridge.h"
#include "plat.h"

PSP_MODULE_INFO("PremoWan660Go", 0, 1, 0);
PSP_MAIN_THREAD_ATTR(PSP_THREAD_ATTR_USER);
PSP_MAIN_THREAD_STACK_SIZE_KB(32);
PSP_MAIN_THREAD_PRIORITY(0x30);
PSP_MAIN_THREAD_NAME("PremoWanCtl");
PSP_HEAP_SIZE_KB(1024);

void __psp_free_heap(void);

static SceUID g_sema = -1;
static volatile int g_main_done;

void plat_lock(void) { sceKernelWaitSema(g_sema, 1, NULL); }
void plat_unlock(void) { sceKernelSignalSema(g_sema, 1); }
uint64_t plat_ms(void) { return (uint64_t)sceKernelGetSystemTimeWide() / 1000; }
void plat_sleep_ms(int ms) { sceKernelDelayThread((SceUInt)ms * 1000); }

typedef struct {
    void (*fn)(void *);
    void *arg;
} trampoline;

static int thread_entry(SceSize args, void *argp)
{
    (void)args;
    trampoline t = *(trampoline *)argp;
    t.fn(t.arg);
    sceKernelExitDeleteThread(0);
    return 0;
}

int plat_thread_start(const char *name, void (*fn)(void *), void *arg, int stack_kb)
{
    SceUID th = sceKernelCreateThread(name, thread_entry, 0x20, stack_kb * 1024, PSP_THREAD_ATTR_USER, NULL);
    if (th < 0) return -1;
    trampoline t = {fn, arg};
    if (sceKernelStartThread(th, sizeof t, &t) < 0) {
        sceKernelDeleteThread(th);
        return -1;
    }
    return 0;
}

/* The folder this module was loaded from, like premo_direct.prx finds it: PSP Go system storage, else the Memory Stick. */
const char *plat_dir(void)
{
    static const char *dir;
    if (!dir) {
        SceIoStat st;
        dir = sceIoGetstat("ef0:/seplugins/premo_direct/premo_wan.prx", &st) >= 0 ? "ef0:/seplugins/premo_direct/"
                                                                               : "ms0:/seplugins/premo_direct/";
    }
    return dir;
}
uint16_t plat_local_port(void) { return 9293; }

int plat_net_ready(void)
{
    int state = 0;
    return sceNetApctlGetState(&state) == 0 && state == PSP_NET_APCTL_STATE_GOT_IP;
}

static int parse_ipv4(const char *s, uint32_t *out)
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

int plat_dns_servers(uint32_t ip[2], uint16_t port[2])
{
    static const int codes[2] = {PSP_NET_APCTL_INFO_PRIMDNS, PSP_NET_APCTL_INFO_SECDNS};
    int n = 0;
    for (int i = 0; i < 2; i++) {
        SceNetApctlInfo info;
        memset(&info, 0, sizeof info);
        if (sceNetApctlGetInfo(codes[i], &info) != 0) continue;
        info.primaryDns[sizeof info.primaryDns - 1] = 0; /* union: same storage for both codes */
        if (parse_ipv4(info.primaryDns, &ip[n])) port[n++] = 53;
    }
    return n;
}

uint32_t plat_own_ip(void)
{
    SceNetApctlInfo info;
    memset(&info, 0, sizeof info);
    if (sceNetApctlGetInfo(PSP_NET_APCTL_INFO_IP, &info) != 0) return 0;
    info.ip[sizeof info.ip - 1] = 0;
    uint32_t ip;
    return parse_ipv4(info.ip, &ip) ? ip : 0;
}

static uint16_t be16(uint16_t v) { return (uint16_t)(v << 8 | v >> 8); }
static uint32_t be32(uint32_t v) { return v << 24 | (v & 0xFF00) << 8 | (v >> 8 & 0xFF00) | v >> 24; }

static struct sockaddr_in addr4(uint32_t ip, uint16_t port)
{
    struct sockaddr_in a;
    memset(&a, 0, sizeof a);
    a.sin_len = sizeof a;
    a.sin_family = AF_INET;
    a.sin_port = be16(port);
    a.sin_addr.s_addr = be32(ip);
    return a;
}

static int again(void)
{
    int e = sceNetInetGetErrno();
    return e == EAGAIN || e == EWOULDBLOCK || e == EINTR || e == EINPROGRESS;
}

int plat_tcp_socket(void) { return sceNetInetSocket(AF_INET, SOCK_STREAM, 0); }
int plat_udp_socket(void) { return sceNetInetSocket(AF_INET, SOCK_DGRAM, 0); }

int plat_set_nonblock(int s)
{
    int one = 1;
    return sceNetInetSetsockopt(s, SOL_SOCKET, SO_NONBLOCK, &one, sizeof one);
}

int plat_set_nodelay(int s)
{
    int one = 1;
    return sceNetInetSetsockopt(s, IPPROTO_TCP, TCP_NODELAY, &one, sizeof one);
}

int plat_set_broadcast(int s)
{
    int one = 1;
    return sceNetInetSetsockopt(s, SOL_SOCKET, SO_BROADCAST, &one, sizeof one);
}

int plat_bind_any(int s, uint16_t port)
{
    int one = 1;
    sceNetInetSetsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    struct sockaddr_in a = addr4(0, port);
    return sceNetInetBind(s, (struct sockaddr *)&a, sizeof a);
}

int plat_listen(int s, int backlog) { return sceNetInetListen(s, backlog); }

int plat_accept(int s, uint32_t *ip)
{
    struct sockaddr_in a;
    socklen_t len = sizeof a;
    memset(&a, 0, sizeof a);
    int r = sceNetInetAccept(s, (struct sockaddr *)&a, &len);
    *ip = be32(a.sin_addr.s_addr);
    return r;
}

int plat_connect_start(int s, uint32_t ip, uint16_t port)
{
    struct sockaddr_in a = addr4(ip, port);
    if (sceNetInetConnect(s, (struct sockaddr *)&a, sizeof a) == 0) return 0;
    return again() ? 1 : -1;
}

int plat_connect_result(int s)
{
    int err = 0;
    socklen_t len = sizeof err;
    if (sceNetInetGetsockopt(s, SOL_SOCKET, SO_ERROR, &err, &len) < 0) return -1;
    return err;
}

int plat_recv(int s, void *buf, size_t len)
{
    int r = (int)sceNetInetRecv(s, buf, len, 0);
    if (r >= 0) return r;
    return again() ? PLAT_AGAIN : PLAT_ERR;
}

int plat_send(int s, const void *buf, size_t len)
{
    int r = (int)sceNetInetSend(s, buf, len, 0);
    if (r >= 0) return r;
    return again() ? PLAT_AGAIN : PLAT_ERR;
}

int plat_recvfrom4(int s, void *buf, size_t len, uint32_t *ip, uint16_t *port)
{
    struct sockaddr_in a;
    socklen_t alen = sizeof a;
    int r = (int)sceNetInetRecvfrom(s, buf, len, 0, (struct sockaddr *)&a, &alen);
    if (r < 0) return again() ? PLAT_AGAIN : PLAT_ERR;
    *ip = be32(a.sin_addr.s_addr);
    *port = be16(a.sin_port);
    return r;
}

int plat_sendto4(int s, const void *buf, size_t len, uint32_t ip, uint16_t port)
{
    struct sockaddr_in a = addr4(ip, port);
    int r = (int)sceNetInetSendto(s, buf, len, 0, (struct sockaddr *)&a, sizeof a);
    if (r >= 0) return r;
    return again() ? PLAT_AGAIN : PLAT_ERR;
}

void plat_shutdown_wr(int s) { sceNetInetShutdown(s, SHUT_WR); }
void plat_close(int s) { sceNetInetClose(s); }

int plat_wait(plat_pollfd *fds, int n, int timeout_ms)
{
    fd_set r, w;
    FD_ZERO(&r);
    FD_ZERO(&w);
    int maxfd = -1;
    for (int i = 0; i < n; i++) {
        fds[i].readable = fds[i].writable = 0;
        if (fds[i].want_read) FD_SET(fds[i].fd, &r);
        if (fds[i].want_write) FD_SET(fds[i].fd, &w);
        if ((fds[i].want_read || fds[i].want_write) && fds[i].fd > maxfd) maxfd = fds[i].fd;
    }
    if (maxfd < 0) {
        plat_sleep_ms(timeout_ms);
        return 0;
    }
    SceNetInetTimeval tv = {(uint32_t)timeout_ms / 1000, (uint32_t)timeout_ms % 1000 * 1000};
    int ret = sceNetInetSelect(maxfd + 1, &r, &w, NULL, &tv);
    if (ret < 0) return sceNetInetGetErrno() == EINTR ? 0 : -1;
    int ready = 0;
    for (int i = 0; i < n; i++) {
        if (fds[i].want_read && FD_ISSET(fds[i].fd, &r)) fds[i].readable = 1;
        if (fds[i].want_write && FD_ISSET(fds[i].fd, &w)) fds[i].writable = 1;
        ready += fds[i].readable || fds[i].writable;
    }
    return ready;
}

/* ------------------------------------------------------------------ module entry */

static int hex_value(char c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    return -1;
}

/* Started by premo_direct.prx with one argument: 96 lowercase hex digits of KIRK random output, ':', and the 8 hex
 * digits of the route block's address (psp/direct/route.S: +8 selected, +12 searches, +16 host string).
 * main() runs on the thread the C runtime creates and must never return (the runtime would exit the VSH). */
int main(int argc, char *argv[])
{
    uint8_t seed[BRIDGE_SEED_LEN];
    char *a = argc == 1 ? argv[0] : NULL;
    size_t len = a ? strlen(a) : 0;
    int ok = len == 2 * BRIDGE_SEED_LEN + 9 && a[2 * BRIDGE_SEED_LEN] == ':';
    for (int i = 0; ok && i < BRIDGE_SEED_LEN; i++) {
        int hi = hex_value(a[2 * i]), lo = hex_value(a[2 * i + 1]);
        if (hi < 0 || lo < 0) ok = 0;
        else seed[i] = (uint8_t)(hi << 4 | lo);
    }
    uint32_t block = 0;
    int route_ok = ok;
    for (int i = 0; route_ok && i < 8; i++) {
        int v = hex_value(a[2 * BRIDGE_SEED_LEN + 1 + i]);
        if (v < 0) route_ok = 0;
        else block = block << 4 | (uint32_t)v;
    }
    if (a) mbedtls_platform_zeroize(a, len);
    /* user memory, wherever the partition ends (PSP Go: up to 0x0C000000 with the extra RAM enabled) */
    route_ok = route_ok && (block & 3) == 0 && block >= 0x08800000 && block < 0x0C000000 - 32;
    bridge_route route = {(volatile uint32_t *)(uintptr_t)(block + 8), (volatile uint32_t *)(uintptr_t)(block + 12),
                          (char *)(uintptr_t)(block + 16)};

    g_sema = sceKernelCreateSema("PremoWanLock", 0, 1, 1, NULL);
    if (g_sema >= 0) bridge_run(ok ? seed : NULL, route_ok ? &route : NULL);
    mbedtls_platform_zeroize(seed, sizeof seed);
    g_main_done = 1;
    sceKernelExitDeleteThread(0);
    return 0;
}

int module_stop(SceSize args, void *argp)
{
    (void)args;
    (void)argp;
    bridge_request_stop();
    for (int i = 0; i < 60 && !g_main_done; i++) sceKernelDelayThread(100 * 1000);
    if (!g_main_done) return 1; /* refuse: a thread is still inside this module */
    sceKernelDelayThread(50 * 1000); /* let the last threads leave their exit stubs */
    if (g_sema >= 0) sceKernelDeleteSema(g_sema);
    __psp_free_heap();
    return 0;
}
