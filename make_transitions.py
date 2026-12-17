"""Bake the ImageGen acting poses into reversible transitions for the desktop pet.

Requires Pillow, NumPy and OpenCV. Run after creating OrbArt.zip with make_art.py.
"""
import heapq
import io
import itertools
import math
import os
from pathlib import Path
import zipfile

import cv2
import numpy as np
from PIL import Image

ROOT = Path(__file__).resolve().parent
TILE = 256
FRAMES = 91
HOVER = 5
DRAG = 6
DRAG_SCALE = 1.16
PAIRS = list(itertools.combinations(range(7), 2))
PEEK = 7 + len(PAIRS) + 2
Y, X = np.indices((TILE, TILE), dtype=np.float32)


def remap(image, x, y, border=0):
    return cv2.remap(image, x.astype('f'), y.astype('f'), cv2.INTER_LINEAR,
                     borderMode=cv2.BORDER_CONSTANT, borderValue=border)


def components(mask):
    _, labels, stats, _ = cv2.connectedComponentsWithStats(mask.astype('uint8'))
    return [(tuple(map(int, s[:4])), int(s[4]), labels == i)
            for i, s in enumerate(stats[1:], 1)]


def body_geometry(mask):
    yy, xx = np.nonzero(mask)
    return len(xx), xx.mean(), yy.max(), (xx.min(), yy.min(), xx.max(), yy.max())


def read_generated(path):
    sheet = Image.open(path).convert('RGBA')
    w, h = sheet.size
    out = []
    for row, col in itertools.product(range(3), range(4)):
        cell = sheet.crop((col*w//4, row*h//3, (col+1)*w//4, (row+1)*h//3))
        if cell.getchannel('A').getextrema() != (0, 255):
            raise ValueError('Transition sheet needs genuine transparency')
        pix = np.asarray(cell)
        box, area, _ = max(components(pix[:,:,3] > 100), key=lambda obj: obj[1])
        x,y,bw,bh = box
        if area < 6000 or min(x,y,cell.width-x-bw,cell.height-y-bh) < 1:
            raise ValueError('Generated pose is clipped or missing')
        crop = cell.crop((x-1,y-1,x+bw+1,y+bh+1)).convert('LA')
        # Keep generated eyes and pose, but match the original flat charcoal fur.
        lum, alpha = crop.split()
        lum = lum.point(lambda v: 24 if v < 39 else min(255, round(24+(v-39)*231/211)))
        out.append(Image.merge('LA',(lum,alpha)))
    return out


def sdf(mask):
    m = mask.astype('uint8')
    d = cv2.distanceTransform(m,cv2.DIST_L2,5) - cv2.distanceTransform(1-m,cv2.DIST_L2,5)
    return d - .5*np.sign(d)


class Pose:
    def __init__(self, tile):
        self.tile = tile
        lum, alpha = np.asarray(tile.convert('LA')).transpose(2,0,1)
        self.mask = alpha > 127
        self.area, self.cx, self.foot, (l,t,r,b) = body_geometry(self.mask)
        whites = sorted(components((lum>125) & (alpha>127)),key=lambda o:-o[1])[:2]
        if len(whites) != 2:
            raise ValueError('A transition key must show both eyes')
        self.eyes = []
        for (ex,ey,ew,eh),_,_ in sorted(whites,key=lambda o:o[0][0]):
            x0,y0,x1,y1=ex-2,ey-2,ex+ew+2,ey+eh+2
            patch = np.clip((lum[y0:y1,x0:x1].astype('f')-24)/231,0,1)
            patch *= alpha[y0:y1,x0:x1]/255
            self.eyes.append((np.array([x0,y0,x1,y1],dtype='f'),patch))
        center = np.mean([((a[0]+a[2]-1)/2,(a[1]+a[3]-1)/2) for a,_ in self.eyes],axis=0)
        self.kx = np.array([-512,l,center[0],r,768],dtype='f')
        self.ky = np.array([-512,t,center[1],b,768],dtype='f')
        self.distance = sdf(self.mask)
        self.light = np.uint8(np.clip(226-alpha.astype('f')*(226-lum.astype('f'))/255,0,255))


def shadow_geometry(tile):
    lum,a = np.asarray(tile).transpose(2,0,1)
    mask = (a>35)&(a<95)&(lum<7)
    y = int(np.argmax(mask.sum(axis=1)))
    ys,xs = np.nonzero(mask & (abs(Y-y)<7))
    return np.array([(xs.min()+xs.max())/2, (ys.min()+ys.max())/2,
                     (xs.max()-xs.min()+1)/2, max(2,(ys.max()-ys.min()+1)/2), 1],dtype='f')


def fit_generated(generated, first, last, u):
    a = np.asarray(generated.getchannel('A'))>127
    area, cx, foot, _ = body_geometry(a)
    scale = min(math.sqrt(((1-u)*first.area+u*last.area)/area),
                243/generated.width, 240/generated.height)
    dims = tuple(max(1,round(v*scale)) for v in generated.size)
    x = round((1-u)*first.cx + u*last.cx - cx*scale)
    y = round((1-u)*first.foot + u*last.foot - foot*scale)
    x = max(3,min(TILE-dims[0]-3,x)); y = max(3,min(TILE-dims[1]-3,y))
    out = Image.new('LA',(TILE,TILE))
    out.paste(generated.resize(dims,Image.Resampling.LANCZOS),(x,y))
    return Pose(out)


def coordmaps(srcx,srcy,dstx,dsty):
    # Inverse piecewise-affine registration pins the head, feet and body extent.
    x = np.interp(np.arange(TILE),dstx,srcx).astype('f')
    y = np.interp(np.arange(TILE),dsty,srcy).astype('f')
    return np.meshgrid(x,y)


def eye_layer(first,last,t):
    layer=np.zeros((TILE,TILE),'f')
    for (a,pa),(b,pb) in zip(first.eyes,last.eyes):
        x,y,x1,y1=np.rint((1-t)*a+t*b).astype(int)
        size=(x1-x,y1-y)
        left=cv2.resize(pa,size,interpolation=cv2.INTER_LINEAR)
        right=cv2.resize(pb,size,interpolation=cv2.INTER_LINEAR)
        h,w=left.shape
        yy,xx=np.indices((h,w),dtype='f')
        inside=((xx-(w-1)/2)/max(1,(w-4)/2))**2+((yy-(h-1)/2)/max(1,(h-4)/2))**2 < .97
        def pupil_knots(patch):
            dark=(1-patch)*inside
            weight=max(.001,dark.sum())
            return np.array([0,(xx*dark).sum()/weight,w-1]),np.array([0,(yy*dark).sum()/weight,h-1])
        ax,ay=pupil_knots(left); bx,by=pupil_knots(right)
        mx=(1-t)*ax+t*bx; my=(1-t)*ay+t*by
        def distance(patch,kx,ky):
            gx,gy=np.meshgrid(np.interp(np.arange(w),mx,kx),np.interp(np.arange(h),my,ky))
            return remap(sdf(patch>.45),gx,gy,-15)
        val=np.clip(.5+(1-t)*distance(left,ax,ay)+t*distance(right,bx,by),0,1)
        layer[y:y1,x:x1]=np.maximum(layer[y:y1,x:x1],val)
    return layer


def draw_pose(alpha,eye,shadow):
    cx,cy,rx,ry,opacity=shadow
    oval=np.sqrt(((X-cx)/rx)**2+((Y-cy)/ry)**2)
    shade=(.255*opacity)*np.clip((1-oval)*ry+.5,0,1)
    combined=alpha+(1-alpha)*shade
    lum=np.divide((24+231*eye)*alpha,combined,out=np.zeros_like(combined),where=combined>.001)
    data=np.stack((np.clip(lum,0,255),255*combined),axis=-1)
    return Image.fromarray(np.uint8(np.rint(data)),'LA')


def between(a,b,steps,shadow_a,shadow_b):
    mx=(a.kx+b.kx)/2; my=(a.ky+b.ky)/2
    ax,ay=coordmaps(a.kx,a.ky,mx,my); bx,by=coordmaps(b.kx,b.ky,mx,my)
    da=remap(a.distance,ax,ay,-256); db=remap(b.distance,bx,by,-256)
    la=remap(a.light,ax,ay,226); lb=remap(b.light,bx,by,226)
    # Residual flow after registration moves paws and ears; a distance field
    # keeps one solid silhouette even when limbs appear from behind the body.
    flow=cv2.DISOpticalFlow_create(cv2.DISOPTICAL_FLOW_PRESET_MEDIUM)
    def residual(left,right):
        v=cv2.GaussianBlur(flow.calc(left,right,None),(0,0),4)
        return v*np.minimum(1.,12/np.maximum(.001,np.linalg.norm(v,axis=2)))[:,:,None]
    ab=residual(la,lb); ba=residual(lb,la)
    for i in range(1,steps+1):
        t=i/steps
        tx=(1-t)*a.kx+t*b.kx; ty=(1-t)*a.ky+t*b.ky
        x,y=coordmaps(mx,my,tx,ty)
        fa=remap(ab,x,y); fb=remap(ba,x,y)
        ad=remap(da,x-t*fa[:,:,0],y-t*fa[:,:,1],-256)
        bd=remap(db,x-(1-t)*fb[:,:,0],y-(1-t)*fb[:,:,1],-256)
        field=cv2.GaussianBlur((1-t)*ad+t*bd,(0,0),.7)
        alpha=np.clip(.5+field,0,1)
        # Remove detached crumbs when a far-side paw becomes occluded.
        pieces=components(alpha>.45)
        if len(pieces)>1:
            main=max(pieces,key=lambda c:c[1])[2].astype('uint8')
            alpha*=cv2.dilate(main,np.ones((5,5),'uint8'))
        yield draw_pose(alpha,eye_layer(a,b,t),(1-t)*shadow_a+t*shadow_b)


def bridge(a,b,generated):
    first,last=Pose(a[1]),Pose(b[1])
    def family(index):
        return 'S' if index==2 else ('R' if index==3 else 'L')
    # All entries now face left. Lower or lift the muzzle and gather the paws
    # directly, using the left-facing copies of the side-view action drawings.
    lookup={('L','S'):[2,3],('S','R'):[5,9],('R','L'):[9,2]}
    ends=(family(a[0]),family(b[0]))
    indices=lookup.get(ends,lookup.get(ends[::-1],[])[::-1])
    keys=[first]
    for i,k in enumerate(indices,1):
        art=generated[k].transpose(Image.Transpose.FLIP_LEFT_RIGHT)
        keys.append(fit_generated(art,first,last,i/(len(indices)+1)))
    keys.append(last)
    sa=shadow_geometry(a[1])
    sb=sa.copy() if b[0]==DRAG else shadow_geometry(b[1])
    if b[0]==DRAG: sb[-1]=0
    frames=[]
    for i,(left,right) in enumerate(zip(keys,keys[1:])):
        u=i/(len(keys)-1); v=(i+1)/(len(keys)-1)
        # Keep each acting key. Use extra drawings only for a larger pose change.
        movement=np.mean(left.mask!=right.mask)
        minimum=(5 if max(a[0],b[0])>=5 else 2) if len(keys)==2 else 1
        steps=max(minimum,min(4,round(1+10*movement)))
        frames.extend(between(left,right,steps,(1-u)*sa+u*sb,(1-v)*sa+v*sb))
    return frames[:-1] # exact endpoints live in the original animation banks


def recovery(frames):
    # Find short routes through the existing sequence back to its entry pose.
    # A non-adjacent shortcut is allowed only between visually close drawings.
    desc=[]
    for f in frames:
        a=np.asarray(f).astype('f')/255
        m=np.stack((a[:,:,1],np.minimum(1,1.8*a[:,:,0]*a[:,:,1])),axis=-1)
        desc.append(cv2.resize(m,(48,48),interpolation=cv2.INTER_AREA).ravel())
    desc=np.array(desc); distances=np.array([np.abs(desc-f).mean(axis=1) for f in desc])
    natural=distances[np.arange(FRAMES),(np.arange(FRAMES)+1)%FRAMES]
    bound=float(np.clip(np.percentile(natural,80)*1.15,.018,.048))
    best=[float('inf')]*FRAMES; best[0]=0
    parents=[0]*FRAMES; queue=[(0.,0)]
    while queue:
        cost,i=heapq.heappop(queue)
        if cost>best[i]:continue
        for j,d in enumerate(distances[i]):
            adjacent=(i-j)%FRAMES in (1,FRAMES-1)
            if i==j or (not adjacent and d>bound):continue
            price=cost+1+.65*(float(d)/bound)**2
            if price<best[j]:
                best[j]=price; parents[j]=i; heapq.heappush(queue,(price,j))
    return parents


def hover_clip(standing):
    def ease(value):
        t = np.clip(value, 0, 1)
        return t*t*(3-2*t)

    original = np.asarray(standing)
    eyes = Pose(standing).eyes
    # Isolate the upright ear above its root. The rest of the silhouette
    # stays exactly on the standing drawing, including the snout and neck.
    ear = ease((65-Y)/33) * ease((27-abs(X-112))/14)
    frames = [standing]
    for i in range(1,28):
        perk = ease(i/6) * (1-ease((i-10)/12))
        glance = ease(i/6) * (1-ease((i-16)/12))
        lift = ear * perk
        pixels = remap(original, X+2*lift, Y+7*lift)
        draw_gaze(pixels, eyes, -glance, -3*glance, min(1, 4*glance))
        frames.append(Image.fromarray(pixels,'LA'))
    return frames + [standing]*(FRAMES-len(frames))


def interaction_timeline(keys,timeline):
    poses=[Pose(key) for key in keys]
    shades=[shadow_geometry(key) for key in keys]
    frames=[keys[0]]
    for (start,a),(end,b) in zip(timeline,timeline[1:]):
        tweens=[keys[a]]+list(between(poses[a],poses[b],8,shades[a],shades[b]))
        tweens[-1]=keys[b]
        for j in range(1,end-start+1):
            t=j/(end-start)
            frames.append(tweens[round(8*t*t*(3-2*t))])
    return frames+[keys[0]]*(FRAMES-len(frames))


def drag_source_coordinates(x,y):
    """Map the enlarged hanging pose back to its original drawing."""
    return TILE/2+(x-TILE/2)/DRAG_SCALE, (y+11)/DRAG_SCALE


def drag_clip(keys):
    originals=interaction_timeline(keys,[(0,0),(15,1),(30,2),(46,1),(63,0)])
    x,y=drag_source_coordinates(X,Y)
    frames=[]
    for original in originals:
        pixels=np.asarray(original)
        _,cy,_,ry,_=shadow_geometry(original)
        split=math.floor(cy-ry)-2
        # Keep only the enlarged hanging silhouette while the dog is held.
        frames.append(Image.fromarray(remap(pixels[:split],x,y),'LA'))
    return frames


def draw_gaze(pixels,eyes,dx,dy,weight=1):
    radius=max(4,math.hypot(dx,dy))
    for box,_ in eyes:
        x,y,r,b=box.astype(int)
        yy,xx=np.indices((b-y,r-x),dtype='f')
        cx,cy=(r-x-1)/2,(b-y-1)/2
        rx,ry=cx-1.5,cy-1.5
        def oval(px,py,ax,ay):
            return np.clip(.5+(1-np.sqrt(((xx-px)/ax)**2+((yy-py)/ay)**2))*min(ax,ay),0,1)
        sclera=oval(cx,cy,rx,ry)
        pupil=oval(cx+dx/radius*rx*.40,cy+dy/radius*ry*.40,rx*.52,ry*.53)
        light=pixels[y:b,x:r,0]
        light[:]=np.rint(light*(1-weight)+(24+231*sclera*(1-pupil))*weight)


def gaze_frames(standing):
    # Redraw just the two eye interiors at source resolution.
    eyes=Pose(standing).eyes
    for dy,dx in itertools.product(range(-4,5),repeat=2):
        pixels=np.array(standing)
        draw_gaze(pixels,eyes,dx,dy)
        yield Image.fromarray(pixels,'LA')


def peek_frames(gaze):
    # Use the existing face and tail so both skins keep their own markings.
    tail=gaze[0].crop((202,89,240,127)).transpose(Image.Transpose.FLIP_LEFT_RIGHT)
    for pose in gaze:
        head=pose.crop((22,21,157,121)).resize((162,120),Image.Resampling.LANCZOS)
        tile=Image.new(pose.mode,(TILE,TILE))
        tile.paste(head,(17,TILE-head.height))
        tile.paste(tail,(202,TILE-tail.height))
        yield tile


def write_atlas(archive,bank,frames):
    atlas=Image.new(frames[0].mode,(13*TILE,math.ceil(len(frames)/13)*TILE))
    for i,f in enumerate(frames):
        atlas.paste(f,(i%13*TILE,i//13*TILE))
    buf=io.BytesIO()
    atlas.save(buf,'PNG')
    archive.writestr(f'dog-{bank}.png',buf.getvalue())


def write_transitions():
    cv2.setNumThreads(2)
    path=ROOT/'OrbArt.zip'
    generated=read_generated(ROOT/'transition-poses.png')
    clips=[]; names=[f'dog-{i}.png' for i in range(5)]
    with zipfile.ZipFile(path) as old:
        original=[old.read(n) for n in names]
    for data in original:
        tile=Image.open(io.BytesIO(data)).convert('LA')
        clips.append([tile.crop((i%13*TILE,i//13*TILE,(i%13+1)*TILE,(i//13+1)*TILE)) for i in range(FRAMES)])
    clips.append(hover_clip(clips[0][0]))
    # The selected natural-paws.png is the exact sixtieth-indexed jump frame.
    # Its adjacent original drawings give the hanging dog a small tail swing.
    drag_keys=[clips[4][i] for i in (60,59,58)]
    clips.append(drag_clip(drag_keys))
    routes=bytearray()
    for clip in clips: routes.extend(recovery(clip))
    preview=[]
    temp=path.with_suffix('.new.zip')
    try:
        with zipfile.ZipFile(temp,'w',zipfile.ZIP_DEFLATED) as archive:
            for n,data in zip(names,original):archive.writestr(n,data)
            for k in (HOVER,DRAG):write_atlas(archive,k,clips[k])
            standing_bridges={}
            for k,(a,b) in enumerate(PAIRS,len(clips)):
                start=clips[a][88 if a==3 else 0]
                end=clips[b][88 if b==3 else 0]
                # Hover begins on the exact standing pose. Use the same
                # silhouette transitions in and out of those shared drawings.
                if (a,b)==(0,HOVER): frames=[start]
                elif b==HOVER: frames=standing_bridges[a][::-1]
                elif a==HOVER: frames=standing_bridges[b]
                else:
                    # Join the run at paw contact, then follow the lift-off.
                    frames=bridge((a,start),(b,end),generated)
                    if a==3: frames=clips[3][88:90][::-1]+frames
                    if b==3: frames+=clips[3][88:90]
                    if a==0: standing_bridges[b]=frames
                if not 0<len(frames)<FRAMES:raise ValueError('Bad transition length')
                routes.append(len(frames))
                write_atlas(archive,k,frames)
                if (a,b) in ((0,2),(0,3),(2,3)): preview.append(((a,b),frames))
            for k in (0,1):
                gaze=list(gaze_frames(clips[k][0]))
                write_atlas(archive,PEEK-2+k,gaze)
                if k==0: write_atlas(archive,PEEK,list(peek_frames(gaze)))
            archive.writestr('transition-routes.bin',routes)
        os.replace(temp,path)
    finally:
        if temp.exists():temp.unlink()
    # Preview the actual packed drawings at desktop-pet scale.
    rendered=[]; durations=[]; by_pair=dict(preview)
    for a,b in [(0,2),(2,3),(3,0)]:
        sequence=by_pair.get((a,b)) or by_pair[(b,a)][::-1]
        for f,ms in [(clips[a][0],380)]+[(p,20) for p in sequence]:
            im=f.convert('RGBA').resize((146,146),Image.Resampling.LANCZOS)
            bg=Image.new('RGBA',(178,170),'#eeeeee');bg.alpha_composite(im,(16,12))
            rendered.append(bg.convert('L').convert('P'));durations.append(ms)
    rendered[0].save(ROOT/'动作衔接预览.gif',save_all=True,append_images=rendered[1:],
                     duration=durations,loop=0,optimize=False,disposal=1)


if __name__=='__main__':
    write_transitions()
