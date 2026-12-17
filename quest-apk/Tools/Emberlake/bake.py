"""Bake fixed shadows and separate fire/lantern/sky visibility for the campsite."""
import math

import numpy as np
from PIL import Image
from scipy.ndimage import gaussian_filter, map_coordinates
from embreex import rtcore_scene
from embreex.mesh_construction import TriangleMesh

from mesh import ROOT, Y, X, Z, props, logs, unit


def flow_map():
    rng = np.random.default_rng(714)
    size = 512
    coords = np.indices((size,size))/size
    data = []
    for channel in range(3):
        noise = np.zeros((size,size))
        for scale,weight in [(4,1.),(8,.63),(16,.36),(32,.22),(64,.13),(128,.066)]:
            cells=rng.normal(0,1,(scale,scale))
            noise += weight*map_coordinates(cells,coords*scale,order=3,mode="grid-wrap")
        data.append(128+(noise-noise.mean())*45/noise.std())
    Image.fromarray(np.clip(np.dstack(data),0,255).astype('uint8')).save(ROOT/"flow.png")


def visible(scene,p,target):
    return scene.run(np.ascontiguousarray(p,'f'),np.ascontiguousarray(target-p,'f'),
                     query='DISTANCE') > .995


def sample_light(scene,p,n,center,radius,samples,origin):
    # Finite vertical emitters give the ring and each log soft penumbras.
    light = np.zeros(len(p),np.float32)
    for i in range(samples):
        a = 2.39996*i
        offset = np.array([math.sin(a),2*((i+.5)/samples-.5),math.cos(a)],'f')*radius
        target = center + offset
        delta = target-p
        distance = (delta*delta).sum(1)
        cosine = (delta*n).sum(1)/np.sqrt(.0001+distance)
        light += np.maximum(0,cosine)*visible(scene,origin,target)
    return light/(samples*(.086+((p-center)**2).sum(1)))


def ambient(scene,p,n,origin):
    occ = np.zeros(len(p),'f')
    for i in range(9):
        a=i*2.39996
        h=(i+.5)/9
        r=math.sqrt(1-h*h)
        direction=np.array([r*math.sin(a),h,r*math.cos(a)],'f') + n*.61
        occ += visible(scene,origin,origin+direction*.42)
    return .12+.88*(occ/9)**1.5


def bake_props(scene,batch,fire,lamp,tent):
    p = np.array(batch.pos,'f')
    n = np.array(batch.norm,'f')
    origin = p+n*.003
    ao = ambient(scene,p,n,origin)
    daylight = .27+np.maximum(0,n@unit(X*.4+Y*.95+Z*.65))*.85
    lit = (ao*daylight)[:,None]*np.array([.009,.027,.079])
    practical = sample_light(scene,p,n,lamp,(.006,.021,.006),4,origin)
    # Warm light from the canvas reaches only nearby cloth and wood.
    bounce = .021/(.34+((p-tent)**2).sum(1))
    lantern_bounce = .009/(.11+((p-lamp)**2).sum(1))
    lit += (practical*.24+ao*(bounce+lantern_bounce))[:,None]*np.array([1.,.58,.28])
    key = sample_light(scene,p,n,fire,(.092,.142,.085),17,origin)
    albedo = np.array(batch.color)[:,:3]**2.2
    cue = np.array(batch.cue)
    color = np.power(lit*albedo+cue[:,:3]**2.2,1/2.2)
    warm = key[:,None]*np.array([1.29,.436,.139])*albedo
    warm += (.019*ao/(.13+((p-fire)**2).sum(1)))[:,None]*albedo*np.array([1.,.39,.15])
    to_screen = unit(np.array([0,2.1,6.1])-p)
    facing = np.clip(.15+.85*(to_screen*n).sum(1),0,1)
    # Preserve the black backing behind pillar/letterboxing and the tent's own colour.
    spill = facing*ao*np.clip((p[:,2]+.18)/5.,0,1)*np.clip((6.6-np.abs(p[:,0]))*.28,0,1)
    spill *= np.clip(albedo.mean(1)*1.3,0,1)*(cue[:,0]==0)
    batch.color = np.column_stack([color,spill])
    batch.cue = np.column_stack([warm,cue[:,3]])


def surface_maps(paths):
    if not paths:
        return None, None
    normal, height = paths
    n = np.array(Image.open(normal).convert("RGB"),dtype='f')/127.5-1
    h = np.array(Image.open(height).convert("L"),dtype='f')/255
    assert n.shape[0]==n.shape[1] and h.shape[0]==h.shape[1]
    # Use only short-scale relief. Match the upward texture axis to world -Z.
    slope = n[:,:,:2]-gaussian_filter(n[:,:,:2],(15,15,0),mode="reflect")
    relief = h-gaussian_filter(h,8,mode="reflect")
    print("Surface map dimensions and relief",n.shape,h.shape,slope.std(),relief.std(),flush=True)
    return slope,relief


def sample(tex,x,z):
    # Unity mirror wrapping, including the negative coordinates behind the seat.
    uv = 1-np.abs((np.stack([z,x])/2.4)%2-1)
    return map_coordinates(tex,uv*(tex.shape[0]-1),order=1)


def floor_light(scene,fire,lamp,tent,terrain,paths):
    # The baked map is a metre-space irradiance field, not a camera projection.
    # Shadows are independent of stereo view, playback colour and head motion.
    slope,relief = surface_maps(paths)
    size=2048
    grid=(np.arange(size,dtype='f')+.5)/size*9.-4.5
    result=np.empty((size,size,3),'f')
    for i in range(0,size,64):
        x,z = (a.ravel() for a in np.meshgrid(grid,grid[i:i+64]))
        y=terrain(x,z)
        p=np.stack([x,y,z],axis=-1)
        n=np.broadcast_to(Y,p.shape).astype('f').copy()
        local=1.
        if slope is not None:
            for c,k,coord in ((0,0,x),(2,1,z)):
                sign = np.where((coord/2.4)%2<1,1.,-1.)
                # In this bake both channels increase on the rising edge of
                # height. Convert the gradients to outward X and Z normals.
                n[:,c]=-sample(slope[:,:,k],x,z)*sign*.82
            n=unit(n)
            local=np.clip(1+sample(relief,x,z)*1.75,.48,1.32)
        origin=p+np.array([0,.004,0],'f')
        ao=ambient(scene,p,n,origin)*local
        key=sample_light(scene,p,n,fire,(.11,.155,.09),12,origin)
        fill=sample_light(scene,p,n,lamp,(.008,.026,.008),3,origin)
        fill=fill*.112+.073/(.46+((p-tent)**2).sum(1))
        # Push the illumination back to a neutral shadow beyond the baked area.
        edge=np.clip((4.5-np.maximum(abs(x),abs(z)))*2.4,0,1)
        channels = (key*2.35*local*edge/5., fill*ao*edge/1.45, (.58+(ao-.58)*edge)*.68)
        result[i:i+64] = np.stack(channels,axis=-1).reshape(64,size,3)
    data = np.sqrt(np.clip(result,0,1))*255
    Image.fromarray(np.rint(data).astype('uint8')).save(ROOT/"shadow.png")


def light(fire,lamp,tent,terrain,paths):
    flow_map()
    scene=rtcore_scene.EmbreeScene()
    geometry = []
    for batch in (props,logs):
        indices = np.array(batch.tri)
        # The lantern chimney is lit glass and cannot shadow its own light.
        indices = indices[np.array(batch.cue)[indices[:,0],3] >= 0]
        triangles = np.array(batch.pos,'f')[indices]
        geometry.append(TriangleMesh(scene,triangles))
    fire=fire.astype('f')+np.array([0,.366,0],'f')
    lamp=lamp.astype('f')+np.array([0,.143,0],'f')
    tent=tent.astype('f')+np.array([.5,.52,-.21],'f')
    for batch in (props,logs):
        bake_props(scene,batch,fire,lamp,tent)
    floor_light(scene,fire,lamp,tent,terrain,paths)
