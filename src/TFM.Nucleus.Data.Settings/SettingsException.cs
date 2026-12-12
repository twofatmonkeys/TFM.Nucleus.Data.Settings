namespace TFM.Nucleus.Data.Settings;

/// <summary>What a <see cref="SettingsException"/> reports.</summary>
public enum SettingsErrorKind
{
    /// <summary>The stored settings could not be read or written.</summary>
    Unavailable,

    /// <summary>The library's own options are wrong, for example an encryption key that is not 32 bytes.</summary>
    InvalidConfiguration,

    /// <summary>
    /// A secret was read or written while the protector cannot protect: with the default, no
    /// encryption key is configured.
    /// </summary>
    MissingEncryptionKey,

    /// <summary>A stored secret could not be turned back into its value: with the default, not decrypted with the configured key.</summary>
    DecryptFailed,

    /// <summary>A value was refused: it does not bind to its options class or fails its rules.</summary>
    Validation,

    /// <summary>The path is reserved and is never stored.</summary>
    ReservedKey,

    /// <summary>No section of that name is registered.</summary>
    UnknownSection,

    /// <summary>A user's scope was asked to hold a setting the host has not opened to users, or a secret.</summary>
    NotUserEditable,
}

/// <summary>Every failure this package reports.</summary>
public class SettingsException : Exception
{
    public SettingsException(SettingsErrorKind kind, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
    }

    /// <summary>What failed.</summary>
    public SettingsErrorKind Kind { get; }

    /// <summary>Each rule a refused save broke. Empty for every other kind.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];
}
