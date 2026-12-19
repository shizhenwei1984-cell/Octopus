"""Return only the current session's on-console/locked state. Never activate or unlock."""
import ctypes as c
import sys


def state():
    cg = c.CDLL('/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics')
    cf = c.CDLL('/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation')

    def fn(lib, name, result, *args):
        method = getattr(lib, name)
        method.argtypes, method.restype = list(args), result
        return method

    ptr = c.c_void_p
    session = fn(cg, 'CGSessionCopyCurrentDictionary', ptr)()
    if not session:
        return 'unknown'
    release = fn(cf, 'CFRelease', None, ptr)

    def flag(key):
        name = fn(cf, 'CFStringCreateWithCString', ptr, ptr, c.c_char_p, c.c_uint32)(None, key, 0x08000100)
        try:
            value = fn(cf, 'CFDictionaryGetValue', ptr, ptr, ptr)(session, name)
            if not value:
                return None
            if value == ptr.in_dll(cf, 'kCFBooleanTrue').value:
                return True
            if value == ptr.in_dll(cf, 'kCFBooleanFalse').value:
                return False
            raise ValueError('unknown session state')
        finally:
            release(name)

    try:
        if flag(b'CGSSessionScreenIsLocked'):
            return 'locked'
        if flag(b'kCGSSessionOnConsoleKey') and flag(b'kCGSessionLoginDoneKey'):
            return 'unlocked'
        return 'unknown'
    finally:
        release(session)


if __name__ == '__main__':
    result = state()
    print(result)
    sys.exit(0 if result == 'unlocked' else 75)
