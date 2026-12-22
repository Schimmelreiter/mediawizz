"""Draws the MediaWizz icon: a film frame with a play triangle and a spark.
Needs cairocffi and Pillow; writes mediawizz.ico and mediawizz.png next to it."""
import io, math, pathlib
import cairocffi as cairo
from PIL import Image

def rounded(c, x, y, w, h, r):
    c.new_sub_path()
    for cx, cy, a in ((x+w-r, y+r, -90), (x+w-r, y+h-r, 0), (x+r, y+h-r, 90), (x+r, y+r, 180)):
        c.arc(cx, cy, r, math.radians(a), math.radians(a+90))
    c.close_path()

def star(c, x, y, r, waist=0.2):
    for i in range(8):
        a = math.radians(i*45-90); q = r if i % 2 == 0 else r*waist*1.35
        (c.move_to if i == 0 else c.line_to)(x+q*math.cos(a), y+q*math.sin(a))
    c.close_path()

def draw(n):
    s = cairo.ImageSurface(cairo.FORMAT_ARGB32, n, n); c = cairo.Context(s); c.scale(n/64, n/64)
    small = n < 32
    g = cairo.LinearGradient(0, 0, 64, 64); g.add_color_stop_rgb(0, .45, .23, .86); g.add_color_stop_rgb(1, .10, .20, .55)
    rounded(c, 1, 1, 62, 62, 13); c.set_source(g); c.fill_preserve(); c.clip()
    if not small:                                   # perforation of the film
        c.set_source_rgba(1, 1, 1, .55)
        for y in (9, 21.5, 34, 46.5):
            for x in (5.5, 52.5):
                rounded(c, x, y, 6, 8, 1.8); c.fill()
    # play triangle with round corners
    x0, x1, y0, y1 = (15, 47, 14, 56) if small else (19.5, 45, 16.5, 49.5)
    c.set_source_rgb(1, 1, 1); c.set_line_join(cairo.LINE_JOIN_ROUND); c.set_line_width(5)
    c.move_to(x0+2.5, y0+2.5); c.line_to(x1-2, (y0+y1)/2); c.line_to(x0+2.5, y1-2.5); c.close_path()
    c.stroke_preserve(); c.fill()
    # the spark, cut free from what lies below it
    sx, sy, r = (47, 17, 17) if small else (45, 18.5, 15.5)
    star(c, sx, sy, r); c.set_source(g); c.set_line_width(5); c.stroke()
    star(c, sx, sy, r); c.set_source_rgb(1, .80, .20); c.fill()
    if n >= 48:
        star(c, 53, 41, 5.5); c.set_source_rgb(1, .88, .50); c.fill()
    b = io.BytesIO(); s.write_to_png(b); b.seek(0)
    return Image.open(b).convert('RGBA')

here = pathlib.Path(__file__).parent
sizes = (16, 20, 24, 32, 40, 48, 64, 128, 256)
images = [draw(n) for n in sizes]
images[-1].save(here/'mediawizz.ico', sizes=[(n, n) for n in sizes], append_images=images[:-1])
images[-1].save(here/'mediawizz.png')
