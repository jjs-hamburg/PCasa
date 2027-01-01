"""Generate the three original PCasa drag-feedback cursors (32px, hot spot 0,0)."""
from pathlib import Path
import struct
from PIL import Image, ImageDraw

output = Path(__file__).resolve().parents[1] / "src/PCasa.App/Assets"
for kind in ("copy", "move", "none"):
    img = Image.new("RGBA", (32, 32))
    draw = ImageDraw.Draw(img)
    # A pointer with the same hotspot in every state, and a folder attached.
    draw.polygon([(0,0),(0,20),(5,15),(9,23),(13,21),(9,13),(17,13)],
                 fill="white", outline="#181818")
    draw.polygon([(13,14),(20,14),(22,17),(31,17),(31,29),(12,29),(12,15)],
                 fill="#e1ae47", outline="#563c14")
    draw.polygon([(13,19),(31,19),(29,29),(12,29)], fill="#ffd47a", outline="#563c14")
    if kind == "copy":
        draw.rounded_rectangle((20,20,31,31), radius=2, fill="white", outline="#323232")
        draw.line((22,25,29,25), fill="#166b32", width=2)
        draw.line((25,22,25,29), fill="#166b32", width=2)
    elif kind == "none":
        draw.ellipse((19,19,31,31), fill="white", outline="#b81b24", width=2)
        draw.line((22,22,28,28), fill="#b81b24", width=2)
    # Windows CUR: BITMAPINFOHEADER, bottom-up BGRA and 1bpp AND mask.
    bgra = bytearray()
    mask = bytearray()
    for y in range(31,-1,-1):
        for x in range(32):
            r,g,b,a = img.getpixel((x,y))
            bgra.extend((b,g,r,a))
        for x in range(0,32,8):
            mask.append(sum((1 << (7-i)) for i in range(8)
                            if img.getpixel((x+i,y))[3] == 0))
    dib = struct.pack("<IiiHHIIiiII",40,32,64,1,32,0,len(bgra),0,0,0,0)+bgra+mask
    header = struct.pack("<HHHBBBBHHII",0,2,1,32,32,0,0,0,0,len(dib),22)
    (output / f"VirtualFolderDrag-{kind}.cur").write_bytes(header+dib)
