"""Original scalable logo and jacket artwork for the built-in studies. Uses CairoSVG."""
from pathlib import Path
from math import sin,cos,pi
import random,struct
from cairosvg import svg2png
assets=Path(__file__).resolve().parents[1]/'src/FretStudio/Assets'
def render(svg,n):
    raw=f'<svg xmlns="http://www.w3.org/2000/svg" width="{n}" height="{n}" viewBox="0 0 256 256">{svg}</svg>'
    return svg2png(bytestring=raw.encode())
logo='''
<path fill="#222225" d="M19 75C19 25 73 16 128 16S237 25 237 75C237 124 181 241 128 241S19 124 19 75Z"/>
<g fill="none" stroke-linecap="round" stroke-width="14">
<path stroke="#fff" d="M84 85v45M113 63v101M142 89v49M171 74v30"/>
<path stroke="#fc8056" d="M142 165v1"/>
</g>'''
sizes=[16,20,24,32,40,48,64,96,128,256]
imgs=[render(logo,n)for n in sizes]
offset=6+len(sizes)*16
with (assets/'FretStudio.ico').open('wb') as f:
    f.write(struct.pack('<HHH',0,1,len(sizes)))
    for n,im in zip(sizes,imgs):
        f.write(struct.pack('<BBBBHHII',n%256,n%256,0,0,1,32,len(im),offset))
        offset+=len(im)
    for im in imgs:f.write(im)
(assets/'logo.png').write_bytes(imgs[-1])
(assets/'logo-dark.png').write_bytes(render(logo.replace('#222225','#f2f2f4').replace('#fff','#25262b').replace('#fc8056','#dd6238'),256))
def path(d,fill,more=''):return f'<path fill="#{fill}" d="{d}" {more}/>'
def circle(x,y,r,fill):return f'<circle cx="{x}" cy="{y}" r="{r}" fill="#{fill}"/>'
def rect(x,y,w,h,fill):return f'<rect x="{x}" y="{y}" width="{w}" height="{h}" fill="#{fill}"/>'
def sky(a,b):
    return f'<defs><linearGradient id="g" x1="0%" y1="0%" x2="0%" y2="100%"><stop offset="0" stop-color="#{a}"/><stop offset="1" stop-color="#{b}"/></linearGradient></defs><rect width="256" height="256" fill="url(#g)"/>'
def ridge(xs,y,c):
    return path('M-1 260 '+' '.join(f'L{x} {h+y:.2f}'for x,h in xs)+' L260 260Z',c)
def save(i,s): (assets/f'cover{i}.png').write_bytes(render(s,288))
def birds(x,y,z,c='192f40'):
    return f'<g transform="translate({x} {y}) scale({z})">'+path('M0 1 Q7 -1 11 4 Q15 0 22 0 Q14 3 11 8 Q8 4 0 1',c)+'</g>'
r=random.Random(271)
def shore():
    s=sky('ef7455','ffe0a0')+circle(153,103,55,'fff2bf')
    s+=path('M0 38 Q28 33 57 41 L92 45H0 M200 67 L250 60 H270 V67Z','ffc389')
    s+=ridge([(0,77),(26,91),(43,93),(75,116),(89,117),(120,140),(152,149),(260,146)],0,'e57653')
    s+=ridge([(0,100),(24,106),(38,118),(67,129),(74,143),(125,160),(260,150)],0,'925261')
    s+=ridge([(0,158),(110,158),(174,140),(211,117),(219,118),(247,96),(260,96)],0,'b4584e')
    s+=ridge([(0,154),(178,154),(211,141),(230,140),(260,122)],0,'3d4355')
    s+=rect(0,155,256,105,'337481')
    for i in range(109):
        y=r.randrange(155,255);x=r.randrange(256);w=r.randrange(4,55)
        c='f3b274' if abs(x+w/2-153)<.24*(244-y)+9 else r.choice(['90ada2','245365','5f918d'])
        s+=rect(x,y,w,r.choice([1,1,2,3]),c)
    for i in range(20):
        y=155+i*3;x=r.randrange(115,151)
        s+=rect(x,y,r.randrange(30,65),r.randrange(1,4),'ffe6a1')
    s+=path('M-2 118 Q14 119 34 136 L42 139 67 168 60 171 99 184 76 189H0Z','213c4b')
    s+=path('M256 190 Q229 184 195 205 L155 220 88 225 20 260 H256Z','234457')
    s+=path('M0 200 L25 202 61 217 98 230 135 239 182 260 H0Z','132c3d')
    return s+birds(49,56,1.0)+birds(79,43,.67)+birds(95,59,.43)
save(0,shore())
def night():
    s=sky('232343','929dd4')+circle(88,93,48,'f7daaf')
    for i in range(75):
        x,y=r.randrange(256),r.randrange(140)
        s+=circle(x,y,r.uniform(.35,1.4),'efe2db')
    for i,c in enumerate(['575485','424369','262a49','161c35']):
        x=0
        while x<256:
            w=r.randrange(16,44); y=r.randrange(105,176)+i*24
            s+=rect(x,y,w,260-y,c)+rect(x+2,y-9,w*.33,9,c)
            for a in range(x+4,x+w-3,8):
                for b in range(y+4,254,12):
                    if r.random()<.34:s+=rect(a,b,3,6,r.choice(['ebac73','919bc6','ffde9a']))
            x+=w
    return s+path('M193 36L152 241H227Z','182339')+path('M165 90H214V98H165 M180 66H204V73H180','202843')
save(1,night())
def train():
    s=sky('eda148','fed998')+circle(170,83,50,'fff6c8')
    for i,c in enumerate(['f1913e','ce5739','a63527','612328']):
        s+=ridge([(x,13*sin(.028*x+2*i)+6*sin(.058*x-.5*i))for x in range(0,261,4)],106+24*i,c)
    s+=path('M-20 169L280 122 V135L-20 188Z M24 179H41V260H24 M134 155H146V260H134 M214 143H222V260H214','28283a')
    s+='<g transform="translate(0 169) skewY(-9)">'
    for x in [20,74,128]:
        s+=rect(x,-21,52,20,'27263a')
        for j in range(x+3,x+46,8):s+=rect(j,-16,5,7,'ffdc89')
    s+=path('M182 0V-21H202L222 -6V0Z','27263a')+'</g>'
    return s+birds(68,36,.68)+birds(37,59,.97)
save(2,train())
def trees():
    s=sky('1b4145','b0c6a3')+circle(149,74,39,'efe8be')
    for j,c in enumerate(['5e9382','376e64','28504c','103936']):
        s+=ridge([(x,sin(x*.029+j*6.8)*20)for x in range(0,262,5)],116+22*j,c)
        for i in range(45):
            x=r.randrange(270)-8;y=142+j*20+sin(.03*x)*19;h=r.uniform(17,58)
            s+=path(f'M{x} {y-h}l{-h*.27} {h}h{h*.54}Z',c)
    return s+path('M150 170 Q145 184 126 190 C96 199 77 197 85 205 S148 218 117 230 L41 256 H152 Q188 227 142 217 Q59 204 123 195 Q154 184 150 170Z','a7c4a9')
save(3,trees())
for i,(a,b,c) in enumerate([('f0bcbd','e16569','662e50'),('bfd6f6','5d8de0','213564'),('a2c5ce','3c8391','1c4251'),('efcc92','cc9357','583b29')],4):
    s=sky(a,b)+circle(128,128,92,c)
    for radius in range(48,88,7):s+=f'<circle cx="128" cy="128" r="{radius}" fill="none" stroke="#{b}" opacity=".44" stroke-width="1.8"/>'
    s+=circle(128,128,36,a)+circle(128,128,7,c)
    s+=path('M201 25V91L181 147 M187 127L179 148','ffffff','fill-opacity="0" stroke="#f3efdf" stroke-width="8" stroke-linecap="round"')
    save(i,s+circle(201,25,11,'f3efdf'))
