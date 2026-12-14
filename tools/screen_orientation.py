"""Read SpringBoard direction over the existing capture usbmux interface.

This path does not mount a DDI, enable developer mode, pair, or send input.
The native parent owns its lifetime by keeping stdin open.
"""
import asyncio
import contextlib
import os
import sys

from pymobiledevice3.services.springboard import SpringBoardServicesService
from iostouch.apple_identity import (
    capture_mux_address, capture_mux_environment_key, published_capture_mux,
)

POLL_INTERVAL = .1
RETRY_INTERVAL = .5
HEARTBEAT_INTERVAL = 2


async def observe_orientation(bridge, udid):
    ipc = bridge.BridgeChannel()
    session = bridge.TouchSession(ipc, 120, udid=udid)

    async def observe():
        announced_mux = None
        resumed_failures = 0
        borrowed_failures = 0
        unavailable = False

        def report_unavailable():
            nonlocal unavailable
            print('IM_ORIENTATION_RETRY_FAILED' if unavailable else 'IM_ORIENTATION_UNAVAILABLE',
                  flush=True)
            unavailable = True

        while True:
            lockdown = None
            springboard = None
            try:
                if getattr(session, '_usb_mux_transport', None) is None:
                    await session._start_capture_mux(attempts=1)
                address = capture_mux_address(os.environ.get('USBMUXD_SOCKET_ADDRESS'))
                lockdown = await asyncio.wait_for(bridge.create_using_usbmux(
                    serial=udid, connection_type='USB', autopair=False,
                    usbmux_address=address), 5)
                if not bridge._udid_matches(lockdown.udid, udid):
                    raise ConnectionError('orientation device identity mismatch')
                borrowed_failures = 0
                mux = getattr(session, '_usb_mux_transport', None)
                if mux is not None:
                    mux.resumed = False
                resumed_failures = 0
                if address and address != announced_mux:
                    print('IM_MUX ' + address.rsplit(':', 1)[1], flush=True)
                    announced_mux = address
                springboard = SpringBoardServicesService(lockdown)
                await asyncio.wait_for(springboard.connect(), 2)
                while True:
                    try:
                        orientation = int(await asyncio.wait_for(
                            springboard.get_interface_orientation(), 1))
                    except ValueError:
                        # An unknown value is a reply, so the stream remains usable.
                        orientation = 0
                    if orientation in (1, 2, 3, 4):
                        print(f'IM_ORIENTATION {orientation}', flush=True)
                        unavailable = False
                    else:
                        report_unavailable()
                    await asyncio.sleep(RETRY_INTERVAL if unavailable else POLL_INTERVAL)
            except Exception:
                report_unavailable()
            finally:
                try:
                    if springboard is not None:
                        with contextlib.suppress(Exception):
                            await asyncio.wait_for(springboard.close(), 1)
                finally:
                    if lockdown is not None:
                        with contextlib.suppress(Exception):
                            await asyncio.wait_for(lockdown.close(), 2)
            mux = getattr(session, '_usb_mux_transport', None)
            if mux is not None and mux.failure_reason:
                # Keep the advertised listener and resume device-side USB
                # sequences so users of that endpoint can reconnect in place.
                session._usb_mux_resume = mux
                session._close_capture_mux(keep_listener=True)
                resumed_failures = 0
            elif mux is not None and mux.resumed:
                resumed_failures += 1
                if resumed_failures >= 3:
                    # The transport started from saved state but never opened
                    # Lockdown. Retry discovery with a fresh VERSION handshake.
                    session._close_capture_mux(keep_listener=True)
                    resumed_failures = 0
            elif mux is None and published_capture_mux(udid):
                borrowed_failures += 1
                if borrowed_failures >= 3:
                    # The child has a snapshot of the parent's environment.
                    # Relaunch to get a replacement address, without ever
                    # claiming the borrowed owner's USB interface ourselves.
                    return
            await asyncio.sleep(RETRY_INTERVAL)

    async def heartbeat():
        while True:
            await asyncio.sleep(HEARTBEAT_INTERVAL)
            print('IM_ORIENTATION_HEARTBEAT', flush=True)

    observation = asyncio.create_task(observe())
    disconnected = asyncio.create_task(ipc.wait_for_disconnect())
    liveness = asyncio.create_task(heartbeat())
    workers = (observation, disconnected, liveness)
    try:
        done, _ = await asyncio.wait(workers, return_when=asyncio.FIRST_COMPLETED)
        for task in done:
            await task
    finally:
        for task in workers:
            task.cancel()
        await asyncio.gather(*workers, return_exceptions=True)
        session._close_capture_mux()
        await ipc.close()
