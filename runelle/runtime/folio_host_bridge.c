#if defined(_WIN32)
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <direct.h>
#include <io.h>
#include <limits.h>
#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#else
#if defined(__APPLE__)
#define _DARWIN_C_SOURCE
#else
#define _POSIX_C_SOURCE 200809L
#endif
#include <errno.h>
#include <fcntl.h>
#include <limits.h>
#include <math.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <time.h>
#include <unistd.h>
#if defined(__linux__)
#include <sys/prctl.h>
#endif
#endif

/* ============================================================================
 * Folio Portable C11 Host Bridge & Fast RFC 2083 PNG Encoder for Runelle 1.1.0
 *
 * Interoperates strictly via the public Runelle Stage-4 managed-heap ABI:
 *   r4_alloc, r4_realloc, r4_free, r4_len, r4_get8, r4_set8, r4_get32, r4_set32.
 *
 * Supports Linux x64/ARM64, macOS ARM64/x64, and Windows x64 MSVC (/std:c11).
 * Every exported folio_* symbol takes <= 8 int32_t params and returns int32_t.
 * ============================================================================
 */

extern int32_t r4_alloc(int32_t bytes);
extern int32_t r4_realloc(int32_t h, int32_t new_bytes);
extern int32_t r4_free(int32_t h);
extern int32_t r4_len(int32_t h);
extern int32_t r4_get8(int32_t h, int32_t idx);
extern int32_t r4_set8(int32_t h, int32_t idx, int32_t v);
extern int32_t r4_get32(int32_t h, int32_t idx);
extern int32_t r4_set32(int32_t h, int32_t idx, int32_t v);

/* --- Managed Handle Helpers --- */

static char *fh_dup_cstr(int32_t h, size_t *out_len) {
    if (h <= 0) return NULL;
    int32_t n = r4_len(h);
    if (n < 0) return NULL;
    size_t un = (size_t)n;
    char *buf = (char *)malloc(un + 1U);
    if (!buf) return NULL;
    for (size_t i = 0; i < un; i++) {
        uint8_t b = (uint8_t)(r4_get8(h, (int32_t)i) & 0xFF);
        if (b == 0) {
            free(buf);
            return NULL;
        }
        buf[i] = (char)b;
    }
    buf[un] = '\0';
    if (out_len) *out_len = un;
    return buf;
}

static uint8_t *fh_dup_bytes(int32_t h, size_t *out_len) {
    if (h <= 0) {
        if (out_len) *out_len = 0;
        return NULL;
    }
    int32_t n = r4_len(h);
    if (n <= 0) {
        if (out_len) *out_len = 0;
        return NULL;
    }
    size_t un = (size_t)n;
    uint8_t *buf = (uint8_t *)malloc(un);
    if (!buf) return NULL;
    size_t words = un / 4U;
    for (size_t i = 0; i < words; i++) {
        uint32_t w = (uint32_t)r4_get32(h, (int32_t)i);
        memcpy(buf + i * 4U, &w, 4U);
    }
    for (size_t i = words * 4U; i < un; i++) {
        buf[i] = (uint8_t)(r4_get8(h, (int32_t)i) & 0xFF);
    }
    if (out_len) *out_len = un;
    return buf;
}

static int32_t fh_make_handle(const uint8_t *data, size_t len) {
    if (len > (size_t)INT32_MAX) return -1;
    int32_t h = r4_alloc((int32_t)len);
    size_t words = len / 4U;
    for (size_t i = 0; i < words; i++) {
        uint32_t w;
        memcpy(&w, data + i * 4U, 4U);
        (void)r4_set32(h, (int32_t)i, (int32_t)w);
    }
    for (size_t i = words * 4U; i < len; i++) {
        (void)r4_set8(h, (int32_t)i, (int32_t)data[i]);
    }
    return h;
}

static int32_t fh_make_cstr_handle(const char *s) {
    if (!s) return 0;
    return fh_make_handle((const uint8_t *)s, strlen(s));
}

/* --- Monotonic Clock --- */

static uint64_t g_fh_clock_base_ms = 0;
static int g_fh_clock_init = 0;

static uint64_t fh_now_ms_raw(void) {
#if defined(_WIN32)
    return (uint64_t)GetTickCount64();
#else
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0) return 0;
    return (uint64_t)ts.tv_sec * 1000ULL + (uint64_t)(ts.tv_nsec / 1000000L);
#endif
}

int32_t folio_clock_ms(void) {
    uint64_t now = fh_now_ms_raw();
    if (!g_fh_clock_init) {
        g_fh_clock_base_ms = now;
        g_fh_clock_init = 1;
    }
    return (int32_t)((now - g_fh_clock_base_ms) & 0x7FFFFFFFULL);
}

/* --- Process Liveness & Sandbox Hardening --- */

int32_t folio_pid_alive(int32_t pid) {
    if (pid <= 0) return 0;
#if defined(_WIN32)
    HANDLE hp = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, (DWORD)pid);
    if (!hp) return 0;
    DWORD code = 0;
    int alive = (GetExitCodeProcess(hp, &code) && code == STILL_ACTIVE) ? 1 : 0;
    CloseHandle(hp);
    return alive;
#else
    if (kill((pid_t)pid, 0) != 0) {
        return (errno == EPERM) ? 1 : 0;
    }
#if defined(__linux__)
    char path[64];
    snprintf(path, sizeof(path), "/proc/%d/stat", (int)pid);
    FILE *fp = fopen(path, "r");
    if (fp) {
        char buf[512];
        size_t n = fread(buf, 1, sizeof(buf) - 1U, fp);
        fclose(fp);
        buf[n] = '\0';
        char *rp = strrchr(buf, ')');
        if (rp && rp[1] == ' ' && (rp[2] == 'Z' || rp[2] == 'X')) {
            return 0;
        }
    }
#endif
    return 1;
#endif
}

int32_t folio_sandbox_harden(void) {
#if defined(_WIN32)
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
#else
    signal(SIGPIPE, SIG_IGN);
#if defined(__linux__)
    (void)prctl(PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0);
#endif
#endif
    return 1;
}

/* --- Environment --- */

int32_t folio_env_get(int32_t name_h) {
    char *name = fh_dup_cstr(name_h, NULL);
    if (!name) return 0;
    const char *val = getenv(name);
    free(name);
    if (!val || val[0] == '\0') return 0;
    return fh_make_cstr_handle(val);
}

/* --- Non-blocking Stdin / Blocking Full Stdout & Stderr --- */

#if !defined(_WIN32)
static int g_fh_stdin_nb_set = 0;
#endif

int32_t folio_stdin_poll(int32_t timeout_ms) {
    if (timeout_ms < 0) timeout_ms = 0;
#if defined(_WIN32)
    HANDLE hin = GetStdHandle(STD_INPUT_HANDLE);
    if (!hin || hin == INVALID_HANDLE_VALUE) return -1;
    DWORD avail = 0;
    if (PeekNamedPipe(hin, NULL, 0, NULL, &avail, NULL)) {
        if (avail > 0) return 1;
        if (timeout_ms > 0) Sleep((DWORD)(timeout_ms > 50 ? 50 : timeout_ms));
        if (PeekNamedPipe(hin, NULL, 0, NULL, &avail, NULL)) {
            return avail > 0 ? 1 : 0;
        }
        return -1;
    }
    DWORD wr = WaitForSingleObject(hin, (DWORD)timeout_ms);
    if (wr == WAIT_OBJECT_0) return 1;
    if (wr == WAIT_TIMEOUT) return 0;
    return -1;
#else
    struct pollfd pfd;
    pfd.fd = STDIN_FILENO;
    pfd.events = POLLIN;
    pfd.revents = 0;
    int rc = poll(&pfd, 1, timeout_ms);
    if (rc < 0) {
        if (errno == EINTR) return 0;
        return -1;
    }
    if (rc == 0) return 0;
    if (pfd.revents & (POLLIN | POLLPRI)) return 1;
    if (pfd.revents & (POLLHUP | POLLERR | POLLNVAL)) return -1;
    return 0;
#endif
}

int32_t folio_stdin_read_nb(int32_t max_bytes) {
    if (max_bytes <= 0) return 0;
    if (max_bytes > 1048576) max_bytes = 1048576;
#if defined(_WIN32)
    HANDLE hin = GetStdHandle(STD_INPUT_HANDLE);
    if (!hin || hin == INVALID_HANDLE_VALUE) return -1;
    DWORD avail = 0;
    if (!PeekNamedPipe(hin, NULL, 0, NULL, &avail, NULL)) {
        DWORD err = GetLastError();
        if (err == ERROR_BROKEN_PIPE || err == ERROR_HANDLE_EOF) return -1;
        return 0;
    }
    if (avail == 0) return 0;
    DWORD want = (avail < (DWORD)max_bytes) ? avail : (DWORD)max_bytes;
    uint8_t *buf = (uint8_t *)malloc(want);
    if (!buf) return -1;
    DWORD got = 0;
    BOOL ok = ReadFile(hin, buf, want, &got, NULL);
    if (!ok || got == 0) {
        free(buf);
        return -1;
    }
    int32_t h = fh_make_handle(buf, (size_t)got);
    free(buf);
    return h;
#else
    if (!g_fh_stdin_nb_set) {
        int fl = fcntl(STDIN_FILENO, F_GETFL, 0);
        if (fl >= 0) (void)fcntl(STDIN_FILENO, F_SETFL, fl | O_NONBLOCK);
        g_fh_stdin_nb_set = 1;
    }
    uint8_t *buf = (uint8_t *)malloc((size_t)max_bytes);
    if (!buf) return -1;
    ssize_t n;
    do {
        n = read(STDIN_FILENO, buf, (size_t)max_bytes);
    } while (n < 0 && errno == EINTR);
    if (n > 0) {
        int32_t h = fh_make_handle(buf, (size_t)n);
        free(buf);
        return h;
    }
    free(buf);
    if (n == 0) return -1;
    if (errno == EAGAIN || errno == EWOULDBLOCK) return 0;
    return -1;
#endif
}

static int32_t fh_write_all_fd(int fd, int32_t data_h) {
    size_t len = 0;
    uint8_t *buf = fh_dup_bytes(data_h, &len);
    if (len == 0) {
        free(buf);
        return 0;
    }
    if (!buf) return -1;
    size_t off = 0;
#if defined(_WIN32)
    while (off < len) {
        size_t rem = len - off;
        unsigned int chunk = rem > 65536U ? 65536U : (unsigned int)rem;
        int w = _write(fd, buf + off, chunk);
        if (w <= 0) {
            free(buf);
            return -1;
        }
        off += (size_t)w;
    }
#else
    while (off < len) {
        ssize_t w = write(fd, buf + off, len - off);
        if (w < 0) {
            if (errno == EINTR) continue;
            if (errno == EAGAIN || errno == EWOULDBLOCK) {
                struct pollfd pfd;
                pfd.fd = fd;
                pfd.events = POLLOUT;
                pfd.revents = 0;
                (void)poll(&pfd, 1, 50);
                continue;
            }
            free(buf);
            return -1;
        }
        if (w == 0) {
            free(buf);
            return -1;
        }
        off += (size_t)w;
    }
#endif
    free(buf);
    return (int32_t)len;
}

int32_t folio_stdout_write(int32_t data_h) {
#if defined(_WIN32)
    return fh_write_all_fd(_fileno(stdout), data_h);
#else
    return fh_write_all_fd(STDOUT_FILENO, data_h);
#endif
}

int32_t folio_stderr_write(int32_t data_h) {
#if defined(_WIN32)
    return fh_write_all_fd(_fileno(stderr), data_h);
#else
    return fh_write_all_fd(STDERR_FILENO, data_h);
#endif
}

/* --- Filesystem & Atomic Persistence --- */

static int fh_mkdir_single(const char *p) {
#if defined(_WIN32)
    if (_mkdir(p) == 0 || errno == EEXIST) return 0;
    return -1;
#else
    if (mkdir(p, 0700) == 0 || errno == EEXIST) return 0;
    return -1;
#endif
}

int32_t folio_mkdir_p(int32_t path_h) {
    char *path = fh_dup_cstr(path_h, NULL);
    if (!path || path[0] == '\0') {
        free(path);
        return -1;
    }
    size_t len = strlen(path);
    for (size_t i = 1; i < len; i++) {
        if (path[i] == '/' || path[i] == '\\') {
            char saved = path[i];
            if (i == 2 && path[1] == ':') continue;
            path[i] = '\0';
            (void)fh_mkdir_single(path);
            path[i] = saved;
        }
    }
    int rc = fh_mkdir_single(path);
    free(path);
    return rc == 0 ? 0 : -1;
}

int32_t folio_temp_dir(void) {
#if defined(_WIN32)
    char buf[MAX_PATH];
    DWORD n = GetTempPathA((DWORD)sizeof(buf), buf);
    if (n == 0 || n >= sizeof(buf)) return fh_make_cstr_handle(".");
    while (n > 1 && (buf[n - 1] == '\\' || buf[n - 1] == '/')) buf[--n] = '\0';
    return fh_make_cstr_handle(buf);
#else
    const char *t = getenv("TMPDIR");
    if (!t || t[0] == '\0') t = "/tmp";
    return fh_make_cstr_handle(t);
#endif
}

int32_t folio_file_read_max(int32_t path_h, int32_t max_bytes) {
    if (max_bytes < 0) return -1;
    char *path = fh_dup_cstr(path_h, NULL);
    if (!path) return -1;
    FILE *fp = fopen(path, "rb");
    free(path);
    if (!fp) return -1;
    if (fseek(fp, 0, SEEK_END) != 0) {
        fclose(fp);
        return -1;
    }
    long sz = ftell(fp);
    if (sz < 0 || (long)max_bytes < sz) {
        fclose(fp);
        return -1;
    }
    if (fseek(fp, 0, SEEK_SET) != 0) {
        fclose(fp);
        return -1;
    }
    size_t usz = (size_t)sz;
    uint8_t *buf = usz > 0 ? (uint8_t *)malloc(usz) : NULL;
    if (usz > 0 && !buf) {
        fclose(fp);
        return -1;
    }
    size_t got = usz > 0 ? fread(buf, 1U, usz, fp) : 0U;
    fclose(fp);
    if (got != usz) {
        free(buf);
        return -1;
    }
    int32_t h = usz > 0 ? fh_make_handle(buf, usz) : r4_alloc(0);
    free(buf);
    return h;
}

int32_t folio_file_write(int32_t path_h, int32_t data_h) {
    char *path = fh_dup_cstr(path_h, NULL);
    if (!path) return -1;
    size_t len = 0;
    uint8_t *buf = fh_dup_bytes(data_h, &len);
    FILE *fp = fopen(path, "wb");
    free(path);
    if (!fp) {
        free(buf);
        return -1;
    }
    size_t wrote = len > 0 ? fwrite(buf, 1U, len, fp) : 0U;
    int rc = fclose(fp);
    free(buf);
    if (wrote != len || rc != 0) return -1;
    return 0;
}

int32_t folio_rename_atomic(int32_t tmp_h, int32_t dst_h) {
    char *tmp_p = fh_dup_cstr(tmp_h, NULL);
    char *dst_p = fh_dup_cstr(dst_h, NULL);
    if (!tmp_p || !dst_p) {
        free(tmp_p);
        free(dst_p);
        return -1;
    }
#if defined(_WIN32)
    int ok = MoveFileExA(tmp_p, dst_p, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) ? 0 : -1;
#else
    int ok = rename(tmp_p, dst_p) == 0 ? 0 : -1;
#endif
    free(tmp_p);
    free(dst_p);
    return ok;
}

/* --- Random 12-hex ID (for unique data-folio-ref prefix) --- */

static uint64_t g_fh_rng_state = 0;

int32_t folio_rand_hex12(void) {
    uint8_t raw[6];
    int got = 0;
#if !defined(_WIN32)
    int fd = open("/dev/urandom", O_RDONLY);
    if (fd >= 0) {
        ssize_t n = read(fd, raw, sizeof(raw));
        close(fd);
        if (n == (ssize_t)sizeof(raw)) got = 1;
    }
#endif
    if (!got) {
        uint64_t s = g_fh_clock_base_ms ^ fh_now_ms_raw() ^ g_fh_rng_state;
#if defined(_WIN32)
        s ^= ((uint64_t)GetCurrentProcessId() << 17);
#else
        s ^= ((uint64_t)getpid() << 17);
#endif
        for (int i = 0; i < 6; i++) {
            s ^= s << 13;
            s ^= s >> 7;
            s ^= s << 17;
            raw[i] = (uint8_t)(s & 0xFFU);
        }
        g_fh_rng_state = s;
    }
    static const char hex[] = "0123456789abcdef";
    char out[13];
    for (int i = 0; i < 6; i++) {
        out[i * 2] = hex[(raw[i] >> 4) & 0xFU];
        out[i * 2 + 1] = hex[raw[i] & 0xFU];
    }
    out[12] = '\0';
    return fh_make_handle((const uint8_t *)out, 12U);
}

/* ============================================================================
 * Fast C11 Framebuffer Pool & Pixel Helpers
 *
 * Byte layout matches Runelle stdlib/stage4/canvas2d.runelle (little-endian
 * [R, G, B, A] bytes per pixel). Main page rendering binds a C11 uint32_t*
 * buffer to px_h via folio_px_begin() so fill/roundrect/text/svg/blit/probe/png
 * run at native memory bandwidth with zero per-pixel r4_* call overhead.
 * Unbound px_h handles (e.g. JS <canvas>) fall back cleanly to r4_get32/r4_set32.
 * ============================================================================
 */

#define FH_MAX_FBS 4

typedef struct {
    int32_t px_h;
    int32_t w;
    int32_t h;
    uint32_t *pix;
    size_t cap_pix;
} FhCanvas;

static FhCanvas g_fbs[FH_MAX_FBS];
static int32_t g_clip_on = 0;
static int32_t g_clip_x0 = 0, g_clip_y0 = 0, g_clip_x1 = 0, g_clip_y1 = 0;
static uint32_t g_alpha = 255U;
static int32_t g_sh_ox = 0, g_sh_oy = 0, g_sh_blur = 0, g_sh_spread = 0;
static int32_t g_grad_angle = 180, g_grad_rad = 0;

static FhCanvas *fh_fb_find(int32_t px_h, int32_t w, int32_t h) {
    if (px_h <= 0) return NULL;
    for (int i = 0; i < FH_MAX_FBS; i++) {
        if (g_fbs[i].px_h == px_h && g_fbs[i].pix && g_fbs[i].w == w && g_fbs[i].h == h) {
            return &g_fbs[i];
        }
    }
    return NULL;
}

static uint32_t fh_pack_px(uint32_t r, uint32_t g, uint32_t b, uint32_t a) {
    return (r & 255U) | ((g & 255U) << 8) | ((b & 255U) << 16) | ((a & 255U) << 24);
}

static uint32_t fh_blend_premul_u32(uint32_t dst, uint32_t pr, uint32_t pg, uint32_t pb, uint32_t sa) {
    if (sa >= 255U) return fh_pack_px(pr, pg, pb, 255U);
    uint32_t inv = 255U - sa;
    uint32_t dr = dst & 255U;
    uint32_t dg = (dst >> 8) & 255U;
    uint32_t db = (dst >> 16) & 255U;
    uint32_t da = (dst >> 24) & 255U;
    uint32_t or_ = pr + (dr * inv + 127U) / 255U; if (or_ > 255U) or_ = 255U;
    uint32_t og = pg + (dg * inv + 127U) / 255U; if (og > 255U) og = 255U;
    uint32_t ob = pb + (db * inv + 127U) / 255U; if (ob > 255U) ob = 255U;
    uint32_t oa = sa + (da * inv + 127U) / 255U; if (oa > 255U) oa = 255U;
    return fh_pack_px(or_, og, ob, oa);
}

static void fh_get_clip(int32_t w, int32_t h, int32_t *cx0, int32_t *cy0, int32_t *cx1, int32_t *cy1) {
    int32_t x0 = 0, y0 = 0, x1 = w, y1 = h;
    if (g_clip_on) {
        if (g_clip_x0 > x0) x0 = g_clip_x0;
        if (g_clip_y0 > y0) y0 = g_clip_y0;
        if (g_clip_x1 < x1) x1 = g_clip_x1;
        if (g_clip_y1 < y1) y1 = g_clip_y1;
    }
    *cx0 = x0; *cy0 = y0; *cx1 = x1; *cy1 = y1;
}

static void fh_fill_u32_span(uint32_t *dst, size_t count, uint32_t val) {
    uint8_t b0 = (uint8_t)(val & 255U);
    if (b0 == (uint8_t)((val >> 8) & 255U) &&
        b0 == (uint8_t)((val >> 16) & 255U) &&
        b0 == (uint8_t)((val >> 24) & 255U)) {
        memset(dst, (int)b0, count * 4U);
        return;
    }
    uint64_t pair = (uint64_t)val | ((uint64_t)val << 32);
    size_t i = 0;
    while (i + 2U <= count) {
        memcpy(dst + i, &pair, 8U);
        i += 2U;
    }
    if (i < count) dst[i] = val;
}

static void fh_blend_cov_px(FhCanvas *fb, int32_t px_h, int32_t w, int32_t x, int32_t y,
                            uint32_t sr, uint32_t sg, uint32_t sb, uint32_t sa, uint32_t cov255) {
    uint32_t eff_sa = (g_alpha < 255U) ? ((sa * g_alpha + 127U) / 255U) : sa;
    uint32_t ea = (eff_sa * cov255 + 127U) / 255U;
    if (ea == 0U) return;
    int32_t idx = y * w + x;
    if (ea == 255U) {
        uint32_t packed = fh_pack_px(sr, sg, sb, 255U);
        if (fb) fb->pix[idx] = packed;
        else (void)r4_set32(px_h, idx, (int32_t)packed);
        return;
    }
    uint32_t pr = (sr * ea + 127U) / 255U;
    uint32_t pg = (sg * ea + 127U) / 255U;
    uint32_t pb = (sb * ea + 127U) / 255U;
    if (fb) {
        fb->pix[idx] = fh_blend_premul_u32(fb->pix[idx], pr, pg, pb, ea);
    } else {
        uint32_t dst = (uint32_t)r4_get32(px_h, idx);
        (void)r4_set32(px_h, idx, (int32_t)fh_blend_premul_u32(dst, pr, pg, pb, ea));
    }
}

int32_t folio_px_set_opacity(int32_t alpha255) {
    int32_t prev = (int32_t)g_alpha;
    if (alpha255 < 0) alpha255 = 0;
    if (alpha255 > 255) alpha255 = 255;
    g_alpha = (uint32_t)alpha255;
    return prev;
}

int32_t folio_px_set_clip(int32_t x0, int32_t y0, int32_t x1, int32_t y1) {
    g_clip_on = 1;
    g_clip_x0 = x0;
    g_clip_y0 = y0;
    g_clip_x1 = x1;
    g_clip_y1 = y1;
    return 0;
}

int32_t folio_px_clear_clip(void) {
    g_clip_on = 0;
    return 0;
}

int32_t folio_px_begin(int32_t px_h, int32_t w, int32_t h, int32_t bg_rgba) {
    if (px_h <= 0 || w <= 0 || h <= 0 || w > 8192 || h > 8192) return 0;
    uint64_t npix64 = (uint64_t)w * (uint64_t)h;
    if (npix64 > (uint64_t)(INT32_MAX / 4)) return 0;
    size_t npix = (size_t)npix64;
    FhCanvas *slot = NULL;
    for (int i = 0; i < FH_MAX_FBS; i++) {
        if (g_fbs[i].px_h == px_h) { slot = &g_fbs[i]; break; }
    }
    if (!slot) {
        for (int i = 0; i < FH_MAX_FBS; i++) {
            if (g_fbs[i].px_h == 0) { slot = &g_fbs[i]; break; }
        }
    }
    if (!slot) slot = &g_fbs[0];
    if (slot->cap_pix < npix) {
        uint32_t *np = (uint32_t *)realloc(slot->pix, npix * 4U);
        if (!np) return 0;
        slot->pix = np;
        slot->cap_pix = npix;
    }
    slot->px_h = px_h;
    slot->w = w;
    slot->h = h;
    uint32_t sr = ((uint32_t)bg_rgba >> 24) & 255U;
    uint32_t sg = ((uint32_t)bg_rgba >> 16) & 255U;
    uint32_t sb = ((uint32_t)bg_rgba >> 8) & 255U;
    uint32_t sa = (uint32_t)bg_rgba & 255U;
    uint32_t packed = fh_pack_px((sr * sa + 127U) / 255U, (sg * sa + 127U) / 255U, (sb * sa + 127U) / 255U, sa);
    fh_fill_u32_span(slot->pix, npix, packed);
    return 1;
}

int32_t folio_px_release(int32_t px_h) {
    for (int i = 0; i < FH_MAX_FBS; i++) {
        if (g_fbs[i].px_h == px_h) {
            free(g_fbs[i].pix);
            g_fbs[i].pix = NULL;
            g_fbs[i].cap_pix = 0;
            g_fbs[i].px_h = 0;
            g_fbs[i].w = 0;
            g_fbs[i].h = 0;
        }
    }
    return 0;
}

int32_t folio_px_sync_r4(int32_t px_h, int32_t w, int32_t h) {
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    if (!fb) return 0;
    size_t npix = (size_t)w * (size_t)h;
    if ((size_t)r4_len(px_h) < npix * 4U) return 0;
    for (size_t i = 0; i < npix; i++) {
        (void)r4_set32(px_h, (int32_t)i, (int32_t)fb->pix[i]);
    }
    return 1;
}

/* Direct C11 framebuffer -> R4SH shm_ring publish fast path (single memcpy,
 * exact same 64-byte header & seqlock layout as runtime-stage4-synergy.c).
 * Returns: >0 committed shmSeq, 0 if px_h has no native C11 FB (caller falls
 * back to shm_ring.runelle), -1 on invalid name / missing segment / capacity error.
 */
enum {
    FH_SHM_MAGIC = 0x52345348U,
    FH_SHM_HDR_BYTES = 64U,
    FH_SHM_MAX_CAP = 268435456U,
    FH_SHM_MAX_NAME = 200U
};

typedef struct {
    char name[256];
    uint8_t *base;
    size_t map_size;
    uint32_t cap;
#if defined(_WIN32)
    HANDLE mapping;
#endif
    int active;
} FhShmCache;

static FhShmCache g_fh_shm;

static uint32_t fh_atomic_load_acq(const uint32_t *p) {
#if defined(_MSC_VER)
    return (uint32_t)InterlockedCompareExchange((volatile LONG *)p, 0, 0);
#else
    return __atomic_load_n(p, __ATOMIC_ACQUIRE);
#endif
}

static void fh_atomic_store_rel(uint32_t *p, uint32_t v) {
#if defined(_MSC_VER)
    (void)InterlockedExchange((volatile LONG *)p, (LONG)v);
#else
    __atomic_store_n(p, v, __ATOMIC_RELEASE);
#endif
}

static int fh_normalize_shm_name(int32_t name_h, char *out, size_t out_cap) {
    size_t raw_len = 0;
    char *raw = fh_dup_cstr(name_h, &raw_len);
    if (!raw || raw_len == 0U || raw_len > FH_SHM_MAX_NAME) {
        free(raw);
        return -1;
    }
    const char *body = (raw[0] == '/') ? (raw + 1) : raw;
    size_t body_len = strlen(body);
    if (body_len == 0U || body_len > FH_SHM_MAX_NAME) {
        free(raw);
        return -1;
    }
    for (size_t i = 0; i < body_len; i++) {
        unsigned char c = (unsigned char)body[i];
        if (c == '/' || c == '\\' || c < 32U || c == 127U) {
            free(raw);
            return -1;
        }
        if (c == '.' && i + 1U < body_len && body[i + 1U] == '.') {
            free(raw);
            return -1;
        }
    }
#if defined(_WIN32)
    int n = snprintf(out, out_cap, "Local\\%s", body);
#else
    int n = snprintf(out, out_cap, "/%s", body);
#endif
    free(raw);
    if (n < 0 || (size_t)n >= out_cap) return -1;
    return 0;
}

int32_t folio_shm_close_cache(void) {
    if (!g_fh_shm.active) return 0;
#if defined(_WIN32)
    if (g_fh_shm.base) (void)UnmapViewOfFile(g_fh_shm.base);
    if (g_fh_shm.mapping) (void)CloseHandle(g_fh_shm.mapping);
    g_fh_shm.mapping = NULL;
#else
    if (g_fh_shm.base && g_fh_shm.map_size > 0U) {
        (void)munmap(g_fh_shm.base, g_fh_shm.map_size);
    }
#endif
    g_fh_shm.base = NULL;
    g_fh_shm.map_size = 0U;
    g_fh_shm.cap = 0U;
    g_fh_shm.name[0] = '\0';
    g_fh_shm.active = 0;
    return 0;
}

static int fh_shm_open_cache(const char *norm) {
    (void)folio_shm_close_cache();
#if defined(_WIN32)
    HANDLE hmap = OpenFileMappingA(FILE_MAP_ALL_ACCESS, FALSE, norm);
    if (!hmap) return -1;
    void *ptr = MapViewOfFile(hmap, FILE_MAP_ALL_ACCESS, 0, 0, 0);
    if (!ptr) {
        (void)CloseHandle(hmap);
        return -1;
    }
    MEMORY_BASIC_INFORMATION mbi;
    memset(&mbi, 0, sizeof(mbi));
    if (VirtualQuery(ptr, &mbi, sizeof(mbi)) == 0 || mbi.RegionSize < FH_SHM_HDR_BYTES) {
        (void)UnmapViewOfFile(ptr);
        (void)CloseHandle(hmap);
        return -1;
    }
    uint8_t *base = (uint8_t *)ptr;
    uint32_t *hdr = (uint32_t *)base;
    uint32_t magic = fh_atomic_load_acq(&hdr[0]);
    uint32_t cap = hdr[1];
    if (magic != FH_SHM_MAGIC || cap == 0U || cap > FH_SHM_MAX_CAP ||
        (size_t)FH_SHM_HDR_BYTES + (size_t)cap > mbi.RegionSize) {
        (void)UnmapViewOfFile(ptr);
        (void)CloseHandle(hmap);
        return -1;
    }
    g_fh_shm.mapping = hmap;
    g_fh_shm.base = base;
    g_fh_shm.map_size = (size_t)FH_SHM_HDR_BYTES + (size_t)cap;
    g_fh_shm.cap = cap;
#else
    int fd = shm_open(norm, O_RDWR, 0);
    if (fd < 0) return -1;
    struct stat st;
    if (fstat(fd, &st) != 0 || st.st_size < (off_t)FH_SHM_HDR_BYTES ||
        (uint64_t)st.st_size > (uint64_t)FH_SHM_HDR_BYTES + (uint64_t)FH_SHM_MAX_CAP) {
        (void)close(fd);
        return -1;
    }
    size_t total = (size_t)st.st_size;
    void *ptr = mmap(NULL, total, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    (void)close(fd);
    if (ptr == MAP_FAILED) return -1;
    uint8_t *base = (uint8_t *)ptr;
    uint32_t *hdr = (uint32_t *)base;
    uint32_t magic = fh_atomic_load_acq(&hdr[0]);
    uint32_t cap = hdr[1];
    if (magic != FH_SHM_MAGIC || cap == 0U || cap > FH_SHM_MAX_CAP ||
        (size_t)FH_SHM_HDR_BYTES + (size_t)cap > total) {
        (void)munmap(ptr, total);
        return -1;
    }
    g_fh_shm.base = base;
    g_fh_shm.map_size = total;
    g_fh_shm.cap = cap;
#endif
    snprintf(g_fh_shm.name, sizeof(g_fh_shm.name), "%s", norm);
    g_fh_shm.active = 1;
    return 0;
}

int32_t folio_shm_publish_fb(int32_t name_h, int32_t px_h, int32_t w, int32_t h) {
    if (w <= 0 || h <= 0) return -1;
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    if (!fb) return 0;
    uint64_t pix_bytes64 = (uint64_t)(uint32_t)w * (uint64_t)(uint32_t)h * 4ULL;
    if (pix_bytes64 > (uint64_t)FH_SHM_MAX_CAP) return -1;
    size_t pix_bytes = (size_t)pix_bytes64;

    char norm[256];
    if (fh_normalize_shm_name(name_h, norm, sizeof(norm)) != 0) return -1;

    int reused = 0;
    if (g_fh_shm.active && strcmp(g_fh_shm.name, norm) == 0) {
        reused = 1;
    } else if (fh_shm_open_cache(norm) != 0) {
        return -1;
    }

    uint32_t *hdr = (uint32_t *)g_fh_shm.base;
    if (fh_atomic_load_acq(&hdr[0]) != FH_SHM_MAGIC || pix_bytes > (size_t)g_fh_shm.cap) {
        if (!reused || fh_shm_open_cache(norm) != 0) return -1;
        hdr = (uint32_t *)g_fh_shm.base;
        if (fh_atomic_load_acq(&hdr[0]) != FH_SHM_MAGIC || pix_bytes > (size_t)g_fh_shm.cap) {
            return -1;
        }
    }

    uint32_t prev = fh_atomic_load_acq(&hdr[2]);
    uint32_t next_seq = (prev < 2147483647U) ? (prev + 1U) : 1U;
    uint32_t gen_odd = (hdr[8] & ~1U) + 1U;
    fh_atomic_store_rel(&hdr[8], gen_odd);
    hdr[3] = (uint32_t)w;
    hdr[4] = (uint32_t)h;
    hdr[5] = 1U; /* SHM_FMT_RGBA8 */
    hdr[6] = (uint32_t)w * 4U;
    hdr[7] = (uint32_t)pix_bytes;
    memcpy(g_fh_shm.base + FH_SHM_HDR_BYTES, fb->pix, pix_bytes);
    fh_atomic_store_rel(&hdr[2], next_seq);
    fh_atomic_store_rel(&hdr[8], gen_odd + 1U);
    return (int32_t)next_seq;
}

int32_t folio_px_get_rgba(int32_t px_h, int32_t w, int32_t h, int32_t x, int32_t y) {
    if (px_h <= 0 || w <= 0 || h <= 0) return 0;
    if (x < 0) x = 0; else if (x >= w) x = w - 1;
    if (y < 0) y = 0; else if (y >= h) y = h - 1;
    int32_t idx = y * w + x;
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    uint32_t p = fb ? fb->pix[idx] : (uint32_t)r4_get32(px_h, idx);
    uint32_t r = p & 255U;
    uint32_t g = (p >> 8) & 255U;
    uint32_t b = (p >> 16) & 255U;
    uint32_t a = (p >> 24) & 255U;
    return (int32_t)((r << 24) | (g << 16) | (b << 8) | a);
}

int32_t folio_px_hash(int32_t px_h, int32_t w, int32_t h) {
    if (px_h <= 0 || w <= 0 || h <= 0) return 0;
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    size_t npix = (size_t)w * (size_t)h;
    uint32_t hash = 2166136261U;
    if (fb) {
        for (size_t i = 0; i < npix; i += 4U) {
            uint32_t v = fb->pix[i];
            hash ^= v & 255U; hash *= 16777619U;
            hash ^= (v >> 8) & 255U; hash *= 16777619U;
            hash ^= (v >> 16) & 255U; hash *= 16777619U;
            hash ^= (v >> 24) & 255U; hash *= 16777619U;
        }
    } else {
        for (size_t i = 0; i < npix; i += 4U) {
            uint32_t v = (uint32_t)r4_get32(px_h, (int32_t)i);
            hash ^= v & 255U; hash *= 16777619U;
            hash ^= (v >> 8) & 255U; hash *= 16777619U;
            hash ^= (v >> 16) & 255U; hash *= 16777619U;
            hash ^= (v >> 24) & 255U; hash *= 16777619U;
        }
    }
    return (int32_t)hash;
}

int32_t folio_px_fill_rect(int32_t px_h, int32_t w, int32_t h, int32_t x, int32_t y, int32_t rw, int32_t rh, int32_t rgba) {
    if (px_h <= 0 || w <= 0 || h <= 0 || rw <= 0 || rh <= 0) return 0;
    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(w, h, &cx0, &cy0, &cx1, &cy1);
    int32_t x0 = x < cx0 ? cx0 : (x > cx1 ? cx1 : x);
    int32_t y0 = y < cy0 ? cy0 : (y > cy1 ? cy1 : y);
    int64_t x1_64 = (int64_t)x + (int64_t)rw;
    int64_t y1_64 = (int64_t)y + (int64_t)rh;
    int32_t x1 = x1_64 < cx0 ? cx0 : (x1_64 > cx1 ? cx1 : (int32_t)x1_64);
    int32_t y1 = y1_64 < cy0 ? cy0 : (y1_64 > cy1 ? cy1 : (int32_t)y1_64);
    if (x0 >= x1 || y0 >= y1) return 0;
    uint32_t sr = ((uint32_t)rgba >> 24) & 255U;
    uint32_t sg = ((uint32_t)rgba >> 16) & 255U;
    uint32_t sb = ((uint32_t)rgba >> 8) & 255U;
    uint32_t sa = (uint32_t)rgba & 255U;
    if (g_alpha < 255U) sa = (sa * g_alpha + 127U) / 255U;
    if (sa == 0U) return 0;
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    if (sa == 255U) {
        uint32_t packed = fh_pack_px(sr, sg, sb, 255U);
        if (fb) {
            size_t span = (size_t)(x1 - x0);
            for (int32_t py = y0; py < y1; py++) {
                fh_fill_u32_span(fb->pix + (size_t)py * (size_t)w + (size_t)x0, span, packed);
            }
        } else {
            for (int32_t py = y0; py < y1; py++) {
                int32_t row = py * w;
                for (int32_t px = x0; px < x1; px++) {
                    (void)r4_set32(px_h, row + px, (int32_t)packed);
                }
            }
        }
        return 0;
    }
    uint32_t pr = (sr * sa + 127U) / 255U;
    uint32_t pg = (sg * sa + 127U) / 255U;
    uint32_t pb = (sb * sa + 127U) / 255U;
    if (fb) {
        for (int32_t py = y0; py < y1; py++) {
            uint32_t *row = fb->pix + (size_t)py * (size_t)w;
            for (int32_t px = x0; px < x1; px++) {
                row[px] = fh_blend_premul_u32(row[px], pr, pg, pb, sa);
            }
        }
    } else {
        for (int32_t py = y0; py < y1; py++) {
            int32_t row = py * w;
            for (int32_t px = x0; px < x1; px++) {
                uint32_t dst = (uint32_t)r4_get32(px_h, row + px);
                (void)r4_set32(px_h, row + px, (int32_t)fh_blend_premul_u32(dst, pr, pg, pb, sa));
            }
        }
    }
    return 0;
}

/* wh_pack = (w & 0xFFFF) | ((h & 0xFFFF) << 16) to stay within 8-param Stage-4 ABI. */
int32_t folio_px_fill_round_rect(int32_t px_h, int32_t wh_pack, int32_t x, int32_t y,
                                 int32_t rw, int32_t rh, int32_t rad_in, int32_t rgba) {
    int32_t w = wh_pack & 0xFFFF;
    int32_t h = (int32_t)(((uint32_t)wh_pack >> 16) & 0xFFFFU);
    if (px_h <= 0 || w <= 0 || h <= 0 || rw <= 0 || rh <= 0) return 0;
    int32_t rad = rad_in;
    if (rad < 0) rad = 0;
    int32_t max_r = (rw < rh ? rw : rh) / 2;
    if (rad > max_r) rad = max_r;
    if (rad == 0) return folio_px_fill_rect(px_h, w, h, x, y, rw, rh, rgba);

    uint32_t sr = ((uint32_t)rgba >> 24) & 255U;
    uint32_t sg = ((uint32_t)rgba >> 16) & 255U;
    uint32_t sb = ((uint32_t)rgba >> 8) & 255U;
    uint32_t sa = (uint32_t)rgba & 255U;
    if (sa == 0U || g_alpha == 0U) return 0;

    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(w, h, &cx0, &cy0, &cx1, &cy1);
    int32_t x0 = x < cx0 ? cx0 : (x > cx1 ? cx1 : x);
    int32_t y0 = y < cy0 ? cy0 : (y > cy1 ? cy1 : y);
    int32_t x1 = (x + rw) < cx0 ? cx0 : ((x + rw) > cx1 ? cx1 : (x + rw));
    int32_t y1 = (y + rh) < cy0 ? cy0 : ((y + rh) > cy1 ? cy1 : (y + rh));
    if (x0 >= x1 || y0 >= y1) return 0;

    /* Fast solid interior middle band + top/bottom inner strips */
    int32_t mid_y0 = y + rad;
    int32_t mid_y1 = y + rh - rad;
    if (mid_y1 > mid_y0) {
        (void)folio_px_fill_rect(px_h, w, h, x, mid_y0, rw, mid_y1 - mid_y0, rgba);
    }
    int32_t strip_w = rw - rad * 2;
    if (strip_w > 0) {
        (void)folio_px_fill_rect(px_h, w, h, x + rad, y, strip_w, rad, rgba);
        (void)folio_px_fill_rect(px_h, w, h, x + rad, y + rh - rad, strip_w, rad, rgba);
    }

    /* Anti-aliased 4 corners (exact distance feathering) */
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    double r_f = (double)rad;
    for (int32_t dy = 0; dy < rad; dy++) {
        double py_top = (double)(y + dy) + 0.5;
        double py_bot = (double)(y + rh - 1 - dy) + 0.5;
        double cy_top = (double)(y + rad);
        double cy_bot = (double)(y + rh - rad);
        double dyt = py_top - cy_top;
        double dyb = py_bot - cy_bot;
        for (int32_t dx = 0; dx < rad; dx++) {
            double px_l = (double)(x + dx) + 0.5;
            double px_r = (double)(x + rw - 1 - dx) + 0.5;
            double dxl = px_l - (double)(x + rad);
            double dxr = px_r - (double)(x + rw - rad);
            double dt = sqrt(dxl * dxl + dyt * dyt);
            double cov = r_f + 0.5 - dt;
            if (cov > 0.0) {
                uint32_t c255 = cov >= 1.0 ? 255U : (uint32_t)(cov * 255.0 + 0.5);
                int32_t xl = x + dx, xr = x + rw - 1 - dx;
                int32_t yt = y + dy, yb = y + rh - 1 - dy;
                if (yt >= cy0 && yt < cy1) {
                    if (xl >= cx0 && xl < cx1) fh_blend_cov_px(fb, px_h, w, xl, yt, sr, sg, sb, sa, c255);
                    if (xr >= cx0 && xr < cx1 && xr != xl) fh_blend_cov_px(fb, px_h, w, xr, yt, sr, sg, sb, sa, c255);
                }
                if (yb >= cy0 && yb < cy1 && yb != yt) {
                    if (xl >= cx0 && xl < cx1) fh_blend_cov_px(fb, px_h, w, xl, yb, sr, sg, sb, sa, c255);
                    if (xr >= cx0 && xr < cx1 && xr != xl) fh_blend_cov_px(fb, px_h, w, xr, yb, sr, sg, sb, sa, c255);
                }
            }
            (void)dxr;
            (void)dyb;
        }
    }
    return 0;
}

int32_t folio_px_blit(int32_t dst_h, int32_t dw, int32_t dh, int32_t src_h, int32_t sw, int32_t sh, int32_t dx, int32_t dy) {
    if (dst_h <= 0 || src_h <= 0 || dw <= 0 || dh <= 0 || sw <= 0 || sh <= 0 || g_alpha == 0U) return 0;
    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(dw, dh, &cx0, &cy0, &cx1, &cy1);
    int32_t sy0 = dy < cy0 ? (cy0 - dy) : 0;
    int32_t sy1 = (dy + sh) > cy1 ? (cy1 - dy) : sh;
    int32_t sx0 = dx < cx0 ? (cx0 - dx) : 0;
    int32_t sx1 = (dx + sw) > cx1 ? (cx1 - dx) : sw;
    if (sx0 >= sx1 || sy0 >= sy1) return 0;

    FhCanvas *dfb = fh_fb_find(dst_h, dw, dh);
    FhCanvas *sfb = fh_fb_find(src_h, sw, sh);
    for (int32_t sy = sy0; sy < sy1; sy++) {
        int32_t ty = dy + sy;
        int32_t srow = sy * sw;
        int32_t drow = ty * dw;
        for (int32_t sx = sx0; sx < sx1; sx++) {
            int32_t tx = dx + sx;
            uint32_t sp = sfb ? sfb->pix[srow + sx] : (uint32_t)r4_get32(src_h, srow + sx);
            uint32_t sa = (sp >> 24) & 255U;
            if (sa == 0U) continue;
            uint32_t pr = sp & 255U, pg = (sp >> 8) & 255U, pb = (sp >> 16) & 255U;
            if (g_alpha < 255U) {
                sa = (sa * g_alpha + 127U) / 255U;
                pr = (pr * g_alpha + 127U) / 255U;
                pg = (pg * g_alpha + 127U) / 255U;
                pb = (pb * g_alpha + 127U) / 255U;
                if (sa == 0U) continue;
            }
            if (sa == 255U) {
                if (dfb) dfb->pix[drow + tx] = sp;
                else (void)r4_set32(dst_h, drow + tx, (int32_t)sp);
            } else {
                uint32_t dp = dfb ? dfb->pix[drow + tx] : (uint32_t)r4_get32(dst_h, drow + tx);
                uint32_t out = fh_blend_premul_u32(dp, pr, pg, pb, sa);
                if (dfb) dfb->pix[drow + tx] = out;
                else (void)r4_set32(dst_h, drow + tx, (int32_t)out);
            }
        }
    }
    return 0;
}

int32_t folio_px_probe_diff(int32_t px_h, int32_t w, int32_t h) {
    if (px_h <= 0 || w <= 0 || h <= 0) return 0;
    FhCanvas *fb = fh_fb_find(px_h, w, h);
    int32_t n = w * h;
    int32_t diff = 0;
    if (fb) {
        uint32_t bg = fb->pix[n - 1];
        for (int32_t i = 0; i < n; i++) {
            if (fb->pix[i] != bg) diff++;
        }
    } else {
        uint32_t bg = (uint32_t)r4_get32(px_h, n - 1);
        for (int32_t i = 0; i < n; i++) {
            if ((uint32_t)r4_get32(px_h, i) != bg) diff++;
        }
    }
    return diff;
}

/* ============================================================================
 * Fast RFC 2083 RGBA PNG Encoder
 *   - Sub scanline filter (filter=1, bpp=4)
 *   - 64-bit bit writer + precomputed fixed-Huffman lookup tables
 *   - Fast RLE (dist=1), previous-row match (dist=raw_stride), 3-byte hash LZ77
 *   - Reads directly from bound C11 framebuffer when available (zero copy!)
 * ============================================================================
 */

static uint32_t g_fh_crc_tbl[256];
static int g_fh_crc_init = 0;

static uint16_t g_fh_lit_code[288];
static uint8_t  g_fh_lit_len[288];
static uint8_t  g_fh_dist_rev[32];
static uint16_t g_fh_len_sym[259];
static uint8_t  g_fh_len_ebits[259];
static uint16_t g_fh_len_eval[259];
static int g_fh_huff_init = 0;

static uint32_t fh_bitrev(uint32_t code, int n) {
    uint32_t r = 0;
    for (int i = 0; i < n; i++) {
        r = (r << 1) | (code & 1U);
        code >>= 1;
    }
    return r;
}

static void fh_crc_ensure(void) {
    if (g_fh_crc_init) return;
    for (uint32_t i = 0; i < 256U; i++) {
        uint32_t c = i;
        for (int k = 0; k < 8; k++) {
            c = (c & 1U) ? ((c >> 1) ^ 0xEDB88320U) : (c >> 1);
        }
        g_fh_crc_tbl[i] = c;
    }
    g_fh_crc_init = 1;
}

static void fh_huff_ensure(void) {
    if (g_fh_huff_init) return;
    for (uint32_t s = 0; s <= 143U; s++) {
        g_fh_lit_code[s] = (uint16_t)fh_bitrev(0x30U + s, 8);
        g_fh_lit_len[s] = 8U;
    }
    for (uint32_t s = 144U; s <= 255U; s++) {
        g_fh_lit_code[s] = (uint16_t)fh_bitrev(0x190U + (s - 144U), 9);
        g_fh_lit_len[s] = 9U;
    }
    for (uint32_t s = 256U; s <= 279U; s++) {
        g_fh_lit_code[s] = (uint16_t)fh_bitrev(s - 256U, 7);
        g_fh_lit_len[s] = 7U;
    }
    for (uint32_t s = 280U; s <= 287U; s++) {
        g_fh_lit_code[s] = (uint16_t)fh_bitrev(0xC0U + (s - 280U), 8);
        g_fh_lit_len[s] = 8U;
    }
    for (uint32_t d = 0; d < 32U; d++) {
        g_fh_dist_rev[d] = (uint8_t)fh_bitrev(d, 5);
    }
    static const uint16_t lbase[29] = {
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
        35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258
    };
    static const uint8_t lextra[29] = {
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
        3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
    };
    for (uint32_t m = 3U; m <= 258U; m++) {
        int li = 0;
        for (int i = 28; i >= 0; i--) {
            if (m >= lbase[i]) { li = i; break; }
        }
        g_fh_len_sym[m] = (uint16_t)(257 + li);
        g_fh_len_ebits[m] = lextra[li];
        g_fh_len_eval[m] = (uint16_t)(m - lbase[li]);
    }
    g_fh_huff_init = 1;
}

static uint32_t fh_crc32_update(uint32_t crc, const uint8_t *data, size_t len) {
    for (size_t i = 0; i < len; i++) {
        crc = g_fh_crc_tbl[(crc ^ data[i]) & 0xFFU] ^ (crc >> 8);
    }
    return crc;
}

static void fh_put_be32(uint8_t *p, uint32_t v) {
    p[0] = (uint8_t)((v >> 24) & 0xFFU);
    p[1] = (uint8_t)((v >> 16) & 0xFFU);
    p[2] = (uint8_t)((v >> 8) & 0xFFU);
    p[3] = (uint8_t)(v & 0xFFU);
}

typedef struct {
    uint8_t *buf;
    size_t len;
    size_t cap;
    uint64_t bits;
    int nbits;
    int oom;
} FhBitWriter64;

static void fh_bw_reserve(FhBitWriter64 *bw, size_t extra) {
    if (bw->oom) return;
    if (bw->len + extra <= bw->cap) return;
    size_t ncap = bw->cap ? bw->cap * 2U : 16384U;
    while (ncap < bw->len + extra) {
        if (ncap > ((size_t)1U << 29)) { bw->oom = 1; return; }
        ncap *= 2U;
    }
    uint8_t *nb = (uint8_t *)realloc(bw->buf, ncap);
    if (!nb) { bw->oom = 1; return; }
    bw->buf = nb;
    bw->cap = ncap;
}

static void fh_bw_flush32(FhBitWriter64 *bw) {
    if (bw->len + 4U > bw->cap) fh_bw_reserve(bw, 4096U);
    if (bw->oom) return;
    uint32_t w = (uint32_t)(bw->bits & 0xFFFFFFFFULL);
    memcpy(bw->buf + bw->len, &w, 4U);
    bw->len += 4U;
    bw->bits >>= 32;
    bw->nbits -= 32;
}

static void fh_bw_put_bits(FhBitWriter64 *bw, uint64_t val, int n) {
    bw->bits |= (val << bw->nbits);
    bw->nbits += n;
    if (bw->nbits >= 32) fh_bw_flush32(bw);
}

static void fh_bw_put_byte_raw(FhBitWriter64 *bw, uint8_t b) {
    if (bw->len >= bw->cap) fh_bw_reserve(bw, 4096U);
    if (!bw->oom) bw->buf[bw->len++] = b;
}

static void fh_bw_flush_align(FhBitWriter64 *bw) {
    while (bw->nbits > 0) {
        fh_bw_put_byte_raw(bw, (uint8_t)(bw->bits & 0xFFULL));
        bw->bits >>= 8;
        bw->nbits -= 8;
    }
    bw->bits = 0;
    bw->nbits = 0;
}

static void fh_emit_match_fast(FhBitWriter64 *bw, uint32_t mlen, uint32_t mdist) {
    static const uint16_t dbase[30] = {
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
        257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145,
        8193, 12289, 16385, 24577
    };
    static const uint8_t dextra[30] = {
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
        7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
    };
    uint32_t lsym = g_fh_len_sym[mlen];
    fh_bw_put_bits(bw, g_fh_lit_code[lsym], g_fh_lit_len[lsym]);
    uint8_t le = g_fh_len_ebits[mlen];
    if (le) fh_bw_put_bits(bw, g_fh_len_eval[mlen], le);
    int di = 0;
    if (mdist == 1U) {
        di = 0;
    } else if (mdist <= 4U) {
        di = (int)(mdist - 1U);
    } else {
        int lo = 4, hi = 29;
        while (lo <= hi) {
            int mid = (lo + hi) >> 1;
            if (dbase[mid] <= mdist) { di = mid; lo = mid + 1; }
            else { hi = mid - 1; }
        }
    }
    fh_bw_put_bits(bw, g_fh_dist_rev[di], 5);
    uint8_t de = dextra[di];
    if (de) fh_bw_put_bits(bw, mdist - dbase[di], de);
}

static uint32_t fh_hash3(const uint8_t *p) {
    uint32_t v = ((uint32_t)p[0] << 16) | ((uint32_t)p[1] << 8) | (uint32_t)p[2];
    return ((v * 2654435761U) >> 18) & 0x3FFFU;
}

static int fh_write_chunk(uint8_t *out, size_t *off, const char tag[4], const uint8_t *data, size_t dlen) {
    fh_put_be32(out + *off, (uint32_t)dlen);
    memcpy(out + *off + 4U, tag, 4U);
    if (dlen > 0) memcpy(out + *off + 8U, data, dlen);
    uint32_t crc = 0xFFFFFFFFU;
    crc = fh_crc32_update(crc, (const uint8_t *)tag, 4U);
    if (dlen > 0) crc = fh_crc32_update(crc, data, dlen);
    crc ^= 0xFFFFFFFFU;
    fh_put_be32(out + *off + 8U + dlen, crc);
    *off += 12U + dlen;
    return 0;
}

static void fh_adler32_row(uint32_t *ps1, uint32_t *ps2, const uint8_t *row, size_t len) {
    uint32_t s1 = *ps1, s2 = *ps2;
    size_t pos = 0;
    while (pos < len) {
        size_t blk = len - pos;
        if (blk > 5552U) blk = 5552U;
        size_t end = pos + blk;
        while (pos + 8U <= end) {
            s1 += row[pos]; s2 += s1; s1 += row[pos + 1]; s2 += s1;
            s1 += row[pos + 2]; s2 += s1; s1 += row[pos + 3]; s2 += s1;
            s1 += row[pos + 4]; s2 += s1; s1 += row[pos + 5]; s2 += s1;
            s1 += row[pos + 6]; s2 += s1; s1 += row[pos + 7]; s2 += s1;
            pos += 8U;
        }
        while (pos < end) {
            s1 += row[pos++];
            s2 += s1;
        }
        s1 %= 65521U;
        s2 %= 65521U;
    }
    *ps1 = s1;
    *ps2 = s2;
}

static void fh_win_shift(uint8_t *win, size_t *pwpos, int32_t *head) {
    size_t wpos = *pwpos;
    if (wpos <= 32768U) return;
    size_t shift = wpos - 32768U;
    memmove(win, win + shift, 32768U);
    *pwpos = 32768U;
    int32_t ishift = (int32_t)shift;
    for (size_t i = 0; i < 16384U; i++) {
        int32_t v = head[i];
        head[i] = (v >= ishift) ? (v - ishift) : -1;
    }
}

int32_t folio_png_encode_rgba(int32_t pix_h, int32_t width, int32_t height) {
    if (pix_h <= 0 || width <= 0 || height <= 0 || width > 8192 || height > 8192) return -1;
    uint64_t npix64 = (uint64_t)width * (uint64_t)height;
    if (npix64 > (uint64_t)(INT32_MAX / 4)) return -1;
    size_t pix_bytes = (size_t)(npix64 * 4ULL);

    FhCanvas *fb = fh_fb_find(pix_h, width, height);
    uint8_t *pix_tmp = NULL;
    const uint8_t *pix = NULL;
    if (fb) {
        pix = (const uint8_t *)fb->pix;
    } else {
        if ((size_t)r4_len(pix_h) < pix_bytes) return -1;
        pix_tmp = (uint8_t *)malloc(pix_bytes);
        if (!pix_tmp) return -1;
        size_t pwords = pix_bytes / 4U;
        for (size_t i = 0; i < pwords; i++) {
            uint32_t w = (uint32_t)r4_get32(pix_h, (int32_t)i);
            memcpy(pix_tmp + i * 4U, &w, 4U);
        }
        pix = pix_tmp;
    }

    fh_huff_ensure();
    size_t stride = (size_t)width * 4U;
    size_t raw_stride = stride + 1U;
    size_t win_cap = raw_stride * 4U + 65536U;
    if (win_cap < 131072U) win_cap = 131072U;

    uint8_t *win = (uint8_t *)malloc(win_cap);
    int32_t *head = (int32_t *)malloc(16384U * sizeof(int32_t));
    if (!win || !head) {
        free(win);
        free(head);
        free(pix_tmp);
        return -1;
    }
    memset(head, 0xFF, 16384U * sizeof(int32_t));

    FhBitWriter64 bw;
    memset(&bw, 0, sizeof(bw));
    size_t init_cap = pix_bytes / 8U + 16384U;
    if (init_cap < 65536U) init_cap = 65536U;
    fh_bw_reserve(&bw, init_cap);
    fh_bw_put_byte_raw(&bw, 0x78U);
    fh_bw_put_byte_raw(&bw, 0x01U);
    /* BFINAL=1, BTYPE=01 (fixed Huffman) */
    fh_bw_put_bits(&bw, 1ULL, 1);
    fh_bw_put_bits(&bw, 1ULL, 2);

    uint32_t s1 = 1U, s2 = 0U;
    size_t wpos = 0;
    const uint8_t *prev_src = NULL;

    for (int32_t y = 0; y < height && !bw.oom; y++) {
        if (wpos + raw_stride > win_cap) fh_win_shift(win, &wpos, head);
        const uint8_t *src = pix + (size_t)y * stride;
        uint8_t *row_dst = win + wpos;

        /* Fast path: identical scanline -> Filter 2 (Up), all zero bytes! */
        if (prev_src && memcmp(src, prev_src, stride) == 0) {
            row_dst[0] = 2U;
            memset(row_dst + 1U, 0, stride);
            /* O(1) Adler-32 update for [2, 0, 0, ..., 0] */
            s1 += 2U;
            s2 += s1;
            s2 = (uint32_t)(((uint64_t)s2 + (uint64_t)s1 * (uint64_t)stride) % 65521ULL);
            s1 %= 65521U;

            /* Direct emit: literal 2, literal 0, then RLE (dist=1) runs of 0 */
            fh_bw_put_bits(&bw, g_fh_lit_code[2], g_fh_lit_len[2]);
            fh_bw_put_bits(&bw, g_fh_lit_code[0], g_fh_lit_len[0]);
            size_t rem = stride - 1U;
            while (rem >= 3U) {
                uint32_t chunk = rem > 258U ? 258U : (uint32_t)rem;
                fh_emit_match_fast(&bw, chunk, 1U);
                rem -= chunk;
            }
            while (rem > 0U) {
                fh_bw_put_bits(&bw, g_fh_lit_code[0], g_fh_lit_len[0]);
                rem--;
            }
            wpos += raw_stride;
            prev_src = src;
            continue;
        }

        /* Filter 1 (Sub, bpp=4): solid horizontal spans become 0x00 bytes */
        row_dst[0] = 1U;
        uint8_t *d = row_dst + 1U;
        if (stride >= 4U) {
            d[0] = src[0]; d[1] = src[1]; d[2] = src[2]; d[3] = src[3];
            for (size_t i = 4U; i < stride; i++) {
                d[i] = (uint8_t)(src[i] - src[i - 4U]);
            }
        } else {
            memcpy(d, src, stride);
        }
        fh_adler32_row(&s1, &s2, row_dst, raw_stride);

        /* Compress this hot L1/L2 scanline */
        size_t row_end = wpos + raw_stride;
        size_t pos = wpos;
        while (pos < row_end && !bw.oom) {
            size_t max_m = row_end - pos;
            if (max_m > 258U) max_m = 258U;

            /* 1. Ultra-fast RLE (dist=1) */
            if (pos > wpos && max_m >= 3U && win[pos] == win[pos - 1U]) {
                uint8_t b = win[pos];
                uint64_t pat = (uint64_t)b * 0x0101010101010101ULL;
                size_t m = 1U;
                while (m + 8U <= max_m) {
                    uint64_t v;
                    memcpy(&v, win + pos + m, 8U);
                    if (v != pat) break;
                    m += 8U;
                }
                while (m < max_m && win[pos + m] == b) m++;
                if (m >= 3U) {
                    fh_emit_match_fast(&bw, (uint32_t)m, 1U);
                    pos += m;
                    continue;
                }
            }

            /* 2. Single-slot 3-byte hash LZ77 */
            uint32_t best_len = 0;
            uint32_t best_dist = 0;
            if (max_m >= 3U) {
                uint32_t h = fh_hash3(win + pos);
                int32_t cand = head[h];
                head[h] = (int32_t)pos;
                if (cand >= 0) {
                    size_t dist = pos - (size_t)cand;
                    if (dist > 0U && dist <= 32768U) {
                        size_t m = 0;
                        while (m + 8U <= max_m) {
                            uint64_t u, v;
                            memcpy(&u, win + (size_t)cand + m, 8U);
                            memcpy(&v, win + pos + m, 8U);
                            if (u != v) break;
                            m += 8U;
                        }
                        while (m < max_m && win[(size_t)cand + m] == win[pos + m]) m++;
                        if (m >= 3U) {
                            best_len = (uint32_t)m;
                            best_dist = (uint32_t)dist;
                        }
                    }
                }
            }
            if (best_len >= 3U) {
                fh_emit_match_fast(&bw, best_len, best_dist);
                pos += best_len;
            } else {
                uint8_t lit = win[pos++];
                fh_bw_put_bits(&bw, g_fh_lit_code[lit], g_fh_lit_len[lit]);
            }
        }
        wpos = row_end;
        prev_src = src;
    }

    free(head);
    free(win);
    free(pix_tmp);

    uint32_t adler = (s2 << 16) | s1;
    fh_bw_put_bits(&bw, g_fh_lit_code[256], g_fh_lit_len[256]);
    fh_bw_flush_align(&bw);
    uint8_t ad[4];
    fh_put_be32(ad, adler);
    for (int i = 0; i < 4; i++) fh_bw_put_byte_raw(&bw, ad[i]);
    if (bw.oom) {
        free(bw.buf);
        return -1;
    }

    fh_crc_ensure();
    size_t out_len = 8U + 25U + (12U + bw.len) + 12U;
    uint8_t *out = (uint8_t *)malloc(out_len);
    if (!out) {
        free(bw.buf);
        return -1;
    }
    static const uint8_t sig[8] = { 137U, 80U, 78U, 71U, 13U, 10U, 26U, 10U };
    memcpy(out, sig, 8U);
    size_t off = 8U;
    uint8_t ihdr[13];
    fh_put_be32(ihdr, (uint32_t)width);
    fh_put_be32(ihdr + 4U, (uint32_t)height);
    ihdr[8] = 8U;
    ihdr[9] = 6U;
    ihdr[10] = 0U;
    ihdr[11] = 0U;
    ihdr[12] = 0U;
    fh_write_chunk(out, &off, "IHDR", ihdr, 13U);
    fh_write_chunk(out, &off, "IDAT", bw.buf, bw.len);
    fh_write_chunk(out, &off, "IEND", NULL, 0U);
    free(bw.buf);

    int32_t res_h = fh_make_handle(out, out_len);
    free(out);
    return res_h;
}

/* ============================================================================
 * Shared Edge List & 4x-Vertical Analytical-X AA Scanline Rasterizer
 * Used by both TrueType glyph rasterization and SVG path/shape rasterization.
 * ============================================================================
 */

typedef struct {
    double x0, y0, x1, y1;
} FhEdge;

typedef struct {
    FhEdge *items;
    size_t len;
    size_t cap;
    size_t limit;
} FhEdgeVec;

typedef struct {
    double x;
    int dir;
} FhCross;

static void fh_ev_push(FhEdgeVec *ev, double x0, double y0, double x1, double y1) {
    if (y0 == y1 || ev->len >= ev->limit) return;
    if (ev->len >= ev->cap) {
        size_t ncap = ev->cap ? ev->cap * 2U : 128U;
        if (ncap > ev->limit) ncap = ev->limit;
        FhEdge *ni = (FhEdge *)realloc(ev->items, ncap * sizeof(FhEdge));
        if (!ni) return;
        ev->items = ni;
        ev->cap = ncap;
    }
    ev->items[ev->len].x0 = x0;
    ev->items[ev->len].y0 = y0;
    ev->items[ev->len].x1 = x1;
    ev->items[ev->len].y1 = y1;
    ev->len++;
}

static void fh_ev_quad(FhEdgeVec *ev, double x0, double y0, double cx, double cy, double x1, double y1, int depth) {
    double mx = (x0 + x1) * 0.5;
    double my = (y0 + y1) * 0.5;
    double dx = cx - mx, dy = cy - my;
    if (depth >= 5 || (dx * dx + dy * dy) <= 0.12) {
        fh_ev_push(ev, x0, y0, x1, y1);
        return;
    }
    double x01 = (x0 + cx) * 0.5, y01 = (y0 + cy) * 0.5;
    double x12 = (cx + x1) * 0.5, y12 = (cy + y1) * 0.5;
    double x012 = (x01 + x12) * 0.5, y012 = (y01 + y12) * 0.5;
    fh_ev_quad(ev, x0, y0, x01, y01, x012, y012, depth + 1);
    fh_ev_quad(ev, x012, y012, x12, y12, x1, y1, depth + 1);
}

static void fh_ev_cubic(FhEdgeVec *ev, double x0, double y0, double c1x, double c1y,
                        double c2x, double c2y, double x1, double y1, int depth) {
    double dx1 = c1x - (x0 * (2.0 / 3.0) + x1 * (1.0 / 3.0));
    double dy1 = c1y - (y0 * (2.0 / 3.0) + y1 * (1.0 / 3.0));
    double dx2 = c2x - (x0 * (1.0 / 3.0) + x1 * (2.0 / 3.0));
    double dy2 = c2y - (y0 * (1.0 / 3.0) + y1 * (2.0 / 3.0));
    if (depth >= 6 || (dx1 * dx1 + dy1 * dy1 <= 0.16 && dx2 * dx2 + dy2 * dy2 <= 0.16)) {
        fh_ev_push(ev, x0, y0, x1, y1);
        return;
    }
    double x01 = (x0 + c1x) * 0.5, y01 = (y0 + c1y) * 0.5;
    double x12 = (c1x + c2x) * 0.5, y12 = (c1y + c2y) * 0.5;
    double x23 = (c2x + x1) * 0.5, y23 = (c2y + y1) * 0.5;
    double x012 = (x01 + x12) * 0.5, y012 = (y01 + y12) * 0.5;
    double x123 = (x12 + x23) * 0.5, y123 = (y12 + y23) * 0.5;
    double xm = (x012 + x123) * 0.5, ym = (y012 + y123) * 0.5;
    fh_ev_cubic(ev, x0, y0, x01, y01, x012, y012, xm, ym, depth + 1);
    fh_ev_cubic(ev, xm, ym, x123, y123, x23, y23, x1, y1, depth + 1);
}

static void fh_cross_sort(FhCross *arr, size_t n) {
    for (size_t i = 1; i < n; i++) {
        FhCross key = arr[i];
        size_t j = i;
        while (j > 0 && arr[j - 1].x > key.x) {
            arr[j] = arr[j - 1];
            j--;
        }
        arr[j] = key;
    }
}

static void fh_accum_span(uint16_t *cov, int32_t w, int32_t ox, double xa, double xb) {
    if (xb <= xa) return;
    double lx = xa - (double)ox;
    double rx = xb - (double)ox;
    if (rx <= 0.0 || lx >= (double)w) return;
    if (lx < 0.0) lx = 0.0;
    if (rx > (double)w) rx = (double)w;
    int32_t ix0 = (int32_t)floor(lx);
    int32_t ix1 = (int32_t)floor(rx);
    if (ix0 < 0) ix0 = 0;
    if (ix1 >= w) ix1 = w - 1;
    if (ix0 == ix1) {
        uint16_t add = (uint16_t)((rx - lx) * 64.0 + 0.5);
        cov[ix0] = (uint16_t)(cov[ix0] + add);
        return;
    }
    cov[ix0] = (uint16_t)(cov[ix0] + (uint16_t)(((double)(ix0 + 1) - lx) * 64.0 + 0.5));
    for (int32_t x = ix0 + 1; x < ix1; x++) {
        cov[x] = (uint16_t)(cov[x] + 64U);
    }
    if (ix1 < w) {
        cov[ix1] = (uint16_t)(cov[ix1] + (uint16_t)((rx - (double)ix1) * 64.0 + 0.5));
    }
}

static size_t fh_scanline_crossings(const FhEdgeVec *ev, double sy, FhCross *out, size_t cap) {
    size_t nc = 0;
    for (size_t i = 0; i < ev->len; i++) {
        const FhEdge *e = &ev->items[i];
        int up = (e->y0 <= sy && e->y1 > sy);
        int dn = (e->y1 <= sy && e->y0 > sy);
        if (!up && !dn) continue;
        if (nc >= cap) break;
        double t = (sy - e->y0) / (e->y1 - e->y0);
        out[nc].x = e->x0 + t * (e->x1 - e->x0);
        out[nc].dir = up ? 1 : -1;
        nc++;
    }
    if (nc > 1U) fh_cross_sort(out, nc);
    return nc;
}

static void fh_raster_row_cov(const FhEdgeVec *ev, int32_t y, int32_t x0, int32_t w,
                              int fill_rule, uint16_t *cov, FhCross *cross, size_t cross_cap) {
    memset(cov, 0, (size_t)w * sizeof(uint16_t));
    for (int sub = 0; sub < 4; sub++) {
        double sy = (double)y + ((double)sub + 0.5) * 0.25;
        size_t nc = fh_scanline_crossings(ev, sy, cross, cross_cap);
        if (nc < 2U) continue;
        if (fill_rule == 0) {
            int wind = 0;
            double sx = 0.0;
            for (size_t k = 0; k < nc; k++) {
                int prev = wind;
                wind += cross[k].dir;
                if (prev == 0 && wind != 0) sx = cross[k].x;
                else if (prev != 0 && wind == 0) fh_accum_span(cov, w, x0, sx, cross[k].x);
            }
        } else {
            for (size_t k = 0; k + 1U < nc; k += 2U) {
                fh_accum_span(cov, w, x0, cross[k].x, cross[k + 1U].x);
            }
        }
    }
}

/* ============================================================================
 * Zero-Dependency Portable TrueType (.ttf) Loader & 4x-AA Glyph Cache
 * Supports head/maxp/hhea/hmtx/loca/glyf/cmap (format 4 & 12), simple &
 * compound glyphs, UTF-8 text, and automatic system sans/bold/mono discovery.
 * ============================================================================
 */

#define FH_MAX_FONTS 3
#define FH_GLYPH_CACHE_CAP 1024

typedef struct {
    int loaded;
    uint8_t *data;
    size_t size;
    uint32_t head_off, head_len;
    uint32_t maxp_off, maxp_len;
    uint32_t hhea_off, hhea_len;
    uint32_t hmtx_off, hmtx_len;
    uint32_t loca_off, loca_len;
    uint32_t glyf_off, glyf_len;
    uint32_t cmap_off, cmap_len;
    uint32_t cmap_sub_off;
    uint16_t cmap_fmt;
    int32_t units_per_em;
    int32_t ascender;
    int32_t descender;
    int32_t line_gap;
    uint16_t num_glyphs;
    uint16_t num_hmetrics;
    int16_t loca_fmt;
} FhFont;

typedef struct {
    int valid;
    int slot;
    uint16_t gid;
    uint16_t px_size;
    int32_t w, h;
    int32_t xoff, yoff;
    int32_t adv_q8;
    uint8_t *alpha;
} FhGlyphEntry;

static FhFont g_fonts[FH_MAX_FONTS];
static int g_fonts_init_done = 0;
static FhGlyphEntry g_gcache[FH_GLYPH_CACHE_CAP];

static uint16_t fh_u16be(const uint8_t *p) {
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static int16_t fh_i16be(const uint8_t *p) {
    return (int16_t)fh_u16be(p);
}

static uint32_t fh_u32be(const uint8_t *p) {
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) | ((uint32_t)p[2] << 8) | (uint32_t)p[3];
}

static void fh_gcache_clear_slot(int slot) {
    for (int i = 0; i < FH_GLYPH_CACHE_CAP; i++) {
        if (g_gcache[i].valid && g_gcache[i].slot == slot) {
            free(g_gcache[i].alpha);
            g_gcache[i].alpha = NULL;
            g_gcache[i].valid = 0;
        }
    }
}

static void fh_font_unload(int slot) {
    if (slot < 0 || slot >= FH_MAX_FONTS) return;
    fh_gcache_clear_slot(slot);
    free(g_fonts[slot].data);
    memset(&g_fonts[slot], 0, sizeof(FhFont));
}

static int fh_font_parse(FhFont *f, uint8_t *data, size_t size) {
    if (size < 12U) return 0;
    uint32_t sfnt = fh_u32be(data);
    if (sfnt != 0x00010000U && sfnt != 0x74727565U) return 0;
    uint16_t ntables = fh_u16be(data + 4);
    if (12U + (size_t)ntables * 16U > size) return 0;

    memset(f, 0, sizeof(*f));
    for (uint16_t i = 0; i < ntables; i++) {
        const uint8_t *rec = data + 12U + (size_t)i * 16U;
        uint32_t tag = fh_u32be(rec);
        uint32_t off = fh_u32be(rec + 8);
        uint32_t len = fh_u32be(rec + 12);
        if ((uint64_t)off + (uint64_t)len > (uint64_t)size) continue;
        if (tag == 0x68656164U) { f->head_off = off; f->head_len = len; }
        else if (tag == 0x6D617870U) { f->maxp_off = off; f->maxp_len = len; }
        else if (tag == 0x68686561U) { f->hhea_off = off; f->hhea_len = len; }
        else if (tag == 0x686D7478U) { f->hmtx_off = off; f->hmtx_len = len; }
        else if (tag == 0x6C6F6361U) { f->loca_off = off; f->loca_len = len; }
        else if (tag == 0x676C7966U) { f->glyf_off = off; f->glyf_len = len; }
        else if (tag == 0x636D6170U) { f->cmap_off = off; f->cmap_len = len; }
    }
    if (f->head_len < 54U || f->maxp_len < 6U || f->hhea_len < 36U ||
        f->hmtx_len < 4U || f->loca_len < 4U || f->glyf_len < 10U || f->cmap_len < 4U) {
        return 0;
    }
    f->units_per_em = (int32_t)fh_u16be(data + f->head_off + 18U);
    f->loca_fmt = fh_i16be(data + f->head_off + 50U);
    f->num_glyphs = fh_u16be(data + f->maxp_off + 4U);
    f->ascender = (int32_t)fh_i16be(data + f->hhea_off + 4U);
    f->descender = (int32_t)fh_i16be(data + f->hhea_off + 6U);
    f->line_gap = (int32_t)fh_i16be(data + f->hhea_off + 8U);
    f->num_hmetrics = fh_u16be(data + f->hhea_off + 34U);
    if (f->units_per_em <= 0 || f->num_glyphs == 0 || f->num_hmetrics == 0) return 0;

    /* Select best Unicode cmap subtable (prefer fmt 12, then fmt 4) */
    uint16_t nsub = fh_u16be(data + f->cmap_off + 2U);
    if (4U + (size_t)nsub * 8U > f->cmap_len) return 0;
    int best_rank = -1;
    for (uint16_t i = 0; i < nsub; i++) {
        const uint8_t *sr = data + f->cmap_off + 4U + (size_t)i * 8U;
        uint16_t pid = fh_u16be(sr);
        uint16_t eid = fh_u16be(sr + 2);
        uint32_t sub_rel = fh_u32be(sr + 4);
        if (sub_rel + 4U > f->cmap_len) continue;
        const uint8_t *sub = data + f->cmap_off + sub_rel;
        uint16_t fmt = fh_u16be(sub);
        int rank = -1;
        if (fmt == 12 && ((pid == 3 && eid == 10) || (pid == 0 && eid == 4))) rank = 3;
        else if (fmt == 4 && pid == 3 && eid == 1) rank = 2;
        else if (fmt == 4 && pid == 0) rank = 1;
        if (rank > best_rank) {
            best_rank = rank;
            f->cmap_sub_off = f->cmap_off + sub_rel;
            f->cmap_fmt = fmt;
        }
    }
    if (best_rank < 0) return 0;
    f->data = data;
    f->size = size;
    f->loaded = 1;
    return 1;
}

static int fh_font_load_path(int slot, const char *path) {
    if (slot < 0 || slot >= FH_MAX_FONTS || !path || !path[0]) return 0;
    FILE *fp = fopen(path, "rb");
    if (!fp) return 0;
    if (fseek(fp, 0, SEEK_END) != 0) { fclose(fp); return 0; }
    long sz = ftell(fp);
    if (sz < 12 || sz > 33554432L) { fclose(fp); return 0; }
    if (fseek(fp, 0, SEEK_SET) != 0) { fclose(fp); return 0; }
    uint8_t *buf = (uint8_t *)malloc((size_t)sz);
    if (!buf) { fclose(fp); return 0; }
    size_t got = fread(buf, 1U, (size_t)sz, fp);
    fclose(fp);
    if (got != (size_t)sz) { free(buf); return 0; }
    FhFont nf;
    if (!fh_font_parse(&nf, buf, (size_t)sz)) { free(buf); return 0; }
    fh_font_unload(slot);
    g_fonts[slot] = nf;
    return 1;
}

static void fh_fonts_auto_init(void) {
    if (g_fonts_init_done) return;
    g_fonts_init_done = 1;

    const char *env_sans = getenv("FOLIO_FONT_SANS");
    const char *env_mono = getenv("FOLIO_FONT_MONO");
    if (env_sans && env_sans[0]) (void)fh_font_load_path(0, env_sans);
    if (env_mono && env_mono[0]) (void)fh_font_load_path(2, env_mono);

    static const char *const sans_paths[] = {
#if defined(_WIN32)
        "C:\\Windows\\Fonts\\arial.ttf",
        "C:\\Windows\\Fonts\\segoeui.ttf",
#elif defined(__APPLE__)
        "/System/Library/Fonts/Supplemental/Arial.ttf",
        "/Library/Fonts/Arial.ttf",
#else
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
        "/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf",
        "/usr/share/fonts/TTF/DejaVuSans.ttf",
#endif
        NULL
    };
    static const char *const bold_paths[] = {
#if defined(_WIN32)
        "C:\\Windows\\Fonts\\arialbd.ttf",
        "C:\\Windows\\Fonts\\segoeuib.ttf",
#elif defined(__APPLE__)
        "/System/Library/Fonts/Supplemental/Arial Bold.ttf",
        "/Library/Fonts/Arial Bold.ttf",
#else
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
        "/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf",
        "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf",
#endif
        NULL
    };
    static const char *const mono_paths[] = {
#if defined(_WIN32)
        "C:\\Windows\\Fonts\\consola.ttf",
        "C:\\Windows\\Fonts\\cour.ttf",
#elif defined(__APPLE__)
        "/System/Library/Fonts/Supplemental/Courier New.ttf",
        "/Library/Fonts/Courier New.ttf",
#else
        "/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
        "/usr/share/fonts/truetype/noto/NotoSansMono-Regular.ttf",
        "/usr/share/fonts/TTF/DejaVuSansMono.ttf",
#endif
        NULL
    };
    for (int i = 0; !g_fonts[0].loaded && sans_paths[i]; i++) (void)fh_font_load_path(0, sans_paths[i]);
    for (int i = 0; !g_fonts[1].loaded && bold_paths[i]; i++) (void)fh_font_load_path(1, bold_paths[i]);
    for (int i = 0; !g_fonts[2].loaded && mono_paths[i]; i++) (void)fh_font_load_path(2, mono_paths[i]);
}

static FhFont *fh_font_pick(int slot, int *out_slot) {
    fh_fonts_auto_init();
    if (slot >= 0 && slot < FH_MAX_FONTS && g_fonts[slot].loaded) {
        if (out_slot) *out_slot = slot;
        return &g_fonts[slot];
    }
    if (g_fonts[0].loaded) {
        if (out_slot) *out_slot = 0;
        return &g_fonts[0];
    }
    return NULL;
}

static uint16_t fh_ttf_cmap_lookup(const FhFont *f, uint32_t cp) {
    const uint8_t *sub = f->data + f->cmap_sub_off;
    size_t avail = f->size - f->cmap_sub_off;
    if (f->cmap_fmt == 12) {
        if (avail < 16U) return 0;
        uint32_t ngroups = fh_u32be(sub + 12U);
        if (16U + (uint64_t)ngroups * 12U > avail) return 0;
        uint32_t lo = 0, hi = ngroups;
        while (lo < hi) {
            uint32_t mid = lo + (hi - lo) / 2U;
            const uint8_t *g = sub + 16U + (size_t)mid * 12U;
            uint32_t sc = fh_u32be(g);
            uint32_t ec = fh_u32be(g + 4U);
            if (cp < sc) hi = mid;
            else if (cp > ec) lo = mid + 1U;
            else return (uint16_t)((fh_u32be(g + 8U) + (cp - sc)) & 0xFFFFU);
        }
        return 0;
    }
    if (f->cmap_fmt == 4 && cp <= 0xFFFFU) {
        if (avail < 16U) return 0;
        uint16_t seg_x2 = fh_u16be(sub + 6U);
        uint16_t seg_cnt = seg_x2 / 2U;
        size_t end_off = 14U;
        size_t start_off = end_off + (size_t)seg_x2 + 2U;
        size_t delta_off = start_off + (size_t)seg_x2;
        size_t range_off = delta_off + (size_t)seg_x2;
        if (range_off + (size_t)seg_x2 > avail) return 0;
        for (uint16_t i = 0; i < seg_cnt; i++) {
            uint16_t ec = fh_u16be(sub + end_off + (size_t)i * 2U);
            if (cp > ec) continue;
            uint16_t sc = fh_u16be(sub + start_off + (size_t)i * 2U);
            if (cp < sc) return 0;
            int16_t delta = fh_i16be(sub + delta_off + (size_t)i * 2U);
            uint16_t ro = fh_u16be(sub + range_off + (size_t)i * 2U);
            if (ro == 0U) return (uint16_t)((int32_t)cp + (int32_t)delta);
            size_t gaddr = range_off + (size_t)i * 2U + (size_t)ro + (size_t)(cp - sc) * 2U;
            if (gaddr + 2U > avail) return 0;
            uint16_t gv = fh_u16be(sub + gaddr);
            return gv == 0U ? 0U : (uint16_t)((int32_t)gv + (int32_t)delta);
        }
    }
    return 0;
}

static uint16_t fh_ttf_advance_fu(const FhFont *f, uint16_t gid) {
    uint16_t idx = gid < f->num_hmetrics ? gid : (uint16_t)(f->num_hmetrics - 1U);
    size_t off = (size_t)f->hmtx_off + (size_t)idx * 4U;
    if (off + 2U > f->size) return (uint16_t)(f->units_per_em / 2);
    return fh_u16be(f->data + off);
}

static int fh_ttf_glyph_range(const FhFont *f, uint16_t gid, uint32_t *out_off, uint32_t *out_len) {
    if (gid >= f->num_glyphs) return 0;
    uint32_t o0, o1;
    if (f->loca_fmt == 0) {
        size_t p = (size_t)f->loca_off + (size_t)gid * 2U;
        if (p + 4U > f->size) return 0;
        o0 = (uint32_t)fh_u16be(f->data + p) * 2U;
        o1 = (uint32_t)fh_u16be(f->data + p + 2U) * 2U;
    } else {
        size_t p = (size_t)f->loca_off + (size_t)gid * 4U;
        if (p + 8U > f->size) return 0;
        o0 = fh_u32be(f->data + p);
        o1 = fh_u32be(f->data + p + 4U);
    }
    if (o1 <= o0 || o1 > f->glyf_len) { *out_off = 0; *out_len = 0; return 1; }
    *out_off = f->glyf_off + o0;
    *out_len = o1 - o0;
    return 1;
}

static void fh_ttf_extract_glyph(const FhFont *f, uint16_t gid, FhEdgeVec *ev,
                                 double a, double b, double c, double d, double tx, double ty, int depth) {
    if (depth > 4) return;
    uint32_t goff = 0, glen = 0;
    if (!fh_ttf_glyph_range(f, gid, &goff, &glen) || glen < 10U) return;
    const uint8_t *g = f->data + goff;
    int16_t ncont = fh_i16be(g);
    if (ncont > 0) {
        size_t end_off = 10U;
        size_t ncont_u = (size_t)ncont;
        if (end_off + ncont_u * 2U + 2U > glen) return;
        uint16_t last_pt = fh_u16be(g + end_off + (ncont_u - 1U) * 2U);
        size_t npts = (size_t)last_pt + 1U;
        if (npts > 4096U) return;
        uint16_t ins_len = fh_u16be(g + end_off + ncont_u * 2U);
        size_t pos = end_off + ncont_u * 2U + 2U + (size_t)ins_len;
        if (pos > glen) return;

        uint8_t *flags = (uint8_t *)malloc(npts);
        double *xs = (double *)malloc(npts * sizeof(double));
        double *ys = (double *)malloc(npts * sizeof(double));
        if (!flags || !xs || !ys) { free(flags); free(xs); free(ys); return; }

        size_t fi = 0;
        while (fi < npts) {
            if (pos >= glen) { free(flags); free(xs); free(ys); return; }
            uint8_t fl = g[pos++];
            flags[fi++] = fl;
            if (fl & 0x08U) {
                if (pos >= glen) { free(flags); free(xs); free(ys); return; }
                uint8_t rep = g[pos++];
                while (rep-- > 0 && fi < npts) flags[fi++] = fl;
            }
        }
        int32_t cur_x = 0;
        for (size_t i = 0; i < npts; i++) {
            uint8_t fl = flags[i];
            if (fl & 0x02U) {
                if (pos >= glen) { free(flags); free(xs); free(ys); return; }
                int32_t dx = (int32_t)g[pos++];
                cur_x += (fl & 0x10U) ? dx : -dx;
            } else if (!(fl & 0x10U)) {
                if (pos + 2U > glen) { free(flags); free(xs); free(ys); return; }
                cur_x += (int32_t)fh_i16be(g + pos);
                pos += 2U;
            }
            xs[i] = (double)cur_x;
        }
        int32_t cur_y = 0;
        for (size_t i = 0; i < npts; i++) {
            uint8_t fl = flags[i];
            if (fl & 0x04U) {
                if (pos >= glen) { free(flags); free(xs); free(ys); return; }
                int32_t dy = (int32_t)g[pos++];
                cur_y += (fl & 0x20U) ? dy : -dy;
            } else if (!(fl & 0x20U)) {
                if (pos + 2U > glen) { free(flags); free(xs); free(ys); return; }
                cur_y += (int32_t)fh_i16be(g + pos);
                pos += 2U;
            }
            ys[i] = (double)cur_y;
        }
        /* Apply affine transform (FUnits -> screen pixels, Y-down) */
        for (size_t i = 0; i < npts; i++) {
            double fx = xs[i], fy = ys[i];
            xs[i] = a * fx + c * fy + tx;
            ys[i] = -(b * fx + d * fy + ty);
        }

        size_t start = 0;
        for (size_t ci = 0; ci < ncont_u; ci++) {
            size_t end = (size_t)fh_u16be(g + end_off + ci * 2U);
            if (end >= npts || end < start) break;
            size_t cnt = end - start + 1U;
            if (cnt < 2U) { start = end + 1U; continue; }

            int first_on = (flags[start] & 1U) != 0;
            int last_on = (flags[end] & 1U) != 0;
            double sx, sy;
            size_t idx0 = start;
            if (first_on) {
                sx = xs[start]; sy = ys[start];
                idx0 = start + 1U;
            } else if (last_on) {
                sx = xs[end]; sy = ys[end];
            } else {
                sx = (xs[start] + xs[end]) * 0.5;
                sy = (ys[start] + ys[end]) * 0.5;
            }
            double cx = sx, cy = sy;
            int have_ctrl = 0;
            double ctrl_x = 0.0, ctrl_y = 0.0;
            for (size_t k = idx0; k <= end; k++) {
                double px = xs[k], py = ys[k];
                int on = (flags[k] & 1U) != 0;
                if (on) {
                    if (have_ctrl) {
                        fh_ev_quad(ev, cx, cy, ctrl_x, ctrl_y, px, py, 0);
                        have_ctrl = 0;
                    } else {
                        fh_ev_push(ev, cx, cy, px, py);
                    }
                    cx = px; cy = py;
                } else {
                    if (have_ctrl) {
                        double mx = (ctrl_x + px) * 0.5;
                        double my = (ctrl_y + py) * 0.5;
                        fh_ev_quad(ev, cx, cy, ctrl_x, ctrl_y, mx, my, 0);
                        cx = mx; cy = my;
                    }
                    ctrl_x = px; ctrl_y = py;
                    have_ctrl = 1;
                }
            }
            if (have_ctrl) {
                fh_ev_quad(ev, cx, cy, ctrl_x, ctrl_y, sx, sy, 0);
            } else {
                fh_ev_push(ev, cx, cy, sx, sy);
            }
            start = end + 1U;
        }
        free(flags);
        free(xs);
        free(ys);
    } else if (ncont < 0) {
        size_t pos = 10U;
        for (;;) {
            if (pos + 4U > glen) break;
            uint16_t fl = fh_u16be(g + pos);
            uint16_t cgid = fh_u16be(g + pos + 2U);
            pos += 4U;
            int32_t arg1 = 0, arg2 = 0;
            if (fl & 0x0001U) {
                if (pos + 4U > glen) break;
                arg1 = (int32_t)fh_i16be(g + pos);
                arg2 = (int32_t)fh_i16be(g + pos + 2U);
                pos += 4U;
            } else {
                if (pos + 2U > glen) break;
                arg1 = (int32_t)(int8_t)g[pos];
                arg2 = (int32_t)(int8_t)g[pos + 1U];
                pos += 2U;
            }
            double ma = 1.0, mb = 0.0, mc = 0.0, md = 1.0;
            if (fl & 0x0008U) {
                if (pos + 2U > glen) break;
                double s = (double)fh_i16be(g + pos) / 16384.0;
                ma = s; md = s; pos += 2U;
            } else if (fl & 0x0040U) {
                if (pos + 4U > glen) break;
                ma = (double)fh_i16be(g + pos) / 16384.0;
                md = (double)fh_i16be(g + pos + 2U) / 16384.0;
                pos += 4U;
            } else if (fl & 0x0080U) {
                if (pos + 8U > glen) break;
                ma = (double)fh_i16be(g + pos) / 16384.0;
                mb = (double)fh_i16be(g + pos + 2U) / 16384.0;
                mc = (double)fh_i16be(g + pos + 4U) / 16384.0;
                md = (double)fh_i16be(g + pos + 6U) / 16384.0;
                pos += 8U;
            }
            double ox = (fl & 0x0002U) ? (double)arg1 : 0.0;
            double oy = (fl & 0x0002U) ? (double)arg2 : 0.0;
            fh_ttf_extract_glyph(f, cgid, ev,
                                 a * ma + c * mb, b * ma + d * mb,
                                 a * mc + c * md, b * mc + d * md,
                                 tx + a * ox + c * oy, ty + b * ox + d * oy, depth + 1);
            if (!(fl & 0x0020U)) break;
        }
    }
}

static FhGlyphEntry *fh_ttf_get_glyph(int slot, uint16_t gid, uint16_t px_size) {
    uint32_t h = ((uint32_t)slot * 1315423911U) ^ ((uint32_t)gid * 2654435761U) ^ ((uint32_t)px_size * 40503U);
    int idx = (int)(h % FH_GLYPH_CACHE_CAP);
    FhGlyphEntry *e = &g_gcache[idx];
    if (e->valid && e->slot == slot && e->gid == gid && e->px_size == px_size) {
        return e;
    }
    const FhFont *f = &g_fonts[slot];
    double scale = (double)px_size / (double)f->units_per_em;
    int32_t adv_q8 = (int32_t)((double)fh_ttf_advance_fu(f, gid) * scale * 256.0 + 0.5);

    FhEdgeVec ev = { NULL, 0, 0, 4096U };
    fh_ttf_extract_glyph(f, gid, &ev, scale, 0.0, 0.0, scale, 0.0, 0.0, 0);

    free(e->alpha);
    memset(e, 0, sizeof(*e));
    e->valid = 1;
    e->slot = slot;
    e->gid = gid;
    e->px_size = px_size;
    e->adv_q8 = adv_q8;

    if (ev.len == 0U) {
        free(ev.items);
        return e;
    }
    double minx = ev.items[0].x0, maxx = minx;
    double miny = ev.items[0].y0, maxy = miny;
    for (size_t i = 0; i < ev.len; i++) {
        if (ev.items[i].x0 < minx) minx = ev.items[i].x0;
        if (ev.items[i].x1 < minx) minx = ev.items[i].x1;
        if (ev.items[i].x0 > maxx) maxx = ev.items[i].x0;
        if (ev.items[i].x1 > maxx) maxx = ev.items[i].x1;
        if (ev.items[i].y0 < miny) miny = ev.items[i].y0;
        if (ev.items[i].y1 < miny) miny = ev.items[i].y1;
        if (ev.items[i].y0 > maxy) maxy = ev.items[i].y0;
        if (ev.items[i].y1 > maxy) maxy = ev.items[i].y1;
    }
    int32_t gx0 = (int32_t)floor(minx) - 1;
    int32_t gx1 = (int32_t)ceil(maxx) + 1;
    int32_t gy0 = (int32_t)floor(miny) - 1;
    int32_t gy1 = (int32_t)ceil(maxy) + 1;
    int32_t gw = gx1 - gx0;
    int32_t gh = gy1 - gy0;
    if (gw <= 0 || gh <= 0 || gw > 512 || gh > 512) {
        free(ev.items);
        return e;
    }
    uint8_t *alpha = (uint8_t *)calloc((size_t)gw * (size_t)gh, 1U);
    uint16_t *cov = (uint16_t *)malloc((size_t)gw * sizeof(uint16_t));
    size_t ccap = ev.len < 256U ? ev.len : 256U;
    FhCross *cross = (FhCross *)malloc(ccap * sizeof(FhCross));
    if (alpha && cov && cross) {
        for (int32_t r = 0; r < gh; r++) {
            fh_raster_row_cov(&ev, gy0 + r, gx0, gw, 0, cov, cross, ccap);
            uint8_t *arow = alpha + (size_t)r * (size_t)gw;
            for (int32_t c = 0; c < gw; c++) {
                uint16_t v = cov[c];
                arow[c] = v >= 255U ? 255U : (uint8_t)v;
            }
        }
        e->alpha = alpha;
        e->w = gw;
        e->h = gh;
        e->xoff = gx0;
        e->yoff = gy0;
    } else {
        free(alpha);
    }
    free(cov);
    free(cross);
    free(ev.items);
    return e;
}

static uint32_t fh_utf8_next(const uint8_t *s, size_t len, size_t *pos) {
    size_t i = *pos;
    if (i >= len) return 0;
    uint8_t b0 = s[i++];
    if (b0 < 0x80U) { *pos = i; return b0; }
    if ((b0 & 0xE0U) == 0xC0U && i < len) {
        uint8_t b1 = s[i];
        if ((b1 & 0xC0U) == 0x80U) { *pos = i + 1U; return ((uint32_t)(b0 & 0x1FU) << 6) | (uint32_t)(b1 & 0x3FU); }
    } else if ((b0 & 0xF0U) == 0xE0U && i + 1U < len) {
        uint8_t b1 = s[i], b2 = s[i + 1U];
        if ((b1 & 0xC0U) == 0x80U && (b2 & 0xC0U) == 0x80U) {
            *pos = i + 2U;
            return ((uint32_t)(b0 & 0x0FU) << 12) | ((uint32_t)(b1 & 0x3FU) << 6) | (uint32_t)(b2 & 0x3FU);
        }
    } else if ((b0 & 0xF8U) == 0xF0U && i + 2U < len) {
        uint8_t b1 = s[i], b2 = s[i + 1U], b3 = s[i + 2U];
        if ((b1 & 0xC0U) == 0x80U && (b2 & 0xC0U) == 0x80U && (b3 & 0xC0U) == 0x80U) {
            *pos = i + 3U;
            return ((uint32_t)(b0 & 0x07U) << 18) | ((uint32_t)(b1 & 0x3FU) << 12) |
                   ((uint32_t)(b2 & 0x3FU) << 6) | (uint32_t)(b3 & 0x3FU);
        }
    }
    *pos = i;
    return 0x3FU; /* '?' */
}

int32_t folio_ttf_load(int32_t slot, int32_t path_h) {
    char *p = fh_dup_cstr(path_h, NULL);
    if (!p) return 0;
    int ok = fh_font_load_path(slot, p);
    free(p);
    g_fonts_init_done = 1;
    return ok ? 1 : 0;
}

int32_t folio_ttf_ready(int32_t slot) {
    return fh_font_pick(slot, NULL) ? 1 : 0;
}

int32_t folio_ttf_measure_w(int32_t txt_h, int32_t px_size, int32_t font_slot) {
    int slot = 0;
    FhFont *f = fh_font_pick(font_slot, &slot);
    if (!f) return -1;
    if (px_size < 6) px_size = 6;
    if (px_size > 160) px_size = 160;
    size_t len = 0;
    uint8_t *buf = fh_dup_bytes(txt_h, &len);
    if (!buf || len == 0) { free(buf); return 0; }
    double scale = (double)px_size / (double)f->units_per_em;
    int64_t pen_q8 = 0;
    size_t pos = 0;
    while (pos < len) {
        uint32_t cp = fh_utf8_next(buf, len, &pos);
        if (cp == 0x0DU || cp == 0x0AU) continue;
        uint16_t gid = fh_ttf_cmap_lookup(f, cp);
        if (gid == 0 && cp != 0x20U) gid = fh_ttf_cmap_lookup(f, 0x3FU);
        pen_q8 += (int64_t)((double)fh_ttf_advance_fu(f, gid) * scale * 256.0 + 0.5);
    }
    free(buf);
    return (int32_t)((pen_q8 + 255) >> 8);
}

/* style_pack = (px_size & 0xFFFF) | ((font_slot & 0xFF) << 16) */
int32_t folio_ttf_draw_text(int32_t px_h, int32_t cw, int32_t ch, int32_t x, int32_t y,
                            int32_t txt_h, int32_t rgba, int32_t style_pack) {
    int32_t px_size = style_pack & 0xFFFF;
    int32_t font_slot = (int32_t)(((uint32_t)style_pack >> 16) & 0xFFU);
    int slot = 0;
    FhFont *f = fh_font_pick(font_slot, &slot);
    if (!f) return -1;
    if (px_size < 6) px_size = 6;
    if (px_size > 160) px_size = 160;
    uint32_t sr = ((uint32_t)rgba >> 24) & 255U;
    uint32_t sg = ((uint32_t)rgba >> 16) & 255U;
    uint32_t sb = ((uint32_t)rgba >> 8) & 255U;
    uint32_t sa = (uint32_t)rgba & 255U;
    if (sa == 0U || px_h <= 0 || cw <= 0 || ch <= 0) return 0;

    size_t len = 0;
    uint8_t *buf = fh_dup_bytes(txt_h, &len);
    if (!buf || len == 0) { free(buf); return 0; }

    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(cw, ch, &cx0, &cy0, &cx1, &cy1);
    FhCanvas *fb = fh_fb_find(px_h, cw, ch);

    double scale = (double)px_size / (double)f->units_per_em;
    int32_t baseline_y = y + (int32_t)floor((double)f->ascender * scale + 0.5);
    int64_t pen_q8 = (int64_t)x << 8;
    size_t pos = 0;
    while (pos < len) {
        uint32_t cp = fh_utf8_next(buf, len, &pos);
        if (cp == 0x0DU || cp == 0x0AU) continue;
        uint16_t gid = fh_ttf_cmap_lookup(f, cp);
        if (gid == 0 && cp != 0x20U) gid = fh_ttf_cmap_lookup(f, 0x3FU);
        FhGlyphEntry *ge = fh_ttf_get_glyph(slot, gid, (uint16_t)px_size);
        int32_t gx = (int32_t)(pen_q8 >> 8) + ge->xoff;
        int32_t gy = baseline_y + ge->yoff;
        if (ge->alpha && gx < cx1 && gx + ge->w > cx0 && gy < cy1 && gy + ge->h > cy0) {
            int32_t ry0 = gy < cy0 ? (cy0 - gy) : 0;
            int32_t ry1 = (gy + ge->h) > cy1 ? (cy1 - gy) : ge->h;
            int32_t rx0 = gx < cx0 ? (cx0 - gx) : 0;
            int32_t rx1 = (gx + ge->w) > cx1 ? (cx1 - gx) : ge->w;
            for (int32_t r = ry0; r < ry1; r++) {
                const uint8_t *arow = ge->alpha + (size_t)r * (size_t)ge->w;
                int32_t dy = gy + r;
                for (int32_t c = rx0; c < rx1; c++) {
                    uint8_t cov = arow[c];
                    if (cov) fh_blend_cov_px(fb, px_h, cw, gx + c, dy, sr, sg, sb, sa, cov);
                }
            }
        }
        pen_q8 += (int64_t)ge->adv_q8;
    }
    free(buf);
    return (int32_t)(((pen_q8 - ((int64_t)x << 8)) + 255) >> 8);
}

/* ============================================================================
 * Portable C11 SVG Path & Shape 4x-AA Scanline Rasterizer
 * Supports M/m/L/l/H/h/V/v/C/c/S/s/Q/q/T/t/Z/z, viewBox (meet scaling),
 * nonzero/evenodd fill rules, and round-capped AA strokes without seam bleed.
 * ============================================================================
 */

static int32_t g_svg_px_h = 0, g_svg_cw = 0, g_svg_ch = 0;
static int32_t g_svg_ox = 0, g_svg_oy = 0, g_svg_dw = 0, g_svg_dh = 0;
static double g_svg_sx = 1.0, g_svg_sy = 1.0, g_svg_tx = 0.0, g_svg_ty = 0.0;

static void fh_svg_skip_ws(const char **pp) {
    const char *p = *pp;
    while (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r' || *p == ',') p++;
    *pp = p;
}

static int fh_svg_next_num(const char **pp, double *out) {
    fh_svg_skip_ws(pp);
    const char *p = *pp;
    if (!*p) return 0;
    const char *start = p;
    if (*p == '+' || *p == '-') p++;
    int digits = 0;
    while (*p >= '0' && *p <= '9') { p++; digits = 1; }
    if (*p == '.') {
        p++;
        while (*p >= '0' && *p <= '9') { p++; digits = 1; }
    }
    if (!digits) return 0;
    if (*p == 'e' || *p == 'E') {
        const char *ep = p + 1;
        if (*ep == '+' || *ep == '-') ep++;
        int edig = 0;
        while (*ep >= '0' && *ep <= '9') { ep++; edig = 1; }
        if (edig) p = ep;
    }
    size_t n = (size_t)(p - start);
    if (n >= 63U) return 0;
    char tmp[64];
    memcpy(tmp, start, n);
    tmp[n] = '\0';
    *out = strtod(tmp, NULL);
    *pp = p;
    return 1;
}

int32_t folio_svg_begin(int32_t px_h, int32_t cw, int32_t ch, int32_t ox, int32_t oy, int32_t dw, int32_t dh) {
    g_svg_px_h = px_h;
    g_svg_cw = cw;
    g_svg_ch = ch;
    g_svg_ox = ox;
    g_svg_oy = oy;
    g_svg_dw = dw > 0 ? dw : 1;
    g_svg_dh = dh > 0 ? dh : 1;
    g_svg_sx = 1.0;
    g_svg_sy = 1.0;
    g_svg_tx = (double)ox;
    g_svg_ty = (double)oy;
    return 1;
}

int32_t folio_svg_set_viewbox(int32_t vb_h) {
    char *vb = fh_dup_cstr(vb_h, NULL);
    if (!vb) return 0;
    const char *p = vb;
    double vx = 0.0, vy = 0.0, vw = 0.0, vh = 0.0;
    int ok = fh_svg_next_num(&p, &vx) && fh_svg_next_num(&p, &vy) &&
             fh_svg_next_num(&p, &vw) && fh_svg_next_num(&p, &vh) && vw > 0.0 && vh > 0.0;
    free(vb);
    if (!ok) return 0;
    double sx = (double)g_svg_dw / vw;
    double sy = (double)g_svg_dh / vh;
    double s = sx < sy ? sx : sy;
    g_svg_sx = s;
    g_svg_sy = s;
    g_svg_tx = (double)g_svg_ox + ((double)g_svg_dw - vw * s) * 0.5 - vx * s;
    g_svg_ty = (double)g_svg_oy + ((double)g_svg_dh - vh * s) * 0.5 - vy * s;
    return 1;
}

int32_t folio_svg_end(void) {
    g_svg_px_h = 0;
    return 0;
}

static double fh_svg_tx(double x) { return x * g_svg_sx + g_svg_tx; }
static double fh_svg_ty(double y) { return y * g_svg_sy + g_svg_ty; }

static double fh_seg_dist(double px, double py, double x0, double y0, double x1, double y1) {
    double dx = x1 - x0, dy = y1 - y0;
    double l2 = dx * dx + dy * dy;
    double t = l2 > 1e-12 ? ((px - x0) * dx + (py - y0) * dy) / l2 : 0.0;
    if (t < 0.0) t = 0.0; else if (t > 1.0) t = 1.0;
    double cx = x0 + t * dx - px;
    double cy = y0 + t * dy - py;
    return sqrt(cx * cx + cy * cy);
}

int32_t folio_svg_draw_path(int32_t d_h, int32_t fill_rgba, int32_t stroke_rgba, int32_t stroke_w_q8, int32_t fill_rule) {
    if (g_svg_px_h <= 0 || g_svg_cw <= 0 || g_svg_ch <= 0) return 0;
    char *dstr = fh_dup_cstr(d_h, NULL);
    if (!dstr) return 0;

    FhEdgeVec ev = { NULL, 0, 0, 65536U };
    const char *p = dstr;
    char cmd = 0;
    double cx = 0.0, cy = 0.0, sx = 0.0, sy = 0.0;
    double last_cx = 0.0, last_cy = 0.0;
    char last_cmd = 0;

    while (*p) {
        fh_svg_skip_ws(&p);
        if (!*p) break;
        if ((*p >= 'A' && *p <= 'Z') || (*p >= 'a' && *p <= 'z')) {
            cmd = *p++;
        } else if (cmd == 0) {
            break;
        }
        int rel = (cmd >= 'a' && cmd <= 'z');
        char ucmd = rel ? (char)(cmd - 32) : cmd;
        if (ucmd == 'Z') {
            fh_ev_push(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(sx), fh_svg_ty(sy));
            cx = sx; cy = sy;
            last_cmd = ucmd;
            cmd = 0;
        } else if (ucmd == 'M') {
            double x = 0.0, y = 0.0;
            if (!fh_svg_next_num(&p, &x) || !fh_svg_next_num(&p, &y)) break;
            if (rel) { x += cx; y += cy; }
            cx = sx = x; cy = sy = y;
            last_cmd = ucmd;
            cmd = rel ? 'l' : 'L';
        } else if (ucmd == 'L') {
            double x = 0.0, y = 0.0;
            if (!fh_svg_next_num(&p, &x) || !fh_svg_next_num(&p, &y)) break;
            if (rel) { x += cx; y += cy; }
            fh_ev_push(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(x), fh_svg_ty(y));
            cx = x; cy = y;
            last_cmd = ucmd;
        } else if (ucmd == 'H') {
            double x = 0.0;
            if (!fh_svg_next_num(&p, &x)) break;
            if (rel) x += cx;
            fh_ev_push(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(x), fh_svg_ty(cy));
            cx = x;
            last_cmd = ucmd;
        } else if (ucmd == 'V') {
            double y = 0.0;
            if (!fh_svg_next_num(&p, &y)) break;
            if (rel) y += cy;
            fh_ev_push(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(cx), fh_svg_ty(y));
            cy = y;
            last_cmd = ucmd;
        } else if (ucmd == 'C') {
            double x1, y1, x2, y2, x, y;
            if (!fh_svg_next_num(&p, &x1) || !fh_svg_next_num(&p, &y1) ||
                !fh_svg_next_num(&p, &x2) || !fh_svg_next_num(&p, &y2) ||
                !fh_svg_next_num(&p, &x) || !fh_svg_next_num(&p, &y)) break;
            if (rel) { x1 += cx; y1 += cy; x2 += cx; y2 += cy; x += cx; y += cy; }
            fh_ev_cubic(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(x1), fh_svg_ty(y1),
                        fh_svg_tx(x2), fh_svg_ty(y2), fh_svg_tx(x), fh_svg_ty(y), 0);
            last_cx = x2; last_cy = y2;
            cx = x; cy = y;
            last_cmd = ucmd;
        } else if (ucmd == 'S') {
            double x2, y2, x, y;
            if (!fh_svg_next_num(&p, &x2) || !fh_svg_next_num(&p, &y2) ||
                !fh_svg_next_num(&p, &x) || !fh_svg_next_num(&p, &y)) break;
            if (rel) { x2 += cx; y2 += cy; x += cx; y += cy; }
            double x1 = (last_cmd == 'C' || last_cmd == 'S') ? (2.0 * cx - last_cx) : cx;
            double y1 = (last_cmd == 'C' || last_cmd == 'S') ? (2.0 * cy - last_cy) : cy;
            fh_ev_cubic(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(x1), fh_svg_ty(y1),
                        fh_svg_tx(x2), fh_svg_ty(y2), fh_svg_tx(x), fh_svg_ty(y), 0);
            last_cx = x2; last_cy = y2;
            cx = x; cy = y;
            last_cmd = ucmd;
        } else if (ucmd == 'Q') {
            double x1, y1, x, y;
            if (!fh_svg_next_num(&p, &x1) || !fh_svg_next_num(&p, &y1) ||
                !fh_svg_next_num(&p, &x) || !fh_svg_next_num(&p, &y)) break;
            if (rel) { x1 += cx; y1 += cy; x += cx; y += cy; }
            fh_ev_quad(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(x1), fh_svg_ty(y1),
                       fh_svg_tx(x), fh_svg_ty(y), 0);
            last_cx = x1; last_cy = y1;
            cx = x; cy = y;
            last_cmd = ucmd;
        } else if (ucmd == 'T') {
            double x, y;
            if (!fh_svg_next_num(&p, &x) || !fh_svg_next_num(&p, &y)) break;
            if (rel) { x += cx; y += cy; }
            double x1 = (last_cmd == 'Q' || last_cmd == 'T') ? (2.0 * cx - last_cx) : cx;
            double y1 = (last_cmd == 'Q' || last_cmd == 'T') ? (2.0 * cy - last_cy) : cy;
            fh_ev_quad(&ev, fh_svg_tx(cx), fh_svg_ty(cy), fh_svg_tx(x1), fh_svg_ty(y1),
                       fh_svg_tx(x), fh_svg_ty(y), 0);
            last_cx = x1; last_cy = y1;
            cx = x; cy = y;
            last_cmd = ucmd;
        } else {
            break;
        }
    }
    free(dstr);

    int32_t segs = (int32_t)ev.len;
    if (ev.len == 0U) {
        free(ev.items);
        return 0;
    }

    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(g_svg_cw, g_svg_ch, &cx0, &cy0, &cx1, &cy1);
    FhCanvas *fb = fh_fb_find(g_svg_px_h, g_svg_cw, g_svg_ch);

    double minx = ev.items[0].x0, maxx = minx;
    double miny = ev.items[0].y0, maxy = miny;
    for (size_t i = 0; i < ev.len; i++) {
        if (ev.items[i].x0 < minx) minx = ev.items[i].x0;
        if (ev.items[i].x1 < minx) minx = ev.items[i].x1;
        if (ev.items[i].x0 > maxx) maxx = ev.items[i].x0;
        if (ev.items[i].x1 > maxx) maxx = ev.items[i].x1;
        if (ev.items[i].y0 < miny) miny = ev.items[i].y0;
        if (ev.items[i].y1 < miny) miny = ev.items[i].y1;
        if (ev.items[i].y0 > maxy) maxy = ev.items[i].y0;
        if (ev.items[i].y1 > maxy) maxy = ev.items[i].y1;
    }

    /* Fill pass */
    uint32_t fa = (uint32_t)fill_rgba & 255U;
    if (fa > 0U) {
        uint32_t fr = ((uint32_t)fill_rgba >> 24) & 255U;
        uint32_t fg = ((uint32_t)fill_rgba >> 16) & 255U;
        uint32_t fb_c = ((uint32_t)fill_rgba >> 8) & 255U;
        int32_t x0 = (int32_t)floor(minx); if (x0 < cx0) x0 = cx0;
        int32_t x1 = (int32_t)ceil(maxx) + 1; if (x1 > cx1) x1 = cx1;
        int32_t y0 = (int32_t)floor(miny); if (y0 < cy0) y0 = cy0;
        int32_t y1 = (int32_t)ceil(maxy) + 1; if (y1 > cy1) y1 = cy1;
        if (x0 < x1 && y0 < y1) {
            int32_t bw = x1 - x0;
            uint16_t *cov = (uint16_t *)malloc((size_t)bw * sizeof(uint16_t));
            size_t ccap = ev.len < 2048U ? ev.len : 2048U;
            FhCross *cross = (FhCross *)malloc(ccap * sizeof(FhCross));
            if (cov && cross) {
                for (int32_t y = y0; y < y1; y++) {
                    fh_raster_row_cov(&ev, y, x0, bw, fill_rule != 0 ? 1 : 0, cov, cross, ccap);
                    for (int32_t c = 0; c < bw; c++) {
                        uint16_t v = cov[c];
                        if (v) fh_blend_cov_px(fb, g_svg_px_h, g_svg_cw, x0 + c, y, fr, fg, fb_c, fa, v >= 255U ? 255U : v);
                    }
                }
            }
            free(cov);
            free(cross);
        }
    }

    /* Stroke pass (AA round-capped segments with max-coverage buffer to avoid double-alpha joins) */
    uint32_t sta = (uint32_t)stroke_rgba & 255U;
    if (sta > 0U) {
        uint32_t str = ((uint32_t)stroke_rgba >> 24) & 255U;
        uint32_t stg = ((uint32_t)stroke_rgba >> 16) & 255U;
        uint32_t stb = ((uint32_t)stroke_rgba >> 8) & 255U;
        double sw = stroke_w_q8 > 0 ? ((double)stroke_w_q8 / 256.0) : 1.0;
        double avg_scale = (g_svg_sx + g_svg_sy) * 0.5;
        if (avg_scale > 0.0) sw *= avg_scale;
        if (sw < 0.5) sw = 0.5;
        double hw = sw * 0.5;
        int32_t pad = (int32_t)ceil(hw + 1.5);
        int32_t x0 = (int32_t)floor(minx) - pad; if (x0 < cx0) x0 = cx0;
        int32_t x1 = (int32_t)ceil(maxx) + pad; if (x1 > cx1) x1 = cx1;
        int32_t y0 = (int32_t)floor(miny) - pad; if (y0 < cy0) y0 = cy0;
        int32_t y1 = (int32_t)ceil(maxy) + pad; if (y1 > cy1) y1 = cy1;
        if (x0 < x1 && y0 < y1) {
            int32_t bw = x1 - x0;
            int32_t bh = y1 - y0;
            uint64_t area = (uint64_t)bw * (uint64_t)bh;
            uint8_t *scov = area <= 4194304ULL ? (uint8_t *)calloc((size_t)area, 1U) : NULL;
            for (size_t i = 0; i < ev.len; i++) {
                const FhEdge *e = &ev.items[i];
                double ex0 = e->x0 < e->x1 ? e->x0 : e->x1;
                double ex1 = e->x0 > e->x1 ? e->x0 : e->x1;
                double ey0 = e->y0 < e->y1 ? e->y0 : e->y1;
                double ey1 = e->y0 > e->y1 ? e->y0 : e->y1;
                int32_t sx0 = (int32_t)floor(ex0) - pad; if (sx0 < x0) sx0 = x0;
                int32_t sx1 = (int32_t)ceil(ex1) + pad; if (sx1 > x1) sx1 = x1;
                int32_t sy0 = (int32_t)floor(ey0) - pad; if (sy0 < y0) sy0 = y0;
                int32_t sy1 = (int32_t)ceil(ey1) + pad; if (sy1 > y1) sy1 = y1;
                for (int32_t y = sy0; y < sy1; y++) {
                    double py = (double)y + 0.5;
                    for (int32_t x = sx0; x < sx1; x++) {
                        double d = fh_seg_dist((double)x + 0.5, py, e->x0, e->y0, e->x1, e->y1);
                        double cov = hw + 0.5 - d;
                        if (cov > 0.0) {
                            uint8_t c8 = cov >= 1.0 ? 255U : (uint8_t)(cov * 255.0 + 0.5);
                            if (scov) {
                                size_t idx = (size_t)(y - y0) * (size_t)bw + (size_t)(x - x0);
                                if (c8 > scov[idx]) scov[idx] = c8;
                            } else {
                                fh_blend_cov_px(fb, g_svg_px_h, g_svg_cw, x, y, str, stg, stb, sta, c8);
                            }
                        }
                    }
                }
            }
            if (scov) {
                for (int32_t r = 0; r < bh; r++) {
                    const uint8_t *srow = scov + (size_t)r * (size_t)bw;
                    for (int32_t c = 0; c < bw; c++) {
                        if (srow[c]) fh_blend_cov_px(fb, g_svg_px_h, g_svg_cw, x0 + c, y0 + r, str, stg, stb, sta, srow[c]);
                    }
                }
                free(scov);
            }
        }
    }

    free(ev.items);
    return segs;
}

/* ============================================================================
 * Box Shadow & Linear Gradient Fast C11 Rasterizers
 * ============================================================================
 */

int32_t folio_px_set_shadow_params(int32_t ox, int32_t oy, int32_t blur, int32_t spread) {
    g_sh_ox = ox;
    g_sh_oy = oy;
    g_sh_blur = blur < 0 ? 0 : (blur > 128 ? 128 : blur);
    g_sh_spread = spread < -64 ? -64 : (spread > 64 ? 64 : spread);
    return 0;
}

static double fh_sd_round_box(double px, double py, double hx, double hy, double r) {
    double qx = fabs(px) - hx + r;
    double qy = fabs(py) - hy + r;
    double ox = qx > 0.0 ? qx : 0.0;
    double oy = qy > 0.0 ? qy : 0.0;
    double inside = qx > qy ? qx : qy;
    if (inside > 0.0) inside = 0.0;
    return sqrt(ox * ox + oy * oy) + inside - r;
}

static uint32_t fh_div255_fast(uint32_t v) {
    return ((v + 128U) * 257U) >> 16;
}

static void fh_sh_blend_span_solid(FhCanvas *fb, int32_t px_h, int32_t w,
                                   int32_t py, int32_t x0, int32_t x1,
                                   uint32_t sr, uint32_t sg, uint32_t sb, uint32_t ea) {
    if (ea == 0U || x0 >= x1) return;
    uint32_t pr = fh_div255_fast(sr * ea);
    uint32_t pg = fh_div255_fast(sg * ea);
    uint32_t pb = fh_div255_fast(sb * ea);
    uint32_t inv = 255U - ea;
    if (fb) {
        uint32_t *row = fb->pix + (size_t)py * (size_t)w;
        for (int32_t px = x0; px < x1; px++) {
            uint32_t d = row[px];
            uint32_t dr = d & 255U;
            uint32_t dg = (d >> 8) & 255U;
            uint32_t db = (d >> 16) & 255U;
            uint32_t da = (d >> 24) & 255U;
            uint32_t or_ = pr + fh_div255_fast(dr * inv);
            uint32_t og  = pg + fh_div255_fast(dg * inv);
            uint32_t ob  = pb + fh_div255_fast(db * inv);
            uint32_t oa  = ea + fh_div255_fast(da * inv);
            if (or_ > 255U) or_ = 255U;
            if (og > 255U) og = 255U;
            if (ob > 255U) ob = 255U;
            if (oa > 255U) oa = 255U;
            row[px] = or_ | (og << 8) | (ob << 16) | (oa << 24);
        }
    } else {
        for (int32_t px = x0; px < x1; px++) {
            uint32_t dst = (uint32_t)r4_get32(px_h, py * w + px);
            (void)r4_set32(px_h, py * w + px, (int32_t)fh_blend_premul_u32(dst, pr, pg, pb, ea));
        }
    }
}

static void fh_sh_blend_px_fast(FhCanvas *fb, int32_t px_h, int32_t w,
                                int32_t px, int32_t py,
                                uint32_t sr, uint32_t sg, uint32_t sb, uint32_t ea) {
    if (ea == 0U) return;
    uint32_t pr = fh_div255_fast(sr * ea);
    uint32_t pg = fh_div255_fast(sg * ea);
    uint32_t pb = fh_div255_fast(sb * ea);
    uint32_t inv = 255U - ea;
    int32_t idx = py * w + px;
    if (fb) {
        uint32_t d = fb->pix[idx];
        uint32_t dr = d & 255U;
        uint32_t dg = (d >> 8) & 255U;
        uint32_t db = (d >> 16) & 255U;
        uint32_t da = (d >> 24) & 255U;
        uint32_t or_ = pr + fh_div255_fast(dr * inv);
        uint32_t og  = pg + fh_div255_fast(dg * inv);
        uint32_t ob  = pb + fh_div255_fast(db * inv);
        uint32_t oa  = ea + fh_div255_fast(da * inv);
        if (or_ > 255U) or_ = 255U;
        if (og > 255U) og = 255U;
        if (ob > 255U) ob = 255U;
        if (oa > 255U) oa = 255U;
        fb->pix[idx] = or_ | (og << 8) | (ob << 16) | (oa << 24);
    } else {
        uint32_t dst = (uint32_t)r4_get32(px_h, idx);
        (void)r4_set32(px_h, idx, (int32_t)fh_blend_premul_u32(dst, pr, pg, pb, ea));
    }
}

static uint32_t fh_sh_cov_ea(double d, double blur_d, double inv_b, uint32_t eff_sa) {
    if (d >= blur_d) return 0U;
    double cov = 1.0;
    if (d > 0.0) {
        double t = 1.0 - d * inv_b;
        cov = t * t;
    }
    uint32_t c255 = (uint32_t)(cov * 255.0 + 0.5);
    if (c255 > 255U) c255 = 255U;
    return fh_div255_fast(eff_sa * c255);
}

/* Draws outer perimeter band only with 1D flat spans and corner-only sqrt. */
int32_t folio_px_draw_shadow(int32_t px_h, int32_t wh_pack, int32_t x, int32_t y,
                             int32_t rw, int32_t rh, int32_t rad_in, int32_t rgba) {
    int32_t w = wh_pack & 0xFFFF;
    int32_t h = (int32_t)(((uint32_t)wh_pack >> 16) & 0xFFFFU);
    if (px_h <= 0 || w <= 0 || h <= 0 || rw <= 0 || rh <= 0) return 0;
    uint32_t sr = ((uint32_t)rgba >> 24) & 255U;
    uint32_t sg = ((uint32_t)rgba >> 16) & 255U;
    uint32_t sb = ((uint32_t)rgba >> 8) & 255U;
    uint32_t sa = (uint32_t)rgba & 255U;
    if (sa == 0U || g_alpha == 0U) return 0;

    int32_t sx = x + g_sh_ox - g_sh_spread;
    int32_t sy = y + g_sh_oy - g_sh_spread;
    int32_t sw = rw + g_sh_spread * 2;
    int32_t sh = rh + g_sh_spread * 2;
    if (sw <= 0 || sh <= 0) return 0;

    int32_t blur = g_sh_blur;
    int32_t rad = rad_in < 0 ? 0 : rad_in;
    int32_t max_r = (sw < sh ? sw : sh) / 2;
    if (rad > max_r) rad = max_r;

    if (blur == 0) {
        return folio_px_fill_round_rect(px_h, wh_pack, sx, sy, sw, sh, rad, rgba);
    }

    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(w, h, &cx0, &cy0, &cx1, &cy1);
    int32_t bx0 = sx - blur;
    int32_t by0 = sy - blur;
    int32_t bx1 = sx + sw + blur;
    int32_t by1 = sy + sh + blur;
    if (bx0 < cx0) bx0 = cx0;
    if (by0 < cy0) by0 = cy0;
    if (bx1 > cx1) bx1 = cx1;
    if (by1 > cy1) by1 = cy1;
    if (bx0 >= bx1 || by0 >= by1) return 0;

    /* Skip opaque interior of the caster box (covered shortly after by box fill). */
    int32_t irad = rad_in < 0 ? 0 : rad_in;
    int32_t imax = (rw < rh ? rw : rh) / 2;
    if (irad > imax) irad = imax;
    int32_t skip_x0 = x + irad;
    int32_t skip_x1 = x + rw - irad;
    int32_t skip_y0 = y + irad;
    int32_t skip_y1 = y + rh - irad;

    uint32_t eff_sa = (g_alpha < 255U) ? fh_div255_fast(sa * g_alpha) : sa;
    if (eff_sa == 0U) return 0;

    double half_w = (double)sw * 0.5;
    double half_h = (double)sh * 0.5;
    double mid_x = (double)sx + half_w;
    double mid_y = (double)sy + half_h;
    double r_f = (double)rad;
    double in_hx = half_w - r_f;
    double in_hy = half_h - r_f;
    double blur_d = (double)blur;
    double inv_b = 1.0 / blur_d;
    int32_t flat_x0 = sx + rad;
    int32_t flat_x1 = sx + sw - rad;
    FhCanvas *fb = fh_fb_find(px_h, w, h);

    for (int32_t py = by0; py < by1; py++) {
        double qy = fabs((double)py + 0.5 - mid_y) - in_hy;
        int row_skip = (py >= skip_y0 && py < skip_y1 && skip_x0 < skip_x1);
        int32_t segs[4];
        int nseg = 0;
        if (row_skip && bx0 < skip_x1 && bx1 > skip_x0) {
            if (bx0 < skip_x0) { segs[nseg++] = bx0; segs[nseg++] = skip_x0; }
            if (skip_x1 < bx1) { segs[nseg++] = skip_x1; segs[nseg++] = bx1; }
        } else {
            segs[nseg++] = bx0;
            segs[nseg++] = bx1;
        }
        uint32_t flat_ea = fh_sh_cov_ea(qy - r_f, blur_d, inv_b, eff_sa);
        for (int s = 0; s < nseg; s += 2) {
            int32_t ax = segs[s];
            int32_t bx = segs[s + 1];
            /* Left edge / corner */
            int32_t lx1 = bx < flat_x0 ? bx : flat_x0;
            if (ax < lx1) {
                if (qy <= 0.0) {
                    for (int32_t px = ax; px < lx1; px++) {
                        double qx = fabs((double)px + 0.5 - mid_x) - in_hx;
                        uint32_t ea = fh_sh_cov_ea(qx - r_f, blur_d, inv_b, eff_sa);
                        if (ea) fh_sh_blend_px_fast(fb, px_h, w, px, py, sr, sg, sb, ea);
                    }
                } else {
                    for (int32_t px = ax; px < lx1; px++) {
                        double qx = fabs((double)px + 0.5 - mid_x) - in_hx;
                        double d = sqrt(qx * qx + qy * qy) - r_f;
                        uint32_t ea = fh_sh_cov_ea(d, blur_d, inv_b, eff_sa);
                        if (ea) fh_sh_blend_px_fast(fb, px_h, w, px, py, sr, sg, sb, ea);
                    }
                }
            }
            /* Center flat horizontal span (constant distance) */
            int32_t mx0 = ax > flat_x0 ? ax : flat_x0;
            int32_t mx1 = bx < flat_x1 ? bx : flat_x1;
            if (mx0 < mx1 && flat_ea > 0U) {
                fh_sh_blend_span_solid(fb, px_h, w, py, mx0, mx1, sr, sg, sb, flat_ea);
            }
            /* Right edge / corner */
            int32_t rx0 = ax > flat_x1 ? ax : flat_x1;
            if (rx0 < bx) {
                if (qy <= 0.0) {
                    for (int32_t px = rx0; px < bx; px++) {
                        double qx = fabs((double)px + 0.5 - mid_x) - in_hx;
                        uint32_t ea = fh_sh_cov_ea(qx - r_f, blur_d, inv_b, eff_sa);
                        if (ea) fh_sh_blend_px_fast(fb, px_h, w, px, py, sr, sg, sb, ea);
                    }
                } else {
                    for (int32_t px = rx0; px < bx; px++) {
                        double qx = fabs((double)px + 0.5 - mid_x) - in_hx;
                        double d = sqrt(qx * qx + qy * qy) - r_f;
                        uint32_t ea = fh_sh_cov_ea(d, blur_d, inv_b, eff_sa);
                        if (ea) fh_sh_blend_px_fast(fb, px_h, w, px, py, sr, sg, sb, ea);
                    }
                }
            }
        }
    }
    return 0;
}

int32_t folio_px_set_grad_dir(int32_t angle_deg, int32_t rad) {
    g_grad_angle = angle_deg;
    g_grad_rad = rad < 0 ? 0 : rad;
    return 0;
}

int32_t folio_px_fill_grad(int32_t px_h, int32_t wh_pack, int32_t x, int32_t y,
                           int32_t rw, int32_t rh, int32_t c0_rgba, int32_t c1_rgba) {
    int32_t w = wh_pack & 0xFFFF;
    int32_t h = (int32_t)(((uint32_t)wh_pack >> 16) & 0xFFFFU);
    if (px_h <= 0 || w <= 0 || h <= 0 || rw <= 0 || rh <= 0 || g_alpha == 0U) return 0;

    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(w, h, &cx0, &cy0, &cx1, &cy1);
    int32_t x0 = x < cx0 ? cx0 : x;
    int32_t y0 = y < cy0 ? cy0 : y;
    int32_t x1 = (x + rw) > cx1 ? cx1 : (x + rw);
    int32_t y1 = (y + rh) > cy1 ? cy1 : (y + rh);
    if (x0 >= x1 || y0 >= y1) return 0;

    int32_t rad = g_grad_rad;
    int32_t max_r = (rw < rh ? rw : rh) / 2;
    if (rad > max_r) rad = max_r;

    double a_rad = (double)g_grad_angle * 3.14159265358979323846 / 180.0;
    /* CSS linear-gradient: 0deg = bottom->top, 90deg = left->right, 180deg = top->bottom */
    double dir_x = sin(a_rad);
    double dir_y = -cos(a_rad);
    double hw = (double)rw * 0.5;
    double hh = (double)rh * 0.5;
    double mx = (double)x + hw;
    double my = (double)y + hh;
    double half_len = fabs(dir_x) * hw + fabs(dir_y) * hh;
    if (half_len < 1e-6) half_len = 1.0;
    double inv_span = 0.5 / half_len;

    uint32_t r0 = ((uint32_t)c0_rgba >> 24) & 255U;
    uint32_t g0 = ((uint32_t)c0_rgba >> 16) & 255U;
    uint32_t b0 = ((uint32_t)c0_rgba >> 8) & 255U;
    uint32_t a0 = (uint32_t)c0_rgba & 255U;
    uint32_t r1 = ((uint32_t)c1_rgba >> 24) & 255U;
    uint32_t g1 = ((uint32_t)c1_rgba >> 16) & 255U;
    uint32_t b1 = ((uint32_t)c1_rgba >> 8) & 255U;
    uint32_t a1 = (uint32_t)c1_rgba & 255U;

    FhCanvas *fb = fh_fb_find(px_h, w, h);
    for (int32_t py = y0; py < y1; py++) {
        double ry = (double)py + 0.5 - my;
        int near_y = (rad > 0 && (py < y + rad || py >= y + rh - rad));
        for (int32_t px = x0; px < x1; px++) {
            double rx = (double)px + 0.5 - mx;
            uint32_t cov255 = 255U;
            if (near_y && (px < x + rad || px >= x + rw - rad)) {
                double d = fh_sd_round_box(rx, ry, hw, hh, (double)rad);
                double cov = 0.5 - d;
                if (cov <= 0.0) continue;
                cov255 = cov >= 1.0 ? 255U : (uint32_t)(cov * 255.0 + 0.5);
            }
            double t = (rx * dir_x + ry * dir_y) * inv_span + 0.5;
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;
            uint32_t cr = (uint32_t)((double)r0 + ((double)r1 - (double)r0) * t + 0.5);
            uint32_t cg = (uint32_t)((double)g0 + ((double)g1 - (double)g0) * t + 0.5);
            uint32_t cb = (uint32_t)((double)b0 + ((double)b1 - (double)b0) * t + 0.5);
            uint32_t ca = (uint32_t)((double)a0 + ((double)a1 - (double)a0) * t + 0.5);
            fh_blend_cov_px(fb, px_h, w, px, py, cr, cg, cb, ca, cov255);
        }
    }
    return 0;
}

/* ============================================================================
 * Native GUI Framebuffer Blit (via Runelle runtime-stage4-gui.c)
 * ============================================================================
 */

extern int32_t r4_gui_fill_rect(int32_t win_h, int32_t x, int32_t y, int32_t w, int32_t h, int32_t rgba);

int32_t folio_gui_blit_fb(int32_t win_h, int32_t px_h, int32_t dw, int32_t dh) {
    if (win_h <= 0 || px_h <= 0 || dw <= 0 || dh <= 0) return -1;
    FhCanvas *fb = fh_fb_find(px_h, dw, dh);
    for (int32_t y = 0; y < dh; y++) {
        int32_t row = y * dw;
        int32_t x = 0;
        while (x < dw) {
            uint32_t p = fb ? fb->pix[row + x] : (uint32_t)r4_get32(px_h, row + x);
            int32_t run_end = x + 1;
            while (run_end < dw) {
                uint32_t p2 = fb ? fb->pix[row + run_end] : (uint32_t)r4_get32(px_h, row + run_end);
                if (p2 != p) break;
                run_end++;
            }
            uint32_t r = p & 255U;
            uint32_t g = (p >> 8) & 255U;
            uint32_t b = (p >> 16) & 255U;
            uint32_t a = (p >> 24) & 255U;
            int32_t rgba = (int32_t)((r << 24) | (g << 16) | (b << 8) | a);
            (void)r4_gui_fill_rect(win_h, x, y, run_end - x, 1, rgba);
            x = run_end;
        }
    }
    return 0;
}

/* ============================================================================
 * Portable C11 Image Decoder Pool (PNG w/ zlib inflate, GIF87a/89a, BMP)
 * ============================================================================
 */

#define FH_IMG_MAX_SLOTS 256
#define FH_IMG_MAX_DIM   4096
#define FH_IMG_MAX_PIX   16777216U

typedef struct {
    int32_t active;
    int32_t w;
    int32_t h;
    uint32_t *pix; /* premultiplied LE [R,G,B,A] */
} FhImgSlot;

static FhImgSlot g_imgs[FH_IMG_MAX_SLOTS];

static int32_t fh_img_store(int32_t w, int32_t h, uint32_t *pix) {
    if (w <= 0 || h <= 0 || !pix) { free(pix); return 0; }
    for (int i = 0; i < FH_IMG_MAX_SLOTS; i++) {
        if (!g_imgs[i].active) {
            g_imgs[i].active = 1;
            g_imgs[i].w = w;
            g_imgs[i].h = h;
            g_imgs[i].pix = pix;
            return i + 1;
        }
    }
    free(pix);
    return 0;
}

static uint32_t fh_img_premul(uint32_t r, uint32_t g, uint32_t b, uint32_t a) {
    if (a == 255U) return fh_pack_px(r, g, b, 255U);
    if (a == 0U) return 0U;
    return fh_pack_px((r * a + 127U) / 255U, (g * a + 127U) / 255U, (b * a + 127U) / 255U, a);
}

static uint16_t fh_u16le(const uint8_t *p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

static uint32_t fh_u32le(const uint8_t *p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

/* --- RFC 1950 / 1951 Zlib Inflate --- */

typedef struct {
    const uint8_t *src;
    size_t len;
    size_t pos;
    uint32_t bbuf;
    int bcnt;
} FhBitRdr;

static int fh_br_fill(FhBitRdr *br, int n) {
    while (br->bcnt < n) {
        if (br->pos >= br->len) return 0;
        br->bbuf |= (uint32_t)br->src[br->pos++] << br->bcnt;
        br->bcnt += 8;
    }
    return 1;
}

static uint32_t fh_br_read(FhBitRdr *br, int n, int *ok) {
    if (n == 0) return 0U;
    if (!fh_br_fill(br, n)) { *ok = 0; return 0U; }
    uint32_t v = br->bbuf & ((1U << n) - 1U);
    br->bbuf >>= n;
    br->bcnt -= n;
    return v;
}

static void fh_br_align(FhBitRdr *br) {
    int drop = br->bcnt & 7;
    br->bbuf >>= drop;
    br->bcnt -= drop;
}

#define FH_HUFF_MAXBITS 15
typedef struct {
    int count[FH_HUFF_MAXBITS + 1];
    int sym[320];
} FhHuff;

static int fh_huff_build(FhHuff *h, const int *lengths, int nsyms) {
    memset(h->count, 0, sizeof(h->count));
    for (int i = 0; i < nsyms; i++) {
        int l = lengths[i];
        if (l < 0 || l > FH_HUFF_MAXBITS) return 0;
        h->count[l]++;
    }
    if (h->count[0] == nsyms) return 1;
    int left = 1;
    for (int b = 1; b <= FH_HUFF_MAXBITS; b++) {
        left <<= 1;
        left -= h->count[b];
        if (left < 0) return 0;
    }
    int offs[FH_HUFF_MAXBITS + 1];
    offs[1] = 0;
    for (int b = 1; b < FH_HUFF_MAXBITS; b++) offs[b + 1] = offs[b] + h->count[b];
    for (int s = 0; s < nsyms; s++) {
        int l = lengths[s];
        if (l > 0) h->sym[offs[l]++] = s;
    }
    return 1;
}

static int fh_huff_decode(FhBitRdr *br, const FhHuff *h, int *ok) {
    int code = 0, first = 0, index = 0;
    for (int len = 1; len <= FH_HUFF_MAXBITS; len++) {
        if (!fh_br_fill(br, 1)) { *ok = 0; return -1; }
        code |= (int)(br->bbuf & 1U);
        br->bbuf >>= 1;
        br->bcnt -= 1;
        int cnt = h->count[len];
        if (code - cnt < first) {
            return h->sym[index + (code - first)];
        }
        index += cnt;
        first += cnt;
        first <<= 1;
        code <<= 1;
    }
    *ok = 0;
    return -1;
}

static int fh_out_push(uint8_t **out, size_t *len, size_t *cap, uint8_t b, size_t max_out) {
    if (*len >= max_out) return 0;
    if (*len >= *cap) {
        size_t ncap = (*cap == 0) ? 4096U : (*cap * 2U);
        if (ncap > max_out) ncap = max_out;
        if (ncap <= *len) return 0;
        uint8_t *nb = (uint8_t *)realloc(*out, ncap);
        if (!nb) return 0;
        *out = nb;
        *cap = ncap;
    }
    (*out)[(*len)++] = b;
    return 1;
}

static uint8_t *fh_zlib_inflate(const uint8_t *data, size_t dlen, size_t max_out, size_t *out_len) {
    static const int len_base[29] = {
        3,4,5,6,7,8,9,10,11,13,15,17,19,23,27,31,35,43,51,59,67,83,99,115,131,163,195,227,258
    };
    static const int len_ext[29] = {
        0,0,0,0,0,0,0,0,1,1,1,1,2,2,2,2,3,3,3,3,4,4,4,4,5,5,5,5,0
    };
    static const int dist_base[30] = {
        1,2,3,4,5,7,9,13,17,25,33,49,65,97,129,193,257,385,513,769,1025,1537,
        2049,3073,4097,6145,8193,12289,16385,24577
    };
    static const int dist_ext[30] = {
        0,0,0,0,1,1,2,2,3,3,4,4,5,5,6,6,7,7,8,8,9,9,10,10,11,11,12,12,13,13
    };
    static const int cl_order[19] = {
        16,17,18,0,8,7,9,6,10,5,11,4,12,3,13,2,14,1,15
    };

    if (!data || dlen < 6U || max_out == 0U) return NULL;
    uint8_t cmf = data[0], flg = data[1];
    if ((cmf & 0x0FU) != 8U || (cmf >> 4) > 7U) return NULL;
    if ((((uint32_t)cmf << 8) + (uint32_t)flg) % 31U != 0U) return NULL;
    if (flg & 0x20U) return NULL; /* preset dictionary unsupported */

    FhBitRdr br;
    br.src = data + 2U;
    br.len = dlen - 2U;
    br.pos = 0U;
    br.bbuf = 0U;
    br.bcnt = 0;

    uint8_t *out = NULL;
    size_t len = 0U, cap = 0U;
    int bfinal = 0, ok = 1;

    while (!bfinal && ok) {
        bfinal = (int)fh_br_read(&br, 1, &ok);
        uint32_t btype = fh_br_read(&br, 2, &ok);
        if (!ok) break;
        if (btype == 0U) {
            fh_br_align(&br);
            if (br.pos + 4U > br.len) { ok = 0; break; }
            uint16_t slen = fh_u16le(br.src + br.pos);
            uint16_t nlen = fh_u16le(br.src + br.pos + 2U);
            br.pos += 4U;
            if ((uint16_t)(slen ^ 0xFFFFU) != nlen || br.pos + slen > br.len) { ok = 0; break; }
            if (len + slen > max_out) { ok = 0; break; }
            if (len + slen > cap) {
                size_t ncap = cap ? cap : 4096U;
                while (ncap < len + slen) ncap *= 2U;
                if (ncap > max_out) ncap = max_out;
                uint8_t *nb = (uint8_t *)realloc(out, ncap);
                if (!nb) { ok = 0; break; }
                out = nb; cap = ncap;
            }
            if (slen > 0U) memcpy(out + len, br.src + br.pos, slen);
            len += slen;
            br.pos += slen;
        } else if (btype == 1U || btype == 2U) {
            FhHuff lit_h, dist_h;
            if (btype == 1U) {
                int ll[288], dl[32];
                for (int i = 0; i <= 143; i++) ll[i] = 8;
                for (int i = 144; i <= 255; i++) ll[i] = 9;
                for (int i = 256; i <= 279; i++) ll[i] = 7;
                for (int i = 280; i <= 287; i++) ll[i] = 8;
                for (int i = 0; i < 32; i++) dl[i] = 5;
                if (!fh_huff_build(&lit_h, ll, 288) || !fh_huff_build(&dist_h, dl, 32)) { ok = 0; break; }
            } else {
                int hlit = (int)fh_br_read(&br, 5, &ok) + 257;
                int hdist = (int)fh_br_read(&br, 5, &ok) + 1;
                int hclen = (int)fh_br_read(&br, 4, &ok) + 4;
                if (!ok || hlit > 286 || hdist > 30) { ok = 0; break; }
                int cl[19];
                memset(cl, 0, sizeof(cl));
                for (int i = 0; i < hclen; i++) cl[cl_order[i]] = (int)fh_br_read(&br, 3, &ok);
                FhHuff cl_h;
                if (!ok || !fh_huff_build(&cl_h, cl, 19)) { ok = 0; break; }
                int lens[320];
                memset(lens, 0, sizeof(lens));
                int total_syms = hlit + hdist;
                int idx = 0;
                while (idx < total_syms && ok) {
                    int sym = fh_huff_decode(&br, &cl_h, &ok);
                    if (!ok) break;
                    if (sym < 16) {
                        lens[idx++] = sym;
                    } else if (sym == 16) {
                        if (idx == 0) { ok = 0; break; }
                        int rep = (int)fh_br_read(&br, 2, &ok) + 3;
                        int prev = lens[idx - 1];
                        if (idx + rep > total_syms) { ok = 0; break; }
                        for (int r = 0; r < rep; r++) lens[idx++] = prev;
                    } else if (sym == 17) {
                        int rep = (int)fh_br_read(&br, 3, &ok) + 3;
                        if (idx + rep > total_syms) { ok = 0; break; }
                        for (int r = 0; r < rep; r++) lens[idx++] = 0;
                    } else if (sym == 18) {
                        int rep = (int)fh_br_read(&br, 7, &ok) + 11;
                        if (idx + rep > total_syms) { ok = 0; break; }
                        for (int r = 0; r < rep; r++) lens[idx++] = 0;
                    } else {
                        ok = 0; break;
                    }
                }
                if (!ok || !fh_huff_build(&lit_h, lens, hlit) || !fh_huff_build(&dist_h, lens + hlit, hdist)) {
                    ok = 0; break;
                }
            }
            for (;;) {
                int sym = fh_huff_decode(&br, &lit_h, &ok);
                if (!ok) break;
                if (sym < 256) {
                    if (!fh_out_push(&out, &len, &cap, (uint8_t)sym, max_out)) { ok = 0; break; }
                } else if (sym == 256) {
                    break;
                } else if (sym <= 285) {
                    int li = sym - 257;
                    int mlen = len_base[li] + (int)fh_br_read(&br, len_ext[li], &ok);
                    int dsym = fh_huff_decode(&br, &dist_h, &ok);
                    if (!ok || dsym < 0 || dsym >= 30) { ok = 0; break; }
                    size_t dist = (size_t)dist_base[dsym] + (size_t)fh_br_read(&br, dist_ext[dsym], &ok);
                    if (!ok || dist == 0U || dist > len || len + (size_t)mlen > max_out) { ok = 0; break; }
                    for (int k = 0; k < mlen; k++) {
                        uint8_t b = out[len - dist];
                        if (!fh_out_push(&out, &len, &cap, b, max_out)) { ok = 0; break; }
                    }
                    if (!ok) break;
                } else {
                    ok = 0; break;
                }
            }
        } else {
            ok = 0;
        }
    }
    if (!ok) { free(out); return NULL; }
    *out_len = len;
    return out;
}

static uint8_t fh_paeth(uint8_t a, uint8_t b, uint8_t c) {
    int ia = (int)a, ib = (int)b, ic = (int)c;
    int p = ia + ib - ic;
    int pa = abs(p - ia), pb = abs(p - ib), pc = abs(p - ic);
    if (pa <= pb && pa <= pc) return a;
    if (pb <= pc) return b;
    return c;
}

static void fh_png_unfilter_row(uint8_t ftype, uint8_t *row, const uint8_t *prev, size_t rbytes, size_t bpp) {
    if (ftype == 1U) {
        for (size_t i = bpp; i < rbytes; i++) row[i] = (uint8_t)(row[i] + row[i - bpp]);
    } else if (ftype == 2U) {
        if (prev) {
            for (size_t i = 0; i < rbytes; i++) row[i] = (uint8_t)(row[i] + prev[i]);
        }
    } else if (ftype == 3U) {
        for (size_t i = 0; i < rbytes; i++) {
            uint32_t a = (i >= bpp) ? row[i - bpp] : 0U;
            uint32_t b = prev ? prev[i] : 0U;
            row[i] = (uint8_t)(row[i] + ((a + b) >> 1));
        }
    } else if (ftype == 4U) {
        for (size_t i = 0; i < rbytes; i++) {
            uint8_t a = (i >= bpp) ? row[i - bpp] : 0U;
            uint8_t b = prev ? prev[i] : 0U;
            uint8_t c = (prev && i >= bpp) ? prev[i - bpp] : 0U;
            row[i] = (uint8_t)(row[i] + fh_paeth(a, b, c));
        }
    }
}

static uint32_t fh_png_sample(const uint8_t *row, int x, uint8_t depth, int ch_cnt, int ch_idx,
                              int has_trns_val, uint16_t trns_r, uint16_t trns_g, uint16_t trns_b,
                              const uint8_t *plte, size_t plte_n, const uint8_t *trns, size_t trns_n,
                              uint8_t ctype) {
    (void)ch_idx;
    uint32_t r = 0, g = 0, b = 0, a = 255U;
    if (ctype == 3U) {
        uint32_t idx = 0U;
        if (depth == 8U) idx = row[x];
        else if (depth == 4U) idx = (row[x >> 1] >> ((x & 1) ? 0 : 4)) & 15U;
        else if (depth == 2U) idx = (row[x >> 2] >> (6 - (x & 3) * 2)) & 3U;
        else if (depth == 1U) idx = (row[x >> 3] >> (7 - (x & 7))) & 1U;
        if (idx < plte_n) {
            r = plte[idx * 3U + 0U];
            g = plte[idx * 3U + 1U];
            b = plte[idx * 3U + 2U];
            if (idx < trns_n) a = trns[idx];
        }
        return fh_img_premul(r, g, b, a);
    }
    if (depth == 16U) {
        size_t o = (size_t)x * (size_t)ch_cnt * 2U;
        if (ctype == 0U) {
            uint16_t v = (uint16_t)(((uint16_t)row[o] << 8) | row[o + 1U]);
            r = g = b = row[o];
            if (has_trns_val && v == trns_r) a = 0U;
        } else if (ctype == 4U) {
            r = g = b = row[o]; a = row[o + 2U];
        } else if (ctype == 2U) {
            uint16_t vr = (uint16_t)(((uint16_t)row[o] << 8) | row[o + 1U]);
            uint16_t vg = (uint16_t)(((uint16_t)row[o + 2U] << 8) | row[o + 3U]);
            uint16_t vb = (uint16_t)(((uint16_t)row[o + 4U] << 8) | row[o + 5U]);
            r = row[o]; g = row[o + 2U]; b = row[o + 4U];
            if (has_trns_val && vr == trns_r && vg == trns_g && vb == trns_b) a = 0U;
        } else {
            r = row[o]; g = row[o + 2U]; b = row[o + 4U]; a = row[o + 6U];
        }
    } else if (depth == 8U) {
        size_t o = (size_t)x * (size_t)ch_cnt;
        if (ctype == 0U) {
            r = g = b = row[o];
            if (has_trns_val && r == trns_r) a = 0U;
        } else if (ctype == 4U) {
            r = g = b = row[o]; a = row[o + 1U];
        } else if (ctype == 2U) {
            r = row[o]; g = row[o + 1U]; b = row[o + 2U];
            if (has_trns_val && r == trns_r && g == trns_g && b == trns_b) a = 0U;
        } else {
            r = row[o]; g = row[o + 1U]; b = row[o + 2U]; a = row[o + 3U];
        }
    } else {
        uint32_t v = 0U, scale = 1U;
        if (depth == 4U) { v = (row[x >> 1] >> ((x & 1) ? 0 : 4)) & 15U; scale = 17U; }
        else if (depth == 2U) { v = (row[x >> 2] >> (6 - (x & 3) * 2)) & 3U; scale = 85U; }
        else if (depth == 1U) { v = (row[x >> 3] >> (7 - (x & 7))) & 1U; scale = 255U; }
        r = g = b = v * scale;
        if (has_trns_val && v == trns_r) a = 0U;
    }
    return fh_img_premul(r, g, b, a);
}

static int32_t fh_decode_png(const uint8_t *data, size_t len) {
    static const uint8_t sig[8] = {137,80,78,71,13,10,26,10};
    if (len < 33U || memcmp(data, sig, 8U) != 0) return 0;

    int32_t w = 0, h = 0;
    uint8_t depth = 0, ctype = 0, interlace = 0;
    int got_ihdr = 0;
    uint8_t plte[768], trns[256];
    size_t plte_n = 0, trns_n = 0;
    int has_trns_val = 0;
    uint16_t trns_r = 0, trns_g = 0, trns_b = 0;
    uint8_t *idat = NULL;
    size_t idat_len = 0U, idat_cap = 0U;

    size_t pos = 8U;
    while (pos + 12U <= len) {
        uint32_t clen = fh_u32be(data + pos);
        const uint8_t *tag = data + pos + 4U;
        pos += 8U;
        if (pos + (size_t)clen + 4U > len) break;
        const uint8_t *cd = data + pos;
        if (memcmp(tag, "IHDR", 4U) == 0 && clen == 13U) {
            w = (int32_t)fh_u32be(cd);
            h = (int32_t)fh_u32be(cd + 4U);
            depth = cd[8]; ctype = cd[9]; interlace = cd[12];
            if (cd[10] != 0U || cd[11] != 0U || interlace > 1U) { free(idat); return 0; }
            if (w <= 0 || h <= 0 || w > FH_IMG_MAX_DIM || h > FH_IMG_MAX_DIM ||
                (uint64_t)w * (uint64_t)h > (uint64_t)FH_IMG_MAX_PIX) { free(idat); return 0; }
            got_ihdr = 1;
        } else if (memcmp(tag, "PLTE", 4U) == 0 && (clen % 3U) == 0U && clen <= 768U) {
            memcpy(plte, cd, clen);
            plte_n = clen / 3U;
        } else if (memcmp(tag, "tRNS", 4U) == 0) {
            if (ctype == 3U && clen <= 256U) {
                memcpy(trns, cd, clen);
                trns_n = clen;
            } else if (ctype == 0U && clen == 2U) {
                has_trns_val = 1; trns_r = (uint16_t)(((uint16_t)cd[0] << 8) | cd[1]);
            } else if (ctype == 2U && clen == 6U) {
                has_trns_val = 1;
                trns_r = (uint16_t)(((uint16_t)cd[0] << 8) | cd[1]);
                trns_g = (uint16_t)(((uint16_t)cd[2] << 8) | cd[3]);
                trns_b = (uint16_t)(((uint16_t)cd[4] << 8) | cd[5]);
            }
        } else if (memcmp(tag, "IDAT", 4U) == 0) {
            if (clen > 0U) {
                if (idat_len + clen > idat_cap) {
                    size_t ncap = idat_cap ? idat_cap * 2U : 4096U;
                    while (ncap < idat_len + clen) ncap *= 2U;
                    if (ncap > 64U * 1024U * 1024U) { free(idat); return 0; }
                    uint8_t *nb = (uint8_t *)realloc(idat, ncap);
                    if (!nb) { free(idat); return 0; }
                    idat = nb; idat_cap = ncap;
                }
                memcpy(idat + idat_len, cd, clen);
                idat_len += clen;
            }
        } else if (memcmp(tag, "IEND", 4U) == 0) {
            break;
        }
        pos += (size_t)clen + 4U;
    }

    int ch_cnt = (ctype == 0U || ctype == 3U) ? 1 : (ctype == 2U ? 3 : (ctype == 4U ? 2 : (ctype == 6U ? 4 : 0)));
    if (!got_ihdr || ch_cnt == 0 || !idat || (depth != 1U && depth != 2U && depth != 4U && depth != 8U && depth != 16U)) {
        free(idat);
        return 0;
    }
    size_t bpp_bits = (size_t)ch_cnt * (size_t)depth;
    size_t bpp = (bpp_bits + 7U) / 8U;
    size_t max_raw = (size_t)h * (1U + ((size_t)w * bpp_bits + 7U) / 8U) + 1024U;
    size_t raw_len = 0U;
    uint8_t *raw = fh_zlib_inflate(idat, idat_len, max_raw, &raw_len);
    free(idat);
    if (!raw) return 0;

    uint32_t *pix = (uint32_t *)calloc((size_t)w * (size_t)h, 4U);
    if (!pix) { free(raw); return 0; }

    if (interlace == 0U) {
        size_t rbytes = ((size_t)w * bpp_bits + 7U) / 8U;
        if (raw_len < (size_t)h * (1U + rbytes)) { free(raw); free(pix); return 0; }
        uint8_t *prev = NULL;
        for (int32_t y = 0; y < h; y++) {
            uint8_t *row = raw + (size_t)y * (1U + rbytes);
            fh_png_unfilter_row(row[0], row + 1U, prev, rbytes, bpp);
            prev = row + 1U;
            uint32_t *dst = pix + (size_t)y * (size_t)w;
            for (int32_t x = 0; x < w; x++) {
                dst[x] = fh_png_sample(prev, x, depth, ch_cnt, 0, has_trns_val, trns_r, trns_g, trns_b, plte, plte_n, trns, trns_n, ctype);
            }
        }
    } else {
        static const int px0[7] = {0,4,0,2,0,1,0};
        static const int py0[7] = {0,0,4,0,2,0,1};
        static const int pxs[7] = {8,8,4,4,2,2,1};
        static const int pys[7] = {8,8,8,4,4,2,2};
        size_t off = 0U;
        for (int pass = 0; pass < 7; pass++) {
            int pw = (w - px0[pass] + pxs[pass] - 1) / pxs[pass];
            int ph = (h - py0[pass] + pys[pass] - 1) / pys[pass];
            if (pw <= 0 || ph <= 0) continue;
            size_t rbytes = ((size_t)pw * bpp_bits + 7U) / 8U;
            uint8_t *prev = NULL;
            for (int y = 0; y < ph; y++) {
                if (off + 1U + rbytes > raw_len) { free(raw); free(pix); return 0; }
                uint8_t *row = raw + off;
                fh_png_unfilter_row(row[0], row + 1U, prev, rbytes, bpp);
                prev = row + 1U;
                int dy = py0[pass] + y * pys[pass];
                for (int x = 0; x < pw; x++) {
                    int dx = px0[pass] + x * pxs[pass];
                    pix[(size_t)dy * (size_t)w + (size_t)dx] = fh_png_sample(
                        prev, x, depth, ch_cnt, 0, has_trns_val, trns_r, trns_g, trns_b, plte, plte_n, trns, trns_n, ctype);
                }
                off += 1U + rbytes;
            }
        }
    }
    free(raw);
    return fh_img_store(w, h, pix);
}

/* --- GIF87a / GIF89a Decoder --- */

static int32_t fh_decode_gif(const uint8_t *data, size_t len) {
    if (len < 14U || (memcmp(data, "GIF87a", 6U) != 0 && memcmp(data, "GIF89a", 6U) != 0)) return 0;
    int32_t lw = (int32_t)fh_u16le(data + 6U);
    int32_t lh = (int32_t)fh_u16le(data + 8U);
    uint8_t lsd = data[10];
    if (lw <= 0 || lh <= 0 || lw > FH_IMG_MAX_DIM || lh > FH_IMG_MAX_DIM ||
        (uint64_t)lw * (uint64_t)lh > (uint64_t)FH_IMG_MAX_PIX) return 0;
    size_t pos = 13U;
    uint8_t gct[768];
    size_t gct_n = 0U;
    memset(gct, 0, sizeof(gct));
    if (lsd & 0x80U) {
        gct_n = (size_t)1U << ((lsd & 7U) + 1U);
        if (pos + gct_n * 3U > len) return 0;
        memcpy(gct, data + pos, gct_n * 3U);
        pos += gct_n * 3U;
    }

    int has_trans = 0;
    int trans_idx = -1;
    while (pos < len) {
        uint8_t intro = data[pos++];
        if (intro == 0x3BU) break;
        if (intro == 0x21U) {
            if (pos >= len) return 0;
            uint8_t label = data[pos++];
            if (label == 0xF9U && pos < len) {
                uint8_t bsz = data[pos++];
                if (bsz >= 4U && pos + bsz <= len) {
                    has_trans = (data[pos] & 1U) ? 1 : 0;
                    trans_idx = (int)data[pos + 3U];
                }
                pos += bsz;
            }
            while (pos < len) {
                uint8_t bsz = data[pos++];
                if (bsz == 0U) break;
                pos += bsz;
            }
            continue;
        }
        if (intro != 0x2CU) break;
        if (pos + 9U > len) return 0;
        int32_t ix = (int32_t)fh_u16le(data + pos);
        int32_t iy = (int32_t)fh_u16le(data + pos + 2U);
        int32_t iw = (int32_t)fh_u16le(data + pos + 4U);
        int32_t ih = (int32_t)fh_u16le(data + pos + 6U);
        uint8_t iflags = data[pos + 8U];
        pos += 9U;
        if (iw <= 0 || ih <= 0 || ix + iw > lw || iy + ih > lh) return 0;

        uint8_t pal[768];
        size_t pal_n = gct_n;
        memcpy(pal, gct, sizeof(gct));
        if (iflags & 0x80U) {
            pal_n = (size_t)1U << ((iflags & 7U) + 1U);
            if (pos + pal_n * 3U > len) return 0;
            memcpy(pal, data + pos, pal_n * 3U);
            pos += pal_n * 3U;
        }
        if (pos >= len) return 0;
        int min_code = (int)data[pos++];
        if (min_code < 2 || min_code > 8) return 0;

        uint8_t *lzw = NULL;
        size_t lzw_len = 0U, lzw_cap = 0U;
        while (pos < len) {
            uint8_t bsz = data[pos++];
            if (bsz == 0U) break;
            if (pos + bsz > len) { free(lzw); return 0; }
            if (lzw_len + bsz > lzw_cap) {
                size_t ncap = lzw_cap ? lzw_cap * 2U : 1024U;
                while (ncap < lzw_len + bsz) ncap *= 2U;
                uint8_t *nb = (uint8_t *)realloc(lzw, ncap);
                if (!nb) { free(lzw); return 0; }
                lzw = nb; lzw_cap = ncap;
            }
            memcpy(lzw + lzw_len, data + pos, bsz);
            lzw_len += bsz;
            pos += bsz;
        }

        uint32_t *pix = (uint32_t *)calloc((size_t)lw * (size_t)lh, 4U);
        if (!pix) { free(lzw); return 0; }
        int16_t prefix[4096];
        uint8_t suffix[4096], stack[4096];
        int clear_code = 1 << min_code;
        int eoi_code = clear_code + 1;
        int next_code = eoi_code + 1;
        int code_size = min_code + 1;
        int old_code = -1;
        uint8_t first_char = 0U;
        int interlaced = (iflags & 0x40U) ? 1 : 0;

        size_t bpos = 0U;
        uint32_t bbuf = 0U;
        int bcnt = 0;
        int32_t out_i = 0;
        int32_t total_pix = iw * ih;
        int pass = 0, ry = 0;
        static const int g_start[4] = {0, 4, 2, 1};
        static const int g_step[4] = {8, 8, 4, 2};

        while (out_i < total_pix) {
            while (bcnt < code_size && bpos < lzw_len) {
                bbuf |= (uint32_t)lzw[bpos++] << bcnt;
                bcnt += 8;
            }
            if (bcnt < code_size) break;
            int code = (int)(bbuf & ((1U << code_size) - 1U));
            bbuf >>= code_size;
            bcnt -= code_size;
            if (code == clear_code) {
                code_size = min_code + 1;
                next_code = eoi_code + 1;
                old_code = -1;
                continue;
            }
            if (code == eoi_code) break;

            int top = 0;
            int cur = code;
            if (code >= next_code) {
                if (old_code < 0 || code > next_code) break;
                stack[top++] = first_char;
                cur = old_code;
            }
            while (cur >= clear_code && top < 4096) {
                stack[top++] = suffix[cur];
                cur = prefix[cur];
            }
            if (top >= 4096 || cur < 0) break;
            first_char = (uint8_t)cur;
            stack[top++] = first_char;

            for (int k = top - 1; k >= 0 && out_i < total_pix; k--) {
                uint8_t ci = stack[k];
                int32_t ox = out_i % iw;
                int32_t oy = interlaced ? ry : (out_i / iw);
                if (oy >= 0 && oy < ih) {
                    if (!has_trans || (int)ci != trans_idx) {
                        if ((size_t)ci < pal_n) {
                            pix[(size_t)(iy + oy) * (size_t)lw + (size_t)(ix + ox)] =
                                fh_pack_px(pal[ci * 3U], pal[ci * 3U + 1U], pal[ci * 3U + 2U], 255U);
                        }
                    }
                }
                out_i++;
                if (interlaced && (out_i % iw) == 0) {
                    ry += g_step[pass];
                    while (ry >= ih && pass < 3) {
                        pass++;
                        ry = g_start[pass];
                    }
                }
            }
            if (old_code >= 0 && next_code < 4096) {
                prefix[next_code] = (int16_t)old_code;
                suffix[next_code] = first_char;
                next_code++;
                if (next_code == (1 << code_size) && code_size < 12) code_size++;
            }
            old_code = code;
        }
        free(lzw);
        return fh_img_store(lw, lh, pix);
    }
    return 0;
}

/* --- Uncompressed BMP Decoder (1/4/8/24/32-bit BI_RGB / BI_BITFIELDS) --- */

static int32_t fh_decode_bmp(const uint8_t *data, size_t len) {
    if (len < 54U || data[0] != 'B' || data[1] != 'M') return 0;
    uint32_t px_off = fh_u32le(data + 10U);
    uint32_t hdr_sz = fh_u32le(data + 14U);
    if (hdr_sz < 40U || 14U + hdr_sz > len) return 0;
    int32_t w = (int32_t)fh_u32le(data + 18U);
    int32_t h_raw = (int32_t)fh_u32le(data + 22U);
    int top_down = h_raw < 0;
    int32_t h = top_down ? -h_raw : h_raw;
    uint16_t planes = fh_u16le(data + 26U);
    uint16_t bpp = fh_u16le(data + 28U);
    uint32_t comp = fh_u32le(data + 30U);
    if (planes != 1U || w <= 0 || h <= 0 || w > FH_IMG_MAX_DIM || h > FH_IMG_MAX_DIM ||
        (uint64_t)w * (uint64_t)h > (uint64_t)FH_IMG_MAX_PIX) return 0;
    if (comp != 0U && !(comp == 3U && bpp == 32U)) return 0;
    if (bpp != 24U && bpp != 32U && bpp != 8U && bpp != 4U && bpp != 1U) return 0;

    size_t row_bytes = (((size_t)w * (size_t)bpp + 31U) / 32U) * 4U;
    if ((size_t)px_off + row_bytes * (size_t)h > len) return 0;

    const uint8_t *pal = data + 14U + hdr_sz;
    size_t pal_bytes = (px_off > 14U + hdr_sz) ? ((size_t)px_off - (14U + hdr_sz)) : 0U;
    size_t pal_n = pal_bytes / 4U;

    uint32_t *pix = (uint32_t *)calloc((size_t)w * (size_t)h, 4U);
    if (!pix) return 0;
    for (int32_t y = 0; y < h; y++) {
        int32_t sy = top_down ? y : (h - 1 - y);
        const uint8_t *src = data + (size_t)px_off + (size_t)sy * row_bytes;
        uint32_t *dst = pix + (size_t)y * (size_t)w;
        for (int32_t x = 0; x < w; x++) {
            uint32_t r = 0, g = 0, b = 0, a = 255U;
            if (bpp == 32U) {
                b = src[x * 4 + 0]; g = src[x * 4 + 1]; r = src[x * 4 + 2];
                uint32_t sa = src[x * 4 + 3];
                a = (comp == 3U || sa != 0U) ? sa : 255U;
            } else if (bpp == 24U) {
                b = src[x * 3 + 0]; g = src[x * 3 + 1]; r = src[x * 3 + 2];
            } else {
                uint32_t ci = 0U;
                if (bpp == 8U) ci = src[x];
                else if (bpp == 4U) ci = (src[x >> 1] >> ((x & 1) ? 0 : 4)) & 15U;
                else ci = (src[x >> 3] >> (7 - (x & 7))) & 1U;
                if (ci < pal_n) {
                    b = pal[ci * 4U + 0U]; g = pal[ci * 4U + 1U]; r = pal[ci * 4U + 2U];
                }
            }
            dst[x] = fh_img_premul(r, g, b, a);
        }
    }
    return fh_img_store(w, h, pix);
}

int32_t folio_img_decode(int32_t bytes_h) {
    size_t len = 0U;
    uint8_t *buf = fh_dup_bytes(bytes_h, &len);
    if (!buf || len < 8U) { free(buf); return 0; }
    int32_t id = 0;
    if (buf[0] == 137U && buf[1] == 'P' && buf[2] == 'N' && buf[3] == 'G') {
        id = fh_decode_png(buf, len);
    } else if (buf[0] == 'G' && buf[1] == 'I' && buf[2] == 'F') {
        id = fh_decode_gif(buf, len);
    } else if (buf[0] == 'B' && buf[1] == 'M') {
        id = fh_decode_bmp(buf, len);
    }
    free(buf);
    return id;
}

int32_t folio_img_width(int32_t img_id) {
    if (img_id <= 0 || img_id > FH_IMG_MAX_SLOTS || !g_imgs[img_id - 1].active) return 0;
    return g_imgs[img_id - 1].w;
}

int32_t folio_img_height(int32_t img_id) {
    if (img_id <= 0 || img_id > FH_IMG_MAX_SLOTS || !g_imgs[img_id - 1].active) return 0;
    return g_imgs[img_id - 1].h;
}

int32_t folio_img_free(int32_t img_id) {
    if (img_id <= 0 || img_id > FH_IMG_MAX_SLOTS) return 0;
    FhImgSlot *s = &g_imgs[img_id - 1];
    if (s->active) {
        free(s->pix);
        s->pix = NULL;
        s->w = 0;
        s->h = 0;
        s->active = 0;
    }
    return 0;
}

/* Clip-aware scaled blit with premultiplied alpha blending + g_alpha. */
int32_t folio_img_blit(int32_t dst_h, int32_t wh_pack, int32_t img_id,
                       int32_t dx, int32_t dy, int32_t dw, int32_t dh) {
    int32_t cw = wh_pack & 0xFFFF;
    int32_t ch = (int32_t)(((uint32_t)wh_pack >> 16) & 0xFFFFU);
    if (dst_h <= 0 || cw <= 0 || ch <= 0 || dw <= 0 || dh <= 0 || g_alpha == 0U) return 0;
    if (img_id <= 0 || img_id > FH_IMG_MAX_SLOTS || !g_imgs[img_id - 1].active) return 0;
    const FhImgSlot *im = &g_imgs[img_id - 1];
    int32_t cx0, cy0, cx1, cy1;
    fh_get_clip(cw, ch, &cx0, &cy0, &cx1, &cy1);
    int32_t x0 = dx < cx0 ? cx0 : dx;
    int32_t y0 = dy < cy0 ? cy0 : dy;
    int32_t x1 = (dx + dw) > cx1 ? cx1 : (dx + dw);
    int32_t y1 = (dy + dh) > cy1 ? cy1 : (dy + dh);
    if (x0 >= x1 || y0 >= y1) return 0;

    FhCanvas *dfb = fh_fb_find(dst_h, cw, ch);
    for (int32_t py = y0; py < y1; py++) {
        int32_t sy = (int32_t)(((int64_t)(py - dy) * (int64_t)im->h) / (int64_t)dh);
        if (sy < 0) sy = 0; else if (sy >= im->h) sy = im->h - 1;
        const uint32_t *srow = im->pix + (size_t)sy * (size_t)im->w;
        int32_t drow = py * cw;
        for (int32_t px = x0; px < x1; px++) {
            int32_t sx = (int32_t)(((int64_t)(px - dx) * (int64_t)im->w) / (int64_t)dw);
            if (sx < 0) sx = 0; else if (sx >= im->w) sx = im->w - 1;
            uint32_t sp = srow[sx];
            uint32_t sa = (sp >> 24) & 255U;
            if (sa == 0U) continue;
            uint32_t pr = sp & 255U, pg = (sp >> 8) & 255U, pb = (sp >> 16) & 255U;
            if (g_alpha < 255U) {
                sa = (sa * g_alpha + 127U) / 255U;
                pr = (pr * g_alpha + 127U) / 255U;
                pg = (pg * g_alpha + 127U) / 255U;
                pb = (pb * g_alpha + 127U) / 255U;
                if (sa == 0U) continue;
            }
            if (sa == 255U) {
                if (dfb) dfb->pix[drow + px] = sp;
                else (void)r4_set32(dst_h, drow + px, (int32_t)sp);
            } else {
                uint32_t dp = dfb ? dfb->pix[drow + px] : (uint32_t)r4_get32(dst_h, drow + px);
                uint32_t out = fh_blend_premul_u32(dp, pr, pg, pb, sa);
                if (dfb) dfb->pix[drow + px] = out;
                else (void)r4_set32(dst_h, drow + px, (int32_t)out);
            }
        }
    }
    return 1;
}

/* ============================================================================
 * Pure-C11 Libm-Free Per-VM Pooled IEEE-754 f64 Engine for Folio JS VM
 *
 * - Zero libm calls (strict IEEE-754 bit operations + software algorithms).
 * - Zero POSIX-only calls (Linux/macOS/Windows MSVC /std:c11 clean).
 * - Zero leaks: pools are dynamically resized, recycled via freelist, and
 *   metadata is freed automatically when active pool count drops to 0.
 * - Exact decimal parsing, shortest round-trip ECMAScript formatting (Dragon4),
 *   and exact ECMAScript Number.prototype.toFixed rounding.
 * ============================================================================
 */

enum {
    FH_F64_C_NAN      = -1,
    FH_F64_C_INF      = -2,
    FH_F64_C_NINF     = -3,
    FH_F64_C_NEG0     = -4,
    FH_F64_C_PI       = -5,
    FH_F64_C_E        = -6,
    FH_F64_C_LN2      = -7,
    FH_F64_C_LN10     = -8,
    FH_F64_C_LOG2E    = -9,
    FH_F64_C_LOG10E   = -10,
    FH_F64_C_SQRT2    = -11,
    FH_F64_C_SQRT1_2  = -12,
    FH_F64_C_MAX_VAL  = -13,
    FH_F64_C_MIN_VAL  = -14,
    FH_F64_C_EPSILON  = -15,
    FH_F64_C_MAX_SAFE = -16,
    FH_F64_C_MIN_SAFE = -17,
    FH_F64_C_ZERO     = -18,
    FH_F64_C_ONE      = -19
};

static uint64_t fh_f64_to_bits(double d) {
    uint64_t u = 0ULL;
    memcpy(&u, &d, 8U);
    return u;
}

static double fh_f64_from_bits(uint64_t u) {
    double d = 0.0;
    memcpy(&d, &u, 8U);
    return d;
}

static int fh_f64_is_nan(double d) {
    uint64_t u = fh_f64_to_bits(d);
    return ((u & 0x7FF0000000000000ULL) == 0x7FF0000000000000ULL) &&
           ((u & 0x000FFFFFFFFFFFFFULL) != 0ULL);
}

static int fh_f64_is_inf(double d) {
    return (fh_f64_to_bits(d) & 0x7FFFFFFFFFFFFFFFULL) == 0x7FF0000000000000ULL;
}

static int fh_f64_is_finite(double d) {
    return (fh_f64_to_bits(d) & 0x7FF0000000000000ULL) != 0x7FF0000000000000ULL;
}

static int fh_f64_signbit(double d) {
    return (fh_f64_to_bits(d) >> 63) != 0ULL;
}

static double fh_f64_nan(void) { return fh_f64_from_bits(0x7FF8000000000000ULL); }
static double fh_f64_inf(void) { return fh_f64_from_bits(0x7FF0000000000000ULL); }
static double fh_f64_ninf(void) { return fh_f64_from_bits(0xFFF0000000000000ULL); }
static double fh_f64_neg0(void) { return fh_f64_from_bits(0x8000000000000000ULL); }

static double fh_f64_abs(double d) {
    return fh_f64_from_bits(fh_f64_to_bits(d) & 0x7FFFFFFFFFFFFFFFULL);
}

static double fh_f64_neg(double d) {
    return fh_f64_from_bits(fh_f64_to_bits(d) ^ 0x8000000000000000ULL);
}

static double fh_f64_const_val(int32_t cid) {
    switch (cid) {
        case FH_F64_C_NAN:      return fh_f64_nan();
        case FH_F64_C_INF:      return fh_f64_inf();
        case FH_F64_C_NINF:     return fh_f64_ninf();
        case FH_F64_C_NEG0:     return fh_f64_neg0();
        case FH_F64_C_PI:       return fh_f64_from_bits(0x400921FB54442D18ULL);
        case FH_F64_C_E:        return fh_f64_from_bits(0x4005BF0A8B145769ULL);
        case FH_F64_C_LN2:      return fh_f64_from_bits(0x3FE62E42FEFA39EFULL);
        case FH_F64_C_LN10:     return fh_f64_from_bits(0x40026BB1BBB55516ULL);
        case FH_F64_C_LOG2E:    return fh_f64_from_bits(0x3FF71547652B82FEULL);
        case FH_F64_C_LOG10E:   return fh_f64_from_bits(0x3FDBCB7B1526E50EULL);
        case FH_F64_C_SQRT2:    return fh_f64_from_bits(0x3FF6A09E667F3BCDULL);
        case FH_F64_C_SQRT1_2:  return fh_f64_from_bits(0x3FE6A09E667F3BCDULL);
        case FH_F64_C_MAX_VAL:  return fh_f64_from_bits(0x7FEFFFFFFFFFFFFFULL);
        case FH_F64_C_MIN_VAL:  return fh_f64_from_bits(0x0000000000000001ULL);
        case FH_F64_C_EPSILON:  return fh_f64_from_bits(0x3CB0000000000000ULL);
        case FH_F64_C_MAX_SAFE: return fh_f64_from_bits(0x433FFFFFFFFFFFFFULL);
        case FH_F64_C_MIN_SAFE: return fh_f64_from_bits(0xC33FFFFFFFFFFFFFULL);
        case FH_F64_C_ZERO:     return 0.0;
        case FH_F64_C_ONE:      return 1.0;
        default:                return fh_f64_nan();
    }
}

/* --- Per-VM Dynamic Pool Management --- */

typedef struct {
    double *vals;
    size_t len;
    size_t cap;
    int active;
    int32_t next_free;
} FhF64Pool;

static FhF64Pool *g_f64_pools = NULL;
static size_t g_f64_pools_len = 0U;
static size_t g_f64_pools_cap = 0U;
static size_t g_f64_active_pools = 0U;
static int32_t g_f64_free_head = 0;

int32_t folio_f64_pool_new(void) {
    if (g_f64_free_head > 0) {
        int32_t id = g_f64_free_head;
        FhF64Pool *p = &g_f64_pools[(size_t)(id - 1)];
        g_f64_free_head = p->next_free;
        p->vals = NULL;
        p->len = 0U;
        p->cap = 0U;
        p->active = 1;
        p->next_free = 0;
        g_f64_active_pools++;
        return id;
    }
    if (g_f64_pools_len >= (size_t)(INT32_MAX - 1)) return 0;
    if (g_f64_pools_len == g_f64_pools_cap) {
        size_t ncap = g_f64_pools_cap ? g_f64_pools_cap * 2U : 16U;
        if (ncap > (size_t)(INT32_MAX - 1)) ncap = (size_t)(INT32_MAX - 1);
        FhF64Pool *np = (FhF64Pool *)realloc(g_f64_pools, ncap * sizeof(FhF64Pool));
        if (!np) return 0;
        g_f64_pools = np;
        g_f64_pools_cap = ncap;
    }
    size_t idx = g_f64_pools_len++;
    g_f64_pools[idx].vals = NULL;
    g_f64_pools[idx].len = 0U;
    g_f64_pools[idx].cap = 0U;
    g_f64_pools[idx].active = 1;
    g_f64_pools[idx].next_free = 0;
    g_f64_active_pools++;
    return (int32_t)(idx + 1U);
}

int32_t folio_f64_pool_free(int32_t pool_id) {
    if (pool_id <= 0 || (size_t)pool_id > g_f64_pools_len) return 0;
    FhF64Pool *p = &g_f64_pools[(size_t)(pool_id - 1)];
    if (!p->active) return 0;
    free(p->vals);
    p->vals = NULL;
    p->len = 0U;
    p->cap = 0U;
    p->active = 0;
    p->next_free = g_f64_free_head;
    g_f64_free_head = pool_id;
    if (g_f64_active_pools > 0U) g_f64_active_pools--;
    if (g_f64_active_pools == 0U) {
        free(g_f64_pools);
        g_f64_pools = NULL;
        g_f64_pools_len = 0U;
        g_f64_pools_cap = 0U;
        g_f64_free_head = 0;
    }
    return 1;
}

static double fh_f64_load(int32_t pool_id, int32_t tag, int32_t val) {
    if (tag == 0) return (double)val;
    if (val < 0) return fh_f64_const_val(val);
    if (val == 0 || pool_id <= 0 || (size_t)pool_id > g_f64_pools_len) return fh_f64_nan();
    const FhF64Pool *p = &g_f64_pools[(size_t)(pool_id - 1)];
    if (!p->active || (size_t)val > p->len) return fh_f64_nan();
    return p->vals[(size_t)(val - 1)];
}

static int32_t fh_f64_store(int32_t pool_id, double d) {
    if (fh_f64_is_nan(d)) return FH_F64_C_NAN;
    uint64_t u = fh_f64_to_bits(d);
    if (u == 0x7FF0000000000000ULL) return FH_F64_C_INF;
    if (u == 0xFFF0000000000000ULL) return FH_F64_C_NINF;
    if (u == 0x8000000000000000ULL) return FH_F64_C_NEG0;
    if (u == 0x0000000000000000ULL) return FH_F64_C_ZERO;
    if (u == 0x3FF0000000000000ULL) return FH_F64_C_ONE;
    if (pool_id <= 0 || (size_t)pool_id > g_f64_pools_len) return FH_F64_C_NAN;
    FhF64Pool *p = &g_f64_pools[(size_t)(pool_id - 1)];
    if (!p->active || p->len >= (size_t)(INT32_MAX - 1)) return FH_F64_C_NAN;
    if (p->len == p->cap) {
        size_t ncap = p->cap ? p->cap * 2U : 32U;
        if (ncap > (size_t)(INT32_MAX - 1)) ncap = (size_t)(INT32_MAX - 1);
        double *nv = (double *)realloc(p->vals, ncap * sizeof(double));
        if (!nv) return FH_F64_C_NAN;
        p->vals = nv;
        p->cap = ncap;
    }
    p->vals[p->len] = d;
    p->len++;
    return (int32_t)p->len;
}

/* --- Pure-C11 Libm-Free Elementary Functions --- */

static double fh_f64_ldexp(double x, int exp_add) {
    if (!fh_f64_is_finite(x) || x == 0.0 || exp_add == 0) return x;
    uint64_t u = fh_f64_to_bits(x);
    uint64_t sign = u & 0x8000000000000000ULL;
    int bexp = (int)((u >> 52) & 0x7FFU);
    uint64_t frac = u & 0x000FFFFFFFFFFFFFULL;
    if (bexp == 0) {
        /* Normalize subnormal */
        bexp = 1;
        while ((frac & (1ULL << 52)) == 0ULL) {
            frac <<= 1;
            bexp--;
        }
        frac &= 0x000FFFFFFFFFFFFFULL;
    }
    if (exp_add > 2200) return fh_f64_from_bits(sign | 0x7FF0000000000000ULL);
    if (exp_add < -2200) return fh_f64_from_bits(sign);
    int nexp = bexp + exp_add;
    if (nexp >= 2047) return fh_f64_from_bits(sign | 0x7FF0000000000000ULL);
    if (nexp > 0) {
        return fh_f64_from_bits(sign | ((uint64_t)nexp << 52) | frac);
    }
    /* Subnormal or underflow with round-to-nearest-even */
    uint64_t m = (1ULL << 52) | frac;
    int shift = 1 - nexp;
    if (shift > 54) return fh_f64_from_bits(sign);
    uint64_t q = m >> shift;
    uint64_t rem_mask = (1ULL << shift) - 1ULL;
    uint64_t rem = m & rem_mask;
    uint64_t half = 1ULL << (shift - 1);
    if (rem > half || (rem == half && (q & 1ULL) != 0ULL)) q++;
    return fh_f64_from_bits(sign | q);
}

static double fh_f64_trunc(double x) {
    if (!fh_f64_is_finite(x)) return x;
    uint64_t u = fh_f64_to_bits(x);
    uint64_t sign = u & 0x8000000000000000ULL;
    int exp = (int)((u >> 52) & 0x7FFU) - 1023;
    if (exp < 0) return fh_f64_from_bits(sign);
    if (exp >= 52) return x;
    uint64_t mask = (1ULL << (52 - exp)) - 1ULL;
    return fh_f64_from_bits(u & ~mask);
}

static double fh_f64_floor(double x) {
    if (!fh_f64_is_finite(x) || x == 0.0) return x;
    double t = fh_f64_trunc(x);
    if (x < 0.0 && t != x) return t - 1.0;
    return t;
}

static double fh_f64_ceil(double x) {
    if (!fh_f64_is_finite(x) || x == 0.0) return x;
    double t = fh_f64_trunc(x);
    if (x > 0.0 && t != x) return t + 1.0;
    return t;
}

static double fh_f64_round_js(double x) {
    if (!fh_f64_is_finite(x) || x == 0.0) return x;
    if (x >= -0.5 && x < 0.0) return fh_f64_neg0();
    double t = fh_f64_floor(x);
    if (x - t >= 0.5) return t + 1.0;
    return t;
}

static double fh_f64_sign_js(double x) {
    if (fh_f64_is_nan(x) || x == 0.0) return x;
    return x < 0.0 ? -1.0 : 1.0;
}

static int fh_f64_is_int(double x) {
    return fh_f64_is_finite(x) && fh_f64_trunc(x) == x;
}

static int fh_f64_is_odd_int(double x) {
    if (!fh_f64_is_int(x)) return 0;
    double ax = fh_f64_abs(x);
    if (ax >= fh_f64_from_bits(0x4340000000000000ULL)) return 0; /* >= 2^53 always even */
    double h = ax * 0.5;
    return fh_f64_trunc(h) != h;
}

static int fh_f64_unpack_norm(double x, uint64_t *out_m, int *out_e) {
    uint64_t u = fh_f64_to_bits(x);
    int bexp = (int)((u >> 52) & 0x7FFU);
    uint64_t frac = u & 0x000FFFFFFFFFFFFFULL;
    if (bexp == 0) {
        if (frac == 0ULL) { *out_m = 0ULL; *out_e = 0; return 0; }
        int e = -1074;
        while ((frac & (1ULL << 52)) == 0ULL) {
            frac <<= 1;
            e--;
        }
        *out_m = frac;
        *out_e = e;
        return 1;
    }
    *out_m = (1ULL << 52) | frac;
    *out_e = bexp - 1075;
    return 1;
}

static double fh_f64_fmod(double x, double y) {
    if (fh_f64_is_nan(x) || fh_f64_is_nan(y) || fh_f64_is_inf(x) || y == 0.0) {
        return fh_f64_nan();
    }
    if (fh_f64_is_inf(y) || x == 0.0) return x;
    int neg = fh_f64_signbit(x);
    double ax = fh_f64_abs(x);
    double ay = fh_f64_abs(y);
    if (ax < ay) return x;
    if (ax == ay) return neg ? fh_f64_neg0() : 0.0;
    uint64_t mx = 0ULL, my = 0ULL;
    int ex = 0, ey = 0;
    (void)fh_f64_unpack_norm(ax, &mx, &ex);
    (void)fh_f64_unpack_norm(ay, &my, &ey);
    int diff = ex - ey;
    while (diff > 0) {
        if (mx >= my) mx -= my;
        mx <<= 1;
        diff--;
    }
    if (mx >= my) mx -= my;
    if (mx == 0ULL) return neg ? fh_f64_neg0() : 0.0;
    while ((mx & (1ULL << 52)) == 0ULL) {
        mx <<= 1;
        ey--;
    }
    double r = fh_f64_ldexp((double)mx, ey);
    return neg ? fh_f64_neg(r) : r;
}

/* Exact 0-ULP IEEE-754 square root using pure-C11 integer digit-by-digit method. */
static double fh_f64_sqrt(double x) {
    if (fh_f64_is_nan(x) || x < 0.0) return fh_f64_nan();
    if (x == 0.0 || fh_f64_is_inf(x)) return x;
    uint64_t m = 0ULL;
    int e = 0;
    (void)fh_f64_unpack_norm(x, &m, &e);
    /* Represent x = m * 2^e with even exponent e_out = (e + 52) adjusted */
    if ((e & 1) != 0) {
        m <<= 1;
        e--;
    }
    /* Integer sqrt: m is normalized in [2^52, 2^54), compute 55-bit root q */
    uint64_t q = 0ULL;
    uint64_t s = 0ULL;
    uint64_t r = 1ULL << 54;
    uint64_t rem = m;
    while (r != 0ULL) {
        uint64_t t = s + r;
        if (t <= rem) {
            s = t + r;
            rem -= t;
            q += r;
        }
        rem <<= 1;
        r >>= 1;
    }
    int bexp = e / 2 - 27;
    /* Round 55-bit q down to 53-bit significand using guard + sticky bits */
    uint64_t sig = q;
    int sticky = (rem != 0ULL) ? 1 : 0;
    while (sig >= (1ULL << 53)) {
        int lsb = (int)(sig & 1ULL);
        sig >>= 1;
        bexp++;
        if (sig < (1ULL << 53)) {
            if (lsb != 0 && (sticky != 0 || (sig & 1ULL) != 0ULL)) {
                sig++;
            }
            break;
        }
        if (lsb != 0) sticky = 1;
    }
    return fh_f64_ldexp((double)sig, bexp);
}

/* --- High-Precision Trig (Cody-Waite + Payne-Hanek, zero libm) --- */

static const uint64_t FH_PIO2_1_BITS = 0x3FF921FB54400000ULL;
static const uint64_t FH_PIO2_2_BITS = 0x3DD0B4611A600000ULL;
static const uint64_t FH_PIO2_3_BITS = 0x3BA3198A2E037073ULL;
static const uint64_t FH_LN2_HI_BITS = 0x3FE62E42FEF00000ULL;
static const uint64_t FH_LN2_LO_BITS = 0x3DD473DE6AF278EDULL;

static const uint32_t FH_TWO_OVER_PI[42] = {
    0xA2F9836EU, 0x4E441529U, 0xFC2757D1U, 0xF534DDC0U, 0xDB629599U, 0x3C439041U,
    0xFE5163ABU, 0xDEBBC561U, 0xB7246E3AU, 0x424DD2E0U, 0x06492EEAU, 0x09D1921CU,
    0xFE1DEB1CU, 0xB129A73EU, 0xE88235F5U, 0x2EBB4484U, 0xE99C7026U, 0xB45F7E41U,
    0x3991D639U, 0x835339F4U, 0x9C845F8BU, 0xBDF9283BU, 0x1FF897FFU, 0xDE05980FU,
    0xEF2F118BU, 0x5A0A6D1FU, 0x6D367ECFU, 0x27CB09B7U, 0x4F463F66U, 0x9E5FEA2DU,
    0x7527BAC7U, 0xEBE5F17BU, 0x3D0739F7U, 0x8A5292EAU, 0x6BFB5FB1U, 0x1F8D5D08U,
    0x56033046U, 0xFC7B6BABU, 0xF0CFBC20U, 0x9AF4361DU, 0xA9E39161U, 0x5EE61B08U
};

static int fh_f64_rem_pio2(double x, double *out_r) {
    double pio2_1 = fh_f64_from_bits(FH_PIO2_1_BITS);
    double pio2_2 = fh_f64_from_bits(FH_PIO2_2_BITS);
    double pio2_3 = fh_f64_from_bits(FH_PIO2_3_BITS);
    double inv_pio2 = fh_f64_from_bits(0x3FE45F306DC9C883ULL); /* 2/pi */
    double ax = fh_f64_abs(x);
    int neg = fh_f64_signbit(x);

    if (ax <= 0.7853981633974483) {
        *out_r = x;
        return 0;
    }
    if (ax < 1048576.0) {
        double fn = fh_f64_floor(ax * inv_pio2 + 0.5);
        int64_t n = (int64_t)fn;
        double r = ((ax - fn * pio2_1) - fn * pio2_2) - fn * pio2_3;
        int q = (int)(n & 3);
        if (neg) {
            r = -r;
            q = (4 - q) & 3;
        }
        *out_r = r;
        return q;
    }
    /* Payne-Hanek exact range reduction for |x| >= 2^20 */
    uint64_t m = 0ULL;
    int e = 0;
    (void)fh_f64_unpack_norm(ax, &m, &e);
    int j_start = (e >= 2) ? (e - 2) / 32 : 0;
    int j_end = j_start + 7;
    if (j_end > 41) j_end = 41;
    uint32_t acc[12];
    memset(acc, 0, sizeof(acc));
    uint32_t m_lo = (uint32_t)(m & 0xFFFFFFFFULL);
    uint32_t m_hi = (uint32_t)(m >> 32);
    for (int j = j_end; j >= j_start; j--) {
        int off = j_end - j;
        if (off >= 12) continue;
        uint64_t w = (uint64_t)FH_TWO_OVER_PI[j];
        uint64_t p0 = (uint64_t)m_lo * w;
        uint64_t p1 = (uint64_t)m_hi * w;
        uint64_t c = p0 + (uint64_t)acc[off];
        acc[off] = (uint32_t)c;
        c >>= 32;
        if (off + 1 < 12) {
            c += p1 + (uint64_t)acc[off + 1];
            acc[off + 1] = (uint32_t)c;
            c >>= 32;
            int k = off + 2;
            while (c != 0ULL && k < 12) {
                c += (uint64_t)acc[k];
                acc[k] = (uint32_t)c;
                c >>= 32;
                k++;
            }
        }
    }
    int base_bit = e - 32 * (j_end + 1); /* bit position of acc[0] LSB */
    int z_bit = -base_bit;               /* bit offset of 2^0 inside acc[] */
    int q = 0;
    if (z_bit >= 0 && z_bit < 383) {
        int w0 = z_bit / 32;
        int b0 = z_bit % 32;
        uint32_t lo_q = acc[w0] >> b0;
        if (b0 > 30 && w0 + 1 < 12) lo_q |= acc[w0 + 1] << (32 - b0);
        q = (int)(lo_q & 3U);
    }
    /* Extract fractional bits strictly below z_bit into signed f in [-0.5, 0.5] */
    int fneg = 0;
    if (z_bit > 0 && z_bit <= 384) {
        int top_fb = z_bit - 1;
        uint32_t msb = (acc[top_fb / 32] >> (top_fb % 32)) & 1U;
        if (msb != 0U) {
            fneg = 1;
            q = (q + 1) & 3;
            /* Two's complement fractional bits [0 .. z_bit - 1] */
            uint32_t carry = 1U;
            for (int i = 0; i < 12; i++) {
                uint64_t v = (uint64_t)(~acc[i]) + (uint64_t)carry;
                acc[i] = (uint32_t)v;
                carry = (uint32_t)(v >> 32);
            }
        }
    }
    /* Convert top 96 significant fractional bits to double */
    double f = 0.0;
    int started = 0;
    int bits_taken = 0;
    for (int bi = z_bit - 1; bi >= 0 && bits_taken < 110; bi--) {
        if (bi >= 384) continue;
        uint32_t bit = (acc[bi / 32] >> (bi % 32)) & 1U;
        if (!started && bit == 0U) continue;
        started = 1;
        if (bit != 0U) f += fh_f64_ldexp(1.0, bi - z_bit);
        bits_taken++;
    }
    if (fneg) f = -f;
    double r = f * pio2_1 + f * pio2_2;
    if (neg) {
        r = -r;
        q = (4 - q) & 3;
    }
    *out_r = r;
    return q;
}

static double fh_f64_kernel_sin(double r) {
    double r2 = r * r;
    /* Odd powers: r * (1 - r2/3! + r2^2/5! - r2^3/7! + ... + r2^8/17!) */
    double s = 1.0 / 355687428096000.0;    /* 17! */
    s = s * r2 - (1.0 / 1307674368000.0);  /* 15! */
    s = s * r2 + (1.0 / 6227020800.0);     /* 13! */
    s = s * r2 - (1.0 / 39916800.0);       /* 11! */
    s = s * r2 + (1.0 / 362880.0);         /* 9!  */
    s = s * r2 - (1.0 / 5040.0);           /* 7!  */
    s = s * r2 + (1.0 / 120.0);            /* 5!  */
    s = s * r2 - (1.0 / 6.0);              /* 3!  */
    return r + r * r2 * s;
}

static double fh_f64_kernel_cos(double r) {
    double r2 = r * r;
    /* Even powers: 1 - r2/2! + r2^2/4! - ... + r2^8/16! */
    double c = 1.0 / 20922789888000.0;     /* 16! */
    c = c * r2 - (1.0 / 87178291200.0);    /* 14! */
    c = c * r2 + (1.0 / 479001600.0);      /* 12! */
    c = c * r2 - (1.0 / 3628800.0);        /* 10! */
    c = c * r2 + (1.0 / 40320.0);          /* 8!  */
    c = c * r2 - (1.0 / 720.0);            /* 6!  */
    c = c * r2 + (1.0 / 24.0);             /* 4!  */
    c = c * r2 - 0.5;                      /* 2!  */
    return 1.0 + r2 * c;
}

static double fh_f64_sin(double x) {
    if (!fh_f64_is_finite(x)) return fh_f64_nan();
    if (x == 0.0) return x;
    double r = 0.0;
    int q = fh_f64_rem_pio2(x, &r);
    switch (q & 3) {
        case 0: return fh_f64_kernel_sin(r);
        case 1: return fh_f64_kernel_cos(r);
        case 2: return -fh_f64_kernel_sin(r);
        default: return -fh_f64_kernel_cos(r);
    }
}

static double fh_f64_cos(double x) {
    if (!fh_f64_is_finite(x)) return fh_f64_nan();
    if (x == 0.0) return 1.0;
    double r = 0.0;
    int q = fh_f64_rem_pio2(x, &r);
    switch (q & 3) {
        case 0: return fh_f64_kernel_cos(r);
        case 1: return -fh_f64_kernel_sin(r);
        case 2: return -fh_f64_kernel_cos(r);
        default: return fh_f64_kernel_sin(r);
    }
}

static double fh_f64_tan(double x) {
    if (!fh_f64_is_finite(x)) return fh_f64_nan();
    if (x == 0.0) return x;
    double r = 0.0;
    int q = fh_f64_rem_pio2(x, &r);
    double s = fh_f64_kernel_sin(r);
    double c = fh_f64_kernel_cos(r);
    if ((q & 1) == 0) return s / c;
    return -c / s;
}

static double fh_f64_exp(double x) {
    if (fh_f64_is_nan(x)) return x;
    if (x == 0.0) return 1.0;
    if (x > 709.782712893384) return fh_f64_inf();
    if (x < -745.1332191019412) return 0.0;
    double log2e = fh_f64_from_bits(0x3FF71547652B82FEULL);
    double ln2_hi = fh_f64_from_bits(FH_LN2_HI_BITS);
    double ln2_lo = fh_f64_from_bits(FH_LN2_LO_BITS);
    double fk = fh_f64_floor(x * log2e + 0.5);
    int k = (int)fk;
    double r = (x - fk * ln2_hi) - fk * ln2_lo;
    double p = 1.0 / 6227020800.0;         /* 13! */
    p = p * r + (1.0 / 479001600.0);       /* 12! */
    p = p * r + (1.0 / 39916800.0);        /* 11! */
    p = p * r + (1.0 / 3628800.0);         /* 10! */
    p = p * r + (1.0 / 362880.0);          /* 9!  */
    p = p * r + (1.0 / 40320.0);           /* 8!  */
    p = p * r + (1.0 / 5040.0);            /* 7!  */
    p = p * r + (1.0 / 720.0);             /* 6!  */
    p = p * r + (1.0 / 120.0);             /* 5!  */
    p = p * r + (1.0 / 24.0);              /* 4!  */
    p = p * r + (1.0 / 6.0);               /* 3!  */
    p = p * r + 0.5;                       /* 2!  */
    double er = 1.0 + r + r * r * p;
    return fh_f64_ldexp(er, k);
}

static double fh_f64_log(double x) {
    if (fh_f64_is_nan(x) || x < 0.0) return fh_f64_nan();
    if (x == 0.0) return fh_f64_ninf();
    if (fh_f64_is_inf(x)) return x;
    if (x == 1.0) return 0.0;
    uint64_t m = 0ULL;
    int e = 0;
    (void)fh_f64_unpack_norm(x, &m, &e);
    /* Scale f in [sqrt(1/2), sqrt(2)] */
    double f = fh_f64_ldexp((double)m, -52);
    int k = e + 52;
    if (f > fh_f64_from_bits(0x3FF6A09E667F3BCDULL)) {
        f *= 0.5;
        k++;
    }
    double u = (f - 1.0) / (f + 1.0);
    double u2 = u * u;
    double p = 1.0 / 25.0;
    p = p * u2 + (1.0 / 23.0);
    p = p * u2 + (1.0 / 21.0);
    p = p * u2 + (1.0 / 19.0);
    p = p * u2 + (1.0 / 17.0);
    p = p * u2 + (1.0 / 15.0);
    p = p * u2 + (1.0 / 13.0);
    p = p * u2 + (1.0 / 11.0);
    p = p * u2 + (1.0 / 9.0);
    p = p * u2 + (1.0 / 7.0);
    p = p * u2 + (1.0 / 5.0);
    p = p * u2 + (1.0 / 3.0);
    double ln_f = 2.0 * u * (1.0 + u2 * p);
    double ln2_hi = fh_f64_from_bits(FH_LN2_HI_BITS);
    double ln2_lo = fh_f64_from_bits(FH_LN2_LO_BITS);
    double fk = (double)k;
    return (ln_f + fk * ln2_lo) + fk * ln2_hi;
}

static double fh_f64_pow(double x, double y) {
    if (fh_f64_is_nan(y)) return fh_f64_nan();
    if (y == 0.0) return 1.0;
    if (fh_f64_is_nan(x)) return fh_f64_nan();
    double ax = fh_f64_abs(x);
    if (fh_f64_is_inf(y)) {
        if (ax == 1.0) return fh_f64_nan();
        if (ax > 1.0) return y > 0.0 ? fh_f64_inf() : 0.0;
        return y > 0.0 ? 0.0 : fh_f64_inf();
    }
    if (fh_f64_is_inf(x)) {
        if (x > 0.0) return y > 0.0 ? fh_f64_inf() : 0.0;
        int odd = fh_f64_is_odd_int(y);
        if (y > 0.0) return odd ? fh_f64_ninf() : fh_f64_inf();
        return odd ? fh_f64_neg0() : 0.0;
    }
    if (x == 0.0) {
        int odd = fh_f64_is_odd_int(y);
        int negx = fh_f64_signbit(x);
        if (y > 0.0) return (negx && odd) ? fh_f64_neg0() : 0.0;
        return (negx && odd) ? fh_f64_ninf() : fh_f64_inf();
    }
    int neg_res = 0;
    if (x < 0.0) {
        if (!fh_f64_is_int(y)) return fh_f64_nan();
        neg_res = fh_f64_is_odd_int(y);
    }
    if (y == 0.5 && x >= 0.0) return fh_f64_sqrt(x);
    if (y == -0.5 && x >= 0.0) return 1.0 / fh_f64_sqrt(x);
    if (ax == 2.0 && fh_f64_is_int(y) && y >= -2000.0 && y <= 2000.0) {
        double r = fh_f64_ldexp(1.0, (int)y);
        return neg_res ? fh_f64_neg(r) : r;
    }
    if (fh_f64_is_int(y) && fh_f64_abs(y) <= 1024.0) {
        int neg_y = y < 0.0;
        uint32_t e = (uint32_t)(neg_y ? -y : y);
        double base = ax;
        double acc = 1.0;
        while (e > 0U) {
            if (e & 1U) acc *= base;
            e >>= 1;
            if (e > 0U) base *= base;
        }
        double r = neg_y ? (1.0 / acc) : acc;
        return neg_res ? fh_f64_neg(r) : r;
    }
    double r = fh_f64_exp(y * fh_f64_log(ax));
    return neg_res ? fh_f64_neg(r) : r;
}

/* --- Fixed-Size Stack BigInt for Exact strtod, Dragon4, and toFixed --- */

#define FH_BIG_MAX 124 /* 3968 bits on stack (496 bytes), zero heap alloc */

typedef struct {
    uint32_t d[FH_BIG_MAX];
    int len;
} FhBig;

static void fh_big_zero(FhBig *b) {
    b->len = 0;
}

static void fh_big_trim(FhBig *b) {
    while (b->len > 0 && b->d[b->len - 1] == 0U) b->len--;
}

static void fh_big_set_u64(FhBig *b, uint64_t v) {
    b->len = 0;
    if (v == 0ULL) return;
    b->d[0] = (uint32_t)(v & 0xFFFFFFFFULL);
    b->d[1] = (uint32_t)(v >> 32);
    b->len = b->d[1] != 0U ? 2 : 1;
}

static int fh_big_cmp(const FhBig *a, const FhBig *b) {
    if (a->len != b->len) return a->len < b->len ? -1 : 1;
    for (int i = a->len - 1; i >= 0; i--) {
        if (a->d[i] != b->d[i]) return a->d[i] < b->d[i] ? -1 : 1;
    }
    return 0;
}

static void fh_big_add_u32(FhBig *a, uint32_t v) {
    uint64_t c = (uint64_t)v;
    int i = 0;
    while (c != 0ULL && i < FH_BIG_MAX) {
        if (i >= a->len) { a->d[i] = 0U; a->len = i + 1; }
        uint64_t s = (uint64_t)a->d[i] + c;
        a->d[i] = (uint32_t)s;
        c = s >> 32;
        i++;
    }
}

static void fh_big_add(FhBig *a, const FhBig *b) {
    int mx = a->len > b->len ? a->len : b->len;
    if (mx > FH_BIG_MAX) mx = FH_BIG_MAX;
    uint64_t c = 0ULL;
    for (int i = 0; i < mx; i++) {
        uint64_t av = i < a->len ? (uint64_t)a->d[i] : 0ULL;
        uint64_t bv = i < b->len ? (uint64_t)b->d[i] : 0ULL;
        uint64_t s = av + bv + c;
        a->d[i] = (uint32_t)s;
        c = s >> 32;
    }
    a->len = mx;
    if (c != 0ULL && a->len < FH_BIG_MAX) {
        a->d[a->len++] = (uint32_t)c;
    }
    fh_big_trim(a);
}

static void fh_big_sub(FhBig *a, const FhBig *b) {
    uint64_t borrow = 0ULL;
    for (int i = 0; i < a->len; i++) {
        uint64_t av = (uint64_t)a->d[i];
        uint64_t bv = i < b->len ? (uint64_t)b->d[i] : 0ULL;
        uint64_t sub = bv + borrow;
        if (av >= sub) {
            a->d[i] = (uint32_t)(av - sub);
            borrow = 0ULL;
        } else {
            a->d[i] = (uint32_t)((1ULL << 32) + av - sub);
            borrow = 1ULL;
        }
    }
    fh_big_trim(a);
}

static void fh_big_mul_u32(FhBig *a, uint32_t m) {
    if (a->len == 0 || m == 1U) return;
    if (m == 0U) { a->len = 0; return; }
    uint64_t c = 0ULL;
    for (int i = 0; i < a->len; i++) {
        uint64_t p = (uint64_t)a->d[i] * (uint64_t)m + c;
        a->d[i] = (uint32_t)p;
        c = p >> 32;
    }
    if (c != 0ULL && a->len < FH_BIG_MAX) {
        a->d[a->len++] = (uint32_t)c;
    }
}

static void fh_big_mul_pow10(FhBig *a, int exp10) {
    static const uint32_t p10[9] = {
        1U, 10U, 100U, 1000U, 10000U, 100000U, 1000000U, 10000000U, 100000000U
    };
    while (exp10 >= 9) {
        fh_big_mul_u32(a, 1000000000U);
        exp10 -= 9;
    }
    if (exp10 > 0) fh_big_mul_u32(a, p10[exp10]);
}

static void fh_big_shl(FhBig *a, int bits) {
    if (a->len == 0 || bits <= 0) return;
    int ws = bits / 32;
    int bs = bits % 32;
    int nlen = a->len + ws + (bs > 0 ? 1 : 0);
    if (nlen > FH_BIG_MAX) nlen = FH_BIG_MAX;
    for (int i = nlen - 1; i >= 0; i--) {
        uint32_t v = 0U;
        int si = i - ws;
        if (si >= 0 && si < a->len) {
            v = a->d[si] << bs;
            if (bs > 0 && si - 1 >= 0) {
                v |= a->d[si - 1] >> (32 - bs);
            }
        } else if (bs > 0 && si - 1 >= 0 && si - 1 < a->len) {
            v = a->d[si - 1] >> (32 - bs);
        }
        a->d[i] = v;
    }
    a->len = nlen;
    fh_big_trim(a);
}

static int fh_big_test_bit(const FhBig *a, int bit) {
    if (bit < 0) return 0;
    int w = bit / 32;
    if (w >= a->len) return 0;
    return (int)((a->d[w] >> (bit % 32)) & 1U);
}

static void fh_big_shr(FhBig *a, int bits) {
    if (a->len == 0 || bits <= 0) return;
    int ws = bits / 32;
    int bs = bits % 32;
    if (ws >= a->len) { a->len = 0; return; }
    int nlen = a->len - ws;
    for (int i = 0; i < nlen; i++) {
        uint32_t v = a->d[i + ws] >> bs;
        if (bs > 0 && i + ws + 1 < a->len) {
            v |= a->d[i + ws + 1] << (32 - bs);
        }
        a->d[i] = v;
    }
    a->len = nlen;
    fh_big_trim(a);
}

static int fh_big_bitlen(const FhBig *a) {
    if (a->len == 0) return 0;
    uint32_t top = a->d[a->len - 1];
    int b = 0;
    while (top != 0U) { b++; top >>= 1; }
    return (a->len - 1) * 32 + b;
}

/* Integer digit q = floor(num / den), replaces num with num % den (0 <= q <= 9). */
static int fh_big_div_digit(FhBig *num, const FhBig *den) {
    int q = 0;
    while (fh_big_cmp(num, den) >= 0) {
        fh_big_sub(num, den);
        q++;
        if (q == 9) break;
    }
    return q;
}

/* Divide FhBig by small divisor (<= 1e9), returns remainder. */
static uint32_t fh_big_div_u32(FhBig *a, uint32_t d) {
    uint64_t rem = 0ULL;
    for (int i = a->len - 1; i >= 0; i--) {
        uint64_t cur = (rem << 32) | (uint64_t)a->d[i];
        a->d[i] = (uint32_t)(cur / (uint64_t)d);
        rem = cur % (uint64_t)d;
    }
    fh_big_trim(a);
    return (uint32_t)rem;
}

/* --- Exact Decimal/Hex String -> IEEE-754 double --- */

static int fh_is_js_ws(unsigned char c) {
    return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f';
}

static int fh_digit_val(unsigned char c) {
    if (c >= '0' && c <= '9') return (int)(c - '0');
    if (c >= 'a' && c <= 'z') return 10 + (int)(c - 'a');
    if (c >= 'A' && c <= 'Z') return 10 + (int)(c - 'A');
    return -1;
}

static double fh_f64_parse_cstr(const char *s, int js_mode) {
    if (!s) return js_mode == 1 ? 0.0 : fh_f64_nan();
    const char *p = s;
    while (fh_is_js_ws((unsigned char)*p)) p++;
    if (*p == '\0') return js_mode == 1 ? 0.0 : fh_f64_nan();

    int neg = 0;
    if (*p == '+') p++;
    else if (*p == '-') { neg = 1; p++; }

    if (strncmp(p, "Infinity", 8) == 0) {
        p += 8;
        if (js_mode != 2) {
            while (fh_is_js_ws((unsigned char)*p)) p++;
            if (*p != '\0') return fh_f64_nan();
        }
        return neg ? fh_f64_ninf() : fh_f64_inf();
    }
    if (strncmp(p, "NaN", 3) == 0) {
        p += 3;
        if (js_mode != 2) {
            while (fh_is_js_ws((unsigned char)*p)) p++;
            if (*p != '\0') return fh_f64_nan();
        }
        return fh_f64_nan();
    }
    if (js_mode != 2 && p[0] == '0' && (p[1] == 'x' || p[1] == 'X')) {
        p += 2;
        if (fh_digit_val((unsigned char)*p) < 0 || fh_digit_val((unsigned char)*p) >= 16) {
            return fh_f64_nan();
        }
        double val = 0.0;
        while (*p != '\0') {
            int dv = fh_digit_val((unsigned char)*p);
            if (dv < 0 || dv >= 16) break;
            val = val * 16.0 + (double)dv;
            p++;
        }
        while (fh_is_js_ws((unsigned char)*p)) p++;
        if (*p != '\0') return fh_f64_nan();
        return neg ? fh_f64_neg(val) : val;
    }

    char digs[780];
    int nsig = 0;
    int seen_dot = 0;
    int seen_any = 0;
    int sticky = 0;
    int64_t frac_digits = 0;
    int64_t trailing_drop = 0;
    const char *after_num = NULL;

    while (*p != '\0') {
        unsigned char c = (unsigned char)*p;
        if (c >= '0' && c <= '9') {
            seen_any = 1;
            if (nsig == 0 && c == '0') {
                if (seen_dot) frac_digits++;
            } else if (nsig < 768) {
                digs[nsig++] = (char)c;
                if (seen_dot) frac_digits++;
            } else {
                if (c != '0') sticky = 1;
                if (!seen_dot) trailing_drop++;
            }
            p++;
        } else if (c == '.' && !seen_dot) {
            seen_dot = 1;
            p++;
        } else {
            break;
        }
    }
    if (!seen_any) return fh_f64_nan();
    after_num = p;

    int64_t exp_part = 0;
    if (*p == 'e' || *p == 'E') {
        const char *ep = p + 1;
        int eneg = 0;
        if (*ep == '+') ep++;
        else if (*ep == '-') { eneg = 1; ep++; }
        if (*ep >= '0' && *ep <= '9') {
            while (*ep >= '0' && *ep <= '9') {
                if (exp_part < 1000000) exp_part = exp_part * 10 + (int64_t)(*ep - '0');
                ep++;
            }
            if (eneg) exp_part = -exp_part;
            after_num = ep;
        }
    }
    p = after_num;
    if (js_mode != 2) {
        while (fh_is_js_ws((unsigned char)*p)) p++;
        if (*p != '\0') return fh_f64_nan();
    }
    if (nsig == 0) return neg ? fh_f64_neg0() : 0.0;

    while (nsig > 0 && digs[nsig - 1] == '0') {
        nsig--;
        trailing_drop++;
    }
    if (nsig == 0) return neg ? fh_f64_neg0() : 0.0;

    int64_t dec_exp = exp_part - frac_digits + trailing_drop;
    int64_t msb_exp = dec_exp + (int64_t)(nsig - 1);
    if (msb_exp > 309) return neg ? fh_f64_ninf() : fh_f64_inf();
    if (msb_exp < -326) return neg ? fh_f64_neg0() : 0.0;

    /* Clinger exact fast path for <= 15 digits and |dec_exp| <= 22 */
    if (nsig <= 15 && !sticky && dec_exp >= -22 && dec_exp <= 22) {
        static const double exact_p10[23] = {
            1.0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
            1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22
        };
        uint64_t uval = 0ULL;
        for (int i = 0; i < nsig; i++) uval = uval * 10ULL + (uint64_t)(digs[i] - '0');
        double dv = (double)uval;
        if (dec_exp > 0) dv *= exact_p10[dec_exp];
        else if (dec_exp < 0) dv /= exact_p10[-dec_exp];
        return neg ? fh_f64_neg(dv) : dv;
    }

    /* Exact BigInt IEEE-754 round-to-nearest-even conversion */
    FhBig num, den;
    fh_big_zero(&num);
    fh_big_zero(&den);
    fh_big_set_u64(&den, 1ULL);
    int i = 0;
    while (i < nsig) {
        int chunk = 0;
        uint32_t cv = 0U;
        uint32_t mul = 1U;
        while (i < nsig && chunk < 9) {
            cv = cv * 10U + (uint32_t)(digs[i] - '0');
            mul *= 10U;
            i++;
            chunk++;
        }
        fh_big_mul_u32(&num, mul);
        fh_big_add_u32(&num, cv);
    }
    if (sticky) {
        fh_big_mul_u32(&num, 10U);
        fh_big_add_u32(&num, 1U);
        dec_exp--;
    }
    if (dec_exp > 0) fh_big_mul_pow10(&num, (int)dec_exp);
    else if (dec_exp < 0) fh_big_mul_pow10(&den, (int)(-dec_exp));

    /* Find binary exponent bexp such that 2^bexp <= num/den < 2^(bexp+1) */
    int nb = fh_big_bitlen(&num);
    int db = fh_big_bitlen(&den);
    int bexp = nb - db;
    FhBig snum, sden;
    snum = num;
    sden = den;
    if (bexp >= 0) fh_big_shl(&sden, bexp);
    else fh_big_shl(&snum, -bexp);
    while (fh_big_cmp(&snum, &sden) < 0) {
        bexp--;
        fh_big_shl(&snum, 1);
    }
    while (1) {
        FhBig twice = sden;
        fh_big_shl(&twice, 1);
        if (fh_big_cmp(&snum, &twice) >= 0) {
            bexp++;
            sden = twice;
        } else {
            break;
        }
    }
    if (bexp > 1023) return neg ? fh_f64_ninf() : fh_f64_inf();
    int shift_bits = 52;
    if (bexp < -1022) {
        /* Subnormal target: LSB is 2^(-1074) */
        shift_bits = bexp + 1074;
        if (shift_bits < -1) return neg ? fh_f64_neg0() : 0.0;
        bexp = -1023;
    }
    /* Scale numerator/denominator for exact quotient bits */
    snum = num;
    sden = den;
    int target_e = (bexp == -1023) ? -1074 : (bexp - 52);
    if (target_e >= 0) fh_big_shl(&sden, target_e);
    else fh_big_shl(&snum, -target_e);

    uint64_t q = 0ULL;
    for (int bit = 53; bit >= 0; bit--) {
        FhBig sd = sden;
        fh_big_shl(&sd, bit);
        if (fh_big_cmp(&snum, &sd) >= 0) {
            fh_big_sub(&snum, &sd);
            q |= (1ULL << bit);
        }
    }
    /* Round-to-nearest-even comparing 2 * remainder vs sden */
    FhBig rem2 = snum;
    fh_big_shl(&rem2, 1);
    int cmp = fh_big_cmp(&rem2, &sden);
    if (cmp > 0 || (cmp == 0 && (q & 1ULL) != 0ULL)) q++;
    if (bexp == -1023) {
        if (q >= (1ULL << 52)) {
            bexp = -1022;
        }
    } else if (q >= (1ULL << 53)) {
        q >>= 1;
        bexp++;
    }
    if (bexp > 1023) return neg ? fh_f64_ninf() : fh_f64_inf();
    uint64_t out_bits = (neg ? 0x8000000000000000ULL : 0ULL);
    if (bexp == -1023) {
        out_bits |= (q & 0x000FFFFFFFFFFFFFULL);
    } else {
        out_bits |= ((uint64_t)(bexp + 1023) << 52) | (q & 0x000FFFFFFFFFFFFFULL);
    }
    return fh_f64_from_bits(out_bits);
}

/* --- Exact ECMAScript Number::toString (Dragon4 shortest round-trip) --- */

static size_t fh_append_str(char *out, size_t pos, size_t cap, const char *s) {
    while (*s && pos + 1U < cap) out[pos++] = *s++;
    return pos;
}

static size_t fh_append_u64(char *out, size_t pos, size_t cap, uint64_t v) {
    char tmp[24];
    int n = 0;
    if (v == 0ULL) tmp[n++] = '0';
    while (v > 0ULL) {
        tmp[n++] = (char)('0' + (int)(v % 10ULL));
        v /= 10ULL;
    }
    while (n > 0 && pos + 1U < cap) out[pos++] = tmp[--n];
    return pos;
}

static void fh_f64_format_digits_js(char *out, size_t cap, int neg, const char *dig, int ndig, int n) {
    size_t pos = 0U;
    if (neg && pos + 1U < cap) out[pos++] = '-';
    if (ndig <= n && n <= 21) {
        for (int i = 0; i < ndig && pos + 1U < cap; i++) out[pos++] = dig[i];
        for (int i = ndig; i < n && pos + 1U < cap; i++) out[pos++] = '0';
    } else if (0 < n && n <= 21) {
        for (int i = 0; i < n && pos + 1U < cap; i++) out[pos++] = dig[i];
        if (pos + 1U < cap) out[pos++] = '.';
        for (int i = n; i < ndig && pos + 1U < cap; i++) out[pos++] = dig[i];
    } else if (-6 < n && n <= 0) {
        pos = fh_append_str(out, pos, cap, "0.");
        for (int i = 0; i < -n && pos + 1U < cap; i++) out[pos++] = '0';
        for (int i = 0; i < ndig && pos + 1U < cap; i++) out[pos++] = dig[i];
    } else {
        if (pos + 1U < cap) out[pos++] = dig[0];
        if (ndig > 1) {
            if (pos + 1U < cap) out[pos++] = '.';
            for (int i = 1; i < ndig && pos + 1U < cap; i++) out[pos++] = dig[i];
        }
        if (pos + 1U < cap) out[pos++] = 'e';
        int e = n - 1;
        if (e >= 0) {
            if (pos + 1U < cap) out[pos++] = '+';
            pos = fh_append_u64(out, pos, cap, (uint64_t)e);
        } else {
            if (pos + 1U < cap) out[pos++] = '-';
            pos = fh_append_u64(out, pos, cap, (uint64_t)(0 - e));
        }
    }
    out[pos] = '\0';
}

static void fh_f64_format_js(double x, char *out, size_t cap, int json_mode) {
    if (fh_f64_is_nan(x) || fh_f64_is_inf(x)) {
        size_t pos = 0U;
        if (json_mode) pos = fh_append_str(out, 0U, cap, "null");
        else if (fh_f64_is_nan(x)) pos = fh_append_str(out, 0U, cap, "NaN");
        else pos = fh_append_str(out, 0U, cap, fh_f64_signbit(x) ? "-Infinity" : "Infinity");
        if (cap > 0U) out[pos] = '\0';
        return;
    }
    if (x == 0.0) {
        out[0] = '0';
        out[1] = '\0';
        return;
    }
    int neg = fh_f64_signbit(x);
    double ax = fh_f64_abs(x);

    /* Fast path for exact integer values in [1, 2^53 - 1] */
    uint64_t u = fh_f64_to_bits(ax);
    int bexp = (int)((u >> 52) & 0x7FFU);
    uint64_t frac = u & 0x000FFFFFFFFFFFFFULL;
    if (bexp >= 1023 && bexp < 1075) {
        int exp = bexp - 1023;
        uint64_t frac_mask = (1ULL << (52 - exp)) - 1ULL;
        if ((frac & frac_mask) == 0ULL) {
            uint64_t iv = ((1ULL << 52) | frac) >> (52 - exp);
            size_t pos = 0U;
            if (neg) out[pos++] = '-';
            pos = fh_append_u64(out, pos, cap, iv);
            out[pos] = '\0';
            return;
        }
    }

    /* Dragon4 exact shortest round-trip decimal */
    int unequal = (frac == 0ULL && bexp > 1);
    uint64_t m = (bexp == 0) ? frac : ((1ULL << 52) | frac);
    int e = (bexp == 0) ? -1074 : (bexp - 1075);
    int even = ((m & 1ULL) == 0ULL);

    FhBig r, s, mp, mm;
    fh_big_set_u64(&r, m);
    fh_big_set_u64(&s, 1ULL);
    fh_big_set_u64(&mp, 1ULL);
    fh_big_set_u64(&mm, 1ULL);
    if (e >= 0) {
        if (unequal) {
            fh_big_shl(&r, e + 2);
            fh_big_set_u64(&s, 4ULL);
            fh_big_shl(&mp, e + 1);
            fh_big_shl(&mm, e);
        } else {
            fh_big_shl(&r, e + 1);
            fh_big_set_u64(&s, 2ULL);
            fh_big_shl(&mp, e);
            fh_big_shl(&mm, e);
        }
    } else {
        if (unequal) {
            fh_big_shl(&r, 2);
            fh_big_shl(&s, 2 - e);
            fh_big_set_u64(&mp, 2ULL);
            fh_big_set_u64(&mm, 1ULL);
        } else {
            fh_big_shl(&r, 1);
            fh_big_shl(&s, 1 - e);
            fh_big_set_u64(&mp, 1ULL);
            fh_big_set_u64(&mm, 1ULL);
        }
    }

    /* Estimate k such that 0.1 <= r/s * 10^(-k) < 1 */
    int msb_exp = e + (bexp == 0 ? (fh_big_bitlen(&r) - 2) : 52);
    int k = (int)((msb_exp * 30103LL) / 100000LL);
    if (k > 0) fh_big_mul_pow10(&s, k);
    else if (k < 0) {
        fh_big_mul_pow10(&r, -k);
        fh_big_mul_pow10(&mp, -k);
        fh_big_mul_pow10(&mm, -k);
    }

    for (;;) {
        FhBig r10 = r;
        fh_big_mul_u32(&r10, 10U);
        if (fh_big_cmp(&r10, &s) < 0) {
            k--;
            r = r10;
            fh_big_mul_u32(&mp, 10U);
            fh_big_mul_u32(&mm, 10U);
        } else {
            break;
        }
    }
    for (;;) {
        FhBig rhi = r;
        fh_big_add(&rhi, &mp);
        int hc = fh_big_cmp(&rhi, &s);
        if (even ? (hc >= 0) : (hc > 0)) {
            k++;
            fh_big_mul_u32(&s, 10U);
        } else {
            break;
        }
    }

    char dig[32];
    int ndig = 0;
    while (ndig < 24) {
        fh_big_mul_u32(&r, 10U);
        int q = fh_big_div_digit(&r, &s);
        fh_big_mul_u32(&mp, 10U);
        fh_big_mul_u32(&mm, 10U);
        int lc = fh_big_cmp(&r, &mm);
        int low = even ? (lc <= 0) : (lc < 0);
        FhBig rhi = r;
        fh_big_add(&rhi, &mp);
        int hc = fh_big_cmp(&rhi, &s);
        int high = even ? (hc >= 0) : (hc > 0);
        if (!low && !high) {
            dig[ndig++] = (char)('0' + q);
        } else if (low && !high) {
            dig[ndig++] = (char)('0' + q);
            break;
        } else if (!low && high) {
            q++;
            if (q == 10) {
                int idx = ndig - 1;
                while (idx >= 0 && dig[idx] == '9') idx--;
                if (idx < 0) { dig[0] = '1'; ndig = 1; k++; }
                else { dig[idx]++; ndig = idx + 1; }
            } else {
                dig[ndig++] = (char)('0' + q);
            }
            break;
        } else {
            FhBig r2 = r;
            fh_big_shl(&r2, 1);
            int tc = fh_big_cmp(&r2, &s);
            int inc = (tc > 0) || (tc == 0 && (q & 1) != 0);
            if (inc) q++;
            if (q == 10) {
                int idx = ndig - 1;
                while (idx >= 0 && dig[idx] == '9') idx--;
                if (idx < 0) { dig[0] = '1'; ndig = 1; k++; }
                else { dig[idx]++; ndig = idx + 1; }
            } else {
                dig[ndig++] = (char)('0' + q);
            }
            break;
        }
    }
    fh_f64_format_digits_js(out, cap, neg, dig, ndig, k);
}

static void fh_f64_format_radix(double x, int radix, char *out, size_t cap) {
    static const char digits[] = "0123456789abcdefghijklmnopqrstuvwxyz";
    if (radix == 10) { fh_f64_format_js(x, out, cap, 0); return; }
    if (!fh_f64_is_finite(x) || x == 0.0) { fh_f64_format_js(x, out, cap, 0); return; }
    int neg = fh_f64_signbit(x);
    double ax = fh_f64_abs(x);
    double ip = fh_f64_floor(ax);
    double fp = ax - ip;
    char ibuf[1200];
    int in = 0;
    if (ip == 0.0) {
        ibuf[in++] = '0';
    } else {
        double dr = (double)radix;
        while (ip >= 1.0 && in < (int)sizeof(ibuf) - 1) {
            double rem = fh_f64_fmod(ip, dr);
            int di = (int)rem;
            if (di < 0 || di >= radix) di = 0;
            ibuf[in++] = digits[di];
            ip = fh_f64_floor(ip / dr);
        }
    }
    size_t pos = 0U;
    if (neg && pos + 1U < cap) out[pos++] = '-';
    while (in > 0 && pos + 1U < cap) out[pos++] = ibuf[--in];
    if (fp > 0.0 && pos + 1U < cap) {
        out[pos++] = '.';
        int max_f = 54;
        double dr = (double)radix;
        while (fp > 0.0 && max_f-- > 0 && pos + 1U < cap) {
            fp *= dr;
            int di = (int)fh_f64_floor(fp);
            if (di >= radix) di = radix - 1;
            out[pos++] = digits[di];
            fp -= (double)di;
        }
    }
    out[pos] = '\0';
}

/* Exact ECMAScript Number.prototype.toFixed(digits) for 0 <= digits <= 100. */
static void fh_f64_format_fixed(double x, int digits, char *out, size_t cap) {
    if (fh_f64_is_nan(x)) { (void)fh_append_str(out, 0U, cap, "NaN"); out[3] = '\0'; return; }
    if (fh_f64_is_inf(x)) {
        const char *s = fh_f64_signbit(x) ? "-Infinity" : "Infinity";
        size_t sl = strlen(s);
        memcpy(out, s, sl + 1U);
        return;
    }
    if (digits < 0) digits = 0;
    if (digits > 100) digits = 100;
    if (x == 0.0) {
        size_t pos = 0U;
        out[pos++] = '0';
        if (digits > 0) {
            out[pos++] = '.';
            for (int i = 0; i < digits && pos + 1U < cap; i++) out[pos++] = '0';
        }
        out[pos] = '\0';
        return;
    }
    if (fh_f64_abs(x) >= 1e21) {
        fh_f64_format_js(x, out, cap, 0);
        return;
    }
    int neg = fh_f64_signbit(x);
    double ax = fh_f64_abs(x);
    uint64_t m = 0ULL;
    int e = 0;
    (void)fh_f64_unpack_norm(ax, &m, &e);
    FhBig num;
    fh_big_set_u64(&num, m);
    fh_big_mul_pow10(&num, digits);
    if (e > 0) {
        fh_big_shl(&num, e);
    } else if (e < 0) {
        int shift = -e;
        int half_up = fh_big_test_bit(&num, shift - 1);
        fh_big_shr(&num, shift);
        if (half_up) fh_big_add_u32(&num, 1U);
    }
    char rbuf[256];
    int rn = 0;
    while (num.len > 0 && rn < (int)sizeof(rbuf) - 1) {
        uint32_t rem = fh_big_div_u32(&num, 10U);
        rbuf[rn++] = (char)('0' + (int)rem);
    }
    if (rn == 0) rbuf[rn++] = '0';
    size_t pos = 0U;
    if (neg && pos + 1U < cap) out[pos++] = '-';
    if (digits == 0) {
        for (int i = rn - 1; i >= 0 && pos + 1U < cap; i--) out[pos++] = rbuf[i];
    } else if (rn <= digits) {
        if (pos + 1U < cap) out[pos++] = '0';
        if (pos + 1U < cap) out[pos++] = '.';
        for (int i = 0; i < digits - rn && pos + 1U < cap; i++) out[pos++] = '0';
        for (int i = rn - 1; i >= 0 && pos + 1U < cap; i--) out[pos++] = rbuf[i];
    } else {
        for (int i = rn - 1; i >= digits && pos + 1U < cap; i--) out[pos++] = rbuf[i];
        if (pos + 1U < cap) out[pos++] = '.';
        for (int i = digits - 1; i >= 0 && pos + 1U < cap; i--) out[pos++] = rbuf[i];
    }
    out[pos] = '\0';
}

/* --- Exported folio_f64_* Bridge API (all <= 8 int32_t params) --- */

int32_t folio_f64_parse(int32_t pool_id, int32_t str_h, int32_t js_mode) {
    char *s = fh_dup_cstr(str_h, NULL);
    if (!s) return js_mode == 1 ? FH_F64_C_ZERO : FH_F64_C_NAN;
    double d = fh_f64_parse_cstr(s, js_mode);
    free(s);
    return fh_f64_store(pool_id, d);
}

int32_t folio_f64_parse_int(int32_t pool_id, int32_t str_h, int32_t radix) {
    char *s = fh_dup_cstr(str_h, NULL);
    if (!s) return FH_F64_C_NAN;
    const char *p = s;
    while (fh_is_js_ws((unsigned char)*p)) p++;
    int neg = 0;
    if (*p == '+') p++;
    else if (*p == '-') { neg = 1; p++; }
    int r = radix;
    if (r == 0) {
        if (p[0] == '0' && (p[1] == 'x' || p[1] == 'X')) { r = 16; p += 2; }
        else r = 10;
    } else if (r == 16 && p[0] == '0' && (p[1] == 'x' || p[1] == 'X')) {
        p += 2;
    } else if (r < 2 || r > 36) {
        free(s);
        return FH_F64_C_NAN;
    }
    int got = 0;
    double acc = 0.0;
    double dr = (double)r;
    while (*p != '\0') {
        int dv = fh_digit_val((unsigned char)*p);
        if (dv < 0 || dv >= r) break;
        acc = acc * dr + (double)dv;
        got = 1;
        p++;
    }
    free(s);
    if (!got) return FH_F64_C_NAN;
    return fh_f64_store(pool_id, neg ? fh_f64_neg(acc) : acc);
}

int32_t folio_f64_bin(int32_t pool_id, int32_t op,
                      int32_t a_pool, int32_t a_tag, int32_t a_val,
                      int32_t b_pool, int32_t b_tag, int32_t b_val) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    double b = fh_f64_load(b_pool, b_tag, b_val);
    double r = 0.0;
    switch (op) {
        case 0: r = a + b; break;
        case 1: r = a - b; break;
        case 2: r = a * b; break;
        case 3: r = a / b; break;
        case 4: r = fh_f64_fmod(a, b); break;
        case 5: r = fh_f64_pow(a, b); break;
        case 6:
            if (fh_f64_is_nan(a) || fh_f64_is_nan(b)) r = fh_f64_nan();
            else if (a == 0.0 && b == 0.0) r = (fh_f64_signbit(a) || fh_f64_signbit(b)) ? fh_f64_neg0() : 0.0;
            else r = (b < a) ? b : a;
            break;
        case 7:
            if (fh_f64_is_nan(a) || fh_f64_is_nan(b)) r = fh_f64_nan();
            else if (a == 0.0 && b == 0.0) r = (!fh_f64_signbit(a) || !fh_f64_signbit(b)) ? 0.0 : fh_f64_neg0();
            else r = (b > a) ? b : a;
            break;
        default: r = fh_f64_nan(); break;
    }
    return fh_f64_store(pool_id, r);
}

int32_t folio_f64_unary(int32_t pool_id, int32_t op,
                        int32_t a_pool, int32_t a_tag, int32_t a_val) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    double r = 0.0;
    switch (op) {
        case 0:  r = fh_f64_neg(a); break;
        case 1:  r = fh_f64_abs(a); break;
        case 2:  r = fh_f64_floor(a); break;
        case 3:  r = fh_f64_ceil(a); break;
        case 4:  r = fh_f64_round_js(a); break;
        case 5:  r = fh_f64_trunc(a); break;
        case 6:  r = fh_f64_sqrt(a); break;
        case 7:  r = fh_f64_sin(a); break;
        case 8:  r = fh_f64_cos(a); break;
        case 9:  r = fh_f64_tan(a); break;
        case 10: r = fh_f64_exp(a); break;
        case 11: r = fh_f64_log(a); break;
        case 12: r = fh_f64_sign_js(a); break;
        default: r = fh_f64_nan(); break;
    }
    return fh_f64_store(pool_id, r);
}

int32_t folio_f64_cmp(int32_t a_pool, int32_t a_tag, int32_t a_val,
                      int32_t b_pool, int32_t b_tag, int32_t b_val,
                      int32_t mode) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    double b = fh_f64_load(b_pool, b_tag, b_val);
    int na = fh_f64_is_nan(a);
    int nb = fh_f64_is_nan(b);
    switch (mode) {
        case 0: /* === */
            if (na || nb) return 0;
            return a == b ? 1 : 0;
        case 1: /* Object.is (SameValue) */
            if (na && nb) return 1;
            if (na || nb) return 0;
            if (a == 0.0 && b == 0.0) return fh_f64_signbit(a) == fh_f64_signbit(b) ? 1 : 0;
            return a == b ? 1 : 0;
        case 2: /* SameValueZero (Map/Set/includes) */
            if (na && nb) return 1;
            if (na || nb) return 0;
            return a == b ? 1 : 0;
        case 3: return (!na && !nb && a < b) ? 1 : 0;
        case 4: return (!na && !nb && a <= b) ? 1 : 0;
        case 5: return (!na && !nb && a > b) ? 1 : 0;
        case 6: return (!na && !nb && a >= b) ? 1 : 0;
        default: return 0;
    }
}

int32_t folio_f64_eq_str(int32_t a_pool, int32_t a_tag, int32_t a_val, int32_t str_h) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    char *s = fh_dup_cstr(str_h, NULL);
    double b = s ? fh_f64_parse_cstr(s, 1) : 0.0;
    free(s);
    if (fh_f64_is_nan(a) || fh_f64_is_nan(b)) return 0;
    return a == b ? 1 : 0;
}

int32_t folio_f64_pred(int32_t a_pool, int32_t a_tag, int32_t a_val, int32_t pred) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    switch (pred) {
        case 0: return (!fh_f64_is_nan(a) && a != 0.0) ? 1 : 0;
        case 1: return fh_f64_is_nan(a) ? 1 : 0;
        case 2: return fh_f64_is_finite(a) ? 1 : 0;
        case 3: return fh_f64_is_int(a) ? 1 : 0;
        case 4:
            if (!fh_f64_is_finite(a)) return 0;
            if (a >= 2147483647.0) return 2147483647;
            if (a <= -2147483648.0) return (-2147483647 - 1);
            return (int32_t)fh_f64_trunc(a);
        default: return 0;
    }
}

int32_t folio_f64_to_str(int32_t a_pool, int32_t a_tag, int32_t a_val, int32_t mode) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    char buf[1280];
    buf[0] = '\0';
    if (mode == 1) {
        fh_f64_format_js(a, buf, sizeof(buf), 1);
    } else if (mode >= 2 && mode <= 36) {
        fh_f64_format_radix(a, mode, buf, sizeof(buf));
    } else {
        fh_f64_format_js(a, buf, sizeof(buf), 0);
    }
    return fh_make_cstr_handle(buf);
}

int32_t folio_f64_to_fixed(int32_t a_pool, int32_t a_tag, int32_t a_val, int32_t digits) {
    double a = fh_f64_load(a_pool, a_tag, a_val);
    char buf[320];
    buf[0] = '\0';
    fh_f64_format_fixed(a, digits, buf, sizeof(buf));
    return fh_make_cstr_handle(buf);
}



