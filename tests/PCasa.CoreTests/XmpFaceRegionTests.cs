using System.Text.Json.Nodes;
using PCasa.App.Services;

internal static class XmpFaceRegionTests
{
    internal static void Run()
    {
        var face=new XmpFaceRegions.Region("0012, Müller | [Jr.]",.13,.22,.19,.28);
        for(int orientation=1;orientation<=8;orientation++)
        {
            var stored=XmpFaceRegions.Orient(face,orientation,true);
            if(!XmpFaceRegions.Same(face,XmpFaceRegions.Orient(stored,orientation)))
                throw new Exception("Face region orientation round-trip: "+orientation);
            var metadata=new JsonObject{["File:ImageWidth"]=800,["File:ImageHeight"]=600,["IFD0:Orientation"]=orientation};
            var external=new JsonObject{
                ["AppliedToDimensions"]=new JsonObject{["W"]="800",["H"]="600",["Unit"]="pixel"},
                ["RegionList"]=new JsonArray(new JsonObject{["Name"]="existing external region",["Type"]="Pet",
                    ["Area"]=new JsonObject{["X"]=".5",["Y"]=".5",["W"]=".2",["H"]=".2",["Unit"]="normalized"}})};
            metadata[XmpFaceRegions.Tag]=external.DeepClone();
            var written=XmpFaceRegions.Apply(metadata.ToJsonString(),[],[face])!;
            metadata[XmpFaceRegions.Tag]=written.DeepClone();
            if(!XmpFaceRegions.Same(face,XmpFaceRegions.Read(metadata.ToJsonString()).Single())||
               !XmpFaceRegions.Equivalent(written["RegionList"]![0],external["RegionList"]![0])||
               !XmpFaceRegions.Equivalent(written,XmpFaceRegions.Apply(metadata.ToJsonString(),[],[face])))
                throw new Exception("Face region import, external preservation or replay failed.");
            var renamed=face with {Name="Christina"};
            metadata[XmpFaceRegions.Tag]=XmpFaceRegions.Apply(metadata.ToJsonString(),[face],[renamed]);
            if(!XmpFaceRegions.Same(renamed,XmpFaceRegions.Read(metadata.ToJsonString()).Single()))
                throw new Exception("Face region correction failed.");
            if(!XmpFaceRegions.Equivalent(external,XmpFaceRegions.Apply(metadata.ToJsonString(),[renamed],[])))
                throw new Exception("Removing a confirmed region changed an independent region.");
            metadata["File:ImageWidth"]=999;
            if(XmpFaceRegions.Read(metadata.ToJsonString()).Length!=0)
                throw new Exception("Mismatched applied dimensions must never be guessed.");
        }
        // A crop uses the actual integer render bounds, not the requested
        // fractional UI rectangle; retain only the intersecting face area.
        var source=new JsonObject{["File:ImageWidth"]=1000,["File:ImageHeight"]=800,["IFD0:Orientation"]=1};
        var inside=new XmpFaceRegions.Region("Inside",.3,.3,.2,.2);
        var partial=new XmpFaceRegions.Region("Partial",.1,.2,.2,.2);
        var outside=new XmpFaceRegions.Region("Outside",.8,.8,.1,.1);
        source[XmpFaceRegions.Tag]=XmpFaceRegions.Apply(source.ToJsonString(),[],[inside,partial,outside]);
        var crop=new ImageGeometry(1000,800);crop.Crop(200,160,400,400);
        var transformed=XmpFaceRegions.Transform(source.ToJsonString(),crop,400,400)!;
        var output=new JsonObject{["File:ImageWidth"]=400,["File:ImageHeight"]=400,[XmpFaceRegions.Tag]=transformed};
        var mapped=XmpFaceRegions.Read(output.ToJsonString());
        if(mapped.Length!=2||!XmpFaceRegions.Same(mapped.Single(r=>r.Name=="Inside"),new("Inside",.25,.2,.5,.4))||
            !XmpFaceRegions.Same(mapped.Single(r=>r.Name=="Partial"),new("Partial",0,0,.25,.4)))
            throw new Exception("Crop must clip partial face regions, discard outside regions and update applied dimensions.");
        // A stale coordinate space must be archived, not applied as if it
        // were the current picture. Even when the result dimensions equal
        // the stale dimensions, only independently verified faces are active.
        var stale=source.DeepClone().AsObject();
        var staleInfo=stale[XmpFaceRegions.Tag]!.AsObject();
        staleInfo["AppliedToDimensions"]!["W"]="400";staleInfo["AppliedToDimensions"]!["H"]="400";
        var priorHistory=new JsonObject{["Action"]="created",["SoftwareAgent"]="Other editor"};
        stale[XmpFaceRegions.HistoryTag]=new JsonArray(priorHistory.DeepClone());
        var recovered=XmpFaceRegions.PrepareTransform(stale.ToJsonString(),crop,400,400,[inside]);
        if(recovered.History?.Count!=2||!XmpFaceRegions.Equivalent(priorHistory,recovered.History[0])||
            !XmpFaceRegions.Equivalent(staleInfo,XmpFaceRegions.ArchivedRegion(recovered.History[1]))||
            recovered.Regions is null)
            throw new Exception("Stale XMP geometry archive did not preserve original metadata.");
        var safeOutput=new JsonObject{["File:ImageWidth"]=400,["File:ImageHeight"]=400,[XmpFaceRegions.Tag]=recovered.Regions};
        if(!XmpFaceRegions.Same(XmpFaceRegions.Read(safeOutput.ToJsonString()).Single(),new("Inside",.25,.2,.5,.4)))
            throw new Exception("Unverified stale region became an active face.");
        if(XmpFaceRegions.PrepareTransform(stale.ToJsonString(),crop,400,400).Regions is not null)
            throw new Exception("Stale positions were guessed without a verified observation.");
        // Undefined EXIF flags have no pixel transform, exactly as the
        // viewer decodes them. Valid stored regions still map correctly.
        foreach(JsonNode? undefined in new JsonNode?[]{null,JsonValue.Create(0),JsonValue.Create(9),JsonValue.Create(-1),JsonValue.Create("invalid")})
        {
            var invalid=source.DeepClone().AsObject();
            invalid["IFD0:Orientation"]=undefined;
            var corrected=XmpFaceRegions.PrepareTransform(invalid.ToJsonString(),crop,400,400);
            if(corrected.History is not null||!XmpFaceRegions.Equivalent(transformed,corrected.Regions))
                throw new Exception("Undefined orientation changed the actual decoded coordinate space.");
        }
        var rotate=new ImageGeometry(1000,800);rotate.RotateQuarter(1);
        if(!XmpFaceRegions.Same(rotate.Map(inside)!,XmpFaceRegions.Orient(inside,6)))
            throw new Exception("Renderer quarter-turn geometry disagrees with EXIF orientation.");
        var straighten=new ImageGeometry(1000,800);straighten.Straighten(600,480,Math.Sin(Math.PI/6),Math.Cos(Math.PI/6));
        if(straighten.Map(new("Corner",0,0,.01,.01)) is not null||straighten.Map(new("Centre",.45,.45,.1,.1)) is not { } centre||
            Math.Abs(centre.X+centre.Width/2-.5)>1e-8||Math.Abs(centre.Y+centre.Height/2-.5)>1e-8)
            throw new Exception("Straighten geometry must clip cropped corners and preserve the centre.");
        crop.RotateQuarter(3);
        if(crop.Map(outside) is not null)throw new Exception("Subsequent rotation resurrected clipped pixels.");

        // Independent expected orientation (round-trips alone could both
        // use the wrong transform). Rotate a stored asymmetric rectangle 90° CW.
        var box=new XmpFaceRegions.Region("A",.1,.2,.3,.4);
        var expected=new XmpFaceRegions.Region("A",.4,.1,.4,.3);
        if(!XmpFaceRegions.Same(expected,XmpFaceRegions.Orient(box,6))||
           XmpFaceRegions.SupportsPath("camera.ARW")||XmpFaceRegions.SupportsPath("picture.tiff"))
            throw new Exception("Orientation or unverified-format policy regression.");
    }
}
