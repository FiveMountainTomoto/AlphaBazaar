"""The S20 placement model for many simulator clients at once, on a Unix-domain socket, with micro-batching.

    python serve_socket.py --model model.pt --db GameData_20261120.db --socket /tmp/placer.sock \
        [--device cuda|cpu] [--window-ms 1.5] [--max-batch 256] [--width 8] [--critic critic.pt] [--log-every 30]

Clients (sandbox ModelPlacement with --placement-model unix:/tmp/placer.sock: env-server, play, place-run) speak
serve.py's protocol on each connection: the server sends {"ready": true}, then one JSON reply line per JSON
request line, in order. Requests from all connections are gathered for up to --window-ms (or --max-batch) and
answered in one batched beam search. Stats (requests/s, batch size, latency p50/p99) go to stderr every
--log-every seconds. SIGTERM/SIGINT: stop accepting, answer what is queued, remove the socket file, exit 0.
2026-12-07: --amp (serve.py; auto = bf16 on CUDA), the critic reorders a micro-batch in one forward; the stats line
also counts error replies and (CUDA) the peak GPU memory. --workers N (default 1: as before): N pre-forked server
processes (one model each) accept on the same socket, so batching and the beam's per-call Python/launch overhead are
spread over N cores; the socket path appears only once every worker is ready; SIGTERM to the parent stops them all.
"""
import argparse
import asyncio
import json
import os
import signal
import socket
import sys
import time

import numpy as np
import torch

from serve import Service, add_arguments


class Batcher:
    def __init__(self, service, window, max_batch):
        self.service, self.window, self.max_batch = service, window, max_batch
        self.queue = asyncio.Queue()
        self.latencies, self.batches, self.requests, self.errors = [], [], 0, 0

    async def ask(self, lineup):
        future = asyncio.get_running_loop().create_future()
        await self.queue.put((lineup, future, time.perf_counter()))
        return await future

    async def run(self):
        loop = asyncio.get_running_loop()
        while True:
            first = await self.queue.get()
            if first is None:
                return
            items = [first]
            deadline = loop.time() + self.window
            while len(items) < self.max_batch:
                left = deadline - loop.time()
                if left <= 0:
                    break
                try:
                    item = await asyncio.wait_for(self.queue.get(), left)
                except asyncio.TimeoutError:
                    break
                if item is None:
                    self.queue.put_nowait(None)
                    break
                items.append(item)
            try:
                replies = await loop.run_in_executor(None, self.service.answer, [lineup for lineup, _, _ in items])
            except Exception as exc:  # the model failed on the batch: every client gets an error reply
                replies = [{"candidates": [], "error": f"server: {exc}"}] * len(items)
            now = time.perf_counter()
            self.errors += sum(1 for reply in replies if "error" in reply)
            for (_, future, started), reply in zip(items, replies):
                if not future.done():
                    future.set_result(reply)
                self.latencies.append(now - started)
            self.batches.append(len(items))
            self.requests += len(items)


async def serve(args, listener=None, tag="", ready_fd=None):
    torch.set_num_threads(args.threads)
    service = Service(args.model, args.db, args.width, args.critic, args.device, text_emb=args.text_emb,
                      augment=args.augment_candidates, amp=args.amp)
    service.answer([])  # warm
    batcher = Batcher(service, args.window_ms / 1000, args.max_batch)
    clients = set()

    async def client(reader, writer):
        clients.add(writer)
        try:
            writer.write(b'{"ready": true}\n')
            await writer.drain()
            while True:
                line = await reader.readline()
                if not line:
                    break
                if not line.strip():
                    continue
                try:
                    reply = await batcher.ask(json.loads(line))
                except json.JSONDecodeError as exc:
                    reply = {"candidates": [], "error": f"bad json: {exc}"}
                writer.write((json.dumps(reply) + "\n").encode())
                await writer.drain()
        except (ConnectionResetError, BrokenPipeError):
            pass
        finally:
            clients.discard(writer)
            writer.close()

    if listener is not None:  # --workers N: the parent bound the socket; it alone removes it
        server = await asyncio.start_unix_server(client, sock=listener, limit=1 << 22)
    else:
        if os.path.exists(args.socket):
            os.unlink(args.socket)
        server = await asyncio.start_unix_server(client, path=args.socket, limit=1 << 22)
    worker = asyncio.create_task(batcher.run())
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGTERM, signal.SIGINT):
        loop.add_signal_handler(sig, stop.set)
    print(json.dumps({"ready": True, "socket": args.socket, "device": args.device, "amp": service.amp,
                      "width": args.width, "critic": bool(args.critic), "augment": service.augment,
                      **({"worker": tag.strip()} if tag else {})}), flush=True)
    if ready_fd is not None:
        os.write(ready_fd, b"r"); os.close(ready_fd)
    cuda = args.device.startswith("cuda") and torch.cuda.is_available()

    async def report():
        last = time.perf_counter()
        while True:
            await asyncio.sleep(args.log_every)
            now = time.perf_counter()
            lat = np.array(batcher.latencies[-100_000:]) * 1000 if batcher.latencies else np.zeros(1)
            print(f"[serve_socket{tag}] {batcher.requests / (now - last):.1f} req/s, clients {len(clients)}, "
                  f"batch mean {np.mean(batcher.batches) if batcher.batches else 0:.1f}, latency p50 {np.percentile(lat, 50):.2f} ms "
                  f"p99 {np.percentile(lat, 99):.2f} ms, errors {batcher.errors}"
                  + (f", gpu peak {torch.cuda.max_memory_allocated() / 2**30:.2f} GiB" if cuda else ""),
                  file=sys.stderr, flush=True)
            batcher.latencies.clear(); batcher.batches.clear(); batcher.requests = 0; batcher.errors = 0
            last = now

    reporter = asyncio.create_task(report())
    await stop.wait()
    server.close()  # no new clients; queued requests are still answered
    await batcher.queue.put(None)
    await worker
    reporter.cancel()
    for writer in list(clients):
        writer.close()
    try:
        await asyncio.wait_for(server.wait_closed(), 2)
    except asyncio.TimeoutError:
        pass
    if listener is None and os.path.exists(args.socket):
        os.unlink(args.socket)
    print(f"[serve_socket{tag}] stopped", file=sys.stderr, flush=True)


def main():
    parser = argparse.ArgumentParser()
    add_arguments(parser)
    parser.add_argument("--socket", required=True)
    parser.add_argument("--window-ms", type=float, default=1.5)
    parser.add_argument("--max-batch", type=int, default=256)
    parser.add_argument("--log-every", type=float, default=30)
    parser.add_argument("--workers", type=int, default=1, help="pre-forked server processes sharing the socket")
    args = parser.parse_args()
    if args.workers <= 1:
        asyncio.run(serve(args))
        return
    sys.exit(prefork(args))


def prefork(args):
    """--workers N: bind args.socket + ".tmp", fork N workers serving it (CUDA is first touched in the workers), rename
    it to args.socket once all are ready; SIGTERM/SIGINT go to every worker; the socket is removed on the way out."""
    tmp = args.socket + ".tmp"
    for path in (tmp, args.socket):
        if os.path.exists(path):
            os.unlink(path)
    listener = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
    listener.bind(tmp)
    listener.listen(1024)
    listener.setblocking(False)
    read_fd, write_fd = os.pipe()
    children = []
    for k in range(args.workers):
        pid = os.fork()
        if pid == 0:  # worker
            os.close(read_fd)
            code = 0
            try:
                asyncio.run(serve(args, listener=listener, tag=f" w{k}", ready_fd=write_fd))
            except BaseException as exc:  # noqa: BLE001
                print(f"[serve_socket w{k}] failed: {exc!r}", file=sys.stderr, flush=True)
                code = 1
            finally:
                sys.stdout.flush(); sys.stderr.flush()
                os._exit(code)
        children.append(pid)
    os.close(write_fd)
    stopping = []

    def forward(sig, _frame):
        stopping.append(sig)
        for pid in children:
            try:
                os.kill(pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
    for sig in (signal.SIGTERM, signal.SIGINT):
        signal.signal(sig, forward)
    ready = 0
    while ready < args.workers:
        got = os.read(read_fd, args.workers)
        if not got:  # every worker closed its end: some died before ready
            break
        ready += len(got)
    if ready == args.workers and not stopping:
        os.rename(tmp, args.socket)
        print(json.dumps({"ready": True, "socket": args.socket, "workers": args.workers}), flush=True)
    else:
        print(f"[serve_socket] only {ready}/{args.workers} workers came up", file=sys.stderr, flush=True)
        forward(signal.SIGTERM, None)
    codes = []
    for pid in children:
        while True:
            try:
                codes.append(os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1]))
                break
            except InterruptedError:
                continue
    for path in (tmp, args.socket):
        if os.path.exists(path):
            os.unlink(path)
    print(f"[serve_socket] stopped {args.workers} workers, exit codes {codes}", file=sys.stderr, flush=True)
    return 0 if ready == args.workers and all(c == 0 for c in codes) else 1


if __name__ == "__main__":
    main()
