"""Small offline mesh authoring helpers. Coordinates are Unity metres, UV origin at top left."""
import gzip
import math
import struct
from pathlib import Path

import numpy as np

ROOT = Path(__file__).resolve().parents[2] / "Assets/Environments/Emberlake"
X, Y, Z = np.eye(3)
WHITE = (1., 1., 1.)
BARK, STONE, PINE, CANVAS = range(4)
TAU = math.tau
R = np.random.default_rng(3751)
rand = R.uniform


def unit(p):
    return p / np.maximum(1.e-9, np.linalg.norm(p, axis=-1, keepdims=True))


def direction(a):
    return np.array([math.sin(a), 0, math.cos(a)])


def tile(material, u, v):
    return ((material % 2) * .5 + .015 + .47*u, (material // 2) * .5 + .015 + .47*v)


class Batch:
    def __init__(self, style, texture, detail="", additive=False):
        self.style, self.texture, self.detail = style, texture, detail
        self.additive = additive
        self.pos, self.uv, self.tri, self.norm = [], [], [], []
        self.color, self.cue = [], []

    def vert(self, p, uv, color=WHITE, cue=(0,0,0,0), normal=Y, film=0):
        index = len(self.pos)
        self.pos.append(p)
        self.uv.append(uv)
        self.color.append((*color,film))
        self.cue.append(cue)
        self.norm.append(normal)
        return index

    def grid(self, cols, rows, vertex):
        first = len(self.pos)
        for j in range(rows+1):
            for i in range(cols+1):
                vertex(i/cols, j/rows)
                if i and j:
                    d = first + j*(cols+1)+i
                    self.tri.extend(((d-cols-2,d-cols-1,d),(d,d-1,d-cols-2)))

    def quad(self, corners, uv, **kw):
        first = len(self.pos)
        for p, t in zip(corners, uv):
            self.vert(p,t,**kw)
        self.tri.extend(((first,first+1,first+2),(first,first+2,first+3)))

    def pack(self):
        # AB show version 2 carries a second texture for the shadow or flow map.
        data = bytearray(struct.pack("<?B",self.additive,self.style))
        for name in (self.texture,self.detail):
            data += bytes([len(name)]) + name.encode("ascii")
        data += struct.pack("<ii",len(self.pos),3*len(self.tri))
        v = np.empty(len(self.pos),dtype=[("p","<3f4"),("c","4u1"),("uv","<2f4"),("q","<4f4")])
        v["p"], v["uv"], v["q"] = self.pos,self.uv,self.cue
        v["c"] = np.rint(255*np.clip(self.color,0,1))
        assert np.isfinite(v["p"]).all() and np.isfinite(v["q"]).all()
        data += v.tobytes() + np.array(self.tri,"<i4").tobytes()
        print(f"  {self.style} {self.texture:16} {len(self.pos):6} vertices {len(self.tri):6} triangles")
        return data


props = Batch(0,"surfaces.png")
ground = Batch(1,"soil.png","shadow.png")
logs = Batch(2,"surfaces.png","flow.png")
sky = Batch(3,"tarn.png")
lake = Batch(4,"tarn.png","flow.png")
forest = Batch(5,"forest.png",additive=True)
flames = Batch(6,"flow.png",additive=True)
sparks = Batch(7,"flow.png",additive=True)
glows = Batch(8,"flow.png",additive=True)
needles = Batch(9,"spruce.png",additive=True)
batches = [props,ground,logs,sky,lake,forest,flames,sparks,glows,needles]


def export():
    output = bytearray(struct.pack("<4si",b"SEA2",len(batches)))
    for b in batches:
        output += b.pack()
    path = ROOT/"Emberlake.abshow"
    path.write_bytes(gzip.compress(output,compresslevel=6,mtime=0))
    print(sum(len(b.tri) for b in batches),"triangles,",path.stat().st_size,"bytes")


def plane(p, a, b, normal, mat=PINE, color=WHITE, nx=1, ny=1, size=(1.,1.), **kw):
    # p is the lower left corner. a and b are full span vectors.
    o = rand(0,1,2)*(1-np.array(size))
    def vertex(u,v):
        props.vert(p+a*u+b*v, tile(mat,o[0]+u*size[0],o[1]+v*size[1]),color,normal=normal,**kw)
    props.grid(nx,ny,vertex)


def box(p, a, b, c, mat=PINE, color=WHITE, steps=2, **kw):
    # p is the centre. Each axis spans a complete edge.
    for u,v,n in ((a,b,c),(a,c,b),(b,c,a)):
        for sign in (1,-1):
            plane(p+(n*sign-u-v)*.5,u,v,unit(n)*sign,mat,color,
                  steps if u is a else 1,1,size=(.86,min(.93,np.linalg.norm(v)*1.7)),**kw)


def rod(start, end, radius, mat=PINE, color=WHITE, n=8, rings=1, tip=None,
        batch=props, caps=True, rough=0, **kw):
    axis = unit(end-start)
    tangent = unit(np.cross(axis,Y if abs(axis[1])<.95 else Z))
    bitangent = np.cross(axis,tangent)
    if tip is None:
        tip = radius
    widths = rand(1-rough,1+rough,n)
    def radial(u):
        return (math.cos(u*TAU)*tangent+math.sin(u*TAU)*bitangent)
    corners = []
    def vertex(u,v):
        d = radial(u)
        r = (radius+(tip-radius)*v)*widths[round(u*n)%n]
        p = start+(end-start)*v+d*r
        coords = (u,v) if mat==BARK else (v,u*min(1,radius*7))
        batch.vert(p,tile(mat,*coords),color,normal=d,**kw)
        if v==0 or v==1:
            corners.append(p)
    batch.grid(n,rings,vertex)
    if caps:
        for k,(pos,normal) in enumerate(((start,-axis),(end,axis))):
            center = batch.vert(pos,tile(PINE,.5,.5),color,normal=normal,**kw)
            for i in range(n+1):
                t=i*TAU/n
                idx=batch.vert(corners[k*(n+1)+i],tile(PINE,.5+.25*math.sin(t),.5+.25*math.cos(t)),
                               color,normal=normal,**kw)
                if i:
                    batch.tri.append((center,idx-1,idx))


def hoop(center, a, b, radius, n=18, span=TAU, **kw):
    last = center+a
    for angle in np.linspace(0,span,n+1)[1:]:
        point = center+a*math.cos(angle)+b*math.sin(angle)
        rod(last,point,radius,n=5,caps=False,**kw)
        last = point


def rock(center, radii, detail=1, color=WHITE, **kw):
    # Uneven cross sections and sheared upper faces avoid a ring of smooth spheres.
    n = (5,8,12)[detail]
    rows = (2,4,7)[detail]
    a = rand(0,TAU)
    exponent = rand(.52,.97)
    shear = rand(-.27,.27,3) * (1,0,1)
    widths = rand(.76,1.17,n)
    def vertex(u,v):
        i = round(u*n)%n
        phi = (v-.5)*math.pi
        d = direction(a+u*TAU)
        ring = max(.004,math.cos(phi))**exponent
        h = math.copysign(abs(math.sin(phi))**exponent,phi)
        dx = d*ring*widths[i] + Y*h
        wave = .08*math.sin((i+2)*(round(v*rows)+3))*ring
        p = center+(dx*(1+wave)+shear*h)*radii
        normal = unit((d*ring**2 + Y*h*abs(h) - shear*.4)/radii)
        props.vert(p,tile(STONE,u,v),color,normal=normal,**kw)
    props.grid(n,rows,vertex)
