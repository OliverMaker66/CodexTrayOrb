"""Bake a Border Collie skin over the existing animation banks.

Run after make_transitions.py. Requires Pillow, NumPy and OpenCV.
Embed BorderCollieArt.zip alongside OrbArt.zip when compiling the app.
"""
from bisect import bisect_right
from dataclasses import dataclass
import io
from itertools import combinations
from pathlib import Path
import zipfile

import cv2
import numpy as np
from PIL import Image

from make_transitions import DRAG, DRAG_SCALE, PEEK, drag_source_coordinates, peek_frames, write_atlas


ROOT = Path(__file__).resolve().parent
SIZE, COLS, FRAMES = 256, 13, 91
LOOPS = 7
PAIRS = list(combinations(range(LOOPS), 2))
Y, X = np.indices((SIZE, SIZE), dtype=np.float32)


@dataclass(frozen=True)
class Coat:
    # Landmarks are in the 128 px desktop preview coordinate system.
    brow: tuple | None
    muzzle: tuple | None
    throat: tuple | None
    chest: tuple | None
    tail: tuple
    paws: int | tuple = 107


STAND = Coat((46, 27), (22, 56), (33, 59), (47, 88), (115, 53))
STAND_ALT = Coat((44, 27), (21, 56), (32, 59), (45, 87), (113, 53), 106)
# Trace the white blaze and muzzle as one patch on the standing face. The
# inward curve around the end of the muzzle leaves the nose charcoal.
FACE_OUTLINE = (
    (42, 26.5), (50, 26.5), (48.8, 29.3), (47.7, 32), (47, 36.5),
    (46.5, 41.5), (46.5, 48.5), (49.2, 50.1), (51.2, 52.8),
    (52.1, 59), (52.4, 68.5), (54, 74.5), (51, 78),
    (38, 78), (28, 73), (25, 66), (20.8, 63.8), (22.7, 61.3),
    (23.4, 58), (23.1, 54.5), (22, 51.7), (20, 49),
    (22.2, 46.4), (24.8, 43.2), (28, 43.8), (31.5, 45.8),
    (36.2, 46.7), (40.8, 46.1), (43.2, 44.5), (44, 40),
    (44, 35.5), (43.3, 31.8),
)
SNIFF = Coat((31, 57), (23, 89), (32, 87), (59, 78), (109, 29), 98)
WAIT = Coat((47, 49), (27, 68), (36, 71), (47, 98), (98, 73), 113)
HANG = Coat((60, 21), (40, 38), (45, 45), (55, 70), (104, 65),
            ((42, 78), (49, 86), (56, 106), (74, 111)))
RUN = {
    0: Coat((34, 30), (12, 58), (23, 59), (48, 72), (121, 65),
            ((17, 82), (25, 90), (102, 77), (110, 85), (115, 76))),
    2: Coat((32, 37), (10, 67), (20, 68), (48, 82), (120, 54),
            ((19, 96), (33, 103), (109, 79), (105, 84))),
    4: Coat((32, 50), (10, 77), (22, 79), (52, 92), (119, 50),
            ((47, 105), (65, 106), (80, 99), (86, 91))),
    6: Coat((33, 43), (14, 71), (25, 73), (52, 87), (118, 67),
            ((46, 99), (61, 100), (67, 106), (78, 102))),
    8: Coat((34, 37), (14, 66), (25, 67), (52, 81), (117, 77),
            ((42, 92), (48, 94), (96, 105), (112, 101))),
    10: Coat((33, 34), (12, 62), (22, 65), (47, 78), (122, 60),
             ((12, 84), (19, 91), (110, 87), (111, 78))),
    12: Coat((32, 44), (10, 72), (22, 74), (48, 88), (119, 52),
             ((33, 106), (50, 105), (81, 93), (88, 90))),
    14: Coat((31, 49), (11, 79), (22, 79), (49, 94), (120, 53),
             ((43, 99), (48, 105), (67, 105), (74, 99))),
    16: Coat((34, 40), (14, 69), (26, 71), (52, 84), (121, 73),
             ((39, 95), (50, 99), (90, 106), (102, 102))),
}
RUN[18] = RUN[0]


def rear(throat, chest, tail):
    return Coat(None, None, throat, chest, tail)


GUIDES = (
    # Shake: the ears and ruff swing through opposite sides of the body.
    {0: STAND, 12: STAND,
     14: Coat((34, 28), (18, 55), (31, 57), (46, 88), (106, 56)),
     16: Coat((37, 33), (18, 55), (33, 59), (52, 89), (109, 64)),
     20: Coat((45, 36), (18, 53), (31, 61), (55, 91), (99, 55)),
     24: Coat((37, 33), (18, 55), (33, 59), (52, 89), (109, 64)),
     29: Coat((43, 34), (18, 53), (32, 61), (51, 89), (98, 53)),
     33: Coat((36, 33), (17, 53), (31, 60), (48, 88), (107, 55)),
     39: Coat((38, 34), (17, 55), (30, 61), (51, 88), (108, 65)),
     48: Coat((37, 33), (18, 55), (33, 59), (52, 89), (109, 64)),
     55: Coat((38, 34), (17, 55), (30, 61), (51, 88), (108, 65)),
     58: Coat((38, 32), (16, 53), (30, 60), (49, 89), (104, 58)),
     61: Coat((43, 34), (18, 53), (32, 61), (51, 89), (98, 53)),
     65: Coat((44, 27), (19, 55), (31, 59), (45, 87), (110, 51)),
     70: STAND_ALT, 90: STAND_ALT},
    # Tail chase: when turned away, only the back of the white collar is visible.
    {0: STAND_ALT, 14: STAND_ALT,
     17: Coat((44, 37), (27, 63), (35, 68), (46, 90), (112, 53)),
     20: Coat((57, 44), (67, 73), (57, 71), (53, 92), (92, 58)),
     24: rear((78, 49), (78, 72), (45, 51)),
     32: Coat((46, 44), (58, 70), (49, 71), (49, 92), (98, 55)),
     37: rear((78, 49), (78, 72), (45, 51)),
     40: rear((84, 52), (83, 75), (16, 49)),
     46: Coat((57, 44), (67, 73), (57, 71), (53, 92), (92, 58)),
     48: Coat((87, 48), (105, 71), (94, 72), (72, 94), (34, 65)),
     52: rear((83, 50), (83, 72), (17, 49)),
     56: Coat((27, 46), (15, 71), (30, 72), (52, 91), (94, 51)),
     60: Coat((68, 43), (92, 73), (77, 72), (66, 92), (37, 70)),
     64: rear((76, 48), (75, 70), (32, 50)),
     68: Coat((29, 50), (20, 72), (32, 75), (53, 92), (88, 54)),
     72: Coat((57, 44), (67, 73), (57, 71), (53, 92), (92, 58)),
     78: rear((83, 50), (83, 72), (17, 49)),
     84: Coat((42, 34), (21, 60), (32, 64), (47, 91), (104, 46)),
     86: STAND_ALT, 90: STAND_ALT},
    {0: SNIFF, 90: SNIFF},
    RUN,
    # Alert jump: use individual sock positions until the paws reach the floor.
    {0: WAIT, 36: WAIT,
     40: Coat((42, 65), (25, 85), (37, 88), (56, 104), (104, 78), 113),
     43: Coat((54, 37), (37, 56), (44, 63), (58, 93), (102, 109), 113),
     46: Coat((60, 20), (40, 37), (45, 45), (56, 70), (106, 79),
              ((44, 76), (50, 82), (60, 108), (76, 109))),
     50: Coat((58, 38), (37, 58), (44, 63), (57, 89), (100, 83), 111),
     54: Coat((56, 40), (36, 56), (44, 63), (56, 92), (102, 108), 112),
     58: Coat((60, 20), (40, 37), (45, 45), (56, 70), (106, 79),
              ((44, 76), (50, 82), (60, 108), (76, 109))),
     60: HANG,
     64: Coat((53, 55), (34, 73), (41, 76), (54, 101), (102, 100), 113),
     69: Coat((60, 25), (39, 42), (46, 48), (57, 74), (102, 93),
              ((44, 82), (51, 87), (60, 111), (76, 113))),
     70: Coat((60, 20), (40, 37), (45, 45), (56, 70), (106, 79),
              ((44, 76), (50, 82), (60, 108), (76, 109))),
     72: HANG,
     74: Coat((58, 39), (38, 54), (44, 61), (56, 87), (95, 83), 112),
     76: Coat((53, 55), (34, 71), (43, 77), (55, 102), (102, 103), 113),
     78: Coat((47, 51), (27, 69), (39, 74), (53, 101), (101, 103), 113),
     80: Coat((46, 49), (26, 68), (36, 72), (48, 98), (104, 80), 113),
     84: WAIT, 90: WAIT},
    {0: STAND},
    {0: HANG,
     15: Coat((60, 17), (40, 35), (46, 42), (56, 68), (106, 71),
              ((42, 76), (49, 84), (56, 103), (74, 108))),
     30: Coat((60, 20), (40, 37), (45, 44), (55, 70), (106, 78),
              ((42, 77), (49, 87), (56, 105), (74, 110))),
     46: Coat((60, 17), (40, 35), (46, 42), (56, 68), (106, 71),
              ((42, 76), (49, 84), (56, 103), (74, 108))),
     63: HANG},
)


def patch(mask, start, end, outline):
    """Place an outline measured along and across the local body axis."""
    start, end = np.asarray(start), np.asarray(end)
    axis = end - start
    across = np.array((axis[1], -axis[0])) / np.linalg.norm(axis)
    coordinates = [2 * (start + position * axis + width * across) for position, width in outline]
    cv2.fillPoly(mask, [np.rint(coordinates).astype('int32')], 1)


def oval(mask, point, width, height):
    center = tuple(round(2 * coord) for coord in point)
    cv2.ellipse(mask, center, (2 * width, 2 * height), 0, 0, 360, 1, -1)


def face_marking(mask, coat):
    # Transfer the traced patch using the brow-to-muzzle axis of each pose.
    dx, dy = np.subtract(STAND.muzzle, STAND.brow)
    length = np.hypot(dx, dy)
    facing = 1 if coat.muzzle[0] < coat.brow[0] else -1
    outline = []
    for x, y in FACE_OUTLINE:
        x -= STAND.brow[0]
        y -= STAND.brow[1]
        outline.append(((x * dx + y * dy) / length**2, facing * (x * dy - y * dx) / length))
    patch(mask, coat.brow, coat.muzzle, outline)


def fields(coat, *, drag=False):
    face, ruff, tail, paws = np.zeros((4, SIZE, SIZE), dtype='uint8')
    if coat.brow is not None:
        face_marking(face, coat)
    patch(ruff, coat.throat, coat.chest, [
        (-.05, -7), (-.07, -2), (.03, 4.5), (.18, 9), (.40, 13), (.61, 13.3),
        (.72, 11.8), (.70, 9.7), (.86, 10), (.83, 7.4), (1.01, 6),
        (.98, 3.7), (1.12, 0), (1.04, -3), (1.14, -6), (1.0, -8),
        (.99, -12), (.82, -15), (.53, -16), (.17, -13), (.025, -10),
    ])
    oval(tail, coat.tail, 10, 9)
    if isinstance(coat.paws, int):
        paws[2 * coat.paws:] = 1
    else:
        for point in coat.paws:
            oval(paws, point, 5, 5)
    masks = (face, ruff, tail, paws)
    distances = np.stack([
        cv2.distanceTransform(mask, cv2.DIST_L2, 5)
        - cv2.distanceTransform(1 - mask, cv2.DIST_L2, 5)
        if mask.any() else np.full(mask.shape, -24, dtype='float32')
        for mask in masks
    ]).clip(-24, 24)
    if drag:
        x, y = drag_source_coordinates(X, Y)
        distances = np.stack([cv2.remap(region, x, y, cv2.INTER_LINEAR,
                                       borderMode=cv2.BORDER_CONSTANT, borderValue=-24)
                              for region in distances]) * DRAG_SCALE
    return distances


def appearance(tile):
    lum, alpha = tile.astype('float32').transpose(2, 0, 1)
    return np.uint8(220 + (lum - 220) * alpha / 255)


class CoatFlow:
    def __init__(self):
        self.flow = cv2.DISOpticalFlow_create(cv2.DISOPTICAL_FLOW_PRESET_MEDIUM)

    def conform(self, dest, source, regions):
        if np.array_equal(dest, source):
            return regions
        flow = self.flow.calc(dest, source, None)
        x = X + flow[:, :, 0]
        y = Y + flow[:, :, 1]
        return np.stack([cv2.remap(region, x, y, cv2.INTER_LINEAR,
                                   borderMode=cv2.BORDER_CONSTANT, borderValue=-24)
                         for region in regions])

    def between(self, dest, left, right, amount):
        first = self.conform(dest, *left)
        if amount == 0:
            return first
        last = self.conform(dest, *right)
        return first * (1 - amount) + last * amount


def paint(tile, regions):
    lum, alpha = tile.transpose(2, 0, 1)
    # Preserve the eyes, eyelids and pupils when a marking passes nearby.
    contours, _ = cv2.findContours(np.uint8((lum > 105) & (alpha > 127)),
                                    cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    eyes = np.zeros_like(alpha)
    cv2.drawContours(eyes, contours, -1, 1, cv2.FILLED)
    eyes = cv2.GaussianBlur(cv2.dilate(eyes, np.ones((5, 5), 'uint8')).astype('float32'),
                           (5, 5), .8)
    fur = np.clip(.5 + regions.max(axis=0) * .47, 0, 1) * (1 - eyes)
    # The original soft floor shadow has no fur color.
    fur *= np.clip((lum.astype('float32') - 2) / 16, 0, 1)
    black = np.subtract.outer(lum.astype('float32'), [3, -1, -6]).clip(0, 255)
    white = np.array((244, 243, 235))
    color = black + (white - black) * fur[:, :, None]
    return np.dstack((np.rint(color).astype('uint8'), alpha))


def read_bank(archive, bank, count):
    with Image.open(io.BytesIO(archive.read(f'dog-{bank}.png'))) as image:
        sheet = np.asarray(image.convert('LA'))
    return [sheet[y:y + SIZE, x:x + SIZE]
            for y, x in ((i // COLS * SIZE, i % COLS * SIZE) for i in range(count))]


def write_bank(archive, bank, tiles, regions):
    atlas = Image.new('RGBA', (COLS * SIZE, ((len(tiles) + COLS - 1) // COLS) * SIZE))
    for i, (tile, coat) in enumerate(zip(tiles, regions, strict=True)):
        atlas.paste(Image.fromarray(paint(tile, coat)), (i % COLS * SIZE, i // COLS * SIZE))
    encoded = io.BytesIO()
    atlas.save(encoded, 'PNG')
    archive.writestr(f'dog-{bank}.png', encoded.getvalue())


def loop_coats(flow, tiles, guides, period, *, drag=False):
    keys = sorted(guides)
    if len(keys) == 1:
        # Hover moves an ear and the pupils, leaving all coat landmarks fixed.
        yield from [fields(guides[keys[0]])] * len(tiles)
        return
    sources = {i: (appearance(tiles[i]), fields(guides[i], drag=drag)) for i in keys}
    for index, tile in enumerate(tiles):
        phase = index % period
        upper = bisect_right(keys, phase)
        left = keys[upper - 1]
        right = keys[min(upper, len(keys) - 1)]
        amount = (phase - left) / (right - left) if right > left else 0
        yield flow.between(appearance(tile), sources[left], sources[right], amount)


def write_skin():
    cv2.setNumThreads(2)
    flow = CoatFlow()
    name = ROOT / 'BorderCollieArt.zip'
    temporary = name.with_suffix('.tmp')
    try:
        with zipfile.ZipFile(ROOT / 'OrbArt.zip') as original, zipfile.ZipFile(temporary, 'w') as skin:
            sweep = original.read('transition-routes.bin')[LOOPS * FRAMES:]
            entries = {}
            run_exit = {}
            for bank, guides in enumerate(GUIDES):
                tiles = read_bank(original, bank, FRAMES)
                # The run repeats every 18 frames. The interaction banks end
                # on their entry drawings and hold that pose.
                period = 18 if bank == 3 else FRAMES
                coats = list(loop_coats(flow, tiles, guides, period, drag=bank == DRAG))
                entries[bank] = (appearance(tiles[0]), coats[0])
                if bank == 3:
                    run_exit = {i: (appearance(tiles[i]), coats[i]) for i in (88, 89)}
                write_bank(skin, bank, tiles, coats)

            for offset, ((a, b), length) in enumerate(zip(PAIRS, sweep, strict=True)):
                bank = LOOPS + offset
                tiles = read_bank(original, bank, length)
                left = run_exit[88] if a == 3 else entries[a]
                right = run_exit[88] if b == 3 else entries[b]
                start, end = (2 if a == 3 else 0), (length - 2 if b == 3 else length)
                coats = [flow.between(appearance(tile), left, right, (i - start + 1) / (end - start + 1))
                         for i, tile in enumerate(tiles[start:end], start)]
                if a == 3:
                    coats = [run_exit[i][1] for i in (89, 88)] + coats
                if b == 3:
                    coats += [run_exit[i][1] for i in (88, 89)]
                write_bank(skin, bank, tiles, coats)

            for dog in (0, 1):
                bank = LOOPS + len(PAIRS) + dog
                tiles = read_bank(original, bank, 81)
                gaze = [Image.fromarray(paint(tile, entries[dog][1])) for tile in tiles]
                write_atlas(skin, bank, gaze)
                if dog == 0:
                    write_atlas(skin, PEEK, list(peek_frames(gaze)))
        temporary.replace(name)
    finally:
        temporary.unlink(missing_ok=True)


if __name__ == '__main__':
    write_skin()
