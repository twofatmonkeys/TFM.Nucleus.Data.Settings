namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// One stored configuration value: a configuration path and its value in one scope. The same path
/// can be stored once in each scope.
/// </summary>
[Deletable(DeleteBehavior.Hard)]
[TableNaming(TableNamingStyle.ObjectName, 1)]
public class Setting : CoreObject<Setting>
{
    /// <summary>The kind of scope the row belongs to.</summary>
    [DatabaseColumn(Indexed = true)]
    public SettingScopeKind ScopeKind { get => GetValue<SettingScopeKind>(); set => SetValue(value); }

    /// <summary>
    /// Which scope of that kind, lower-cased: empty for the database, the application's name, the
    /// scope's name, or the user's ID.
    /// </summary>
    [DatabaseColumn(ColumnDataType.Unicode, Indexed = true)]
    public string? ScopeKey { get => GetValue<string>(); set => SetValue(value); }

    /// <summary>The configuration path, for example <c>Shop:Cart:MaxLines</c>.</summary>
    [DatabaseColumn(ColumnDataType.Unicode)]
    public string? Name { get => GetValue<string>(); set => SetValue(value); }

    /// <summary><c>{kind}|{scopeKey}|{name}</c>, lower-cased: configuration paths ignore case, so the unique index must too.</summary>
    [DatabaseColumn(ColumnDataType.Unicode, Unique = true)]
    public string? UniqueKey { get => GetValue<string>(); set => SetValue(value); }

    /// <summary>
    /// The value as configuration text, or the protected form when <see cref="IsSecret"/>. The
    /// Nucleus object log and audit record that it changed, never the value: a secret's ciphertext
    /// must not leave the server either, and an attribute cannot tell a secret row from another.
    /// </summary>
    [AbbreviatedLogging]
    [DatabaseColumn(ColumnDataType.Unicode, -1)]
    public string? Value { get => GetValue<string>(); set => SetValue(value); }

    /// <summary>Whether <see cref="Value"/> is encrypted and never shown.</summary>
    [DatabaseColumn]
    public bool IsSecret { get => GetValue<bool>(); set => SetValue(value); }

    /// <summary>The unique key of a path in a scope.</summary>
    public static string KeyFor(SettingScopeKind kind, string scopeKey, string name) =>
        $"{(int)kind}|{scopeKey}|{name}".ToLowerInvariant();

    public override void Validate()
    {
        base.Validate();
        if (ScopeKey is null)
            throw new SettingsException(SettingsErrorKind.Validation, "A setting needs a scope key; the database scope's is empty.");
        if ((ScopeKind == SettingScopeKind.Database) != (ScopeKey.Length == 0))
            throw new SettingsException(SettingsErrorKind.Validation, "Only the database scope has an empty scope key.");
        if (string.IsNullOrWhiteSpace(Name))
            throw new SettingsException(SettingsErrorKind.Validation, "A setting needs a configuration path.");
        if (Value is null)
            throw new SettingsException(SettingsErrorKind.Validation, $"The setting '{Name}' needs a value. Delete the row to clear it.");
        if (IsSecret && ScopeKind == SettingScopeKind.User)
            throw new SettingsException(SettingsErrorKind.NotUserEditable, $"The setting '{Name}' is a secret, and a user's scope never holds one.");
        if (UniqueKey != KeyFor(ScopeKind, ScopeKey, Name))
            throw new SettingsException(SettingsErrorKind.Validation, $"The setting '{Name}' has a unique key that does not match its scope and path.");
    }

    public override string ToString() =>
        IsSecret ? $"{ScopeKind}|{ScopeKey}|{Name} (secret)" : $"{ScopeKind}|{ScopeKey}|{Name}={Value}";
}
