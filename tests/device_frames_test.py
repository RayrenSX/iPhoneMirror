"""Reject artwork/catalog mismatches before they can reach the embedded app."""
import hashlib
from pathlib import Path
import sys
import tempfile
import unittest
import numpy as np
import png

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'scripts'))
from prepare_device_frames import premultiplied_bgra, save_screen_mask, verify_artwork, verify_screen_mask


class ArtworkValidationTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.path = Path(self.directory.name) / 'frame.png'
        self.image = np.full((160, 80, 4), (18, 20, 24, 255), dtype=np.uint8)
        self.image[12:148, 8:72] = 0
        self.row = dict(frameWidth=80, frameHeight=160, screenX=8, screenY=12,
                        screenWidth=64, screenHeight=136)

    def save(self):
        height, width, _ = self.image.shape
        with self.path.open('wb') as stream:
            writer = png.Writer(width, height, greyscale=False, alpha=True, bitdepth=self.image.dtype.itemsize * 8)
            writer.write(stream, self.image.reshape(height, width * 4))
        self.row['sha256'] = hashlib.sha256(self.path.read_bytes()).hexdigest()

    def test_shifted_catalog_rectangle_is_rejected(self):
        self.save()
        self.row['screenX'] += 1
        with self.assertRaisesRegex(ValueError, 'Screen geometry mismatch'):
            verify_artwork(self.row, self.path)

    def test_oversized_artwork_is_rejected(self):
        self.image = np.zeros((1, 4097, 4), dtype=np.uint8)
        self.row.update(frameWidth=4097, frameHeight=1)
        self.save()
        with self.assertRaisesRegex(ValueError, 'GPU size limit'):
            verify_artwork(self.row, self.path)

    def test_partial_alpha_is_preserved(self):
        self.image[80, 8] = (0, 0, 0, 128)
        self.save()
        _, mask = verify_artwork(self.row, self.path)
        self.assertEqual(int(mask[80, 8]), 127)
        self.assertEqual(int(mask[80, 9]), 255)
        self.assertEqual(int(mask[80, 7]), 0)

    def test_open_screen_contour_is_rejected(self):
        self.image[80, :9] = 0
        self.row.update(screenX=0, screenWidth=72)
        self.save()
        with self.assertRaisesRegex(ValueError, 'Screen connects to exterior'):
            verify_artwork(self.row, self.path)

    def test_opaque_screen_is_rejected(self):
        self.image[:] = (0, 0, 0, 255)
        self.save()
        with self.assertRaisesRegex(ValueError, 'Opaque screen center'):
            verify_artwork(self.row, self.path)

    def test_stale_embedded_mask_is_rejected(self):
        self.save()
        _, expected = verify_artwork(self.row, self.path)
        path = self.path.with_name('frame-screen.png')
        save_screen_mask(path, expected)
        verify_screen_mask(path, expected)
        wrong = expected.copy()
        wrong[12, 8] = 0
        save_screen_mask(path, wrong)
        with self.assertRaisesRegex(ValueError, 'Screen mask differs'):
            verify_screen_mask(path, expected)

    def test_16_bit_artwork_and_gpu_channel_order(self):
        self.image = self.image.astype(np.uint16) * 257
        self.image[80, 8] = (65535, 32768, 257, 32768)
        self.save()
        rgba, mask = verify_artwork(self.row, self.path)
        self.assertEqual(rgba.dtype, np.uint8)
        self.assertEqual(int(mask[80, 8]), 127)
        pixels = premultiplied_bgra(rgba[80:81, 7:10])
        self.assertEqual(pixels, bytes([24, 20, 18, 255, 1, 64, 128, 128, 0, 0, 0, 0]))


if __name__ == '__main__':
    unittest.main()
