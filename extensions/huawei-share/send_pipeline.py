"""Prepare bounded DFile DATA batches while the previous batch is sent."""

from concurrent.futures import ThreadPoolExecutor
from secrets import token_bytes
from time import perf_counter_ns

from cryptography.hazmat.primitives.ciphers.aead import AESGCM


BATCH_BYTES = 256 * 1024


def encode_batches(encode_frame, key, entry, file_id):
    cipher = AESGCM(key[:16])
    packets = bytearray()
    offset = 0
    for sequence, chunk in enumerate(entry.chunks()):
        offset += len(chunk)
        flag = 3 if offset == entry.size else (0 if sequence == 0 else 1)
        # Independent random nonces, fetched together to reduce OS calls.
        index = (sequence % 256) * 12
        if index == 0:
            nonces = token_bytes(256 * 12)
        packets.extend(encode_frame(key, chunk, sequence, flag, file_id=file_id,
                                    cipher=cipher, nonce=nonces[index:index + 12]))
        if len(packets) >= BATCH_BYTES or flag == 3:
            yield packets, offset
            packets = bytearray()


def data_batches(encode_frame, key, entry, file_id):
    packets = encode_batches(encode_frame, key, entry, file_id)
    if entry.size <= BATCH_BYTES:
        started = perf_counter_ns()
        for data, offset in packets:
            yield data, offset, perf_counter_ns() - started
            started = perf_counter_ns()
        return

    # Only one batch ahead. The calling thread still owns the socket and all ACKs.
    with ThreadPoolExecutor(max_workers=1, thread_name_prefix='dfile-data') as worker:
        pending = worker.submit(next, packets, None)
        while True:
            started = perf_counter_ns()
            ready = pending.result()
            waited = perf_counter_ns() - started
            if ready is None:
                return
            pending = worker.submit(next, packets, None)
            yield ready[0], ready[1], waited
