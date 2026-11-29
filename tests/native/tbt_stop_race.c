#define _DEFAULT_SOURCE
#define _POSIX_C_SOURCE 200809L
/* Deterministic NativeAOT C ABI stop/start contract.
 *
 * A protect(fd) callback is the barrier: it runs synchronously inside
 * tbt_start before the worker thread is registered. The main thread can
 * therefore call tbt_stop while a start is between its Running reservation
 * and its worker registration, without sleeping to guess a timing window.
 *
 * Current (unfixed) behaviour fails these assertions:
 *   - the racing tbt_start still returns TBT_OK after tbt_stop;
 *   - a following smoke tbt_start returns TBT_ERR_BUSY forever because the
 *     stale _thread remains registered.
 */
#include "tbt.h"

#include <fcntl.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

typedef struct barrier_state {
    pthread_mutex_t mu;
    pthread_cond_t cv;
    int entered;
    int released;
} barrier_t;

typedef struct start_args {
    int fd;
    const tbt_config *cfg;
    int rc;
} start_args_t;

static int set_nonblock(int fd)
{
    int fl = fcntl(fd, F_GETFL, 0);
    if (fl < 0)
        return -1;
    return fcntl(fd, F_SETFL, fl | O_NONBLOCK);
}

static int barrier_init(barrier_t *b)
{
    memset(b, 0, sizeof *b);
    if (pthread_mutex_init(&b->mu, NULL) != 0)
        return -1;
    if (pthread_cond_init(&b->cv, NULL) != 0) {
        (void)pthread_mutex_destroy(&b->mu);
        return -1;
    }
    return 0;
}

static void barrier_destroy(barrier_t *b)
{
    (void)pthread_cond_destroy(&b->cv);
    (void)pthread_mutex_destroy(&b->mu);
}

static int barrier_arm(barrier_t *b)
{
    if (pthread_mutex_lock(&b->mu) != 0)
        return -1;
    b->entered = 0;
    b->released = 0;
    if (pthread_mutex_unlock(&b->mu) != 0)
        return -1;
    return 0;
}

static int barrier_wait_entered(barrier_t *b)
{
    int rc;
    if (pthread_mutex_lock(&b->mu) != 0)
        return -1;
    while (!b->entered) {
        rc = pthread_cond_wait(&b->cv, &b->mu);
        if (rc != 0) {
            (void)pthread_mutex_unlock(&b->mu);
            return -1;
        }
    }
    rc = pthread_mutex_unlock(&b->mu);
    return rc == 0 ? 0 : -1;
}

static int barrier_release(barrier_t *b)
{
    int rc;
    if (pthread_mutex_lock(&b->mu) != 0)
        return -1;
    b->released = 1;
    rc = pthread_cond_broadcast(&b->cv);
    if (pthread_mutex_unlock(&b->mu) != 0)
        return -1;
    return rc == 0 ? 0 : -1;
}

/* Return 1 to allow the path; 0 aborts. The callback blocks until the main
 * thread has called tbt_stop and released the barrier. */
static int32_t barrier_protect(int32_t fd, void *ctx)
{
    barrier_t *b = (barrier_t *)ctx;
    (void)fd;
    if (pthread_mutex_lock(&b->mu) != 0)
        return 0;
    b->entered = 1;
    (void)pthread_cond_signal(&b->cv);
    while (!b->released) {
        if (pthread_cond_wait(&b->cv, &b->mu) != 0) {
            (void)pthread_mutex_unlock(&b->mu);
            return 0;
        }
    }
    (void)pthread_mutex_unlock(&b->mu);
    return 1;
}

static int32_t allow_protect(int32_t fd, void *ctx)
{
    (void)fd;
    (void)ctx;
    return 1;
}

static void *start_thread(void *arg)
{
    start_args_t *a = (start_args_t *)arg;
    a->rc = (int)tbt_start(a->fd, a->cfg);
    return NULL;
}

static int stats_contains(const char *needle)
{
    char buf[4096];
    int32_t n = tbt_stats(buf, (int32_t)sizeof buf);
    if (n < 0) {
        fprintf(stderr, "tbt_stats failed: %d\n", (int)n);
        return 0;
    }
    return strstr(buf, needle) != NULL;
}

static int wait_stats_contains(const char *needle, int timeout_ms)
{
    const int step_ms = 10;
    struct timespec slice = { 0, 10 * 1000 * 1000L };
    int elapsed = 0;

    while (!stats_contains(needle)) {
        if (elapsed >= timeout_ms)
            return 0;
        (void)nanosleep(&slice, NULL);
        elapsed += step_ms;
    }
    return 1;
}

static int run_case(barrier_t *b, int tun_fd, tbt_config *cfg,
                    int via_set_protect, const char *label)
{
    pthread_t tid;
    start_args_t args;
    int rc;
    int result = 0;

    if (barrier_arm(b) != 0) {
        fprintf(stderr, "%s: barrier_arm failed\n", label);
        return 1;
    }
    if (via_set_protect) {
        if (tbt_set_protect(barrier_protect, b) != TBT_OK) {
            fprintf(stderr, "%s: tbt_set_protect failed\n", label);
            return 1;
        }
        cfg->protect = NULL;
        cfg->protect_ctx = NULL;
    } else {
        cfg->protect = barrier_protect;
        cfg->protect_ctx = b;
    }

    args.fd = tun_fd;
    args.cfg = cfg;
    args.rc = TBT_ERR_NOT_STARTED;
    rc = pthread_create(&tid, NULL, start_thread, &args);
    if (rc != 0) {
        fprintf(stderr, "%s: pthread_create: %s\n", label, strerror(rc));
        return 1;
    }

    if (barrier_wait_entered(b) != 0) {
        fprintf(stderr, "%s: protect barrier did not announce entry\n", label);
        (void)barrier_release(b);
        (void)pthread_join(tid, NULL);
        return 1;
    }

    /* The start thread is between its Running reservation and worker
     * registration; stop must cancel that start, not let it win later. */
    tbt_stop();
    if (!stats_contains("state=stopped")) {
        fprintf(stderr, "%s: stats not state=stopped after tbt_stop\n", label);
        result = 1;
    }

    if (barrier_release(b) != 0) {
        fprintf(stderr, "%s: barrier_release failed\n", label);
        (void)pthread_join(tid, NULL);
        return 1;
    }
    if (pthread_join(tid, NULL) != 0) {
        fprintf(stderr, "%s: pthread_join failed\n", label);
        return 1;
    }

    if (args.rc == TBT_OK) {
        fprintf(stderr, "%s: tbt_start returned 0 after tbt_stop; "
                        "expected cancellation\n", label);
        result = 1;
    } else {
        printf("%s: concurrent tbt_start rejected with %d\n", label, args.rc);
    }

    /* A completed stop must not leave a stale _thread that makes the next
     * start permanently BUSY. Restore an immediate allow callback and retry. */
    cfg->protect = allow_protect;
    cfg->protect_ctx = NULL;
    if (tbt_set_protect(allow_protect, NULL) != TBT_OK) {
        fprintf(stderr, "%s: tbt_set_protect(allow) failed\n", label);
        tbt_stop();
        return 1;
    }

    /* Deliberately do not call tbt_stop() here: a completed stop must already
     * have cleared the stale _thread. Calling stop before this retry would
     * hide the permanent-BUSY regression this contract exists to catch. */
    rc = (int)tbt_start(tun_fd, cfg);
    if (rc != TBT_OK) {
        fprintf(stderr, "%s: restart returned %d, expected 0 "
                        "(permanent BUSY?)\n", label, rc);
        tbt_stop();
        return 1;
    }
    if (!wait_stats_contains("state=running", 2000)) {
        fprintf(stderr, "%s: restart did not reach state=running\n", label);
        tbt_stop();
        return 1;
    }
    printf("%s: restart reached state=running\n", label);

    tbt_stop();
    if (!stats_contains("state=stopped")) {
        fprintf(stderr, "%s: stats not state=stopped after final stop\n", label);
        return 1;
    }
    return result;
}

int main(void)
{
    int fds[2];
    tbt_config cfg;
    barrier_t barrier;
    int case1;
    int case2;

    if (socketpair(AF_UNIX, SOCK_DGRAM, 0, fds) != 0) {
        perror("socketpair");
        return 1;
    }
    if (set_nonblock(fds[0]) < 0 || set_nonblock(fds[1]) < 0) {
        perror("fcntl");
        (void)close(fds[0]);
        (void)close(fds[1]);
        return 1;
    }
    if (barrier_init(&barrier) != 0) {
        fprintf(stderr, "barrier_init failed\n");
        (void)close(fds[0]);
        (void)close(fds[1]);
        return 1;
    }

    memset(&cfg, 0, sizeof cfg);
    cfg.version = TBT_CONFIG_VERSION;
    cfg.flags = TBT_FLAG_SMOKE;

    case1 = run_case(&barrier, fds[0], &cfg, 0, "cfg.protect");
    case2 = run_case(&barrier, fds[0], &cfg, 1, "tbt_set_protect");

    tbt_stop();
    barrier_destroy(&barrier);
    (void)close(fds[0]);
    (void)close(fds[1]);

    if (case1 == 0 && case2 == 0) {
        puts("tbt_stop_race: ok");
        return 0;
    }
    fprintf(stderr, "tbt_stop_race: failed (cfg.protect=%d, tbt_set_protect=%d)\n",
            case1, case2);
    return 1;
}
