import Foundation

// Pure (Foundation-only) health logic, unit-tested by Tests/macos/main.swift:
//  - Accessibility (TCC) trust state machine: what to do when the grant is missing at launch, is
//    lost while running, or comes back (release held buttons, warning icon, persistent HUD,
//    one gentle buzz per episode, recovery).
//  - Menu bar icon state.
//  - Launch prompt cooldown (KeepAlive restarts must not re-open the system prompt every 5 s).
//  - Single-instance lock decision (flock on ~/Library/Caches/GamepadMouseBar/instance.lock).
//  - Code-signing identity selection and designated requirement (mirrors scripts/signing-lib.sh)
//    and classification of the running app's own requirement for the launch log.
// The AppKit / AX / launchd / Security glue lives in main.swift and toast.swift.

// MARK: - Accessibility trust state machine

enum AccessibilityTrustState: Equatable {
    case unknown      // before the first check at launch
    case trusted
    case untrusted
}

/// Why the warning is up: never granted (fresh install / first launch after a re-sign) vs. lost
/// while running (revoked in System Settings, or TCC dropped the entry after an update).
enum AccessibilityAlertReason: Equatable {
    case missingAtLaunch
    case lost
}

enum AccessibilityTransition: Equatable {
    case none
    case launchTrusted
    case launchUntrusted
    case lost        // trusted -> untrusted
    case restored    // untrusted -> trusted
}

struct AccessibilityHealthActions: Equatable {
    var transition: AccessibilityTransition = .none
    /// Release held virtual mouse buttons (left / right drag) right now.
    var releaseButtons = false
    /// The menu bar icon must be redrawn (warning <-> normal).
    var updateIcon = false
    /// Show the persistent warning HUD with this reason (nil = leave the HUD alone).
    var showAlert: AccessibilityAlertReason? = nil
    /// Remove the persistent warning HUD.
    var hideAlert = false
    /// Play the gentle "permission lost" buzz on the controller.
    var buzz = false
    /// On recovery: a button was held when the grant was lost and its mouse-up may have been
    /// dropped by the window server, so post one mouse-up per button (and release modifiers).
    var flushStuckInput = false
    /// One line for the log (nil = nothing worth logging).
    var logLine: String? = nil

    var isEmpty: Bool { self == AccessibilityHealthActions() }
}

/// Fed with every AXIsProcessTrusted() poll (launch + every 0.25 s). Repeated polls in the same
/// state produce no actions, so the HUD / buzz never repeat for the same episode.
///
/// Policy:
///  - Entering untrusted (launch or lost): release buttons, warning icon.
///  - The HUD is shown while untrusted and no stream client is frontmost (a stream does not need
///    Accessibility and the pill must not sit over the game). It comes back when the stream leaves.
///  - One buzz per episode, only outside stream passthrough (the stream owns the haptics) and only
///    once a controller is there to feel it (at launch the pads usually connect a moment later).
///  - Recovery: clear the HUD, normal icon, flush stuck input if a button was held at loss time.
struct AccessibilityHealth {
    private(set) var state: AccessibilityTrustState = .unknown
    private(set) var reason: AccessibilityAlertReason? = nil
    private(set) var alertShown = false
    private(set) var buzzedThisEpisode = false
    private(set) var buttonsHeldAtLoss = false

    var warning: Bool { state == .untrusted }

    mutating func update(trusted: Bool, streamPassthrough: Bool, padAvailable: Bool, buttonsHeld: Bool) -> AccessibilityHealthActions {
        var a = AccessibilityHealthActions()
        let next: AccessibilityTrustState = trusted ? .trusted : .untrusted
        switch (state, next) {
        case (.unknown, .trusted):
            a.transition = .launchTrusted
            a.updateIcon = true
            a.logLine = "accessibility: trusted at launch"
        case (.unknown, .untrusted):
            a.transition = .launchUntrusted
            reason = .missingAtLaunch
        case (.trusted, .untrusted):
            a.transition = .lost
            reason = .lost
        case (.untrusted, .trusted):
            a.transition = .restored
            a.updateIcon = true
            a.flushStuckInput = buttonsHeldAtLoss
            if alertShown { a.hideAlert = true }
            a.logLine = "accessibility: permission restored; warning cleared"
                + (buttonsHeldAtLoss ? ", flushing stuck mouse buttons / modifiers" : "")
            alertShown = false
            buzzedThisEpisode = false
            buttonsHeldAtLoss = false
            reason = nil
        default:
            break
        }
        state = next
        if a.transition == .launchUntrusted || a.transition == .lost {
            a.releaseButtons = true
            a.updateIcon = true
            alertShown = false
            buzzedThisEpisode = false
            buttonsHeldAtLoss = buttonsHeld
            a.logLine = a.transition == .lost
                ? "accessibility: permission LOST (trusted -> untrusted); released buttons, warning HUD + icon"
                    + (buttonsHeld ? " (a mouse button was held)" : "")
                : "accessibility: NOT trusted at launch; warning HUD + icon"
        }
        guard state == .untrusted else { return a }

        // Untrusted: no virtual button may stay down (the tick guard calls this every frame too).
        if buttonsHeld { a.releaseButtons = true }
        let wantAlert = !streamPassthrough
        if wantAlert && !alertShown {
            a.showAlert = reason ?? .lost
            alertShown = true
        } else if !wantAlert && alertShown {
            a.hideAlert = true
            alertShown = false
        }
        if !streamPassthrough && padAvailable && !buzzedThisEpisode {
            a.buzz = true
            buzzedThisEpisode = true
        }
        return a
    }
}

/// Text of the persistent warning HUD. Language follows the app (PadRegistry.chinese).
enum AccessibilityAlertText {
    static func title(_ reason: AccessibilityAlertReason, chinese: Bool) -> String {
        switch reason {
        case .lost:
            return chinese ? "辅助功能权限已失效，请在系统设置中重新打开"
                           : "Accessibility permission lost. Re-enable it in System Settings"
        case .missingAtLaunch:
            return chinese ? "辅助功能权限未开启，请在系统设置中打开"
                           : "Accessibility permission needed. Enable it in System Settings"
        }
    }
}

/// The "permission lost" buzz: three soft voiceOff settles, 0.22 s apart. Built from an existing
/// intent (no new waveform, so HD haptics stay identical to Windows) but with a rhythm no other
/// feedback uses.
enum AccessibilityAlertHaptic {
    static let intent: FeedbackIntent = .voiceOff
    static let pulseOffsets: [TimeInterval] = [0, 0.22, 0.44]
}

// MARK: - Menu bar icon

enum MenuBarIconState: Equatable {
    case active, inactive, warning

    /// Missing Accessibility wins over everything: the app cannot move the cursor, so it must never
    /// look "active".
    static func resolve(trusted: Bool, active: Bool) -> MenuBarIconState {
        if !trusted { return .warning }
        return active ? .active : .inactive
    }
}

// MARK: - Launch prompt cooldown

/// AXIsProcessTrustedWithOptions(prompt: true) opens a system prompt. With KeepAlive a crash loop
/// would re-open it every 5 s, so prompt at most once per cooldown.
enum AccessibilityPromptPolicy {
    static let defaultsKey = "accessibility.lastPromptAt"
    static let cooldown: TimeInterval = 600

    static func shouldPrompt(lastPromptAt: Date?, now: Date, cooldown: TimeInterval = cooldown) -> Bool {
        guard let last = lastPromptAt else { return true }
        let age = now.timeIntervalSince(last)
        // A clock that jumped backwards (age < 0) must not suppress the prompt forever.
        return age < 0 || age >= cooldown
    }
}

// MARK: - Single instance

enum InstanceLockAttempt: Equatable {
    case acquired
    case heldByOther
    case failed(errno: Int32)   // could not open / lock the file at all
}

enum InstanceLockDecision: Equatable {
    /// Start up. `locked == false`: the lock could not be taken for a reason other than another
    /// instance holding it; fail open (running unguarded beats not running at all on the couch).
    case run(locked: Bool)
    case retry(after: TimeInterval)
    /// Another instance holds the lock: exit(0), so KeepAlive (SuccessfulExit=false) does not spin.
    case exitDuplicate
}

/// flock(LOCK_EX | LOCK_NB) on a file in ~/Library/Caches/GamepadMouseBar, held (fd kept open,
/// O_CLOEXEC) for the process lifetime. The kernel drops the lock the moment the holder dies, so a
/// stale file never blocks a launch. A holder that is still exiting (install.sh, launchd restart
/// right after a crash, a double-click while the old copy quits) is waited for up to `waitBudget`.
enum SingleInstancePolicy {
    static let waitBudget: TimeInterval = 3.0
    static let retryInterval: TimeInterval = 0.1

    static func lockURL(home: URL) -> URL {
        home.appendingPathComponent("Library/Caches/GamepadMouseBar/instance.lock")
    }

    static func decide(_ attempt: InstanceLockAttempt, elapsed: TimeInterval) -> InstanceLockDecision {
        switch attempt {
        case .acquired: return .run(locked: true)
        case .failed: return .run(locked: false)
        case .heldByOther:
            return elapsed + retryInterval <= waitBudget ? .retry(after: retryInterval) : .exitDuplicate
        }
    }

    /// The holder writes "pid\n" into the lock file (diagnostics only, never trusted for locking).
    static func parsePID(_ text: String) -> Int32? {
        guard let pid = Int32(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 0 else { return nil }
        return pid
    }
}

// MARK: - Code signing (mirrors scripts/signing-lib.sh; same goldens in scripts/test-signing.sh)

enum SigningMode: Equatable {
    case stable(identity: String, commonName: String)   // identity = SHA-1 hash to pass to codesign
    case adhoc(reason: String)
    case error(String)                                   // explicit GMB_SIGN_IDENTITY not usable
}

enum SigningPolicy {
    static let bundleID = "io.github.jackliu27.GamepadMouseBar"
    static let defaultCommonName = "GamepadMouseBar Local Signing"

    /// The stable designated requirement: bundle id + certificate CN, no cdhash, so every rebuild
    /// signed with the same local certificate keeps the TCC (Accessibility) grant.
    static func designatedRequirement(bundleID: String = bundleID, commonName: String) -> String {
        "designated => identifier \"\(bundleID)\" and certificate leaf[subject.CN] = \"\(commonName)\""
    }

    /// Valid identities from `security find-identity -v -p codesigning`, e.g.
    /// `  1) 0123...ABCD "GamepadMouseBar Local Signing"` -> (hash, name).
    static func parseIdentities(_ output: String) -> [(hash: String, name: String)] {
        var result: [(hash: String, name: String)] = []
        for raw in output.split(separator: "\n") {
            let line = raw.trimmingCharacters(in: .whitespaces)
            guard let paren = line.firstIndex(of: ")"), line[line.startIndex..<paren].allSatisfy({ $0.isNumber }),
                  !line[line.startIndex..<paren].isEmpty else { continue }
            let rest = line[line.index(after: paren)...].trimmingCharacters(in: .whitespaces)
            guard let space = rest.firstIndex(of: " ") else { continue }
            let hash = String(rest[rest.startIndex..<space])
            guard hash.count == 40, hash.allSatisfy({ $0.isHexDigit }) else { continue }
            var name = rest[space...].trimmingCharacters(in: .whitespaces)
            guard name.hasPrefix("\""), name.hasSuffix("\""), name.count >= 2 else { continue }
            name = String(name.dropFirst().dropLast())
            // find-identity appends " (CSSMERR_...)" only without -v; such lines end in ")", not ".
            result.append((hash: hash.uppercased(), name: name))
        }
        return result
    }

    /// env: GMB_SIGN_IDENTITY ("" / unset = auto, "-" = force ad-hoc, a CN or a SHA-1 hash).
    /// Auto: the default CN if it is a valid identity in the keychain, else ad-hoc (CI).
    /// An explicit identity that is not found is an error, never a silent ad-hoc fallback (that
    /// would quietly reset Accessibility on the next install).
    static func choose(envIdentity: String?, findIdentityOutput: String, defaultCommonName: String = defaultCommonName) -> SigningMode {
        let ids = parseIdentities(findIdentityOutput)
        let env = (envIdentity ?? "").trimmingCharacters(in: .whitespaces)
        if env == "-" { return .adhoc(reason: "GMB_SIGN_IDENTITY=- (forced ad-hoc)") }
        if env.isEmpty {
            if let m = ids.first(where: { $0.name == defaultCommonName }) {
                return .stable(identity: m.hash, commonName: m.name)
            }
            return .adhoc(reason: "no \"\(defaultCommonName)\" code signing identity in the keychain")
        }
        if let m = ids.first(where: { $0.name == env || $0.hash == env.uppercased() }) {
            return .stable(identity: m.hash, commonName: m.name)
        }
        return .error("GMB_SIGN_IDENTITY=\"\(env)\" is not a valid code signing identity (security find-identity -v -p codesigning)")
    }

    enum Kind: Equatable {
        case stable(commonName: String)
        case adhoc
        case other
    }

    /// Classify a requirement string (`codesign -d -r-` / SecRequirementCopyString). Ad-hoc builds
    /// have an implicit `cdhash H"..."` requirement (shown as `# designated => cdhash ...`).
    static func classify(requirement: String) -> Kind {
        var r = requirement.trimmingCharacters(in: .whitespacesAndNewlines)
        if r.hasPrefix("#") { r = String(r.dropFirst()).trimmingCharacters(in: .whitespaces) }
        if r.hasPrefix("designated =>") { r = String(r.dropFirst("designated =>".count)).trimmingCharacters(in: .whitespaces) }
        if r.hasPrefix("cdhash ") || r.isEmpty { return .adhoc }
        let marker = "certificate leaf[subject.CN] = \""
        if let range = r.range(of: marker) {
            let tail = r[range.upperBound...]
            if let end = tail.firstIndex(of: "\"") { return .stable(commonName: String(tail[tail.startIndex..<end])) }
        }
        return .other
    }
}
