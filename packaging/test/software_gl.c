// For build machines only. VLC asks for OpenGL on a graphics card, which a virtual Mac doesn't have, and
// then shows nothing. This takes that demand out of the request, so Apple's software renderer answers
// and the rest of the player can be looked at. Loaded with DYLD_INSERT_LIBRARIES; never shipped.
#define GL_SILENCE_DEPRECATION
#include <OpenGL/OpenGL.h>
#include <stdio.h>

static int takes_value(int a) {
    switch (a) {
        case kCGLPFAColorSize: case kCGLPFAAlphaSize: case kCGLPFADepthSize: case kCGLPFAStencilSize:
        case kCGLPFASampleBuffers: case kCGLPFASamples: case kCGLPFARendererID: case kCGLPFADisplayMask:
        case kCGLPFAOpenGLProfile: case kCGLPFAVirtualScreenCount: return 1;
        default: return 0;
    }
}

static CGLError choose(const CGLPixelFormatAttribute *in, CGLPixelFormatObj *pix, GLint *count) {
    CGLPixelFormatAttribute out[64];
    int n = 0;
    for (int i = 0; in[i] && n < 60; i++) {
        if (in[i] == kCGLPFAAccelerated || in[i] == kCGLPFANoRecovery) continue;
        int two = takes_value(in[i]);
        out[n++] = in[i];
        if (two) out[n++] = in[++i];
    }
    out[n] = 0;
    CGLError e = CGLChoosePixelFormat(out, pix, count);
    fprintf(stderr, "software_gl: %s, %d format(s)\n", CGLErrorString(e), count ? *count : -1);
    return e;
}

__attribute__((used, section("__DATA,__interpose")))
static const struct { const void *with, *what; } swap[] = {{(const void *)choose, (const void *)CGLChoosePixelFormat}};
