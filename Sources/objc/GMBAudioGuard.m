#import "GMBAudioGuard.h"

// See GMBAudioGuard.h. Every function: one AVFAudio / Speech call (or one tiny fixed sequence), every Objective-C exception caught and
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

NSException *GMBAudioEngineInputNode(AVAudioEngine *engine, AVAudioInputNode **outNode) {
    *outNode = nil;
    @try {
        *outNode = engine.inputNode;
        return nil;
    } @catch (NSException *exception) {
        *outNode = nil;
        return exception;
    } @catch (id thrown) {
        *outNode = nil;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBAudioIONodeAudioUnit(AVAudioIONode *node, AudioUnit *outUnit) {
    *outUnit = NULL;
    @try {
        *outUnit = node.audioUnit;
        return nil;
    } @catch (NSException *exception) {
        *outUnit = NULL;
        return exception;
    } @catch (id thrown) {
        *outUnit = NULL;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBAudioNodeFormats(AVAudioNode *node, AVAudioNodeBus bus,
                                 AVAudioFormat **outInputFormat, AVAudioFormat **outOutputFormat) {
    *outInputFormat = nil;
    *outOutputFormat = nil;
    @try {
        AVAudioFormat *input = [node inputFormatForBus:bus];
        AVAudioFormat *output = [node outputFormatForBus:bus];
        *outInputFormat = input;
        *outOutputFormat = output;
        return nil;
    } @catch (NSException *exception) {
        *outInputFormat = nil;
        *outOutputFormat = nil;
        return exception;
    } @catch (id thrown) {
        *outInputFormat = nil;
        *outOutputFormat = nil;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRecognizerCreate(NSLocale *locale, NSOperationQueue *queue, SFSpeechRecognizer **outRecognizer) {
    *outRecognizer = nil;
    @try {
        SFSpeechRecognizer *recognizer = locale ? [[SFSpeechRecognizer alloc] initWithLocale:locale]
                                                : [[SFSpeechRecognizer alloc] init];
        if (recognizer && queue) { recognizer.queue = queue; }
        *outRecognizer = recognizer;
        return nil;
    } @catch (NSException *exception) {
        *outRecognizer = nil;
        return exception;
    } @catch (id thrown) {
        *outRecognizer = nil;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRecognizerIsAvailable(SFSpeechRecognizer *recognizer, BOOL *outAvailable) {
    *outAvailable = NO;
    @try {
        *outAvailable = recognizer.isAvailable;
        return nil;
    } @catch (NSException *exception) {
        *outAvailable = NO;
        return exception;
    } @catch (id thrown) {
        *outAvailable = NO;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRecognizerSupportsOnDevice(SFSpeechRecognizer *recognizer, BOOL *outSupported) {
    *outSupported = NO;
    @try {
        *outSupported = recognizer.supportsOnDeviceRecognition;
        return nil;
    } @catch (NSException *exception) {
        *outSupported = NO;
        return exception;
    } @catch (id thrown) {
        *outSupported = NO;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRequestCreate(BOOL partialResults, BOOL onDevice, BOOL punctuation,
                                    SFSpeechRecognitionTaskHint hint,
                                    SFSpeechAudioBufferRecognitionRequest **outRequest) {
    *outRequest = nil;
    @try {
        SFSpeechAudioBufferRecognitionRequest *request = [[SFSpeechAudioBufferRecognitionRequest alloc] init];
        request.shouldReportPartialResults = partialResults;
        request.requiresOnDeviceRecognition = onDevice;
        request.addsPunctuation = punctuation;   // macOS 13+ (deployment target)
        request.taskHint = hint;
        *outRequest = request;
        return nil;
    } @catch (NSException *exception) {
        *outRequest = nil;
        return exception;
    } @catch (id thrown) {
        *outRequest = nil;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRecognitionTaskStart(SFSpeechRecognizer *recognizer, SFSpeechRecognitionRequest *request,
                                           void (^handler)(SFSpeechRecognitionResult *result, NSError *error),
                                           SFSpeechRecognitionTask **outTask) {
    *outTask = nil;
    @try {
        *outTask = [recognizer recognitionTaskWithRequest:request resultHandler:handler];
        return nil;
    } @catch (NSException *exception) {
        *outTask = nil;
        return exception;
    } @catch (id thrown) {
        *outTask = nil;
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRequestAppend(SFSpeechAudioBufferRecognitionRequest *request, AVAudioPCMBuffer *buffer) {
    @try {
        [request appendAudioPCMBuffer:buffer];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechRequestEndAudio(SFSpeechAudioBufferRecognitionRequest *request) {
    @try {
        [request endAudio];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBSpeechTaskCancel(SFSpeechRecognitionTask *task) {
    @try {
        [task cancel];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}

NSException *GMBAudioPlayerRestart(AVAudioPlayer *player) {
    @try {
        [player stop];
        player.currentTime = 0;
        [player play];
        return nil;
    } @catch (NSException *exception) {
        return exception;
    } @catch (id thrown) {
        return GMBWrapForeignException(thrown);
    }
}
