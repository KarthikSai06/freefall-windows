using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Freefall.Contracts;

namespace Freefall.SystemServices;

/// <summary>
/// Stores API keys encrypted with Windows DPAPI (ProtectedDataScope.CurrentUser) inside FreefallPaths.DataDirectory
/// so secrets remain strictly on D drive while staying cryptographically bound to the current Windows user.
/// </summary>
public sealed class SecretStore
{
    public enum ReadStatus
    {
        Found,
        NotFound,
        Failed
    }

    public readonly record struct ReadResult(ReadStatus Status, string? Value = null, string? Error = null);

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("app.freefall.windows.dpapi.v1");
    private readonly string _storePath;
    private readonly object _gate = new();

    public SecretStore(string? storePath = null)
    {
        _storePath = storePath ?? Path.Combine(FreefallPaths.DataDirectory, "keys.dpapi");
    }

    public bool Exists(string account)
    {
        lock (_gate)
        {
            var dict = LoadRawDictionary(out bool failed);
            if (failed || dict is null) return false;
            return dict.TryGetValue(account, out var blob) && !string.IsNullOrEmpty(blob);
        }
    }

    public ReadResult ReadValue(string account)
    {
        lock (_gate)
        {
            var dict = LoadRawDictionary(out bool failed);
            if (failed) return new ReadResult(ReadStatus.Failed, Error: "Failed to read encrypted key store.");
            if (dict is null || !dict.TryGetValue(account, out var b64) || string.IsNullOrEmpty(b64))
                return new ReadResult(ReadStatus.NotFound);

            try
            {
                byte[] encrypted = Convert.FromBase64String(b64);
                byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
                string value = Encoding.UTF8.GetString(plain);
                return new ReadResult(ReadStatus.Found, value);
            }
            catch (Exception ex)
            {
                return new ReadResult(ReadStatus.Failed, Error: ex.Message);
            }
        }
    }

    public string? Read(string account)
    {
        var r = ReadValue(account);
        return r.Status == ReadStatus.Found ? r.Value : null;
    }

    public bool Save(string value, string account)
    {
        if (string.IsNullOrEmpty(value))
            return Delete(account);

        lock (_gate)
        {
            var dict = LoadRawDictionary(out bool failed) ?? new Dictionary<string, string>(StringComparer.Ordinal);
            if (failed) return false; // Never replace a damaged store with a single new key.

            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(value);
                byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                dict[account] = Convert.ToBase64String(encrypted);
                SaveRawDictionary(dict);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public bool Delete(string account)
    {
        lock (_gate)
        {
            if (!File.Exists(_storePath)) return true;
            var dict = LoadRawDictionary(out bool failed);
            if (failed || dict is null) return false;
            if (!dict.Remove(account)) return true;
            try
            {
                SaveRawDictionary(dict);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    private Dictionary<string, string>? LoadRawDictionary(out bool failed)
    {
        failed = false;
        if (!File.Exists(_storePath)) return null;
        try
        {
            string json = File.ReadAllText(_storePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            failed = true;
            return null;
        }
    }

    private void SaveRawDictionary(Dictionary<string, string> dict)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
        string json = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
        string temp = _storePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, json, Encoding.UTF8);
            File.Move(temp, _storePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
