using Orleans.Runtime;

namespace Orleans.Providers.RavenDb.GrainDirectory
{
    /// <summary>
    /// The value of a grain directory compare-exchange entry.
    /// </summary>
    internal sealed class GrainDirectoryEntry
    {
        /// <summary>
        /// The grain ID; the key holds only its hash, so this keeps entries readable.
        /// </summary>
        public string? GrainId { get; set; }

        public string? SiloAddress { get; set; }

        public string? ActivationId { get; set; }

        public long MembershipVersion { get; set; }

        public static GrainDirectoryEntry From(GrainAddress address) => new()
        {
            GrainId = address.GrainId.ToString(),
            SiloAddress = address.SiloAddress?.ToParsableString(),
            ActivationId = address.ActivationId.ToParsableString(),
            MembershipVersion = address.MembershipVersion.Value
        };

        public GrainAddress ToGrainAddress(Runtime.GrainId grainId) => new()
        {
            GrainId = grainId,
            SiloAddress = SiloAddress is null ? null : Runtime.SiloAddress.FromParsableString(SiloAddress),
            ActivationId = Runtime.ActivationId.FromParsableString(ActivationId!),
            MembershipVersion = new MembershipVersion(MembershipVersion)
        };
    }
}
