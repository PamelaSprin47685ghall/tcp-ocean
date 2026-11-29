/* wanem.c - user-space WAN emulator for the TBTun v2 testbed, used when the kernel has no sch_netem
 * (e.g. minimal container kernels).  One TUN device in the router namespace; policy routing sends every
 * forwarded packet from the two veths into the TUN; wanem delays / drops / rate-limits it and writes it
 * back; the kernel then forwards it to its destination (packets arriving from the TUN use the main table).
 *
 * Per direction (keyed by destination IPv4: 10.200.1.0/24 = "to near" (downlink), else "to far" (uplink)):
 *
 *   Two-stage service (v2):
 *     1. Per-5-tuple readiness (optional). The tuple may burst up to tuple_bucket_bytes, then proceeds
 *        at tuple_mbit. Credit is virtual time: next_free may sit up to burst_ns in the past. Charging
 *        does not clamp that time up to "now" (that used to cancel the burst).
 *        tuple_mode=shaper (default): a packet that exceeds the bucket waits.
 *        tuple_mode=policer: a packet that exceeds the bucket is dropped (drop_tuple).
 *     2. Packets whose per-flow ready time has been reached compete for the shared directional link
 *        (serialisation at rate_to_far_mbit / rate_to_near_mbit, each falling back to rate_mbit).
 *        A packet that is not yet flow-ready does not reserve the link
 *        and cannot block other ready flows. Then + OWD + jitter.
 *
 *   loss_point=before (default): iid / Gilbert-Elliott / outage applied at ingress, before either stage
 *     (dropped packets do not consume per-tuple or shared service).
 *   loss_point=after: the same loss is applied after the packet has been assigned a shared-link slot
 *     (it consumed bottleneck service, then may be dropped).
 *
 * Write path: TUN is non-blocking. out counts only successful writes (write_ok). EAGAIN parks the
 * packet on a bounded pending-write queue (write_retry); the queue overflowing, or a hard write error,
 * is write_error_drop and records an error class. SIGTERM/SIGINT flush final stats (end queue depths).
 *
 * Config: key=value lines in a file, re-read on SIGHUP.  Stats: written to <stats> every second and
 * at exit. drop_synack=N drops the first N TCP SYN-ACKs towards near (a handshake retransmit on demand).
 * Deterministic: loss RNG is SplitMix64 seeded from config "seed" (default 1).
 * Build: gcc -O2 -o wanem wanem.c -lm
 *        gcc -O2 -DWANEM_SCHED_TEST -o test_wanem wanem.c -lm
 * Run: wanem <tun-name> <config> <stats>
 *
 * Freeze log (<stats>.freeze, one JSON line per event): a packet written WANEM_FREEZE_MS or more after
 * its due time means the emulated link stopped (wanem or the whole box was not running, or the TUN
 * write was stuck). Consecutive late packets form one event: start = earliest due time, end = last late
 * write. Times are CLOCK_REALTIME seconds. This is a measurement, never a behaviour change.
 */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <linux/if.h>
#include <linux/if_tun.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <time.h>
#include <unistd.h>

#define WANEM_VERSION "2"

enum { MODE_SHAPER = 0, MODE_POLICER = 1 };
enum { LOSS_BEFORE = 0, LOSS_AFTER = 1 };
enum { ACK_SHADOW_OFF = 0, ACK_SHADOW_TO_FAR = 1 };

typedef struct {
    double owd_ms, jitter_ms, rate_mbit, loss, ge_p, ge_r, ge_1h, ge_1k, out_ms, out_every_s;
    long limit; uint64_t seed; long drop_synack;
    double tuple_mbit; long tuple_bucket_bytes;
    int tuple_mode;   /* MODE_SHAPER or MODE_POLICER */
    int tuple_dirs;   /* bit0 = to_far (uplink), bit1 = to_near (downlink); 3 = both */
    int loss_point;   /* LOSS_BEFORE or LOSS_AFTER */
    long write_queue; /* pending-write cap (EAGAIN) */
    /* 0 = use rate_mbit. to_far is uplink (not 10.200.1.0/24); to_near is downlink. */
    double rate_to_far_mbit, rate_to_near_mbit;
    int tuple_ack_shadow; /* ACK_SHADOW_OFF or ACK_SHADOW_TO_FAR */
} cfg_t;

typedef struct {
    double tx_free_ns;
    int ge_bad;
    uint64_t in, out, drop_loss, drop_out, drop_limit, drop_tuple, ack_shadow;
    uint64_t write_attempt, write_ok, write_retry, write_error_drop;
} dir_t;

typedef struct {
    uint64_t t_ns;      /* flow_ready (wait heap) or write time (due heap) */
    uint32_t len;
    uint32_t seq;
    unsigned char flags; /* bit0: drop after the shared-link slot (drop_synack, after) */
    unsigned char *buf;
} pkt_t;

typedef struct { pkt_t *a; long n, cap; } heap_t;

#define TCAP 65536
typedef struct {
    uint32_t sip, dip;
    uint16_t sport, dport;
    uint8_t proto, used;
    uint64_t next_free_ns, last_seen_ns;
} tuple_t;

typedef struct {
    unsigned char *buf;
    uint32_t len;
    uint32_t seq;
} wpending_t;

#define WQ_MAX 65536

static cfg_t C;
static dir_t D[2];
static volatile sig_atomic_t reload = 1;
static volatile sig_atomic_t ending = 0;
static heap_t wait_h, due_h;          /* wait: flow-ready; due: release/write time */
static uint64_t rng, seqc;
static tuple_t *Ttab;
static uint64_t tuple_active, tuple_shaped;
static wpending_t *wq;
static long wqn, wq_cap, wq_hi;
static int write_err_last;
static uint64_t write_err_eagain, write_err_intr, write_err_other;

static uint64_t sm64(void) { uint64_t z = (rng += 0x9E3779B97F4A7C15ULL); z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ULL; z = (z ^ (z >> 27)) * 0x94D049BB133111EBULL; return z ^ (z >> 31); }
static double u01(void) { return (sm64() >> 11) * (1.0 / 9007199254740992.0); }
static double nrm(void) { double a = u01() + 1e-12, b = u01(); return __builtin_sqrt(-2 * __builtin_log(a)) * __builtin_cos(6.283185307179586 * b); }
static uint64_t now_ns(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return (uint64_t)t.tv_sec * 1000000000ULL + t.tv_nsec; }
static void on_hup(int s) { (void)s; reload = 1; }
static void on_term(int s) { (void)s; ending = 1; }

static int less(const pkt_t *a, const pkt_t *b) { return a->t_ns < b->t_ns || (a->t_ns == b->t_ns && a->seq < b->seq); }
static void hgrow(heap_t *h) { if (h->n == h->cap) { h->cap = h->cap ? h->cap * 2 : 4096; h->a = realloc(h->a, (size_t)h->cap * sizeof(pkt_t)); } }
static void hpush(heap_t *h, pkt_t p) {
    hgrow(h);
    long i = h->n++;
    h->a[i] = p;
    while (i > 0) { long q = (i - 1) / 2; if (!less(&h->a[i], &h->a[q])) break; pkt_t t = h->a[i]; h->a[i] = h->a[q]; h->a[q] = t; i = q; }
}
static pkt_t hpop(heap_t *h) {
    pkt_t r = h->a[0];
    h->a[0] = h->a[--h->n];
    long i = 0;
    for (;;) {
        long l = 2 * i + 1, m = i;
        if (l < h->n && less(&h->a[l], &h->a[m])) m = l;
        if (l + 1 < h->n && less(&h->a[l + 1], &h->a[m])) m = l + 1;
        if (m == i) break;
        pkt_t t = h->a[i]; h->a[i] = h->a[m]; h->a[m] = t; i = m;
    }
    return r;
}
static long queued_total(void) { return wait_h.n + due_h.n + wqn; }

static uint32_t thash(uint32_t sip, uint32_t dip, uint16_t sp, uint16_t dp, uint8_t proto) {
    uint64_t x = ((uint64_t)sip << 32) ^ dip ^ ((uint64_t)sp << 16) ^ dp ^ ((uint64_t)proto << 8);
    x *= 0x9E3779B97F4A7C15ULL;
    return (uint32_t)(x ^ (x >> 32));
}

static int parse_tuple(const unsigned char *p, int n, uint32_t *sip, uint32_t *dip,
                       uint16_t *sp, uint16_t *dp, uint8_t *proto) {
    if (n < 20 || (p[0] >> 4) != 4) return -1;
    int ihl = (p[0] & 15) * 4;
    if (ihl < 20 || n < ihl + 4) return -1;
    if ((((p[6] << 8) | p[7]) & 0x1fff) != 0) return -1; /* fragmented: no ports */
    *proto = p[9];
    if (*proto != 6 && *proto != 17) return -1;
    memcpy(sip, p + 12, 4);
    memcpy(dip, p + 16, 4);
    memcpy(sp, p + ihl, 2);
    memcpy(dp, p + ihl + 2, 2);
    return 0;
}

static tuple_t *tuple_get(uint32_t sip, uint32_t dip, uint16_t sp, uint16_t dp, uint8_t proto, uint64_t tn) {
    if (!Ttab) {
        Ttab = calloc(TCAP, sizeof *Ttab);
        if (!Ttab) return NULL;
    }
    uint32_t h = thash(sip, dip, sp, dp, proto);
    int free_i = -1;
    for (int p = 0; p < TCAP; p++) {
        uint32_t i = (h + (uint32_t)p) % TCAP;
        tuple_t *e = &Ttab[i];
        if (!e->used) { if (free_i < 0) free_i = (int)i; break; }
        if (e->sip == sip && e->dip == dip && e->sport == sp && e->dport == dp && e->proto == proto)
            return e;
        if (tn > e->last_seen_ns && tn - e->last_seen_ns > 60ULL * 1000000000ULL) {
            if (free_i < 0) free_i = (int)i;
        }
    }
    if (free_i < 0) return NULL;
    tuple_t *e = &Ttab[free_i];
    if (e->used) tuple_active--;
    memset(e, 0, sizeof *e);
    e->used = 1; e->sip = sip; e->dip = dip; e->sport = sp; e->dport = dp; e->proto = proto;
    tuple_active++;
    return e;
}

/* Per-tuple virtual-time leaky bucket.
 * next_free may be in the past (accumulated credit), floored at now - burst_ns.
 * Charge from that virtual time, not from max(next_free, now): clamping to now cancelled the burst.
 * Returns 0 and writes the earliest time this packet may enter the shared link;
 * returns -1 if a policer drops it (drop_tuple already counted). */
/* Complete, unfragmented IPv4/TCP ACK with no payload and no SYN/FIN/RST.
 * DF is allowed; zero offset forbids non-first fragments and MF forbids first fragments. */
static int plain_tcp_ack(const unsigned char *p, int n) {
    if (n < 40 || (p[0] >> 4) != 4) return 0;
    int ihl = (p[0] & 15) * 4;
    if (ihl < 20 || n < ihl + 20) return 0;
    if ((((p[6] << 8) | p[7]) & 0x3fff) != 0) return 0;
    if (p[9] != 6 || ((p[2] << 8) | p[3]) != n) return 0;
    int doff = (p[ihl + 12] >> 4) * 4;
    if (doff < 20 || ihl + doff > n) return 0;
    uint8_t f = p[ihl + 13];
    return (f & 0x10) != 0 && (f & (0x02 | 0x01 | 0x04)) == 0 && n == ihl + doff;
}

/* shadow_out is optional. -1 is a real policer drop; a would-drop plain ACK may be
 * admitted with shadow=1 only by the explicit to_far opt-in, with no token charge. */
static int tuple_accept_ex(const unsigned char *pkt, int n, uint64_t tn, int di,
                           uint64_t *ready_out, int *shadow_out) {
    if (shadow_out) *shadow_out = 0;
    uint32_t sip, dip; uint16_t sp, dp; uint8_t proto;
    if (C.tuple_mbit <= 0) { *ready_out = tn; return 0; }
    /* Direction scope. A bypassed direction does no bucket work at all: no table entry, no
     * charge, no debt. That is the only honest way to isolate "the feedback direction is
     * policed" - raising the rate instead would still write next_free_ns and carry the
     * skipped traffic as a future debt. Shared-link pacing below is untouched. */
    if (!(C.tuple_dirs & (1 << di))) { *ready_out = tn; return 0; }
    if (parse_tuple(pkt, n, &sip, &dip, &sp, &dp, &proto) < 0) { *ready_out = tn; return 0; }
    tuple_t *e = tuple_get(sip, dip, sp, dp, proto, tn);
    if (!e) { *ready_out = tn; return 0; }
    e->last_seen_ns = tn;
    double rate_bps = C.tuple_mbit * 1e6;
    uint64_t burst_ns = 0;
    if (C.tuple_bucket_bytes > 0 && rate_bps > 0)
        burst_ns = (uint64_t)(C.tuple_bucket_bytes * 8.0 / rate_bps * 1e9);
    uint64_t floor_ns = (tn > burst_ns) ? tn - burst_ns : 0;
    if (e->next_free_ns < floor_ns) e->next_free_ns = floor_ns;
    uint64_t virt = e->next_free_ns; /* may be < tn — that is the unused burst credit */
    if (C.tuple_mode == MODE_POLICER) {
        /* Drop when the packet does not fit in the tokens currently on hand.
         * The shaper would instead send immediately and push next_free into the future. */
        double tokens = 0;
        if (virt <= tn && rate_bps > 0)
            tokens = (double)(tn - virt) * rate_bps / 8.0 / 1e9;
        if (tokens + 1e-9 < (double)n) {
            if (di == 0 && C.tuple_ack_shadow == ACK_SHADOW_TO_FAR &&
                shadow_out && plain_tcp_ack(pkt, n)) {
                *shadow_out = 1;
                *ready_out = tn;
                return 0;
            }
            return -1;
        }
    }
    uint64_t ser = (rate_bps > 0) ? (uint64_t)(n * 8.0 / rate_bps * 1e9) : 0;
    e->next_free_ns = virt + ser;
    if (virt > tn) {
        tuple_shaped++;
        *ready_out = virt;
    } else {
        *ready_out = tn;
    }
    return 0;
}

/* The one admission helper for both the live reader and the schedule test, so the two
 * cannot disagree about a drop or a shadow admission. Confined here on purpose: one
 * place increments drop_tuple and ack_shadow. Returns -1 for a real drop, 1 only for a
 * plain ACK admitted by the to_far opt-in, 0 for an ordinary admission. */
static int admit_packet(dir_t *d, const unsigned char *pkt, int n, uint64_t tn, int di,
                        uint64_t *ready_out) {
    int shadow = 0;
    int r = tuple_accept_ex(pkt, n, tn, di, ready_out, &shadow);
    if (r < 0) { d->drop_tuple++; return -1; }
    if (shadow) d->ack_shadow++;
    return shadow;
}

static int lost(dir_t *d, uint64_t t) {
    if (C.out_every_s > 0 && C.out_ms > 0) {
        double per = C.out_every_s * 1e9, ph = (double)(t % (uint64_t)per);
        if (ph >= per - C.out_ms * 1e6) { d->drop_out++; return 1; }
    }
    if (C.ge_p > 0 || C.ge_r > 0) {
        if (!d->ge_bad) { if (u01() < C.ge_p) d->ge_bad = 1; } else { if (u01() < C.ge_r) d->ge_bad = 0; }
        double pl = d->ge_bad ? C.ge_1h : C.ge_1k;
        if (u01() < pl) { d->drop_loss++; return 1; }
        return 0;
    }
    if (C.loss > 0 && u01() < C.loss) { d->drop_loss++; return 1; }
    return 0;
}

/* Assign a shared-link slot to a flow-ready packet. Does not advance the link for
 * packets that are not yet ready: the caller only hands over packets with ready <= now
 * (or, in the offline test, ready <= the virtual 'now'). */
static double dir_rate_mbit(int di) {
    double r = di ? C.rate_to_near_mbit : C.rate_to_far_mbit;
    return (r > 0.0) ? r : C.rate_mbit;
}

static uint64_t link_assign(dir_t *d, uint64_t ready, int n, uint64_t now, int di) {
    uint64_t start = ready;
    if (d->tx_free_ns > (double)start) start = (uint64_t)d->tx_free_ns;
    if (start < now) start = now;
    double rate = dir_rate_mbit(di);
    double ser = (rate > 0) ? (n * 8.0 / (rate * 1e6) * 1e9) : 0;
    d->tx_free_ns = (double)start + ser;
    return (uint64_t)d->tx_free_ns;
}

static uint64_t add_delay(uint64_t depart, uint64_t now) {
    double rel = (double)depart + C.owd_ms * 1e6 + (C.jitter_ms > 0 ? nrm() * C.jitter_ms * 1e6 : 0);
    if (rel < (double)now) rel = (double)now;
    if (rel < 0) rel = 0;
    return (uint64_t)rel;
}

/* Move every flow-ready packet onto the shared link, then onto the due (write) heap. */
static void promote_ready(uint64_t now) {
    while (wait_h.n && wait_h.a[0].t_ns <= now) {
        pkt_t p = hpop(&wait_h);
        int di = (int)(p.seq >> 31);
        dir_t *d = &D[di];
        uint64_t depart = link_assign(d, p.t_ns, (int)p.len, now, di);
        if ((p.flags & 1) || (C.loss_point == LOSS_AFTER && lost(d, now))) {
            if (p.flags & 1) d->drop_loss++;
            free(p.buf);
            continue;
        }
        p.t_ns = add_delay(depart, now);
        hpush(&due_h, p);
    }
}

static void note_write_err(int err) {
    write_err_last = err;
    if (err == EAGAIN || err == EWOULDBLOCK) write_err_eagain++;
    else if (err == EINTR) write_err_intr++;
    else write_err_other++;
}

static const char *err_class(void) {
    if (write_err_other) return "other";
    if (write_err_intr && !write_err_eagain) return "eintr";
    if (write_err_eagain) return "eagain";
    if (write_err_last == 0) return "none";
    return "other";
}

static void wq_push(unsigned char *buf, uint32_t len, uint32_t seq) {
    /* The top bit of seq names the direction, exactly as in write_one and
     * flush_pending. A packet dropped here must be counted or the conservation
     * check (in == out + drop) silently loses it. */
    int di = (int)(seq >> 31);
    dir_t *d = &D[di];
    if (wqn == wq_cap) {
        long cap = wq_cap ? wq_cap * 2 : 64;
        if (cap > WQ_MAX) cap = WQ_MAX;
        if (cap <= wq_cap) { d->write_error_drop++; free(buf); return; }
        wpending_t *n = realloc(wq, (size_t)cap * sizeof *wq);
        if (!n) { d->write_error_drop++; free(buf); return; }
        wq = n; wq_cap = cap;
    }
    wq[wqn].buf = buf; wq[wqn].len = len; wq[wqn].seq = seq; wqn++;
    if (wqn > wq_hi) wq_hi = wqn;
}

/* Try to write one packet. Returns 1 if consumed (ok or dropped), 0 if parked on EAGAIN. */
static int write_one(int fd, unsigned char *buf, uint32_t len, uint32_t seq) {
    int di = (int)(seq >> 31);
    dir_t *d = &D[di];
    d->write_attempt++;
    ssize_t w = write(fd, buf, len);
    if (w == (ssize_t)len) {
        d->write_ok++;
        d->out++;
        free(buf);
        return 1;
    }
    int err = errno;
    if (w < 0 && (err == EAGAIN || err == EWOULDBLOCK || err == EINTR)) {
        d->write_retry++;
        note_write_err(err);
        if (wqn >= C.write_queue) {
            d->write_error_drop++;
            free(buf);
            return 1;
        }
        wq_push(buf, len, seq);
        return 0;
    }
    note_write_err(err);
    d->write_error_drop++;
    free(buf);
    return 1;
}

static void flush_pending(int fd) {
    long dst = 0;
    for (long i = 0; i < wqn; i++) {
        int di = (int)(wq[i].seq >> 31);
        dir_t *d = &D[di];
        d->write_attempt++;
        ssize_t w = write(fd, wq[i].buf, wq[i].len);
        if (w == (ssize_t)wq[i].len) {
            d->write_ok++;
            d->out++;
            free(wq[i].buf);
            continue;
        }
        int err = errno;
        if (w < 0 && (err == EAGAIN || err == EWOULDBLOCK || err == EINTR)) {
            d->write_retry++;
            note_write_err(err);
            wq[dst++] = wq[i];
            continue;
        }
        note_write_err(err);
        d->write_error_drop++;
        free(wq[i].buf);
    }
    wqn = dst;
}

#ifndef WANEM_FREEZE_MS
#define WANEM_FREEZE_MS 50
#endif
static FILE *freeze_log;
static uint64_t fz_start, fz_end, fz_late_max, fz_packets;
static void freeze_flush(void) {
    if (!fz_packets) return;
    if (freeze_log) {
        struct timespec rt; clock_gettime(CLOCK_REALTIME, &rt);
        double off = (double)rt.tv_sec + rt.tv_nsec / 1e9 - now_ns() / 1e9;
        fprintf(freeze_log, "{\"kind\": \"freeze\", \"source\": \"wanem\", \"start\": %.4f, \"end\": %.4f,"
                " \"ms\": %.1f, \"late_max_ms\": %.1f, \"packets\": %llu, \"write_pending\": %ld}\n",
                fz_start / 1e9 + off, fz_end / 1e9 + off, (fz_end - fz_start) / 1e6, fz_late_max / 1e6,
                (unsigned long long)fz_packets, wqn);
        fflush(freeze_log);
    }
    fz_packets = 0;
}
/* due: when the packet should have left; t: when it is leaving. */
static void freeze_note(uint64_t due, uint64_t t) {
    uint64_t late = t > due ? t - due : 0;
    if (late < (uint64_t)WANEM_FREEZE_MS * 1000000ULL) { freeze_flush(); return; }
    if (fz_packets && due > fz_end) freeze_flush();
    if (!fz_packets) { fz_start = due; fz_late_max = 0; }
    if (due < fz_start) fz_start = due;
    fz_end = t;
    if (late > fz_late_max) fz_late_max = late;
    fz_packets++;
}

static void emit_due(int fd, uint64_t t) {
    if (wqn) flush_pending(fd);
    while (due_h.n && due_h.a[0].t_ns <= t) {
        pkt_t p = hpop(&due_h);
        freeze_note(p.t_ns, t);
        if (!write_one(fd, p.buf, p.len, p.seq))
            break; /* EAGAIN: parked; later dues wait so writes stay in order */
    }
}

static void write_stats(const char *path) {
    FILE *s = fopen(path, "w");
    if (!s) return;
    for (int i = 0; i < 2; i++) {
        fprintf(s, "%s in %llu out %llu drop_loss %llu drop_outage %llu drop_limit %llu drop_tuple %llu"
                    " write_attempt %llu write_ok %llu write_retry %llu write_error_drop %llu ack_shadow %llu\n",
                i ? "to_near" : "to_far",
                (unsigned long long)D[i].in, (unsigned long long)D[i].out,
                (unsigned long long)D[i].drop_loss, (unsigned long long)D[i].drop_out,
                (unsigned long long)D[i].drop_limit, (unsigned long long)D[i].drop_tuple,
                (unsigned long long)D[i].write_attempt, (unsigned long long)D[i].write_ok,
                (unsigned long long)D[i].write_retry, (unsigned long long)D[i].write_error_drop,
                (unsigned long long)D[i].ack_shadow);
    }
    fprintf(s, "queued %ld wait %ld due %ld write_pending %ld write_pending_hi %ld"
                " tuples %llu shaped %llu write_err_class %s write_err_last %d"
                " write_err_eagain %llu write_err_intr %llu write_err_other %llu wanem_version %s"
                " tuple_mode %s tuple_dirs %d loss_point %s write_queue %ld tuple_ack_shadow %s\n",
            queued_total(), wait_h.n, due_h.n, wqn, wq_hi,
            (unsigned long long)tuple_active, (unsigned long long)tuple_shaped,
            err_class(), write_err_last,
            (unsigned long long)write_err_eagain, (unsigned long long)write_err_intr,
            (unsigned long long)write_err_other, WANEM_VERSION,
            C.tuple_mode == MODE_POLICER ? "policer" : "shaper",
            C.tuple_dirs,
            C.loss_point == LOSS_AFTER ? "after" : "before",
            C.write_queue,
            C.tuple_ack_shadow == ACK_SHADOW_TO_FAR ? "to_far" : "off");
    fclose(s);
}

static void load(const char *path) {
    /* tuple_dirs defaults to 3 (both) so a config that predates the key behaves exactly
     * as it always did; memset alone would mean 0 and silently disable the bucket. */
    cfg_t c = { 200, 0, 1000, 0, 0, 0, 0, 0, 0, 0, 100000, 1, 0, 0, 32000, MODE_SHAPER, 3, LOSS_BEFORE, 4096, 0, 0, ACK_SHADOW_OFF };
    FILE *f = fopen(path, "r"); char line[256], k[64], val[128];
    if (f) {
        while (fgets(line, sizeof line, f)) {
            char *s = line;
            while (*s == ' ' || *s == '\t') s++;
            if (*s == '#' || *s == '\n' || *s == '\0') continue;
            if (sscanf(s, "%63[^=]=%127s", k, val) != 2) continue;
            if (!strcmp(k, "tuple_mode")) {
                c.tuple_mode = !strcmp(val, "policer") ? MODE_POLICER : MODE_SHAPER;
            } else if (!strcmp(k, "tuple_dirs")) {
                if (!strcmp(val, "both")) c.tuple_dirs = 3;
                else if (!strcmp(val, "to_far")) c.tuple_dirs = 1;
                else if (!strcmp(val, "to_near")) c.tuple_dirs = 2;
                else {
                    fprintf(stderr, "wanem: bad tuple_dirs '%s' (both|to_far|to_near)\n", val);
                    exit(2);
                }
            } else if (!strcmp(k, "tuple_ack_shadow")) {
                if (!strcmp(val, "off")) c.tuple_ack_shadow = ACK_SHADOW_OFF;
                else if (!strcmp(val, "to_far")) c.tuple_ack_shadow = ACK_SHADOW_TO_FAR;
                else { fprintf(stderr, "wanem: bad tuple_ack_shadow %s (off|to_far)\n", val); exit(2); }
            } else if (!strcmp(k, "loss_point")) {
                c.loss_point = !strcmp(val, "after") ? LOSS_AFTER : LOSS_BEFORE;
            } else {
                double v = atof(val);
                if (!strcmp(k, "owd_ms")) c.owd_ms = v;
                else if (!strcmp(k, "jitter_ms")) c.jitter_ms = v;
                else if (!strcmp(k, "rate_mbit")) c.rate_mbit = v;
                else if (!strcmp(k, "rate_to_far_mbit")) c.rate_to_far_mbit = v;
                else if (!strcmp(k, "rate_to_near_mbit")) c.rate_to_near_mbit = v;
                else if (!strcmp(k, "loss")) c.loss = v;
                else if (!strcmp(k, "ge_p")) c.ge_p = v;
                else if (!strcmp(k, "ge_r")) c.ge_r = v;
                else if (!strcmp(k, "ge_1h")) c.ge_1h = v;
                else if (!strcmp(k, "ge_1k")) c.ge_1k = v;
                else if (!strcmp(k, "outage_ms")) c.out_ms = v;
                else if (!strcmp(k, "outage_every_s")) c.out_every_s = v;
                else if (!strcmp(k, "limit")) c.limit = (long)v;
                else if (!strcmp(k, "seed")) c.seed = (uint64_t)v;
                else if (!strcmp(k, "drop_synack")) c.drop_synack = (long)v;
                else if (!strcmp(k, "tuple_mbit")) c.tuple_mbit = v;
                else if (!strcmp(k, "tuple_bucket_bytes")) c.tuple_bucket_bytes = (long)v;
                else if (!strcmp(k, "write_queue")) c.write_queue = (long)v > 0 ? (long)v : 4096;
            }
        }
        fclose(f);
    }
    if (c.write_queue > WQ_MAX) c.write_queue = WQ_MAX;
    C = c; rng = c.seed * 0x2545F4914F6CDD1DULL;
    fprintf(stderr, "wanem %s: owd %.1f ms jitter %.1f rate %.0f Mbit (to_far %.0f to_near %.0f) loss %.4f ge(%.3f,%.3f,%.3f,%.3f) "
                    "outage %.0f ms/%.1f s limit %ld seed %llu tuple %.3f Mbit bucket %ld B "
                    "tuple_mode %s tuple_dirs %d loss_point %s write_queue %ld tuple_ack_shadow %s\n",
            WANEM_VERSION, C.owd_ms, C.jitter_ms, C.rate_mbit, dir_rate_mbit(0), dir_rate_mbit(1),
            C.loss, C.ge_p, C.ge_r, C.ge_1h, C.ge_1k,
            C.out_ms, C.out_every_s, C.limit, (unsigned long long)C.seed,
            C.tuple_mbit, C.tuple_bucket_bytes,
            C.tuple_mode == MODE_POLICER ? "policer" : "shaper",
            C.tuple_dirs,
            C.loss_point == LOSS_AFTER ? "after" : "before",
            C.write_queue,
            C.tuple_ack_shadow == ACK_SHADOW_TO_FAR ? "to_far" : "off");
}

#ifdef WANEM_SCHED_TEST
/* Offline schedule tests (no TUN). See the review's 2-flow example and the burst/policer cases. */
static int failures;

static void reset_sched(void) {
    memset(D, 0, sizeof D);
    while (wait_h.n) { pkt_t p = hpop(&wait_h); free(p.buf); }
    while (due_h.n) { pkt_t p = hpop(&due_h); free(p.buf); }
    if (Ttab) memset(Ttab, 0, TCAP * sizeof *Ttab);
    tuple_active = tuple_shaped = seqc = 0;
}

/* Minimal IPv4+TCP packet with a unique source port identifying the flow. */
static unsigned char *fake_pkt(int flow, int len) {
    unsigned char *p = calloc(1, (size_t)len);
    p[0] = 0x45;
    p[2] = (unsigned char)(len >> 8); p[3] = (unsigned char)len;
    p[9] = 6;
    p[12] = 10; p[13] = 200; p[14] = 1; p[15] = 2;
    p[16] = 10; p[17] = 200; p[18] = 2; p[19] = 2;
    p[20] = (unsigned char)((0xC000 + flow) >> 8);
    p[21] = (unsigned char)(0xC000 + flow);
    p[22] = 0x20; p[23] = 0xFB; /* dst 8443 */
    return p;
}

static void ingest(int flow, int len, uint64_t arrival, int di) {
    unsigned char *buf = fake_pkt(flow, len);
    uint64_t ready = arrival;
    if (admit_packet(&D[di], buf, len, arrival, di, &ready) < 0) {
        free(buf);
        return;
    }
    if (queued_total() >= C.limit) { D[di].drop_limit++; free(buf); return; }
    pkt_t p;
    p.t_ns = ready;
    p.len = (uint32_t)len;
    p.seq = (uint32_t)((seqc++ & 0x7FFFFFFF) | ((uint32_t)di << 31));
    p.flags = 0;
    p.buf = buf;
    hpush(&wait_h, p);
}

/* Collect due-heap write times after promoting up to 'now'. owd is left at 0 in tests. */
static int collect_due(uint64_t now, uint64_t *out, int maxn) {
    promote_ready(now);
    int k = 0;
    /* copy in heap order by popping */
    heap_t saved = {0};
    while (due_h.n && k < maxn) {
        pkt_t p = hpop(&due_h);
        out[k++] = p.t_ns;
        hpush(&saved, p);
    }
    while (saved.n) hpush(&due_h, hpop(&saved));
    return k;
}

static void expect(const char *name, int cond) {
    if (!cond) { fprintf(stderr, "FAIL %s\n", name); failures++; }
    else fprintf(stderr, "ok   %s\n", name);
}

/* Test-only packet builder: di picks the real direction address. declared_total
 * may differ from the allocation, which is how length validation is tested. */
static unsigned char *ack_case_pkt(int flow, int di, int ip_words, int tcp_words,
                                   uint8_t flags, int payload, int frag_off,
                                   int more_frags, int declared, uint8_t proto) {
    int len = ip_words * 4 + tcp_words * 4 + payload;
    unsigned char *p = calloc(1, (size_t)len);
    if (!p) return NULL;
    int total = declared >= 0 ? declared : len;
    p[0] = (unsigned char)(0x40 | ip_words);
    p[2] = (unsigned char)(total >> 8); p[3] = (unsigned char)total;
    p[6] = (unsigned char)(((frag_off >> 8) & 0x1f) | (more_frags ? 0x20 : 0));
    p[7] = (unsigned char)(frag_off & 0xff);
    p[8] = 64; p[9] = proto;
    p[12] = 10; p[13] = 200; p[14] = 1; p[15] = (unsigned char)(100 + flow);
    if (di == 1) { p[16] = 10; p[17] = 200; p[18] = 1; p[19] = 2; }
    else         { p[16] = 10; p[17] = 200; p[18] = 2; p[19] = 2; }
    int b = tcp_words * 4;
    p[b] = (unsigned char)(0xC000 >> 8); p[b + 1] = (unsigned char)(0xC000 + flow);
    p[b + 2] = 0x20; p[b + 3] = 0xFB;
    p[b + 12] = (unsigned char)(tcp_words << 4); p[b + 13] = flags;
    return p;
}

/* tuple_accept_ex returns -1 only for a real drop; shadow=1 only for a would-drop
 * plain ACK admitted without token charge. Admitted packets still use the shared link. */
static int ack_case(int flow, int di, int ip_words, int tcp_words, uint8_t flags,
                    int payload, int frag, int mf, int declared, uint8_t proto,
                    uint64_t arrival) {
    int len = ip_words * 4 + tcp_words * 4 + payload;
    unsigned char *buf = ack_case_pkt(flow, di, ip_words, tcp_words, flags, payload,
                                      frag, mf, declared, proto);
    if (!buf) return -2;
    uint64_t ready = arrival;
    int shadow = admit_packet(&D[di], buf, len, arrival, di, &ready);
    if (shadow < 0) { free(buf); return -1; }
    if (queued_total() >= C.limit) { D[di].drop_limit++; free(buf); return -2; }
    pkt_t p = { arrival, (uint32_t)len, (uint32_t)((seqc++ & 0x7fffffff) | ((uint32_t)di << 31)), 0, buf };
    hpush(&wait_h, p);
    return shadow ? 1 : 0;
}

int main(void) {
    /* Shared 1 Gbit, per-flow 4 Mbit, 32 kB burst, no delay (we assert on depart times). */
    memset(&C, 0, sizeof C);
    C.rate_mbit = 1000;
    C.tuple_mbit = 4;
    C.tuple_bucket_bytes = 32000;
    C.tuple_mode = MODE_SHAPER;
    C.tuple_dirs = 3;
    /* The default above is what every case below relies on: both directions policed. */
    C.loss_point = LOSS_BEFORE;
    C.limit = 100000;
    C.write_queue = 4096;
    C.owd_ms = 0;
    C.jitter_ms = 0;

    /* Review example: two flows, two 1500 B packets each, same arrival (t=0).
     * Per-flow spacing = 1500*8/4e6 = 3000 us. Shared ser = 1500*8/1e9 = 12 us.
     * A2 and B2 must not be released at the same instant: they serialize 12 us apart. */
    reset_sched();
    ingest(0, 1500, 0, 0); /* A1 */
    ingest(0, 1500, 0, 0); /* A2 */
    ingest(1, 1500, 0, 0); /* B1 */
    ingest(1, 1500, 0, 0); /* B2 */
    /* At t=0 only A1 and B1 are flow-ready. */
    uint64_t early[8]; int n0 = collect_due(0, early, 8);
    expect("t=0 promotes exactly 2 (A1,B1)", n0 == 2);
    expect("A1/B1 serialized 12 us apart", n0 == 2 && early[1] - early[0] == 12000);

    uint64_t late[8]; int n1 = collect_due(3000000ULL, late, 8);
    /* due heap still holds A1,B1 plus A2,B2 */
    expect("t=3000 us: 4 packets due", n1 == 4);
    /* The two later departures are A2,B2: 3000 us and 3012 us (plus any leftover link time,
     * which is only 24 us from A1/B1, well under 3000 us). */
    uint64_t a2 = late[2], b2 = late[3];
    expect("A2/B2 not simultaneous", a2 != b2);
    uint64_t gap = a2 > b2 ? a2 - b2 : b2 - a2;
    expect("A2/B2 share-link gap is 12 us", gap == 12000);
    /* depart = start + 12 us serialisation; start is 3000 us (link was free after 24 us). */
    expect("A2 departs at 3000+12 us (not pre-charged)", (a2 < b2 ? a2 : b2) == 3012000ULL);
    /* And the not-yet-ready A2 did not push B1 out: B1 departed at 12 us, not at 3000 us. */
    expect("B1 not blocked by not-ready A2", early[1] == 24000 || early[1] == 12000);

    /* Burst credit: after long idle, next_free is floored at now-burst; several packets
     * go immediately (ready=now) as long as they fit in 32 kB. 21*1500=31500 < 32000. */
    reset_sched();
    const uint64_t t_idle = 10ULL * 1000000000ULL; /* 10 s later */
    int immediate = 0;
    for (int i = 0; i < 21; i++) ingest(0, 1500, t_idle, 0);
    promote_ready(t_idle);
    expect("21 x 1500 B fit in 32 kB burst and are ready at once", wait_h.n == 0 && due_h.n == 21);
    /* 22 x 1500 B = 33000 > 32 kB, but the 22nd still starts now (goes into debt).
     * The 23rd must wait until next_free (about 2 ms later). */
    reset_sched();
    for (int i = 0; i < 23; i++) ingest(0, 1500, t_idle, 0);
    promote_ready(t_idle);
    expect("23rd 1500 B packet waits (burst already in debt)", wait_h.n == 1 && due_h.n == 22);
    immediate = 0;
    for (long i = 0; i < due_h.n; i++) if (due_h.a[i].t_ns >= t_idle) immediate++;
    (void)immediate;

    /* Contrast with the old bug: if charge used max(next_free, now), packet 2 of a burst
     * would be delayed by a full 3 ms. With the fix, packet 2 departs 12 us after packet 1. */
    reset_sched();
    ingest(0, 1500, t_idle, 0);
    ingest(0, 1500, t_idle, 0);
    uint64_t bur[4]; collect_due(t_idle, bur, 4);
    expect("burst packet 2 is not paced 3 ms later", due_h.n >= 2 && (bur[1] - bur[0]) == 12000);

    /* Policer: the same 22nd packet is dropped, not queued. */
    reset_sched();
    C.tuple_mode = MODE_POLICER;
    for (int i = 0; i < 22; i++) ingest(0, 1500, t_idle, 0);
    promote_ready(t_idle);
    expect("policer drops the over-bucket packet", D[0].drop_tuple == 1 && wait_h.n == 0 && due_h.n == 21);
    C.tuple_mode = MODE_SHAPER;

    /* Direction-scoped per-tuple bucket (config key `tuple_dirs`, default 3 =
     * both). reset_sched() zeroes D, so every count below is from zero - asserting a
     * "delta" captured before a reset would compare against a wiped counter. */
    {
        /* Default: both directions are policed exactly as before. */
        reset_sched();
        C.tuple_mode = MODE_POLICER;
        C.tuple_dirs = 3;
        for (int i = 0; i < 22; i++) ingest(10, 1500, t_idle, 1);
        expect("dirs=both: downlink policer drops the over-bucket packet",
               D[1].drop_tuple == 1);
        for (int i = 0; i < 22; i++) ingest(11, 1500, t_idle, 0);
        expect("dirs=both: uplink policer drops the over-bucket packet",
               D[0].drop_tuple == 1);

        /* Downlink only: the uplink bucket is not consulted at all. */
        reset_sched();
        C.tuple_dirs = 2;
        for (int i = 0; i < 22; i++) ingest(12, 1500, t_idle, 0);
        promote_ready(t_idle);
        expect("dirs=to_near: uplink keeps every packet",
               D[0].drop_tuple == 0 && wait_h.n == 0 && due_h.n == 22);
        expect("dirs=to_near: bypassed uplink creates no per-tuple entry",
               tuple_active == 0);

        for (int i = 0; i < 22; i++) ingest(13, 1500, t_idle, 1);
        promote_ready(t_idle);
        expect("dirs=to_near: downlink still drops the over-bucket packet",
               D[1].drop_tuple == 1);

        /* Mirror: to_far alone bypasses the downlink and polices the uplink. */
        reset_sched();
        C.tuple_dirs = 1;
        for (int i = 0; i < 22; i++) ingest(14, 1500, t_idle, 1);
        promote_ready(t_idle);
        expect("dirs=to_far: downlink keeps every packet",
               D[1].drop_tuple == 0 && due_h.n == 22);
        expect("dirs=to_far: bypassed downlink creates no per-tuple entry",
               tuple_active == 0);
        for (int i = 0; i < 22; i++) ingest(15, 1500, t_idle, 0);
        promote_ready(t_idle);
        expect("dirs=to_far: uplink still drops the over-bucket packet",
               D[0].drop_tuple == 1);

        /* The bypass must not tax shared-link pacing: a bypassed packet is ready at
         * arrival, so its departure carries at most one shared-link serialization
         * (1500 B at 1 Gbit ~ 12 us), never the 3 ms per-tuple bucket interval. */
        reset_sched();
        C.tuple_dirs = 2;
        ingest(16, 1500, t_idle, 0);
        uint64_t bp[2]; int nb = collect_due(t_idle, bp, 2);
        expect("dirs=to_near: bypassed uplink leaves pacing to the shared link",
               nb == 1 && bp[0] <= t_idle + 20000ULL);

        C.tuple_mode = MODE_SHAPER;
        C.tuple_dirs = 3;
    }


    /* Opt-in plain ACK shadow: only a would-drop, complete, unfragmented IPv4 TCP ACK
     * in to_far is admitted without charging the exhausted bucket; every other packet
     * class and direction keeps the real policer decision and count. */
    {
        uint64_t ack_t = t_idle + 1000000000ULL;
        reset_sched();
        C.tuple_mode = MODE_POLICER; C.tuple_dirs = 3; C.tuple_ack_shadow = ACK_SHADOW_OFF;
        /* Fill the bucket through the same builder the ACK uses. The bucket is keyed
         * by the whole 5-tuple, and ingest()'s addresses differ from ack_case_pkt()'s,
         * so filling through ingest() left the ACK on a fresh tuple with full credit. */
        for (int i = 0; i < 21; i++) ack_case(30, 0, 5, 5, 0x18, 1460, 0, 0, -1, 6, ack_t);
        ack_case(30, 0, 5, 5, 0x18, 460, 0, 0, -1, 6, ack_t); /* 32000 B: tokens exhausted */
        int off_r = ack_case(30, 0, 5, 5, 0x10, 0, 0, 0, -1, 6, ack_t);
        expect("shadow off: exhausted-bucket plain ACK is really dropped",
               off_r < 0 && D[0].ack_shadow == 0 && D[0].drop_tuple == 1);

        reset_sched();
        C.tuple_mode = MODE_POLICER; C.tuple_dirs = 3; C.tuple_ack_shadow = ACK_SHADOW_TO_FAR;
        for (int i = 0; i < 21; i++) ack_case(31, 0, 5, 5, 0x18, 1460, 0, 0, -1, 6, ack_t);
        ack_case(31, 0, 5, 5, 0x18, 460, 0, 0, -1, 6, ack_t); /* 32000 B: tokens exhausted */
        int on_r = ack_case(31, 0, 5, 5, 0x10, 0, 0, 0, -1, 6, ack_t);
        expect("shadow to_far: would-drop plain ACK admitted, not charged, counted",
               on_r == 1 && D[0].ack_shadow == 1 && D[0].drop_tuple == 0);
        int data_r = ack_case(31, 0, 5, 5, 0x18, 4, 0, 0, -1, 6, ack_t);
        expect("shadow does not pay the next data packet's debt",
               data_r < 0 && D[0].drop_tuple == 1 && D[0].ack_shadow == 1);
        /* Same 5-tuple as the exhausted bucket: the key is addresses, ports and protocol. */
        int options_r = ack_case(31, 0, 6, 6, 0x10, 0, 0, 0, -1, 6, ack_t);
        expect("plain ACK with IP and TCP options is still shadowed",
               options_r == 1 && D[0].ack_shadow == 2);
        int syn_r = ack_case(31, 0, 5, 5, 0x12, 0, 0, 0, -1, 6, ack_t);
        int fin_r = ack_case(31, 0, 5, 5, 0x11, 0, 0, 0, -1, 6, ack_t);
        int rst_r = ack_case(31, 0, 5, 5, 0x14, 0, 0, 0, -1, 6, ack_t);
        int payload_r = ack_case(31, 0, 5, 5, 0x10, 4, 0, 0, -1, 6, ack_t);
        int frag_r = ack_case(31, 0, 5, 5, 0x10, 0, 8, 0, -1, 6, ack_t);
        int mf_r = ack_case(31, 0, 5, 5, 0x10, 0, 0, 1, -1, 6, ack_t);
        int badlen_r = ack_case(31, 0, 5, 5, 0x10, 0, 0, 0, 41, 6, ack_t);
        int udp_r = ack_case(31, 0, 5, 5, 0x10, 0, 0, 0, -1, 17, ack_t);
        /* A non-first fragment has no readable ports, so the existing parser lets it
         * bypass the bucket without a charge (result 0). A first fragment still has its
         * ports and is policed. UDP is a different key, charged on fresh credit. The
         * rest are policed and dropped. None of these outcomes is a shadow admission. */
        expect("non-pure and malformed packets never shadow",
               syn_r < 0 && fin_r < 0 && rst_r < 0 && payload_r < 0 && badlen_r < 0 &&
               mf_r < 0 && frag_r == 0 && udp_r == 0 && D[0].ack_shadow == 2);
        reset_sched();
        C.tuple_dirs = 3;
        for (int i = 0; i < 21; i++) ack_case(41, 1, 5, 5, 0x18, 1460, 0, 0, -1, 6, ack_t);
        ack_case(41, 1, 5, 5, 0x18, 460, 0, 0, -1, 6, ack_t);
        int down_r = ack_case(41, 1, 5, 5, 0x10, 0, 0, 0, -1, 6, ack_t);
        expect("downlink never shadows", down_r < 0 && D[1].ack_shadow == 0);
        reset_sched();
        C.tuple_dirs = 2;
        for (int i = 0; i < 21; i++) ack_case(42, 0, 5, 5, 0x18, 1460, 0, 0, -1, 6, ack_t);
        ack_case(42, 0, 5, 5, 0x18, 460, 0, 0, -1, 6, ack_t);
        int bypass_r = ack_case(42, 0, 5, 5, 0x10, 0, 0, 0, -1, 6, ack_t);
        expect("bypassed uplink does not create shadow admissions",
               bypass_r == 0 && D[0].ack_shadow == 0 && D[0].drop_tuple == 0);
        C.tuple_ack_shadow = ACK_SHADOW_OFF;
        C.tuple_mode = MODE_SHAPER;
        C.tuple_dirs = 3;
    }

    /* Asymmetric shared-link rates: to_far 20 Mbit, to_near 200 Mbit.
     * One 1500 B packet each way at t=0; no per-tuple shaper. The unused
     * rate_mbit=1000 must not be applied (that would be 12 us both ways). */
    reset_sched();
    C.tuple_mbit = 0;
    C.rate_mbit = 1000;
    C.rate_to_far_mbit = 20;
    C.rate_to_near_mbit = 200;
    ingest(0, 1500, 0, 0);
    ingest(1, 1500, 0, 1);
    uint64_t asym[8]; int na = collect_due(0, asym, 8);
    expect("asym: both directions due", na == 2);
    uint64_t tmin = asym[0] < asym[1] ? asym[0] : asym[1];
    uint64_t tmax = asym[0] > asym[1] ? asym[0] : asym[1];
    expect("asym: near serialises in 60 us", tmin == 60000ULL);
    expect("asym: far serialises in 600 us", tmax == 600000ULL);
    C.tuple_mbit = 4;
    C.rate_to_far_mbit = 0;
    C.rate_to_near_mbit = 0;

    /* Freeze log: on-time writes log nothing; packets due at 1.000 s and 1.002 s written at
     * 1.110 s form one 110 ms event; a later late packet is a second event. */
    freeze_log = tmpfile();
    const uint64_t ms = 1000000ULL;
    freeze_note(1000 * ms, 1001 * ms);
    freeze_note(1000 * ms, 1110 * ms);
    freeze_note(1002 * ms, 1110 * ms);
    freeze_note(1111 * ms, 1111 * ms);
    freeze_note(2000 * ms, 2060 * ms);
    freeze_flush();
    rewind(freeze_log);
    char line[512]; int events = 0; double first_ms = 0; unsigned long long first_packets = 0;
    while (fgets(line, sizeof line, freeze_log)) {
        if (!events) {
            char *m = strstr(line, "\"ms\": "), *n = strstr(line, "\"packets\": ");
            if (m) first_ms = atof(m + 6);
            if (n) first_packets = strtoull(n + 11, NULL, 10);
        }
        events++;
    }
    fclose(freeze_log); freeze_log = NULL;
    expect("freeze: two events", events == 2);
    expect("freeze: first spans due to last late write", first_ms > 109.9 && first_ms < 110.1);
    expect("freeze: first merges both late packets", first_packets == 2);

    if (failures) { fprintf(stderr, "%d wanem schedule test(s) failed\n", failures); return 1; }
    fprintf(stderr, "all wanem schedule tests passed\n");
    return 0;
}

#else

int main(int argc, char **argv) {
    if (argc < 4) { fprintf(stderr, "usage: wanem <tun> <config> <stats>\n"); return 2; }
    int fd = open("/dev/net/tun", O_RDWR | O_NONBLOCK); if (fd < 0) { perror("tun"); return 1; }
    struct ifreq ifr; memset(&ifr, 0, sizeof ifr); ifr.ifr_flags = IFF_TUN | IFF_NO_PI; strncpy(ifr.ifr_name, argv[1], IFNAMSIZ - 1);
    if (ioctl(fd, TUNSETIFF, &ifr) < 0) { perror("TUNSETIFF"); return 1; }
    signal(SIGHUP, on_hup);
    signal(SIGPIPE, SIG_IGN);
    signal(SIGTERM, on_term);
    signal(SIGINT, on_term);
    char freeze_path[4096];
    snprintf(freeze_path, sizeof freeze_path, "%s.freeze", argv[3]);
    freeze_log = fopen(freeze_path, "a");
    if (freeze_log) {
        struct timespec rt; clock_gettime(CLOCK_REALTIME, &rt);
        fprintf(freeze_log, "{\"kind\": \"freeze_probe_start\", \"unix\": %.4f, \"min_ms\": %d, \"source\": \"wanem\"}\n",
                rt.tv_sec + rt.tv_nsec / 1e9, WANEM_FREEZE_MS);
        fflush(freeze_log);
    }
    // Read the configuration before announcing readiness. `reload` starts at 1, so the
    // load used to happen only inside the loop - after this line - and a rejected value
    // could then surface *after* the first stats line had already told the testbed the
    // emulator was ready. Loading here makes the startup signal mean what it says and
    // keeps a bad value's exit status and stderr ahead of it. SIGHUP still reloads.
    load(argv[2]);
    reload = 0;
    // One complete stats line right here is the startup signal: the configuration
    // loaded and the TUN is up, and forwarding has not started yet.
    write_stats(argv[3]);
    unsigned char tmp[65536]; uint64_t next_stats = now_ns() + 1000000000ULL;
    for (;;) {
        if (ending) {
            uint64_t t = now_ns(); promote_ready(t); emit_due(fd, t); write_stats(argv[3]);
            freeze_flush();
            if (freeze_log) {
                struct timespec rt; clock_gettime(CLOCK_REALTIME, &rt);
                fprintf(freeze_log, "{\"kind\": \"freeze_probe_end\", \"unix\": %.4f}\n", rt.tv_sec + rt.tv_nsec / 1e9);
                fclose(freeze_log);
            }
            return 0;
        }
        if (reload) { reload = 0; load(argv[2]); }
        uint64_t t = now_ns();
        promote_ready(t);
        emit_due(fd, t);
        int to = 1000;
        if (wait_h.n) {
            uint64_t dt = wait_h.a[0].t_ns - t;
            int ms = (int)(dt / 1000000ULL);
            if (ms < to) to = ms;
        }
        if (due_h.n) {
            uint64_t dt = due_h.a[0].t_ns - t;
            int ms = (int)(dt / 1000000ULL);
            if (ms < to) to = ms;
        }
        if (to < 0) to = 0;
        if (t >= next_stats) { write_stats(argv[3]); next_stats = t + 1000000000ULL; }
        short ev = POLLIN;
        if (wqn) ev = (short)(ev | POLLOUT);
        struct pollfd pf = { fd, ev, 0 };
        int r = poll(&pf, 1, to > 1000 ? 1000 : to);
        if (r < 0 && errno == EINTR) continue;
        if (r <= 0) continue;
        if (pf.revents & POLLOUT) flush_pending(fd);
        if (!(pf.revents & POLLIN)) continue;
        for (int burst = 0; burst < 256; burst++) {
            ssize_t n = read(fd, tmp, sizeof tmp); if (n <= 0) break;
            if (n < 20 || (tmp[0] >> 4) != 4) continue;                       /* IPv4 only */
            int di = (tmp[16] == 10 && tmp[17] == 200 && tmp[18] == 1) ? 1 : 0; /* dst 10.200.1.x -> to near */
            dir_t *d = &D[di]; uint64_t tn = now_ns(); d->in++;
            int synack = 0;
            if (di == 1 && C.drop_synack > 0 && tmp[9] == 6) {
                int ihl = (tmp[0] & 15) * 4;
                if (n > ihl + 13 && (tmp[ihl + 13] & 0x12) == 0x12) synack = 1;
            }
            if (C.loss_point == LOSS_BEFORE && lost(d, tn)) continue;
            if (synack && C.loss_point == LOSS_BEFORE) { C.drop_synack--; d->drop_loss++; continue; }
            uint64_t ready = tn;
            if (admit_packet(d, tmp, (int)n, tn, di, &ready) < 0) continue;
            if (queued_total() >= C.limit) { d->drop_limit++; continue; }
            unsigned char flags = 0;
            if (synack && C.loss_point == LOSS_AFTER) { C.drop_synack--; flags = 1; }
            pkt_t p;
            p.t_ns = ready;
            p.len = (uint32_t)n;
            p.seq = (uint32_t)((seqc++ & 0x7FFFFFFF) | ((uint32_t)di << 31));
            p.flags = flags;
            p.buf = malloc((size_t)n);
            if (!p.buf) { d->drop_limit++; continue; }
            memcpy(p.buf, tmp, (size_t)n);
            hpush(&wait_h, p);
        }
        /* Promote anything that became ready during this burst so later arrivals in the
         * same poll cycle do not have to wait a full timeout. */
        promote_ready(now_ns());
    }
}

#endif
