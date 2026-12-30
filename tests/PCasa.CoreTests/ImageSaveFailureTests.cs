using System.IO;
using PCasa.App.Data;
using PCasa.App.Services;

internal static class ImageSaveFailureTests
{
    internal static async Task Run(string dir)
    {
        var database = new LocalDatabase(Path.Combine(dir, "failed-image-save.db"));
        database.Initialize();
        var journal = new DurablePackageJournal(database);
        var successfulSteps = 0;
        var legacy="image:edit:legacy-failed";
        var published="image:edit:legacy-candidate";
        journal.Put(legacy,"image-edit-v2","{\"Fingerprint\":{\"OriginalHash\":\"source\"}}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        journal.Defer(legacy,0,"Invalid EXIF orientation.",manualOnly:true);
        journal.Put(published,"image-edit-v2","{\"Fingerprint\":{\"CandidateHash\":\"candidate\"}}",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        journal.Defer(published,0,"Uncertain publication",manualOnly:true);

        SchedulerTaskPackage BuildImageEdit(string key, string payload)
        {
            if(payload=="factory")throw new InvalidDataException("Malformed edit recipe.");
            var package = new SchedulerTaskPackage(key);
            package.AddStep(_ =>
            {
                if (payload == "locked")
                    throw new IOException("Simulated Windows file sharing violation.",unchecked((int)0x80070020));
                if(payload=="invalid"||payload=="{\"invalid\":true}")throw new InvalidDataException("Invalid EXIF orientation.");
                if(payload=="dependency")throw new DurablePackageRetryException("Earlier file operation",fileDependency:true);
                successfulSteps++;
                return Task.CompletedTask;
            });
            return package;
        }

        await using var scheduler = new PCasaScheduler();
        foreach(var type in new[]{"image-edit-v1","image-edit-v2","external-commit-v1","external-batch-commit-v1"})
            scheduler.RegisterDurablePackageType(type, BuildImageEdit);
        scheduler.EnableDurablePackages(database);
        if(journal.Pending().Any(row=>row.Key==legacy)||
           !journal.Pending().Any(row=>row.Key==published))
            throw new Exception("Startup did not distinguish terminal legacy failures from publication receipts.");

        foreach(var type in new[]{"image-edit-v1","image-edit-v2"})
        foreach(var failure in new[]{"locked","invalid","factory"})
        {
            var key="image:edit:"+type+":"+failure;
            try
            {
                await scheduler.EnqueueDurableRecipeAsync(key,type,failure,
                    SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
                throw new Exception("Test image edit unexpectedly succeeded.");
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException) { }

            if(journal.Pending().Any(row=>row.Key==key))
                throw new Exception("Failed image save remained an active durable task: "+key);
            using var db=database.OpenConnection();
            using var command=db.CreateCommand();
            command.CommandText="SELECT state,error FROM scheduler_packages WHERE package_key=$key;";
            command.Parameters.AddWithValue("$key",key);
            using var row=command.ExecuteReader();
            if(!row.Read()||row.GetString(0)!="failed"||row.IsDBNull(1))
                throw new Exception("Failed image save lost its terminal audit record.");
        }

        foreach(var type in new[]{"external-commit-v1","external-batch-commit-v1"})
        {
            var key="external:failed:"+type;
            try
            {
                await scheduler.EnqueueDurableRecipeAsync(key,type,"{\"invalid\":true}",
                    SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
                throw new Exception("Test external save unexpectedly succeeded.");
            }
            catch(InvalidDataException){}
            if(journal.Pending().Any(row=>row.Key==key))
                throw new Exception("Failed external publication remained an active durable task.");
        }

        // A genuine dependency wait is not a failed save and cannot prevent
        // unrelated work. Its original cursor/identity must stay recoverable.
        var dependency="image:edit:dependency";
        try
        {
            await scheduler.EnqueueDurableRecipeAsync(dependency,"image-edit-v2","dependency",
                SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
            throw new Exception("Dependency unexpectedly completed.");
        }
        catch(DurablePackageRetryException) { }
        if(!journal.Pending().Any(row=>row.Key==dependency&&row.State=="deferred"))
            throw new Exception("A real dependency wait was retired as a terminal failure.");

        await scheduler.EnqueueDurableRecipeAsync("image:edit:manual-retry","image-edit-v2","success",
            SchedulerPriority.ManualAction,SchedulerWorkKind.Catalog);
        if(successfulSteps!=1||journal.Pending().Any(row=>row.Key=="image:edit:manual-retry"))
            throw new Exception("Fresh manual save did not recover after terminal failure.");
        Console.WriteLine("PASS: Both image-save generations terminate real errors, preserve receipts/waits and permit fresh manual saves.");
    }
}
