namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Validates <see cref="RavenDbTransactionalStateOptions"/> for a named transactional state storage.
    /// </summary>
    public sealed class RavenDbTransactionalStateOptionsValidator : IConfigurationValidator
    {
        private readonly RavenDbTransactionalStateOptions _options;
        private readonly string _name;

        /// <summary>
        /// Initializes a new instance of the <see cref="RavenDbTransactionalStateOptionsValidator"/> class.
        /// </summary>
        /// <param name="options">The options to validate.</param>
        /// <param name="name">The transactional state storage name.</param>
        public RavenDbTransactionalStateOptionsValidator(RavenDbTransactionalStateOptions options, string name)
        {
            _options = options;
            _name = name;
        }

        /// <summary>
        /// Requires a database: <see cref="RavenDbOptions.DatabaseName"/> or the default database of the
        /// <see cref="RavenDbOptions.DocumentStore"/>. Without a document store, also requires at least one URL.
        /// </summary>
        public void ValidateConfiguration()
        {
            if (_options.DocumentStore is not null)
            {
                if (string.IsNullOrEmpty(_options.DatabaseName) && string.IsNullOrEmpty(_options.DocumentStore.Database))
                    throw new OrleansConfigurationException(
                        $"Invalid {nameof(RavenDbTransactionalStateOptions)} for transactional state storage '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required when the {nameof(RavenDbOptions.DocumentStore)} has no default database.");

                return;
            }

            if (string.IsNullOrEmpty(_options.DatabaseName))
                throw new OrleansConfigurationException(
                    $"Invalid {nameof(RavenDbTransactionalStateOptions)} for transactional state storage '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");

            if (_options.Urls is null || _options.Urls.Length == 0)
                throw new OrleansConfigurationException(
                    $"Invalid {nameof(RavenDbTransactionalStateOptions)} for transactional state storage '{_name}': {nameof(RavenDbOptions.Urls)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");
        }
    }
}
