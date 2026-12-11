# Строит ресурсы иконки приложения. Набор размеров нужен Windows для разных масштабов окна и ярлыка.

"""Render the BookAbout vector mark as a multi-resolution Windows icon."""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent
S = 4
NAVY, GOLD, PAPER = '#172D48', '#FFBD4A', '#FFFAEF'
canvas = Image.new('RGBA', (256*S, 256*S))
draw = ImageDraw.Draw(canvas)
def points(values):
    return [(round(x*S), round(y*S)) for x, y in values]
def curve(a, b, c, d):
    return [tuple((1-t)**3*a[j]+3*(1-t)**2*t*b[j]+3*(1-t)*t*t*c[j]+t**3*d[j] for j in (0,1))
            for t in [i/40 for i in range(41)]]
draw.rounded_rectangle((8*S, 8*S, 248*S, 248*S), radius=49*S, fill=NAVY)
left = curve((38,145),(68,136),(96,145),(122,161)) + [(122,219)] + curve((122,219),(94,202),(66,198),(38,206))
right = curve((134,161),(160,145),(188,136),(218,145)) + [(218,206)] + curve((218,206),(190,198),(162,202),(134,219))
draw.polygon(points(left), fill=PAPER)
draw.polygon(points(right), fill=GOLD)
question = curve((99,64),(99,29),(158,29),(158,63)) + curve((158,63),(158,84),(128,85),(128,105))
draw.line(points(question), fill=GOLD, width=18*S, joint='curve')
for x,y in [question[0],question[-1]]:
    draw.ellipse(((x-9)*S,(y-9)*S,(x+9)*S,(y+9)*S),fill=GOLD)
draw.ellipse((119*S,119*S,137*S,137*S),fill=GOLD)
icon = canvas.resize((256,256),Image.Resampling.LANCZOS)
icon.save(ROOT/'book.png')
icon.save(ROOT/'book.ico',sizes=[(n,n) for n in (16,20,24,32,40,48,64,128,256)])
(ROOT/'book.svg').write_text('''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256">
<rect x="8" y="8" width="240" height="240" rx="49" fill="#172D48"/>
<path d="M38 145C68 136 96 145 122 161V219C94 202 66 198 38 206Z" fill="#FFFAEF"/>
<path d="M134 161C160 145 188 136 218 145V206C190 198 162 202 134 219Z" fill="#FFBD4A"/>
<path d="M99 64C99 29 158 29 158 63C158 84 128 85 128 105" fill="none" stroke="#FFBD4A" stroke-width="18" stroke-linecap="round"/>
<circle cx="128" cy="128" r="9" fill="#FFBD4A"/>
</svg>''',encoding='utf-8')
