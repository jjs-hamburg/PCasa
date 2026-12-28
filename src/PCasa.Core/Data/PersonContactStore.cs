using System.Text.Json;
using Microsoft.Data.Sqlite;
using PCasa.App.Services;

namespace PCasa.App.Data;

public sealed class PersonContactStore(LocalDatabase database,bool recordFaceRegions=false)
{
    public List<FaceRegionJournal.Recorded> RegionWrites {get;}=new();
    public sealed record State
    {
        public long Revision {get;init;}
        public string Source {get;init;}="";
        public string ExternalId {get;init;}="";
        public int ReadVersion {get;init;}
        // One-time import of the pre-CardDAV title-image representation.
        // Persist independently of the current CardDAV source.
        public bool LegacyPhotoChecked {get;init;}
        public Dictionary<string,ContactValue[]> Values {get;init;}=new(StringComparer.Ordinal);
        public Dictionary<string,ContactValue[]> Remote {get;init;}=new(StringComparer.Ordinal);
        public string LocalName {get;init;}="";
        public string RemoteName {get;init;}="";
        public bool KeepDistinctNames {get;init;}
        public Dictionary<string,string> AcceptedGedcom {get;init;}=new(StringComparer.Ordinal);
        public string[] CardConflicts {get;init;}=Array.Empty<string>();
        public Dictionary<string,ContactValue[]> CardCandidates {get;init;}=new(StringComparer.Ordinal);
        public string CardNameCandidate {get;init;}="";
    }
    public State Read(long personId,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT revision,data FROM person_contact_data WHERE person_id=$id";
        cmd.Parameters.AddWithValue("$id",personId);
        using var rows=cmd.ExecuteReader();
        return rows.Read()?(JsonSerializer.Deserialize<State>(rows.GetString(1))??new()) with {Revision=rows.GetInt64(0)}:new();
    }
    // Revision fence: a stale contact dialog must never overwrite a later sync.
    public bool Write(long id,State state,CancellationToken token=default)=>Write(id,state,null,null,token);
    public bool Write(long id,State state,PersonRegister.Details? expected,(string Given,string Family)? rename,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var admission=database.EnterCatalogWrite(manual:rename is not null,token:token);
        using var db=database.OpenConnection();using var tx=db.BeginTransaction();using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT COALESCE((SELECT revision FROM person_contact_data WHERE person_id=$id),0)";
        cmd.Parameters.AddWithValue("$id",id);
        if(Convert.ToInt64(cmd.ExecuteScalar())!=state.Revision)return false;
        if(expected is not null)
        {
            cmd.CommandText="SELECT tag,given_name,family_name FROM face_people WHERE id=$id AND tag_key IS NOT NULL AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=$id)";
            using(var row=cmd.ExecuteReader())
                if(!row.Read()||row.GetString(0)!=expected.Tag||(row.IsDBNull(1)?null:row.GetString(1))!=expected.GivenName||
                    (row.IsDBNull(2)?null:row.GetString(2))!=expected.FamilyName)return false;
            cmd.CommandText="SELECT provider,source_key,external_id FROM face_external_links WHERE person_id=$id ORDER BY provider,source_key,external_id";
            var links=new List<PersonRegister.Link>();using(var rows=cmd.ExecuteReader())while(rows.Read())links.Add(new(rows.GetString(0),rows.GetString(1),rows.GetString(2)));
            if(!links.SequenceEqual(expected.Links))return false;
        }
        var regionCapture=rename is not null&&recordFaceRegions?FaceRegionJournal.People(db,tx,new[]{id}):null;
        if(rename is { } parts)FacePersonOperations.RenameInTransaction(db,tx,id,PersonName.Compose(parts.Given,parts.Family),parts.Given,parts.Family,token);
        cmd.CommandText="""
            INSERT INTO person_contact_data(person_id,revision,data)
            SELECT $id,$revision,$data WHERE EXISTS(SELECT 1 FROM face_people WHERE id=$id AND tag_key IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=$id))
            ON CONFLICT(person_id) DO UPDATE SET revision=excluded.revision,data=excluded.data
            """;
        cmd.Parameters.AddWithValue("$revision",state.Revision+1);
        cmd.Parameters.AddWithValue("$data",JsonSerializer.Serialize(state with {Revision=0}));
        bool changed=cmd.ExecuteNonQuery()>0;if(!changed)return false;token.ThrowIfCancellationRequested();
        var regions=regionCapture?.Record(db,tx);tx.Commit();
        if(regions is not null)RegionWrites.Add(regions);
        admission.Dispose();
        if(rename is not null)database.NotifyFaceMembershipCommitted(new[]{id});
        return true;
    }
    public IReadOnlyList<(long Id,string ExternalId)> Linked(string source,CancellationToken token=default)
    {
        using var db=database.OpenConnection();using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT l.person_id,l.external_id FROM face_external_links l JOIN face_people p ON p.id=l.person_id
            WHERE l.provider='carddav' AND l.source_key=$source AND p.tag_key IS NOT NULL
            AND NOT EXISTS(SELECT 1 FROM face_person_tag_opt_out o WHERE o.person_id=p.id)
            ORDER BY l.person_id
            """;
        cmd.Parameters.AddWithValue("$source",source);
        var list=new List<(long,string)>();using var rows=cmd.ExecuteReader();
        while(rows.Read()){token.ThrowIfCancellationRequested();list.Add((rows.GetInt64(0),rows.GetString(1)));}
        return list;
    }
}
