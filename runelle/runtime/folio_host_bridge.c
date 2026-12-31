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
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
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

/* --- Fast RFC 2083 RGBA PNG Encoder (Filter 0 + Hash-Chain LZ77 + Fixed Huffman DEFLATE) --- */

static uint32_t g_fh_crc_tbl[256];
static int g_fh_crc_init = 0;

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
    uint32_t bits;
    int nbits;
    int oom;
} FhBitWriter;

static void fh_bw_reserve(FhBitWriter *bw, size_t extra) {
    if (bw->oom) return;
    if (bw->len + extra <= bw->cap) return;
    size_t ncap = bw->cap ? bw->cap * 2U : 4096U;
    while (ncap < bw->len + extra) {
        if (ncap > ((size_t)1U << 29)) {
            bw->oom = 1;
            return;
        }
        ncap *= 2U;
    }
    uint8_t *nb = (uint8_t *)realloc(bw->buf, ncap);
    if (!nb) {
        bw->oom = 1;
        return;
    }
    bw->buf = nb;
    bw->cap = ncap;
}

static void fh_bw_put_byte(FhBitWriter *bw, uint8_t b) {
    if (bw->len < bw->cap) {
        bw->buf[bw->len++] = b;
        return;
    }
    fh_bw_reserve(bw, 1U);
    if (!bw->oom) bw->buf[bw->len++] = b;
}

static void fh_bw_put_bits(FhBitWriter *bw, uint32_t val, int n) {
    bw->bits |= (val << bw->nbits);
    bw->nbits += n;
    while (bw->nbits >= 8) {
        fh_bw_put_byte(bw, (uint8_t)(bw->bits & 0xFFU));
        bw->bits >>= 8;
        bw->nbits -= 8;
    }
}

static void fh_bw_flush_align(FhBitWriter *bw) {
    if (bw->nbits > 0) {
        fh_bw_put_byte(bw, (uint8_t)(bw->bits & 0xFFU));
        bw->bits = 0;
        bw->nbits = 0;
    }
}

static uint32_t fh_bitrev(uint32_t code, int n) {
    uint32_t r = 0;
    for (int i = 0; i < n; i++) {
        r = (r << 1) | (code & 1U);
        code >>= 1;
    }
    return r;
}

static void fh_emit_fixed_lit(FhBitWriter *bw, uint32_t sym) {
    if (sym <= 143U) {
        fh_bw_put_bits(bw, fh_bitrev(0x30U + sym, 8), 8);
    } else if (sym <= 255U) {
        fh_bw_put_bits(bw, fh_bitrev(0x190U + (sym - 144U), 9), 9);
    } else if (sym <= 279U) {
        fh_bw_put_bits(bw, fh_bitrev(sym - 256U, 7), 7);
    } else {
        fh_bw_put_bits(bw, fh_bitrev(0xC0U + (sym - 280U), 8), 8);
    }
}

static void fh_emit_match(FhBitWriter *bw, uint32_t mlen, uint32_t mdist) {
    static const uint16_t lbase[29] = {
        3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
        35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258
    };
    static const uint8_t lextra[29] = {
        0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2,
        3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
    };
    static const uint16_t dbase[30] = {
        1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
        257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145,
        8193, 12289, 16385, 24577
    };
    static const uint8_t dextra[30] = {
        0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6,
        7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
    };
    int li = 0;
    for (int i = 28; i >= 0; i--) {
        if (mlen >= lbase[i]) {
            li = i;
            break;
        }
    }
    fh_emit_fixed_lit(bw, 257U + (uint32_t)li);
    if (lextra[li]) {
        fh_bw_put_bits(bw, mlen - lbase[li], lextra[li]);
    }
    int di = 0;
    for (int i = 29; i >= 0; i--) {
        if (mdist >= dbase[i]) {
            di = i;
            break;
        }
    }
    fh_bw_put_bits(bw, fh_bitrev((uint32_t)di, 5), 5);
    if (dextra[di]) {
        fh_bw_put_bits(bw, mdist - dbase[di], dextra[di]);
    }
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

int32_t folio_png_encode_rgba(int32_t pix_h, int32_t width, int32_t height) {
    if (pix_h <= 0 || width <= 0 || height <= 0 || width > 8192 || height > 8192) return -1;
    uint64_t npix64 = (uint64_t)width * (uint64_t)height;
    if (npix64 > (uint64_t)(INT32_MAX / 4)) return -1;
    size_t pix_bytes = (size_t)(npix64 * 4ULL);
    if ((size_t)r4_len(pix_h) < pix_bytes) return -1;

    uint8_t *pix = (uint8_t *)malloc(pix_bytes);
    if (!pix) return -1;
    size_t pwords = pix_bytes / 4U;
    for (size_t i = 0; i < pwords; i++) {
        uint32_t w = (uint32_t)r4_get32(pix_h, (int32_t)i);
        memcpy(pix + i * 4U, &w, 4U);
    }

    size_t stride = (size_t)width * 4U;
    size_t raw_stride = stride + 1U;
    size_t raw_len = raw_stride * (size_t)height;
    uint8_t *raw = (uint8_t *)malloc(raw_len);
    if (!raw) {
        free(pix);
        return -1;
    }
    for (int32_t y = 0; y < height; y++) {
        size_t dst = (size_t)y * raw_stride;
        raw[dst] = 0U; /* filter: None */
        memcpy(raw + dst + 1U, pix + (size_t)y * stride, stride);
    }
    free(pix);

    /* Adler-32 over unfiltered scanlines (NMAX=5552 deferred modulo) */
    uint32_t s1 = 1U, s2 = 0U;
    size_t ai = 0;
    while (ai < raw_len) {
        size_t blk = raw_len - ai;
        if (blk > 5552U) blk = 5552U;
        for (size_t k = 0; k < blk; k++) {
            s1 += raw[ai + k];
            s2 += s1;
        }
        s1 %= 65521U;
        s2 %= 65521U;
        ai += blk;
    }
    uint32_t adler = (s2 << 16) | s1;

    /* Compress with single-table hash LZ77 + fixed Huffman DEFLATE */
    int32_t *head = (int32_t *)malloc(16384U * sizeof(int32_t));
    if (!head) {
        free(raw);
        return -1;
    }
    for (size_t i = 0; i < 16384U; i++) head[i] = -1;

    FhBitWriter bw;
    memset(&bw, 0, sizeof(bw));
    fh_bw_reserve(&bw, raw_len + 4096U);
    fh_bw_put_byte(&bw, 0x78U);
    fh_bw_put_byte(&bw, 0x01U);
    /* BFINAL=1, BTYPE=01 (fixed Huffman) */
    fh_bw_put_bits(&bw, 1U, 1);
    fh_bw_put_bits(&bw, 1U, 2);

    size_t pos = 0;
    while (pos < raw_len && !bw.oom) {
        uint32_t best_len = 0;
        uint32_t best_dist = 0;
        if (pos + 3U <= raw_len) {
            uint32_t h = fh_hash3(raw + pos);
            int32_t cand = head[h];
            head[h] = (int32_t)pos;
            if (cand >= 0) {
                size_t dist = pos - (size_t)cand;
                if (dist > 0U && dist <= 32768U) {
                    size_t max_m = raw_len - pos;
                    if (max_m > 258U) max_m = 258U;
                    size_t m = 0;
                    while (m + 8U <= max_m) {
                        uint64_t a, b;
                        memcpy(&a, raw + (size_t)cand + m, 8U);
                        memcpy(&b, raw + pos + m, 8U);
                        if (a != b) break;
                        m += 8U;
                    }
                    while (m < max_m && raw[(size_t)cand + m] == raw[pos + m]) m++;
                    if (m >= 3U) {
                        best_len = (uint32_t)m;
                        best_dist = (uint32_t)dist;
                    }
                }
            }
        }
        if (best_len >= 3U) {
            fh_emit_match(&bw, best_len, best_dist);
            pos += best_len;
        } else {
            fh_emit_fixed_lit(&bw, raw[pos]);
            pos++;
        }
    }
    free(head);
    free(raw);
    fh_emit_fixed_lit(&bw, 256U);
    fh_bw_flush_align(&bw);
    uint8_t ad[4];
    fh_put_be32(ad, adler);
    for (int i = 0; i < 4; i++) fh_bw_put_byte(&bw, ad[i]);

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
    ihdr[8] = 8U;  /* bit depth */
    ihdr[9] = 6U;  /* RGBA */
    ihdr[10] = 0U; /* deflate */
    ihdr[11] = 0U; /* adaptive filter */
    ihdr[12] = 0U; /* no interlace */
    fh_write_chunk(out, &off, "IHDR", ihdr, 13U);
    fh_write_chunk(out, &off, "IDAT", bw.buf, bw.len);
    fh_write_chunk(out, &off, "IEND", NULL, 0U);
    free(bw.buf);

    int32_t res_h = fh_make_handle(out, out_len);
    free(out);
    return res_h;
}

/* --- Fast Pixel Fill & Clipped Alpha Blit Helpers ---
 * Uses the exact same premultiplied RGBA8 byte layout as stdlib/stage4/canvas2d.runelle.
 */

static int32_t g_clip_on = 0;
static int32_t g_clip_x0 = 0, g_clip_y0 = 0, g_clip_x1 = 0, g_clip_y1 = 0;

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

int32_t folio_px_fill_rect(int32_t px_h, int32_t w, int32_t h, int32_t x, int32_t y, int32_t rw, int32_t rh, int32_t rgba) {
    if (px_h <= 0 || w <= 0 || h <= 0 || rw <= 0 || rh <= 0) return 0;
    int32_t cx0 = 0, cy0 = 0, cx1 = w, cy1 = h;
    if (g_clip_on) {
        if (g_clip_x0 > cx0) cx0 = g_clip_x0;
        if (g_clip_y0 > cy0) cy0 = g_clip_y0;
        if (g_clip_x1 < cx1) cx1 = g_clip_x1;
        if (g_clip_y1 < cy1) cy1 = g_clip_y1;
    }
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
    if (sa == 0U) return 0;
    if (sa == 255U) {
        uint32_t packed = sr | (sg << 8) | (sb << 16) | 0xFF000000U;
        for (int32_t py = y0; py < y1; py++) {
            int32_t row = py * w;
            for (int32_t px = x0; px < x1; px++) {
                (void)r4_set32(px_h, row + px, (int32_t)packed);
            }
        }
        return 0;
    }
    uint32_t pr = (sr * sa + 127U) / 255U;
    uint32_t pg = (sg * sa + 127U) / 255U;
    uint32_t pb = (sb * sa + 127U) / 255U;
    uint32_t inv = 255U - sa;
    for (int32_t py = y0; py < y1; py++) {
        int32_t row = py * w;
        for (int32_t px = x0; px < x1; px++) {
            uint32_t dst = (uint32_t)r4_get32(px_h, row + px);
            uint32_t dr = dst & 255U;
            uint32_t dg = (dst >> 8) & 255U;
            uint32_t db = (dst >> 16) & 255U;
            uint32_t da = (dst >> 24) & 255U;
            uint32_t or_ = pr + (dr * inv + 127U) / 255U; if (or_ > 255U) or_ = 255U;
            uint32_t og = pg + (dg * inv + 127U) / 255U; if (og > 255U) og = 255U;
            uint32_t ob = pb + (db * inv + 127U) / 255U; if (ob > 255U) ob = 255U;
            uint32_t oa = sa + (da * inv + 127U) / 255U; if (oa > 255U) oa = 255U;
            uint32_t out = or_ | (og << 8) | (ob << 16) | (oa << 24);
            (void)r4_set32(px_h, row + px, (int32_t)out);
        }
    }
    return 0;
}

int32_t folio_px_blit(int32_t dst_h, int32_t dw, int32_t dh, int32_t src_h, int32_t sw, int32_t sh, int32_t dx, int32_t dy) {
    if (dst_h <= 0 || src_h <= 0 || dw <= 0 || dh <= 0 || sw <= 0 || sh <= 0) return 0;
    int32_t cx0 = 0, cy0 = 0, cx1 = dw, cy1 = dh;
    if (g_clip_on) {
        if (g_clip_x0 > cx0) cx0 = g_clip_x0;
        if (g_clip_y0 > cy0) cy0 = g_clip_y0;
        if (g_clip_x1 < cx1) cx1 = g_clip_x1;
        if (g_clip_y1 < cy1) cy1 = g_clip_y1;
    }
    for (int32_t sy = 0; sy < sh; sy++) {
        int32_t ty = dy + sy;
        if (ty < cy0 || ty >= cy1) continue;
        int32_t srow = sy * sw;
        int32_t drow = ty * dw;
        for (int32_t sx = 0; sx < sw; sx++) {
            int32_t tx = dx + sx;
            if (tx < cx0 || tx >= cx1) continue;
            uint32_t sp = (uint32_t)r4_get32(src_h, srow + sx);
            uint32_t sa = (sp >> 24) & 255U;
            if (sa == 0U) continue;
            if (sa == 255U) {
                (void)r4_set32(dst_h, drow + tx, (int32_t)sp);
            } else {
                uint32_t dp = (uint32_t)r4_get32(dst_h, drow + tx);
                uint32_t inv = 255U - sa;
                uint32_t sr = sp & 255U, sg = (sp >> 8) & 255U, sb = (sp >> 16) & 255U;
                uint32_t dr = dp & 255U, dg = (dp >> 8) & 255U, db = (dp >> 16) & 255U, da = (dp >> 24) & 255U;
                uint32_t or_ = sr + (dr * inv + 127U) / 255U; if (or_ > 255U) or_ = 255U;
                uint32_t og = sg + (dg * inv + 127U) / 255U; if (og > 255U) og = 255U;
                uint32_t ob = sb + (db * inv + 127U) / 255U; if (ob > 255U) ob = 255U;
                uint32_t oa = sa + (da * inv + 127U) / 255U; if (oa > 255U) oa = 255U;
                (void)r4_set32(dst_h, drow + tx, (int32_t)(or_ | (og << 8) | (ob << 16) | (oa << 24)));
            }
        }
    }
    return 0;
}

int32_t folio_px_probe_diff(int32_t px_h, int32_t w, int32_t h) {
    if (px_h <= 0 || w <= 0 || h <= 0) return 0;
    uint32_t bg = (uint32_t)r4_get32(px_h, (h - 1) * w + (w - 1));
    int32_t n = w * h;
    int32_t diff = 0;
    for (int32_t i = 0; i < n; i++) {
        if ((uint32_t)r4_get32(px_h, i) != bg) diff++;
    }
    return diff;
}
