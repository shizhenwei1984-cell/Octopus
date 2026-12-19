#import <Cocoa/Cocoa.h>
#import <CoreGraphics/CoreGraphics.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreVideo/CoreVideo.h>
#import <ImageIO/ImageIO.h>
#import <Metal/Metal.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#import <pthread.h>
#import <stdlib.h>
#import <string.h>
#import <math.h>

typedef struct {
    uint32_t windowId;
    double scale;
    double winWidth;
    double winHeight;
    double contentOffsetX;
    double contentOffsetY;
    double contentWidth;
    double contentHeight;
    int contentFlipped;
} E2EWindowGeometry;

typedef struct {
    int triggered;
    double triggerPtsSec;
    double triggerCbSec;
    int changedPixels;
    double meanAbsDiff;
    int64_t frameSeq;
    int framesChecked;
} E2EWatchResult;

typedef struct {
    double ptsSec;
    double cbSec;
    int changedPixels;
    double meanAbsDiff;
    int64_t frameSeq;
} E2EMotionFrame;

static NSWindow *resolveOwnWindow(void *handle) {
    if (!handle) return nil;
    id obj = (__bridge id)handle;
    NSWindow *win = nil;
    if ([obj isKindOfClass:[NSWindow class]]) {
        win = (NSWindow *)obj;
    } else if ([obj isKindOfClass:[NSView class]]) {
        win = [((NSView *)obj) window];
    }
    if (!win) return nil;
    // Strictly scope to windows owned by this process's NSApplication.
    if (![[NSApp windows] containsObject:win]) {
        return nil;
    }
    return win;
}

static NSPoint dipToWindowPoint(NSWindow *win, double dipX, double dipY) {
    NSView *cv = [win contentView];
    if (!cv) {
        return NSMakePoint(dipX, win.frame.size.height - dipY);
    }
    NSRect b = [cv bounds];
    NSPoint localPt = [cv isFlipped]
        ? NSMakePoint(dipX, dipY)
        : NSMakePoint(dipX, b.size.height - dipY);
    return [cv convertPoint:localPt toView:nil];
}

double e2e_host_time_sec(void) {
    return CMTimeGetSeconds(CMClockGetTime(CMClockGetHostTimeClock()));
}

int e2e_metal_device_info(char *nameBuf, int nameBufLen, int *outIsLowPower, int *outIsHeadless) {
    id<MTLDevice> dev = MTLCreateSystemDefaultDevice();
    if (!dev) return 0;
    if (nameBuf && nameBufLen > 0) {
        const char *utf8 = [[dev name] UTF8String];
        strncpy(nameBuf, utf8 ? utf8 : "unknown", (size_t)(nameBufLen - 1));
        nameBuf[nameBufLen - 1] = '\0';
    }
    if (outIsLowPower) *outIsLowPower = [dev isLowPower] ? 1 : 0;
    if (outIsHeadless) *outIsHeadless = [dev isHeadless] ? 1 : 0;
    return 1;
}

int e2e_activate_window(void *handle, E2EWindowGeometry *outGeo) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;

    // Called once at own test window startup only; never called to force focus during probes.
    [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
    [win makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];

    if (outGeo) {
        NSRect frame = [win frame];
        NSView *cv = [win contentView];
        NSRect cvInWin = cv ? [cv convertRect:[cv bounds] toView:nil] : NSMakeRect(0, 0, frame.size.width, frame.size.height);
        outGeo->windowId = (uint32_t)[win windowNumber];
        outGeo->scale = [win backingScaleFactor];
        outGeo->winWidth = frame.size.width;
        outGeo->winHeight = frame.size.height;
        outGeo->contentOffsetX = cvInWin.origin.x;
        outGeo->contentOffsetY = frame.size.height - (cvInWin.origin.y + cvInWin.size.height);
        outGeo->contentWidth = cvInWin.size.width;
        outGeo->contentHeight = cvInWin.size.height;
        outGeo->contentFlipped = (cv && [cv isFlipped]) ? 1 : 0;
    }
    return 1;
}

int e2e_get_window_geometry(void *handle, E2EWindowGeometry *outGeo) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win || !outGeo) return 0;
    NSRect frame = [win frame];
    NSView *cv = [win contentView];
    NSRect cvInWin = cv ? [cv convertRect:[cv bounds] toView:nil] : NSMakeRect(0, 0, frame.size.width, frame.size.height);
    outGeo->windowId = (uint32_t)[win windowNumber];
    outGeo->scale = [win backingScaleFactor];
    outGeo->winWidth = frame.size.width;
    outGeo->winHeight = frame.size.height;
    outGeo->contentOffsetX = cvInWin.origin.x;
    outGeo->contentOffsetY = frame.size.height - (cvInWin.origin.y + cvInWin.size.height);
    outGeo->contentWidth = cvInWin.size.width;
    outGeo->contentHeight = cvInWin.size.height;
    outGeo->contentFlipped = (cv && [cv isFlipped]) ? 1 : 0;
    return 1;
}

int e2e_resize_window(void *handle, double width, double height) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;
    NSRect frame = [win frame];
    NSRect newFrame = NSMakeRect(frame.origin.x, frame.origin.y + (frame.size.height - height), width, height);
    [win setFrame:newFrame display:YES animate:NO];
    return 1;
}

int e2e_send_mouse_click(void *handle, double dipX, double dipY, double *outSendHostSec) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;
    NSPoint pt = dipToWindowPoint(win, dipX, dipY);
    NSInteger winNum = [win windowNumber];
    NSTimeInterval ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *move = [NSEvent mouseEventWithType:NSEventTypeMouseMoved
                                       location:pt
                                  modifierFlags:0
                                      timestamp:ts
                                   windowNumber:winNum
                                        context:nil
                                    eventNumber:0
                                     clickCount:0
                                       pressure:0.0];
    if (move) [win sendEvent:move];

    double tSend = e2e_host_time_sec();
    if (outSendHostSec) *outSendHostSec = tSend;
    ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *down = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDown
                                       location:pt
                                  modifierFlags:0
                                      timestamp:ts
                                   windowNumber:winNum
                                        context:nil
                                    eventNumber:1
                                     clickCount:1
                                       pressure:1.0];
    NSEvent *up = [NSEvent mouseEventWithType:NSEventTypeLeftMouseUp
                                     location:pt
                                modifierFlags:0
                                    timestamp:ts + 0.001
                                 windowNumber:winNum
                                      context:nil
                                  eventNumber:2
                                   clickCount:1
                                     pressure:0.0];
    if (down) [win sendEvent:down];
    if (up) [win sendEvent:up];
    return 1;
}

int e2e_send_mouse_down(void *handle, double dipX, double dipY, int eventNum, double *outSendHostSec) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;
    NSPoint pt = dipToWindowPoint(win, dipX, dipY);
    NSInteger winNum = [win windowNumber];
    NSTimeInterval ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *move = [NSEvent mouseEventWithType:NSEventTypeMouseMoved
                                       location:pt
                                  modifierFlags:0
                                      timestamp:ts
                                   windowNumber:winNum
                                        context:nil
                                    eventNumber:eventNum
                                     clickCount:0
                                       pressure:0.0];
    if (move) [win sendEvent:move];

    double tSend = e2e_host_time_sec();
    if (outSendHostSec) *outSendHostSec = tSend;
    ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *down = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDown
                                       location:pt
                                  modifierFlags:0
                                      timestamp:ts
                                   windowNumber:winNum
                                        context:nil
                                    eventNumber:eventNum + 1
                                     clickCount:1
                                       pressure:1.0];
    if (down) [win sendEvent:down];
    return 1;
}

int e2e_send_mouse_dragged(void *handle, double dipX, double dipY, int eventNum, double *outSendHostSec) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;
    NSPoint pt = dipToWindowPoint(win, dipX, dipY);
    NSInteger winNum = [win windowNumber];
    double tSend = e2e_host_time_sec();
    if (outSendHostSec) *outSendHostSec = tSend;
    NSTimeInterval ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *drag = [NSEvent mouseEventWithType:NSEventTypeLeftMouseDragged
                                       location:pt
                                  modifierFlags:0
                                      timestamp:ts
                                   windowNumber:winNum
                                        context:nil
                                    eventNumber:eventNum
                                     clickCount:1
                                       pressure:1.0];
    if (drag) [win sendEvent:drag];
    return 1;
}

int e2e_send_mouse_up(void *handle, double dipX, double dipY, int eventNum, double *outSendHostSec) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;
    NSPoint pt = dipToWindowPoint(win, dipX, dipY);
    NSInteger winNum = [win windowNumber];
    double tSend = e2e_host_time_sec();
    if (outSendHostSec) *outSendHostSec = tSend;
    NSTimeInterval ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *up = [NSEvent mouseEventWithType:NSEventTypeLeftMouseUp
                                     location:pt
                                modifierFlags:0
                                    timestamp:ts
                                 windowNumber:winNum
                                      context:nil
                                  eventNumber:eventNum
                                   clickCount:1
                                     pressure:0.0];
    if (up) [win sendEvent:up];
    return 1;
}

int e2e_send_key_char(void *handle, uint16_t keyCode, const char *utf8Char, double *outSendHostSec) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win || !utf8Char) return 0;
    NSString *chars = [NSString stringWithUTF8String:utf8Char];
    if (!chars) return 0;
    NSInteger winNum = [win windowNumber];

    double tSend = e2e_host_time_sec();
    if (outSendHostSec) *outSendHostSec = tSend;
    NSTimeInterval ts = [[NSProcessInfo processInfo] systemUptime];

    NSEvent *down = [NSEvent keyEventWithType:NSEventTypeKeyDown
                                     location:NSMakePoint(0, 0)
                                modifierFlags:0
                                    timestamp:ts
                                 windowNumber:winNum
                                      context:nil
                                   characters:chars
                  charactersIgnoringModifiers:chars
                                    isARepeat:NO
                                      keyCode:keyCode];
    NSEvent *up = [NSEvent keyEventWithType:NSEventTypeKeyUp
                                   location:NSMakePoint(0, 0)
                              modifierFlags:0
                                  timestamp:ts + 0.001
                               windowNumber:winNum
                                    context:nil
                                 characters:chars
                charactersIgnoringModifiers:chars
                                  isARepeat:NO
                                    keyCode:keyCode];
    if (down) [win sendEvent:down];
    if (up) [win sendEvent:up];
    return 1;
}

int e2e_send_scroll_wheel(void *handle, double dipX, double dipY, int32_t linesY, double *outSendHostSec) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;
    NSPoint winPt = dipToWindowPoint(win, dipX, dipY);
    NSPoint cocoaScreenPt = [win convertPointToScreen:winPt];
    CGFloat primaryH = [[[NSScreen screens] firstObject] frame].size.height;
    CGPoint cgPt = CGPointMake(cocoaScreenPt.x, primaryH - cocoaScreenPt.y);

    NSTimeInterval ts = [[NSProcessInfo processInfo] systemUptime];
    NSEvent *move = [NSEvent mouseEventWithType:NSEventTypeMouseMoved
                                       location:winPt
                                  modifierFlags:0
                                      timestamp:ts
                                   windowNumber:[win windowNumber]
                                        context:nil
                                    eventNumber:0
                                     clickCount:0
                                       pressure:0.0];
    if (move) [win sendEvent:move];

    CGEventRef cgEv = CGEventCreateScrollWheelEvent(NULL, kCGScrollEventUnitLine, 1, linesY);
    if (!cgEv) return 0;
    CGEventSetLocation(cgEv, cgPt);
    NSEvent *scrollEv = [NSEvent eventWithCGEvent:cgEv];
    CFRelease(cgEv);
    if (!scrollEv) return 0;

    double tSend = e2e_host_time_sec();
    if (outSendHostSec) *outSendHostSec = tSend;

    // Route directly to our own NSWindow's view hit-test target (never global HID post).
    NSView *cv = [win contentView];
    NSView *targetView = cv ? [cv hitTest:winPt] : nil;
    if (targetView) {
        [targetView scrollWheel:scrollEv];
    } else {
        [win sendEvent:scrollEv];
    }
    return 1;
}

// ---------- ScreenCaptureKit Own-Window Stream & Zero-Copy ROI Watch ----------

#define MAX_MOTION_FRAMES 2048

@interface E2ESckCapture : NSObject <SCStreamOutput, SCStreamDelegate> {
    @public
    pthread_mutex_t _lock;
    pthread_cond_t _cond;
    SCStream *_stream;
    dispatch_queue_t _queue;
    uint32_t _targetWindowId;
    double _captureScale;

    uint8_t *_latestBuf;
    size_t _latestCap;
    int _latestW;
    int _latestH;
    int _latestStride;
    double _latestPts;
    double _latestCb;
    int64_t _frameSeq;
    int _streamActive;

    int _watchActive;
    int _watchX, _watchY, _watchW, _watchH;
    double _watchMinPts;
    int _watchChanThresh;
    int _watchMinPixels;
    uint8_t *_watchBaseline;
    size_t _watchBaselineCap;
    int _watchBaselineReady;
    E2EWatchResult _watchResult;

    int _motionActive;
    int _motionX, _motionY, _motionW, _motionH;
    int _motionChanThresh;
    uint8_t *_motionPrev;
    size_t _motionPrevCap;
    int _motionHasPrev;
    E2EMotionFrame _motionFrames[MAX_MOTION_FRAMES];
    int _motionCount;
}
@end

static void copyRoi(const uint8_t *src, int srcStride, int srcW, int srcH,
                    int rx, int ry, int rw, int rh,
                    uint8_t **dst, size_t *dstCap, int *outW, int *outH) {
    if (rx < 0) { rw += rx; rx = 0; }
    if (ry < 0) { rh += ry; ry = 0; }
    if (rx + rw > srcW) rw = srcW - rx;
    if (ry + rh > srcH) rh = srcH - ry;
    if (rw <= 0 || rh <= 0) {
        *outW = 0;
        *outH = 0;
        return;
    }
    size_t rowBytes = (size_t)rw * 4;
    size_t need = rowBytes * (size_t)rh;
    if (need > *dstCap) {
        uint8_t *nb = (uint8_t *)realloc(*dst, need);
        if (!nb) {
            *outW = 0;
            *outH = 0;
            return;
        }
        *dst = nb;
        *dstCap = need;
    }
    for (int y = 0; y < rh; y++) {
        memcpy(*dst + (size_t)y * rowBytes, src + (size_t)(ry + y) * (size_t)srcStride + (size_t)rx * 4, rowBytes);
    }
    *outW = rw;
    *outH = rh;
}

static void diffRoi(const uint8_t *src, int srcStride, int srcW, int srcH,
                    int rx, int ry, int rw, int rh,
                    const uint8_t *base, int chanThresh,
                    int *outChangedPixels, double *outMeanAbsDiff) {
    if (rx < 0) { rw += rx; rx = 0; }
    if (ry < 0) { rh += ry; ry = 0; }
    if (rx + rw > srcW) rw = srcW - rx;
    if (ry + rh > srcH) rh = srcH - ry;
    if (rw <= 0 || rh <= 0 || !base) {
        *outChangedPixels = 0;
        *outMeanAbsDiff = 0.0;
        return;
    }
    int changed = 0;
    int64_t sumDiff = 0;
    size_t rowBytes = (size_t)rw * 4;
    for (int y = 0; y < rh; y++) {
        const uint8_t *srow = src + (size_t)(ry + y) * (size_t)srcStride + (size_t)rx * 4;
        const uint8_t *brow = base + (size_t)y * rowBytes;
        for (int x = 0; x < rw; x++) {
            size_t o = (size_t)x * 4;
            int db = abs((int)srow[o + 0] - (int)brow[o + 0]);
            int dg = abs((int)srow[o + 1] - (int)brow[o + 1]);
            int dr = abs((int)srow[o + 2] - (int)brow[o + 2]);
            sumDiff += db + dg + dr;
            if (db > chanThresh || dg > chanThresh || dr > chanThresh) {
                changed++;
            }
        }
    }
    *outChangedPixels = changed;
    *outMeanAbsDiff = (double)sumDiff / (double)((int64_t)rw * rh * 3);
}

@implementation E2ESckCapture

- (instancetype)init {
    self = [super init];
    if (self) {
        pthread_mutex_init(&_lock, NULL);
        pthread_cond_init(&_cond, NULL);
        _queue = dispatch_queue_create("octopus.e2e.sck", DISPATCH_QUEUE_SERIAL);
    }
    return self;
}

- (void)dealloc {
    free(_latestBuf);
    free(_watchBaseline);
    free(_motionPrev);
    pthread_cond_destroy(&_cond);
    pthread_mutex_destroy(&_lock);
}

- (void)stream:(SCStream *)stream didOutputSampleBuffer:(CMSampleBufferRef)sampleBuffer ofType:(SCStreamOutputType)type {
    if (type != SCStreamOutputTypeScreen) return;
    CVImageBufferRef img = CMSampleBufferGetImageBuffer(sampleBuffer);
    if (!img) return;
    double cbSec = e2e_host_time_sec();
    double ptsSec = CMTimeGetSeconds(CMSampleBufferGetPresentationTimeStamp(sampleBuffer));

    CVPixelBufferLockBaseAddress(img, kCVPixelBufferLock_ReadOnly);
    const uint8_t *baseAddr = (const uint8_t *)CVPixelBufferGetBaseAddress(img);
    int w = (int)CVPixelBufferGetWidth(img);
    int h = (int)CVPixelBufferGetHeight(img);
    int stride = (int)CVPixelBufferGetBytesPerRow(img);

    if (baseAddr && w > 0 && h > 0) {
        pthread_mutex_lock(&_lock);
        size_t need = (size_t)stride * (size_t)h;
        if (need > _latestCap) {
            uint8_t *nb = (uint8_t *)realloc(_latestBuf, need);
            if (nb) {
                _latestBuf = nb;
                _latestCap = need;
            }
        }
        if (_latestBuf && need <= _latestCap) {
            memcpy(_latestBuf, baseAddr, need);
            _latestW = w;
            _latestH = h;
            _latestStride = stride;
            _latestPts = ptsSec;
            _latestCb = cbSec;
            _frameSeq++;

            if (_watchActive && _watchBaselineReady && ptsSec >= _watchMinPts) {
                _watchResult.framesChecked++;
                int changed = 0;
                double meanDiff = 0.0;
                diffRoi(baseAddr, stride, w, h,
                        _watchX, _watchY, _watchW, _watchH,
                        _watchBaseline, _watchChanThresh,
                        &changed, &meanDiff);
                if (changed >= _watchMinPixels) {
                    _watchResult.triggered = 1;
                    _watchResult.triggerPtsSec = ptsSec;
                    _watchResult.triggerCbSec = cbSec;
                    _watchResult.changedPixels = changed;
                    _watchResult.meanAbsDiff = meanDiff;
                    _watchResult.frameSeq = _frameSeq;
                    _watchActive = 0;
                }
            }

            if (_motionActive && _motionCount < MAX_MOTION_FRAMES) {
                int changed = 0;
                double meanDiff = 0.0;
                if (_motionHasPrev) {
                    diffRoi(baseAddr, stride, w, h,
                            _motionX, _motionY, _motionW, _motionH,
                            _motionPrev, _motionChanThresh,
                            &changed, &meanDiff);
                }
                int cw = 0, ch = 0;
                copyRoi(baseAddr, stride, w, h,
                        _motionX, _motionY, _motionW, _motionH,
                        &_motionPrev, &_motionPrevCap, &cw, &ch);
                _motionHasPrev = (cw > 0 && ch > 0) ? 1 : 0;
                E2EMotionFrame *mf = &_motionFrames[_motionCount++];
                mf->ptsSec = ptsSec;
                mf->cbSec = cbSec;
                mf->changedPixels = changed;
                mf->meanAbsDiff = meanDiff;
                mf->frameSeq = _frameSeq;
            }

            pthread_cond_broadcast(&_cond);
        }
        pthread_mutex_unlock(&_lock);
    }

    CVPixelBufferUnlockBaseAddress(img, kCVPixelBufferLock_ReadOnly);
}

- (void)stream:(SCStream *)stream didStopWithError:(NSError *)error {
    pthread_mutex_lock(&_lock);
    _streamActive = 0;
    pthread_cond_broadcast(&_cond);
    pthread_mutex_unlock(&_lock);
}

@end

static E2ESckCapture *g_capture = nil;

int e2e_sck_start(uint32_t windowId, double captureScale, int targetFps, char *errBuf, int errBufLen) {
    if (!g_capture) {
        g_capture = [[E2ESckCapture alloc] init];
    }
    if (errBuf && errBufLen > 0) errBuf[0] = '\0';
    g_capture->_targetWindowId = windowId;
    g_capture->_captureScale = captureScale > 0 ? captureScale : 1.0;

    dispatch_semaphore_t sem = dispatch_semaphore_create(0);
    __block int ok = 0;
    __block NSString *errMsg = nil;

    [SCShareableContent getCurrentProcessShareableContentWithCompletionHandler:^(SCShareableContent * _Nullable content, NSError * _Nullable error) {
        if (error) {
            errMsg = [error description];
            dispatch_semaphore_signal(sem);
            return;
        }
        SCWindow *target = nil;
        for (SCWindow *w in content.windows) {
            if (w.windowID == windowId) {
                target = w;
                break;
            }
        }
        if (!target) {
            errMsg = [NSString stringWithFormat:@"SCWindow %u not found in current process (%lu windows)",
                      windowId, (unsigned long)content.windows.count];
            dispatch_semaphore_signal(sem);
            return;
        }
        SCContentFilter *filter = [[SCContentFilter alloc] initWithDesktopIndependentWindow:target];
        SCStreamConfiguration *cfg = [[SCStreamConfiguration alloc] init];
        cfg.width = (size_t)llround(target.frame.size.width * g_capture->_captureScale);
        cfg.height = (size_t)llround(target.frame.size.height * g_capture->_captureScale);
        cfg.minimumFrameInterval = CMTimeMake(1, targetFps > 0 ? targetFps : 120);
        cfg.pixelFormat = kCVPixelFormatType_32BGRA;
        cfg.showsCursor = NO;
        cfg.capturesAudio = NO;
        cfg.queueDepth = 5;

        NSError *addErr = nil;
        SCStream *stream = [[SCStream alloc] initWithFilter:filter configuration:cfg delegate:g_capture];
        if (![stream addStreamOutput:g_capture type:SCStreamOutputTypeScreen sampleHandlerQueue:g_capture->_queue error:&addErr]) {
            errMsg = addErr ? [addErr description] : @"addStreamOutput failed";
            dispatch_semaphore_signal(sem);
            return;
        }
        g_capture->_stream = stream;
        [stream startCaptureWithCompletionHandler:^(NSError * _Nullable startErr) {
            if (startErr) {
                errMsg = [startErr description];
            } else {
                pthread_mutex_lock(&g_capture->_lock);
                g_capture->_streamActive = 1;
                pthread_mutex_unlock(&g_capture->_lock);
                ok = 1;
            }
            dispatch_semaphore_signal(sem);
        }];
    }];

    dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 10 * NSEC_PER_SEC));
    if (!ok && errMsg && errBuf && errBufLen > 0) {
        strncpy(errBuf, [errMsg UTF8String], (size_t)(errBufLen - 1));
        errBuf[errBufLen - 1] = '\0';
    }
    return ok;
}

int e2e_sck_update_size(double winWidth, double winHeight, double captureScale, int targetFps) {
    if (!g_capture || !g_capture->_stream) return 0;
    g_capture->_captureScale = captureScale > 0 ? captureScale : 1.0;
    SCStreamConfiguration *cfg = [[SCStreamConfiguration alloc] init];
    cfg.width = (size_t)llround(winWidth * g_capture->_captureScale);
    cfg.height = (size_t)llround(winHeight * g_capture->_captureScale);
    cfg.minimumFrameInterval = CMTimeMake(1, targetFps > 0 ? targetFps : 120);
    cfg.pixelFormat = kCVPixelFormatType_32BGRA;
    cfg.showsCursor = NO;
    cfg.capturesAudio = NO;
    cfg.queueDepth = 5;
    dispatch_semaphore_t sem = dispatch_semaphore_create(0);
    __block int ok = 0;
    [g_capture->_stream updateConfiguration:cfg completionHandler:^(NSError * _Nullable err) {
        ok = (err == nil) ? 1 : 0;
        dispatch_semaphore_signal(sem);
    }];
    dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC));
    return ok;
}

void e2e_sck_stop(void) {
    if (!g_capture || !g_capture->_stream) return;
    dispatch_semaphore_t sem = dispatch_semaphore_create(0);
    [g_capture->_stream stopCaptureWithCompletionHandler:^(NSError * _Nullable err) {
        dispatch_semaphore_signal(sem);
    }];
    dispatch_semaphore_wait(sem, dispatch_time(DISPATCH_TIME_NOW, 3 * NSEC_PER_SEC));
    g_capture->_stream = nil;
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_streamActive = 0;
    pthread_mutex_unlock(&g_capture->_lock);
}

int64_t e2e_sck_get_frame_seq(int *outW, int *outH, double *outPts) {
    if (!g_capture) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    int64_t seq = g_capture->_frameSeq;
    if (outW) *outW = g_capture->_latestW;
    if (outH) *outH = g_capture->_latestH;
    if (outPts) *outPts = g_capture->_latestPts;
    pthread_mutex_unlock(&g_capture->_lock);
    return seq;
}

int e2e_sck_arm_watch(int rx, int ry, int rw, int rh, double minPtsSec, int chanThresh, int minChangedPixels) {
    if (!g_capture) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    if (!g_capture->_latestBuf || g_capture->_latestW <= 0 || g_capture->_latestH <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    int cw = 0, ch = 0;
    copyRoi(g_capture->_latestBuf, g_capture->_latestStride, g_capture->_latestW, g_capture->_latestH,
            rx, ry, rw, rh,
            &g_capture->_watchBaseline, &g_capture->_watchBaselineCap, &cw, &ch);
    g_capture->_watchX = rx;
    g_capture->_watchY = ry;
    g_capture->_watchW = cw;
    g_capture->_watchH = ch;
    g_capture->_watchMinPts = minPtsSec;
    g_capture->_watchChanThresh = chanThresh;
    g_capture->_watchMinPixels = minChangedPixels;
    g_capture->_watchBaselineReady = (cw > 0 && ch > 0) ? 1 : 0;
    memset(&g_capture->_watchResult, 0, sizeof(E2EWatchResult));
    g_capture->_watchActive = g_capture->_watchBaselineReady;
    pthread_mutex_unlock(&g_capture->_lock);
    return g_capture->_watchBaselineReady;
}

void e2e_sck_set_watch_min_pts(double minPtsSec) {
    if (!g_capture) return;
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_watchMinPts = minPtsSec;
    pthread_mutex_unlock(&g_capture->_lock);
}

int e2e_sck_poll_watch(E2EWatchResult *outResult) {
    if (!g_capture || !outResult) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    *outResult = g_capture->_watchResult;
    int trig = g_capture->_watchResult.triggered;
    pthread_mutex_unlock(&g_capture->_lock);
    return trig;
}

void e2e_sck_cancel_watch(void) {
    if (!g_capture) return;
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_watchActive = 0;
    pthread_mutex_unlock(&g_capture->_lock);
}

int e2e_sck_start_motion_log(int rx, int ry, int rw, int rh, int chanThresh) {
    if (!g_capture) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_motionX = rx;
    g_capture->_motionY = ry;
    g_capture->_motionW = rw;
    g_capture->_motionH = rh;
    g_capture->_motionChanThresh = chanThresh;
    g_capture->_motionCount = 0;
    g_capture->_motionHasPrev = 0;
    if (g_capture->_latestBuf && g_capture->_latestW > 0 && g_capture->_latestH > 0) {
        int cw = 0, ch = 0;
        copyRoi(g_capture->_latestBuf, g_capture->_latestStride, g_capture->_latestW, g_capture->_latestH,
                rx, ry, rw, rh,
                &g_capture->_motionPrev, &g_capture->_motionPrevCap, &cw, &ch);
        g_capture->_motionHasPrev = (cw > 0 && ch > 0) ? 1 : 0;
    }
    g_capture->_motionActive = 1;
    pthread_mutex_unlock(&g_capture->_lock);
    return 1;
}

int e2e_sck_stop_motion_log(E2EMotionFrame *outFrames, int maxFrames) {
    if (!g_capture) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_motionActive = 0;
    int n = g_capture->_motionCount;
    if (outFrames && maxFrames > 0) {
        int copyN = n < maxFrames ? n : maxFrames;
        memcpy(outFrames, g_capture->_motionFrames, (size_t)copyN * sizeof(E2EMotionFrame));
    }
    pthread_mutex_unlock(&g_capture->_lock);
    return n;
}

int e2e_sck_save_png(const char *path) {
    if (!g_capture || !path) return 0;
    uint8_t *copy = NULL;
    int w = 0, h = 0, stride = 0;
    pthread_mutex_lock(&g_capture->_lock);
    if (g_capture->_latestBuf && g_capture->_latestW > 0 && g_capture->_latestH > 0) {
        w = g_capture->_latestW;
        h = g_capture->_latestH;
        stride = g_capture->_latestStride;
        size_t sz = (size_t)stride * (size_t)h;
        copy = (uint8_t *)malloc(sz);
        if (copy) memcpy(copy, g_capture->_latestBuf, sz);
    }
    pthread_mutex_unlock(&g_capture->_lock);
    if (!copy) return 0;

    CGColorSpaceRef cs = CGColorSpaceCreateDeviceRGB();
    CGDataProviderRef prov = CGDataProviderCreateWithData(NULL, copy, (size_t)stride * (size_t)h, NULL);
    CGBitmapInfo info = kCGBitmapByteOrder32Little | kCGImageAlphaPremultipliedFirst;
    CGImageRef cgImg = CGImageCreate((size_t)w, (size_t)h, 8, 32, (size_t)stride, cs, info, prov, NULL, false, kCGRenderingIntentDefault);
    int ok = 0;
    if (cgImg) {
        NSURL *url = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
        CGImageDestinationRef dest = CGImageDestinationCreateWithURL((__bridge CFURLRef)url, (__bridge CFStringRef)UTTypePNG.identifier, 1, NULL);
        if (dest) {
            CGImageDestinationAddImage(dest, cgImg, NULL);
            ok = CGImageDestinationFinalize(dest) ? 1 : 0;
            CFRelease(dest);
        }
        CGImageRelease(cgImg);
    }
    CGDataProviderRelease(prov);
    CGColorSpaceRelease(cs);
    free(copy);
    return ok;
}
