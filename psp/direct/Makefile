TARGET = premo_direct
OBJS = main.o route.o
BUILD_PRX = 1
PSP_FW_VERSION = 660
USE_KERNEL_LIBS = 1
USE_KERNEL_LIBC = 1
CFLAGS = -O2 -Wall -Wextra -Werror -G0 -fno-pic -mno-abicalls
ASFLAGS = -G0 -fno-pic -mno-abicalls
LIBS = -lpspsystemctrl_kernel -lpspsemaphore_660
PSPSDK = $(shell psp-config --pspsdk-path)
include $(PSPSDK)/lib/build.mak
