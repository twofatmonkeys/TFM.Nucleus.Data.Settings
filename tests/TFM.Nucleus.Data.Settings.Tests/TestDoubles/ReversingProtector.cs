using System.Collections.Concurrent;

namespace TFM.Nucleus.Data.Settings.Tests.TestDoubles;

/// <summary>
/// A host's own protector, written by hand: the stored form is <c>fake:</c>, the row's unique key
/// and the value reversed. It needs no key, which is the point of replacing the default.
/// </summary>
internal sealed class ReversingProtector : ISettingProtector
{
    public const string Prefix = "fake:";

    /// <summary>The unique key of every row it was asked to protect.</summary>
    public ConcurrentQueue<string> Protected { get; } = new();

    public bool CanProtect { get; set; } = true;

    /// <summary>What <see cref="Unprotect"/> throws instead of answering, as a protector whose key store is down does.</summary>
    public Exception? Failure { get; set; }

    public static string Reverse(string value)
    {
        char[] characters = value.ToCharArray();
        Array.Reverse(characters);
        return new string(characters);
    }

    public string Protect(string uniqueKey, string value)
    {
        Protected.Enqueue(uniqueKey);
        return $"{Prefix}{uniqueKey}:{Reverse(value)}";
    }

    public string Unprotect(string uniqueKey, string stored)
    {
        if (Failure is not null)
            throw Failure;

        string expected = $"{Prefix}{uniqueKey}:";
        if (!stored.StartsWith(expected, StringComparison.Ordinal))
            throw new SettingsException(SettingsErrorKind.DecryptFailed, $"The secret '{uniqueKey}' was stored for another row.");
        return Reverse(stored[expected.Length..]);
    }
}
