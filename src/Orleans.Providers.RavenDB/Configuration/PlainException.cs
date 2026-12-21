using Raven.Client.Exceptions;

namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Orleans serializes an exception that crosses a grain call, and only exceptions of its allowed namespaces
    /// (Microsoft, System and Azure by default): a RavenDB exception as the inner exception would reach the caller as a
    /// CodecNotFoundException. So RavenDB's exception travels as a plain exception with its type and message.
    /// </summary>
    internal static class PlainException
    {
        public static Exception From(RavenException exception) =>
            new($"{exception.GetType().FullName}: {exception.Message}");
    }
}
