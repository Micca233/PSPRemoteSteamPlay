TARGET = premo_wan
OBJS = bridge.o plat_psp.o
BUILD_PRX = 1
PRX_EXPORTS = exports.exp
PSP_FW_VERSION = 660
CFLAGS = -O2 -Wall -Wextra -Werror -G0
LIBS = -lmbedtls -lmbedx509 -lmbedcrypto -lpspnet_inet
PSPSDK = $(shell psp-config --pspsdk-path)
include $(PSPSDK)/lib/build.mak
