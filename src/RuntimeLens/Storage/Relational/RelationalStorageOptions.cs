#if NET8_0_OR_GREATER
namespace RuntimeLens.Storage.Relational;

/// <summary>
/// Settings shared by the database server storage providers (PostgreSQL, SQL Server, and Oracle).
/// </summary>
public abstract class RelationalStorageOptions
{
    /// <summary>ADO.NET connection string of the database that stores telemetry.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Database schema that contains the tables. The default schema of the login is used when empty.
    /// </summary>
    public string Schema { get; set; } = string.Empty;

    /// <summary>Prefix of all table and index names. Default: <c>rl_</c>.</summary>
    public string TablePrefix { get; set; } = "rl_";

    /// <summary>
    /// Creates missing tables on first use. Disable it when the login is not allowed to run DDL and the schema is deployed
    /// with the script returned by the provider's <c>GetSchemaScript</c> method. Default: <c>true</c>.
    /// </summary>
    public bool AutoCreateSchema { get; set; } = true;

    /// <summary>Compresses payloads larger than a few hundred bytes. Default: <c>true</c>.</summary>
    public bool EnablePayloadCompression { get; set; } = true;

    /// <summary>Command timeout in seconds. Default: 30.</summary>
    public int CommandTimeoutSeconds { get; set; } = 30;

    internal void Validate()
    {
        ValidateIdentifier(Schema, nameof(Schema), allowEmpty: true);
        ValidateIdentifier(TablePrefix, nameof(TablePrefix), allowEmpty: true);
        if (CommandTimeoutSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(CommandTimeoutSeconds), "The command timeout must be positive.");
    }

    // Identifiers cannot be passed as parameters, so only a safe subset of characters is accepted.
    private static void ValidateIdentifier(string? value, string name, bool allowEmpty)
    {
        if (string.IsNullOrEmpty(value))
        {
            if (allowEmpty) return;
            throw new ArgumentException($"{name} is required.", name);
        }

        if (value.Length > 60 || char.IsAsciiDigit(value[0]) || !value.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            throw new ArgumentException($"{name} may only contain ASCII letters, digits, and underscores and must not start with a digit.", name);
        }
    }
}
#endif
