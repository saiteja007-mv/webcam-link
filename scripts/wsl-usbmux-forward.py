#!/usr/bin/env python3
"""Forward 127.0.0.1:27016 (TCP) to the unix socket /var/run/usbmuxd, run inside WSL.

    python3 /mnt/d/Projects/iphone-cam/scripts/wsl-usbmux-forward.py

WSL uses mirrored networking, so Windows reaches the forwarder at 127.0.0.1:27016 and the iPhone Cam transport
treats it as the "usb-wsl" route. Dev convenience only: no product code depends on it. Stdlib only; Ctrl+C stops it.
Options: --listen-port, --socket.
"""
import argparse
import asyncio
import signal
import sys

DEFAULT_PORT = 27016
DEFAULT_SOCKET = "/var/run/usbmuxd"


async def pump(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
    try:
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()
    except (ConnectionError, asyncio.CancelledError):
        pass
    finally:
        try:
            writer.close()
        except Exception:
            pass


def make_handler(sock_path: str, active: set):
    async def handle(client_r: asyncio.StreamReader, client_w: asyncio.StreamWriter) -> None:
        active.add(asyncio.current_task())
        pumps = []
        mux_w = None
        try:
            try:
                mux_r, mux_w = await asyncio.open_unix_connection(sock_path)
            except OSError as e:
                # ponytail: the tray polls every ~1.5 s, so say it once until it changes, not every poll
                msg = (f"cannot reach {sock_path}: {e} (is the iPhone attached to WSL? "
                       "usbipd attach --wsl --busid <id> --auto-attach)")
                if handle.last_error != msg:
                    handle.last_error = msg
                    print(msg, file=sys.stderr, flush=True)
                return
            if handle.last_error:
                handle.last_error = None
                print(f"usbmuxd reachable again at {sock_path}", flush=True)
            pumps = [asyncio.ensure_future(pump(client_r, mux_w)), asyncio.ensure_future(pump(mux_r, client_w))]
            # when either direction ends, tear down both so neither side lingers half-open
            await asyncio.wait(pumps, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for t in pumps:
                t.cancel()
            for w in (mux_w, client_w):
                if w is not None:
                    try:
                        w.close()
                    except Exception:
                        pass
            active.discard(asyncio.current_task())

    handle.last_error = None
    return handle


async def main(port: int, sock_path: str) -> None:
    active: set = set()
    server = await asyncio.start_server(make_handler(sock_path, active), "127.0.0.1", port)
    print(f"forwarding 127.0.0.1:{port} -> {sock_path} (Ctrl+C to stop)", flush=True)
    stop = asyncio.Event()
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        try:
            loop.add_signal_handler(sig, stop.set)
        except NotImplementedError:  # not on Windows, but harmless
            pass
    await stop.wait()
    server.close()
    for t in list(active):  # Python 3.12's wait_closed() waits for open connections, so end them first
        t.cancel()
    await asyncio.gather(*active, return_exceptions=True)
    await server.wait_closed()
    print("stopped", flush=True)


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--listen-port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--socket", default=DEFAULT_SOCKET)
    args = ap.parse_args()
    try:
        asyncio.run(main(args.listen_port, args.socket))
    except KeyboardInterrupt:
        pass
