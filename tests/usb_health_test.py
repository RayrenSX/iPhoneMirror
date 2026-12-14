import sys
import unittest
from pathlib import Path
from unittest.mock import AsyncMock, MagicMock, patch

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / ('tools' if (root / 'tools/usb_touch_bridge.py').exists() else 'src')))
from iostouch import usb_health as health


class UsbHealthTests(unittest.IsolatedAsyncioTestCase):
    def test_battery_only_and_sensor_units(self):
        self.assertEqual(health.sample({'BatteryCurrentCapacity': 0, 'BatteryIsCharging': False},
                         {'MaxTemperature': 4350, 'ChargerTemperature': 3900}),
                         {'event': 'usb_health', 'percent': 0, 'charging': False, 'celsius': None})
        self.assertEqual(health.sample({}, {'CurrentCapacity': 67, 'MaxCapacity': 100,
                         'Temperature': 3225, 'IsCharging': True}),
                         {'event': 'usb_health', 'percent': 67, 'charging': True, 'celsius': 32.25})
        self.assertEqual(health.sample({'BatteryCurrentCapacity': True, 'BatteryIsCharging': 1},
                         {'CurrentCapacity': 78, 'MaxCapacity': 4200, 'Temperature': -100}),
                         health.sample({}, {}))

    async def test_trust_and_identity_required(self):
        udid = '00000000-1234567890abcdef'
        with patch.object(health, 'create_using_usbmux', new_callable=AsyncMock) as connect, \
             patch.object(health, 'published_capture_mux', return_value='local'):
            with self.assertRaises(ValueError):
                await health.read_health('')
            connect.assert_not_called()
            client = connect.return_value
            for client.paired, client.udid in [(False, udid), (True, 'f' * 40)]:
                with self.assertRaises(ConnectionError):
                    await health.read_health(udid)
                connect.assert_awaited_with(serial=udid, connection_type='USB', autopair=False,
                                            usbmux_address='local')
            client.get_value.assert_not_called()
            self.assertEqual(client.close.await_count, 2)

    async def test_diagnostics_optional(self):
        udid = '00000000-1234567890abcdef'
        client = AsyncMock(paired=True, udid=udid)
        client.get_value.return_value = {'BatteryCurrentCapacity': 67}
        service = MagicMock()
        service.__aenter__.return_value.get_battery.side_effect = OSError()
        with patch.object(health, 'create_using_usbmux', return_value=client), \
             patch.object(health, 'DiagnosticsService', return_value=service), \
             patch.object(health, 'published_capture_mux', return_value=None):
            result = await health.read_health(udid)
            self.assertEqual(result['percent'], 67)
            self.assertIsNone(result['celsius'])
            self.assertNotIn(udid, str(result))
            client.close.assert_awaited_once()

    async def test_battery_pack_temperature_fallback(self):
        udid = '00000000-1234567890abcdef'
        client = AsyncMock(paired=True, udid=udid)
        client.get_value.return_value = {}
        power = {'CurrentCapacity': 67, 'MaxCapacity': 100, 'IsCharging': False}

        for source_temp, pack_data, expected in [
            (3579, {'BatteryData': {'Temperature': 2929}}, 35.79),
            (None, {'BatteryData': {'Temperature': 2929}}, 29.29),
            (0, {'BatteryData': {'Temperature': 2929}}, 29.29),
            (None, {'BatteryData': {'MaxTemperature': 4350}}, None),
            (None, {'BatteryData': []}, None),
            (None, OSError(), None),
        ]:
            with self.subTest(source_temp=source_temp, pack_data=pack_data):
                service = MagicMock()
                diagnostics = service.__aenter__.return_value
                diagnostics.get_battery = AsyncMock(
                    return_value=power if source_temp is None else {**power, 'Temperature': source_temp})
                diagnostics.ioregistry = (AsyncMock(side_effect=pack_data) if isinstance(pack_data, Exception)
                                          else AsyncMock(return_value=pack_data))
                with patch.object(health, 'create_using_usbmux', return_value=client), \
                     patch.object(health, 'DiagnosticsService', return_value=service):
                    result = await health.read_health(udid)
                self.assertEqual(result, {'event': 'usb_health', 'percent': 67,
                                          'charging': False, 'celsius': expected})
                if source_temp == 3579:
                    diagnostics.ioregistry.assert_not_called()
                else:
                    diagnostics.ioregistry.assert_awaited_once_with(ioclass='AppleSmartBatteryPack')


if __name__ == '__main__':
    unittest.main()
