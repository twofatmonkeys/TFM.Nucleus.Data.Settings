namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// How the stored settings are loaded. Bound from <see cref="SectionName"/>, which is read from the
/// other configuration sources only: it is reserved, so it can never be stored.
/// </summary>
public sealed class NucleusSettingsOptions
{
    public const string SectionName = "TFM:Nucleus:Settings";

    /// <summary>
    /// The name this application's own rows are stored under, which is what keeps them apart from
    /// another application's on a shared database. The Nucleus application name, and failing that
    /// the entry assembly's name, when not set.
    /// </summary>
    public string? ApplicationName { get; set; }

    /// <summary>
    /// The named scopes this application reads into its configuration, in order: a later one wins
    /// over an earlier one, and all of them win over the application's and the database's rows.
    /// Any other named scope is still readable on demand through <see cref="ISettingsManager.ForAsync"/>.
    /// </summary>
    public IList<string> NamedScopes { get; } = [];

    /// <summary>
    /// How many scopes read on demand (users, and named scopes not listed above) are kept in
    /// memory at once. The least recently used is dropped first. 1000 by default.
    /// </summary>
    public int ScopeCacheSize { get; set; } = 1000;

    /// <summary>The key secrets are encrypted with: 32 bytes, base64. Needed only when a secret is stored.</summary>
    public string? EncryptionKey { get; set; }

    /// <summary>
    /// How often the snapshot is refreshed from the database, which is how an edit made by another
    /// instance arrives. Five minutes by default; zero or less turns the refresh off.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When false (the default) a failed first load stops the host, because an application whose
    /// settings moved to the database must not run on what is left in the environment. When true
    /// the failure is logged once and the host runs on the other sources.
    /// </summary>
    public bool ContinueWhenUnavailable { get; set; }

    /// <summary>
    /// Sections that are never stored or shown: what the host reads before the settings are loaded,
    /// such as its database connection. <see cref="SectionName"/> is always reserved.
    /// </summary>
    public IList<string> ReservedSections { get; } = [];

    internal bool IsReserved(string key) =>
        IsUnder(key, SectionName) || ReservedSections.Any(section => IsUnder(key, section));

    internal static bool IsUnder(string key, string section) =>
        key.Length > section.Length
            ? key.StartsWith(section, StringComparison.OrdinalIgnoreCase) && key[section.Length] == ':'
            : key.Equals(section, StringComparison.OrdinalIgnoreCase);

    public override string ToString() =>
        $"ApplicationName='{ApplicationName}', NamedScopes=[{string.Join(", ", NamedScopes)}], RefreshInterval={RefreshInterval}, EncryptionKey={(string.IsNullOrEmpty(EncryptionKey) ? "not set" : "set")}";
}
