using Orleans.Runtime;

namespace Orleans.Providers.RavenDb.GrainDirectory
{
    /// <summary>
    /// The value of a grain directory compare-exchange entry.
    /// </summary>
    internal sealed class GrainDirectoryEntry
    {
        public string SiloAddress { get; set; } = null!;

        public string ActivationId { get; set; } = null!;

        public long MembershipVersion { get; set; }

        public static GrainDirectoryEntry From(GrainAddress address) => new()
        {
            SiloAddress = address.SiloAddress!.ToParsableString(),
            ActivationId = address.ActivationId.ToParsableString(),
            MembershipVersion = address.MembershipVersion.Value
        };

        public GrainAddress ToGrainAddress(GrainId grainId) => new()
        {
            GrainId = grainId,
            SiloAddress = Runtime.SiloAddress.FromParsableString(SiloAddress),
            ActivationId = Runtime.ActivationId.FromParsableString(ActivationId),
            MembershipVersion = new MembershipVersion(MembershipVersion)
        };
    }
}
