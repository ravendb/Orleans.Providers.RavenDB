using System.Buffers;
using System.Security.Cryptography;
using Orleans.Runtime;

namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Builds RavenDB keys from grain IDs. RavenDB document IDs and compare-exchange keys are case-insensitive and
    /// limited in length, while grain IDs are case-sensitive and unbounded, so keys hold a SHA-256 hash of the grain ID
    /// (64 lower-case hex characters) instead of the grain ID itself.
    /// </summary>
    internal static class GrainIdHash
    {
        private const int StackallocThreshold = 512;

        /// <summary>
        /// Returns <paramref name="prefix"/> followed by the hash of <paramref name="grainId"/>.
        /// </summary>
        // The hash input is the grain ID's raw bytes: its type, '/', then its key.
        public static string AppendTo(string prefix, GrainId grainId)
        {
            var type = grainId.Type.AsSpan();
            var grainKey = grainId.Key.AsSpan();
            var length = type.Length + 1 + grainKey.Length;

            byte[]? rented = null;
            Span<byte> buffer = length <= StackallocThreshold
                ? stackalloc byte[length]
                : rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                type.CopyTo(buffer);
                buffer[type.Length] = (byte)'/';
                grainKey.CopyTo(buffer[(type.Length + 1)..]);

                Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
                SHA256.HashData(buffer[..length], hash);

                Span<char> hex = stackalloc char[SHA256.HashSizeInBytes * 2];
                Convert.TryToHexStringLower(hash, hex, out _);

                return string.Concat(prefix.AsSpan(), hex);
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
