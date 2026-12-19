namespace WorkshopModManager;

// For presentation, monitoring and structural inspection only. Never authorize a write
// from an observational read. An exclusive external open can still conflict with any
// real reader; release each stream before handing control to Steam.
internal static class WorkshopObservation
{
    internal static FileStream Open(string file)=>new(file,FileMode.Open,FileAccess.Read,
        FileShare.ReadWrite|FileShare.Delete,131072,FileOptions.SequentialScan);
}
