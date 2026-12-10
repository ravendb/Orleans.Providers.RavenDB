namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Configuration options for the RavenDB transactional state storage.
    /// </summary>
    public class RavenDbTransactionalStateOptions : RavenDbOptions
    {
        /// <summary>
        /// Whether each store runs in a cluster-wide transaction. Defaults to <see langword="true"/>.
        /// </summary>
        /// <remarks>
        /// A cluster-wide transaction is checked by the whole RavenDB cluster, so two writes to the same state through
        /// different nodes can't both succeed. Set it to <see langword="false"/> only for a single-node database: a
        /// single-node transaction is faster, but its concurrency check runs on one node, so on a multi-node database
        /// a committed transaction can be lost when two nodes accept conflicting writes.
        /// </remarks>
        public bool UseClusterWideTransactions { get; set; } = true;
    }
}
