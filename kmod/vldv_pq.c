/* vldv_pq.ko: PQ decoding for low-latency Dolby Vision on PontusM.
 *
 * The picture chip's own processor (CM7 core 0) reads HDMI packets straight from the receiver, below the driver that vldv_drm hooks.
 * It decodes PQ on HDMI only when it finds an HDR10 packet. LLDV has none, so the PQ picture is processed as SDR and looks washed out.
 * The same firmware has a mode where the TV supplies the HDR values. This selects it only while LLDV is arriving:
 *   CTL  bits 20-21 = 1: PQ, values from the TV; bits 8-19: peak in tens of nits
 *   SRC  bits 0-3   = 0: no HDR data from the source (6 = HDMI, the normal value)
 *   MODE bits 8-13  = 0x11: PQ in the colour stage
 * Registers only. Nothing is written to memory or flash, and rmmod or a restart undoes it. */
extern void *ioremap(unsigned long phys, unsigned long size);
extern void iounmap(volatile void *p);
extern void msleep(unsigned ms);
extern void usleep_range(unsigned long lo, unsigned long hi);
extern int printk(const char *fmt, ...);
struct task_struct;
extern struct task_struct *kthread_create_on_node(int (*fn)(void *), void *data, int node, const char *fmt, ...);
extern int wake_up_process(struct task_struct *t);
extern int kthread_stop(struct task_struct *t);
extern _Bool kthread_should_stop(void);

#define PORTS 4u
#define RX(port) (0x590000ul + (port) * 0x8000ul + 0x1000ul)
#define VS_ID 0x1E4    /* Dolby ID in the upper 24 bits */
#define VS_FLAGS 0x1E8 /* bits 0-1: low latency, Dolby Vision */
#define LINK 0x5C2720ul /* low half: selected HDMI port */
#define SRC 0x720D3Cul
#define CTL 0x710C84ul
#define MODE 0x720CD0ul
#define SRC_BITS 0xfu
#define SRC_HDMI 6u
#define CTL_BITS 0x003fff00u
#define CTL_PQ ((1u << 20) | (cfg.peak << 8))
#define MODE_BITS 0x3f00u
#define MODE_PQ 0x1100u
#define POLL_MS 20
#define LOST 10 /* polls without LLDV before switching back */

/* Filled in by PqModule.cs, which finds it by its first word. */
static volatile struct { unsigned magic, ports, peak; } cfg __attribute__((section(".data"))) = { 0x51504456, 0, 0 };

static volatile unsigned *link, *rx[PORTS], *src, *ctl, *mode;
static struct task_struct *task;

static void put(volatile unsigned *r, unsigned bits, unsigned v) { *r = (*r & ~bits) | v; __asm__ volatile("dsb sy" ::: "memory"); }

/* The chip rewrites MODE every frame from what it read, so repeat until our write is the one that stays. */
static void set_mode(unsigned v)
{
	unsigned n;
	for (n = 0; n < 300 && (*mode & MODE_BITS) != v; n++) { put(mode, MODE_BITS, v); usleep_range(700, 900); }
}

static void set_ctl(unsigned v) { if ((*ctl & CTL_BITS) != v) put(ctl, CTL_BITS, v); }

static int lldv(void)
{
	unsigned p = *link & 0xffff;
	return p < PORTS && (cfg.ports >> p & 1) && (rx[p][VS_ID / 4] & 0xffffff00u) == 0x00D04600u && (rx[p][VS_FLAGS / 4] & 3) == 3;
}

static void off(void)
{
	unsigned n;
	set_mode(0); set_ctl(0);
	/* 0 is ours. Any other value means the TV has chosen another source, so leave it. */
	for (n = 0; n < 10; n++) {
		if ((*src & SRC_BITS) == 0) put(src, SRC_BITS, SRC_HDMI);
		msleep(10);
		if ((*src & SRC_BITS) != 0) break;
	}
	set_ctl(0);
}

static int run(void *unused)
{
	unsigned miss = 0, on = 0, s;
	while (!kthread_should_stop()) {
		s = *src & SRC_BITS;
		if (!on) {
			if (s == SRC_HDMI && lldv()) {
				set_mode(MODE_PQ); set_ctl(CTL_PQ); put(src, SRC_BITS, 0);
				msleep(40); /* two frames, so the writes have landed */
				on = 1; miss = 0;
				printk("\0016vldv_pq: LLDV, PQ on, peak %u nits\n", cfg.peak * 10);
			}
		} else {
			miss = lldv() ? 0 : miss + 1;
			if ((s != 0 && s != SRC_HDMI) || miss >= LOST) { off(); on = 0; printk("\0016vldv_pq: off\n"); }
			else { if (s) put(src, SRC_BITS, 0); set_ctl(CTL_PQ); set_mode(MODE_PQ); }
		}
		msleep(POLL_MS);
	}
	if (on) off();
	return 0;
}

static void unmap(void)
{
	unsigned p;
	for (p = 0; p < PORTS; p++) if (rx[p]) iounmap(rx[p]);
	if (link) iounmap(link);
	if (src) iounmap(src);
	if (ctl) iounmap(ctl);
	if (mode) iounmap(mode);
}

int init_module(void)
{
	unsigned p, ok = 1;
	if (!cfg.ports || !cfg.peak || cfg.peak > 1000) return -22;
	for (p = 0; p < PORTS; p++) if (!(rx[p] = ioremap(RX(p), 0x1000))) ok = 0;
	link = ioremap(LINK, 4); src = ioremap(SRC, 4); ctl = ioremap(CTL, 4); mode = ioremap(MODE, 4);
	if (!ok || !link || !src || !ctl || !mode) { unmap(); return -12; }
	/* Both are clear on stock firmware. If not, something else uses this mode, so write nothing. */
	if ((*ctl & CTL_BITS) || (*mode & MODE_BITS)) { unmap(); return -16; }
	task = kthread_create_on_node(run, (void *)0, -1, "vldv_pq");
	if ((unsigned long)task >= (unsigned long)-4095) { unmap(); return -11; }
	wake_up_process(task);
	return 0;
}

void cleanup_module(void) { kthread_stop(task); unmap(); }

/* struct module offsets, checked against the discovery plan before loading */
struct tm { char a[0xc]; char name[56]; char b[0xd8 - 0xc - 56]; int (*init)(void); char c[0x1d8 - 0xdc]; void (*exit)(void); char d[0x200 - 0x1dc]; };
_Static_assert(sizeof(struct tm) == 0x200, "size");
struct tm __this_module __attribute__((section(".gnu.linkonce.this_module"), aligned(64), used)) = { .name = "vldv_pq", .init = init_module, .exit = cleanup_module };
/* PqModule.cs writes the TV's vermagic over the padding; the loader skips the zeros that are left. */
static const char modinfo[4 + 128] __attribute__((section(".modinfo"), used, aligned(1))) = "license=GPL\0depends=\0name=vldv_pq\0vermagic=";
__asm__(".section .plt,\"ax\",%progbits\n.byte 0\n.section .init.plt,\"ax\",%progbits\n.byte 0\n.text\n");
