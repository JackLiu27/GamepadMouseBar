import Foundation

// MARK: - Voice input: pause-proof transcript, seamless rollover, keepalive, haptics, HUD (pure)
//
// Foundation only, unit tested by scripts/test-macos.sh. Used by the speech pipeline that serves
// BOTH local dictation on the Mac desktop and remote dictation while streaming to the PC
// (voicerelay.swift records + recognizes, voicerelayapp.swift routes the result), so the two feel
// identical: same recognizer, same accumulation, same rollover, same 10-minute cap, no silence
// stop, a live caption (Mac Dynamic Island locally, the PC's HUD when streaming) and the same
// start / done / error haptics (Mac haptics locally, the PC's haptics when streaming).
//
// Why an accumulator: SFSpeechRecognizer can start a fresh segment after a pause of ~1.5-3 s:
// result.bestTranscription.formattedString then holds only the words said after the pause.
// Overwriting the latest partial with it (the old code: latestPartial = text) erased everything
// said before the pause, in the live caption and in the typed text. And every recognition task
// ends after ~60 s (isFinal / a task-limit error), which used to end the whole session.

// MARK: Text joining

enum VoiceTextJoin {
    /// CJK ideographs, kana, hangul, CJK / full-width punctuation and forms: no spaces around them.
    static func isCJK(_ c: Character) -> Bool {
        guard let u = c.unicodeScalars.first?.value else { return false }
        switch u {
        case 0x2E80...0x9FFF,     // radicals, CJK punctuation (3000-303F), kana, ideographs
             0xAC00...0xD7AF,     // hangul
             0xF900...0xFAFF,     // compatibility ideographs
             0xFE30...0xFE4F,     // CJK compatibility forms
             0xFF00...0xFFEF,     // full-width forms
             0x20000...0x3FFFF:   // extensions
            return true
        default:
            return false
        }
    }

    /// Latin punctuation that attaches to the word before it.
    static let closingPunctuation: Set<Character> = [",", ".", "!", "?", ";", ":", ")", "]", "}", "%", "'", "\"", "…"]
    static let openingPunctuation: Set<Character> = ["(", "[", "{", "\"", "'"]

    static func needsSpace(between a: Character, and b: Character) -> Bool {
        if isCJK(a) || isCJK(b) { return false }
        if a.isWhitespace || b.isWhitespace { return false }
        if closingPunctuation.contains(b) { return false }
        if openingPunctuation.contains(a) { return false }
        return true
    }

    /// Joins segments into one text: no space between CJK, one space between Latin words, an overlap
    /// the recognizer repeated at the boundary (the same >= 2 CJK characters, or the same whole
    /// Latin word(s), ending one segment and starting the next) appears once.
    static func join(_ parts: [String]) -> String {
        var out = ""
        for raw in parts {
            var p = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if p.isEmpty { continue }
            if out.isEmpty { out = p; continue }
            p = dropOverlap(previous: out, next: p)
            if p.isEmpty { continue }
            if let a = out.last, let b = p.first, needsSpace(between: a, and: b) { out += " " }
            out += p
        }
        return out
    }

    static let maxOverlap = 12

    /// `next` without a prefix that repeats the end of `previous`.
    static func dropOverlap(previous: String, next: String) -> String {
        let a = Array(previous), b = Array(next)
        let limit = min(maxOverlap, a.count, b.count)
        guard limit >= 2 else { return next }
        for k in stride(from: limit, through: 2, by: -1) {
            let tail = a[(a.count - k)...]
            let head = b[..<k]
            guard Array(tail) == Array(head) else { continue }
            let allCJK = head.allSatisfy { isCJK($0) || $0.isPunctuation }
            if allCJK {
                if head.contains(where: { isCJK($0) && !$0.isPunctuation }) { return String(b[k...]) }
                continue
            }
            // Latin: only whole words (word boundary before the tail and after the head).
            let beforeTail = a.count - k - 1
            let boundaryBefore = beforeTail < 0 || !(a[beforeTail].isLetter || a[beforeTail].isNumber)
            let boundaryAfter = k >= b.count || !(b[k].isLetter || b[k].isNumber)
            let wholeWord = (tail.first.map { $0.isLetter || $0.isNumber } ?? false)
            if boundaryBefore && boundaryAfter && wholeWord {
                return String(b[k...]).trimmingCharacters(in: .whitespaces)
            }
        }
        return next
    }

    /// For comparing transcripts: no whitespace / punctuation / symbols, lowercased. A revision that
    /// only adds punctuation ("今天天气很好" -> "今天天气很好。") is the same text.
    static func normalized(_ s: String) -> [Character] {
        var out: [Character] = []
        out.reserveCapacity(s.count)
        for c in s.lowercased() where !(c.isWhitespace || c.isPunctuation || c.isSymbol) { out.append(c) }
        return out
    }

    /// Smallest edit distance between `a` and any prefix of `b` (new words appended to `b` cost
    /// nothing): how much of the old transcript was changed. Each side capped at `cap` characters.
    static func prefixEditDistance(_ a: [Character], _ b: [Character], cap: Int = 400) -> Int {
        let x = Array(a.prefix(cap)), y = Array(b.prefix(cap))
        if x.isEmpty { return 0 }
        if y.isEmpty { return x.count }
        var prev = Array(0...y.count)   // distance(x[0..<0], y[0..<j]) = j
        var cur = [Int](repeating: 0, count: y.count + 1)
        for i in 1...x.count {
            cur[0] = i
            for j in 1...y.count {
                let substitute = prev[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1)
                cur[j] = min(substitute, prev[j] + 1, cur[j - 1] + 1)
            }
            swap(&prev, &cur)
        }
        return prev.min() ?? x.count
    }

    /// Longest common subsequence length (two-row DP), each side capped at `cap` characters (the
    /// start of `a`, where a reset drops text, and the start of `b`).
    static func lcs(_ a: [Character], _ b: [Character], cap: Int = 400) -> Int {
        let x = Array(a.prefix(cap)), y = Array(b.prefix(cap))
        if x.isEmpty || y.isEmpty { return 0 }
        var prev = [Int](repeating: 0, count: y.count + 1)
        var cur = prev
        for i in 1...x.count {
            for j in 1...y.count {
                cur[j] = x[i - 1] == y[j - 1] ? prev[j - 1] + 1 : max(prev[j], cur[j - 1])
            }
            swap(&prev, &cur)
        }
        return prev[y.count]
    }
}

// MARK: Pause-reset detection

struct VoicePauseResetTuning: Equatable {
    /// No change of the recognized words for this long (wall clock) = the user paused; a transcript
    /// that then lost most of the old words is a reset, not a revision.
    var pauseGap: Double = 1.0
    /// Without a pause: LCS(old, new) / old length at or above this is the same utterance, revised
    /// (homophone fixes at the start / end of a short phrase keep most characters).
    var revisionKeep: Double = 0.5
    /// After a pause only a small edit is a revision: the old text turns into a prefix of the new one
    /// with at most max(1, this share of its length) character edits (a late homophone fix, or an
    /// earlier word revised while new words are appended). Anything else is a fresh segment.
    /// (LCS alone is not enough after a pause: "第一句话" -> "第二句" shares 第 and 句.)
    var pauseEditShare: Double = 0.34
    /// A long transcript (>= this many characters) that drops to half or less at once is a reset even
    /// without a measurable pause (no recognizer revision throws half the sentence away).
    var abruptShrinkMinChars: Int = 8
    /// Segment timestamps (seconds of task audio): tolerance when comparing them.
    var timestampSlack: Double = 0.25
}

enum VoicePauseReset {
    /// Did the recognizer start a fresh segment (old text no longer in `next`)?
    /// - Parameters:
    ///   - previousFirst / previousEnd: first segment start / last segment end of the previous
    ///     transcript (task audio seconds), nil when unknown (partials often report 0).
    ///   - nextFirst: first segment start of the new transcript, nil when unknown.
    ///   - gap: wall-clock seconds since the words of the previous transcript last changed.
    static func isReset(previous: String, next: String, previousFirst: Double?, previousEnd: Double?,
                        nextFirst: Double?, gap: Double, tuning: VoicePauseResetTuning = VoicePauseResetTuning()) -> Bool {
        let p = VoiceTextJoin.normalized(previous), n = VoiceTextJoin.normalized(next)
        if p.isEmpty { return false }
        if n.isEmpty { return true }
        // Growing (or unchanged) text is the same utterance, whatever the timestamps say.
        if n.count >= p.count && Array(n.prefix(p.count)) == p { return false }
        // Timestamps: the new transcript starts where the old one ended (it covers none of the old
        // audio), and later than the old one started.
        if let nf = nextFirst, let pe = previousEnd, let pf = previousFirst,
           nf >= pe - tuning.timestampSlack, nf > pf + tuning.timestampSlack {
            return true
        }
        if gap >= tuning.pauseGap {
            // The user paused: a revision is a small edit of the old text (plus any new words).
            let allowed = max(1.0, tuning.pauseEditShare * Double(p.count))
            return Double(VoiceTextJoin.prefixEditDistance(p, n)) > allowed
        }
        let keep = Double(VoiceTextJoin.lcs(p, n)) / Double(p.count)
        if keep >= tuning.revisionKeep { return false }   // a revision: most of the old text is still there
        if p.count >= tuning.abruptShrinkMinChars && n.count * 2 <= p.count { return true }
        return false                                      // a quick rewrite: self-correction
    }
}

// MARK: Accumulator

/// Accumulates one dictation session across pause resets and recognition-task rollovers.
/// Each recognition task is one generation (slot): committed segments + the active segment. The full
/// text is every slot in generation order, joined. Updates of a generation that was never begun or
/// is already finished (a superseded task's late callback) are ignored.
struct VoiceTranscriptAccumulator {
    let tuning: VoicePauseResetTuning

    private struct Slot {
        let generation: Int
        var committed: [String] = []
        var active = ""
        var activeWords: [Character] = []
        var activeFirst: Double?
        var activeEnd: Double?
        var changedAt: Double
        var finished = false

        var text: String { VoiceTextJoin.join(committed + [active]) }
    }

    private var slots: [Slot] = []
    /// Pause resets recognized this session (diagnostics).
    private(set) var resets = 0

    init(tuning: VoicePauseResetTuning = VoicePauseResetTuning()) {
        self.tuning = tuning
    }

    /// A new recognition task feeds `generation` from now on.
    mutating func begin(generation: Int, now: Double) {
        guard !slots.contains(where: { $0.generation == generation }) else { return }
        slots.append(Slot(generation: generation, changedAt: now))
        slots.sort { $0.generation < $1.generation }
    }

    func isOpen(_ generation: Int) -> Bool {
        slots.contains { $0.generation == generation && !$0.finished }
    }

    /// A result of `generation`. Returns true when the full text changed.
    @discardableResult
    mutating func update(generation: Int, text: String, firstTimestamp: Double? = nil, lastEnd: Double? = nil,
                         now: Double) -> Bool {
        guard let i = slots.firstIndex(where: { $0.generation == generation }), !slots[i].finished else { return false }
        let before = self.text
        let t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        var s = slots[i]
        if t.isEmpty {
            // The recognizer dropped everything (typical right at a pause reset): keep it.
            if !s.active.isEmpty { commitActive(&s, now: now) }
            slots[i] = s
            return self.text != before
        }
        let words = VoiceTextJoin.normalized(t)
        if s.active.isEmpty {
            s.active = t
            s.activeWords = words
            s.activeFirst = firstTimestamp
            s.activeEnd = lastEnd
            s.changedAt = now
        } else if words == s.activeWords {
            // Same words (punctuation / spacing revised): take the new rendering, the pause clock keeps running.
            s.active = t
            if lastEnd != nil { s.activeEnd = lastEnd }
        } else {
            let reset = VoicePauseReset.isReset(previous: s.active, next: t, previousFirst: s.activeFirst,
                                                previousEnd: s.activeEnd, nextFirst: firstTimestamp,
                                                gap: now - s.changedAt, tuning: tuning)
            if reset {
                commitActive(&s, now: now)
                resets += 1
            }
            s.active = t
            s.activeWords = words
            // The new utterance's own start after a reset; a revision keeps the known start.
            s.activeFirst = reset ? firstTimestamp : (firstTimestamp ?? s.activeFirst)
            s.activeEnd = lastEnd
            s.changedAt = now
        }
        slots[i] = s
        return self.text != before
    }

    /// `generation` is over (isFinal, error, rollover timeout, cancel): its text is kept, later
    /// results of it are ignored.
    mutating func finish(generation: Int, now: Double) {
        guard let i = slots.firstIndex(where: { $0.generation == generation }), !slots[i].finished else { return }
        var s = slots[i]
        if !s.active.isEmpty { commitActive(&s, now: now) }
        s.finished = true
        slots[i] = s
    }

    /// Everything recognized so far, joined.
    var text: String { VoiceTextJoin.join(slots.map { $0.text }) }

    var isEmpty: Bool { text.isEmpty }

    /// Text of one generation (diagnostics, tests).
    func generationText(_ generation: Int) -> String {
        slots.first { $0.generation == generation }?.text ?? ""
    }

    mutating func reset() {
        slots.removeAll()
        resets = 0
    }

    private func commitActive(_ s: inout Slot, now: Double) {
        s.committed.append(s.active)
        s.active = ""
        s.activeWords = []
        s.activeFirst = nil
        s.activeEnd = nil
        s.changedAt = now
    }
}

// MARK: Seamless rollover (SFSpeechRecognizer tasks end after ~60 s)

/// When to move the live audio to a fresh recognition task (protocol/edge-relay.json "voice_rollover").
/// The audio engine and the tap keep running; only the request / task behind the tap is swapped.
struct VoiceRolloverPolicy: Equatable {
    /// Hard limit: roll over by then, pause or not (Apple ends tasks at ~60 s).
    var taskMax: Double = 50
    /// From here on, roll over at the first quiet moment (a cleaner cut between words).
    var quietAfter: Double = 45
    /// No new words for this long = quiet.
    var quietGap: Double = 0.8
    /// After the swap the previous task gets this long for its final result (endAudio, then cancel).
    var previousFinalWait: Double = 1.5

    /// - Parameters:
    ///   - taskAge: seconds since the current task started.
    ///   - quietFor: seconds since its words last changed (or since it started, if it has none yet).
    func shouldRollOver(taskAge: Double, quietFor: Double) -> Bool {
        if taskAge >= taskMax { return true }
        return taskAge >= quietAfter && quietFor >= quietGap
    }
}

/// A recognition task that ends by itself while the user is still talking (isFinal, "No speech
/// detected", task limit, network) is replaced at once. Only a recognizer that keeps dying right
/// after every start (rapidFailureSeconds, no text) ends the session, after maxRapidFailures in a
/// row, so a broken recognizer cannot spin.
struct VoiceTaskFailureBudget: Equatable {
    var rapidFailureSeconds: Double = 2.0
    var maxRapidFailures: Int = 5
    private(set) var consecutive = 0

    /// A task ended on its own. true = start the next task; false = give up (error to the user).
    mutating func taskEnded(age: Double, gotText: Bool) -> Bool {
        if gotText || age >= rapidFailureSeconds {
            consecutive = 0
        } else {
            consecutive += 1
        }
        return consecutive < maxRapidFailures
    }

    mutating func reset() { consecutive = 0 }
}

/// Session-level generation bookkeeping: which task generation is current, which are draining
/// (endAudio sent, waiting for their final result), and whether a callback still counts.
struct VoiceTaskGenerations: Equatable {
    private(set) var current = 0
    private(set) var draining: Set<Int> = []

    /// A new task is started: returns its generation; the previous one drains if asked.
    mutating func next(drainPrevious: Bool) -> Int {
        if drainPrevious && current > 0 { draining.insert(current) }
        current += 1
        return current
    }

    /// A callback of `generation` still matters (the current task, or one still draining).
    func accepts(_ generation: Int) -> Bool {
        generation == current || draining.contains(generation)
    }

    mutating func ended(_ generation: Int) {
        draining.remove(generation)
    }
}

// MARK: PC HUD keepalive (remote dictation)

/// While listening, voice_status listening is re-sent whenever nothing was sent for `interval`, so
/// the PC pill (35 s safety after the last update) lives as long as the session, pauses included.
struct VoiceRelayKeepalive {
    let interval: Double
    private var lastSentAt: Double = -Double.infinity
    private(set) var active = false

    init(interval: Double = 5.0) {
        self.interval = interval
    }

    /// Listening was just sent.
    mutating func begin(now: Double) {
        active = true
        lastSentAt = now
    }

    /// Any voice_status of the session went out (a live caption update renews the pill too).
    mutating func noteSent(now: Double) {
        if active { lastSentAt = now }
    }

    mutating func stop() { active = false }

    /// Every tick: true = send a keepalive now.
    mutating func poll(now: Double) -> Bool {
        guard active, now - lastSentAt >= interval else { return false }
        lastSentAt = now
        return true
    }
}

// MARK: Haptics (same table on the Mac and the PC: protocol/edge-relay.json "voice_haptics")

enum VoiceHapticCue: String, CaseIterable {
    case start, done, error
}

struct VoiceHapticPulse: Equatable {
    let intent: FeedbackIntent
    let offset: Double
}

enum VoiceHapticPatterns {
    static let errorGap: Double = 0.12

    static func pulses(_ cue: VoiceHapticCue) -> [VoiceHapticPulse] {
        switch cue {
        case .start: return [VoiceHapticPulse(intent: .voiceOn, offset: 0)]
        case .done: return [VoiceHapticPulse(intent: .voiceOff, offset: 0)]
        case .error: return [VoiceHapticPulse(intent: .voiceOff, offset: 0), VoiceHapticPulse(intent: .voiceOff, offset: errorGap)]
        }
    }
}

// MARK: Local voice engine (Mac desktop)

/// What the dictation buttons do on the Mac desktop (not streaming). Default: the same speech
/// pipeline as remote dictation (pause-proof, no silence stop, live caption, typed as Unicode
/// text into the focused app). Opt-out: Apple's system Dictation through its menu / hotkey (the
/// old behaviour: stops on silence, follows the keyboard input source, no live caption).
enum VoiceLocalEngine: String, CaseIterable {
    case speech = "speech"
    case systemDictation = "system-dictation"

    static func from(_ raw: String?) -> VoiceLocalEngine {
        raw.flatMap(VoiceLocalEngine.init(rawValue:)) ?? .speech
    }
}

extension SettingsSchema {
    /// VoiceLocalEngine raw value; missing / unknown = speech.
    static let voiceLocalEngine = "voice.localEngine"
}

// MARK: Mac Dynamic Island voice pill (local dictation; mirrors the PC's VoiceRelayHud)

enum VoiceIslandStyle: Equatable {
    case listening, processing, done, error
}

struct VoiceIslandSpec: Equatable {
    let style: VoiceIslandStyle
    let title: String
    /// Live transcript (two-line caption instead of the title), nil = the classic pill.
    let caption: String?
    /// Seconds the pill stays after this update (listening: 35 s, renewed every 5 s while listening).
    let hold: Double
}

enum VoiceIslandHud {
    static let listeningText = "语音聆听中…"
    static let processingText = "识别中…"
    static let doneText = "已输入"
    static let errorText = "语音输入失败"
    static let maxShownChars = 24
    static let processingHold: Double = 4.0
    static let doneHold: Double = 1.5
    static let errorHold: Double = 4.0

    /// Same safety as the PC pill (pc_listening_hud_safety_seconds): renewed by every caption update
    /// and by the local keepalive every 5 s (VoiceRelayKeepalive), so it lasts the whole session and
    /// also comes back within 5 s if another toast replaced it.
    static let listeningHold: Double = 35

    static func listening(caption: String?) -> VoiceIslandSpec {
        VoiceIslandSpec(style: .listening, title: listeningText, caption: liveCaption(caption), hold: listeningHold)
    }

    static func processing(caption: String?) -> VoiceIslandSpec {
        VoiceIslandSpec(style: .processing, title: processingText, caption: liveCaption(caption), hold: processingHold)
    }

    static func done(text: String) -> VoiceIslandSpec {
        let p = shorten(text)
        return VoiceIslandSpec(style: .done, title: p.isEmpty ? doneText : doneText + "：" + p, caption: nil, hold: doneHold)
    }

    static func error(hint: String?) -> VoiceIslandSpec {
        let r = shorten(hint)
        return VoiceIslandSpec(style: .error, title: r.isEmpty ? errorText : r, caption: nil, hold: errorHold)
    }

    /// Single line, at most maxShownChars Characters (+ "…").
    static func shorten(_ s: String?) -> String {
        guard let s else { return "" }
        let line = s.components(separatedBy: .newlines).joined(separator: " ").trimmingCharacters(in: .whitespaces)
        if line.count <= maxShownChars { return line }
        return String(line.prefix(maxShownChars)) + "…"
    }

    /// The caption text (same tail rule as the PC: the latest words), nil when empty.
    static func liveCaption(_ s: String?) -> String? {
        EdgeRelaySpeech.livePreview(s)
    }
}

// MARK: Typing the text into the focused Mac app (local dictation)

enum VoiceTypedText {
    /// CGEvent.keyboardSetUnicodeString delivers at most ~20 UTF-16 units per event.
    static let maxUnitsPerEvent = 20

    /// Same rules as the PC (UnicodeTextInput.Sanitize): a recognized control character could act
    /// as a key (Return sends a message, Tab moves focus), so CR is dropped, LF / Tab become one
    /// space (collapsed with a neighbouring space), other C0 / C1 controls and DEL are dropped;
    /// trimmed. nil when nothing is left.
    static func sanitize(_ text: String) -> String? {
        var out = ""
        var previousSpace = false
        for scalar in text.unicodeScalars {
            let v = scalar.value
            if v == 0x0A || v == 0x09 {
                if !previousSpace { out.unicodeScalars.append(" ") }
                previousSpace = true
                continue
            }
            if v < 0x20 || v == 0x7F || (v >= 0x80 && v <= 0x9F) { continue }
            if scalar == " " {
                if previousSpace { continue }
                previousSpace = true
            } else {
                previousSpace = false
            }
            out.unicodeScalars.append(scalar)
        }
        let t = out.trimmingCharacters(in: .whitespaces)
        return t.isEmpty ? nil : t
    }

    /// UTF-16 chunks of at most `maxUnits` units that never split a Character (so a surrogate pair,
    /// an emoji sequence or a base + combining mark always arrives in one event). A single Character
    /// longer than `maxUnits` is its own chunk.
    static func chunks(_ text: String, maxUnits: Int = maxUnitsPerEvent) -> [[UInt16]] {
        var result: [[UInt16]] = []
        var current: [UInt16] = []
        for ch in text {
            let units = Array(String(ch).utf16)
            if !current.isEmpty && current.count + units.count > maxUnits {
                result.append(current)
                current = []
            }
            current += units
        }
        if !current.isEmpty { result.append(current) }
        return result
    }
}
