namespace TFM.Nucleus.Data.Settings;

/// <summary>Where a stored setting applies, from the widest to the most specific.</summary>
public enum SettingScopeKind
{
    /// <summary>Every application on the database.</summary>
    Database = 0,

    /// <summary>This application only.</summary>
    Application = 1,

    /// <summary>A set of values under a name of the host's choosing: an environment, a tenant, a region.</summary>
    Named = 2,

    /// <summary>One user.</summary>
    User = 3,
}

/// <summary>
/// One scope: a kind and, for a named scope or a user, which one. The same setting can hold a
/// different value in each, and the most specific wins: user, then named, then application, then
/// database, with every other configuration source below them all.
/// </summary>
public readonly record struct SettingScope
{
    private readonly string? _key;

    private SettingScope(SettingScopeKind kind, string key)
    {
        Kind = kind;
        _key = key;
    }

    public SettingScopeKind Kind { get; }

    /// <summary>The scope's name or the user's ID as text. Empty for the database and the application.</summary>
    public string Key => _key ?? "";

    /// <summary>The scope as an editor names it.</summary>
    public string DisplayName => Kind == SettingScopeKind.Named ? $"Named: {Key}" : Kind.ToString();

    /// <summary>Every application on the database. The default.</summary>
    public static SettingScope Database => default;

    /// <summary>This application, as <see cref="NucleusSettingsOptions.ApplicationName"/> names it.</summary>
    public static SettingScope Application => new(SettingScopeKind.Application, "");

    /// <summary>The named scope. Names ignore case.</summary>
    public static SettingScope Named(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim().ToLowerInvariant();
        if (name.Contains('|'))
            throw new ArgumentException("A scope name cannot contain '|'.", nameof(name));
        return new SettingScope(SettingScopeKind.Named, name);
    }

    public static SettingScope User(Guid id) => new(SettingScopeKind.User, id.ToString("D"));

    public static SettingScope User(IUser user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return User(user.ID);
    }

    /// <summary>
    /// Reads <c>database</c>, <c>application</c> or <c>named:&lt;name&gt;</c>, as an editor's page
    /// writes it. A user's scope is never read from text: it comes from who is signed in.
    /// </summary>
    public static bool TryParse(string? text, out SettingScope scope)
    {
        scope = default;
        text = (text ?? "").Trim();
        if (text.Length == 0 || text.Equals("database", StringComparison.OrdinalIgnoreCase))
            return true;

        if (text.Equals("application", StringComparison.OrdinalIgnoreCase))
        {
            scope = Application;
            return true;
        }

        const string Prefix = "named:";
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        string name = text[Prefix.Length..].Trim();
        if (name.Length == 0 || name.Contains('|'))
            return false;

        scope = Named(name);
        return true;
    }

    /// <summary>The form <see cref="TryParse"/> reads, and <c>user:&lt;id&gt;</c> for a user.</summary>
    public override string ToString() => Kind switch
    {
        SettingScopeKind.Named => $"named:{Key}",
        SettingScopeKind.User => $"user:{Key}",
        _ => Kind.ToString().ToLowerInvariant(),
    };
}

/// <summary>
/// The settings as one scope sees them: its own rows over everything below it. For a user or a
/// named scope the application does not list, this is the only way to read them, because the
/// application's configuration holds one value per process.
/// </summary>
public interface IScopedSettings
{
    SettingScope Scope { get; }

    /// <summary>The whole configuration with this scope's values on top.</summary>
    Microsoft.Extensions.Configuration.IConfiguration Configuration { get; }

    /// <summary>
    /// The options class bound from <paramref name="section"/> as this scope sees it. The instance
    /// is shared until the stored settings change, like an options monitor's: do not change it.
    /// </summary>
    T Get<T>(string section) where T : class, new();
}
