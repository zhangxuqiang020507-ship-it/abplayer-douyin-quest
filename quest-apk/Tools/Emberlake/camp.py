"""Build the scene source with Python 3.11, numpy, scipy, Pillow and embreex.

Run camp.py with normal.jpg and height.jpg next to this file. Reimport
in Unity with ABPlayer > Environments > Rebuild Emberlake only.
"""
import math
from pathlib import Path

import numpy as np

from mesh import (X,Y,Z, WHITE, BARK, STONE, PINE, CANVAS, TAU, rand, unit, direction,
                  tile, props, logs, flames, glows, sparks, ground, lake, forest, sky, needles,
                  box, rod, plane, hoop, rock, export)

FIRE = np.array([-1.63,0.,2.02])
TABLE = np.array([1.31,.56,1.55])
RIGHT = unit(.8*X-.6*Z)
BACK = unit(.6*X+.8*Z)
LAMP = TABLE+.18*RIGHT+.09*BACK
TENT = np.array([-4.34,.01,2.29])
METAL = (.4,.44,.46)
CORD = (.64,.58,.52)
DARK = (.18,.2,.23)


def glow(center, radius, color, fade=0.):
    axis = unit(center-Y*1.25)
    a = unit(np.cross(Y,axis))*radius
    b = np.cross(axis,a)
    glows.quad([center-a-b,center+a-b,center+a+b,center-a+b],
               [(0,0),(1,0),(1,1),(0,1)],color=color,cue=(0,0,0,fade))


def hearth():
    for i in range(15):
        a = TAU*i/15
        radius = rand(.116,.165)
        p = FIRE+direction(a)*rand(.49,.535)+Y*rand(.016,.048)
        rock(p,np.array([radius,rand(.1,.165),radius]),2,np.ones(3)*rand(.68,1.17))
    for i in range(100):
        d = direction(rand(0,TAU))*rand(.015,.396)
        hot = rand(.29,1.0)**2
        radius = rand(.021,.065)
        rock(FIRE+d+Y*rand(.012,.055),np.array([radius,radius*.77,radius*.85]),0,
             (.31,.24,.22),cue=(hot*1.55,hot**2*.53,hot**3*.076,0))
    # Alternating split lengths across a hot bed. Real volume in front of, between
    # and behind the flame sheets preserves the spacing of the logs in stereo.
    for a,h,tilt,d,r in [(.22,.1,.013,-.13,.076),(.29,.105,-.01,.135,.072),
                         (1.94,.206,.05,.06,.072),(-.76,.175,.119,.08,.063),
                         (.65,.236,-.118,-.09,.062),(2.42,.232,.146,-.042,.054)]:
        p = FIRE+direction(a+TAU/4)*d+Y*h
        half = direction(a)*rand(.305,.395)+Y*tilt
        rod(p-half,p+half,r,BARK,(.57,.64,.71),n=11,rings=11,rough=.19,
            tip=r*.92,batch=logs,cue=(0,0,0,1))
    view = unit(FIRE)
    lateral = np.cross(Y,view)
    # A bent, tapered surface for each plume, rising from a different gap.
    for k,(dx,dz,w,h,lean) in enumerate([(0,.08,.49,.92,.04),(-.127,-.08,.31,.62,.058),
                   (.14,.017,.31,.53,-.045),(.022,-.14,.36,.78,.038),(-.01,.19,.34,.66,-.04)]):
        base = FIRE+dx*lateral+dz*view+Y*.075
        def tongue(u,v):
            off = u*2-1
            p = (base+lateral*(off*w*.5*(1-.50*v)+lean*v) + Y*(v*h)
                 +view*(off*off*.056+off*.08*math.sin(k*2)))
            flames.vert(p,(u,v),cue=(k*.231,w,h,rand_gain))
        rand_gain = (.72,.52,.47,.62,.52)[k]
        flames.grid(6,10,tongue)
    for i in range(31):
        angle = rand(0,TAU)
        p = FIRE + direction(angle)*rand(0,.22)+Y*.16
        a = lateral*rand(.002,.0048)
        b = Y*rand(.004,.01)
        sparks.quad([p-a-b,p+a-b,p+a+b,p-a+b],[(0,0),(1,0),(1,1),(0,1)],
                    cue=(rand(0,1),rand(.21,.53),rand(.43,.91),rand(-.09,.05)))
    glow(FIRE+.34*Y-view*.18,.46,(.45,.179,.056),1)
    glow(FIRE+.225*Y-view*.22,.4,(.49,.207,.063),1)


def lantern():
    p = LAMP
    for low,high,r,s in [(0,.015,.083,.086),(.015,.065,.081,.068),(.065,.081,.065,.048),
                         (.081,.103,.022,.015),(.237,.248,.069,.068),(.248,.286,.065,.042),
                         (.286,.31,.042,.041),(.31,.318,.047,.046)]:
        rod(p+Y*low,p+Y*high,r,STONE,METAL,n=18,tip=s,rings=2,cue=(.059,.037,.017,0))
    def lens(u,v):
        d = direction(TAU*u)
        r = .04+.016*math.sin(v*3.9)
        hot = math.exp(-((v-.31)*3.6)**2)
        sheen = max(0,math.cos(TAU*(u-.07)*6))**18*.22
        wick = max(0.,math.cos(TAU*(u-.60)))**36 * math.exp(-((v-.31)*4)**2)
        props.vert(p+Y*(.08+.157*v)+r*d,tile(CANVAS,.38+u*.04,.5+.04*v),DARK,
                   cue=(.27+.64*hot+sheen+wick,.16+.41*hot+sheen+wick,.08+.17*hot+sheen+wick*.58,-2),normal=d)
    props.grid(48,18,lens)
    for sign in (-1,1):
        base=p+RIGHT*.079*sign
        rod(base+.04*Y,base+.243*Y,.007,STONE,METAL)
        rod(base+.243*Y,p+RIGHT*.035*sign+.275*Y,.007,STONE,METAL)
        rod(base+.214*Y,base+.312*Y,.0028,STONE,CORD)
        for k in range(7):
            a,b = [(j/7-.5)*sign for j in (k,k+1)]
            def wire(u):
                return p+(.161+u*sign*.153)*Y+.059*(RIGHT*math.sin(2.7*u)-BACK*math.cos(2.7*u))
            rod(wire(a),wire(b),.0018,STONE,METAL,n=4,caps=False)
    hoop(p+Y*.312,.08*RIGHT,.081*Y,.0028,14,math.pi,mat=STONE,color=CORD)
    glow(p+Y*.139-.068*BACK,.244,(.40,.231,.08))


def still_life():
    p, a, b = TABLE,RIGHT,BACK
    for j in range(-3,4):
        box(p-.017*Y+j*.087*b,a*1.01,Y*.034,b*.082,steps=22)
    for sign in (-1,1):
        c=p+a*sign*.38-.065*Y
        box(c,b*.56,a*.041,Y*.057)
        for side in (-1,1):
            dx=b*side*.22
            rod(c+dx,c-.487*Y-dx*1.18+a*.045*side,.026,n=6,rings=5)
            rod(c+dx+.028*a,c+dx+.035*a,.01,STONE,METAL)
    lantern()
    # Enamel mug with rolled rim, coffee and wire handle.
    cup = p-.203*a-.106*b
    rod(cup,cup+.117*Y,.059,CANVAS,(.94,1.,1.16),n=26,rings=6,caps=False,tip=.062)
    rod(cup+.107*Y,cup+.108*Y,.061,STONE,(.055,.04,.03),n=24)
    hoop(cup+.118*Y,.061*X,.061*Z,.004,26,mat=CANVAS,color=(.18,.23,.32))
    hoop(cup+.061*Y+.059*a,.039*Y,.04*a,.0068,14,math.pi,mat=CANVAS)
    # Blanket draping across the edge. The weave and the broad woven checks
    # belong to the cloth, including along the folds and the hanging fringe.
    def plaid(u,v):
        x = (u-.5)*.37
        z = .15-v*.79
        y = .014+.014*math.sin(17*u+v)+.004*math.sin(u*51+v*3)
        if z<-.269:
            curve=min(1.,(-.269-z)*14)*math.pi/2
            y -= .05*(1-math.cos(curve))+max(0.,-z-.34)
            z = -.269-.05*math.sin(curve)-.015*math.sin(17*u)*v
        return p+a*(.366+x)+b*z+Y*y
    def vertex(u,v):
        normal=unit(np.cross(plaid(u+.001,v)-plaid(u,v),plaid(u,v+.001)-plaid(u,v)))
        shade = (.48 if (round(32*u)%11 in (0,2,3,4,5)) else 1)*(.5 if round(v*64)%13 in (0,1,2,4) else 1)
        props.vert(plaid(u,v),tile(CANVAS,u,v),(.89*shade,.89*shade,.91*shade),normal=normal)
    props.grid(32,64,vertex)
    for u in np.linspace(.025,.975,36):
        tip=plaid(u,1.)
        rod(tip,tip-rand(.038,.073)*Y+rand(-.012,.012)*a,.003,CANVAS,n=4,caps=False)


def shelter():
    front = unit(-TENT+.61*Z)
    side = np.cross(front,Y)
    ridge = TENT+Y*1.85
    # A canvas ridge tent with a warm inner tent, overlapping flaps and staked guy lines.
    for sign in (-1,1):
        def fly(u,v):
            sag = math.sin(v*math.pi)*math.sin(u*math.pi)
            offset = .014*math.sin(17*u+4*v)*math.sin(math.pi*v)
            p = ridge + (u*2.6-1.61)*front + sign*side*(v*1.35-.09*sag+offset) - Y*(v*1.8+.11*sag)
            bulb = math.exp(-((u-.78)**2*10+(v-.63)**2*4))
            warmth = (.24+.76*bulb)*(1-.65*v**6)*(.8+.1*math.cos(17*u+v)+.07*math.cos(38*u))
            props.vert(p,tile(CANVAS,u,v),(.62,.57,.45),normal=unit(side*sign+.65*Y),
                       cue=(.59*warmth,.302*warmth,.113*warmth,0))
        props.grid(36,24,fly)
        def flap(u,v):
            c = .75*front+ridge-1.81*v*Y
            fold = .018*math.sin(u*32+v*2)
            p=c+side*sign*v*(u*1.21+.018)+front*(fold-.06*math.sin(v*math.pi))
            glow_amount = (.43+.75*math.sin(v*2.8))*(1-.38*u)*(.91+fold*4)
            props.vert(p,tile(CANVAS,u,v),(.55,.5,.41),normal=front,
                       cue=(.91*glow_amount,.467*glow_amount,.18*glow_amount,0))
        props.grid(18,16,flap)
        edge = ridge+.99*front
        end = edge+1.35*sign*side-Y*1.8
        rod(edge,end,.022,CANVAS,METAL)
        peg = TENT+1.74*side*sign+1.39*front
        rod(peg,peg+Y*.15,.016)
        rod(peg+.083*Y,(edge+end)*.5,.004,CANVAS,CORD)
        rod(end,end-front*2.6,.023,CANVAS,METAL)
    rod(ridge+.995*front,ridge+.995*front-Y*1.86,.034)
    rod(ridge+1.02*front,ridge-1.65*front,.033)
    rod(TENT+front*.77,TENT+.77*front+Y*1.86,.013,CANVAS,METAL)
    # Scissor stool between the tent and hearth.
    p = TENT+1.51*front-.29*side
    plane(p+.41*Y-.29*side-.20*front,.58*side,.4*front,Y,CANVAS,(.7,.73,.72),8,4)
    for sign in (-1,1):
        rod(p+.2*sign*front-.31*side+.41*Y,p+.2*sign*front+.31*side+.41*Y,.021)
        for j in (-1,1):
            c=p+side*(.24*sign+.014*j)
            rod(c+.22*front*j,c+.411*Y-.2*front*j,.026)
    for j in range(8):
        c = -2.42*X+.68*Z+Y*(.076+.137*(j//4))+Z*.159*(j%4)
        rod(c-.28*X,c+.28*X,rand(.064,.086),BARK,n=9,rough=.16)


def shoreline(x):
    return 3.38+.12*np.sin(2.5*x)+.032*x*x


def terrain(x,z):
    bank = np.clip((z-shoreline(x)+.24)/.65,0,1)
    hump = np.clip((np.hypot(x,z)-2.05)*.35,0,1)
    ripple = np.sin(x*4.1-z*2)*.024 + .034*np.sin(x*1.36+z*.8)
    return -.49*bank+hump*ripple+.009*np.sin(7*x)*np.sin(4*z)


def conifer(x,z,r,height):
    foot = x*X + z*Z
    drift = direction(rand(0,TAU))*.16
    rod(foot-Y*.18,foot+Y*.55,r*1.6,BARK,n=11,rings=5,tip=r)
    for i in range(4):
        rod(foot+Y*(.55+i*height/4)+drift*i/4,foot+Y*(.55+(i+1)*height/4)+drift*(i+1)/4,
            r*(1-.2*i),BARK,n=11,rings=5,tip=r*(.80-.2*i),caps=False)
    for j in range(5):
        d = direction(j*1.29)
        rod(foot+Y*r*1.5,foot+d*r*rand(2.9,5.1)-.046*Y,r*.57,BARK,n=6,rings=3,
            tip=.036,rough=.23,caps=False)
    # Narrow, curved boughs are confined to the crown. Clear the screen opening.
    for j in range(19):
        t = j/19
        p = foot+Y*(height*(.25+.74*t))+drift*t
        d = direction(j*2.4+rand(-.24,.24))
        a = np.cross(Y,d)
        length = (1-.59*t)*rand(1.64,2.42)
        axis = d*length+Y*rand(-.41,.19)
        if z>0 and abs((p+axis)[0])<.67*(p+axis)[2]+.345:
            continue
        rod(p,p+axis*.63,.022,BARK,n=5,caps=False,tip=.007)
        for axis2 in (unit(a+.34*Y),unit(Y-.37*a)):
            def branch(u,v):
                tip = p+axis*u+length*((.5-v)*.46*axis2-.036*math.sin(u*math.pi)*Y)
                needles.vert(tip,(u,v),(.234,.31,.431))
            needles.grid(4,1,branch)


def woods():
    ground.grid(72,64,lambda u,v: ground.vert(np.array([u*18-9,terrain(u*18-9,v*16-9),v*16-9]),
                                                ((u*18-9)/2.4,(v*16-9)/2.4)))
    for _ in range(97):
        x = rand(-6.,6.)
        z = shoreline(x)+rand(-.23,.28)
        size = rand(.055,.153)*(1+.33*abs(x))
        rock(np.array([x,terrain(x,z)+.025,z]),size*rand(.76,1.45,3),1)
    for _ in range(193):
        x,z = rand([-4,-2],[4,3.25])
        if (x-FIRE[0])**2+(z-FIRE[2])**2 < .28:
            continue
        radius = rand(.012,.055)
        rock(np.array([x,terrain(x,z),z]),np.array([radius,radius*.67,radius*1.1]),0)
    for _ in range(196):
        x,z = rand([-6.8,-5.6],[6.8,5.4])
        if z>shoreline(x) or (abs(x)<2.57 and -2.2<z<2.9):
            continue
        p=np.array([x,terrain(x,z)-.02,z])
        if abs(x)>2.9 and rand()<.23:
            rock(p,rand(.16,.46,3),1)
        for blade in range(19):
            d=direction(rand(0,TAU))
            a=p+d*rand(.01,.18)
            b=a+d*rand(.035,.15)+Y*rand(.082,.314)
            c=rand(.35,.94)*np.array([.63,.75,.35])
            i=props.vert(a,tile(CANVAS,.3,.45),c*.5)
            props.vert(a+np.cross(Y,d)*.016,tile(CANVAS,.33,.45),c*.5)
            props.vert(b,tile(CANVAS,.34,.61),c)
            props.tri.append((i,i+1,i+2))
    for args in [(-3.13,.36,.236,9.1),(-5.51,4.35,.318,11),(3.28,2.92,.24,9.4),
                 (4.28,2.13,.132,10.4),(2.75,-.29,.21,10.75),(4.5,-2.4,.24,9.7),
                 (-3.3,-1.3,.28,10),(-2.47,-4.14,.195,8.6),(-.66,-3.87,.148,10.2),
                 (.65,-5.1,.252,10.3),(2.62,-3.86,.14,9.48),(-5.67,-2.18,.225,10.5)]:
        conifer(*args)
    for i in range(76):
        p = direction(rand(.94,TAU-.96))*rand(5.1,8.25)
        rock(p,rand([.21,.15,.25],[.83,.67,.77]),0,(.72,.82,.83))
        for j in range(4):
            d=direction(rand(0,TAU))
            a=np.cross(Y,d)*.26
            b=p+d*.89+rand(.38,.93)*Y
            needles.quad([p-a,p+a,b+a,b-a],[(.06,0),(.06,1),(.97,1),(.97,0)],color=(.26,.34,.41))


def display():
    # Exactly match the player's 1.5x quad. Empty bars stay black at every aspect.
    mid = Z*6.075+Y*2.09
    w,h=3.24,1.8225
    first=len(props.pos)
    plane(mid+Z*.027-X*(w+.024)-Y*(h+.024),X*(2*w+.048),Y*(2*h+.048),-Z,CANVAS,(0.,0.,0.))
    for sign in (-1,1):
        p=(w+.116)*sign*X+6.142*Z
        rod(p-.49*Y,p+4.054*Y,.066,BARK,n=11,rings=14,rough=.07)
        rod(p-.48*Y,p+.063*Y,.079,STONE,METAL)
        for y in (.231,3.95):
            for d in (-.014,0.,.014):
                rod(p+Y*(y+d),p+Y*(y+d+.012),.074,CANVAS,CORD)
            rod(p+y*Y,mid+(y-2.09)*Y+X*w*sign,.012,CANVAS,CORD)
        rod(mid+sign*Y*(h+.018)+Z*.022-X*(w+.042),
            mid+sign*Y*(h+.018)+Z*.022+X*(w+.042),.022,CANVAS,DARK,n=5)
    # Hide every part of the display in the idle view, including the posts.
    props.cue[first:] = [(0,0,0,-1)]*(len(props.pos)-first)


def horizon():
    # Wrap the high-detail section across the lake. The texture turns back
    # behind the foreground trees on each side, out of sight of the opening.
    def azimuth(angle):
        return .5+math.asin(math.sin(angle*1.50))/math.pi*.964
    def dome(u,v):
        a=(u-.5)*TAU
        phi=v*math.pi*.56-.188
        d=direction(a)*math.cos(phi)+Y*math.sin(phi)
        zenith=np.clip((phi-.72)/.31,0,1)
        sky.vert(1.25*Y+34*d,(azimuth(a),.628-.388*phi-.32*max(0,phi-.213)),
                 (.80,.86,.95),cue=(zenith,0,0,0))
    sky.grid(112,20,dome)
    # The outer forest is an opaque arc. Arc ends sit behind the lakeside trunks.
    def tree_line(u,v):
        a=.772+u*(TAU-1.56)
        p=direction(a)*8.51+Y*(v*15.61-1.4)
        forest.vert(p,(u,1-v),(.84,.79,.86))
    forest.grid(88,12,tree_line)
    def water(u,v):
        a=(u-.5)*2.94
        r=2.51+v**1.53*30
        p=direction(a)*r-Y*.179
        lake.vert(p,(azimuth(a),.628+.39*math.atan2(1.429,r)))
    lake.grid(80,27,water)
    # Sparse broad, fixed stars replace single-texel points near the zenith.
    for _ in range(680):
        a = rand(0,TAU)
        y = rand(.318,1)
        d = direction(a)*math.sqrt(1-y*y)+Y*y
        p = 32.8*d+Y*1.25
        right=direction(a+TAU/4)*rand(.058,.107)
        up=np.cross(d,right)
        light=rand(.22,.64)*np.array([.87,.92,1])
        glows.quad([p-right-up,p+right-up,p+right+up,p-right+up],
                   [(0,0),(1,0),(1,1),(0,1)],color=light)


if __name__ == "__main__":
    import bake
    hearth()
    shelter()
    still_life()
    woods()
    display()
    horizon()
    bake.light(FIRE,LAMP,TENT,terrain,[Path(__file__).with_name(name) for name in ("normal.jpg","height.jpg")])
    export()
