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
        // Independent expected orientation (round-trips alone could both
        // use the wrong transform). Rotate a stored asymmetric rectangle 90° CW.
        var box=new XmpFaceRegions.Region("A",.1,.2,.3,.4);
        var expected=new XmpFaceRegions.Region("A",.4,.1,.4,.3);
        if(!XmpFaceRegions.Same(expected,XmpFaceRegions.Orient(box,6))||
           XmpFaceRegions.SupportsPath("camera.ARW")||XmpFaceRegions.SupportsPath("picture.tiff"))
            throw new Exception("Orientation or unverified-format policy regression.");
    }
}
