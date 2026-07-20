namespace RuntimeLens.Dashboard.Options;

/// <summary>
/// Dashboard authentication options.
/// </summary>
public sealed class DashboardAuthenticationOptions
{
    public bool Enabled { get; set; } = false;
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "password";
}

/// <summary>
/// RuntimeLens Dashboard configuration options.
/// </summary>
public sealed class DashboardOptions
{
    public string RoutePrefix { get; set; } = "/runtimelens";
    public string DefaultLanguage { get; set; } = "en";

    /// <summary>
    /// Initial default theme for the dashboard UI ("dark" or "light"). Defaults to "dark".
    /// </summary>
    public string DefaultTheme { get; set; } = "dark";

    /// <summary>
    /// If true (default), trace timestamps in the UI are formatted in UTC time. If false, timestamps use local browser time.
    /// </summary>
    public bool UseUtcTimestamp { get; set; } = true;

    public DashboardAuthenticationOptions Authentication { get; } = new();
}
