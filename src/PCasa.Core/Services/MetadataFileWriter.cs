using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCasa.App.Services;

/// <summary>
/// Common metadata transport and whole-file receipt policy. Protected formats
/// use local scratch with semantic and container integrity checks before
/// publication; native-only formats keep their established transport.
/// </summary>
internal static class MetadataFileWriter
{
    private sealed record Picture(byte[] Tail, string[] ProtectedApp, string[] MpfEntries);
    private static long _samples;

    internal sealed record WriteResult(ImageExifData? VerifiedExif,
        OriginalFileMutationReceipts.MetadataHashProof? Proof);

    // All native metadata commands enter this one transport/receipt policy.
    // The existing format-specific security boundaries are intentionally
    // unchanged. A staged failure must NEVER fall back to a direct write.
    internal static WriteResult Write(string path,IReadOnlyList<string> commands,
        ExifToolKeywordWriter.Session session,Action<string,IReadOnlyList<string>,long?> nativeEdit,
        CancellationToken token,bool captureHash,bool forceStaged,long? knownSourceLengthBytes=null)
    {
        token.ThrowIfCancellationRequested();
        bool capture=captureHash&&!commands.Any(c=>c.StartsWith("-IFD0:Orientation",StringComparison.Ordinal))&&
            !VideoFormats.IsVideo(path);
        bool orientationOnly=TryOrientationCommand(commands,out _);
        if(RequiresStaging(path,forceStaged||orientationOnly,token))
        {
            var verified=WriteStagedJpeg(path,commands,session,(local,actual)=>nativeEdit(local,actual,null),
                token,capture,out var proof);
            return new WriteResult(verified,proof);
        }
        var previous=File.GetLastWriteTimeUtc(path);
        var created=File.GetCreationTimeUtc(path);
        var before=capture?ContentHashService.HashFile(path,token):null;
        nativeEdit(path,commands,knownSourceLengthBytes);
        File.SetCreationTimeUtc(path,created);
        SourceRevisionPolicy.MarkWritten(path,previous);
        // Native mutation completed: do not yield before producing its proof.
        return new WriteResult(null,before is null?null:
            new OriginalFileMutationReceipts.MetadataHashProof(path,before,
                ContentHashService.HashFile(path,CancellationToken.None)));
    }

    internal static bool RequiresStaging(string path,bool forceStaged,CancellationToken token)
    {
        var ext=Path.GetExtension(path).ToLowerInvariant();
        if(ext is not (".jpg" or ".jpeg" or ".png" or ".gif"))return false;
        // The SMB copy already supplies the signature, so no additional NAS
        // read merely to decide which transport is used.
        return forceStaged||ext is ".png" or ".gif"||
            AdaptiveMetadataWriteTimeout.SourceKey(path).StartsWith("SMB:",StringComparison.Ordinal)||
            ImageContainer(path)!=".jpg"||JpegMpfIndexRepair.HasMpf(path,token);
    }

    // Recognize the container, not the filename. A .jpg can contain PNG
    // data, and ExifTool must receive a correctly suffixed local candidate.
    internal static string? ImageContainer(string path)
    {
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        Span<byte> header=stackalloc byte[8];
        int n=input.ReadAtLeast(header,8,false);
        if(n>=2&&header[0]==255&&header[1]==216)return ".jpg";
        if(n==8&&header.SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))return ".png";
        if(n>=6&&(header[..6].SequenceEqual("GIF87a"u8)||header[..6].SequenceEqual("GIF89a"u8)))return ".gif";
        return null;
    }

    // Preserve screen descriptor, palettes, frames, animation timing, ICC,
    // comments, unknown extensions and trailer. Only the XMP application
    // extension is editable. GIF87a -> GIF89a is a valid metadata upgrade.
    private static byte[] InspectGif(string path,CancellationToken token)
    {
        using var input=File.OpenRead(path);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var signature=new byte[6];input.ReadExactly(signature);
        if(!signature.AsSpan().SequenceEqual("GIF87a"u8)&&!signature.AsSpan().SequenceEqual("GIF89a"u8))
            throw new InvalidDataException("Invalid GIF signature.");
        byte[] Read(int count){var bytes=new byte[count];input.ReadExactly(bytes);return bytes;}
        void Keep(int count)=>hash.AppendData(Read(count));
        int Byte(){int v=input.ReadByte();if(v<0)throw new EndOfStreamException();return v;}
        void Blocks(bool keep)
        {
            while(true)
            {
                token.ThrowIfCancellationRequested();
                int size=Byte();if(keep)hash.AppendData(new[]{(byte)size});
                if(size==0)return;
                var data=Read(size);if(keep)hash.AppendData(data);
            }
        }
        var screen=Read(7);hash.AppendData(screen);
        if((screen[4]&128)!=0)Keep(3*(2<<(screen[4]&7)));
        bool frame=false;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            int marker=Byte();
            if(marker==0x3B)
            {
                if(!frame)throw new InvalidDataException("GIF has no image frame.");
                hash.AppendData(new[]{(byte)marker});
                var buffer=new byte[65536];int n;
                while((n=input.Read(buffer))>0){token.ThrowIfCancellationRequested();hash.AppendData(buffer,0,n);}
                return hash.GetHashAndReset();
            }
            if(marker==0x2C)
            {
                frame=true;hash.AppendData(new[]{(byte)marker});
                var descriptor=Read(9);hash.AppendData(descriptor);
                if((descriptor[8]&128)!=0)Keep(3*(2<<(descriptor[8]&7)));
                Keep(1);Blocks(true);continue;
            }
            if(marker!=0x21)throw new InvalidDataException("Invalid GIF block.");
            int label=Byte();
            if(label==0xFF)
            {
                int size=Byte();var identifier=Read(size);
                bool xmp=size==11&&identifier.AsSpan().SequenceEqual("XMP DataXMP"u8);
                if(!xmp){hash.AppendData(new[]{(byte)marker,(byte)label,(byte)size});hash.AppendData(identifier);}
                Blocks(!xmp);
            }
            else
            {
                hash.AppendData(new[]{(byte)marker,(byte)label});Blocks(true);
            }
        }
    }

    // Hash every non-editable PNG chunk, in order (including IDAT, palette,
    // transparency, color profile, animation, unknown/provenance chunks).
    // Only the specific EXIF/XMP/IPTC storage chunks may be rewritten.
    // The compressed picture data is never decoded or re-encoded.
    private static byte[] InspectPng(string path,CancellationToken token)
    {
        using var input=File.OpenRead(path);
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var signature=new byte[8];input.ReadExactly(signature);
        if(!signature.AsSpan().SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
            throw new InvalidDataException("Missing PNG signature.");
        var header=new byte[8];var buffer=new byte[65536];var crc=new byte[4];
        bool first=true,hasData=false,ended=false;
        while(input.Position<input.Length)
        {
            token.ThrowIfCancellationRequested();input.ReadExactly(header);
            uint length=BinaryPrimitives.ReadUInt32BigEndian(header);
            string type=System.Text.Encoding.ASCII.GetString(header,4,4);
            if(length>int.MaxValue||length+4L>input.Length-input.Position)
                throw new InvalidDataException("Invalid PNG chunk length.");
            if(first&&(type!="IHDR"||length!=13))throw new InvalidDataException("Missing PNG IHDR.");
            first=false;
            if(type=="IDAT")hasData=true;
            int prefix=0;
            bool editable=type=="eXIf";
            if(type is "tEXt" or "zTXt" or "iTXt")
            {
                prefix=(int)Math.Min(length,80u);input.ReadExactly(buffer.AsSpan(0,prefix));
                int zero=Array.IndexOf(buffer,(byte)0,0,prefix);
                if(zero>=0)
                {
                    string key=System.Text.Encoding.ASCII.GetString(buffer,0,zero);
                    editable=key is "XML:com.adobe.xmp" or "Raw profile type xmp" or
                        "Raw profile type iptc" or "Raw profile type exif" or "Raw profile type APP1";
                }
            }
            if(!editable){hash.AppendData(header);hash.AppendData(buffer,0,prefix);}
            long remaining=length-prefix;
            while(remaining>0)
            {
                token.ThrowIfCancellationRequested();
                int n=(int)Math.Min(remaining,buffer.Length);input.ReadExactly(buffer.AsSpan(0,n));
                if(!editable)hash.AppendData(buffer,0,n);
                remaining-=n;
            }
            input.ReadExactly(crc);if(!editable)hash.AppendData(crc);
            if(type=="IEND")
            {
                if(length!=0||!hasData)throw new InvalidDataException("Invalid PNG IEND.");
                ended=true;break;
            }
        }
        if(!ended)throw new InvalidDataException("Missing PNG IEND.");
        // Preserve any original trailer as well.
        int count;while((count=input.Read(buffer))!=0){token.ThrowIfCancellationRequested();hash.AppendData(buffer,0,count);}
        return hash.GetHashAndReset();
    }

    internal static ImageExifData WriteStagedJpeg(string source, IReadOnlyList<string> commands,
        ExifToolKeywordWriter.Session session, Action<string,IReadOnlyList<string>> edit, CancellationToken token,
        bool captureHash,out OriginalFileMutationReceipts.MetadataHashProof? proof,
        Func<string,ImageExifData,XmpFaceRegions.PreparedRegions>? regionEdit=null)
    {
        proof=null;
        token.ThrowIfCancellationRequested();
        source = Path.GetFullPath(source);
        var info = new FileInfo(source);
        long size = info.Length;
        var modified = info.LastWriteTimeUtc;
        var created = info.CreationTimeUtc;
        var local = Path.Combine(Path.GetTempPath(), "PCasa-metadata-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source));
        var stage = Path.Combine(Path.GetDirectoryName(source)!, ".pcasa-metadata-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source));
        var timer = Stopwatch.StartNew();
        long download = 0, native = 0, validation = 0, upload = 0, transport = 0;
        string? validationPhase=null;
        try
        {
            var beforeHash=Copy(source, local, captureHash, token, size);
            download = timer.ElapsedMilliseconds;
            validationPhase="Original container validation";
            string format=ImageContainer(local)??throw new InvalidDataException("Unsupported actual JPEG/PNG/GIF container.");
            if(!Path.GetExtension(local).Equals(format,StringComparison.OrdinalIgnoreCase)&&
                !(format==".jpg"&&Path.GetExtension(local).Equals(".jpeg",StringComparison.OrdinalIgnoreCase)))
            {
                var correctPath=Path.ChangeExtension(local,format);
                File.Move(local,correctPath);local=correctPath;
            }
            // Never route an orientation-only JPEG mutation to a disguised PNG.
            if(format!=".jpg"&&commands.Any(c=>c.StartsWith("-IFD0:Orientation",StringComparison.Ordinal)))
                throw new NotSupportedException("JPEG orientation requires an actual JPEG file.");
            // Repair only the proven two-picture MPF profile, on disposable
            // scratch BEFORE native reads or writes. The receipt above still
            // identifies the actual unmodified original bytes.
            if(format==".jpg" && JpegMpfIndexRepair.ValidateOrRepair(local, token, true))
                PCasaDiagnostics.WriteMessage("Metadata.Stage.MpfRepair",
                    "Reconstructed MPF index on scratch; File="+Path.GetFileName(source));
            var beforePicture=format==".jpg"?Inspect(local):null;
            var repairIdentity=format==".jpg"?JpegMpfIndexRepair.SupportedIndexIdentity(local,token):null;
            var beforePng=format==".png"?InspectPng(local,token):null;
            var beforeGif=format==".gif"?InspectGif(local,token):null;
            validationPhase=null;
            using var readerLease = MetadataWriteScope.RentReader();
            var reader = readerLease.Value;
            var before = reader.Read(local, token);
            var beforeTags = session.ReadSnapshot(local, token);
            token.ThrowIfCancellationRequested();
            JsonObject? expectedRegions=null;
            JsonArray? expectedHistory=null;
            if(regionEdit is not null)
            {
                if(XmpFaceRegions.HasMismatchedDimensions(before.Json))
                    before=reader.Read(local,token,includeRegionHistory:true);
                var prepared=regionEdit(local,before);
                expectedRegions=prepared.Regions;expectedHistory=prepared.History;
                if(expectedHistory is null&&XmpFaceRegions.Equivalent(XmpFaceRegions.Structure(before.Json),expectedRegions))
                {
                    // Idempotent replay: no physical replacement. Recover
                    // the catalog projection using the verified source bytes.
                    var unchanged=new FileInfo(source);
                    if(unchanged.Length!=size||unchanged.LastWriteTimeUtc!=modified)
                        throw new IOException("Metadata original changed during verification.");
                    if(beforeHash is not null)
                        proof=new OriginalFileMutationReceipts.MetadataHashProof(source,beforeHash,beforeHash);
                    return ImageExifReader.RebindSnapshotSource(before,local,source);
                }
                commands=expectedHistory is null?[XmpFaceRegions.Command(expectedRegions)]:
                    [XmpFaceRegions.Command(expectedRegions),XmpFaceRegions.HistoryCommand(expectedHistory)];
            }
            // The signature, not the filename, decides the metadata fields.
            // Remove legacy IPTC keywords only when present; never create
            // nonstandard IPTC in PNG/GIF. Existing keywords migrate to XMP.
            if((format is ".png" or ".gif") && commands.Any(c=>c.StartsWith("-XMP-dc:Subject=",StringComparison.Ordinal)))
            {
                var actual=commands.Where(c=>!c.StartsWith("-IPTC:",StringComparison.Ordinal)).ToList();
                if(beforeTags.Iptc.Count>0)actual.Add("-IPTC:Keywords=");
                commands=actual;
            }
            // An existing, unambiguous inline IFD0 SHORT can be changed
            // without rebuilding EXIF. This also tolerates unrelated broken
            // preview references, while the ordinary staged checks remain.
            if(format==".jpg"&&TryOrientationCommand(commands,out var target)&&
                TryPatchExistingOrientation(local,Orientation(before),target,token))
                PCasaDiagnostics.WriteMessage("Metadata.Stage.OrientationPatch",
                    "Updated existing IFD0 orientation on scratch; File="+Path.GetFileName(source));
            else
                edit(local,commands);
            // A native metadata edit can relocate APP data without updating
            // the two known MPF offsets. Only the exact original supported
            // index may be reconstructed on disposable scratch.
            validationPhase="Edited candidate validation";
            if(repairIdentity is not null)
            {
                var candidateIdentity=JpegMpfIndexRepair.SupportedIndexIdentity(local,token);
                if(candidateIdentity is null||!repairIdentity.SequenceEqual(candidateIdentity))
                    throw new InvalidDataException("Supported MPF index identity changed.");
                if(JpegMpfIndexRepair.ValidateOrRepair(local,token,true))
                    PCasaDiagnostics.WriteMessage("Metadata.Stage.MpfRepair",
                        "Reconstructed edited MPF index on scratch; File="+Path.GetFileName(source));
            }
            validationPhase=null;
            native = timer.ElapsedMilliseconds - download;
            var after = reader.Read(local, token,includeRegionHistory:expectedHistory is not null);
            var afterTags = session.ReadSnapshot(local, token);
            validationPhase="Edited candidate validation";
            if(beforePicture is not null)
            {
                // Require strict validity and unchanged compressed image bytes
                // and protected APP data even after a permitted index repair.
                JpegMpfIndexRepair.ValidateOrRepair(local, token, false);
                var afterPicture=Inspect(local);
                if(!beforePicture.Tail.SequenceEqual(afterPicture.Tail)||
                   !beforePicture.ProtectedApp.SequenceEqual(afterPicture.ProtectedApp)||
                   !beforePicture.MpfEntries.SequenceEqual(afterPicture.MpfEntries))
                    throw new InvalidDataException("JPEG picture data or protected APP/MPF structure changed.");
            }
            else if(beforePng is not null)
            {
                if(!beforePng.SequenceEqual(InspectPng(local,token)))
                    throw new InvalidDataException("PNG picture data or protected chunks changed.");
            }
            else if(beforeGif is null||!beforeGif.SequenceEqual(InspectGif(local,token)))
                throw new InvalidDataException("GIF frames or protected blocks changed.");
            Verify(commands, before, after, beforeTags, afterTags,regionEdit is not null,expectedRegions,expectedHistory);
            validationPhase=null;
            validation = timer.ElapsedMilliseconds - download - native;
            token.ThrowIfCancellationRequested();
            var candidateHash=Copy(local, stage, true, token, new FileInfo(local).Length)!;
            upload = timer.ElapsedMilliseconds - download - native - validation;
            // One sequential remote read before the commit; no remote ExifTool
            // audit after publishing. Same bytes as the verified local candidate.
            if (!candidateHash.SequenceEqual(ContentHashService.HashFile(stage,token)))
                throw new IOException("Uploaded metadata candidate failed SHA-256 verification.");
            transport = timer.ElapsedMilliseconds - download - native - validation - upload;
            File.SetCreationTimeUtc(stage, created);
            var writeTime=SourceRevisionPolicy.NextWriteTime(modified);
            File.SetLastWriteTimeUtc(stage, writeTime);
            for (var retry = 0;; retry++)
            {
                token.ThrowIfCancellationRequested();
                var current = new FileInfo(source);
                if (current.Length != size || current.LastWriteTimeUtc != modified)
                    throw new IOException("Metadata original changed before atomic replacement.");
                try { File.Replace(stage, source, null); break; }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 1175 or 1176 or 1177 && retry < 16)
                {
                    if (token.WaitHandle.WaitOne(Math.Min(400, 100 + retry * 35)))
                        token.ThrowIfCancellationRequested();
                }
            }
            // Preserve creation, publish the new modification revision.
            // Once published do not observe a scheduler cancellation until
            // the caller has confirmed the catalog transaction.
            File.SetCreationTimeUtc(source, created);
            SourceRevisionPolicy.MarkWritten(source, modified);
            var obj = JsonNode.Parse(after.Json)!.AsObject();
            obj["SourceFile"] = source;
            var verified = after with { Json = obj.ToJsonString() };
            var ordinal = Interlocked.Increment(ref _samples);
            if (ordinal <= 8 || ordinal % 25 == 0)
                PCasaDiagnostics.WriteMessage("Metadata.Stage.Profile",
                    $"DownloadMs={download}; LocalReadEditMs={native}; VerifyMs={validation}; UploadMs={upload}; TransportVerifyMs={transport}; TotalMs={timer.ElapsedMilliseconds}; File={Path.GetFileName(source)}");
            if(beforeHash is not null)
                proof=new OriginalFileMutationReceipts.MetadataHashProof(source,beforeHash,candidateHash);
            return verified;
        }
        catch(Exception ex) when(validationPhase is not null &&
            ex is InvalidDataException or EndOfStreamException)
        {
            throw new MetadataIntegrityException(validationPhase,ex);
        }
        finally
        {
            foreach (var path in new[] {local,stage})
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { PCasaDiagnostics.Write("Metadata.Stage.Cleanup", ex); }
        }
    }

    private static byte[]? Copy(string source,string destination,bool fingerprint,CancellationToken token,long expectedLength)
    {
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,
            1024*1024,FileOptions.SequentialScan);
        using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,
            1024*1024,FileOptions.SequentialScan);
        var copied=ContentHashService.Copy(input,output,fingerprint,token);
        if(copied.Length!=expectedLength)throw new IOException("Source length changed during metadata copy.");
        output.Flush(true);
        token.ThrowIfCancellationRequested();
        return copied.Fingerprint;
    }

    private static Dictionary<string,string> Fields(ImageExifData data)
    {
        using var doc = JsonDocument.Parse(data.Json);
        return doc.RootElement.EnumerateObject().Where(p => p.Name != "SourceFile")
            .ToDictionary(p=>p.Name,p=>p.Value.ValueKind == JsonValueKind.String
                ? p.Value.GetString()! : p.Value.GetRawText(),StringComparer.Ordinal);
    }

    private static bool TryOrientationCommand(IReadOnlyList<string> commands,out int target)
    {
        const string prefix="-IFD0:Orientation#=";
        target=0;
        return commands.Count==1&&commands[0].StartsWith(prefix,StringComparison.Ordinal)&&
            int.TryParse(commands[0].AsSpan(prefix.Length),NumberStyles.None,CultureInfo.InvariantCulture,out target)&&
            target is >=1 and <=8;
    }

    // Only the disposable staging file may be passed here. Locate exactly
    // one EXIF APP1 and one valid inline orientation in IFD0, in either
    // byte order. No offsets are rewritten, no metadata is removed.
    // Complete the structural search before writing even a single byte.
    internal static bool TryPatchExistingOrientation(string scratch,int expected,int target,CancellationToken token)
    {
        if(expected is <1 or >8||target is <1 or >8)return false;
        using var stream=new FileStream(scratch,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
        if(stream.ReadByte()!=255||stream.ReadByte()!=216)return false;
        long valueOffset=-1;
        bool little=false,seenExif=false,foundScan=false;
        for(int segment=0;segment<512;segment++)
        {
            token.ThrowIfCancellationRequested();
            if(stream.ReadByte()!=255)return false;
            int marker;
            do{marker=stream.ReadByte();}while(marker==255);
            if(marker==218){foundScan=true;break;}
            if(marker<=0||marker==216||marker==217||marker==1||marker is >=208 and <=215)return false;
            int hi=stream.ReadByte(),lo=stream.ReadByte();
            if(hi<0||lo<0)return false;
            int length=(hi<<8)|lo;
            if(length<2||stream.Position+length-2>stream.Length)return false;
            long payloadOffset=stream.Position;
            if(marker!=225){stream.Position+=length-2;continue;}
            var payload=new byte[length-2];
            stream.ReadExactly(payload);
            if(!payload.AsSpan().StartsWith("Exif\0\0"u8))continue;
            if(seenExif)return false;
            seenExif=true;
            var tiff=payload.AsSpan(6);
            if(tiff.Length<8)return false;
            little=tiff[..2].SequenceEqual("II"u8);
            if(!little&&!tiff[..2].SequenceEqual("MM"u8))return false;
            ushort U16(ReadOnlySpan<byte> b)=>little?BinaryPrimitives.ReadUInt16LittleEndian(b):BinaryPrimitives.ReadUInt16BigEndian(b);
            uint U32(ReadOnlySpan<byte> b)=>little?BinaryPrimitives.ReadUInt32LittleEndian(b):BinaryPrimitives.ReadUInt32BigEndian(b);
            if(U16(tiff[2..])!=42)return false;
            uint first=U32(tiff[4..]);
            if(first<8||first>(uint)(tiff.Length-2))return false;
            int start=(int)first;
            int count=U16(tiff[start..]);
            if((long)start+2+12L*count+4>tiff.Length)return false;
            for(int i=0;i<count;i++)
            {
                int entry=start+2+12*i;
                if(U16(tiff[entry..])!=0x0112)continue;
                if(valueOffset>=0||U16(tiff[(entry+2)..])!=3||
                    U32(tiff[(entry+4)..])!=1||U16(tiff[(entry+8)..])!=expected)return false;
                valueOffset=payloadOffset+6+entry+8;
            }
        }
        if(!foundScan||!seenExif||valueOffset<0)return false;
        token.ThrowIfCancellationRequested();
        Span<byte> value=stackalloc byte[2];
        if(little)BinaryPrimitives.WriteUInt16LittleEndian(value,(ushort)target);
        else BinaryPrimitives.WriteUInt16BigEndian(value,(ushort)target);
        stream.Position=valueOffset;
        stream.Write(value);
        stream.Flush(true);
        return true;
    }

    internal static int Orientation(ImageExifData data) =>
        Fields(data).TryGetValue("IFD0:Orientation", out var raw) &&
        int.TryParse(raw, out var n) && n is >= 1 and <= 8 ? n : 1;

    private static void Verify(IReadOnlyList<string> commands, ImageExifData before,
        ImageExifData after, ExifToolKeywordWriter.Session.KeywordSnapshot beforeTags,
        ExifToolKeywordWriter.Session.KeywordSnapshot afterTags,bool regionEdit=false,JsonObject? expectedRegions=null,JsonArray? expectedHistory=null)
    {
        var old = Fields(before);
        var next = Fields(after);
        var requested = new Dictionary<string,List<string>>(StringComparer.Ordinal);
        foreach (var command in commands)
        {
            int at = command.IndexOf('=');
            if (at <= 1) throw new InvalidDataException("Unexpected metadata command.");
            string key = command[1..at].TrimEnd('#');
            if (!requested.TryGetValue(key,out var values)) requested[key] = values = new();
            values.Add(command[(at+1)..]);
        }
        if(!XmpFaceRegions.Equivalent(XmpFaceRegions.Structure(after.Json),
            regionEdit?expectedRegions:XmpFaceRegions.Structure(before.Json)))
            throw new InvalidDataException("XMP face region verification failed.");
        if(expectedHistory is not null&&!XmpFaceRegions.Equivalent(expectedHistory,XmpFaceRegions.HistoryStructure(after.Json)))
            throw new InvalidDataException("Archived XMP regions could not be verified.");
        bool relations=requested.TryGetValue("XMP-dc:Relation",out var relationValues);
        if(!PortableMediaRelations.Values(after.Json).ToHashSet(StringComparer.Ordinal)
            .SetEquals(relations?relationValues!.Where(x=>x.Length>0):PortableMediaRelations.Values(before.Json)))
            throw new InvalidDataException("XMP relation verification failed.");
        bool tags = requested.ContainsKey("XMP-dc:Subject") || requested.ContainsKey("IPTC:Keywords");
        bool gps = requested.Keys.Any(k => k.StartsWith("EXIF:GPS", StringComparison.Ordinal) ||
            k.StartsWith("XMP-exif:GPS", StringComparison.Ordinal));
        bool orientation = requested.ContainsKey("IFD0:Orientation");
        var dates = ProtectedExifDateTags.ProtectedTags.Where(t => requested.ContainsKey(t.WriteTag))
            .ToDictionary(t=>t.ReadTag,t=>requested[t.WriteTag].Single());
        static bool SetEquals(IEnumerable<string> a,IEnumerable<string> b) =>
            a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);
        if (!SetEquals(afterTags.Xmp, tags ? requested.GetValueOrDefault("XMP-dc:Subject",new()).Where(s=>s.Length>0) : beforeTags.Xmp) ||
            !SetEquals(afterTags.Iptc, tags ? requested.GetValueOrDefault("IPTC:Keywords",new()).Where(s=>s.Length>0) : beforeTags.Iptc))
            throw new InvalidDataException("JPEG keyword verification failed.");
        if (orientation && Orientation(after) != int.Parse(requested["IFD0:Orientation"].Single(),CultureInfo.InvariantCulture))
            throw new InvalidDataException("JPEG orientation verification failed.");
        if (gps)
        {
            double? Coordinate(string name, string reference, string negative)
            {
                if (!requested.TryGetValue("EXIF:"+name,out var values) ||
                    !double.TryParse(values.Single(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    return null;
                return requested.TryGetValue("EXIF:"+reference,out var sign) && sign.Single()==negative ? -value : value;
            }
            static bool Same(double? a,double? b) => a is null ? b is null :
                b is double x && Math.Abs(a.Value-x)<.0001;
            if (!Same(Coordinate("GPSLatitude","GPSLatitudeRef","S"),after.GpsLatitude) ||
                !Same(Coordinate("GPSLongitude","GPSLongitudeRef","W"),after.GpsLongitude))
                throw new InvalidDataException("JPEG GPS verification failed.");
        }
        foreach (var (writeTag,readTag) in ProtectedExifDateTags.ProtectedTags)
        {
            if (!dates.TryGetValue(readTag,out var value)) continue;
            var observed=next.GetValueOrDefault(readTag) ??
                next.GetValueOrDefault(ProtectedExifDateTags.AlternateReadTag(readTag));
            if (!ProtectedExifDateTags.SameProtectedTag(writeTag,
                value.Length==0?null:value, observed))
                throw new InvalidDataException("Requested image date not confirmed: "+readTag);
        }
        var explicitlyChangedDates=dates.Keys.SelectMany(key=>new[]{key,
            ProtectedExifDateTags.AlternateReadTag(key)}).ToHashSet(StringComparer.Ordinal);
        // Preserve all original EXIF fields except the specific requested
        // change and structural offsets which ExifTool must relocate.
        foreach (var (key,value) in old)
        {
            if (key==XmpFaceRegions.Tag || expectedHistory is not null&&key==XmpFaceRegions.HistoryTag || explicitlyChangedDates.Contains(key) || relations && key=="XMP-dc:Relation" || orientation && key=="IFD0:Orientation" ||
                gps && (key.StartsWith("GPS:",StringComparison.Ordinal) || key.StartsWith("XMP-exif:GPS",StringComparison.Ordinal)) ||
                key.EndsWith(":ThumbnailOffset",StringComparison.Ordinal) ||
                key.EndsWith(":ThumbnailLength",StringComparison.Ordinal) ||
                key.EndsWith(":PreviewImageStart",StringComparison.Ordinal) ||
                key.EndsWith(":PreviewImageLength",StringComparison.Ordinal)) continue;
            if (next.GetValueOrDefault(key) != value)
                throw new InvalidDataException("Unrequested JPEG metadata changed: "+key);
        }
        foreach (var (_,readTag) in ProtectedExifDateTags.ProtectedTags)
            if (!dates.ContainsKey(readTag) && old.GetValueOrDefault(readTag) != next.GetValueOrDefault(readTag))
                throw new InvalidDataException("Protected JPEG date changed: "+readTag);
    }

    // Parse the APP prefix only; hash the unchanged compressed scan and every
    // trailing embedded image. MPF offsets themselves legitimately move when
    // metadata length changes, so validate the referenced entries rather than
    // comparing raw MPF offsets.
    private static Picture Inspect(string path)
    {
        using var input = File.OpenRead(path);
        if(input.ReadByte()!=255 || input.ReadByte()!=216)
            throw new InvalidDataException("Missing JPEG SOI.");
        var protectedApp = new List<string>();
        var mpf = new List<string>();
        bool foundMpf = false;
        for(int count=0;count<512 && input.Position<16*1024*1024;count++)
        {
            long markerStart=input.Position;
            if(input.ReadByte()!=255) break;
            int marker; do {marker=input.ReadByte();} while(marker==255);
            if(marker==218)
            {
                input.Position=markerStart;
                return new Picture(SHA256.HashData(input),protectedApp.Order().ToArray(),mpf.ToArray());
            }
            int hi=input.ReadByte(),lo=input.ReadByte();
            int len=(hi<<8)+lo-2;
            if(marker<=0 || hi<0 || lo<0 || len<0 || input.Position+len>input.Length)
                break;
            long pos=input.Position;
            var chunk=new byte[len]; input.ReadExactly(chunk);
            if(marker==226 && chunk.AsSpan().StartsWith("MPF\0"u8))
            {
                if(foundMpf) throw new InvalidDataException("Multiple MPF indexes.");
                foundMpf=true;
                mpf.AddRange(MpfEntries(input,chunk,pos+4));
            }
            else if(!(marker==225 && (chunk.AsSpan().StartsWith("Exif\0\0"u8) ||
                 chunk.AsSpan().StartsWith("http://ns.adobe.com/xap/1.0/"u8) ||
                 chunk.AsSpan().StartsWith("http://ns.adobe.com/xmp/extension/"u8))) &&
                 !(marker==237 && chunk.AsSpan().StartsWith("Photoshop 3.0\0"u8)))
                protectedApp.Add(marker.ToString("X2")+":"+Convert.ToHexString(SHA256.HashData(chunk)));
        }
        throw new InvalidDataException("JPEG header is invalid or unsupported.");
    }

    private static IEnumerable<string> MpfEntries(FileStream stream,byte[] bytes,long tiffStart)
    {
        var data=bytes.AsSpan(4);
        bool le=data.StartsWith("II"u8);
        if(data.Length<8 || !le&&!data.StartsWith("MM"u8))
            throw new InvalidDataException("Invalid MPF byte order.");
        ushort U16(ReadOnlySpan<byte> s)=>le?BinaryPrimitives.ReadUInt16LittleEndian(s):BinaryPrimitives.ReadUInt16BigEndian(s);
        uint U32(ReadOnlySpan<byte> s)=>le?BinaryPrimitives.ReadUInt32LittleEndian(s):BinaryPrimitives.ReadUInt32BigEndian(s);
        if(U16(data[2..])!=42) throw new InvalidDataException("Invalid MPF TIFF.");
        int offset=checked((int)U32(data[4..]));
        if(offset<8 || offset>data.Length-2) throw new InvalidDataException("Invalid MPF IFD.");
        int count=U16(data[offset..]);
        if(count>256 || offset+2+12L*count+4>data.Length) throw new InvalidDataException("Invalid MPF IFD.");
        int images=0,entryOffset=0,entryBytes=0;
        for(int i=0;i<count;i++)
        {
            var entry=data.Slice(offset+2+i*12,12);
            switch(U16(entry))
            {
                case 0xb001: images=checked((int)U32(entry[8..]));break;
                case 0xb002: entryBytes=checked((int)U32(entry[4..]));entryOffset=checked((int)U32(entry[8..]));break;
            }
        }
        if(images<2 || images>128 || entryBytes!=16*images ||
            entryOffset<0 || entryOffset>data.Length-entryBytes)
            throw new InvalidDataException("Unsupported MPF index.");
        var result=new List<string>();
        long restore=stream.Position;
        for(int i=0;i<images;i++)
        {
            var e=data.Slice(entryOffset+16*i,16);
            uint attribute=U32(e),size=U32(e[4..]),relative=U32(e[8..]);
            uint dependencies=U32(e[12..]);
            if(i==0)
            {
                if(relative!=0 || size<4 || size>stream.Length)
                    throw new InvalidDataException("Invalid primary MPF entry.");
                result.Add($"{attribute:X8}:{dependencies:X8}");
                continue;
            }
            long start=tiffStart+relative;
            if(relative==0 || size<4 || start<restore || start>stream.Length-size)
                throw new InvalidDataException("Invalid secondary MPF entry.");
            stream.Position=start;
            if(stream.ReadByte()!=255 || stream.ReadByte()!=216)
                throw new InvalidDataException("MPF entry does not reference JPEG SOI.");
            stream.Position=start+size-2;
            if(stream.ReadByte()!=255 || stream.ReadByte()!=217)
                throw new InvalidDataException("MPF entry does not reference JPEG EOI.");
            // Tail hash includes secondary bytes; relative-to-end position is
            // invariant to relocation of APP headers.
            result.Add($"{attribute:X8}:{dependencies:X8}:{size}:{stream.Length-start}");
        }
        stream.Position=restore;
        return result;
    }
}

