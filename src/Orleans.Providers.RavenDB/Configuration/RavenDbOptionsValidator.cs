namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Validates the options of a named RavenDB provider.
    /// </summary>
    /// <typeparam name="TOptions">The provider's options type.</typeparam>
    public sealed class RavenDbOptionsValidator<TOptions> : IConfigurationValidator
        where TOptions : RavenDbOptions
    {
        private readonly TOptions _options;
        private readonly string _name;

        /// <summary>
        /// Initializes a new instance of the <see cref="RavenDbOptionsValidator{TOptions}"/> class.
        /// </summary>
        /// <param name="options">The options to validate.</param>
        /// <param name="name">The provider name.</param>
        public RavenDbOptionsValidator(TOptions options, string name)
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
                        $"Invalid {typeof(TOptions).Name} for '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required when the {nameof(RavenDbOptions.DocumentStore)} has no default database.");

                return;
            }

            if (string.IsNullOrEmpty(_options.DatabaseName))
                throw new OrleansConfigurationException(
                    $"Invalid {typeof(TOptions).Name} for '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");

            if (_options.Urls is null || _options.Urls.Length == 0)
                throw new OrleansConfigurationException(
                    $"Invalid {typeof(TOptions).Name} for '{_name}': {nameof(RavenDbOptions.Urls)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");
        }
    }
}
