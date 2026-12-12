using System.Security.Cryptography;
using System.Text;

namespace TFM.Nucleus.Data.Settings;

/// <summary>
/// Encrypts a secret's value with AES-256-GCM. The stored form is <c>enc:v1:</c> then the base64 of
/// nonce, tag and ciphertext. The row's unique key is authenticated with it, so a ciphertext moved
/// to another row does not decrypt.
/// </summary>
internal sealed class SettingProtector
{
    private const string Prefix = "enc:v1:";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[]? _key;

    public SettingProtector(string? base64Key)
    {
        if (string.IsNullOrWhiteSpace(base64Key))
            return;

        try
        {
            _key = Convert.FromBase64String(base64Key.Trim());
        }
        catch (FormatException ex)
        {
            throw new SettingsException(SettingsErrorKind.InvalidConfiguration,
                $"{NucleusSettingsOptions.SectionName}:{nameof(NucleusSettingsOptions.EncryptionKey)} is not base64.", ex);
        }

        if (_key.Length != 32)
            throw new SettingsException(SettingsErrorKind.InvalidConfiguration,
                $"{NucleusSettingsOptions.SectionName}:{nameof(NucleusSettingsOptions.EncryptionKey)} must be 32 bytes, base64 encoded; it is {_key.Length}.");
    }

    public bool HasKey => _key is not null;

    public string Protect(string uniqueKey, string value)
    {
        byte[] key = _key ?? throw MissingKey(uniqueKey);
        byte[] plain = Encoding.UTF8.GetBytes(value);
        byte[] blob = new byte[NonceSize + TagSize + plain.Length];
        RandomNumberGenerator.Fill(blob.AsSpan(0, NonceSize));

        using AesGcm aes = new(key, TagSize);
        aes.Encrypt(blob.AsSpan(0, NonceSize), plain, blob.AsSpan(NonceSize + TagSize), blob.AsSpan(NonceSize, TagSize),
            Encoding.UTF8.GetBytes(uniqueKey));
        return Prefix + Convert.ToBase64String(blob);
    }

    public string Unprotect(string uniqueKey, string stored)
    {
        byte[] key = _key ?? throw MissingKey(uniqueKey);
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
            throw new SettingsException(SettingsErrorKind.DecryptFailed, $"The secret '{uniqueKey}' is not in a form this version reads.");

        try
        {
            byte[] blob = Convert.FromBase64String(stored[Prefix.Length..]);
            if (blob.Length < NonceSize + TagSize)
                throw new SettingsException(SettingsErrorKind.DecryptFailed, $"The secret '{uniqueKey}' is truncated.");

            byte[] plain = new byte[blob.Length - NonceSize - TagSize];
            using AesGcm aes = new(key, TagSize);
            aes.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize + TagSize), blob.AsSpan(NonceSize, TagSize), plain,
                Encoding.UTF8.GetBytes(uniqueKey));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new SettingsException(SettingsErrorKind.DecryptFailed,
                $"The secret '{uniqueKey}' could not be decrypted with the configured key.", ex);
        }
    }

    private static SettingsException MissingKey(string uniqueKey) => new(SettingsErrorKind.MissingEncryptionKey,
        $"The secret '{uniqueKey}' needs {NucleusSettingsOptions.SectionName}:{nameof(NucleusSettingsOptions.EncryptionKey)}, which is not set.");
}
