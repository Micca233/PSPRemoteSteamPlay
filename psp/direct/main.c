#include <pspkernel.h>
#include <pspsysmem_kernel.h>
#include <pspcrypt.h>
#include <systemctrl.h>
#include <stdint.h>
#include <string.h>

PSP_MODULE_INFO("PremoDirect660Go", PSP_MODULE_KERNEL, 0, 1);

#define GO_DIR "ef0:/seplugins/premo_direct/"
#define MS_DIR "ms0:/seplugins/premo_direct/"
#define PREMO_MODULE "premo_plugin_module"
/* WAN mode (docs/09-wan.md): wan.txt present. The Internet route then goes to this PSP itself (127.0.0.1; premo_wan.prx
 * moves it to the PSP's own Wi-Fi address when loopback is not delivered), where premo_wan.prx answers and carries
 * Remote Play over TLS to the PC. */
#define WAN_MODULE "PremoWan660Go"
/* The folder this plugin was installed in, set by module_start: the PSP Go's system storage when the plugin is there,
 * else the Memory Stick (any model, also the M2 card of a PSP Go). wan.txt, host.txt, premo_wan.prx and status.txt live here. */
static const char *dir = MS_DIR;

static const char *in_dir(char out[64], const char *name)
{
    size_t a = strlen(dir), b = strlen(name);
    if (a + b >= 64) b = 63 - a;
    memcpy(out, dir, a);
    memcpy(out + a, name, b);
    out[a + b] = 0;
    return out;
}
extern const char route_start[], route_direct[], route_home[], route_discovery[],
    route_private_fn[], route_find_fn[], route_selected[], route_searches[], route_host[], route_end[];
static STMOD_HANDLER previous;
/* Retain one allocation across premo unload/reload. No module_stop export:
 * the start-handler chain and the user block live until VSH restarts. */
static char *user_block;

static void status(const char *msg)
{
    char path[64];
    SceUID fd = sceIoOpen(in_dir(path, "status.txt"), PSP_O_WRONLY | PSP_O_CREAT | PSP_O_TRUNC, 0666);
    if (fd >= 0) {
        sceIoWrite(fd, msg, strlen(msg));
        sceIoClose(fd);
    }
}

static void status_code(const char *msg, int code)
{
    static const char digits[] = "0123456789ABCDEF";
    char buf[192];
    size_t n = strlen(msg);
    if (n > sizeof(buf) - 16) n = sizeof(buf) - 16;
    memcpy(buf, msg, n);
    memcpy(buf + n, " (0x", 4);
    n += 4;
    for (int shift = 28; shift >= 0; shift -= 4) buf[n++] = digits[((unsigned)code >> shift) & 15];
    buf[n++] = ')';
    buf[n++] = '\n';
    buf[n] = 0;
    status(buf);
}

static int file_exists(const char *path)
{
    SceIoStat st;
    return sceIoGetstat(path, &st) >= 0;
}

/* 0 none, 1 being loaded, 2 loaded, 3 being unloaded. Only the start handler moves it from 0 or 2. */
static volatile int bridge_state;
static int wan_route;

/* 96 lowercase hex digits of KIRK hardware random output (the PRNG ARK's sctrlKernelRand uses). */
static int kirk_seed(char hex[97])
{
    static unsigned char block[20] __attribute__((aligned(64)));
    static const char digits[] = "0123456789abcdef";
    unsigned char seed[48], prev[20];
    int got = 0, ret = 0;
    memset(prev, 0, sizeof(prev));
    while (got < 48) {
        ret = sceUtilsBufferCopyWithRange(block, sizeof(block), NULL, 0, KIRK_CMD_PRNG);
        if (ret != 0) break;
        if (!memcmp(block, prev, sizeof(block))) { /* all zero, or the generator repeated itself */
            ret = -1;
            break;
        }
        memcpy(prev, block, sizeof(block));
        int k = 48 - got < 20 ? 48 - got : 20;
        memcpy(seed + got, block, k);
        got += k;
    }
    if (got == 48) {
        for (int i = 0; i < 48; i++) {
            hex[2 * i] = digits[seed[i] >> 4];
            hex[2 * i + 1] = digits[seed[i] & 15];
        }
        hex[96] = 0;
    }
    memset(seed, 0, sizeof(seed));
    memset(prev, 0, sizeof(prev));
    memset(block, 0, sizeof(block));
    return got == 48 ? 0 : (ret ? ret : -1);
}

static int stop_bridge(void)
{
    SceModule *old = sceKernelFindModuleByName(WAN_MODULE);
    if (!old) return 0;
    int st = 0, r = sceKernelStopModule(old->modid, 0, NULL, &st, NULL);
    if (r >= 0) r = sceKernelUnloadModule(old->modid);
    return r < 0 ? r : 0;
}

/* Runs on its own thread: the start handler cannot load modules while the module manager is busy with PREMO. */
static int wan_loader(SceSize args, void *argp)
{
    (void)args;
    (void)argp;
    char arg[2 * 48 + 1 + 8 + 1]; /* seed hex, ':', route block address (bridge_route in psp/wan/bridge.h) */
    int r = stop_bridge();
    if (r < 0) {
        status_code("Internet route -> WAN bridge; the previous bridge would not stop", r);
        bridge_state = 2;
        goto out;
    }
    if ((r = kirk_seed(arg)) != 0) {
        status_code("Internet route -> WAN bridge; no hardware random numbers, bridge not started", r);
        bridge_state = 0;
        goto out;
    }
    SceKernelLMOption opt;
    memset(&opt, 0, sizeof(opt));
    opt.size = sizeof(opt);
    opt.mpidtext = opt.mpiddata = PSP_MEMORY_PARTITION_USER;
    opt.access = 1;
    static const char digits[] = "0123456789abcdef";
    arg[96] = ':';
    for (int i = 0; i < 8; i++) arg[97 + i] = digits[((uintptr_t)user_block >> (28 - 4 * i)) & 15];
    arg[105] = 0;
    char path[64];
    SceUID mod = sceKernelLoadModule(in_dir(path, "premo_wan.prx"), 0, &opt);
    if (mod < 0) {
        memset(arg, 0, sizeof(arg));
        status_code("Internet route -> WAN bridge; cannot load premo_wan.prx", mod);
        bridge_state = 0;
        goto out;
    }
    int st = 0;
    r = sceKernelStartModule(mod, sizeof(arg), arg, &st, NULL);
    memset(arg, 0, sizeof(arg));
    if (r < 0) {
        sceKernelUnloadModule(mod);
        status_code("Internet route -> WAN bridge; premo_wan.prx did not start", r);
        bridge_state = 0;
        goto out;
    }
    bridge_state = 2;
    status("Internet route -> WAN bridge started. Its progress: wan-status.txt\n");
out:
    sceKernelExitDeleteThread(0);
    return 0;
}

/* Remote Play has gone: give the bridge's memory back to the XMB. */
static int wan_unloader(SceSize args, void *argp)
{
    (void)args;
    (void)argp;
    bridge_state = stop_bridge() < 0 ? 2 : 0;
    sceKernelExitDeleteThread(0);
    return 0;
}

static void run_thread(const char *name, SceKernelThreadEntry entry, int next_state)
{
    bridge_state = next_state;
    SceUID th = sceKernelCreateThread(name, entry, 0x30, 0x4000, 0, NULL);
    if (th < 0 || sceKernelStartThread(th, 0, NULL) < 0) {
        bridge_state = next_state == 1 ? 0 : 2;
        status_code("WAN bridge thread failed", th);
    }
}

/* Canonical decimal only: the firmware uses inet_addr, which can interpret
 * leading zeros as octal. The first test build only accepts private IPv4. */
static int read_host(char host[16])
{
    char buf[32];
    char path[64];
    SceUID fd = sceIoOpen(in_dir(path, "host.txt"), PSP_O_RDONLY, 0);
    if (fd < 0) return 0;
    int n = sceIoRead(fd, buf, sizeof(buf));
    sceIoClose(fd);
    if (n < 1 || n == sizeof(buf)) return 0;
    while (n && (buf[n-1] == '\r' || buf[n-1] == '\n')) --n;
    if (n < 7 || n > 15) return 0;
    int octets[4], pos = 0;
    for (int i = 0; i < 4; ++i) {
        int start = pos, v = 0;
        while (pos < n && buf[pos] >= '0' && buf[pos] <= '9') {
            v = v * 10 + buf[pos++] - '0';
            if (v > 255) return 0;
        }
        if (pos == start || (pos-start > 1 && buf[start] == '0')) return 0;
        octets[i] = v;
        if (i < 3 && (pos == n || buf[pos++] != '.')) return 0;
    }
    if (pos != n || !(octets[0] == 10 || (octets[0] == 192 && octets[1] == 168) ||
                      (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31))) return 0;
    memcpy(host, buf, n);
    host[n] = 0;
    return 1;
}

static unsigned jal(uintptr_t dest) { return 0x0c000000u | ((dest >> 2) & 0x03ffffffu); }
static size_t offset(const char *label) { return (uintptr_t)label - (uintptr_t)route_start; }

/* Stock 05g 6.60 module, SHA-256 c650d6a63f3d986b5a746fcb60b29a9d21abfe051f391279649e0cd31b22f0b4; the 6.61 module
 * (b8ddd057a185…) has the same bytes at every site below. Other images fail the checks and stay unchanged.
 * Match the relocated calls AND delay slots before writing any of them. */
static const struct { unsigned site, target, delay; const char *replacement; } sites[] = {
    {0x4a40, 0x99dc, 0,          route_direct}, /* in-app menu index 0: via Internet */
    {0x4a64, 0x99fc, 0x02202021, route_home},   /* in-app menu index 1: via private network */
    {0x0a38, 0x99dc, 0x02202021, route_direct}, /* started from the XMB with action 3: via Internet */
    {0x0a4c, 0x99fc, 0x02202021, route_home},   /* started from the XMB with action 2: via private network */
    {0xa090, 0x26cfc, 0,         route_discovery},
};

/* Single instructions changed besides the calls. After action 3 the start code goes on to UI state 11 (the PSN
 * sign-in of the Internet flow); action 2 goes on to state 1. Action 3 now runs the private flow, so it takes state 1
 * too: the delay slot of "j loc_9F8" at 0xa44, li $a1, 0xB -> li $a1, 1. */
static const struct { unsigned site, expect, replace; } words[] = {
    {0x0a48, 0x2405000b, 0x24050001},
};

static const char *install_route(const SceModule *m)
{
    uintptr_t base = m->text_addr;
    if (m->text_size < 0x2716c || (base >> 28) != 0 ||
        *(const unsigned *)(base+0x4a38) != 0x1440000a ||
        *(const unsigned *)(base+0x99fc) != 0x24850390 ||
        *(const unsigned *)(base+0x26cfc) != 0x27bdffd0) return "Unsupported PREMO image; unchanged.\n";
    for (unsigned i = 0; i < sizeof(sites)/sizeof(*sites); ++i) {
        const unsigned *p = (const unsigned *)(base + sites[i].site);
        if (p[0] != jal(base + sites[i].target) || p[1] != sites[i].delay)
            return "PREMO call signature mismatch; unchanged.\n";
    }
    for (unsigned i = 0; i < sizeof(words)/sizeof(*words); ++i)
        if (*(const unsigned *)(base + words[i].site) != words[i].expect)
            return "PREMO instruction mismatch; unchanged.\n";
    if (offset(route_selected) != 8 || offset(route_searches) != 12 || offset(route_host) != 16)
        return "Route layout differs from premo_wan.prx's; unchanged.\n";
    char host[16] = {0};
    char path[64];
    int wan = file_exists(in_dir(path, "wan.txt"));
    if (wan) memcpy(host, "127.0.0.1", 10);
    else if (!read_host(host)) return "No wan.txt or valid host.txt; Remote Play routes unchanged.\n";
    size_t size = offset(route_end);
    if (!user_block) {
        SceUID id = sceKernelAllocPartitionMemory(PSP_MEMORY_PARTITION_USER, "PremoRoute", PSP_SMEM_Low, size, NULL);
        if (id < 0) return "No user memory; unchanged.\n";
        char *block = sceKernelGetBlockHeadAddr(id);
        if (!block || (((uintptr_t)block ^ base) >> 28)) {
            sceKernelFreePartitionMemory(id);
            return "User block outside jump range; unchanged.\n";
        }
        user_block = block;
    }
    memcpy(user_block, route_start, size);
    *(unsigned *)(user_block + offset(route_private_fn)) = base + 0x99fc;
    *(unsigned *)(user_block + offset(route_find_fn)) = base + 0x26cfc;
    memcpy(user_block + offset(route_host), host, sizeof(host));
    sceKernelDcacheWritebackInvalidateRange(user_block, size);
    sceKernelIcacheInvalidateRange(user_block, size);
    for (unsigned i = 0; i < sizeof(sites)/sizeof(*sites); ++i) {
        unsigned *site = (unsigned *)(base + sites[i].site);
        *site = jal((uintptr_t)user_block + offset(sites[i].replacement));
        sceKernelDcacheWritebackInvalidateRange(site, sizeof(*site));
        sceKernelIcacheInvalidateRange(site, sizeof(*site));
    }
    for (unsigned i = 0; i < sizeof(words)/sizeof(*words); ++i) {
        unsigned *site = (unsigned *)(base + words[i].site);
        *site = words[i].replace;
        sceKernelDcacheWritebackInvalidateRange(site, sizeof(*site));
        sceKernelIcacheInvalidateRange(site, sizeof(*site));
    }
    wan_route = wan;
    return wan ? "Internet route -> this PSP (WAN bridge; starts at 127.0.0.1, see wan-status.txt); private route unchanged.\n"
               : "Direct route installed. Select Internet; private route unchanged.\n";
}

/* The pad connection: sub_242D4 calls sceHttpEnableNagle (NID 0xCC920C12, the import stub at 0x2a768) before the
 * first state goes out. With Nagle on, a state is held back while the one before it is unacknowledged, so a release
 * waits for the acknowledgement of its press, and changes made meanwhile leave together. The call is replaced by
 * "move $v0, $zero", the success value the code after it checks. */
#define NAGLE_SITE 0x242ec
#define NAGLE_STUB 0x2a768
#define MOVE_V0_ZERO 0x00001021u

static const char *disable_pad_nagle(const SceModule *m)
{
    uintptr_t base = m->text_addr;
    if (m->text_size < NAGLE_STUB + 8 || (base >> 28) != 0) return "Pad: unsupported PREMO image; Nagle unchanged.\n";
    unsigned *site = (unsigned *)(base + NAGLE_SITE);
    if (site[0] == MOVE_V0_ZERO) return "Pad: Nagle already off.\n";
    if (site[0] != jal(base + NAGLE_STUB) || site[1] != 0x8c840004 /* lw $a0, 4($a0) */)
        return "Pad: sceHttpEnableNagle call not found; Nagle unchanged.\n";
    site[0] = MOVE_V0_ZERO;
    sceKernelDcacheWritebackInvalidateRange(site, sizeof(*site));
    sceKernelIcacheInvalidateRange(site, sizeof(*site));
    return "Pad: Nagle off (each button change is sent at once).\n";
}

static void status2(const char *a, const char *b)
{
    char buf[256];
    size_t na = strlen(a), nb = strlen(b);
    if (na > sizeof(buf) - 1) na = sizeof(buf) - 1;
    if (nb > sizeof(buf) - 1 - na) nb = sizeof(buf) - 1 - na;
    memcpy(buf, a, na);
    memcpy(buf + na, b, nb);
    buf[na + nb] = 0;
    status(buf);
}

static int on_start(SceModule *mod)
{
    int result = previous ? previous(mod) : 0;
    if (result < 0) return result;
    if (!strcmp(mod->modname, PREMO_MODULE)) {
        wan_route = 0;
        const char *nagle = disable_pad_nagle(mod);
        status2(install_route(mod), nagle);
        if (wan_route && bridge_state != 1 && bridge_state != 3) run_thread("PremoWanLoader", wan_loader, 1);
    } else if (bridge_state == 2 && !sceKernelFindModuleByName(PREMO_MODULE)) {
        run_thread("PremoWanUnloader", wan_unloader, 3);
    }
    return result;
}

int module_start(SceSize args, void *argp)
{
    (void)args; (void)argp;
    unsigned fw = (unsigned)sceKernelDevkitVersion();
    if (file_exists(GO_DIR "premo_direct.prx")) dir = GO_DIR;
    if (fw != 0x06060010 && fw != 0x06060110) {
        status_code("Requires firmware 6.60 or 6.61; unchanged. Firmware", (int)fw);
        return 0;
    }
    previous = sctrlHENSetStartModuleHandler(on_start);
    status("Waiting for Remote Play.\n");
    return 0;
}
