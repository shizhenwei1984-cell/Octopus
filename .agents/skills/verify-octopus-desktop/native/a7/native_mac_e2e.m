#import <Cocoa/Cocoa.h>
#import <CoreMedia/CoreMedia.h>
#import <CoreVideo/CoreVideo.h>
#import <Metal/Metal.h>
#import <QuartzCore/QuartzCore.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>
#import <pthread.h>
#import <stdint.h>
#import <stdlib.h>
#import <string.h>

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
    int ok;
    int found;
    int metalLayerCount;
    int isVisible;
    uint64_t maxDrawableCount;
    double drawableW;
    double drawableH;
    double backingScale;
    double layerContentsScale;
    uint64_t pixelFormat;
    int framebufferOnly;
    uint64_t deviceRegistryId;
    uint64_t deviceCurrentAllocatedSize;
    uint64_t deviceRecommendedMaxWorkingSetSize;
    int deviceHasUnifiedMemory;
} E2EMetalLayerInfo;

typedef struct {
    int triggered;
    double triggerPtsSec;
    double triggerCbSec;
    int changedPixels;
    double meanAbsDiff;
    int64_t frameSeq;
    int framesChecked;
} E2EWatchResult;

static pthread_mutex_t g_devLock = PTHREAD_MUTEX_INITIALIZER;
/* Only caches the GPU MTLDevice pointer obtained from our own validated window's CAMetalLayer.
 * Never retains any CAMetalDrawable, MTLTexture, or IOSurface.
 */
static id<MTLDevice> g_windowMetalDevice = nil;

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
    if (![[NSApp windows] containsObject:win]) {
        return nil;
    }
    return win;
}

static void fillGeometry(NSWindow *win, E2EWindowGeometry *outGeo) {
    if (!outGeo) return;
    NSRect frame = [win frame];
    NSView *cv = [win contentView];
    NSRect cvInWin = cv
        ? [cv convertRect:[cv bounds] toView:nil]
        : NSMakeRect(0, 0, frame.size.width, frame.size.height);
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

static void findMetalLayersRecursive(CALayer *layer, int *count, CAMetalLayer * __strong *firstFound) {
    if (!layer) return;
    if ([layer isKindOfClass:[CAMetalLayer class]]) {
        (*count)++;
        if (*firstFound == nil) {
            *firstFound = (CAMetalLayer *)layer;
        }
    }
    NSArray<CALayer *> *subs = [layer sublayers];
    if (!subs) return;
    for (CALayer *child in subs) {
        findMetalLayersRecursive(child, count, firstFound);
    }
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

/* Called ONCE at own test window startup before measurement begins; never called to force refocus during runs. */
int e2e_activate_window(void *handle, E2EWindowGeometry *outGeo) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;

    [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
    [win makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];

    fillGeometry(win, outGeo);
    return 1;
}

int e2e_get_window_geometry(void *handle, E2EWindowGeometry *outGeo) {
    NSWindow *win = resolveOwnWindow(handle);
    if (!win || !outGeo) return 0;
    fillGeometry(win, outGeo);
    return 1;
}

/* Strictly read-only inspection of the test window's own CAMetalLayer(s).
 * Validates NSWindow ownership, never mutates any property, never calls nextDrawable,
 * and never retains any texture or drawable.
 */
int e2e_inspect_metal_layer(void *handle, E2EMetalLayerInfo *outInfo, char *devNameBuf, int devNameBufLen) {
    if (!handle || !outInfo) return 0;
    memset(outInfo, 0, sizeof(E2EMetalLayerInfo));
    if (devNameBuf && devNameBufLen > 0) devNameBuf[0] = '\0';

    NSWindow *win = resolveOwnWindow(handle);
    if (!win) return 0;

    outInfo->ok = 1;
    outInfo->isVisible = [win isVisible] ? 1 : 0;
    outInfo->backingScale = [win backingScaleFactor];

    NSView *cv = [win contentView];
    CALayer *root = cv ? [cv layer] : nil;
    if (!root) return 1;

    int count = 0;
    CAMetalLayer *found = nil;
    findMetalLayersRecursive(root, &count, &found);
    outInfo->metalLayerCount = count;

    if (found) {
        outInfo->found = 1;
        outInfo->maxDrawableCount = (uint64_t)found.maximumDrawableCount;
        outInfo->drawableW = found.drawableSize.width;
        outInfo->drawableH = found.drawableSize.height;
        outInfo->layerContentsScale = found.contentsScale;
        outInfo->pixelFormat = (uint64_t)found.pixelFormat;
        outInfo->framebufferOnly = found.framebufferOnly ? 1 : 0;

        id<MTLDevice> dev = found.device;
        if (dev) {
            outInfo->deviceRegistryId = dev.registryID;
            outInfo->deviceCurrentAllocatedSize = (uint64_t)dev.currentAllocatedSize;
            outInfo->deviceRecommendedMaxWorkingSetSize = (uint64_t)dev.recommendedMaxWorkingSetSize;
            outInfo->deviceHasUnifiedMemory = dev.hasUnifiedMemory ? 1 : 0;
            if (devNameBuf && devNameBufLen > 0) {
                const char *utf8 = [[dev name] UTF8String];
                strncpy(devNameBuf, utf8 ? utf8 : "unknown", (size_t)(devNameBufLen - 1));
                devNameBuf[devNameBufLen - 1] = '\0';
            }
            pthread_mutex_lock(&g_devLock);
            g_windowMetalDevice = dev;
            pthread_mutex_unlock(&g_devLock);
        }
    }
    return 1;
}

/* Thread-safe passive readback of MTLDevice.currentAllocatedSize for the validated window device. */
int e2e_metal_device_current_allocated_size(uint64_t *outBytes) {
    if (!outBytes) return 0;
    *outBytes = 0;
    pthread_mutex_lock(&g_devLock);
    id<MTLDevice> dev = g_windowMetalDevice;
    pthread_mutex_unlock(&g_devLock);
    if (!dev) return 0;
    *outBytes = (uint64_t)dev.currentAllocatedSize;
    return 1;
}

void e2e_reset_metal_device_cache(void) {
    pthread_mutex_lock(&g_devLock);
    g_windowMetalDevice = nil;
    pthread_mutex_unlock(&g_devLock);
}

/* ---------- Optional Own-Window ScreenCaptureKit PTS Watch (NEVER used during memory runs) ---------- */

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

    /* Optional SCK switch frame luma recorder for own-window tail signature validation (SCK mode only). */
    int _recActive;
    int _recX, _recY, _recW, _recH;
    double _recMinPts;
    int _recMaxFrames;
    int _recCount;
    int _recOverflow;
    uint8_t *_recPreLuma;
    size_t _recPreCap;
    uint8_t *_recRingLuma;
    size_t _recRingCap;
    double *_recPts;
    double *_recCb;
    int64_t *_recSeq;
}
@end

static void copyRoiLuma(const uint8_t *src, int srcStride, int srcW, int srcH,
                        int rx, int ry, int rw, int rh, uint8_t *dst) {
    for (int y = 0; y < rh; y++) {
        const uint8_t *srow = src + (size_t)(ry + y) * (size_t)srcStride + (size_t)rx * 4;
        uint8_t *drow = dst + (size_t)y * (size_t)rw;
        for (int x = 0; x < rw; x++) {
            size_t o = (size_t)x * 4;
            drow[x] = (uint8_t)(((int)srow[o + 0] * 29 + (int)srow[o + 1] * 150 + (int)srow[o + 2] * 77) >> 8);
        }
    }
}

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
        _queue = dispatch_queue_create("octopus.e2e.sck.gpuimmediate", DISPATCH_QUEUE_SERIAL);
    }
    return self;
}

- (void)dealloc {
    free(_latestBuf);
    free(_watchBaseline);
    free(_recPreLuma);
    free(_recRingLuma);
    free(_recPts);
    free(_recCb);
    free(_recSeq);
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

            if (_recActive && _recRingLuma && _recW > 0 && _recH > 0 && ptsSec >= _recMinPts) {
                if (_recCount < _recMaxFrames && _recX + _recW <= w && _recY + _recH <= h) {
                    size_t frameBytes = (size_t)_recW * (size_t)_recH;
                    copyRoiLuma(baseAddr, stride, w, h, _recX, _recY, _recW, _recH,
                                _recRingLuma + (size_t)_recCount * frameBytes);
                    _recPts[_recCount] = ptsSec;
                    _recCb[_recCount] = cbSec;
                    _recSeq[_recCount] = _frameSeq;
                    _recCount++;
                } else {
                    _recOverflow++;
                }
            }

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
    g_capture->_recActive = 0;
    free(g_capture->_recPreLuma); g_capture->_recPreLuma = NULL; g_capture->_recPreCap = 0;
    free(g_capture->_recRingLuma); g_capture->_recRingLuma = NULL; g_capture->_recRingCap = 0;
    free(g_capture->_recPts); g_capture->_recPts = NULL;
    free(g_capture->_recCb); g_capture->_recCb = NULL;
    free(g_capture->_recSeq); g_capture->_recSeq = NULL;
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

typedef struct {
    int ok;
    int width;
    int height;
    int nonBgPixels;
    double meanLuma;
    double lumaStdDev;
    int64_t frameSeq;
    double ptsSec;
} E2ESckRoiStats;

int e2e_sck_inspect_roi(int rx, int ry, int rw, int rh, int bgThresh, E2ESckRoiStats *outStats) {
    if (!g_capture || !outStats) return 0;
    memset(outStats, 0, sizeof(E2ESckRoiStats));
    pthread_mutex_lock(&g_capture->_lock);
    if (!g_capture->_latestBuf || g_capture->_latestW <= 0 || g_capture->_latestH <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    int srcW = g_capture->_latestW;
    int srcH = g_capture->_latestH;
    int stride = g_capture->_latestStride;
    const uint8_t *src = g_capture->_latestBuf;
    if (rx < 0) { rw += rx; rx = 0; }
    if (ry < 0) { rh += ry; ry = 0; }
    if (rx + rw > srcW) rw = srcW - rx;
    if (ry + rh > srcH) rh = srcH - ry;
    if (rw <= 0 || rh <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    const uint8_t *corner = src + (size_t)ry * (size_t)stride + (size_t)rx * 4;
    int bgB = (int)corner[0], bgG = (int)corner[1], bgR = (int)corner[2];
    int nonBg = 0;
    double sumL = 0.0, sumL2 = 0.0;
    int64_t total = (int64_t)rw * (int64_t)rh;
    for (int y = 0; y < rh; y++) {
        const uint8_t *row = src + (size_t)(ry + y) * (size_t)stride + (size_t)rx * 4;
        for (int x = 0; x < rw; x++) {
            size_t o = (size_t)x * 4;
            int b = (int)row[o + 0], g = (int)row[o + 1], r = (int)row[o + 2];
            if (abs(b - bgB) > bgThresh || abs(g - bgG) > bgThresh || abs(r - bgR) > bgThresh) {
                nonBg++;
            }
            double l = 0.114 * b + 0.587 * g + 0.299 * r;
            sumL += l;
            sumL2 += l * l;
        }
    }
    double mean = sumL / (double)total;
    double var = (sumL2 / (double)total) - mean * mean;
    if (var < 0.0) var = 0.0;
    outStats->ok = 1;
    outStats->width = rw;
    outStats->height = rh;
    outStats->nonBgPixels = nonBg;
    outStats->meanLuma = mean;
    outStats->lumaStdDev = sqrt(var);
    outStats->frameSeq = g_capture->_frameSeq;
    outStats->ptsSec = g_capture->_latestPts;
    pthread_mutex_unlock(&g_capture->_lock);
    return 1;
}

typedef struct {
    int ok;
    int recordedFrames;
    int bufferOverflow;
    int tailRectX;
    int tailRectY;
    int tailRectW;
    int tailRectH;
    int settledTailNonBgPixels;
    int settledTailDiffFromPrePixels;
    int firstTailChangedFound;
    double firstTailChangedPtsSec;
    int firstTailChangedPixels;
    int firstTargetMatchFound;
    double firstTargetMatchPtsSec;
    double firstTargetMatchCbSec;
    int64_t firstTargetMatchFrameSeq;
    int firstTargetMatchDiffVsSettledPx;
    int firstTargetMatchDiffVsPrePx;
    int intermediateFramesBeforeTarget;
    double settledPtsSec;
    int64_t settledFrameSeq;
} E2ESckTargetMatchResult;

int e2e_sck_begin_switch_record(int rx, int ry, int rw, int rh, double minPtsSec) {
    if (!g_capture) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    if (!g_capture->_latestBuf || g_capture->_latestW <= 0 || g_capture->_latestH <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    int srcW = g_capture->_latestW;
    int srcH = g_capture->_latestH;
    if (rx < 0) { rw += rx; rx = 0; }
    if (ry < 0) { rh += ry; ry = 0; }
    if (rx + rw > srcW) rw = srcW - rx;
    if (ry + rh > srcH) rh = srcH - ry;
    if (rw <= 0 || rh <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }

    int maxFrames = 128;
    size_t frameBytes = (size_t)rw * (size_t)rh;
    size_t ringBytes = frameBytes * (size_t)maxFrames;
    if (frameBytes > g_capture->_recPreCap) {
        uint8_t *nb = (uint8_t *)realloc(g_capture->_recPreLuma, frameBytes);
        if (!nb) { pthread_mutex_unlock(&g_capture->_lock); return 0; }
        g_capture->_recPreLuma = nb;
        g_capture->_recPreCap = frameBytes;
    }
    if (ringBytes > g_capture->_recRingCap) {
        uint8_t *nb = (uint8_t *)realloc(g_capture->_recRingLuma, ringBytes);
        if (!nb) { pthread_mutex_unlock(&g_capture->_lock); return 0; }
        g_capture->_recRingLuma = nb;
        g_capture->_recRingCap = ringBytes;
    }
    if (!g_capture->_recPts) {
        g_capture->_recPts = (double *)calloc((size_t)maxFrames, sizeof(double));
        g_capture->_recCb = (double *)calloc((size_t)maxFrames, sizeof(double));
        g_capture->_recSeq = (int64_t *)calloc((size_t)maxFrames, sizeof(int64_t));
    }

    copyRoiLuma(g_capture->_latestBuf, g_capture->_latestStride, srcW, srcH,
                rx, ry, rw, rh, g_capture->_recPreLuma);
    g_capture->_recX = rx;
    g_capture->_recY = ry;
    g_capture->_recW = rw;
    g_capture->_recH = rh;
    g_capture->_recMinPts = minPtsSec;
    g_capture->_recMaxFrames = maxFrames;
    g_capture->_recCount = 0;
    g_capture->_recOverflow = 0;
    g_capture->_recActive = 1;
    pthread_mutex_unlock(&g_capture->_lock);
    return 1;
}

void e2e_sck_set_record_min_pts(double minPtsSec) {
    if (!g_capture) return;
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_recMinPts = minPtsSec;
    pthread_mutex_unlock(&g_capture->_lock);
}

int e2e_sck_finish_switch_match(int tailX, int tailY, int tailW, int tailH,
                                int lumaThresh, double maxMismatchRatio, int minChangeFromPrePixels,
                                E2ESckTargetMatchResult *outResult) {
    if (!g_capture || !outResult) return 0;
    memset(outResult, 0, sizeof(E2ESckTargetMatchResult));
    pthread_mutex_lock(&g_capture->_lock);
    g_capture->_recActive = 0;
    if (!g_capture->_latestBuf || !g_capture->_recPreLuma || !g_capture->_recRingLuma ||
        g_capture->_recW <= 0 || g_capture->_recH <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }

    int rx = g_capture->_recX;
    int ry = g_capture->_recY;
    int rw = g_capture->_recW;
    int rh = g_capture->_recH;
    int srcW = g_capture->_latestW;
    int srcH = g_capture->_latestH;
    int stride = g_capture->_latestStride;

    /* Clamp requested tail rect into recorded ROI coordinates. */
    int tx0 = tailX < rx ? rx : tailX;
    int ty0 = tailY < ry ? ry : tailY;
    int tx1 = (tailX + tailW) > (rx + rw) ? (rx + rw) : (tailX + tailW);
    int ty1 = (tailY + tailH) > (ry + rh) ? (ry + rh) : (tailY + tailH);
    int tw = tx1 - tx0;
    int th = ty1 - ty0;
    if (tw <= 16 || th <= 16) {
        /* Fallback to lower-middle band of ROI if caller rect was degenerate. */
        tx0 = rx + 20;
        ty0 = ry + rh / 2;
        tw = rw - 40;
        th = rh / 3;
    }
    int relX = tx0 - rx;
    int relY = ty0 - ry;

    size_t frameBytes = (size_t)rw * (size_t)rh;
    uint8_t *settledLuma = (uint8_t *)malloc(frameBytes);
    if (!settledLuma) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    copyRoiLuma(g_capture->_latestBuf, stride, srcW, srcH, rx, ry, rw, rh, settledLuma);

    uint8_t bgLuma = settledLuma[(size_t)relY * (size_t)rw + (size_t)relX];
    int settledNonBg = 0;
    int settledDiffPre = 0;
    for (int y = 0; y < th; y++) {
        size_t rowOff = (size_t)(relY + y) * (size_t)rw + (size_t)relX;
        const uint8_t *srow = settledLuma + rowOff;
        const uint8_t *prow = g_capture->_recPreLuma + rowOff;
        for (int x = 0; x < tw; x++) {
            if (abs((int)srow[x] - (int)bgLuma) > lumaThresh) settledNonBg++;
            if (abs((int)srow[x] - (int)prow[x]) > lumaThresh) settledDiffPre++;
        }
    }

    int maxMismatchPx = (int)((double)tw * (double)th * maxMismatchRatio);
    if (maxMismatchPx < 128) maxMismatchPx = 128;

    outResult->ok = 1;
    outResult->recordedFrames = g_capture->_recCount;
    outResult->bufferOverflow = g_capture->_recOverflow;
    outResult->tailRectX = tx0;
    outResult->tailRectY = ty0;
    outResult->tailRectW = tw;
    outResult->tailRectH = th;
    outResult->settledTailNonBgPixels = settledNonBg;
    outResult->settledTailDiffFromPrePixels = settledDiffPre;
    outResult->settledPtsSec = g_capture->_latestPts;
    outResult->settledFrameSeq = g_capture->_frameSeq;

    int intermediateCount = 0;
    for (int k = 0; k < g_capture->_recCount; k++) {
        const uint8_t *frame = g_capture->_recRingLuma + (size_t)k * frameBytes;
        int diffVsPre = 0;
        int diffVsSettled = 0;
        for (int y = 0; y < th; y++) {
            size_t rowOff = (size_t)(relY + y) * (size_t)rw + (size_t)relX;
            const uint8_t *frow = frame + rowOff;
            const uint8_t *prow = g_capture->_recPreLuma + rowOff;
            const uint8_t *srow = settledLuma + rowOff;
            for (int x = 0; x < tw; x++) {
                if (abs((int)frow[x] - (int)prow[x]) > lumaThresh) diffVsPre++;
                if (abs((int)frow[x] - (int)srow[x]) > lumaThresh) diffVsSettled++;
            }
        }
        if (!outResult->firstTailChangedFound && diffVsPre >= minChangeFromPrePixels) {
            outResult->firstTailChangedFound = 1;
            outResult->firstTailChangedPtsSec = g_capture->_recPts[k];
            outResult->firstTailChangedPixels = diffVsPre;
        }
        if (!outResult->firstTargetMatchFound) {
            if (diffVsSettled <= maxMismatchPx && (settledDiffPre < minChangeFromPrePixels || diffVsPre >= minChangeFromPrePixels)) {
                outResult->firstTargetMatchFound = 1;
                outResult->firstTargetMatchPtsSec = g_capture->_recPts[k];
                outResult->firstTargetMatchCbSec = g_capture->_recCb[k];
                outResult->firstTargetMatchFrameSeq = g_capture->_recSeq[k];
                outResult->firstTargetMatchDiffVsSettledPx = diffVsSettled;
                outResult->firstTargetMatchDiffVsPrePx = diffVsPre;
                outResult->intermediateFramesBeforeTarget = intermediateCount;
            } else if (diffVsPre >= minChangeFromPrePixels) {
                intermediateCount++;
            }
        }
    }

    free(settledLuma);
    pthread_mutex_unlock(&g_capture->_lock);
    return 1;
}

/* Save our own test window's latest SCK framebuffer as binary PPM (P6, RGB) in SCK mode only (never memory runs). */
int e2e_sck_save_latest_ppm(const char *path, int *outW, int *outH) {
    if (!g_capture || !path || !path[0]) return 0;
    pthread_mutex_lock(&g_capture->_lock);
    if (!g_capture->_latestBuf || g_capture->_latestW <= 0 || g_capture->_latestH <= 0) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    int w = g_capture->_latestW;
    int h = g_capture->_latestH;
    int stride = g_capture->_latestStride;
    size_t rgbBytes = (size_t)w * (size_t)h * 3;
    uint8_t *rgb = (uint8_t *)malloc(rgbBytes);
    if (!rgb) {
        pthread_mutex_unlock(&g_capture->_lock);
        return 0;
    }
    for (int y = 0; y < h; y++) {
        const uint8_t *srow = g_capture->_latestBuf + (size_t)y * (size_t)stride;
        uint8_t *drow = rgb + (size_t)y * (size_t)w * 3;
        for (int x = 0; x < w; x++) {
            drow[(size_t)x * 3 + 0] = srow[(size_t)x * 4 + 2];
            drow[(size_t)x * 3 + 1] = srow[(size_t)x * 4 + 1];
            drow[(size_t)x * 3 + 2] = srow[(size_t)x * 4 + 0];
        }
    }
    pthread_mutex_unlock(&g_capture->_lock);

    FILE *fp = fopen(path, "wb");
    if (!fp) {
        free(rgb);
        return 0;
    }
    fprintf(fp, "P6\n%d %d\n255\n", w, h);
    size_t written = fwrite(rgb, 1, rgbBytes, fp);
    fclose(fp);
    free(rgb);
    if (written != rgbBytes) return 0;
    if (outW) *outW = w;
    if (outH) *outH = h;
    return 1;
}
