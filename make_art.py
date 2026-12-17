"""Create desktop-resolution animations from the five full-body Barkley animations.

Usage: python make_art.py path/to/reference.gif
Reference: https://www.pinterest.com/pin/1101341283902500098/
"""
import io
import sys
import zipfile
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parent
# Fixed viewports across the loop preserve running, jumping and the floor contact.
BOXES = [(170, 247, 520, 577), (755, 246, 1109, 579), (1350, 306, 1716, 576),
         (114, 871, 490, 1167), (771, 735, 1147, 1169)]
MASTER = 256
COLUMNS = 13
R = Image.Resampling.LANCZOS


def extract(rgb):
    # The matte-facing edge is black fur blended onto yellow. Keep the fur
    # colour and recover its coverage; the neutral palette entries are eyes/fur.
    rgb = rgb.convert('RGB')
    alpha, grey = [0]*256, [0]*256
    for _, (r, g, b) in rgb.getcolors(256):
        if (r, g, b) == (254, 196, 38):
            continue
        if (r, g, b) == (234, 172, 37):
            alpha[r], grey[r] = 66, 0
            continue
        if r-b > 12:
            grey[r] = 24
            alpha[r] = min(255, max(0, round(255*(254-r)/(254-24))))
        else:
            grey[r], alpha[r] = r, 255
    channel = rgb.getchannel('R')
    luminance = channel.point(grey)
    return Image.merge('RGBA', (luminance, luminance, luminance, channel.point(alpha)))


def render(patch, dog):
    cut = extract(patch)
    # The running viewport already includes clearance for the widest stride.
    # Use its whole width to match the other dog's scale without cropping paws.
    scale = (MASTER if dog == 3 else MASTER-10)/max(cut.size)
    dims = tuple(round(x*scale) for x in cut.size)
    xy = tuple((MASTER-n)//2 for n in dims)
    body = Image.new('RGBA', (MASTER, MASTER))
    body.paste(cut.resize(dims, R), xy)
    if dog in (2,3):
        return body.transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    return body


def main():
    src = Image.open(sys.argv[1])
    if src.size != (1920, 1280) or src.n_frames != 91:
        raise ValueError('Expected the original 1920 x 1280, 91-frame Barkley GIF')
    count = src.n_frames
    rows = (count+COLUMNS-1)//COLUMNS
    sheets = [Image.new('LA', (COLUMNS*MASTER, rows*MASTER)) for _ in BOXES]
    previews = []
    font = ImageFont.truetype('C:/Windows/Fonts/msyh.ttc', 14)
    labels = ['空闲 · 抖身', '空闲 · 追尾巴', '单任务 · 嗅闻', '多任务 · 奔跑', '待处理 · 跳起']
    base = Image.new('RGB', (550, 113), '#eeeeee')
    pen = ImageDraw.Draw(base)
    for j,label in enumerate(labels):
        pen.text((55+110*j,94),label,fill='#333333',anchor='mm',font=font)
    for f in range(count):
        src.seek(f)
        ref = src.convert('RGB')
        preview = base.copy()
        for j, box in enumerate(BOXES):
            dog = render(ref.crop(box),j)
            sheets[j].paste(dog.convert('LA'), ((f%COLUMNS)*MASTER, (f//COLUMNS)*MASTER))
            im = dog.resize((77,77), R)
            preview.paste(im, (17+110*j,3), im)
            if (f,j)==(0,0):
                dog.save(ROOT/'Orb.ico',sizes=[(s,s) for s in (16,24,32,48,64,128,256)])
        previews.append(preview.convert('L').convert('P'))
    with zipfile.ZipFile(ROOT/'OrbArt.zip','w',compression=zipfile.ZIP_DEFLATED) as pack:
        for j,sheet in enumerate(sheets):
            buf = io.BytesIO()
            sheet.save(buf,format='PNG',compress_level=4)
            pack.writestr(f'dog-{j}.png',buf.getvalue())
    previews[0].save(ROOT/'状态预览.gif',save_all=True,append_images=previews[1:],
                     duration=40,disposal=1,loop=0,optimize=False)


if __name__=='__main__':
    main()
    from make_transitions import write_transitions
    write_transitions()
