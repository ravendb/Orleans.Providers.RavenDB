using Newtonsoft.Json;
using Orleans.GrainReferences;
using Orleans.Serialization;

namespace Orleans.Providers.RavenDb.Transactions
{
    /// <summary>
    /// Orleans' grain reference JSON converter, extended to read a JSON <c>null</c> as a null reference.
    /// </summary>
    /// <remarks>
    /// Transaction participants can have no grain reference. Orleans' own JSON settings never write that null (they
    /// ignore null values), but RavenDB's serializer does, and Orleans' converter can't read it back.
    /// </remarks>
    public sealed class NullSafeGrainReferenceJsonConverter(GrainReferenceActivator referenceActivator)
        : GrainReferenceJsonConverter(referenceActivator)
    {
        /// <inheritdoc/>
        public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) =>
            // The base signature says non-null, but Newtonsoft accepts null from a converter for a reference type.
            reader.TokenType == JsonToken.Null ? null! : base.ReadJson(reader, objectType, existingValue, serializer);
    }
}
