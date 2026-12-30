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
// GamepadMouseBar never opens an input stream: Dictation records, not us.

enum CoreAudioQuery {
    static let system = AudioObjectID(kAudioObjectSystemObject)

    static func address(_ selector: AudioObjectPropertySelector,
                        _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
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
final class AudioHapticsRenderer {
    let deviceID: AudioDeviceID
    let channels: Int
    let hapticChannels: [Int]
    let sampleRate: Double

    private var unit: AudioUnit?
    private var running = false
    private let lock = NSLock()
    private var pending: [Float] = []   // interleaved frames
    private var position = 0
    private var idleStop: DispatchWorkItem?

    init?(device: ControllerAudioDevice) {
        guard let haptic = HapticWaveform.hapticChannels(outputChannels: device.outputChannels) else { return nil }
        deviceID = device.id
        channels = device.outputChannels
        hapticChannels = haptic
        sampleRate = CoreAudioQuery.sampleRate(device.id)
        guard setUp() else { return nil }
    }

    deinit {
        if let unit {
            if running { AudioOutputUnitStop(unit) }
            AudioUnitUninitialize(unit)
            AudioComponentInstanceDispose(unit)
        }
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

    /// Main thread.
    func play(_ intent: FeedbackIntent) {
        guard let unit else { return }
        let mono = HapticWaveform.synthesize(intent, rate: sampleRate)
        let frames = HapticWaveform.interleave(mono, channels: channels, hapticChannels: hapticChannels)
        lock.lock()
        pending = frames
        position = 0
        lock.unlock()
        if !running {
            running = AudioOutputUnitStart(unit) == noErr
        }
        idleStop?.cancel()
        let work = DispatchWorkItem { [weak self] in
            guard let self, let unit = self.unit, self.running else { return }
            AudioOutputUnitStop(unit)
            self.running = false
        }
        idleStop = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.0, execute: work)
    }

    /// Real-time render thread: never blocks (try-lock), silence when nothing is pending.
    fileprivate func render(frames: Int, ioData: UnsafeMutablePointer<AudioBufferList>?) {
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
    private var failed: Set<AudioDeviceID> = []
    private var routeGuard = AudioRouteGuard()
    private var known: Set<AudioDeviceID> = []
    private var started = false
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
            renderers.removeValue(forKey: id)
            failed.remove(id)
        }
        known = current
        rescan(now: now, initial: false)
        onDevicesChanged?()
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

    /// The pad's own audio device can render HD haptics (>= 4 output channels).
    func hapticsReady(padID: String) -> Bool {
        guard let d = bindings[padID] else { return false }
        return HapticWaveform.hapticChannels(outputChannels: d.outputChannels) != nil && !failed.contains(d.id)
    }

    /// Plays `intent` on the pad's own controller audio channels 3/4. False when unavailable.
    func play(_ intent: FeedbackIntent, padID: String) -> Bool {
        guard hapticsReady(padID: padID), let d = bindings[padID] else { return false }
        if renderers[d.id] == nil {
            guard let r = AudioHapticsRenderer(device: d) else {
                failed.insert(d.id)
                log("audio: could not open HD haptics output on \(d.name); falling back to rumble")
                return false
            }
            renderers[d.id] = r
            log("audio: HD haptics output open on \(d.name) (\(r.channels) ch @ \(Int(r.sampleRate)) Hz, haptics on channels 3/4)")
            if !DualSenseHIDTouchReader.shared.enableAudioHaptics(padID: padID) {
                failed.insert(d.id)
                renderers.removeValue(forKey: d.id)
                log("audio: enableAudioHaptics HID write failed on \(d.name); falling back to rumble")
                return false
            }
        }
        renderers[d.id]?.play(intent)
        return true
    }
}
