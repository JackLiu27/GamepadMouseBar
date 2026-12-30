import Foundation
import CoreAudio
import AudioToolbox
import QuartzCore

// MARK: - DS5Dongle / wired DualSense audio: HD haptics output + audio-route guard
//
// Full-power path. A wired-class DualSense (DS5Dongle or USB cable) exposes its own 4-channel USB
// audio device: channels 1/2 are the speaker / headset, channels 3/4 drive the haptic actuators.
// Haptic pulses are synthesized (HapticWaveform, padmodel.swift) and written to channels 3/4 of
// THAT device through an AUHAL unit bound to it explicitly. The system default output / input is
// never changed by this code, except to put back the user's TV / AirPods when macOS auto-switches
// to the controller on plug-in (AudioRouteGuard, opt-out via audio.keepDefaults).
// This file never opens an input stream: local Dictation records, not us. The one exception in the
// app is the stream-passthrough speech relay (voicerelay.swift), which records from an INPUT-ONLY
// device (the DS5Dongle's DualSense mic, else the default input) and never opens any output.

enum CoreAudioQuery {
    static let system = AudioObjectID(kAudioObjectSystemObject)

    static func address(_ selector: AudioObjectPropertySelector,
                        _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal,
                        element: AudioObjectPropertyElement = kAudioObjectPropertyElementMain) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: element)
    }

    /// kAudioDevicePropertyDeviceIsAlive; false when the device is gone or the query fails.
    static func isAlive(_ device: AudioDeviceID) -> Bool {
        var addr = address(kAudioDevicePropertyDeviceIsAlive)
        var alive: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &alive) == noErr else { return false }
        return alive != 0
    }

    /// Output mute / volume elements checked for HD haptics: main plus the haptic channels 3 and 4.
    private static let levelElements: [AudioObjectPropertyElement] = [kAudioObjectPropertyElementMain, 3, 4]

    /// Output mute (any checked element muted) and lowest volume scalar; nil when there is no such control.
    static func outputLevel(_ device: AudioDeviceID) -> (muted: Bool?, volume: Double?) {
        var muted: Bool? = nil
        var volume: Double? = nil
        for element in levelElements {
            var m = address(kAudioDevicePropertyMute, kAudioDevicePropertyScopeOutput, element: element)
            if AudioObjectHasProperty(device, &m) {
                var v: UInt32 = 0
                var size = UInt32(MemoryLayout<UInt32>.size)
                if AudioObjectGetPropertyData(device, &m, 0, nil, &size, &v) == noErr { muted = (muted ?? false) || v != 0 }
            }
            var vol = address(kAudioDevicePropertyVolumeScalar, kAudioDevicePropertyScopeOutput, element: element)
            if AudioObjectHasProperty(device, &vol) {
                var v: Float32 = 0
                var size = UInt32(MemoryLayout<Float32>.size)
                if AudioObjectGetPropertyData(device, &vol, 0, nil, &size, &v) == noErr { volume = min(volume ?? 1, Double(v)) }
            }
        }
        return (muted, volume)
    }

    /// Unmutes and lifts a zero volume to `volume` on the checked elements that are settable.
    /// Only ever called for the controller's own audio device.
    @discardableResult
    static func restoreOutputLevel(_ device: AudioDeviceID, volume: Double) -> Bool {
        var changed = false
        for element in levelElements {
            var m = address(kAudioDevicePropertyMute, kAudioDevicePropertyScopeOutput, element: element)
            var settable: DarwinBoolean = false
            if AudioObjectHasProperty(device, &m), AudioObjectIsPropertySettable(device, &m, &settable) == noErr, settable.boolValue {
                var v: UInt32 = 0
                var size = UInt32(MemoryLayout<UInt32>.size)
                if AudioObjectGetPropertyData(device, &m, 0, nil, &size, &v) == noErr, v != 0 {
                    var off: UInt32 = 0
                    changed = AudioObjectSetPropertyData(device, &m, 0, nil, size, &off) == noErr || changed
                }
            }
            var vol = address(kAudioDevicePropertyVolumeScalar, kAudioDevicePropertyScopeOutput, element: element)
            settable = false
            if AudioObjectHasProperty(device, &vol), AudioObjectIsPropertySettable(device, &vol, &settable) == noErr, settable.boolValue {
                var v: Float32 = 0
                var size = UInt32(MemoryLayout<Float32>.size)
                if AudioObjectGetPropertyData(device, &vol, 0, nil, &size, &v) == noErr, v <= 0.001 {
                    var target = Float32(volume)
                    changed = AudioObjectSetPropertyData(device, &vol, 0, nil, size, &target) == noErr || changed
                }
            }
        }
        return changed
    }

    static func deviceIDs() -> [AudioDeviceID] {
        var addr = address(kAudioHardwarePropertyDevices)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(system, &addr, 0, nil, &size) == noErr, size > 0 else { return [] }
        var ids = [AudioDeviceID](repeating: 0, count: Int(size) / MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(system, &addr, 0, nil, &size, &ids) == noErr else { return [] }
        return ids
    }

    static func string(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector) -> String {
        var addr = address(selector)
        var value: Unmanaged<CFString>? = nil
        var size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        guard AudioObjectGetPropertyData(object, &addr, 0, nil, &size, &value) == noErr,
              let cf = value?.takeRetainedValue() else { return "" }
        return cf as String
    }

    static func channels(_ device: AudioDeviceID, output: Bool) -> Int {
        var addr = address(kAudioDevicePropertyStreamConfiguration,
                           output ? kAudioDevicePropertyScopeOutput : kAudioDevicePropertyScopeInput)
        var size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(device, &addr, 0, nil, &size) == noErr, size > 0 else { return 0 }
        let raw = UnsafeMutableRawPointer.allocate(byteCount: Int(size), alignment: MemoryLayout<AudioBufferList>.alignment)
        defer { raw.deallocate() }
        guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, raw) == noErr else { return 0 }
        let list = UnsafeMutableAudioBufferListPointer(raw.assumingMemoryBound(to: AudioBufferList.self))
        return list.reduce(0) { $0 + Int($1.mNumberChannels) }
    }

    static func sampleRate(_ device: AudioDeviceID) -> Double {
        var addr = address(kAudioDevicePropertyNominalSampleRate)
        var rate: Float64 = 0
        var size = UInt32(MemoryLayout<Float64>.size)
        guard AudioObjectGetPropertyData(device, &addr, 0, nil, &size, &rate) == noErr, rate > 0 else { return 48_000 }
        return rate
    }

    static func defaultDevice(output: Bool) -> AudioDeviceID {
        var addr = address(output ? kAudioHardwarePropertyDefaultOutputDevice : kAudioHardwarePropertyDefaultInputDevice)
        var device = AudioDeviceID(0)
        var size = UInt32(MemoryLayout<AudioDeviceID>.size)
        guard AudioObjectGetPropertyData(system, &addr, 0, nil, &size, &device) == noErr else { return 0 }
        return device
    }

    @discardableResult
    static func setDefaultDevice(_ device: AudioDeviceID, output: Bool) -> Bool {
        var addr = address(output ? kAudioHardwarePropertyDefaultOutputDevice : kAudioHardwarePropertyDefaultInputDevice)
        var value = device
        return AudioObjectSetPropertyData(system, &addr, 0, nil, UInt32(MemoryLayout<AudioDeviceID>.size), &value) == noErr
    }

    static func describe(_ id: AudioDeviceID) -> ControllerAudioDevice {
        ControllerAudioDevice(id: id,
                              uid: string(id, kAudioDevicePropertyDeviceUID),
                              name: string(id, kAudioObjectPropertyName),
                              manufacturer: string(id, kAudioObjectPropertyManufacturer),
                              outputChannels: channels(id, output: true),
                              inputChannels: channels(id, output: false))
    }
}

/// AUHAL output bound to one controller's audio device. Only the haptic channels carry signal.
/// "Latest wins": a new pulse replaces whatever is still playing, so pulses never pile up.
/// Idle-stops 2 s after the last pulse (no IO while nothing plays); restarts on the next pulse.
final class AudioHapticsRenderer {
    let deviceID: AudioDeviceID
    let channels: Int
    let hapticChannels: [Int]
    let sampleRate: Double

    /// One queued pulse, for the liveness watchdog.
    struct Queued {
        let serial: Int
        let at: CFTimeInterval
        let ticks: UInt64
        let startOK: Bool
    }

    private var unit: AudioUnit?
    private(set) var running = false
    private let lock = NSLock()
    private var pending: [Float] = []   // interleaved frames
    private var position = 0
    private var idleStop: DispatchWorkItem?
    /// Render-callback counter. Written only by the IO thread (one aligned 64-bit store per
    /// callback, no lock, no allocation), read on the main thread by the watchdog.
    private let renderTicks: UnsafeMutablePointer<UInt64>
    private var aliveListener: AudioObjectPropertyListenerBlock?
    private(set) var lastQueued: Queued?
    private var serial = 0
    /// Main thread: the device reported it is no longer alive.
    var onDeviceDied: (() -> Void)?

    init?(device: ControllerAudioDevice) {
        guard let haptic = HapticWaveform.hapticChannels(outputChannels: device.outputChannels) else { return nil }
        deviceID = device.id
        channels = device.outputChannels
        hapticChannels = haptic
        sampleRate = CoreAudioQuery.sampleRate(device.id)
        renderTicks = UnsafeMutablePointer<UInt64>.allocate(capacity: 1)
        renderTicks.initialize(to: 0)
        guard setUp() else { return nil }
        let block: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self, !CoreAudioQuery.isAlive(self.deviceID) else { return }
            self.onDeviceDied?()
        }
        var addr = CoreAudioQuery.address(kAudioDevicePropertyDeviceIsAlive)
        if AudioObjectAddPropertyListenerBlock(deviceID, &addr, DispatchQueue.main, block) == noErr { aliveListener = block }
    }

    deinit {
        close()
        renderTicks.deallocate()
    }

    /// Main thread. Stops, uninitializes and disposes the AUHAL unit right now (not on the idle
    /// timer), cancels the idle stop and drops the liveness listener. Idempotent; a closed
    /// renderer never reopens (play() on it reports startOK=false).
    func close() {
        idleStop?.cancel()
        idleStop = nil
        onDeviceDied = nil
        if let aliveListener {
            var addr = CoreAudioQuery.address(kAudioDevicePropertyDeviceIsAlive)
            _ = AudioObjectRemovePropertyListenerBlock(deviceID, &addr, DispatchQueue.main, aliveListener)
            self.aliveListener = nil
        }
        if let unit {
            // AudioOutputUnitStop returns once the IO thread is no longer rendering into us.
            AudioOutputUnitStop(unit)
            AudioUnitUninitialize(unit)
            AudioComponentInstanceDispose(unit)
            self.unit = nil
        }
        running = false
        lock.lock()
        pending = []
        position = 0
        lock.unlock()
    }

    private func setUp() -> Bool {
        var desc = AudioComponentDescription(componentType: kAudioUnitType_Output,
                                             componentSubType: kAudioUnitSubType_HALOutput,
                                             componentManufacturer: kAudioUnitManufacturer_Apple,
                                             componentFlags: 0, componentFlagsMask: 0)
        guard let component = AudioComponentFindNext(nil, &desc) else { return false }
        var instance: AudioUnit?
        guard AudioComponentInstanceNew(component, &instance) == noErr, let au = instance else { return false }

        // Explicit device binding: never the system default output.
        var device = deviceID
        var ok = AudioUnitSetProperty(au, kAudioOutputUnitProperty_CurrentDevice, kAudioUnitScope_Global, 0,
                                      &device, UInt32(MemoryLayout<AudioDeviceID>.size)) == noErr
        let bytesPerFrame = UInt32(MemoryLayout<Float>.size * channels)
        var format = AudioStreamBasicDescription(mSampleRate: sampleRate,
                                                 mFormatID: kAudioFormatLinearPCM,
                                                 mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked,
                                                 mBytesPerPacket: bytesPerFrame,
                                                 mFramesPerPacket: 1,
                                                 mBytesPerFrame: bytesPerFrame,
                                                 mChannelsPerFrame: UInt32(channels),
                                                 mBitsPerChannel: 32,
                                                 mReserved: 0)
        ok = ok && AudioUnitSetProperty(au, kAudioUnitProperty_StreamFormat, kAudioUnitScope_Input, 0,
                                        &format, UInt32(MemoryLayout<AudioStreamBasicDescription>.size)) == noErr
        var callback = AURenderCallbackStruct(inputProc: gmbHapticRenderCallback,
                                              inputProcRefCon: Unmanaged.passUnretained(self).toOpaque())
        ok = ok && AudioUnitSetProperty(au, kAudioUnitProperty_SetRenderCallback, kAudioUnitScope_Input, 0,
                                        &callback, UInt32(MemoryLayout<AURenderCallbackStruct>.size)) == noErr
        ok = ok && AudioUnitInitialize(au) == noErr
        if !ok {
            AudioComponentInstanceDispose(au)
            return false
        }
        unit = au
        return true
    }

    /// kAudioOutputUnitProperty_IsRunning; nil when it cannot be read.
    private func reportedRunning() -> Bool? {
        guard let unit else { return nil }
        var value: UInt32 = 0
        var size = UInt32(MemoryLayout<UInt32>.size)
        guard AudioUnitGetProperty(unit, kAudioOutputUnitProperty_IsRunning, kAudioUnitScope_Global, 0, &value, &size) == noErr else { return nil }
        return value != 0
    }

    /// Main thread. Health snapshot relative to the last queued pulse (or `q`).
    func probe(now: CFTimeInterval, for q: Queued? = nil) -> HapticsOutputProbe {
        let ref = q ?? lastQueued
        var p = HapticsOutputProbe()
        p.deviceAlive = CoreAudioQuery.isAlive(deviceID)
        p.channelsMatch = !p.deviceAlive || CoreAudioQuery.channels(deviceID, output: true) == channels
        p.startOK = unit != nil && (ref?.startOK ?? true)
        p.claimedRunning = running
        p.reportedRunning = running ? reportedRunning() : nil
        p.progressAtQueue = ref?.ticks ?? renderTicks.pointee
        p.progressNow = renderTicks.pointee
        p.elapsed = ref.map { now - $0.at } ?? 0
        return p
    }

    /// Main thread.
    func play(_ intent: FeedbackIntent) -> Queued {
        serial += 1
        let now = CACurrentMediaTime()
        guard let unit else {
            let q = Queued(serial: serial, at: now, ticks: renderTicks.pointee, startOK: false)
            lastQueued = q
            return q
        }
        let mono = HapticWaveform.synthesize(intent, rate: sampleRate)
        let frames = HapticWaveform.interleave(mono, channels: channels, hapticChannels: hapticChannels)
        lock.lock()
        pending = frames
        position = 0
        lock.unlock()
        let ticks = renderTicks.pointee
        var startOK = true
        if !running {
            let status = AudioOutputUnitStart(unit)
            startOK = status == noErr
            running = startOK
            if !startOK { log("audio: AudioOutputUnitStart failed status=\(status)") }
        }
        idleStop?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, let unit = self.unit, self.running else { return }
            AudioOutputUnitStop(unit)
            self.running = false
        }
        idleStop = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.0, execute: work)
        let q = Queued(serial: serial, at: now, ticks: ticks, startOK: startOK)
        lastQueued = q
        return q
    }

    /// Real-time render thread: never blocks (try-lock), silence when nothing is pending.
    fileprivate func render(frames: Int, ioData: UnsafeMutablePointer<AudioBufferList>?) {
        renderTicks.pointee &+= 1
        guard let ioData else { return }
        let buffers = UnsafeMutableAudioBufferListPointer(ioData)
        for b in buffers {
            if let d = b.mData { memset(d, 0, Int(b.mDataByteSize)) }
        }
        guard lock.try() else { return }
        defer { lock.unlock() }
        guard position < pending.count, let first = buffers.first, let data = first.mData else { return }
        let ch = max(1, Int(first.mNumberChannels))
        guard ch == channels else { return }
        let capacity = Int(first.mDataByteSize) / MemoryLayout<Float>.size
        let count = min(frames * ch, capacity, pending.count - position)
        let out = data.assumingMemoryBound(to: Float.self)
        pending.withUnsafeBufferPointer { src in
            out.update(from: src.baseAddress! + position, count: count)
        }
        position += count
    }
}

private let gmbHapticRenderCallback: AURenderCallback = { refCon, _, _, _, frameCount, ioData in
    let renderer = Unmanaged<AudioHapticsRenderer>.fromOpaque(refCon).takeUnretainedValue()
    renderer.render(frames: Int(frameCount), ioData: ioData)
    return noErr
}

/// Owns controller audio devices: pad pairing, renderers, and the default-route guard. Main thread.
final class ControllerAudioManager {
    static let shared = ControllerAudioManager()
    static let keepDefaultsKey = "audio.keepDefaults"

    private(set) var devices: [ControllerAudioDevice] = []
    private(set) var bindings: [String: ControllerAudioDevice] = [:]
    private var renderers: [AudioDeviceID: AudioHapticsRenderer] = [:]
    /// Open / recovery failures retry with backoff instead of disabling HD haptics for good.
    private var backoff: [AudioDeviceID: HapticsRetryBackoff] = [:]
    private var recoveryGates: [AudioDeviceID: HapticsRateGate] = [:]
    private var levelCheckedAt: [AudioDeviceID: CFTimeInterval] = [:]
    /// Audio-haptics mode re-assertion per pad (HapticsModeKeeper, hapticshealth.swift).
    private var keepers: [String: HapticsModeKeeper] = [:]
    private var assertLogGates: [HapticsAssertReason: HapticsRateGate] = [:]
    private var routeGuard = AudioRouteGuard()
    private var known: Set<AudioDeviceID> = []
    private var started = false
    /// Stream passthrough: the stream client owns the controller's USB audio + haptics state.
    private var passthrough = HapticsPassthroughGate()
    /// Delayed re-asserts (noteHapticsEvent), cancelled when passthrough begins.
    private var pendingReasserts: [(work: DispatchWorkItem, due: CFTimeInterval)] = []
    /// Called after the controller audio device list changed (AppDelegate re-pairs pads).
    var onDevicesChanged: (() -> Void)?

    var keepDefaults: Bool {
        get { routeGuard.keepDefaults }
        set {
            routeGuard.keepDefaults = newValue
            UserDefaults.standard.set(newValue, forKey: Self.keepDefaultsKey)
            log("audio: keepDefaults=\(newValue)")
        }
    }

    func start() {
        guard !started else { return }
        started = true
        UserDefaults.standard.register(defaults: [Self.keepDefaultsKey: true])
        routeGuard.keepDefaults = UserDefaults.standard.bool(forKey: Self.keepDefaultsKey)
        known = Set(CoreAudioQuery.deviceIDs())
        rescan(now: CACurrentMediaTime(), initial: true)
        for output in [true, false] {
            let d = CoreAudioQuery.defaultDevice(output: output)
            routeGuard.noteDefault(output ? .output : .input, device: d, isController: isController(d))
        }
        listen(kAudioHardwarePropertyDevices) { [weak self] in self?.devicesChanged() }
        listen(kAudioHardwarePropertyDefaultOutputDevice) { [weak self] in self?.defaultChanged(output: true) }
        listen(kAudioHardwarePropertyDefaultInputDevice) { [weak self] in self?.defaultChanged(output: false) }
    }

    private func listen(_ selector: AudioObjectPropertySelector, _ handler: @escaping () -> Void) {
        var addr = CoreAudioQuery.address(selector)
        let status = AudioObjectAddPropertyListenerBlock(CoreAudioQuery.system, &addr, DispatchQueue.main) { _, _ in handler() }
        if status != noErr { log("audio: listener \(selector) failed status=\(status)") }
    }

    private func isController(_ id: AudioDeviceID) -> Bool {
        guard id != 0 else { return false }
        if devices.contains(where: { $0.id == id }) { return true }
        let d = CoreAudioQuery.describe(id)
        return ControllerAudio.isController(name: d.name, manufacturer: d.manufacturer, uid: d.uid)
    }

    private func devicesChanged() {
        let now = CACurrentMediaTime()
        let current = Set(CoreAudioQuery.deviceIDs())
        for id in current.subtracting(known) {
            let d = CoreAudioQuery.describe(id)
            let controller = ControllerAudio.isController(name: d.name, manufacturer: d.manufacturer, uid: d.uid)
            routeGuard.deviceAppeared(id, isController: controller, now: now)
            if controller { log("audio: controller audio device appeared \(d.name) out=\(d.outputChannels) in=\(d.inputChannels) uid=\(d.uid)") }
        }
        for id in known.subtracting(current) {
            routeGuard.deviceDisappeared(id)
            renderers.removeValue(forKey: id)?.close()
            backoff.removeValue(forKey: id)
            recoveryGates.removeValue(forKey: id)
            levelCheckedAt.removeValue(forKey: id)
        }
        known = current
        rescan(now: now, initial: false)
        onDevicesChanged?()
    }

    // MARK: Stream passthrough

    /// True while a stream client is frontmost: GamepadMouseBar never opens / starts the
    /// controller's audio output, writes its levels or sends audio-haptics HID reports.
    var streamPassthrough: Bool { passthrough.suspended }

    /// Idempotent (AppDelegate.updatePause calls it on every front-app change).
    /// Entering releases every HD haptics output right away and cancels delayed work. Leaving
    /// re-asserts audio-haptics mode (.passthroughEnded); the next pulse reopens the output lazily.
    func setStreamPassthrough(_ active: Bool) {
        guard let transition = passthrough.set(active) else { return }
        switch transition {
        case .entered:
            releaseAllOutputs(reason: "stream passthrough")
        case .left:
            log("audio: stream passthrough ended; HD haptics output reopens on the next pulse")
            noteHapticsEvent(.passthroughEnded, reassertAfter: HapticsPassthroughGate.endedReassertDelays)
        }
    }

    /// Stops and disposes every open AUHAL haptics renderer now and cancels pending delayed
    /// re-asserts. Liveness checks already scheduled are dropped by their generation token.
    func releaseAllOutputs(reason: String) {
        let now = CACurrentMediaTime()
        let cancelled = pendingReasserts.filter { $0.due >= now && !$0.work.isCancelled }.count
        for p in pendingReasserts { p.work.cancel() }
        pendingReasserts.removeAll()
        let open = renderers.keys.map { id in devices.first { $0.id == id }?.name ?? "device \(id)" }
        for r in renderers.values { r.close() }   // AudioOutputUnitStop + Uninitialize + Dispose, now
        renderers.removeAll()
        if open.isEmpty {
            log("audio: no HD haptics output open for \(reason); delayed re-asserts cancelled=\(cancelled)")
        } else {
            log("audio: released HD haptics output for \(reason) (\(open.joined(separator: ", "))); delayed re-asserts cancelled=\(cancelled)")
        }
    }

    private func defaultChanged(output: Bool) {
        let d = CoreAudioQuery.defaultDevice(output: output)
        let direction: AudioRouteGuard.Direction = output ? .output : .input
        if let restore = routeGuard.defaultChanged(direction, to: d, now: CACurrentMediaTime()) {
            let ok = CoreAudioQuery.setDefaultDevice(restore, output: output)
            log("audio: macOS switched default \(output ? "output" : "input") to the controller; restored \(CoreAudioQuery.string(restore, kAudioObjectPropertyName)) ok=\(ok)")
        }
    }

    private func rescan(now: CFTimeInterval, initial: Bool) {
        devices = CoreAudioQuery.deviceIDs().map(CoreAudioQuery.describe).filter {
            ControllerAudio.isController(name: $0.name, manufacturer: $0.manufacturer, uid: $0.uid)
        }
        if initial {
            for d in devices { log("audio: controller audio device \(d.name) out=\(d.outputChannels) in=\(d.inputChannels) uid=\(d.uid)") }
        }
    }

    /// Pair wired-class pads (by HID USB location id) with controller audio devices.
    func pair(_ pads: [(id: String, locationID: UInt32)]) {
        let next = ControllerAudio.pair(pads: pads, devices: devices)
        for (pad, device) in next where bindings[pad] != device {
            log("audio: pad \(pad) uses audio device \(device.name) (out=\(device.outputChannels), in=\(device.inputChannels))")
        }
        bindings = next
    }

    func device(for padID: String) -> ControllerAudioDevice? { bindings[padID] }

    /// The pad's own audio device can render HD haptics (>= 4 output channels) and is not in a
    /// retry backoff after a failure.
    func hapticsReady(padID: String) -> Bool {
        guard let d = bindings[padID] else { return false }
        guard HapticWaveform.hapticChannels(outputChannels: d.outputChannels) != nil else { return false }
        return backoff[d.id]?.canAttempt(now: CACurrentMediaTime()) ?? true
    }

    /// Plays `intent` on the pad's own controller audio channels 3/4. False when unavailable
    /// (the caller then falls back to HID rumble for this pulse).
    func play(_ intent: FeedbackIntent, padID: String) -> Bool {
        guard passthrough.allowsDeviceIO else { return false }
        guard hapticsReady(padID: padID), let d = bindings[padID] else { return false }
        let now = CACurrentMediaTime()
        guard var r = renderer(for: d, now: now) else { return false }
        // Watchdog before the pulse: device gone / format changed / unit not running / the last
        // pulse never rendered.
        if let fault = HapticsOutputHealth.fault(r.probe(now: now)) {
            guard let fresh = recover(d, fault: fault, now: now) else { return false }
            r = fresh
        }
        checkLevels(d, now: now)
        // Restarting the output after its idle stop counts as a reopen for the mode keeper.
        if !r.running { noteKeeper(padID, .outputReopened) }
        guard assertMode(padID: padID, device: d, now: now, forPulse: true) else { return false }
        var q = r.play(intent)
        if !q.startOK {
            guard let fresh = recover(d, fault: .startFailed, now: now) else { return false }
            r = fresh
            _ = assertMode(padID: padID, device: d, now: now, forPulse: false)
            q = r.play(intent)
            guard q.startOK else { return false }
        }
        scheduleLivenessCheck(r, q, intent: intent, padID: padID, device: d)
        return true
    }

    // MARK: Renderer lifecycle

    private func renderer(for d: ControllerAudioDevice, now: CFTimeInterval) -> AudioHapticsRenderer? {
        guard passthrough.allowsDeviceIO else { return nil }
        if let r = renderers[d.id] { return r }
        guard backoff[d.id]?.canAttempt(now: now) ?? true else { return nil }
        guard let r = openRenderer(d) else {
            let delay = backoff[d.id, default: HapticsRetryBackoff()].failed(now: now)
            log("audio: could not open HD haptics output on \(d.name); rumble fallback, retry in \(Int(delay)) s")
            return nil
        }
        log("audio: HD haptics output open on \(d.name) (\(r.channels) ch @ \(Int(r.sampleRate)) Hz, haptics on channels 3/4)")
        return r
    }

    private func openRenderer(_ d: ControllerAudioDevice) -> AudioHapticsRenderer? {
        guard passthrough.allowsDeviceIO else { return nil }
        guard let r = AudioHapticsRenderer(device: d) else { return nil }
        let id = d.id
        r.onDeviceDied = { [weak self, weak r] in
            guard let self, let r, self.renderers[id] === r else { return }
            self.renderers.removeValue(forKey: id)?.close()
            log("audio: HD haptics output device \(d.name) is no longer alive; closed (reopens on the next pulse)")
        }
        renderers[d.id] = r
        backoff[d.id]?.succeeded()
        for (pad, b) in bindings where b.id == d.id { noteKeeper(pad, .outputReopened) }
        return r
    }

    /// Tears the output down and reopens it cleanly. One log line per recovery (rate-limited).
    private func recover(_ d: ControllerAudioDevice, fault: HapticsOutputFault, now: CFTimeInterval) -> AudioHapticsRenderer? {
        guard passthrough.allowsDeviceIO else { return nil }
        var gate = recoveryGates[d.id] ?? HapticsRateGate(interval: HapticsOutputHealth.recoveryInterval)
        let g = gate.allow(now: now)
        recoveryGates[d.id] = gate
        guard g.allowed else { return nil }   // recovered < 2 s ago: rumble fallback for this pulse
        renderers.removeValue(forKey: d.id)?.close()   // stops and disposes the AUHAL unit now
        let suffix = g.suppressedSinceLast > 0 ? " (+\(g.suppressedSinceLast) suppressed)" : ""
        let current: ControllerAudioDevice? = CoreAudioQuery.isAlive(d.id) ? CoreAudioQuery.describe(d.id) : nil
        guard let current, HapticWaveform.hapticChannels(outputChannels: current.outputChannels) != nil,
              let fresh = openRenderer(current) else {
            let delay = backoff[d.id, default: HapticsRetryBackoff()].failed(now: now)
            log("audio: HD haptics recovery on \(d.name): \(fault.rawValue) -> reopen failed, retry in \(Int(delay)) s\(suffix)")
            return nil
        }
        log("audio: HD haptics recovery on \(d.name): \(fault.rawValue) -> reopened\(suffix)")
        return fresh
    }

    /// Shortly after a pulse: the unit must have rendered. If not, reopen and replay the pulse.
    private func scheduleLivenessCheck(_ r: AudioHapticsRenderer, _ q: AudioHapticsRenderer.Queued,
                                       intent: FeedbackIntent, padID: String, device d: ControllerAudioDevice) {
        guard let token = passthrough.token() else { return }
        DispatchQueue.main.asyncAfter(deadline: .now() + HapticsOutputHealth.stallWindow + 0.05) { [weak self, weak r] in
            guard let self, self.passthrough.isCurrent(token),
                  let r, self.renderers[d.id] === r, r.lastQueued?.serial == q.serial else { return }
            let now = CACurrentMediaTime()
            guard let fault = HapticsOutputHealth.fault(r.probe(now: now, for: q)),
                  let fresh = self.recover(d, fault: fault, now: now) else { return }
            _ = self.assertMode(padID: padID, device: d, now: now, forPulse: false)
            let replay = fresh.play(intent)
            if replay.startOK { self.scheduleLivenessCheck(fresh, replay, intent: intent, padID: padID, device: d) }
        }
    }

    /// Muted / zero volume on the controller's own output: unmute, lift to a sane volume, log.
    private func checkLevels(_ d: ControllerAudioDevice, now: CFTimeInterval) {
        guard passthrough.allowsDeviceIO else { return }
        if let last = levelCheckedAt[d.id], now - last < HapticsOutputHealth.levelCheckInterval { return }
        levelCheckedAt[d.id] = now
        let level = CoreAudioQuery.outputLevel(d.id)
        guard HapticsOutputHealth.levelNeedsRestore(muted: level.muted, volume: level.volume) else { return }
        let ok = CoreAudioQuery.restoreOutputLevel(d.id, volume: HapticsOutputHealth.restoreVolume)
        log("audio: \(d.name) output was muted=\(level.muted.map { "\($0)" } ?? "-") volume=\(level.volume.map { String(format: "%.2f", $0) } ?? "-"); restored=\(ok) (unmute, volume \(HapticsOutputHealth.restoreVolume))")
    }

    // MARK: Audio-haptics mode (re)assertion

    private func noteKeeper(_ padID: String, _ reason: HapticsAssertReason) {
        guard keepers[padID] != nil else { return }   // no keeper yet: its first pulse sends .initial
        keepers[padID]?.note(reason)
    }

    /// Sends the enable report when the keeper says so. False only when the very first report
    /// failed (then HD haptics backs off and this pulse falls back to rumble).
    @discardableResult
    private func assertMode(padID: String, device d: ControllerAudioDevice, now: CFTimeInterval, forPulse: Bool) -> Bool {
        guard passthrough.allowsDeviceIO else { return false }   // never a HID mode report mid-stream
        var k = keepers[padID] ?? HapticsModeKeeper()
        defer { keepers[padID] = k }
        guard let reason = forPulse ? k.beforePulse(now: now) : k.standalone(now: now) else { return true }
        let ok = DualSenseHIDTouchReader.shared.enableAudioHaptics(padID: padID)
        k.asserted(now: now, ok: ok)
        if reason == .initial {
            guard ok else {
                let delay = backoff[d.id, default: HapticsRetryBackoff()].failed(now: now)
                log("audio: enableAudioHaptics HID write failed on \(d.name); rumble fallback, retry in \(Int(delay)) s")
                return false
            }
            return true
        }
        if reason.isEvent || reason == .idleGap || !ok {
            var gate = assertLogGates[reason] ?? HapticsRateGate(interval: 10)
            let g = gate.allow(now: now)
            assertLogGates[reason] = gate
            if g.allowed {
                let suffix = g.suppressedSinceLast > 0 ? " (+\(g.suppressedSinceLast) suppressed)" : ""
                log("audio: re-asserted audio-haptics mode on \(d.name) (\(reason.rawValue)) ok=\(ok)\(suffix)")
            }
        }
        return true
    }

    /// Something may have knocked the pads out of audio-haptics mode (Dictation, stream
    /// passthrough end, reconnect). Marks every HD pad; re-asserts now and after `delays` (s)
    /// without blocking, since macOS may send its own reports around the transition.
    /// During stream passthrough only the pending mark is kept (the first pulse afterwards
    /// re-asserts): nothing is sent and nothing is scheduled.
    func noteHapticsEvent(_ reason: HapticsAssertReason, reassertAfter delays: [Double] = []) {
        for pad in keepers.keys { keepers[pad]?.note(reason) }
        guard let token = passthrough.token() else { return }
        reassertNow(nil)
        let now = CACurrentMediaTime()
        pendingReasserts.removeAll { $0.due < now || $0.work.isCancelled }
        for delay in delays {
            let work = DispatchWorkItem { [weak self] in
                guard let self, self.passthrough.isCurrent(token) else { return }
                self.reassertNow(reason)
            }
            pendingReasserts.append((work, now + delay))
            DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: work)
        }
    }

    /// Unconfirmed hint (e.g. a DictationIM exit notification while Dictation was not active).
    /// Cheap: at most one report per second (HapticsModeKeeper.refreshInterval).
    func noteHapticsNotice() {
        for pad in keepers.keys { keepers[pad]?.note(.notice) }
        reassertNow(nil)
    }

    /// Explicit recovery: clears failure backoffs (retry right away) and re-asserts the mode.
    func requestHapticsRecovery(source: String) {
        let retried = backoff.values.filter { $0.failures > 0 }.count
        backoff.removeAll()
        for pad in keepers.keys { keepers[pad]?.note(.recovery) }
        reassertNow(nil)
        if retried > 0 || !keepers.isEmpty { log("audio: HD haptics recovery requested (\(source)); backoffs cleared=\(retried)") }
    }

    /// Standalone re-assert on pads whose HD output is in use. `reason` re-marks first.
    private func reassertNow(_ reason: HapticsAssertReason?) {
        guard passthrough.allowsDeviceIO else { return }
        let now = CACurrentMediaTime()
        for (pad, d) in bindings where renderers[d.id] != nil && keepers[pad]?.hasAsserted == true {
            if let reason { keepers[pad]?.note(reason) }
            assertMode(padID: pad, device: d, now: now, forPulse: false)
        }
    }
}
