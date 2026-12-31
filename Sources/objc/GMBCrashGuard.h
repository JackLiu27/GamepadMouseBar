// GMBCrashGuard: async-signal-safe "last words" for fatal signals (P0-6).
//
// A Swift trap (array index out of range, force unwrap of nil, precondition: SIGTRAP on arm64),
// abort() (SIGABRT, e.g. after an uncaught NSException), a bad access (SIGSEGV / SIGBUS) or an
// illegal instruction (SIGILL) used to leave nothing in ~/Library/Logs/GamepadMouseBar.log; only the
// system crash report knew. The handler appends ONE line to the log and then lets the crash
// continue exactly as before (default action restored, signal re-raised), so the crash report and
// launchd's KeepAlive restart are unchanged.
//
// Signal safety: the handler only uses open / write / close / sigaction / raise / getpid / time
// and integer arithmetic on static buffers. No malloc, no Objective-C / Swift runtime, no locks, no
// stdio, no localtime (the UTC offset is captured once at install time). It never touches the
// background log queue (logwriter.swift), so it cannot deadlock with it.
//
// Not part of scripts/test-macos.sh (pure Foundation sources only).

#import <Foundation/Foundation.h>

NS_ASSUME_NONNULL_BEGIN

/// Installs the handler for SIGABRT, SIGSEGV, SIGBUS, SIGILL, SIGTRAP (on an alternate signal stack
/// on the calling thread, so a main-thread stack overflow still gets its line). `logPath` is copied
/// into a static buffer (paths longer than 1023 bytes disable the handler). Call once, early, on
/// the main thread. Returns NO if nothing was installed.
FOUNDATION_EXPORT BOOL GMBInstallCrashSignalHandlers(const char *logPath);

NS_ASSUME_NONNULL_END
