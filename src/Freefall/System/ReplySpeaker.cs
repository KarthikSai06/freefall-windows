using System;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Freefall.Contracts;

namespace Freefall.SystemServices;

/// <summary>
/// Speaks short agent replies via Windows SAPI COM (SAPI.SpVoice) asynchronously without NuGet packages.
/// </summary>
public sealed class ReplySpeaker : IDisposable
{
    private const int SvsFlagsAsync = 1;
    private const int SvsfPurgeBeforeSpeak = 2;

    private readonly AppSettings _settings;
    private dynamic? _voice;
    private string? _cachedLocaleKey;
    private bool _disposed;

    public ReplySpeaker(AppSettings settings)
    {
        _settings = settings;
        _settings.PropertyChanged += OnSettingsChanged;
    }

    public void Speak(string text)
    {
        if (_disposed || !_settings.SpeakReplies) return;
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return;

        try
        {
            var voice = EnsureVoice();
            if (voice is null) return;
            SelectVoiceIfNeeded(voice);
            voice.Rate = 1; // slightly brisk (~1.1x)
            voice.Speak(trimmed, SvsFlagsAsync | SvsfPurgeBeforeSpeak);
        }
        catch
        {
            // Ignore transient SAPI failures
        }
    }

    public void Stop()
    {
        if (_voice is null) return;
        try
        {
            _voice.Speak("", SvsFlagsAsync | SvsfPurgeBeforeSpeak);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.PropertyChanged -= OnSettingsChanged;
        Stop();
        if (_voice is not null && Marshal.IsComObject(_voice))
        {
            try { Marshal.ReleaseComObject(_voice); } catch { }
        }
        _voice = null;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettings.SpeakReplies) && !_settings.SpeakReplies)
        {
            Stop();
        }
        else if (e.PropertyName is nameof(AppSettings.VoiceLocale))
        {
            _cachedLocaleKey = null;
        }
    }

    private dynamic? EnsureVoice()
    {
        if (_voice is not null) return _voice;
        var type = Type.GetTypeFromProgID("SAPI.SpVoice");
        if (type is null) return null;
        _voice = Activator.CreateInstance(type);
        return _voice;
    }

    private void SelectVoiceIfNeeded(dynamic voice)
    {
        string targetTag = string.IsNullOrWhiteSpace(_settings.VoiceLocale)
            ? CultureInfo.CurrentUICulture.Name
            : _settings.VoiceLocale.Replace('_', '-');

        if (string.Equals(_cachedLocaleKey, targetTag, StringComparison.OrdinalIgnoreCase))
            return;

        _cachedLocaleKey = targetTag;
        try
        {
            int lcid = CultureInfo.GetCultureInfo(targetTag).LCID;
            string hexLcid = lcid.ToString("X", CultureInfo.InvariantCulture);
            dynamic tokens = voice.GetVoices($"Language={hexLcid}", "");
            if ((int)tokens.Count > 0)
            {
                voice.Voice = tokens.Item(0);
                return;
            }
            string twoLetter = targetTag.Split('-')[0];
            var baseCulture = CultureInfo.GetCultureInfo(twoLetter);
            string baseHex = baseCulture.LCID.ToString("X", CultureInfo.InvariantCulture);
            dynamic baseTokens = voice.GetVoices($"Language={baseHex}", "");
            if ((int)baseTokens.Count > 0)
            {
                voice.Voice = baseTokens.Item(0);
            }
        }
        catch
        {
            // Keep default system voice if culture lookup fails
        }
    }
}
