using System.Collections.Concurrent;
using OpenCap.AI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell;

/// <summary>
/// Cross-platform OS credential vault wrapping <c>AwAUI.Platform.SecureStorage</c>
/// with automatic fallback to <see cref="SystemAiCredentialStore"/> (macOS Keychain / Windows Credential Manager / Linux Secret Service).
/// Maintains a thread-safe in-memory cache so UI reads never block <c>Build()</c>, and automatically migrates
/// legacy plaintext keys out of <c>settings.json</c>.
/// </summary>
public sealed class SecretVault
{
    private readonly SystemAiCredentialStore _osFallback = new();
    private readonly ConcurrentDictionary<string, string> _cache = new(StringComparer.Ordinal);

    public bool HasPlatformSecureStorage => AppHost.Platform?.SecureStorage is { IsSupported: true };
    public bool IsOsCredentialSupported => HasPlatformSecureStorage || _osFallback.IsSupported;

    public string BackendName
    {
        get
        {
            if (HasPlatformSecureStorage) return "AwAUI SecureStorage (OS 凭据库)";
            if (_osFallback.IsSupported)
            {
                if (OperatingSystem.IsMacOS()) return "macOS 钥匙串 (Keychain)";
                if (OperatingSystem.IsWindows()) return "Windows 凭据管理器";
                return "Linux Secret Service";
            }
            return "仅当前会话内存（未检测到系统凭据库）";
        }
    }

    public string GetCachedSecret(string keyId, string? fallbackPlaintext = null)
    {
        if (string.IsNullOrWhiteSpace(keyId)) return fallbackPlaintext ?? "";
        if (_cache.TryGetValue(keyId, out string? cached) && !string.IsNullOrEmpty(cached))
            return cached;
        return fallbackPlaintext ?? "";
    }

    public async Task<string> GetSecretAsync(string keyId, string? fallbackPlaintext = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyId)) return fallbackPlaintext ?? "";
        if (_cache.TryGetValue(keyId, out string? cached) && !string.IsNullOrEmpty(cached))
            return cached;

        string? value = null;
        if (AppHost.Platform?.SecureStorage is { IsSupported: true } ss)
        {
            try { value = await ss.GetAsync(keyId, cancellationToken).ConfigureAwait(false); }
            catch { value = null; }
        }

        if (string.IsNullOrEmpty(value) && _osFallback.IsSupported)
        {
            try { value = await Task.Run(() => _osFallback.Read(ToPseudoUrl(keyId), cancellationToken), cancellationToken).ConfigureAwait(false); }
            catch { value = null; }
        }

        if (!string.IsNullOrEmpty(value))
        {
            _cache[keyId] = value;
            return value;
        }

        if (!string.IsNullOrEmpty(fallbackPlaintext))
        {
            _cache[keyId] = fallbackPlaintext;
            return fallbackPlaintext;
        }

        return "";
    }

    public async Task SetSecretAsync(string keyId, string secret, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyId)) return;
        string trimmed = (secret ?? "").Trim();
        if (trimmed.Length == 0)
        {
            await DeleteSecretAsync(keyId, cancellationToken).ConfigureAwait(false);
            return;
        }

        _cache[keyId] = trimmed;

        if (AppHost.Platform?.SecureStorage is { IsSupported: true } ss)
        {
            try
            {
                await ss.SetAsync(keyId, trimmed, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch { /* fall through to OS credential store */ }
        }

        if (_osFallback.IsSupported)
        {
            try
            {
                await Task.Run(() => _osFallback.Save(ToPseudoUrl(keyId), trimmed, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch { /* keep in session cache */ }
        }
    }

    public async Task DeleteSecretAsync(string keyId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyId)) return;
        _cache.TryRemove(keyId, out _);

        if (AppHost.Platform?.SecureStorage is { IsSupported: true } ss)
        {
            try { await ss.RemoveAsync(keyId, cancellationToken).ConfigureAwait(false); }
            catch { }
        }

        if (_osFallback.IsSupported)
        {
            try { await Task.Run(() => _osFallback.Delete(ToPseudoUrl(keyId), cancellationToken), cancellationToken).ConfigureAwait(false); }
            catch { }
        }
    }

    public string GetAiKey(AiProfile profile)
    {
        string keyId = EnsureAiCredentialKeyId(profile);
        return GetCachedSecret(keyId, profile.ApiKey);
    }

    public Task<string> GetAiKeyAsync(AiProfile profile, CancellationToken ct = default)
        => GetSecretAsync(EnsureAiCredentialKeyId(profile), profile.ApiKey, ct);

    public async Task SaveAiKeyAsync(AppSettings settings, AiProfile profile, string secret, CancellationToken ct = default)
    {
        string keyId = EnsureAiCredentialKeyId(profile);
        string trimmed = (secret ?? "").Trim();
        await SetSecretAsync(keyId, trimmed, ct).ConfigureAwait(false);

        if (IsOsCredentialSupported)
        {
            profile.ApiKey = "";
            settings.AiApiKey = "";
        }
        else
        {
            profile.ApiKey = trimmed;
            if (settings.ActiveAiProfileId == profile.Id) settings.AiApiKey = trimmed;
        }
        settings.Save();
    }

    public string GetAsrKey(AsrChannelProfile channel)
    {
        string keyId = EnsureAsrCredentialKeyId(channel);
        return GetCachedSecret(keyId);
    }

    public Task<string> GetAsrKeyAsync(AsrChannelProfile channel, CancellationToken ct = default)
        => GetSecretAsync(EnsureAsrCredentialKeyId(channel), null, ct);

    public async Task SaveAsrKeyAsync(AppSettings settings, AsrChannelProfile channel, string secret, CancellationToken ct = default)
    {
        string keyId = EnsureAsrCredentialKeyId(channel);
        await SetSecretAsync(keyId, (secret ?? "").Trim(), ct).ConfigureAwait(false);
        settings.Save();
    }

    /// <summary>
    /// Migrates any legacy plaintext API keys out of <c>settings.json</c> into OS secure storage.
    /// Intentionally LAZY: never probes macOS Keychain / Windows Credential Manager at startup when
    /// no plaintext legacy key needs migration, avoiding spurious OS Keychain password prompts during local recording!
    /// </summary>
    public async Task InitializeAndMigrateAsync(AppSettings settings, CancellationToken ct = default)
    {
        bool dirty = false;
        settings.EnsureActiveAiProfile();
        settings.EnsureActiveAsrChannel();

        foreach (AiProfile profile in settings.AiProfiles)
        {
            string keyId = EnsureAiCredentialKeyId(profile);
            if (!string.IsNullOrWhiteSpace(profile.ApiKey))
            {
                string legacy = profile.ApiKey.Trim();
                _cache[keyId] = legacy;
                if (IsOsCredentialSupported)
                {
                    await SetSecretAsync(keyId, legacy, ct).ConfigureAwait(false);
                    profile.ApiKey = "";
                    dirty = true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(settings.AiApiKey) && IsOsCredentialSupported)
        {
            AiProfile active = settings.EnsureActiveAiProfile();
            if (string.IsNullOrEmpty(GetCachedSecret(EnsureAiCredentialKeyId(active))))
                await SetSecretAsync(EnsureAiCredentialKeyId(active), settings.AiApiKey.Trim(), ct).ConfigureAwait(false);
            settings.AiApiKey = "";
            dirty = true;
        }

        if (dirty)
        {
            try { settings.Save(); } catch { }
        }
    }

    private static string EnsureAiCredentialKeyId(AiProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.CredentialKeyId))
            profile.CredentialKeyId = $"opencap.ai.{SanitizeKey(profile.Id)}";
        return profile.CredentialKeyId;
    }

    private static string EnsureAsrCredentialKeyId(AsrChannelProfile channel)
    {
        if (string.IsNullOrWhiteSpace(channel.CredentialKeyId))
            channel.CredentialKeyId = $"opencap.asr.{SanitizeKey(channel.Id)}";
        return channel.CredentialKeyId;
    }

    private static string ToPseudoUrl(string keyId)
        => $"https://{SanitizeKey(keyId)}.secrets.opencap.local";

    private static string SanitizeKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "default";
        Span<char> buf = stackalloc char[Math.Min(raw.Length, 64)];
        int len = 0;
        foreach (char c in raw)
        {
            if (len >= buf.Length) break;
            buf[len++] = char.IsAsciiLetterOrDigit(c) || c == '-' ? char.ToLowerInvariant(c) : '-';
        }
        return new string(buf[..len]).Trim('-');
    }
}
