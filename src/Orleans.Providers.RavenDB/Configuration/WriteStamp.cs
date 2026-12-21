using Raven.Client.Documents.Session;

namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// The session skips saving an unchanged document, so writing the same values would keep its change vector (the ETag).
    /// Orleans expects a new ETag after every write, so each write bumps a counter in the document's metadata.
    /// </summary>
    internal static class WriteStamp
    {
        private const string MetadataKey = "Orleans-Write-Stamp";

        public static void Bump(IMetadataDictionary metadata)
        {
            var stamp = metadata.ContainsKey(MetadataKey) ? metadata.GetLong(MetadataKey) : 0;
            metadata[MetadataKey] = stamp + 1;
        }
    }
}
