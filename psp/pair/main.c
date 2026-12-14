/*
 * PSP Remote Pair - writes the PSPRemoteSteamPlay host identity into the PSP
 * registry (/CONFIG/PREMO) so the built-in Remote Play treats the Windows
 * host as a registered PS3.
 *
 * Input : pair.dat          (same directory as EBOOT.PBP, 256 bytes)
 * Output: premo_backup.bin  (previous registry values, written once)
 *         pair_log.txt      (one line per registry call)
 *
 * License: GPL-2.0-or-later
 */
#include <pspkernel.h>
#include <pspdebug.h>
#include <pspdisplay.h>
#include <pspctrl.h>
#include <pspreg.h>
#include <pspwlan.h>
#include <stdarg.h>
#include <stdio.h>
#include <string.h>

PSP_MODULE_INFO("PSPRemotePair", PSP_MODULE_USER, 1, 0);
PSP_MAIN_THREAD_ATTR(THREAD_ATTR_USER);

#define APP_VERSION   "1.0"
#define DEFAULT_DIR   "ms0:/PSP/GAME/PSPREMOTE_PAIR/"
#define PREMO_CAT     "/CONFIG/PREMO"

#define NAME_MAX_LEN  128
#define MAC_LEN       6
#define KEY_LEN       16

/* Registry open modes: reads use the values proven by Open-RP (1/1),
 * writes use the values used by the PSPSDK registry samples (2/2). */
#define REG_MODE_READ  1
#define REG_MODE_WRITE 2

/* ---- pair.dat (256 bytes, little-endian) ------------------------------- */
#define PAIR_SIZE     256
#define PAIR_MAGIC    "PRSP"
#define PAIR_VERSION  1
#define PAIR_OFF_VERSION 4
#define PAIR_OFF_KEYTYPE 8
#define PAIR_OFF_MAC     12
#define PAIR_OFF_KEY     20
#define PAIR_OFF_NAME    36
#define PAIR_OFF_CRC     252

/* ---- premo_backup.bin (176 bytes, little-endian) ----------------------- */
/*  0  4   "PRBK"
 *  4  4   u32 version = 1
 *  8  4   u32 present flags (BK_HAS_*); a clear bit means the key was absent
 * 12  4   u32 number of valid bytes in the name field
 * 16  128 ps3_name
 * 144 6   ps3_mac
 * 150 2   zero
 * 152 16  ps3_key
 * 168 4   u32 ps3_keytype
 * 172 4   u32 CRC32 of bytes 0..171
 */
#define BK_SIZE        176
#define BK_MAGIC       "PRBK"
#define BK_VERSION     1
#define BK_OFF_FLAGS   8
#define BK_OFF_NAMELEN 12
#define BK_OFF_NAME    16
#define BK_OFF_MAC     144
#define BK_OFF_KEY     152
#define BK_OFF_KEYTYPE 168
#define BK_OFF_CRC     172
#define BK_HAS_NAME    0x1
#define BK_HAS_MAC     0x2
#define BK_HAS_KEY     0x4
#define BK_HAS_KEYTYPE 0x8

typedef struct {
	unsigned int flags;                /* BK_HAS_* */
	unsigned int name_len;             /* bytes to write for ps3_name */
	char name[NAME_MAX_LEN];
	unsigned char mac[MAC_LEN];
	unsigned char key[KEY_LEN];
	unsigned int keytype;
} PremoValues;

static char g_dir[256];
static char g_log_path[300];
static char g_pair_path[300];
static char g_backup_path[300];
static volatile int g_running = 1;

/* ---- helpers ------------------------------------------------------------ */

static unsigned int rd32(const unsigned char *p)
{
	return p[0] | (p[1] << 8) | (p[2] << 16) | ((unsigned int)p[3] << 24);
}

static void wr32(unsigned char *p, unsigned int v)
{
	p[0] = v; p[1] = v >> 8; p[2] = v >> 16; p[3] = v >> 24;
}

/* Standard zlib/IEEE CRC32 (reflected, polynomial 0xEDB88320). */
static unsigned int crc32_calc(const unsigned char *p, int len)
{
	unsigned int crc = 0xFFFFFFFF;
	int i, b;
	for (i = 0; i < len; i++) {
		crc ^= p[i];
		for (b = 0; b < 8; b++)
			crc = (crc >> 1) ^ (0xEDB88320 & (0U - (crc & 1)));
	}
	return ~crc;
}

/* Append one line to pair_log.txt. The file is opened and closed per line so
 * that the log survives a crash. Failures are ignored on purpose. */
static void log_line(const char *fmt, ...)
{
	char buf[384];
	va_list ap;
	int n;
	SceUID fd;

	va_start(ap, fmt);
	n = vsnprintf(buf, sizeof(buf) - 2, fmt, ap);
	va_end(ap);
	if (n < 0)
		return;
	if (n > (int)sizeof(buf) - 3)
		n = sizeof(buf) - 3;
	buf[n++] = '\r';
	buf[n++] = '\n';

	fd = sceIoOpen(g_log_path, PSP_O_WRONLY | PSP_O_CREAT | PSP_O_APPEND, 0777);
	if (fd < 0)
		return;
	sceIoWrite(fd, buf, n);
	sceIoClose(fd);
}

/* Record the result of one sceReg* call: always to the log, and to the
 * screen when it failed. Returns rc unchanged. */
static int reg_result(const char *func, const char *arg, int rc)
{
	if (rc < 0) {
		pspDebugScreenSetTextColor(0xFF4040FF);
		pspDebugScreenPrintf(" %s(%s) failed: 0x%08X\n", func, arg, (unsigned int)rc);
		pspDebugScreenSetTextColor(0xFFFFFFFF);
		log_line("%s(%s) FAILED 0x%08X", func, arg, (unsigned int)rc);
	} else {
		log_line("%s(%s) OK 0x%08X", func, arg, (unsigned int)rc);
	}
	return rc;
}

static void format_mac(char *out, const unsigned char *mac)
{
	sprintf(out, "%02x:%02x:%02x:%02x:%02x:%02x",
	        mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);
}

/* Copy a string for the ASCII-only debug screen. */
static void printable(char *out, int out_size, const char *in)
{
	int i;
	for (i = 0; i < out_size - 1 && in[i]; i++)
		out[i] = (in[i] >= 0x20 && in[i] < 0x7F) ? in[i] : '?';
	out[i] = 0;
}

static int read_file(const char *path, unsigned char *buf, int max)
{
	int n;
	SceUID fd = sceIoOpen(path, PSP_O_RDONLY, 0777);
	if (fd < 0)
		return fd;
	n = sceIoRead(fd, buf, max);
	sceIoClose(fd);
	return n;
}

/* ---- pair.dat ----------------------------------------------------------- */

/* Returns NULL when valid, otherwise a short reason. */
static const char *load_pair(PremoValues *v)
{
	static char reason[64];
	unsigned char d[PAIR_SIZE + 1];
	int n = read_file(g_pair_path, d, sizeof(d));

	if (n < 0) {
		sprintf(reason, "cannot open (0x%08X)", (unsigned int)n);
		return reason;
	}
	if (n != PAIR_SIZE) {
		sprintf(reason, "size is %d, expected %d", n, PAIR_SIZE);
		return reason;
	}
	if (memcmp(d, PAIR_MAGIC, 4) != 0)
		return "bad magic";
	if (rd32(d + PAIR_OFF_VERSION) != PAIR_VERSION)
		return "unsupported version";
	if (crc32_calc(d, PAIR_OFF_CRC) != rd32(d + PAIR_OFF_CRC))
		return "CRC mismatch";
	if (memchr(d + PAIR_OFF_NAME, 0, NAME_MAX_LEN) == NULL)
		return "name not terminated";

	memset(v, 0, sizeof(*v));
	v->flags = BK_HAS_NAME | BK_HAS_MAC | BK_HAS_KEY | BK_HAS_KEYTYPE;
	v->keytype = rd32(d + PAIR_OFF_KEYTYPE);
	memcpy(v->mac, d + PAIR_OFF_MAC, MAC_LEN);
	memcpy(v->key, d + PAIR_OFF_KEY, KEY_LEN);
	memcpy(v->name, d + PAIR_OFF_NAME, NAME_MAX_LEN);
	v->name_len = strlen(v->name) + 1;
	return NULL;
}

/* ---- registry ----------------------------------------------------------- */

static int premo_open(int mode, REGHANDLE *h, REGHANDLE *hd)
{
	/* Same parameters as Open-RP psp/orp.c. */
	struct RegParam reg;
	int rc;

	memset(&reg, 0, sizeof(reg));
	reg.regtype = 1;
	reg.namelen = strlen("/system");
	reg.unk2 = 1;
	reg.unk3 = 1;
	strcpy(reg.name, "/system");

	rc = reg_result("sceRegOpenRegistry", "/system", sceRegOpenRegistry(&reg, mode, h));
	if (rc < 0)
		return rc;
	rc = reg_result("sceRegOpenCategory", PREMO_CAT, sceRegOpenCategory(*h, PREMO_CAT, mode, hd));
	if (rc < 0)
		reg_result("sceRegCloseRegistry", "", sceRegCloseRegistry(*h));
	return rc;
}

/* Returns 0 when every call succeeded. */
static int premo_close(REGHANDLE h, REGHANDLE hd, int flush)
{
	int bad = 0;
	if (flush)
		bad |= reg_result("sceRegFlushCategory", "", sceRegFlushCategory(hd)) < 0;
	bad |= reg_result("sceRegCloseCategory", "", sceRegCloseCategory(hd)) < 0;
	if (flush)
		bad |= reg_result("sceRegFlushRegistry", "", sceRegFlushRegistry(h)) < 0;
	bad |= reg_result("sceRegCloseRegistry", "", sceRegCloseRegistry(h)) < 0;
	return bad ? -1 : 0;
}

/* Reads one key into buf (zero-filled first). Returns bytes read or < 0. */
static int premo_get(REGHANDLE hd, const char *name, void *buf, int buf_size)
{
	REGHANDLE hk = 0;
	unsigned int type = 0;
	SceSize size = 0;
	int rc;

	memset(buf, 0, buf_size);
	rc = reg_result("sceRegGetKeyInfo", name, sceRegGetKeyInfo(hd, name, &hk, &type, &size));
	if (rc < 0)
		return rc;
	if (size > (SceSize)buf_size)
		size = buf_size;
	rc = reg_result("sceRegGetKeyValue", name, sceRegGetKeyValue(hd, hk, buf, size));
	if (rc < 0)
		return rc;
	return (int)size;
}

/* Reads the four keys; a key that cannot be read is marked absent.
 * Returns < 0 only when the registry/category could not be opened. */
static int premo_read_all(PremoValues *v)
{
	REGHANDLE h, hd;
	int rc, n;

	memset(v, 0, sizeof(*v));
	rc = premo_open(REG_MODE_READ, &h, &hd);
	if (rc < 0)
		return rc;

	n = premo_get(hd, "ps3_name", v->name, NAME_MAX_LEN);
	if (n >= 0) {
		v->flags |= BK_HAS_NAME;
		v->name[NAME_MAX_LEN - 1] = 0;
		v->name_len = strlen(v->name) + 1;
	}
	if (premo_get(hd, "ps3_mac", v->mac, MAC_LEN) >= 0)
		v->flags |= BK_HAS_MAC;
	if (premo_get(hd, "ps3_key", v->key, KEY_LEN) >= 0)
		v->flags |= BK_HAS_KEY;
	if (premo_get(hd, "ps3_keytype", &v->keytype, sizeof(v->keytype)) >= 0)
		v->flags |= BK_HAS_KEYTYPE;

	premo_close(h, hd, 0);
	return 0;
}

/* Sets one key, creating it first when it does not exist. */
static int premo_set(REGHANDLE hd, const char *name, int type, int create_size,
                     const void *buf, int size)
{
	REGHANDLE hk = 0;
	unsigned int cur_type = 0;
	SceSize cur_size = 0;
	int rc;

	rc = reg_result("sceRegGetKeyInfo", name, sceRegGetKeyInfo(hd, name, &hk, &cur_type, &cur_size));
	if (rc < 0) {
		pspDebugScreenPrintf("  (key %s missing, creating it)\n", name);
		rc = reg_result("sceRegCreateKey", name, sceRegCreateKey(hd, name, type, create_size));
		if (rc < 0)
			return rc;
	}
	return reg_result("sceRegSetKeyValue", name, sceRegSetKeyValue(hd, name, buf, size));
}

/* Writes every key flagged in v. Keys not flagged are left untouched.
 * Returns 0 when every call succeeded. */
static int premo_write_all(const PremoValues *v)
{
	REGHANDLE h, hd;
	int bad = 0;

	if (premo_open(REG_MODE_WRITE, &h, &hd) < 0)
		return -1;

	if (v->flags & BK_HAS_NAME)
		bad |= premo_set(hd, "ps3_name", REG_TYPE_STR, NAME_MAX_LEN, v->name, v->name_len) < 0;
	if (v->flags & BK_HAS_MAC)
		bad |= premo_set(hd, "ps3_mac", REG_TYPE_BIN, MAC_LEN, v->mac, MAC_LEN) < 0;
	if (v->flags & BK_HAS_KEY)
		bad |= premo_set(hd, "ps3_key", REG_TYPE_BIN, KEY_LEN, v->key, KEY_LEN) < 0;
	if (v->flags & BK_HAS_KEYTYPE)
		bad |= premo_set(hd, "ps3_keytype", REG_TYPE_INT, 4, &v->keytype, 4) < 0;

	bad |= premo_close(h, hd, 1) < 0;
	return bad ? -1 : 0;
}

/* Reads the registry back and compares the keys flagged in want. */
static int premo_verify(const PremoValues *want)
{
	PremoValues got;

	if (premo_read_all(&got) < 0)
		return -1;
	if ((got.flags & want->flags) != want->flags)
		return -1;
	if ((want->flags & BK_HAS_NAME) && strcmp(got.name, want->name) != 0)
		return -1;
	if ((want->flags & BK_HAS_MAC) && memcmp(got.mac, want->mac, MAC_LEN) != 0)
		return -1;
	if ((want->flags & BK_HAS_KEY) && memcmp(got.key, want->key, KEY_LEN) != 0)
		return -1;
	if ((want->flags & BK_HAS_KEYTYPE) && got.keytype != want->keytype)
		return -1;
	return 0;
}

static void report_verify(const PremoValues *want)
{
	if (premo_verify(want) == 0) {
		pspDebugScreenSetTextColor(0xFF40FF40);
		pspDebugScreenPrintf(" VERIFY OK\n");
		log_line("VERIFY OK");
	} else {
		pspDebugScreenSetTextColor(0xFF4040FF);
		pspDebugScreenPrintf(" VERIFY FAILED\n");
		log_line("VERIFY FAILED");
	}
	pspDebugScreenSetTextColor(0xFFFFFFFF);
}

/* ---- backup ------------------------------------------------------------- */

static int backup_exists(void)
{
	SceIoStat st;
	return sceIoGetstat(g_backup_path, &st) >= 0;
}

/* Saves the current registry values unless a backup already exists.
 * Returns 0 when a backup is in place afterwards. */
static int backup_create(void)
{
	PremoValues cur;
	unsigned char d[BK_SIZE];
	SceUID fd;
	int n;

	if (backup_exists()) {
		pspDebugScreenPrintf(" Backup already exists, keeping it.\n");
		log_line("backup: premo_backup.bin already exists, not overwritten");
		return 0;
	}
	if (premo_read_all(&cur) < 0) {
		log_line("backup: registry not readable, backup not created");
		return -1;
	}

	memset(d, 0, sizeof(d));
	memcpy(d, BK_MAGIC, 4);
	wr32(d + 4, BK_VERSION);
	wr32(d + BK_OFF_FLAGS, cur.flags);
	wr32(d + BK_OFF_NAMELEN, cur.name_len);
	memcpy(d + BK_OFF_NAME, cur.name, NAME_MAX_LEN);
	memcpy(d + BK_OFF_MAC, cur.mac, MAC_LEN);
	memcpy(d + BK_OFF_KEY, cur.key, KEY_LEN);
	wr32(d + BK_OFF_KEYTYPE, cur.keytype);
	wr32(d + BK_OFF_CRC, crc32_calc(d, BK_OFF_CRC));

	fd = sceIoOpen(g_backup_path, PSP_O_WRONLY | PSP_O_CREAT | PSP_O_TRUNC, 0777);
	if (fd < 0) {
		pspDebugScreenPrintf(" Cannot create premo_backup.bin: 0x%08X\n", (unsigned int)fd);
		log_line("backup: sceIoOpen FAILED 0x%08X", (unsigned int)fd);
		return -1;
	}
	n = sceIoWrite(fd, d, BK_SIZE);
	sceIoClose(fd);
	if (n != BK_SIZE) {
		sceIoRemove(g_backup_path);
		pspDebugScreenPrintf(" Cannot write premo_backup.bin: 0x%08X\n", (unsigned int)n);
		log_line("backup: sceIoWrite FAILED 0x%08X", (unsigned int)n);
		return -1;
	}
	pspDebugScreenPrintf(" Backup saved to premo_backup.bin\n");
	log_line("backup: saved, present flags 0x%X", cur.flags);
	return 0;
}

/* Returns NULL on success, otherwise a short reason. */
static const char *backup_load(PremoValues *v)
{
	unsigned char d[BK_SIZE + 1];
	int n = read_file(g_backup_path, d, sizeof(d));

	if (n < 0)
		return "premo_backup.bin not found";
	if (n != BK_SIZE || memcmp(d, BK_MAGIC, 4) != 0 || rd32(d + 4) != BK_VERSION ||
	    crc32_calc(d, BK_OFF_CRC) != rd32(d + BK_OFF_CRC))
		return "premo_backup.bin is damaged";

	memset(v, 0, sizeof(*v));
	v->flags = rd32(d + BK_OFF_FLAGS) & (BK_HAS_NAME | BK_HAS_MAC | BK_HAS_KEY | BK_HAS_KEYTYPE);
	memcpy(v->name, d + BK_OFF_NAME, NAME_MAX_LEN);
	v->name[NAME_MAX_LEN - 1] = 0;
	v->name_len = strlen(v->name) + 1;
	memcpy(v->mac, d + BK_OFF_MAC, MAC_LEN);
	memcpy(v->key, d + BK_OFF_KEY, KEY_LEN);
	v->keytype = rd32(d + BK_OFF_KEYTYPE);
	return NULL;
}

/* ---- actions ------------------------------------------------------------ */

static void action_write(const PremoValues *pair)
{
	pspDebugScreenPrintf("\nWriting pairing data...\n");
	log_line("--- write requested ---");

	if (backup_create() < 0) {
		pspDebugScreenPrintf(" Backup failed, nothing was written.\n");
		log_line("write: aborted, backup failed");
		return;
	}
	if (premo_write_all(pair) < 0) {
		pspDebugScreenPrintf(" Write reported errors.\n");
		log_line("write: finished with errors");
	} else {
		pspDebugScreenPrintf(" Write done.\n");
		log_line("write: all registry calls succeeded");
	}
	report_verify(pair);
}

static void action_restore(void)
{
	PremoValues bk;
	const char *err;

	pspDebugScreenPrintf("\nRestoring from backup...\n");
	log_line("--- restore requested ---");

	err = backup_load(&bk);
	if (err) {
		pspDebugScreenPrintf(" %s\n", err);
		log_line("restore: %s", err);
		return;
	}
	if (bk.flags == 0) {
		pspDebugScreenPrintf(" Backup holds no keys (none existed), nothing to restore.\n");
		log_line("restore: backup holds no keys, nothing written");
		return;
	}
	log_line("restore: present flags 0x%X (keys not flagged are skipped)", bk.flags);
	if (premo_write_all(&bk) < 0) {
		pspDebugScreenPrintf(" Restore reported errors.\n");
		log_line("restore: finished with errors");
	} else {
		pspDebugScreenPrintf(" Restore done.\n");
		log_line("restore: all registry calls succeeded");
	}
	report_verify(&bk);
}

/* ---- screen ------------------------------------------------------------- */

static void draw_header(const PremoValues *pair, const char *pair_err, const char *cur_name)
{
	char text[NAME_MAX_LEN];
	char mac[20];

	pspDebugScreenClear();
	pspDebugScreenSetXY(0, 0);
	pspDebugScreenSetTextColor(0xFFFFFF00);
	pspDebugScreenPrintf("PSP Remote Pair v" APP_VERSION "  (PSPRemoteSteamPlay)\n\n");
	pspDebugScreenSetTextColor(0xFFFFFFFF);

	if (pair_err) {
		pspDebugScreenSetTextColor(0xFF4040FF);
		pspDebugScreenPrintf("pair.dat invalid: %s\n", pair_err);
		pspDebugScreenSetTextColor(0xFFFFFFFF);
		pspDebugScreenPrintf("Export the pairing files again from the PC host.\n\n");
		pspDebugScreenPrintf("[O] Exit\n");
		return;
	}

	printable(text, 60, pair->name);
	format_mac(mac, pair->mac);
	pspDebugScreenPrintf("Host name : %s\n", text);
	pspDebugScreenPrintf("Host MAC  : %s\n", mac);
	pspDebugScreenPrintf("Key type  : %u\n", pair->keytype);
	printable(text, 44, cur_name);
	pspDebugScreenPrintf("Registered at start : %s\n\n", text);
	pspDebugScreenPrintf("[X] Write pairing  [TRIANGLE] Restore backup  [O] Exit\n");
}

/* ---- startup / main loop ------------------------------------------------ */

static int exit_callback(int arg1, int arg2, void *common)
{
	g_running = 0;
	sceKernelExitGame();
	return 0;
}

static int callback_thread(SceSize args, void *argp)
{
	int cbid = sceKernelCreateCallback("Exit Callback", exit_callback, NULL);
	sceKernelRegisterExitCallback(cbid);
	sceKernelSleepThreadCB();
	return 0;
}

static void setup_callbacks(void)
{
	int thid = sceKernelCreateThread("update_thread", callback_thread, 0x11, 0xFA0, 0, 0);
	if (thid >= 0)
		sceKernelStartThread(thid, 0, 0);
}

/* Directory of the running EBOOT, including the trailing slash. */
static void resolve_dir(int argc, char *argv[])
{
	const char *slash = NULL;

	if (argc > 0 && argv && argv[0])
		slash = strrchr(argv[0], '/');
	if (slash && (slash - argv[0] + 1) < (int)sizeof(g_dir)) {
		int n = slash - argv[0] + 1;
		memcpy(g_dir, argv[0], n);
		g_dir[n] = 0;
	} else {
		strcpy(g_dir, DEFAULT_DIR);
	}
	snprintf(g_log_path, sizeof(g_log_path), "%spair_log.txt", g_dir);
	snprintf(g_pair_path, sizeof(g_pair_path), "%spair.dat", g_dir);
	snprintf(g_backup_path, sizeof(g_backup_path), "%spremo_backup.bin", g_dir);
}

int main(int argc, char *argv[])
{
	PremoValues pair, cur;
	const char *pair_err;
	char cur_name[NAME_MAX_LEN] = "(none)";
	unsigned char own_mac[8];
	char mac[20];
	SceCtrlData pad;
	unsigned int prev = 0xFFFFFFFF;   /* ignore buttons held at start */

	pspDebugScreenInit();
	setup_callbacks();
	resolve_dir(argc, argv);

	log_line("=== PSP Remote Pair v" APP_VERSION " started ===");
	log_line("argv[0]: %s", (argc > 0 && argv && argv[0]) ? argv[0] : "(none)");
	log_line("directory: %s", g_dir);

	memset(own_mac, 0, sizeof(own_mac));
	if (sceWlanGetEtherAddr(own_mac) >= 0) {
		format_mac(mac, own_mac);
		log_line("PSP MAC: %s", mac);
	}

	memset(&pair, 0, sizeof(pair));
	pair_err = load_pair(&pair);
	if (pair_err) {
		log_line("pair.dat invalid: %s", pair_err);
	} else {
		format_mac(mac, pair.mac);
		log_line("pair.dat valid: name \"%s\", mac %s, keytype %u", pair.name, mac, pair.keytype);
	}

	draw_header(&pair, pair_err, cur_name);
	if (!pair_err) {
		/* Failures of this read are printed below the header. */
		if (premo_read_all(&cur) >= 0 && (cur.flags & BK_HAS_NAME) && cur.name[0])
			strcpy(cur_name, cur.name);
		log_line("current ps3_name: %s", cur_name);
		if (strcmp(cur_name, "(none)") != 0)
			draw_header(&pair, pair_err, cur_name);
	}

	sceCtrlSetSamplingCycle(0);
	sceCtrlSetSamplingMode(PSP_CTRL_MODE_DIGITAL);

	while (g_running) {
		unsigned int pressed;

		sceDisplayWaitVblankStart();
		if (sceCtrlPeekBufferPositive(&pad, 1) <= 0)
			continue;
		pressed = pad.Buttons & ~prev;   /* press edges only */
		prev = pad.Buttons;

		if (pressed & PSP_CTRL_CIRCLE) {
			log_line("exit requested");
			break;
		}
		if (pair_err)
			continue;
		if (pressed & PSP_CTRL_CROSS) {
			draw_header(&pair, pair_err, cur_name);
			action_write(&pair);
		} else if (pressed & PSP_CTRL_TRIANGLE) {
			draw_header(&pair, pair_err, cur_name);
			action_restore();
		}
	}

	sceKernelExitGame();
	return 0;
}
