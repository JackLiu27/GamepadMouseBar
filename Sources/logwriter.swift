import Foundation

// MARK: - Log file writer (P0-9): off the 144 Hz main thread, long-lived fd, bounded rotation
//
// log() used to open / seek / write / close the file and build a DateFormatter on the CALLING
// thread for every line, under a lock shared with the background queues: a slow disk stalled the
// cursor. Now log() only captures the time and enqueues; one serial utility queue formats and
// appends through a long-lived O_APPEND descriptor.
//   - Thread-safe, callable from any thread. One FIFO queue: lines keep their enqueue order.
//   - The file was removed / replaced (Console "clear", logrotate, a second instance rotating):
//     the inode check before each write reopens the path.
//   - Rotation: GamepadMouseBar.log -> GamepadMouseBar.log.1 (one backup) when it would exceed
//     5 MB (LogRotationPolicy in hardeninglogic.swift, same numbers as Windows).
//   - POSIX calls only: no NSFileHandle API that raises an NSException on an I/O error.
//   - Crash last words (installUncaughtExceptionLogger, GMBCrashGuard.m) never go through this
//     queue: they open the path with O_APPEND and write directly, so they cannot deadlock with it.
//     `flush` lets the uncaught-exception logger and exit paths drain what is queued (bounded,
//     and a no-op when called on the log queue itself).

final class LogWriter {
    static let defaultURL = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent("Library/Logs/GamepadMouseBar.log")
    static let shared = LogWriter(path: defaultURL.path)

    let path: String
    let backupPath: String
    let maxBytes: Int64

    private let queue = DispatchQueue(label: "io.github.jackliu27.GamepadMouseBar.log", qos: .utility)
    private let onQueueKey = DispatchSpecificKey<Bool>()

    // Everything below: `queue` only.
    private var fd: Int32 = -1
    private var inode: UInt64 = 0
    private var device: Int64 = 0
    private var size: Int64 = 0
    private var nextRotationAttemptAt: Int64 = 0
    private lazy var formatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd HH:mm:ss"
        return f
    }()

    init(path: String, maxBytes: Int64 = LogRotationPolicy.appMaxBytes) {
        self.path = path
        self.backupPath = LogRotationPolicy.backupPath(path)
        self.maxBytes = maxBytes
        queue.setSpecific(key: onQueueKey, value: true)
    }

    /// Any thread. Never blocks on file I/O.
    func append(_ message: String) {
        let date = Date()
        queue.async { [self] in
            let line = "\(formatter.string(from: date)) \(message)\n"
            writeLine(Array(line.utf8))
        }
    }

    /// Waits (at most `timeout` seconds) until every line queued so far is written. Returns at
    /// once when called on the log queue itself.
    func flush(timeout: Double = 1.0) {
        if DispatchQueue.getSpecific(key: onQueueKey) == true { return }
        let done = DispatchSemaphore(value: 0)
        queue.async { done.signal() }
        _ = done.wait(timeout: .now() + timeout)
    }

    // MARK: queue

    private func writeLine(_ bytes: [UInt8]) {
        ensureOpen()
        let count = Int64(bytes.count)
        if size >= nextRotationAttemptAt && LogRotationPolicy.shouldRotate(currentBytes: size, appendBytes: count, maxBytes: maxBytes) {
            // Someone else may have rotated already: trust the disk, not our counter.
            refreshSize()
            if LogRotationPolicy.shouldRotate(currentBytes: size, appendBytes: count, maxBytes: maxBytes) { rotate() }
        }
        guard fd >= 0 else { return }
        var written = 0
        bytes.withUnsafeBytes { raw in
            guard let base = raw.baseAddress else { return }
            while written < raw.count {
                let w = Darwin.write(fd, base + written, raw.count - written)
                if w > 0 {
                    written += w
                } else if w < 0 && errno == EINTR {
                    continue
                } else {
                    break
                }
            }
        }
        if written < bytes.count {
            // Disk full / descriptor gone: reopen (and re-stat) on the next line.
            closeFile()
        }
        size += Int64(written)
    }

    private func ensureOpen() {
        if fd >= 0 {
            var st = stat()
            if stat(path, &st) != 0 || UInt64(st.st_ino) != inode || Int64(st.st_dev) != device {
                closeFile()   // removed or replaced under us: start a fresh file at the path
            }
        }
        guard fd < 0 else { return }
        let opened = open(path, O_WRONLY | O_APPEND | O_CREAT | O_CLOEXEC, 0o644)
        guard opened >= 0 else { return }
        fd = opened
        var st = stat()
        if fstat(opened, &st) == 0 {
            inode = UInt64(st.st_ino)
            device = Int64(st.st_dev)
            size = Int64(st.st_size)
        } else {
            size = 0
        }
    }

    private func refreshSize() {
        var st = stat()
        if stat(path, &st) == 0 { size = Int64(st.st_size) } else { size = 0 }
    }

    private func rotate() {
        closeFile()
        if rename(path, backupPath) == 0 {
            nextRotationAttemptAt = 0
        } else {
            nextRotationAttemptAt = size + LogRotationPolicy.retryAfterBytes
        }
        ensureOpen()
    }

    private func closeFile() {
        if fd >= 0 { close(fd) }
        fd = -1
    }
}
