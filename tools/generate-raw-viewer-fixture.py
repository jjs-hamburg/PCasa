import struct,sys
def make(path):
    b=bytearray(b'II*\0\x08\0\0\0')
    def ifd(entries):
        offset=len(b)
        ents=sorted(entries.items())
        b.extend(b'\0'*(2+12*len(ents)+4))
        struct.pack_into('<H',b,offset,len(ents))
        for i,(tag,(typ,vals)) in enumerate(ents):
            fmt={1:'B',2:'B',3:'H',4:'I',5:'II',10:'ii'}[typ]
            count=len(vals) if typ not in (5,10) else len(vals)//2
            data=struct.pack('<'+fmt*count,*vals)
            loc=offset+2+i*12
            struct.pack_into('<HHI',b,loc,tag,typ,count)
            if len(data)<=4:b[loc+8:loc+8+len(data)]=data
            else:
                struct.pack_into('<I',b,loc+8,len(b));b.extend(data)
                if len(b)%2:b.append(0)
        return offset
    def patch(off,tag,val):
        for i in range(struct.unpack_from('<H',b,off)[0]):
            pos=off+2+12*i
            if struct.unpack_from('<H',b,pos)[0]==tag:struct.pack_into('<I',b,pos+8,val);return
    txt=lambda s:(2,list(s.encode()+b'\0'))
    # DNG metadata in IFD0; first image is deliberately tiny RGB preview.
    entries={254:(4,[1]),256:(4,[160]),257:(4,[120]),258:(3,[8,8,8]),259:(3,[1]),262:(3,[2]),271:txt('PCasa'),272:txt('Synthetic Bayer'),273:(4,[0]),274:(3,[1]),277:(3,[3]),278:(4,[120]),279:(4,[160*120*3]),284:(3,[1]),330:(4,[0]),50706:(1,[1,4,0,0]),50707:(1,[1,1,0,0]),50708:txt('PCasa Synthetic Bayer'),50721:(10,[1,1,0,1,0,1,0,1,1,1,0,1,0,1,0,1,1,1]),50728:(5,[1,1,1,1,1,1]),50778:(3,[21])}
    first=ifd(entries); w,h=800,600
    raw=ifd({254:(4,[0]),256:(4,[w]),257:(4,[h]),258:(3,[16]),259:(3,[1]),262:(3,[32803]),273:(4,[0]),277:(3,[1]),278:(4,[h]),279:(4,[w*h*2]),284:(3,[1]),33421:(3,[2,2]),33422:(1,[0,1,1,2]),50710:(1,[0,1,2]),50711:(3,[1]),50713:(3,[2,2]),50714:(5,[0,1]*4),50717:(4,[65535]),50719:(4,[0,0]),50720:(4,[w,h]),50829:(4,[0,0,h,w])})
    patch(first,330,raw);patch(first,273,len(b));b.extend(bytes([32,32,32])*160*120);patch(raw,273,len(b))
    for y in range(h):
        for x in range(w):
            b.extend(struct.pack('<H',1000+((x*71+y*53)%50000)))
    open(path,'wb').write(b)
if __name__=='__main__':make(sys.argv[1])
