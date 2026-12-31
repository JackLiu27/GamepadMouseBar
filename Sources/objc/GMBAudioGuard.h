// GMBAudioGuard: Objective-C exception firewall for the AVFAudio / Speech calls the Mac speech relay
// (voicerelay.swift) and the local feedback sounds (feedback.swift) make.
//
// AVFAudio reports many misuse / device-state problems by raising an Objective-C NSException
// (e.g. installTapOnBus: "Failed to create tap due to format mismatch", "required condition is
// false: ..."). Swift cannot catch NSExceptions: one raised on the voice relay queue terminates
// the whole process (SIGABRT), taking controller mouse, keyboard and haptics down with it.
//
// Each function makes exactly ONE AVFAudio call inside @try / @catch and hands any exception back
// as a value. The AVFAudio call is made from these Objective-C frames, so an exception never
// unwinds through Swift frames (which is undefined behaviour). Compiled with -fobjc-arc
// -fobjc-arc-exceptions (scripts/build.sh) so nothing leaks on the exception path.
//
// Exposed to Swift through GamepadMouseBar-Bridging-Header.h. Not part of scripts/test-macos.sh
// (pure Foundation sources only).

#import <Foundation/Foundation.h>
#import <AudioToolbox/AudioToolbox.h>
#import <AVFAudio/AVFAudio.h>
#import <Speech/Speech.h>

NS_ASSUME_NONNULL_BEGIN

/// -[AVAudioNode installTapOnBus:bufferSize:format:block:]. nil = installed; otherwise the caught
/// exception (the tap is not installed).
FOUNDATION_EXPORT NSException * _Nullable GMBAudioNodeInstallTap(AVAudioNode *node,
                                                                AVAudioNodeBus bus,
                                                                AVAudioFrameCount bufferSize,
                                                                AVAudioFormat * _Nullable format,
                                                                AVAudioNodeTapBlock block);

/// -[AVAudioNode removeTapOnBus:]. nil = done (also when no tap was installed).
FOUNDATION_EXPORT NSException * _Nullable GMBAudioNodeRemoveTap(AVAudioNode *node, AVAudioNodeBus bus);

/// -[AVAudioEngine startAndReturnError:]. Returns the caught exception, or nil when no exception
/// was raised; then *outError is nil on success or the NSError the start failed with.
FOUNDATION_EXPORT NSException * _Nullable GMBAudioEngineStart(AVAudioEngine *engine,
                                                             NSError * _Nullable * _Nullable outError);

/// -[AVAudioEngine stop]. nil = stopped.
FOUNDATION_EXPORT NSException * _Nullable GMBAudioEngineStop(AVAudioEngine *engine);

// MARK: AVAudioEngine input node (accessing it creates the AUHAL input unit and can raise while
// the default input device is switching, e.g. a 0 Hz / 0 ch format during an AirPods / HDMI change)

/// -[AVAudioEngine inputNode]. On an exception *outNode is nil.
FOUNDATION_EXPORT NSException * _Nullable GMBAudioEngineInputNode(AVAudioEngine *engine,
                                                                 AVAudioInputNode * _Nullable * _Nonnull outNode);

/// -[AVAudioIONode audioUnit]. *outUnit may be NULL without an exception (no unit).
FOUNDATION_EXPORT NSException * _Nullable GMBAudioIONodeAudioUnit(AVAudioIONode *node, AudioUnit _Nullable * _Nonnull outUnit);

/// -[AVAudioNode inputFormatForBus:] and -[AVAudioNode outputFormatForBus:] (both or neither).
FOUNDATION_EXPORT NSException * _Nullable GMBAudioNodeFormats(AVAudioNode *node, AVAudioNodeBus bus,
                                                             AVAudioFormat * _Nullable * _Nonnull outInputFormat,
                                                             AVAudioFormat * _Nullable * _Nonnull outOutputFormat);

// MARK: Speech

/// -[SFSpeechRecognizer initWithLocale:] (locale non-nil) or -[SFSpeechRecognizer init] (nil =
/// Locale.current), then sets its delegate queue when `queue` is non-nil. *outRecognizer is nil
/// for an unsupported locale or on an exception.
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRecognizerCreate(NSLocale * _Nullable locale,
                                                                   NSOperationQueue * _Nullable queue,
                                                                   SFSpeechRecognizer * _Nullable * _Nonnull outRecognizer);

/// -[SFSpeechRecognizer isAvailable]. NO on an exception.
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRecognizerIsAvailable(SFSpeechRecognizer *recognizer, BOOL *outAvailable);

/// -[SFSpeechRecognizer supportsOnDeviceRecognition]. NO on an exception.
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRecognizerSupportsOnDevice(SFSpeechRecognizer *recognizer, BOOL *outSupported);

/// A configured SFSpeechAudioBufferRecognitionRequest (shouldReportPartialResults,
/// requiresOnDeviceRecognition, addsPunctuation (macOS 13+), taskHint).
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRequestCreate(BOOL partialResults, BOOL onDevice, BOOL punctuation,
                                                                SFSpeechRecognitionTaskHint hint,
                                                                SFSpeechAudioBufferRecognitionRequest * _Nullable * _Nonnull outRequest);

/// -[SFSpeechRecognizer recognitionTaskWithRequest:resultHandler:]. *outTask is nil on an exception.
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRecognitionTaskStart(
    SFSpeechRecognizer *recognizer, SFSpeechRecognitionRequest *request,
    void (^handler)(SFSpeechRecognitionResult * _Nullable result, NSError * _Nullable error),
    SFSpeechRecognitionTask * _Nullable * _Nonnull outTask);

/// -[SFSpeechAudioBufferRecognitionRequest appendAudioPCMBuffer:]. Safe to call from the tap thread:
/// a raise is caught here, in this Objective-C frame, never unwinding through the Swift tap block.
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRequestAppend(SFSpeechAudioBufferRecognitionRequest *request,
                                                                AVAudioPCMBuffer *buffer);

/// -[SFSpeechAudioBufferRecognitionRequest endAudio].
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechRequestEndAudio(SFSpeechAudioBufferRecognitionRequest *request);

/// -[SFSpeechRecognitionTask cancel].
FOUNDATION_EXPORT NSException * _Nullable GMBSpeechTaskCancel(SFSpeechRecognitionTask *task);

// MARK: AVAudioPlayer (feedback chimes)

/// stop, currentTime = 0, play: restarts a short in-memory chime from the top.
FOUNDATION_EXPORT NSException * _Nullable GMBAudioPlayerRestart(AVAudioPlayer *player);

NS_ASSUME_NONNULL_END
