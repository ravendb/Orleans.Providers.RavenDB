namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Configuration options for the RavenDB transactional state storage.
    /// </summary>
    public class RavenDbTransactionalStateOptions : RavenDbOptions
    {
        /// <summary>
        /// Whether stores and loads use cluster-wide transactions. Defaults to <see langword="true"/>.
        /// </summary>
        /// <remarks>
        /// A cluster-wide transaction is checked by the whole RavenDB cluster, so two writes to the same state through
        /// different nodes can't both succeed. A load also sends one, which changes nothing, so that it doesn't read an old
        /// copy from a node that lags behind. Stores and loads therefore need a majority of the cluster's nodes.
        /// Set it to <see langword="false"/> only for a single-node database: a single-node transaction is faster, but its
        /// concurrency check runs on one node, so on a multi-node database a committed transaction can be lost when two
        /// nodes accept conflicting writes.
        /// </remarks>
        public bool UseClusterWideTransactions { get; set; } = true;
    }
}
