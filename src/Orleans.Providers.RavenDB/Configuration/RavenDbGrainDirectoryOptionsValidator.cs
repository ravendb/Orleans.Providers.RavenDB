namespace Orleans.Providers.RavenDb.Configuration
{
    /// <summary>
    /// Validates <see cref="RavenDbGrainDirectoryOptions"/> for a named grain directory.
    /// </summary>
    public sealed class RavenDbGrainDirectoryOptionsValidator : IConfigurationValidator
    {
        private readonly RavenDbGrainDirectoryOptions _options;
        private readonly string _name;

        /// <summary>
        /// Initializes a new instance of the <see cref="RavenDbGrainDirectoryOptionsValidator"/> class.
        /// </summary>
        /// <param name="options">The options to validate.</param>
        /// <param name="name">The grain directory name.</param>
        public RavenDbGrainDirectoryOptionsValidator(RavenDbGrainDirectoryOptions options, string name)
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
                        $"Invalid {nameof(RavenDbGrainDirectoryOptions)} for grain directory '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required when the {nameof(RavenDbOptions.DocumentStore)} has no default database.");

                return;
            }

            if (string.IsNullOrEmpty(_options.DatabaseName))
                throw new OrleansConfigurationException(
                    $"Invalid {nameof(RavenDbGrainDirectoryOptions)} for grain directory '{_name}': {nameof(RavenDbOptions.DatabaseName)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");

            if (_options.Urls is null || _options.Urls.Length == 0)
                throw new OrleansConfigurationException(
                    $"Invalid {nameof(RavenDbGrainDirectoryOptions)} for grain directory '{_name}': {nameof(RavenDbOptions.Urls)} is required when no {nameof(RavenDbOptions.DocumentStore)} is set.");
        }
    }
}
