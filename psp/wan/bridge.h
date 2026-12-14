#ifndef PREMO_WAN_BRIDGE_H
#define PREMO_WAN_BRIDGE_H

#include <stdint.h>

#define BRIDGE_SEED_LEN 48

/* The block premo_direct.prx patched into Remote Play (psp/direct/route.S), shared with this bridge. */
typedef struct {
    volatile uint32_t *selected; /* 1 while "via Internet" is the chosen route */
    volatile uint32_t *searches; /* incremented by every search Remote Play starts through the patched call */
    char *host;                  /* 16 bytes: the dotted address the Internet route searches */
} bridge_route;

/* Runs the bridge until bridge_request_stop(); returns after every worker thread ended.
 * seed: 48 bytes from a hardware RNG, or NULL (the bridge then only reports the error).
 * route: the patched route, or NULL when unknown; the bridge points its host at an address that reaches it. */
void bridge_run(const uint8_t *seed, const bridge_route *route);
void bridge_request_stop(void);

#endif
