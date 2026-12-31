#import "GMBCrashGuard.h"

#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

// See GMBCrashGuard.h. Everything the handler reads is prepared before it can run.

static char gLogPath[1024];
static long gUTCOffsetSeconds = 0;          // local time = UTC + offset (captured at install)
static volatile sig_atomic_t gHandling = 0;
static char gAltStack[131072];               // SIGSTKSZ on macOS; static, so no allocation

static const int kSignals[] = { SIGABRT, SIGSEGV, SIGBUS, SIGILL, SIGTRAP };

// MARK: signal-safe formatting into a fixed buffer

typedef struct {
    char bytes[512];
    size_t len;
} GMBLine;

static void lineAppend(GMBLine *line, const char *s) {
    while (*s && line->len < sizeof(line->bytes) - 1) { line->bytes[line->len++] = *s++; }
}

static void lineAppendUInt(GMBLine *line, unsigned long long v, int minDigits) {
    char tmp[24];
    int n = 0;
    do { tmp[n++] = (char)('0' + (v % 10)); v /= 10; } while (v > 0 && n < (int)sizeof(tmp));
    while (n < minDigits && n < (int)sizeof(tmp)) { tmp[n++] = '0'; }
    while (n > 0 && line->len < sizeof(line->bytes) - 1) { line->bytes[line->len++] = tmp[--n]; }
}

static void lineAppendInt(GMBLine *line, long long v) {
    if (v < 0) { lineAppend(line, "-"); lineAppendUInt(line, (unsigned long long)(-(v + 1)) + 1ULL, 1); }
    else { lineAppendUInt(line, (unsigned long long)v, 1); }
}

/// "yyyy-MM-dd HH:mm:ss" (same shape as log()) from epoch seconds, pure integer arithmetic
/// (days-from-civil inverse, H. Hinnant). Shifted by the UTC offset captured at install.
static void lineAppendTimestamp(GMBLine *line, long long epoch) {
    long long t = epoch + gUTCOffsetSeconds;
    long long days = t >= 0 ? t / 86400 : -((-t + 86399) / 86400);
    long long secs = t - days * 86400;
    long long z = days + 719468;
    long long era = (z >= 0 ? z : z - 146096) / 146097;
    long long doe = z - era * 146097;
    long long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    long long y = yoe + era * 400;
    long long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    long long mp = (5 * doy + 2) / 153;
    long long d = doy - (153 * mp + 2) / 5 + 1;
    long long m = mp < 10 ? mp + 3 : mp - 9;
    if (m <= 2) { y += 1; }
    lineAppendUInt(line, (unsigned long long)(y < 0 ? 0 : y), 4); lineAppend(line, "-");
    lineAppendUInt(line, (unsigned long long)m, 2); lineAppend(line, "-");
    lineAppendUInt(line, (unsigned long long)d, 2); lineAppend(line, " ");
    lineAppendUInt(line, (unsigned long long)(secs / 3600), 2); lineAppend(line, ":");
    lineAppendUInt(line, (unsigned long long)((secs % 3600) / 60), 2); lineAppend(line, ":");
    lineAppendUInt(line, (unsigned long long)(secs % 60), 2);
}

static const char *signalName(int sig) {
    switch (sig) {
        case SIGABRT: return "SIGABRT (abort: uncaught exception / assertion)";
        case SIGSEGV: return "SIGSEGV (bad memory access)";
        case SIGBUS:  return "SIGBUS (bad memory access)";
        case SIGILL:  return "SIGILL (illegal instruction)";
        case SIGTRAP: return "SIGTRAP (Swift runtime trap: index out of range / nil unwrap / precondition)";
        default:      return "signal";
    }
}

static void restoreDefault(int sig) {
    struct sigaction sa;
    memset(&sa, 0, sizeof(sa));
    sa.sa_handler = SIG_DFL;
    sigemptyset(&sa.sa_mask);
    sigaction(sig, &sa, NULL);
}

static void gmbCrashHandler(int sig, siginfo_t *info, void *context) {
    (void)context;
    int savedErrno = errno;
    if (!gHandling) {
        gHandling = 1;
        GMBLine line;
        line.len = 0;
        lineAppendTimestamp(&line, (long long)time(NULL));
        lineAppend(&line, " FATAL signal ");
        lineAppendInt(&line, sig);
        lineAppend(&line, " ");
        lineAppend(&line, signalName(sig));
        if (info && (sig == SIGSEGV || sig == SIGBUS)) {
            lineAppend(&line, " at 0x");
            unsigned long long a = (unsigned long long)(uintptr_t)info->si_addr;
            char hex[17];
            int n = 0;
            do { int nib = (int)(a & 0xF); hex[n++] = (char)(nib < 10 ? '0' + nib : 'a' + nib - 10); a >>= 4; } while (a && n < 16);
            while (n > 0 && line.len < sizeof(line.bytes) - 1) { line.bytes[line.len++] = hex[--n]; }
        }
        lineAppend(&line, "; pid ");
        lineAppendInt(&line, (long long)getpid());
        lineAppend(&line, "; see ~/Library/Logs/DiagnosticReports for the stack (KeepAlive restarts the app)\n");
        int fd = open(gLogPath, O_WRONLY | O_APPEND | O_CREAT | O_CLOEXEC, 0644);
        if (fd >= 0) {
            size_t off = 0;
            while (off < line.len) {
                ssize_t w = write(fd, line.bytes + off, line.len - off);
                if (w > 0) { off += (size_t)w; }
                else if (w < 0 && errno == EINTR) { continue; }
                else { break; }
            }
            close(fd);
        }
    }
    // Hand the signal back to the system: default action, re-raised. The signal is blocked while
    // this handler runs, so it is delivered (and the process dies with the usual crash report)
    // as soon as the handler returns; a hardware fault would also simply fault again.
    restoreDefault(sig);
    errno = savedErrno;
    raise(sig);
}

BOOL GMBInstallCrashSignalHandlers(const char *logPath) {
    if (!logPath) { return NO; }
    size_t n = strlen(logPath);
    if (n == 0 || n >= sizeof(gLogPath)) { return NO; }
    memcpy(gLogPath, logPath, n);
    gLogPath[n] = '\0';

    time_t now = time(NULL);
    struct tm local;
    if (localtime_r(&now, &local)) { gUTCOffsetSeconds = local.tm_gmtoff; }

    stack_t ss;
    memset(&ss, 0, sizeof(ss));
    ss.ss_sp = gAltStack;
    ss.ss_size = sizeof(gAltStack);
    ss.ss_flags = 0;
    BOOL altStack = sigaltstack(&ss, NULL) == 0;

    BOOL any = NO;
    for (size_t i = 0; i < sizeof(kSignals) / sizeof(kSignals[0]); i++) {
        struct sigaction sa;
        memset(&sa, 0, sizeof(sa));
        sa.sa_sigaction = gmbCrashHandler;
        sigemptyset(&sa.sa_mask);
        sa.sa_flags = SA_SIGINFO | (altStack ? SA_ONSTACK : 0);
        if (sigaction(kSignals[i], &sa, NULL) == 0) { any = YES; }
    }
    return any;
}
