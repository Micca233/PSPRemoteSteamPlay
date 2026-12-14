/* Platform layer of the WAN bridge: PSP (plat_psp.c) and POSIX for the offline test (plat_posix.c).
 * IPv4 addresses are host byte order (127.0.0.1 == 0x7f000001). Sockets are plain ints. */
#ifndef PREMO_WAN_PLAT_H
#define PREMO_WAN_PLAT_H

#include <stddef.h>
#include <stdint.h>

#define PLAT_ERR (-1)
#define PLAT_AGAIN (-2) /* non-blocking call would block */

typedef struct {
    int fd;
    int want_read, want_write; /* in */
    int readable, writable;    /* out; an error condition reports readable */
} plat_pollfd;

void plat_lock(void);
void plat_unlock(void);
uint64_t plat_ms(void); /* monotonic */
void plat_sleep_ms(int ms);
/* Runs fn(arg) on a new thread that deletes itself when fn returns. 0 on success. */
int plat_thread_start(const char *name, void (*fn)(void *), void *arg, int stack_kb);

const char *plat_dir(void);      /* directory holding wan.txt and roots.pem; ends with '/' */
uint16_t plat_local_port(void);  /* port the PSP's Remote Play is sent to (9293) */
int plat_net_ready(void);        /* 1 when the access point gave the PSP an address */
int plat_dns_servers(uint32_t ip[2], uint16_t port[2]); /* count 0..2 */
uint32_t plat_own_ip(void);      /* the PSP's address on the Wi-Fi, 0 when unknown */

int plat_tcp_socket(void);
int plat_udp_socket(void);
int plat_set_nonblock(int s);
int plat_set_nodelay(int s);
int plat_set_broadcast(int s);
int plat_bind_any(int s, uint16_t port); /* every local address: which ones reach it is checked at run time */
int plat_listen(int s, int backlog);
int plat_accept(int s, uint32_t *ip); /* fd and the peer's address, or < 0 */
int plat_connect_start(int s, uint32_t ip, uint16_t port); /* 0 connected, 1 in progress, -1 error */
int plat_connect_result(int s);                            /* 0 when the pending connect succeeded */
int plat_recv(int s, void *buf, size_t len);               /* > 0, 0 = EOF, PLAT_AGAIN, PLAT_ERR */
int plat_send(int s, const void *buf, size_t len);         /* > 0, PLAT_AGAIN, PLAT_ERR */
int plat_recvfrom4(int s, void *buf, size_t len, uint32_t *ip, uint16_t *port);
int plat_sendto4(int s, const void *buf, size_t len, uint32_t ip, uint16_t port);
void plat_shutdown_wr(int s);
void plat_close(int s);
/* Waits up to timeout_ms; returns the number of ready entries, 0 on timeout, -1 on error. */
int plat_wait(plat_pollfd *fds, int n, int timeout_ms);

#endif
