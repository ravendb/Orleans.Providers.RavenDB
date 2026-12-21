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
        /// Without a <see cref="RavenDbOptions.DocumentStore"/>, requires at least one URL. Requires a database:
        /// <see cref="RavenDbOptions.DatabaseName"/> or the default database of the document store.
        /// </summary>
        public void ValidateConfiguration()
        {
            if (_options.DocumentStore is null && (_options.Urls is null || _options.Urls.Length == 0))
                throw new OrleansConfigurationException(
                    $"Invalid {typeof(TOptions).Name} for '{_name}': {nameof(RavenDbOptions.Urls)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");

            if (string.IsNullOrEmpty(_options.GetDatabaseName()))
                throw new OrleansConfigurationException(
                    $"Invalid {typeof(TOptions).Name} for '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required unless the {nameof(RavenDbOptions.DocumentStore)} has a default database.");
        }
    }
}
