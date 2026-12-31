// Objective-C made visible to the Swift app target (scripts/build.sh: -import-objc-header).
// Keep this to tiny, dependency-free helpers; the pure test build (scripts/test-macos.sh) does
// not use it, so nothing in its PURE_SOURCES may reference these symbols.
#import "GMBAudioGuard.h"
#import "GMBCrashGuard.h"
