// GMBAudioGuard: Objective-C exception firewall for the AVFAudio calls the Mac speech relay makes.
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
#import <AVFAudio/AVFAudio.h>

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

NS_ASSUME_NONNULL_END
