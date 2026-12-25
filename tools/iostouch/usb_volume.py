"""Filter SpringBoard's fixed-route volume requests without exporting device logs."""
import asyncio
import re
from collections import deque

from pymobiledevice3.services.syslog import SyslogService

from .apple_identity import published_capture_mux, udid_matches
from .apple_lockdown import create_using_usbmux


_STEP = re.compile(
    r' SpringBoard\(SpringBoard\)\[(\d+)\] <Notice>: \((\d+)\)'
    r"Volume Change by delta '(-?)0\.062500' was Denied; reason: "
    r'Error Domain=com\.apple\.springboard\.volumeControl\.state Code=2 '
    r'"SpringBoard can change the volume only if the current route has volume control,')


async def _listen(udid, address):
    # The orientation/control worker owns USB. Never switch configurations,
    # pair, or fall back to a different mux if the owner disappears.
    async with asyncio.timeout(10):
        device = await create_using_usbmux(serial=udid, connection_type='USB',
                                          autopair=False, usbmux_address=address)
    async with device:
        if not device.paired or not udid_matches(device.udid, udid):
            raise ConnectionError('Trusted USB device unavailable')
        async with SyslogService(device) as logs:
            print('IM_VOLUME_READY', flush=True)
            recent = deque(maxlen=64)
            async for line in logs.watch():
                if not isinstance(line, str) or 'Volume Change by delta' not in line:
                    continue
                match = _STEP.search(line)
                if not match:
                    continue
                # The logical delta already accounts for rotated iPad buttons.
                # Held keys produce several distinct request IDs.
                key = match[1], match[2]
                if key not in recent:
                    recent.append(key)
                    print('IM_VOLUME_DOWN' if match[3] else 'IM_VOLUME_UP', flush=True)


async def observe(udid, ipc):
    address = published_capture_mux(udid)
    if not address:
        raise ConnectionError('No USB capture broker')
    tasks = (asyncio.create_task(_listen(udid, address)),
             asyncio.create_task(ipc.wait_for_disconnect()))
    try:
        done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
        for task in done:
            await task
    finally:
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        await ipc.close()
