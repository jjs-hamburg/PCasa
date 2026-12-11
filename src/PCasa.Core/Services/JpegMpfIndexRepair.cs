using System.Buffers.Binary;

namespace PCasa.App.Services;

/// <summary>
/// Conservative reconstruction of the representative-primary / dependent
/// Full-HD large-thumbnail two-image MPF profile. The camera name is not
/// used as proof. Other MPF profiles keep the existing strict verifier.
/// Only the primary size and secondary offset may be changed, on scratch.
/// </summary>
internal static class JpegMpfIndexRepair
{
    private sealed record Index(long TiffStart, byte[] Payload);
    private sealed record Entries(long PrimarySizeAt, long SecondaryOffsetAt,
        bool LittleEndian, uint PrimarySize, uint SecondarySize, uint SecondaryOffset);

    internal static bool HasMpf(string path, CancellationToken token)
    {
        using var input=File.OpenRead(path);
        return FindIndex(input,token) is not null;
    }

    // Only the two proven relocatable fields are omitted from this identity.
    // The post-edit repair must not silently accept a different MPF profile.
    internal static byte[]? SupportedIndexIdentity(string path,CancellationToken token)
    {
        using var input=File.OpenRead(path);
        var index=FindIndex(input,token);
        if(index is null || Decode(index) is not { } entry) return null;
        var payload=(byte[])index.Payload.Clone();
        payload.AsSpan(checked((int)(entry.PrimarySizeAt-index.TiffStart+4)),4).Clear();
        payload.AsSpan(checked((int)(entry.SecondaryOffsetAt-index.TiffStart+4)),4).Clear();
        return System.Security.Cryptography.SHA256.HashData(payload);
    }

    // Only header segments are searched; embedded EXIF thumbnails cannot be
    // mistaken for an MPF index. The existing Inspect rejects duplicate MPF.
    private static Index? FindIndex(FileStream input,CancellationToken token)
    {
        if(input.ReadByte()!=255 || input.ReadByte()!=216) return null;
        for(int n=0;n<512 && input.Position<16*1024*1024;n++)
        {
            token.ThrowIfCancellationRequested();
            if(input.ReadByte()!=255) return null;
            int marker; do {marker=input.ReadByte();} while(marker==255);
            if(marker is <=0 or 0xda or 0xd8 or 0xd9 or 1 || marker is >=0xd0 and <=0xd7)
                return null;
            int hi=input.ReadByte(),lo=input.ReadByte();
            int len=(hi<<8)+lo-2;
            if(hi<0 || lo<0 || len<0 || len>input.Length-input.Position) return null;
            long at=input.Position;
            if(marker==0xe2 && len>=4)
            {
                var chunk=new byte[len];input.ReadExactly(chunk);
                if(chunk.AsSpan().StartsWith("MPF\0"u8)) return new Index(at+4,chunk);
            }
            else input.Position+=len;
        }
        return null;
    }

    // This narrow index layout is the only one proven by the reference
    // files: version 0100, exactly three index tags, two 16-byte entries,
    // representative baseline primary, dependent Full-HD thumbnail.
    // Unknown tags, dependencies, profiles and IFD chains are not repaired.
    private static Entries? Decode(Index index)
    {
        var t=index.Payload.AsSpan(4);
        if(t.Length<8) return null;
        bool le=t.StartsWith("II"u8);
        if(!le && !t.StartsWith("MM"u8)) return null;
        ushort U16(ReadOnlySpan<byte> b)=>le?BinaryPrimitives.ReadUInt16LittleEndian(b):BinaryPrimitives.ReadUInt16BigEndian(b);
        uint U32(ReadOnlySpan<byte> b)=>le?BinaryPrimitives.ReadUInt32LittleEndian(b):BinaryPrimitives.ReadUInt32BigEndian(b);
        if(U16(t[2..])!=42 || U32(t[4..])!=8 || t.Length<50 || U16(t[8..])!=3 ||
            U32(t[46..])!=0) return null;
        bool version=false,count=false; uint? offset=null;
        for(int i=0;i<3;i++)
        {
            var e=t.Slice(10+12*i,12);
            switch(U16(e))
            {
                case 0xb000 when !version && U16(e[2..])==7 && U32(e[4..])==4 &&
                    e[8..].SequenceEqual("0100"u8): version=true;break;
                case 0xb001 when !count && U16(e[2..])==4 && U32(e[4..])==1 &&
                    U32(e[8..])==2: count=true;break;
                case 0xb002 when offset is null && U16(e[2..])==7 && U32(e[4..])==32:
                    offset=U32(e[8..]);break;
                default:return null;
            }
        }
        if(!version || !count || offset is not uint at || at<50 || at>t.Length-32)
            return null;
        var mp=t.Slice((int)at,32);
        if(U32(mp)!=0x80030000 || U32(mp[8..])!=0 ||
            U16(mp[12..])!=2 || U16(mp[14..])!=0 ||
            U32(mp[16..])!=0x40010002 || U16(mp[28..])!=0 || U16(mp[30..])!=0)
            return null;
        return new Entries(index.TiffStart+at+4,index.TiffStart+at+24,le,
            U32(mp[4..]),U32(mp[20..]),U32(mp[24..]));
    }

    // Walk marker lengths and entropy-coded scans (stuffed FF00, restart
    // markers, multiple scans). Never search for an EOI inside APP/EXIF or
    // other length-delimited segments. No pixel decoding or re-encoding.
    private static long JpegEnd(FileStream input,long start,CancellationToken token)
    {
        if(start<0 || start>input.Length-2) return -1;
        input.Position=start;
        if(input.ReadByte()!=255 || input.ReadByte()!=216) return -1;
        bool scan=false,frame=false,hadScan=false;
        while(input.Position<input.Length)
        {
            token.ThrowIfCancellationRequested();
            int marker;
            if(scan)
            {
                while(true)
                {
                    if((input.Position&65535)==0) token.ThrowIfCancellationRequested();
                    int b=input.ReadByte();
                    if(b<0) return -1;
                    if(b!=255) continue;
                    do {marker=input.ReadByte();} while(marker==255);
                    if(marker<0) return -1;
                    if(marker==0 || marker is >=0xd0 and <=0xd7) continue;
                    scan=false;break;
                }
            }
            else
            {
                if(input.ReadByte()!=255) return -1;
                do {marker=input.ReadByte();} while(marker==255);
            }
            if(marker==0xd9) return frame&&hadScan?input.Position:-1;
            if(marker is <=0 or 0xd8 or 1 || marker is >=0xd0 and <=0xd7) return -1;
            int hi=input.ReadByte(),lo=input.ReadByte();
            if(hi<0 || lo<0) return -1;
            int length=(hi<<8)+lo;
            if(length<2 || length-2>input.Length-input.Position) return -1;
            long end=input.Position+length-2;
            if(marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or
                0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
            {
                if(length<11) return -1;
                input.ReadByte();
                int h=(input.ReadByte()<<8)|input.ReadByte();
                int w=(input.ReadByte()<<8)|input.ReadByte();
                int components=input.ReadByte();
                if(h<=0 || w<=0 || components<1 || length!=8+3*components) return -1;
                frame=true;
            }
            if(marker==0xda)
            {
                if(!frame || length<8) return -1;
                int components=input.ReadByte();
                if(components<1 || length!=6+2*components) return -1;
                hadScan=true;scan=true;
            }
            input.Position=end;
        }
        return -1;
    }

    // Once a complete candidate is found, skip its entire JPEG, including
    // nested EXIF thumbnails. Any additional outer SOI is ambiguous.
    private static long UniqueSecondary(FileStream input,long primaryEnd,uint size,
        CancellationToken token)
    {
        input.Position=primaryEnd;
        long found=-1;
        bool ff=false;
        while(input.Position<input.Length)
        {
            if((input.Position&65535)==0) token.ThrowIfCancellationRequested();
            int b=input.ReadByte();
            if(ff && b==216)
            {
                long start=input.Position-2;
                if(found>=0 || size<4 || start>input.Length-size ||
                    JpegEnd(input,start,token)!=start+size) return -1;
                found=start; // JpegEnd leaves stream at the true EOI.
                ff=false;continue;
            }
            ff=b==255;
        }
        return found;
    }

    internal static bool ValidateOrRepair(string scratch,CancellationToken token,bool allowRepair)
    {
        using var input=new FileStream(scratch,FileMode.Open,
            allowRepair?FileAccess.ReadWrite:FileAccess.Read,FileShare.Read);
        var index=FindIndex(input,token);
        if(index is null || Decode(index) is not { } entry) return false;
        long primaryEnd=JpegEnd(input,0,token);
        long secondaryStart=index.TiffStart+entry.SecondaryOffset;
        if(primaryEnd>0 && entry.PrimarySize==primaryEnd && secondaryStart>=primaryEnd &&
            entry.SecondarySize>=4 && secondaryStart<=input.Length-entry.SecondarySize &&
            JpegEnd(input,secondaryStart,token)==secondaryStart+entry.SecondarySize)
            return false; // valid; byte-for-byte unchanged
        if(!allowRepair || primaryEnd<=0 || primaryEnd>uint.MaxValue ||
            entry.SecondarySize<4)
            throw new InvalidDataException("Invalid supported two-image MPF index.");
        long actual=UniqueSecondary(input,primaryEnd,entry.SecondarySize,token);
        if(actual<0 || actual<=index.TiffStart || actual-index.TiffStart>uint.MaxValue)
            throw new InvalidDataException("MPF reconstruction is not unique or secondary length differs.");
        token.ThrowIfCancellationRequested();
        // Both positions were proven before the first write. This file is
        // disposable scratch; the original is never opened for writing here.
        Write(entry.PrimarySizeAt,(uint)primaryEnd);
        Write(entry.SecondaryOffsetAt,(uint)(actual-index.TiffStart));
        input.Flush(true);
        return true;

        void Write(long at,uint value)
        {
            Span<byte> bytes=stackalloc byte[4];
            if(entry.LittleEndian) BinaryPrimitives.WriteUInt32LittleEndian(bytes,value);
            else BinaryPrimitives.WriteUInt32BigEndian(bytes,value);
            input.Position=at;input.Write(bytes);
        }
    }
}
