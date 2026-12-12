using Microsoft.Extensions.Configuration;

namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// The configuration source the stored settings arrive through. It is added last, so its values
/// win, and it is empty until the host's container exists and the settings are loaded.
/// </summary>
public sealed class NucleusSettingsConfigurationSource : IConfigurationSource
{
    internal NucleusSettingsConfigurationProvider Provider { get; } = new();

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
}

/// <summary>One loaded row: its value in the clear, and the scope it is stored in.</summary>
internal sealed record SettingEntry(string Name, string Value, bool IsSecret, SettingScope Scope);

/// <summary>The rows of one scope, by configuration path.</summary>
internal sealed record SettingsLayer(SettingScope Scope, Dictionary<string, SettingEntry> Entries);

/// <summary>
/// Everything the process reads its stored settings from: one layer per scope it applies, widest
/// first, and the layers laid over each other.
/// </summary>
internal sealed class SettingsSnapshot
{
    public static readonly SettingsSnapshot Empty = new([]);

    public SettingsSnapshot(IReadOnlyList<SettingsLayer> layers)
    {
        Layers = layers;
        Dictionary<string, SettingEntry> effective = new(StringComparer.OrdinalIgnoreCase);
        foreach (SettingsLayer layer in layers)
        {
            foreach ((string name, SettingEntry entry) in layer.Entries)
                effective[name] = entry;
        }

        Effective = effective;
    }

    /// <summary>The scopes the process applies, widest first: database, application, then each listed named scope.</summary>
    public IReadOnlyList<SettingsLayer> Layers { get; }

    /// <summary>The value each path has for the process: the most specific layer that stores it.</summary>
    public IReadOnlyDictionary<string, SettingEntry> Effective { get; }

    public bool SameAs(SettingsSnapshot other)
    {
        if (Layers.Count != other.Layers.Count)
            return false;

        for (int i = 0; i < Layers.Count; i++)
        {
            SettingsLayer mine = Layers[i], theirs = other.Layers[i];
            if (mine.Scope != theirs.Scope || mine.Entries.Count != theirs.Entries.Count)
                return false;

            foreach ((string name, SettingEntry entry) in theirs.Entries)
            {
                if (!mine.Entries.TryGetValue(name, out SettingEntry? existing) || existing != entry)
                    return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Holds the snapshot every read is answered from. Nothing here reaches the database: the manager
/// loads the rows and swaps the snapshot in.
/// </summary>
internal sealed class NucleusSettingsConfigurationProvider : ConfigurationProvider
{
    private volatile SettingsSnapshot _snapshot = SettingsSnapshot.Empty;

    public SettingsSnapshot Snapshot => _snapshot;

    /// <summary>Whether a load has ever succeeded.</summary>
    public bool IsLoaded { get; private set; }

    /// <summary>Swaps the snapshot in and raises a reload, unless it holds what is already there.</summary>
    public bool Replace(SettingsSnapshot snapshot)
    {
        bool first = !IsLoaded;
        IsLoaded = true;
        if (!first && _snapshot.SameAs(snapshot))
            return false;

        Dictionary<string, string?> data = new(snapshot.Effective.Count, StringComparer.OrdinalIgnoreCase);
        foreach ((string name, SettingEntry entry) in snapshot.Effective)
            data[name] = entry.Value;

        _snapshot = snapshot;
        Data = data;
        OnReload();
        return true;
    }

    public override string ToString() => $"Nucleus settings ({_snapshot.Effective.Count} loaded)";
}

/// <summary>
/// A set of stored values over every other provider as it stands: the configuration as one scope
/// sees it, or as it would be with a set of changes applied, which a save binds and validates
/// against before anything is written. It reads the other providers in place, so nothing is
/// reloaded and a change in them shows at once.
/// </summary>
internal sealed class LayeredConfigurationProvider : ConfigurationProvider
{
    private readonly List<IConfigurationProvider> _others;

    public LayeredConfigurationProvider(IDictionary<string, string?> candidate, IEnumerable<IConfigurationProvider> others)
    {
        Data = candidate;
        _others = [.. others];
    }

    public override bool TryGet(string key, out string? value)
    {
        if (base.TryGet(key, out value))
            return true;

        for (int i = _others.Count - 1; i >= 0; i--)
        {
            if (_others[i].TryGet(key, out value))
                return true;
        }

        return false;
    }

    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
    {
        IEnumerable<string> keys = earlierKeys;
        foreach (IConfigurationProvider provider in _others)
            keys = provider.GetChildKeys(keys, parentPath);
        return base.GetChildKeys(keys, parentPath);
    }
}
