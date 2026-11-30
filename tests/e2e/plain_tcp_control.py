#!/usr/bin/env python3
"""Transfer one file over ordinary TCP. Run both sides with the same token."""

import argparse
import asyncio
import hashlib
import hmac
import json
from pathlib import Path
import socket
import struct
import time


COUNTER_OFFSETS = {"bytes_acked": 120, "bytes_sent": 200, "bytes_retrans": 208}


def snapshot(writers):
    counters = {}
    for index, writer in writers.items():
        sock = writer.get_extra_info("socket")
        try:
            info = sock.getsockopt(socket.IPPROTO_TCP, socket.TCP_INFO, 216)
        except OSError:
            continue
        # Linux UAPI tcp_info. Older kernels return a shorter record.
        if len(info) == 216:
            counters[index] = {name: struct.unpack_from("=Q", info, offset)[0]
                               for name, offset in COUNTER_OFFSETS.items()}
    return counters


async def expect(reader, value):
    if await reader.readexactly(len(value)) != value:
        raise ValueError("Unexpected control message")


def span(total, paths, index):
    return index * total // paths, (index + 1) * total // paths


async def close_all(writers):
    for writer in writers:
        writer.close()
    await asyncio.gather(*(writer.wait_closed() for writer in writers), return_exceptions=True)


async def send(args):
    payload = memoryview(args.file.read_bytes())
    if len(payload) < args.paths:
        raise ValueError("The file must contain at least one byte per path")
    writers = {}
    handlers = {}
    registered = asyncio.Event()
    armed = asyncio.Event()
    start = asyncio.Event()
    done = asyncio.Event()
    sampled = asyncio.Event()
    arm_count = 0
    confirmed = {}

    async def accept(reader, writer):
        nonlocal arm_count
        try:
            if writer.get_extra_info("peername")[0] != args.peer:
                return
            header = await reader.readexactly(len(args.token) + 2)
            index = int.from_bytes(header[-2:])
            if not hmac.compare_digest(header[:-2], args.token) or index >= args.paths or index in writers:
                return
            writers[index] = writer
            handlers[index] = asyncio.current_task()
            writer.write(b"R" + len(payload).to_bytes(8))
            await writer.drain()
            if len(writers) == args.paths:
                registered.set()
            await expect(reader, b"G")
            arm_count += 1
            if arm_count == args.paths:
                armed.set()
            await start.wait()
            lo, hi = span(len(payload), args.paths, index)
            part = payload[lo:hi]
            writer.write(part)
            await writer.drain()
            await expect(reader, hashlib.sha256(part).digest())
            confirmed[index] = len(part)
            if len(confirmed) == args.paths:
                done.set()
            await sampled.wait()
            writer.write(b"S")
            await writer.drain()
        except (ConnectionError, asyncio.IncompleteReadError, ValueError):
            return
        finally:
            writer.close()

    server = await asyncio.start_server(accept, args.host, args.port, backlog=max(128, args.paths))
    async with server:
        print(json.dumps({"listening": args.port, "bytes": len(payload), "paths": args.paths}), flush=True)
        try:
            try:
                async with asyncio.timeout(args.setup):
                    await registered.wait()
                    await armed.wait()
            except TimeoutError:
                print(json.dumps({"registered_paths": len(writers), "armed_paths": arm_count,
                                  "error": "Registration deadline"}), flush=True)
                return False
            before = snapshot(writers)
            started = time.monotonic()
            start.set()
            try:
                await asyncio.wait_for(done.wait(), args.seconds)
            except TimeoutError:
                pass
            elapsed = time.monotonic() - started
            after = snapshot(writers)
            paired = before.keys() & after.keys()
            result = {"expected_bytes": len(payload), "verified_bytes": sum(confirmed.values()),
                      "verified_paths": len(confirmed), "matched_paths": len(paired), "seconds": elapsed,
                      "sha256": hashlib.sha256(payload).hexdigest()}
            for field in COUNTER_OFFSETS:
                result[field] = sum(after[i][field] - before[i][field] for i in paired) if paired else None
            print(json.dumps(result), flush=True)
            sampled.set()
            complete = len(confirmed) == len(paired) == args.paths
            if complete:
                await asyncio.wait_for(asyncio.gather(*handlers.values()), 2)
            return complete
        finally:
            await close_all(writers.values())


async def receive(args):
    writers = {}
    ready = asyncio.Event()
    start = asyncio.Event()
    sem = asyncio.Semaphore(args.parallel_open)
    reads = {}
    sizes = {}
    finish = {}

    async def transfer(index):
        async with sem:
            reader, writer = await asyncio.open_connection(args.host, args.port)
            writers[index] = writer
            writer.write(args.token + index.to_bytes(2))
            await writer.drain()
            await expect(reader, b"R")
            sizes[index] = int.from_bytes(await reader.readexactly(8))
            if len(sizes) == args.paths:
                ready.set()
        await start.wait()
        writer.write(b"G")
        await writer.drain()
        lo, hi = span(sizes[index], args.paths, index)
        data = reads[index] = bytearray()
        while len(data) < hi - lo:
            block = await reader.read(hi - lo - len(data))
            if not block:
                raise EOFError(f"Path {index} closed after {len(data)} bytes")
            data.extend(block)
        finish[index] = time.monotonic()
        writer.write(hashlib.sha256(data).digest())
        await writer.drain()
        await expect(reader, b"S")

    tasks = [asyncio.create_task(transfer(i)) for i in range(args.paths)]
    started = None
    failure = None
    try:
        await asyncio.wait_for(ready.wait(), args.setup)
        if len(set(sizes.values())) != 1:
            raise ValueError("Paths reported different file lengths")
        started = time.monotonic()
        start.set()
        outcomes = await asyncio.wait_for(asyncio.gather(*tasks, return_exceptions=True), args.seconds + 5)
        failure = next((repr(outcome) for outcome in outcomes if isinstance(outcome, Exception)), None)
    except (TimeoutError, ConnectionError, EOFError, asyncio.IncompleteReadError, ValueError) as error:
        failure = str(error) or type(error).__name__
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        await close_all(writers.values())

    digest = None
    if len(finish) == args.paths:
        sha = hashlib.sha256()
        for i in range(args.paths):
            sha.update(reads[i])
        digest = sha.hexdigest()
    print(json.dumps({"bytes": sum(map(len, reads.values())), "registered_paths": len(sizes),
                      "completed_paths": len(finish), "sha256": digest, "error": failure,
                      "seconds": (max(finish.values()) if digest else time.monotonic()) - started
                      if started is not None else None}), flush=True)
    return digest is not None and failure is None


async def push_receive(args):
    """Listen at the destination; authenticate dialers and verify all data."""
    writers = {}
    handlers = {}
    connections = set()
    all_handlers = set()
    sizes = {}
    expected = {}
    pieces = {}
    registered = asyncio.Event()
    armed = asyncio.Event()
    received = asyncio.Event()
    verdict = asyncio.Event()
    start = asyncio.Event()
    arms = set()
    confirmed = set()
    failure = None
    overall = None

    async def accept(reader, writer):
        nonlocal failure
        task = asyncio.current_task()
        all_handlers.add(task)
        connections.add(writer)
        index = None
        try:
            if writer.get_extra_info("peername")[0] != args.peer:
                return
            header = await reader.readexactly(len(args.token) + 2 + 8 + 32 + 32)
            token = header[:len(args.token)]
            offset = len(args.token)
            index = int.from_bytes(header[offset:offset + 2])
            size = int.from_bytes(header[offset + 2:offset + 10])
            digest = header[offset + 10:offset + 42]
            part_digest = header[offset + 42:offset + 74]
            if (not hmac.compare_digest(token, args.token) or index >= args.paths
                    or index in writers or size < args.paths or size > args.max_bytes):
                return
            writers[index] = writer
            handlers[index] = asyncio.current_task()
            sizes[index] = size
            expected[index] = digest
            writer.write(b"R")
            await writer.drain()
            if len(writers) == args.paths:
                registered.set()
            await expect(reader, b"G")
            arms.add(index)
            if len(arms) == args.paths:
                armed.set()
            await start.wait()
            lo, hi = span(size, args.paths, index)
            data = await reader.readexactly(hi - lo)
            actual = hashlib.sha256(data).digest()
            if not hmac.compare_digest(actual, part_digest):
                raise ValueError("Part digest mismatch")
            pieces[index] = data
            writer.write(actual)
            await writer.drain()
            if len(pieces) == args.paths:
                received.set()
            await verdict.wait()
            if failure is not None:
                return
            writer.write(overall)
            await writer.drain()
            await expect(reader, b"S")
            confirmed.add(index)
        except (ConnectionError, asyncio.IncompleteReadError, ValueError) as error:
            failure = str(error) or type(error).__name__
            received.set()
            verdict.set()
        finally:
            writer.close()
            connections.discard(writer)
            all_handlers.discard(task)

    server = await asyncio.start_server(accept, args.host, args.port, backlog=max(128, args.paths))
    started = None
    try:
        print(json.dumps({"listening": args.port, "paths": args.paths}), flush=True)
        async with asyncio.timeout(args.setup):
            await registered.wait()
            if len(set(sizes.values())) != 1 or len(set(expected.values())) != 1:
                raise ValueError("Paths reported different payloads")
            await armed.wait()
        started = time.monotonic()
        start.set()
        async with asyncio.timeout(args.seconds):
            await received.wait()
            if failure is not None:
                raise ValueError(failure)
            sha = hashlib.sha256()
            for i in range(args.paths):
                sha.update(pieces[i])
            overall = sha.digest()
            if not hmac.compare_digest(overall, expected[0]):
                raise ValueError("Payload digest mismatch")
            verdict.set()
            await asyncio.gather(*handlers.values())
            if failure is not None or len(confirmed) != args.paths:
                raise ValueError(failure or "Missing sender confirmation")
    except (TimeoutError, ConnectionError, EOFError, ValueError) as error:
        failure = str(error) or type(error).__name__
    finally:
        server.close()
        verdict.set()
        pending = tuple(all_handlers)
        active = tuple(connections)
        for task in pending:
            task.cancel()
        await close_all(active)
        await asyncio.gather(*pending, return_exceptions=True)
        await server.wait_closed()
    print(json.dumps({"bytes": sum(map(len, pieces.values())), "registered_paths": len(sizes),
                      "completed_paths": len(confirmed), "sha256": overall.hex() if overall else None,
                      "error": failure, "seconds": time.monotonic() - started if started is not None else None}),
          flush=True)
    return failure is None and len(confirmed) == args.paths


async def push_send(args):
    """Dial the tunnel ingress and send the file toward the listening destination."""
    payload = memoryview(args.file.read_bytes())
    if len(payload) < args.paths or len(payload) > args.max_bytes:
        raise ValueError("File size is outside the allowed range")
    digest = hashlib.sha256(payload).digest()
    writers = {}
    ready = asyncio.Event()
    start = asyncio.Event()
    sem = asyncio.Semaphore(args.parallel_open)
    confirmed = {}
    registered = set()

    async def transfer(index):
        async with sem:
            reader, writer = await asyncio.open_connection(args.host, args.port)
            writers[index] = writer
            lo, hi = span(len(payload), args.paths, index)
            part = payload[lo:hi]
            part_digest = hashlib.sha256(part).digest()
            writer.write(args.token + index.to_bytes(2) + len(payload).to_bytes(8) + digest + part_digest)
            await writer.drain()
            await expect(reader, b"R")
            registered.add(index)
            if len(registered) == args.paths:
                ready.set()
        await start.wait()
        writer.write(b"G")
        await writer.drain()
        writer.write(part)
        await writer.drain()
        await expect(reader, part_digest)
        await expect(reader, digest)
        writer.write(b"S")
        await writer.drain()
        confirmed[index] = len(part)

    tasks = [asyncio.create_task(transfer(i)) for i in range(args.paths)]
    started = None
    failure = None
    try:
        async with asyncio.timeout(args.setup):
            await ready.wait()
        started = time.monotonic()
        start.set()
        async with asyncio.timeout(args.seconds):
            await asyncio.gather(*tasks)
    except (TimeoutError, ConnectionError, EOFError, asyncio.IncompleteReadError, ValueError) as error:
        failure = str(error) or type(error).__name__
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        await close_all(writers.values())
    print(json.dumps({"expected_bytes": len(payload), "verified_bytes": sum(confirmed.values()),
                      "verified_paths": len(confirmed), "sha256": digest.hex(), "error": failure,
                      "seconds": time.monotonic() - started if started is not None else None}), flush=True)
    return failure is None and len(confirmed) == args.paths


async def steady(args):
    """One warmed TCP stream; timestamps share the local host monotonic clock."""
    sender = args.side in ("steady-send", "steady-push-send")
    listener = args.side in ("steady-send", "steady-push-receive")
    payload = args.file.read_bytes() if sender else None
    result = asyncio.get_running_loop().create_future()
    server = None

    async def exchange(reader, writer, is_listener):
        try:
            if is_listener:
                if writer.get_extra_info("peername")[0] != args.peer:
                    raise ValueError("Unexpected peer")
                await expect(reader, args.token)
                writer.write(b"R")
                await writer.drain()
            else:
                writer.write(args.token)
                await writer.drain()
                await expect(reader, b"R")
            if sender:
                writer.write(len(payload).to_bytes(8, "big"))
                await writer.drain()
                await expect(reader, b"A")
                writer.write(payload)
                await writer.drain()
                await expect(reader, b"W")
                writer.write(b"G")
                await writer.drain()
                await expect(reader, b"B")
                submitted_ns = time.monotonic_ns()
                writer.write(payload)
                await writer.drain()
                await expect(reader, hashlib.sha256(payload).digest())
                result.set_result({"expected_bytes": len(payload), "verified_bytes": len(payload),
                                   "verified_paths": 1, "sha256": hashlib.sha256(payload).hexdigest(),
                                   "submission_monotonic_ns": submitted_ns, "error": None})
            else:
                size = int.from_bytes(await reader.readexactly(8), "big")
                if not 1 <= size <= args.max_bytes:
                    raise ValueError("Invalid payload size")
                writer.write(b"A")
                await writer.drain()
                warm = await reader.readexactly(size)
                writer.write(b"W")
                await writer.drain()
                await expect(reader, b"G")
                writer.write(b"B")
                await writer.drain()
                # Sample only on received data, never schedule a timer on the
                # transfer path. Timestamps are observations, not byte-arrival times.
                data = bytearray()
                samples = []
                sampling_ns = 0
                next_sample_ns = 0
                truncated = False
                interval_ns = args.progress_interval_ms * 1_000_000
                while len(data) < size:
                    block = await reader.read(min(65536, size - len(data)))
                    if not block:
                        raise EOFError("Measured transfer ended early")
                    data.extend(block)
                    before = time.monotonic_ns()
                    if before >= next_sample_ns:
                        if len(samples) < 512:
                            samples.append({'monotonic_ns': before, 'bytes': len(data)})
                        else:
                            truncated = True
                        next_sample_ns = before + interval_ns
                    sampling_ns += time.monotonic_ns() - before
                received_ns = time.monotonic_ns()
                if not samples or samples[-1]['bytes'] != len(data):
                    samples.append({'monotonic_ns': received_ns, 'bytes': len(data)})
                digest = hashlib.sha256(data).digest()
                if not hmac.compare_digest(hashlib.sha256(warm).digest(), digest):
                    raise ValueError("Warmup and measured payload differ")
                writer.write(digest)
                await writer.drain()
                result.set_result({"bytes": size, "completed_paths": 1, "sha256": digest.hex(),
                                   "received_monotonic_ns": received_ns, "error": None,
                                   "progress_sampling": {
                                       "clock": "CLOCK_MONOTONIC", "interval_ns": interval_ns,
                                       "sampling_wall_ns": sampling_ns, "samples": samples,
                                       "complete": not truncated,
                                   }})
        except (ConnectionError, EOFError, asyncio.IncompleteReadError, ValueError) as error:
            if not result.done():
                result.set_exception(error)
        finally:
            writer.close()
            await writer.wait_closed()

    try:
        async with asyncio.timeout(args.setup + args.seconds):
            if listener:
                server = await asyncio.start_server(lambda r, w: asyncio.create_task(exchange(r, w, True)),
                                                    args.host, args.port)
                print(json.dumps({"listening": server.sockets[0].getsockname()[1]}), flush=True)
            else:
                reader, writer = await asyncio.open_connection(args.host, args.port)
                asyncio.create_task(exchange(reader, writer, False))
            receipt = await result
        print(json.dumps(receipt), flush=True)
        return True
    except (TimeoutError, ConnectionError, EOFError, ValueError, asyncio.IncompleteReadError) as error:
        print(json.dumps({"error": str(error) or type(error).__name__}), flush=True)
        return False
    finally:
        if server is not None:
            server.close()
            await server.wait_closed()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("side", choices=("send", "receive", "push-send", "push-receive", "steady-send", "steady-receive", "steady-push-send", "steady-push-receive"))
    parser.add_argument("host", help="IPv4 listen address or sender address")
    parser.add_argument("port", type=int)
    parser.add_argument("--token-file", type=Path, required=True, help="file containing 32 hex digits")
    parser.add_argument("--peer", help="only accept this IPv4 source address")
    parser.add_argument("--file", type=Path, help="file the sender transmits")
    parser.add_argument("--paths", type=int, default=256)
    parser.add_argument("--parallel-open", type=int, default=32, help="maximum concurrent TCP handshakes")
    parser.add_argument("--setup", type=int, default=30, help="registration deadline in seconds")
    parser.add_argument("--seconds", type=int, default=20, help="transfer deadline in seconds")
    parser.add_argument("--progress-interval-ms", type=int, default=100,
                        help="steady receiver sampling interval in milliseconds (1–60000)")
    parser.add_argument("--max-bytes", type=int, default=64 * 1024 * 1024,
                        help="maximum payload size in push mode")
    args = parser.parse_args()
    args.token = bytes.fromhex(args.token_file.read_text().strip())
    if len(args.token) != 16 or not 1 <= args.paths <= 256 or not 1 <= args.parallel_open <= 256:
        parser.error("Expected a 16-byte token, 1–256 paths, and 1–256 concurrent handshakes")
    if min(args.setup, args.seconds) < 1 or args.setup + args.seconds + 5 > 60:
        parser.error("Positive registration and transfer deadlines plus 5 seconds must fit in 60 seconds")
    if not 1 <= args.progress_interval_ms <= 60_000:
        parser.error("--progress-interval-ms must be between 1 and 60000")
    if args.max_bytes < 1:
        parser.error("--max-bytes must be positive")
    if args.side in ("send", "steady-send") and (not args.peer or not args.file):
        parser.error("The sender requires --file and --peer")
    if args.side in ("push-send", "steady-push-send") and not args.file:
        parser.error("The push sender requires --file")
    if args.side in ("push-receive", "steady-push-receive") and not args.peer:
        parser.error("The push receiver requires --peer")
    if args.side.startswith("steady-") and args.paths != 1:
        parser.error("steady mode requires exactly one path")
    operation = {"send": send, "receive": receive,
                 "push-send": push_send, "push-receive": push_receive,
                 "steady-send": steady, "steady-receive": steady,
                 "steady-push-send": steady, "steady-push-receive": steady}[args.side]
    return 0 if asyncio.run(operation(args)) else 1


if __name__ == "__main__":
    raise SystemExit(main())
