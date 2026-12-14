/* Copied into a user partition. All code, data and tail calls stay in VSH
 * user space; no syscalls or kernel pointers. Keep the caller's $ra and gp. */
.section .rodata.route,"a",@progbits
.balign 4
.set noreorder
.global route_start, route_direct, route_home, route_discovery, route_end
.global route_private_fn, route_find_fn, route_selected, route_searches, route_host
/* Layout shared with premo_wan.prx (bridge_route in psp/wan/bridge.h): +8 selected, +12 searches, +16 host. */
route_start:
route_private_fn: .word 0
route_find_fn:    .word 0
route_selected:   .word 0
route_searches:   .word 0
route_host:       .space 16
route_direct:
    b       select_route
     li     $t1, 1
route_home:
    move    $t1, $zero
select_route:
    move    $t0, $ra
    bal     1f
     nop
1:  sw      $t1, %lo(route_selected-1b)($ra)
    lw      $t9, %lo(route_private_fn-1b)($ra)
    jr      $t9
     move   $ra, $t0

route_discovery:
    move    $t0, $ra
    bal     2f
     nop
2:  lw      $t1, %lo(route_selected-2b)($ra)
    lw      $t3, %lo(route_searches-2b)($ra)
    addiu   $t3, $t3, 1
    sw      $t3, %lo(route_searches-2b)($ra) /* lets the bridge tell "never searched" from "search lost" */
    addiu   $t2, $ra, (route_host-2b)
    movn    $a3, $t2, $t1   /* otherwise preserve NULL or the reconnect IP */
    lw      $t9, %lo(route_find_fn-2b)($ra)
    jr      $t9
     move   $ra, $t0

route_end:
