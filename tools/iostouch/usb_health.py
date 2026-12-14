"""Read a single battery sample from an already trusted wired device."""
import asyncio
import json
import re
import sys

from pymobiledevice3.services.diagnostics import DiagnosticsService

from .apple_identity import published_capture_mux, udid_matches
from .apple_lockdown import create_using_usbmux


def _battery_celsius(raw):
    return raw / 100 if type(raw) is int and 0 < raw < 10000 else None


def sample(values, power):
    level = values.get('BatteryCurrentCapacity')
    if type(level) is not int or not 0 <= level <= 100:
        level = None
        current, maximum = power.get('CurrentCapacity'), power.get('MaxCapacity')
        if type(current) is int and type(maximum) is int and 0 <= current <= maximum == 100:
            level = current
    charging = values.get('BatteryIsCharging')
    if type(charging) is not bool:
        charging = power.get('IsCharging')
    # Only use a current battery sensor reading. Historical and charger
    # temperatures do not describe the present battery temperature.
    return {'event': 'usb_health', 'percent': level,
            'charging': charging if type(charging) is bool else None,
            'celsius': _battery_celsius(power.get('Temperature'))}


async def read_health(udid):
    if not isinstance(udid, str) or not re.fullmatch(r'(?:[0-9a-fA-F]{8}-?[0-9a-fA-F]{16}|[0-9a-fA-F]{40})', udid):
        raise ValueError('Invalid USB device identifier')
    async with asyncio.timeout(10):
        lockdown = await create_using_usbmux(serial=udid, connection_type='USB', autopair=False,
                                            usbmux_address=published_capture_mux(udid))
        try:
            if not lockdown.paired or not udid_matches(lockdown.udid, udid):
                raise ConnectionError('Trusted USB device unavailable')
            values, power = {}, {}
            try:
                async with asyncio.timeout(3):
                    values = await lockdown.get_value(domain='com.apple.mobile.battery')
            except Exception:
                pass
            try:
                async with asyncio.timeout(4):
                    async with DiagnosticsService(lockdown) as diagnostics:
                        source = await diagnostics.get_battery()
                        if isinstance(source, dict):
                            power = source
                        if _battery_celsius(power.get('Temperature')) is None:
                            # Some iOS versions report temperature on the battery pack.
                            pack = await diagnostics.ioregistry(ioclass='AppleSmartBatteryPack')
                            data = pack.get('BatteryData') if isinstance(pack, dict) else None
                            if isinstance(data, dict):
                                power = {**power, 'Temperature': data.get('Temperature')}
            except Exception:
                pass  # Preserve the readings collected before the diagnostics failure.
            return sample(values if isinstance(values, dict) else {}, power)
        finally:
            await lockdown.close()


def run():
    try:
        request = json.loads(sys.stdin.readline(512))
        result = asyncio.run(read_health(request['udid']))
    except Exception:
        result = sample({}, {})
    print(json.dumps(result), flush=True)
    return 0
