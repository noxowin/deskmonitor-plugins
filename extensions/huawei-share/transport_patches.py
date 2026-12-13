"""Adapt the pinned Huawei sender for Windows streaming and diagnostics."""

from pathlib import Path
from textwrap import indent


def replace_once(source, before, after):
    if source.count(before) != 1:
        raise ValueError("The pinned transport source changed: " + before.strip())
    return source.replace(before, after)


def patch_sender(source):
    source = replace_once(source,
        '        args.output.write_text(json.dumps(result, indent=2) + "\\n")',
        '''        # The parent samples this file while DATA is flowing. Publish complete
        # snapshots and retry Windows sharing violations during the reader's open.
        pending = args.output.with_suffix('.tmp')
        pending.write_text(json.dumps(result, indent=2) + "\\n", encoding='utf-8')
        for attempt in range(16):
            try:
                pending.replace(args.output)
                break
            except PermissionError as error:
                if getattr(error, 'winerror', None) not in (5, 32, 33) or attempt == 15:
                    raise
                time.sleep(.02)''')
    source = replace_once(source,
        '        batch = batch_files.Batch.from_paths(args.send_file)',
        '''        if os.name == 'nt':
            import atexit
            from contextlib import ExitStack
            from locked_send import open_batch
            handles = ExitStack()
            atexit.register(handles.close)
            try:
                batch = open_batch(batch_files, args.send_file, handles)
            except (OSError, ValueError):
                handles.close()
                args.output.write_text('{"status":"files_unavailable"}', encoding='utf-8')
                return
        else:
            batch = batch_files.Batch.from_paths(args.send_file)''')
    source = replace_once(source,
        'def dfile_data_chunk(key, content, sequence, flags, encrypt_headers=True, file_id=1):',
        'def dfile_data_chunk(key, content, sequence, flags, encrypt_headers=True, file_id=1, cipher=None, nonce=None):')
    source = replace_once(source,
        '        raise ValueError("invalid bounded DFile data chunk")\n    nonce = secrets.token_bytes(12)',
        '        raise ValueError("invalid bounded DFile data chunk")\n    nonce = secrets.token_bytes(12) if nonce is None else nonce')
    source = replace_once(source,
        "'bytes': e.size, 'sha256': e.sha256}",
        "'bytes': e.size, 'sha256': getattr(e, 'sha256', None)}")
    return replace_once(source,
        '    payload = struct.pack("!HI", file_id, sequence) + AESGCM(key[:16]).encrypt(nonce, plain, b"A" * 64) + nonce',
        '    cipher = cipher if cipher is not None else AESGCM(key[:16])\n'
        '    payload = struct.pack("!HI", file_id, sequence) + cipher.encrypt(nonce, plain, b"A" * 64) + nonce')


def patch_runtime(source):
    start = source.index("                snapshots = Path(folder) / 'files'\n")
    end = source.index("                command = (", start)
    staged = source[start:end].split("                self.engine.update(session, 'preparing'", 1)[0]
    source = source[:start] + '''                if os.name == 'nt':
                    snapshot_paths = [Path(p) for p in paths]
                    batch_count = len(snapshot_paths)
                    batch_size = await asyncio.to_thread(lambda: sum(p.stat().st_size for p in snapshot_paths))
                else:
''' + indent(staged, '    ') + '''                    batch_count, batch_size = batch.count, batch.size
                self.engine.update(session, 'preparing', count=batch_count, total=batch_size)
''' + source[end:]
    source = replace_once(source,
        "                self.engine.update(session, 'waiting', count=batch.count, total=batch.size)",
        "                offer_reported = completion_reported = False")
    source = replace_once(source,
        "                        except ValueError: pass\n                        if state.get('receiver_accepted'):",
        '''                        except (OSError, ValueError): pass
                        if state.get('offer_sent') and not offer_reported:
                            offer_reported = True
                            self.engine.update(session, 'waiting', count=batch_count,
                                               total=state.get('total_bytes', batch_size))
                        if state.get('receiver_accepted'):''')
    source = replace_once(source,
        "                        if state.get('receiver_accepted'):\n"
        "                            self.engine.progress(session, state.get('data_bytes_queued', 0), batch.size)",
        '''                        total = state.get('total_bytes', batch_size)
                        if state.get('all_file_data_queued'):
                            if not completion_reported:
                                completion_reported = True
                                self.engine.update(session, 'confirming', total=total)
                        elif state.get('receiver_accepted'):
                            self.engine.progress(session, state.get('data_bytes_queued', 0), total)''')
    source = replace_once(source,
        "                if state.get('status') == 'receiver_declined_or_cancelled':",
        '''                if state.get('status') == 'files_unavailable':
                    raise TransferError(t('Could not open the selected files. Check file access, ongoing writes and duplicate names.',
                                          '无法打开待发送文件，请检查是否还在写入、是否有读取权限或存在同名文件。'))
                if state.get('status') == 'receiver_declined_or_cancelled':''')
    source = replace_once(source,
        "                self.engine.update(session, 'complete', count=batch.count, total=batch.size, completed=batch.size)",
        "                performance = state.get('send_performance')\n"
        "                if performance:\n"
        "                    self.emit('diagnostic', detail='huawei_send_performance', **performance)\n"
        "                completed_size = state.get('total_bytes', batch_size)\n"
        "                self.engine.update(session, 'complete', count=batch_count, total=completed_size, completed=completed_size)")
    source = replace_once(source,
        """                    if connection_lost(state.get('error_type', ''), state.get('error_reason', '')):
                        raise BrokenPipeError(32, 'Huawei transfer connection closed')
                    raise ValueError('Huawei transfer did not complete')""",
        '''                    reason = state.get('error_reason', '')
                    if reason == 'batch completion deadline':
                        raise TransferError(t('The receiver did not confirm completion in time.',
                                              '数据已发出，等待对方确认接收超时。'))
                    if reason == 'peer reset batch transfer':
                        raise TransferError(t('The receiver stopped the transfer.', '对方中止了传输。'))
                    if reason == 'batch send deadline':
                        raise TransferError(t('The receiver stopped responding during file transfer.',
                                              '文件传输期间对方长时间未响应。'))
                    if connection_lost(state.get('error_type', ''), reason):
                        if state.get('all_file_data_queued'):
                            raise TransferError(t('The connection closed before the receiver confirmed completion.',
                                                  '数据已发出，连接在对方确认接收前断开。'))
                        raise BrokenPipeError(32, 'Huawei transfer connection closed')
                    raise ValueError('Huawei transfer did not complete')''')
    return replace_once(source,
        "                if output.exists(): state = json.loads(output.read_text())\n                if state.get('status') == 'files_unavailable':",
        "                if output.exists(): state = json.loads(output.read_text())\n"
        "                elif child.returncode:\n"
        "                    self.emit('diagnostic', detail='huawei_send_worker_exited', exit_code=child.returncode)\n"
        "                    raise TransferError(t('The sender stopped before sending the invitation.', '发送组件在发出邀请前退出。'))\n"
        "                if state.get('status') == 'files_unavailable':")


def patch_file_batch(source):
    source = replace_once(source,
        "    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns",
        '''    # On Windows the path and handle APIs can report different ctime values
    # for an unchanged file. Both read the same creation time explicitly.
    stamp = info.st_birthtime_ns if os.name == 'nt' else info.st_ctime_ns
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, stamp''')
    source = replace_once(source,
        "                if identity(os.fstat(fd)) != identity(info):",
        "                opened_info = os.fstat(fd)\n                if identity(opened_info) != identity(info):")
    source = replace_once(source,
        "                if copied != info.st_size or identity(os.fstat(fd)) != identity(info):",
        '''                final_info = os.fstat(fd)
                if (copied != info.st_size or identity(final_info) != identity(opened_info)
                        or final_info.st_ctime_ns != opened_info.st_ctime_ns):''')
    source = replace_once(source,
        "    sent, done = set(), set()",
        "    from contextlib import closing\n    from send_pipeline import data_batches\n"
        "    sent, done = set(), set()\n    queued_bytes = 0\n    performance = None\n    completion_started = None")
    source = replace_once(source,
        "def send(t, process, key, batch, result, save):",
        """SEND_COMPLETION_TIMEOUT = 180
DONE_ACK_TIMEOUT = 5


def send(t, process, key, batch, result, save):""")
    start = source.index('    def next_control():\n')
    end = source.index('    def write(packet):\n', start)
    source = source[:start] + source[start:end].replace(
        "raise ValueError('batch send deadline')",
        "raise ValueError('batch completion deadline' if result.get('all_file_data_queued') else 'batch send deadline')",
    ) + source[end:]
    source = replace_once(source,
        "    def write(packet):\n        nonlocal deadline",
        "    def write(packet, watch_peer=True):\n        nonlocal deadline\n"
        "        readable_fds = [read_fd] if watch_peer and read_fd is not None else []")
    source = replace_once(source,
        "select.select([read_fd] if read_fd is not None else [], [fd], [], remaining)",
        "select.select(readable_fds, [fd], [], remaining)")
    source = replace_once(source,
        "    def control(kind, payload):\n        write(t.dfile_encrypt_control(key, t.dfile_packet(kind, 0, 1, payload)))\n",
        "")
    start = source.index('                for sequence, chunk in enumerate(entry.chunks()):')
    end = source.index('                save()\n        elif kind == 6:', start)
    source = source[:start] + '''                if os.name == 'nt' and queued_bytes == 0 and entry.size:
                    from send_performance import SendPerformance
                    performance = SendPerformance(fd)
                with closing(data_batches(t.dfile_data_chunk, key, entry, file_id)) as batches:
                    for packets, offset, prepared_wait in batches:
                        write_started = time.perf_counter_ns()
                        write(packets)
                        if performance is not None:
                            performance.prepare_wait_ns += prepared_wait
                            performance.write_ns += time.perf_counter_ns() - write_started
                        result['data_bytes_queued'] = queued_bytes + offset
                        now = time.monotonic()
                        if now - last_save >= .2:
                            report_started = time.perf_counter_ns()
                            save()
                            if performance is not None:
                                performance.progress_ns += time.perf_counter_ns() - report_started
                            last_save = now
                sent.add(file_id)
                queued_bytes += offset
                result['batch_file_ids_queued'] = sorted(sent)
                result['data_bytes_queued'] = queued_bytes
                if len(sent) == batch.count:
                    if queued_bytes != batch.size:
                        raise ValueError('batch bytes differ from offer')
                    # The last write only queues bytes locally. Allow time for
                    # the receiver to finish processing them and send DONE.
                    completion_started = time.monotonic()
                    deadline = completion_started + SEND_COMPLETION_TIMEOUT
                    result['all_file_data_queued'] = True
''' + source[end:]
    return replace_once(source,
        "                control(7, b'')\n"
        "                result.update(file_data_sent=bool(batch.size), dfile_transfer_done_received=True, dfile_done_ack_sent=True)",
        """                # Every file has an authenticated DONE. A concurrent
                # peer close during our final ACK can't undo that confirmation.
                result.update(file_data_sent=bool(batch.size), dfile_transfer_done_received=True,
                              dfile_done_ack_sent=False)
                confirmed_at = time.monotonic()
                save()
                ack = t.dfile_encrypt_control(key, t.dfile_packet(7, 0, 1, b''))
                try:
                    deadline = confirmed_at + DONE_ACK_TIMEOUT
                    write(ack, watch_peer=False)
                    result['dfile_done_ack_sent'] = True
                except (OSError, ValueError):
                    pass
                if performance is not None:
                    result['send_performance'] = performance.finish(queued_bytes)
                    result['send_performance'].update(
                        confirmation_ms=int((confirmed_at - completion_started) * 1000),
                        done_ack_sent=int(result['dfile_done_ack_sent']))""")


def patch_win_compat(source):
    source = replace_once(source,
        "    'file_preview_sent', 'file_preview_ack_verified', 'batch_header_sent', 'file_data_queued',\n)",
        "    'file_preview_sent', 'file_preview_ack_verified', 'batch_header_sent', 'file_data_queued',\n"
        "    'all_file_data_queued',\n)")
    source = replace_once(source,
        "\n\ndef send_failure_note(state):",
        """
SEND_VALUE_ERRORS = {
    'incomplete frame or response deadline': 'incomplete_frame_or_timeout',
    'batch send deadline': 'data_timeout',
    'batch completion deadline': 'confirmation_timeout',
    'batch send connection closed': 'peer_closed',
    'peer reset batch transfer': 'peer_reset',
    'unexpected batch control frame': 'unexpected_control_frame',
    'premature batch DONE': 'premature_done',
    'invalid DFile framing': 'invalid_framing',
    'DFile control integrity verification failed': 'invalid_control_authentication',
    'DFile authenticated header mismatch': 'invalid_control_authentication',
    'invalid file ID list': 'invalid_file_ids',
    'unknown or duplicate file ID': 'invalid_file_ids',
    'batch bytes differ from offer': 'invalid_data_size',
}
SEND_CAUSES += tuple(SEND_VALUE_ERRORS.values())


def send_failure_note(state):""")
    source = replace_once(source,
        "    if type(queued) is int and queued > 0:",
        "    if last != 'all_file_data_queued' and type(queued) is int and queued > 0:")
    return replace_once(source,
        """    elif error == 'ValueError' and state.get('error_reason') == 'incomplete frame or response deadline':
        error = 'incomplete_frame_or_timeout'""",
        """    elif error == 'ValueError':
        error = SEND_VALUE_ERRORS.get(state.get('error_reason'), error)""")


def patch_sources(bridge):
    for name, patch in (
        ('androp/scripts/huawei-transfer-probe.py', patch_sender),
        ('androp/Sources/huawei_runtime.py', patch_runtime),
        ('androp/scripts/huawei-file-batch.py', patch_file_batch),
        ('win_compat.py', patch_win_compat),
    ):
        path = Path(bridge) / name
        path.write_text(patch(path.read_text(encoding='utf-8')), encoding='utf-8', newline='\n')
    for name in ('locked_send.py', 'send_performance.py', 'send_pipeline.py'):
        source = Path(__file__).with_name(name)
        (Path(bridge) / 'androp/Sources' / name).write_bytes(source.read_bytes())
    path = Path(bridge) / 'huaweishare-bridge.py'
    bridge_source = path.read_text(encoding='utf-8')
    bridge_source = replace_once(bridge_source,
        "            emit('send', id=job, state='sending', done=0, total=int(kw.get('total') or 0))",
        "            emit('send', id=job, state=state, done=0, total=int(kw.get('total') or 0))")
    bridge_source = replace_once(bridge_source, "            emit('send', id=job, state='sent')",
        "            emit('send', id=job, state='sent', total=int(kw.get('total') or 0))")
    bridge_source = replace_once(bridge_source, "        elif state == 'complete':",
        "        elif state == 'confirming':\n"
        "            emit('send', id=job, state=state, done=int(kw['total']), total=int(kw['total']))\n"
        "        elif state == 'complete':")
    bridge_source = replace_once(bridge_source, "emit('stored', id='hr:' + session['id'], folder=str(self.destination),",
        "emit('stored', id='hr:' + session['id'], folder=str(self.destination), total=int(total or 0),")
    path.write_text(bridge_source, encoding='utf-8', newline='\n')
