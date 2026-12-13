using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// The stored settings: what an editor shows and changes, and how a scope the application's
/// configuration cannot hold (a user, a named scope chosen per request) is read. Reads of the
/// database, application and listed named scopes are answered from the loaded snapshot; a scope
/// read on demand is read once and kept.
/// </summary>
public interface ISettingsManager
{
    /// <summary>Whether the settings have been loaded at least once.</summary>
    bool IsLoaded { get; }

    /// <summary>The registered sections, in the order they were registered.</summary>
    IReadOnlyList<SettingsSectionInfo> Sections { get; }

    /// <summary>
    /// The scopes this process reads into its configuration, widest first: the database, the
    /// application, then each named scope it lists.
    /// </summary>
    IReadOnlyList<SettingScope> Scopes { get; }

    /// <summary>
    /// A section's settings as <paramref name="scope"/> sees them: its own rows over the wider
    /// scopes and the other configuration sources. For a user only the settings opened to users.
    /// </summary>
    /// <exception cref="SettingsException">No section of that name is registered, or the scope could not be read.</exception>
    ValueTask<SettingsSectionView> GetSectionAsync(string name, SettingScope scope = default, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates the changes against the section's options class as <paramref name="scope"/> sees
    /// it, writes them to that scope in one transaction and reloads it. A change with a null value
    /// clears the scope's stored row, so the wider scopes and the other sources apply again.
    /// </summary>
    /// <exception cref="SettingsException">A value was refused, a path is reserved, outside the section or not open to users, or the database failed.</exception>
    Task SaveAsync(string section, IReadOnlyCollection<SettingChange> changes, SettingScope scope = default, CancellationToken cancellationToken = default);

    /// <summary>
    /// The settings as <paramref name="scope"/> sees them. A user's scope, or a named scope the
    /// application does not list, is read from the database the first time and kept for
    /// <see cref="NucleusSettingsOptions.RefreshInterval"/>; any other is answered from the snapshot.
    /// </summary>
    /// <exception cref="SettingsException">The scope could not be read.</exception>
    ValueTask<IScopedSettings> ForAsync(SettingScope scope, CancellationToken cancellationToken = default);

    /// <summary>Reads the process's stored settings again. Returns whether anything had changed.</summary>
    Task<bool> ReloadAsync(CancellationToken cancellationToken = default);
}

internal sealed class SettingsManager : ISettingsManager
{
    private readonly IObjectDataManager _data;
    private readonly NucleusSettingsConfigurationProvider _provider;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _services;
    private readonly ILogger<SettingsManager> _logger;
    private readonly NucleusSettingsOptions _options;
    private readonly List<SettingsSectionDescriptor> _sections;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<SettingScope, ScopedSettings> _processViews = new();
    private readonly ScopeCache _onDemand;
    private readonly string _application;
    private readonly List<SettingScope> _scopes;
    private ISettingProtector? _protector;

    public SettingsManager(
        IObjectDataManager data,
        NucleusSettingsConfigurationProvider provider,
        IEnumerable<SettingsSectionDescriptor> sections,
        IOptions<NucleusSettingsOptions> options,
        IOptions<NucleusOptions> nucleus,
        IConfiguration configuration,
        IServiceProvider services,
        TimeProvider time,
        ILogger<SettingsManager> logger)
    {
        _data = data;
        _provider = provider;
        _configuration = configuration;
        _services = services;
        _logger = logger;
        _options = options.Value;
        _sections = [.. sections];
        _onDemand = new ScopeCache(time, _options.RefreshInterval, _options.ScopeCacheSize);

        string? application = _options.ApplicationName;
        if (string.IsNullOrWhiteSpace(application))
            application = nucleus.Value.AppName;
        if (string.IsNullOrWhiteSpace(application))
            application = Assembly.GetEntryAssembly()?.GetName().Name;
        _application = (string.IsNullOrWhiteSpace(application) ? "application" : application).Trim().ToLowerInvariant();

        _scopes = [SettingScope.Database, SettingScope.Application];
        foreach (string name in _options.NamedScopes)
        {
            SettingScope named = SettingScope.Named(name);
            if (!_scopes.Contains(named))
                _scopes.Add(named);
        }
    }

    // Resolved at the first secret and not in the constructor, so a host that stores no secret
    // never builds its protector, and a malformed key is reported by the save that needs it.
    private ISettingProtector Protector => _protector ??= _services.GetRequiredService<ISettingProtector>();

    // A host's protector may throw anything. What it throws is reported as this package's failure,
    // so the lenient load and the editor's status mapping treat it as they treat the default's.
    private string Protect(string uniqueKey, string name, string value)
    {
        try
        {
            return Protector.Protect(uniqueKey, value);
        }
        catch (Exception ex) when (ex is not SettingsException)
        {
            throw new SettingsException(SettingsErrorKind.Unavailable, $"The secret '{name}' could not be protected.", ex);
        }
    }

    private string Unprotect(string uniqueKey, string name, string stored)
    {
        try
        {
            return Protector.Unprotect(uniqueKey, stored);
        }
        catch (Exception ex) when (ex is not SettingsException)
        {
            throw new SettingsException(SettingsErrorKind.DecryptFailed, $"The secret '{name}' could not be read from its stored form.", ex);
        }
    }

    public bool IsLoaded => _provider.IsLoaded;

    public IReadOnlyList<SettingsSectionInfo> Sections =>
        [.. _sections.Select(section => new SettingsSectionInfo(section.Name, section.Title, section.RequiresRestart, section.HasUserSettings))];

    public IReadOnlyList<SettingScope> Scopes => _scopes;

    /// <summary>What a scope's rows carry in <see cref="Setting.ScopeKey"/>.</summary>
    private string StorageKey(SettingScope scope) => scope.Kind == SettingScopeKind.Application ? _application : scope.Key;

    // ---- Loading ----------------------------------------------------------------------------

    /// <summary>
    /// The first load. A failure stops the host unless <see cref="NucleusSettingsOptions.ContinueWhenUnavailable"/>,
    /// which logs it once and leaves the refresh to try again.
    /// </summary>
    public async Task LoadAtStartupAsync(CancellationToken cancellationToken)
    {
        if (_provider.IsLoaded)
            return;

        try
        {
            await ReloadAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Loaded {Count} stored settings for '{Application}' ({Options}).",
                _provider.Snapshot.Effective.Count, _application, _options);
        }
        catch (SettingsException ex) when (_options.ContinueWhenUnavailable)
        {
            _logger.LogError(ex, "The stored settings could not be loaded; running on the other configuration sources until a refresh succeeds.");
        }
    }

    public async Task<bool> ReloadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _provider.Replace(await ReadProcessAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One query for every scope the process applies.</summary>
    private async Task<SettingsSnapshot> ReadProcessAsync(CancellationToken cancellationToken)
    {
        string application = _application;
        List<string> names = [.. _scopes.Where(scope => scope.Kind == SettingScopeKind.Named).Select(scope => scope.Key)];
        IList<Setting> rows;
        try
        {
            rows = names.Count == 0
                ? await _data.LoadAsync<Setting>(setting => setting.ScopeKind == SettingScopeKind.Database
                    || (setting.ScopeKind == SettingScopeKind.Application && setting.ScopeKey == application), cancellationToken).ConfigureAwait(false)
                : await _data.LoadAsync<Setting>(setting => setting.ScopeKind == SettingScopeKind.Database
                    || (setting.ScopeKind == SettingScopeKind.Application && setting.ScopeKey == application)
                    || (setting.ScopeKind == SettingScopeKind.Named && names.Contains(setting.ScopeKey!)), cancellationToken).ConfigureAwait(false);
        }
        catch (NucleusException ex)
        {
            throw new SettingsException(SettingsErrorKind.Unavailable, "The stored settings could not be read.", ex);
        }

        List<SettingsLayer> layers = [.. _scopes.Select(scope => new SettingsLayer(scope, new Dictionary<string, SettingEntry>(StringComparer.OrdinalIgnoreCase)))];
        foreach (Setting row in rows)
        {
            SettingsLayer? layer = layers.Find(candidate => candidate.Scope.Kind == row.ScopeKind
                && string.Equals(StorageKey(candidate.Scope), row.ScopeKey ?? "", StringComparison.OrdinalIgnoreCase));
            if (layer is not null && Read(row, layer.Scope) is { } entry)
                layer.Entries[entry.Name] = entry;
        }

        return new SettingsSnapshot(layers);
    }

    /// <summary>The rows of one scope read on demand.</summary>
    private async Task<Dictionary<string, SettingEntry>> ReadScopeAsync(SettingScope scope)
    {
        SettingScopeKind kind = scope.Kind;
        string key = StorageKey(scope);
        IList<Setting> rows;
        try
        {
            rows = await _data.LoadAsync<Setting>(setting => setting.ScopeKind == kind && setting.ScopeKey == key, CancellationToken.None).ConfigureAwait(false);
        }
        catch (NucleusException ex)
        {
            throw new SettingsException(SettingsErrorKind.Unavailable, $"The stored settings of the scope '{scope}' could not be read.", ex);
        }

        Dictionary<string, SettingEntry> entries = new(rows.Count, StringComparer.OrdinalIgnoreCase);
        foreach (Setting row in rows)
        {
            if (Read(row, scope) is { } entry)
                entries[entry.Name] = entry;
        }

        return entries;
    }

    /// <summary>A row as an entry, its secret opened; null for a row that is left out.</summary>
    private SettingEntry? Read(Setting row, SettingScope scope)
    {
        if (row.Name is not { Length: > 0 } name || row.Value is not { } stored)
            return null;

        if (_options.IsReserved(name))
        {
            _logger.LogWarning("Ignored the stored setting '{Name}': the path is reserved.", name);
            return null;
        }

        if (!row.IsSecret)
            return new SettingEntry(name, stored, false, scope);

        // A user's scope never holds a secret, so one found there was not put there by this package.
        if (scope.Kind == SettingScopeKind.User)
            return null;

        try
        {
            return new SettingEntry(name, Unprotect(Setting.KeyFor(scope.Kind, StorageKey(scope), name), name, stored), true, scope);
        }
        catch (SettingsException ex) when (_options.ContinueWhenUnavailable)
        {
            _logger.LogError(ex, "Left out the stored secret '{Name}'.", name);
            return null;
        }
    }

    // ---- Views ------------------------------------------------------------------------------

    public async ValueTask<IScopedSettings> ForAsync(SettingScope scope, CancellationToken cancellationToken = default) =>
        await ViewAsync(scope, cancellationToken).ConfigureAwait(false);

    private ValueTask<ScopedSettings> ViewAsync(SettingScope scope, CancellationToken cancellationToken)
    {
        SettingsSnapshot snapshot = _provider.Snapshot;
        if (!_scopes.Contains(scope))
            return OnDemandViewAsync(scope, snapshot, cancellationToken);

        if (_processViews.TryGetValue(scope, out ScopedSettings? view) && ReferenceEquals(view.Snapshot, snapshot))
            return new ValueTask<ScopedSettings>(view);

        // The scope as a level: the wider scopes below it, and nothing more specific above.
        Dictionary<string, SettingEntry> below = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, SettingEntry> own = new(StringComparer.OrdinalIgnoreCase);
        foreach (SettingsLayer layer in snapshot.Layers)
        {
            if (layer.Scope == scope)
            {
                own = layer.Entries;
                break;
            }

            foreach ((string name, SettingEntry entry) in layer.Entries)
                below[name] = entry;
        }

        view = new ScopedSettings(scope, snapshot, below, own, Others(), _services);
        _processViews[scope] = view;
        return new ValueTask<ScopedSettings>(view);
    }

    private async ValueTask<ScopedSettings> OnDemandViewAsync(SettingScope scope, SettingsSnapshot snapshot, CancellationToken cancellationToken)
    {
        ScopeCache.Entry cached = await _onDemand.GetAsync(scope, ReadScopeAsync, cancellationToken).ConfigureAwait(false);
        if (cached.View is { } view && ReferenceEquals(view.Snapshot, snapshot))
            return view;

        // Over everything the process applies: a user's value beats a named scope's, the application's and the database's.
        view = new ScopedSettings(scope, snapshot, new Dictionary<string, SettingEntry>(snapshot.Effective, StringComparer.OrdinalIgnoreCase),
            await cached.Rows.Value.ConfigureAwait(false), Others(), _services);
        cached.View = view;
        return view;
    }

    /// <summary>Every configuration provider but this package's own, as they stand.</summary>
    private IEnumerable<IConfigurationProvider> Others() => _configuration is IConfigurationRoot root
        ? root.Providers.Where(other => !ReferenceEquals(other, _provider))
        : [new ChainedConfigurationProvider(new ChainedConfigurationSource { Configuration = _configuration })];

    // ---- Reading ----------------------------------------------------------------------------

    public async ValueTask<SettingsSectionView> GetSectionAsync(string name, SettingScope scope = default, CancellationToken cancellationToken = default)
    {
        SettingsSectionDescriptor section = Find(name);
        ScopedSettings view = await ViewAsync(scope, cancellationToken).ConfigureAwait(false);
        bool forUser = scope.Kind == SettingScopeKind.User;
        List<SettingField> fields = new(section.Templates.Count);
        HashSet<string> described = new(StringComparer.OrdinalIgnoreCase);
        List<string> listPrefixes = [];

        foreach (FieldTemplate template in section.Templates)
        {
            string key = $"{section.Name}:{template.Name}";
            described.Add(key);
            if (template.Kind == SettingFieldKind.List)
                listPrefixes.Add(key);
            if (forUser && !section.IsUserEditable(template.Name))
                continue;

            string? value;
            string probe = key;
            bool stored;
            if (template.Kind == SettingFieldKind.List)
            {
                List<IConfigurationSection> items = [.. view.Configuration.GetSection(key).GetChildren().Where(item => item.Value is not null)];
                value = items.Count > 0 ? string.Join('\n', items.Select(item => item.Value)) : null;
                if (items.Count > 0)
                    probe = items[0].Path;
                stored = view.Own.Keys.Any(path => NucleusSettingsOptions.IsUnder(path, key));
            }
            else
            {
                value = null;
                stored = view.Own.ContainsKey(key);
            }

            (bool found, string? resolved, SettingSource source, string sourceName, SettingScope? from) = Resolve(probe, view);
            fields.Add(new SettingField
            {
                Key = key,
                Name = template.Name,
                Label = template.Label,
                Description = template.Description,
                Kind = template.Kind,
                Choices = template.Choices,
                IsSecret = template.IsSecret,
                IsRequired = template.IsRequired,
                DefaultValue = template.DefaultValue,
                Value = template.IsSecret ? null : template.Kind == SettingFieldKind.List ? value : resolved,
                HasValue = found,
                Source = source,
                SourceName = sourceName,
                IsStored = stored,
                // Not for a user's own value: an environment variable is the application's, not theirs.
                CanCopy = found && source == SettingSource.Configuration && !stored && !forUser,
                Scope = from,
                OverriddenBy = OverriddenBy(probe, view),
            });
        }

        // Stored paths that are no property of the class: dictionary entries, or a setting the class no longer has.
        foreach (SettingEntry entry in view.Merged.Values.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!NucleusSettingsOptions.IsUnder(entry.Name, section.Name) || entry.Name.Length == section.Name.Length
                || described.Contains(entry.Name) || listPrefixes.Exists(prefix => NucleusSettingsOptions.IsUnder(entry.Name, prefix)))
                continue;

            string relative = entry.Name[(section.Name.Length + 1)..];
            bool secret = entry.IsSecret || section.IsSecret(relative);
            if (forUser && (secret || !section.IsUserEditable(relative)))
                continue;

            fields.Add(new SettingField
            {
                Key = entry.Name,
                Name = relative,
                Label = relative.Replace(":", " / ", StringComparison.Ordinal),
                Kind = SettingFieldKind.Raw,
                IsSecret = secret,
                Value = secret ? null : entry.Value,
                HasValue = true,
                Source = SettingSource.Database,
                SourceName = entry.Scope.DisplayName,
                IsStored = view.Own.ContainsKey(entry.Name),
                Scope = entry.Scope,
                OverriddenBy = OverriddenBy(entry.Name, view),
            });
        }

        return new SettingsSectionView(section.Name, section.Title, section.RequiresRestart, scope, fields);
    }

    /// <summary>The value a path has in a view and what supplies it: a stored scope, or the last other provider that has it.</summary>
    private (bool Found, string? Value, SettingSource Source, string SourceName, SettingScope? Scope) Resolve(string key, ScopedSettings view)
    {
        if (view.Merged.TryGetValue(key, out SettingEntry? entry))
            return (true, entry.Value, SettingSource.Database, entry.Scope.DisplayName, entry.Scope);

        if (_configuration is IConfigurationRoot root)
        {
            foreach (IConfigurationProvider candidate in root.Providers.Reverse())
            {
                if (!ReferenceEquals(candidate, _provider) && candidate.TryGet(key, out string? value))
                    return (true, value, SettingSource.Configuration, SourceNameOf(candidate), null);
            }

            return (false, null, SettingSource.Default, "Default", null);
        }

        return view.Configuration[key] is { } other
            ? (true, other, SettingSource.Configuration, "Configuration", null)
            : (false, null, SettingSource.Default, "Default", null);
    }

    /// <summary>The more specific scope of the process that stores the path too, when the view is of a wider one.</summary>
    private SettingScope? OverriddenBy(string key, ScopedSettings view)
    {
        int level = _scopes.IndexOf(view.Scope);
        return level >= 0 && view.Snapshot.Effective.TryGetValue(key, out SettingEntry? winner) && _scopes.IndexOf(winner.Scope) > level
            ? winner.Scope
            : null;
    }

    private static string SourceNameOf(IConfigurationProvider candidate)
    {
        const string Suffix = "ConfigurationProvider";
        string name = candidate.GetType().Name;
        return name.EndsWith(Suffix, StringComparison.Ordinal) && name.Length > Suffix.Length ? name[..^Suffix.Length] : name;
    }

    /// <summary>
    /// The value a path has in every configuration source but the stored settings, the last source
    /// that has it winning, as the configuration itself reads them: what an environment variable or a
    /// settings file says. A list is its items one per line, each index resolved on its own. Null when
    /// no other source has the path.
    /// </summary>
    private string? FromOtherSources(string key, bool isList)
    {
        List<IConfigurationProvider> others = [.. Others().Reverse()];
        string? Read(string path)
        {
            foreach (IConfigurationProvider other in others)
            {
                if (other.TryGet(path, out string? value) && value is not null)
                    return value;
            }

            return null;
        }

        if (!isList)
            return Read(key);

        List<string> items = [];
        for (int index = 0; Read($"{key}:{index}") is { } item; index++)
            items.Add(item);
        return items.Count == 0 ? null : string.Join('\n', items);
    }

    private SettingsSectionDescriptor Find(string name) =>
        _sections.Find(section => section.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new SettingsException(SettingsErrorKind.UnknownSection, $"No settings section named '{name}' is registered.");

    // ---- Saving -----------------------------------------------------------------------------

    public async Task SaveAsync(string section, IReadOnlyCollection<SettingChange> changes, SettingScope scope = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        SettingsSectionDescriptor descriptor = Find(section);
        if (changes.Count == 0)
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ScopedSettings view = await ViewAsync(scope, cancellationToken).ConfigureAwait(false);
            bool forUser = scope.Kind == SettingScopeKind.User;

            // What each change means in rows: the paths to write, and the stored paths it removes.
            Dictionary<string, (string Value, bool IsSecret)> writes = new(StringComparer.OrdinalIgnoreCase);
            List<string> removedPrefixes = [];
            foreach (SettingChange change in changes)
            {
                string key = (change.Key ?? "").Trim();
                if (!NucleusSettingsOptions.IsUnder(key, descriptor.Name) || key.Length == descriptor.Name.Length)
                    throw new SettingsException(SettingsErrorKind.Validation, $"'{key}' is not a setting of the section '{descriptor.Name}'.");
                if (_options.IsReserved(key))
                    throw new SettingsException(SettingsErrorKind.ReservedKey, $"'{key}' is reserved and is never stored.");

                string relative = key[(descriptor.Name.Length + 1)..];
                FieldTemplate? template = descriptor.Templates.FirstOrDefault(candidate => candidate.Name.Equals(relative, StringComparison.OrdinalIgnoreCase));
                bool secret = change.IsSecret || descriptor.IsSecret(relative) || template is { IsSecret: true }
                    || (view.Merged.TryGetValue(key, out SettingEntry? existing) && existing.IsSecret);
                if (forUser && (secret || !descriptor.IsUserEditable(relative)))
                    throw new SettingsException(SettingsErrorKind.NotUserEditable, $"'{key}' is not a setting a user can store a value of their own for.");

                // The path and everything below it goes; a list is rewritten whole, so a shorter one leaves no tail.
                removedPrefixes.Add(key);
                bool isList = template is { Kind: SettingFieldKind.List };
                string? value = change.Value;
                if (change.FromConfiguration)
                {
                    if (forUser)
                        throw new SettingsException(SettingsErrorKind.NotUserEditable, $"'{key}' cannot be copied into a user's own settings.");
                    value = FromOtherSources(key, isList)
                        ?? throw new SettingsException(SettingsErrorKind.Validation, $"'{key}' has no value outside the stored settings to copy.");
                }

                if (value is null)
                    continue;

                if (isList)
                {
                    int index = 0;
                    foreach (string line in value.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                        writes[$"{key}:{index++}"] = (line, secret);
                }
                else
                {
                    writes[key] = (value, secret);
                }
            }

            Validate(descriptor, view, writes, removedPrefixes);

            SettingScopeKind kind = scope.Kind;
            string scopeKey = StorageKey(scope);
            IList<Setting> rows;
            try
            {
                rows = await _data.LoadAsync<Setting>(setting => setting.ScopeKind == kind && setting.ScopeKey == scopeKey, cancellationToken).ConfigureAwait(false);
            }
            catch (NucleusException ex)
            {
                throw new SettingsException(SettingsErrorKind.Unavailable, "The stored settings could not be read.", ex);
            }

            List<Setting> deletes = [];
            List<ICoreObject?> saves = [];
            HashSet<string> kept = new(StringComparer.OrdinalIgnoreCase);
            foreach (Setting row in rows)
            {
                string name = row.Name ?? "";
                if (!removedPrefixes.Exists(prefix => NucleusSettingsOptions.IsUnder(name, prefix)))
                    continue;

                if (!writes.TryGetValue(name, out (string Value, bool IsSecret) write))
                {
                    deletes.Add(row);
                    continue;
                }

                kept.Add(name);
                row.IsSecret = write.IsSecret;
                row.Value = write.IsSecret ? Protect(Setting.KeyFor(kind, scopeKey, name), name, write.Value) : write.Value;
                if (write.IsSecret || row.HasChanges)
                    saves.Add(row);
            }

            foreach ((string name, (string value, bool secret)) in writes)
            {
                if (kept.Contains(name))
                    continue;

                string uniqueKey = Setting.KeyFor(kind, scopeKey, name);
                saves.Add(new Setting
                {
                    ScopeKind = kind,
                    ScopeKey = scopeKey,
                    Name = name,
                    UniqueKey = uniqueKey,
                    IsSecret = secret,
                    Value = secret ? Protect(uniqueKey, name, value) : value,
                });
            }

            if (deletes.Count > 0 || saves.Count > 0)
                await WriteAsync(deletes, saves, cancellationToken).ConfigureAwait(false);

            // Only the scope that changed is read again.
            if (_scopes.Contains(scope))
                _provider.Replace(await ReadProcessAsync(cancellationToken).ConfigureAwait(false));
            else
                _onDemand.Invalidate(scope);

            _logger.LogInformation("Saved {Saved} and cleared {Cleared} stored settings in '{Section}' for the scope '{Scope}'.",
                saves.Count, deletes.Count, descriptor.Name, scope);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Validate(SettingsSectionDescriptor descriptor, ScopedSettings view,
        Dictionary<string, (string Value, bool IsSecret)> writes, List<string> removedPrefixes)
    {
        if (writes.Values.Any(write => write.IsSecret) && !Protector.CanProtect)
            throw new SettingsException(SettingsErrorKind.MissingEncryptionKey,
                $"A secret cannot be stored: the setting protector cannot protect one. The default needs {NucleusSettingsOptions.SectionName}:{nameof(NucleusSettingsOptions.EncryptionKey)}.");

        // The scope's rows as they would be, over the wider scopes and every other source as they are.
        Dictionary<string, string?> candidate = new(StringComparer.OrdinalIgnoreCase);
        foreach (SettingEntry entry in view.Below.Values)
            candidate[entry.Name] = entry.Value;

        foreach (SettingEntry entry in view.Own.Values)
        {
            if (!removedPrefixes.Exists(prefix => NucleusSettingsOptions.IsUnder(entry.Name, prefix)))
                candidate[entry.Name] = entry.Value;
        }

        // A cleared path falls back to the wider scope's row, which the loop above may have skipped over.
        foreach ((string name, (string value, _)) in writes)
            candidate[name] = value;

        using ConfigurationRoot preview = new([new LayeredConfigurationProvider(candidate, Others())]);
        IReadOnlyList<string> errors = descriptor.Validate(_services, preview);
        if (errors.Count > 0)
            throw new SettingsException(SettingsErrorKind.Validation, string.Join(" ", errors)) { Errors = errors };
    }

    private async Task WriteAsync(List<Setting> deletes, List<ICoreObject?> saves, CancellationToken cancellationToken)
    {
        try
        {
            IDataContext context = await _data.CreateContextAsync<Setting>(null, cancellationToken).ConfigureAwait(false);
            await using (context.ConfigureAwait(false))
            {
                try
                {
                    foreach (Setting row in deletes)
                        await context.DeleteAsync(row, cancellationToken).ConfigureAwait(false);
                    if (saves.Count > 0)
                        await context.SaveAsync(saves, cancellationToken).ConfigureAwait(false);
                    await context.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await context.TryRollbackAsync().ConfigureAwait(false);
                    throw;
                }
            }
        }
        catch (NucleusException ex)
        {
            throw new SettingsException(SettingsErrorKind.Unavailable, "The settings could not be saved; nothing was changed.", ex);
        }
    }
}
