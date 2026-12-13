"""Configure and measure the connected Windows DFile data socket."""

import ctypes
from ctypes import wintypes
import socket
import time


class TcpInfo(ctypes.Structure):
    # TCP_INFO_v0 prefix, followed by the three TCP_INFO_v1 send-limit counters.
    _fields_ = [
        ('state', ctypes.c_uint32), ('mss', ctypes.c_uint32), ('connection_ms', ctypes.c_uint64),
        ('timestamps_enabled', ctypes.c_uint8),
        ('rtt_us', ctypes.c_uint32), ('min_rtt_us', ctypes.c_uint32),
        ('in_flight', ctypes.c_uint32), ('cwnd', ctypes.c_uint32), ('send_window', ctypes.c_uint32),
        ('recv_window', ctypes.c_uint32), ('recv_buffer', ctypes.c_uint32),
        ('bytes_out', ctypes.c_uint64), ('bytes_in', ctypes.c_uint64),
        ('reordered', ctypes.c_uint32), ('retransmitted', ctypes.c_uint32),
        ('fast_retransmits', ctypes.c_uint32), ('duplicate_acks', ctypes.c_uint32),
        ('timeout_episodes', ctypes.c_uint32), ('syn_retransmits', ctypes.c_uint8),
        ('recv_limit_transitions', ctypes.c_uint32), ('recv_limit_ms', ctypes.c_uint32),
        ('recv_limit_bytes', ctypes.c_uint64),
        ('congestion_limit_transitions', ctypes.c_uint32), ('congestion_limit_ms', ctypes.c_uint32),
        ('congestion_limit_bytes', ctypes.c_uint64),
        ('sender_limit_transitions', ctypes.c_uint32), ('sender_limit_ms', ctypes.c_uint32),
        ('sender_limit_bytes', ctypes.c_uint64),
    ]


_ioctl = ctypes.WinDLL('Ws2_32').WSAIoctl
_ioctl.argtypes = [ctypes.c_size_t, wintypes.DWORD, wintypes.LPVOID, wintypes.DWORD,
                   wintypes.LPVOID, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD),
                   wintypes.LPVOID, wintypes.LPVOID]
_ioctl.restype = ctypes.c_int
_TCP_INFO = 0xD8000027  # SIO_TCP_INFO
_V0_SIZE = TcpInfo.recv_limit_transitions.offset
_BULK_SEND_BUFFER = 2 * 1024 * 1024


def tcp_info(handle):
    if handle is None or handle < 0:
        return None
    for version in (1, 0):
        kind = wintypes.DWORD(version)
        size = wintypes.DWORD()
        info = TcpInfo()
        result = _ioctl(handle, _TCP_INFO, ctypes.byref(kind), ctypes.sizeof(kind),
                        ctypes.byref(info), ctypes.sizeof(info), ctypes.byref(size), None, None)
        if result == 0 and size.value >= _V0_SIZE:
            return info, size.value >= ctypes.sizeof(info)
    return None


class SendPerformance:
    def __init__(self, socket_handle):
        self.socket_handle = socket_handle
        self.buffer_before = self.buffer_after = None
        self.prepare_wait_ns = self.write_ns = self.progress_ns = 0
        data_socket = getattr(socket_handle, 'socket', None)
        if data_socket is not None:
            try:
                self.buffer_before = data_socket.getsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF)
                self.buffer_after = self.buffer_before
                # Only this file-data socket needs room for several bulk writes in flight.
                if self.buffer_before < _BULK_SEND_BUFFER:
                    data_socket.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, _BULK_SEND_BUFFER)
                    self.buffer_after = data_socket.getsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF)
            except OSError:
                pass
        self.tcp_start = tcp_info(socket_handle)
        self.wall_start = time.perf_counter_ns()
        self.cpu_start = time.process_time_ns()

    def finish(self, sent_bytes):
        metrics = dict(bytes=sent_bytes,
                       wall_ms=(time.perf_counter_ns() - self.wall_start) // 1_000_000,
                       cpu_ms=(time.process_time_ns() - self.cpu_start) // 1_000_000,
                       prepare_wait_ms=self.prepare_wait_ns // 1_000_000,
                       socket_write_ms=self.write_ns // 1_000_000,
                       progress_save_ms=self.progress_ns // 1_000_000)
        if self.buffer_after is not None:
            metrics.update(send_buffer_before=self.buffer_before, send_buffer_bytes=self.buffer_after)
        end = tcp_info(self.socket_handle)
        if self.tcp_start is None or end is None:
            return metrics
        before, start_v1 = self.tcp_start
        after, end_v1 = end
        metrics.update(rtt_end_us=after.rtt_us, min_rtt_us=after.min_rtt_us,
                       retrans_bytes=(after.retransmitted - before.retransmitted) & 0xFFFFFFFF)
        if start_v1 and end_v1:
            for name in ('recv_limit_ms', 'congestion_limit_ms', 'sender_limit_ms'):
                metrics[name] = (getattr(after, name) - getattr(before, name)) & 0xFFFFFFFF
        return metrics
