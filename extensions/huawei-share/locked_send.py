"""Open Windows sources for the lifetime of one DFile send, without staging file data."""

import ctypes
from ctypes import wintypes
from contextlib import ExitStack
import msvcrt
import os
from pathlib import Path
import stat


_kernel = ctypes.WinDLL('kernel32', use_last_error=True)
_open = _kernel.CreateFileW
_open.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                  wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
_open.restype = wintypes.HANDLE
_close = _kernel.CloseHandle
_close.argtypes = [wintypes.HANDLE]
_close.restype = wintypes.BOOL
_invalid = ctypes.c_void_p(-1).value


def open_read_only(path):
    # FILE_SHARE_READ keeps the same file stable against writes, deletion and replacement.
    full = os.path.abspath(path)
    if not full.startswith('\\\\?\\'):
        full = ('\\\\?\\UNC\\' + full[2:]) if full.startswith('\\\\') else ('\\\\?\\' + full)
    handle = _open(full, 0x80000000, 1, None, 3, 0x08000000, None)
    if handle == _invalid:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        fd = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
    except BaseException:
        _close(handle)
        raise
    try:
        return os.fdopen(fd, 'rb', buffering=1024 * 1024)
    except BaseException:
        os.close(fd)
        raise


class LockedFile:
    def __init__(self, path, handle, identity):
        self.path = path
        self.name = path.name.encode('utf-8')
        self.handle = handle
        self.identity = identity
        info = os.fstat(handle.fileno())
        self.initial = identity(info)
        self.size = info.st_size

    def chunks(self):
        self.handle.seek(0)
        total = 0
        while chunk := self.handle.read(1422):
            total += len(chunk)
            if total > self.size:
                raise ValueError('source grew while sending')
            yield chunk
        if total != self.size or self.identity(os.fstat(self.handle.fileno())) != self.initial:
            raise ValueError('source changed while sending')


def open_batch(batch_files, paths, stack):
    entries = []
    for path in map(Path, paths):
        info = path.lstat()
        if not stat.S_ISREG(info.st_mode) or not 0 <= info.st_size <= batch_files.MAX_SEND_FILE:
            raise ValueError('source must be a regular file within the DFile sequence range')
        handle = stack.enter_context(open_read_only(path))
        entry = LockedFile(path, handle, batch_files.identity)
        if entry.initial != batch_files.identity(info):
            raise ValueError('source changed before opening')
        entries.append(entry)
    return batch_files.Batch(entries)
