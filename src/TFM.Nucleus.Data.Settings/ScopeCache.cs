using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;

namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// The settings as one scope sees them: every layer below it, its own rows on top, and every other
/// configuration source underneath, read in place.
/// </summary>
internal sealed class ScopedSettings : IScopedSettings
{
    private readonly ConcurrentDictionary<(Type Type, string Section), object> _bound = new();
    private readonly IServiceProvider _services;

    public ScopedSettings(SettingScope scope, SettingsSnapshot snapshot, Dictionary<string, SettingEntry> below,
        Dictionary<string, SettingEntry> own, IEnumerable<IConfigurationProvider> others, IServiceProvider services)
    {
        Scope = scope;
        Snapshot = snapshot;
        Below = below;
        Own = own;
        _services = services;

        Dictionary<string, SettingEntry> merged = new(below, StringComparer.OrdinalIgnoreCase);
        foreach ((string name, SettingEntry entry) in own)
            merged[name] = entry;
        Merged = merged;

        Dictionary<string, string?> data = new(merged.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string name, SettingEntry entry) in merged)
            data[name] = entry.Value;
        Configuration = new ConfigurationRoot([new LayeredConfigurationProvider(data, others)]);
    }

    public SettingScope Scope { get; }

    public IConfiguration Configuration { get; }

    /// <summary>The process snapshot the view was built over. A view over an older one is rebuilt.</summary>
    public SettingsSnapshot Snapshot { get; }

    /// <summary>The stored rows of the wider scopes, laid over each other.</summary>
    public Dictionary<string, SettingEntry> Below { get; }

    /// <summary>The scope's own rows.</summary>
    public Dictionary<string, SettingEntry> Own { get; }

    /// <summary>Every stored row the scope sees: its own over <see cref="Below"/>.</summary>
    public Dictionary<string, SettingEntry> Merged { get; }

    public T Get<T>(string section) where T : class, new()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(section);
        return (T)_bound.GetOrAdd((typeof(T), section), static (key, self) =>
        {
            T options = SettingsSectionDescriptor<T>.Create(self._services);
            self.Configuration.GetSection(key.Section).Bind(options);
            return options;
        }, this);
    }

    public override string ToString() => $"{Scope} ({Own.Count} own, {Merged.Count} stored)";
}

/// <summary>
/// The scopes read on demand: users, and named scopes the application does not list. Each is read
/// once, by whoever asks first, and kept for the lifetime; the least recently used goes when there
/// are too many. Expiry is checked when a scope is asked for, so a scope nobody asks for costs no
/// query.
/// </summary>
internal sealed class ScopeCache(TimeProvider time, TimeSpan lifetime, int capacity)
{
    private readonly Dictionary<SettingScope, Entry> _entries = [];
    private long _uses;

    public int Count
    {
        get
        {
            lock (_entries)
                return _entries.Count;
        }
    }

    public async Task<Entry> GetAsync(SettingScope scope, Func<SettingScope, Task<Dictionary<string, SettingEntry>>> load, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_entries)
        {
            DateTimeOffset now = time.GetUtcNow();
            if (!_entries.TryGetValue(scope, out entry!) || (lifetime > TimeSpan.Zero && now - entry.Loaded >= lifetime))
            {
                // The read belongs to the cache, not to the caller who happened to start it, so it takes no caller's token.
                entry = new Entry(new Lazy<Task<Dictionary<string, SettingEntry>>>(() => load(scope)), now);
                _entries[scope] = entry;
                if (_entries.Count > Math.Max(1, capacity))
                    EvictLeastRecentlyUsed(scope);
            }

            entry.Used = ++_uses;
        }

        try
        {
            await entry.Rows.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (entry.Rows.Value.IsFaulted)
        {
            // A failed read is not kept: the next caller tries again.
            lock (_entries)
            {
                if (_entries.TryGetValue(scope, out Entry? current) && ReferenceEquals(current, entry))
                    _entries.Remove(scope);
            }

            throw;
        }

        return entry;
    }

    /// <summary>Forgets a scope, so its next read goes to the database. Called when this process saves to it.</summary>
    public void Invalidate(SettingScope scope)
    {
        lock (_entries)
            _entries.Remove(scope);
    }

    private void EvictLeastRecentlyUsed(SettingScope keep)
    {
        SettingScope? oldest = null;
        long used = long.MaxValue;
        foreach ((SettingScope scope, Entry entry) in _entries)
        {
            if (scope != keep && entry.Used < used)
            {
                oldest = scope;
                used = entry.Used;
            }
        }

        if (oldest is { } evicted)
            _entries.Remove(evicted);
    }

    internal sealed class Entry(Lazy<Task<Dictionary<string, SettingEntry>>> rows, DateTimeOffset loaded)
    {
        public Lazy<Task<Dictionary<string, SettingEntry>>> Rows { get; } = rows;
        public DateTimeOffset Loaded { get; } = loaded;
        public long Used { get; set; }

        /// <summary>The view built over these rows, kept while the process snapshot it was built over is current.</summary>
        public ScopedSettings? View { get; set; }
    }
}
