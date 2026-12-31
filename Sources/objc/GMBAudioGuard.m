#import "GMBAudioGuard.h"

// See GMBAudioGuard.h. Every function: one AVFAudio call, every Objective-C exception caught and
// returned (never rethrown, never logged here; the Swift caller logs name + reason and tears the
// voice session down).

/// Anything thrown that is not an NSException (legal in Objective-C, never seen from AVFAudio)
/// is still caught and wrapped so the caller always gets a name and a reason.
static NSException *GMBWrapForeignException(id thrown) {
    return [NSException exceptionWithName:@"GMBNonNSException"
                                   reason:[NSString stringWithFormat:@"%@", thrown]
                                 userInfo:nil];
}

NSException *GMBAudioNodeInstallTap(AVAudioNode *node, AVAudioNodeBus bus, AVAudioFrameCount bufferSize,
                                    AVAudioFormat *format, AVAudioNodeTapBlock block) {
    @try {
        [node installTapOnBus:bus bufferSize:bufferSize format:format block:block];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBAudioNodeRemoveTap(AVAudioNode *node, AVAudioNodeBus bus) {
    @try {
        [node removeTapOnBus:bus];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBAudioEngineStart(AVAudioEngine *engine, NSError **outError) {
    if (outError) { *outError = nil; }
    @try {
        NSError *error = nil;
        if (![engine startAndReturnError:&error]) {
            if (outError) {
                *outError = error ?: [NSError errorWithDomain:@"io.github.jackliu27.GamepadMouseBar.audio"
                                                         code:-1
                                                     userInfo:@{NSLocalizedDescriptionKey: @"AVAudioEngine start failed"}];
            }
        }
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBAudioEngineStop(AVAudioEngine *engine) {
    @try {
        [engine stop];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}
