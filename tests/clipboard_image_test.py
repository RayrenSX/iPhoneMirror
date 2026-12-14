import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import usb_touch_bridge as bridge


class ClipboardImages(unittest.TestCase):
    def test_inline_images_roundtrip(self):
        for uti, signature in bridge.IMAGE_SIGNATURES.items():
            raw = signature + bytes(range(256))
            frame = {'pasteboard': {'items': [{'data': {uti: {'data': raw}}}]}}
            encoded = bridge._snapshot_image(frame)
            self.assertEqual(bridge._decode_clipboard_image(encoded), (uti, raw))

    def test_no_image_and_invalid_inputs(self):
        self.assertEqual(bridge._snapshot_image({'items': [{'types': ['public.png']}]}), '')
        for payload in [None, 'public.png:AA==', 'public.jpeg:???', 'other:abcd', 'x' * 3740001]:
            with self.assertRaises(ValueError):
                bridge._decode_clipboard_image(payload)
